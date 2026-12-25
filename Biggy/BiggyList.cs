using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Biggy
{

    /// <summary>
    /// A list of T held in memory and persisted as one JSON file.
    ///
    /// T must implement GetHashCode consistently with Equals: Equals decides
    /// whether Add inserts a new item or replaces an existing one, and a hash
    /// index is used to answer that quickly.
    ///
    /// The list itself is safe to share between threads, and enumerating it
    /// walks a snapshot, so a loop is never disturbed by a concurrent change.
    /// The items are your objects and are not protected: do not mutate one
    /// while another thread reads or saves it.
    /// </summary>
    public class BiggyList<T> : ICollection<T> {

      readonly object _sync = new object();
      // Serializes writers of the data file.
      readonly object _fileLock = new object();
      List<T> _items = null;
      // Membership index kept in sync with _items so Add/Contains are amortized
      // O(1) instead of O(n) (perf finding F4 - bulk Add was O(n^2)).
      HashSet<T> _index = null;
      // Cached copy handed to enumerators and to Save; dropped on every change
      // and rebuilt on the next read.
      volatile T[] _snapshot = null;
      // Every save takes a ticket together with its snapshot (under _sync), so
      // a later ticket always carries state at least as new. The writer (under
      // _fileLock) refuses to put an older ticket on top of a newer one.
      long _saveTicket = 0;
      long _writtenTicket = 0;

      public string DbDirectory { get; set; }
      /// <summary>When true the list never reads from or writes to disk.</summary>
      public bool InMemory { get; set; }
      public string DbFileName { get; set; }
      public string DbName { get; set; }


      public event EventHandler ItemRemoved;
      public event EventHandler ItemAdded;
      public event EventHandler Saved;
      public event EventHandler Changed;
      /// <summary>Raised after Reload() has read the data file.</summary>
      public event EventHandler Loaded;

      public string DbPath {
        get {
          return Path.Combine(DbDirectory, DbFileName);
        }
      }

      public bool HasDbFile {
        get {
          return File.Exists(DbPath);
        }
      }

      /// <param name="dbPath">
      /// The directory that will contain the "Data" folder, or "current" for
      /// the working directory (the project root when running from bin\Debug
      /// or bin\Release).
      /// </param>
      /// <param name="inMemory">Keep the list in memory only; never touch the disk.</param>
      /// <param name="dbName">
      /// File name (without extension) for the data file. Defaults to the
      /// pluralized name of T. Must be a plain name, not a path.
      /// </param>
      public BiggyList(string dbPath = "current", bool inMemory = false, string dbName = "") {

        this.InMemory = inMemory;

        if (String.IsNullOrWhiteSpace(dbName)) {
          this.DbName = Inflector.Inflector.Pluralize(typeof(T).Name).ToLowerInvariant();
        } else {
          this.DbName = ValidateDbName(dbName).ToLowerInvariant();
        }
        this.DbFileName = this.DbName + ".json";
        this.SetDataDirectory(dbPath);
        _items = this.InMemory ? new List<T>() : TryLoadFileData(FileToLoad(dbPath));
        _index = new HashSet<T>(_items);

      }

      // The name becomes part of a file path, so it must not be able to leave
      // the data directory (no separators, no "..", no drive or stream markers).
      static string ValidateDbName(string dbName) {
        if (dbName == "." || dbName == ".."
            || dbName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0
            || dbName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) {
          throw new ArgumentException(
            "'" + dbName + "' is not a valid db name. Use a plain file name without path separators.", "dbName");
        }
        return dbName;
      }

      // Earlier versions put the default data file in <working directory>\current
      // (not in a Data folder) unless they ran from bin\Debug or bin\Release.
      // Such a file is still read when there is none at the current location;
      // the next Save writes to the current location and leaves the old file alone.
      string FileToLoad(string dbPath) {
        var path = this.DbPath;
        if (dbPath == "current" && !File.Exists(path)) {
          var legacy = Path.Combine(Path.Combine(Directory.GetCurrentDirectory(), "current"), this.DbFileName);
          if (File.Exists(legacy)) {
            return legacy;
          }
        }
        return path;
      }

      public void SetDataDirectory(string dbPath) {
        string dataDir;
        if (dbPath == "current") {
          var baseDir = Directory.GetCurrentDirectory();
          // Running from bin\Debug or bin\Release: use the project root.
          var leaf = new DirectoryInfo(baseDir);
          if (leaf.Name.Equals("Debug", StringComparison.OrdinalIgnoreCase)
              || leaf.Name.Equals("Release", StringComparison.OrdinalIgnoreCase)) {
            var projectRoot = leaf.Parent == null ? null : leaf.Parent.Parent;
            if (projectRoot != null) {
              baseDir = projectRoot.FullName;
            }
          }
          dataDir = Path.Combine(baseDir, "Data");
        } else {
          dataDir = Path.Combine(dbPath, "Data");
        }
        if (!this.InMemory) {
          Directory.CreateDirectory(dataDir);
        }
        this.DbDirectory = dataDir;

      }

      public void Purge() {
        this.Clear();
        this.Save();
      }

      public List<T> TryLoadFileData(string path) {
        var result = ReadFile(path);
        Raise(this.Loaded, default(T), result);
        return result;
      }

      static List<T> ReadFile(string path) {
        List<T> result = null;
        if (File.Exists(path)) {
          // Streamed: the document is never held in memory as one string.
          using (var reader = new StreamReader(path, Encoding.UTF8, true))
          using (var json = new JsonTextReader(reader)) {
            result = JsonSerializer.CreateDefault().Deserialize<List<T>>(json);
          }
        }
        // An empty file (or a literal null) is an empty list, not a null one.
        return result ?? new List<T>();
      }

      /// <summary>
      /// Replaces the list's contents with what is in the data file. Changes
      /// made since the last Save are discarded.
      /// </summary>
      public void Reload() {
        if (this.InMemory) {
          return;
        }
        T[] snapshot;
        // Holding the file lock from the read to the swap keeps a Save on
        // another thread from landing in between and then being forgotten.
        lock (_fileLock) {
          var loaded = ReadFile(this.DbPath);
          lock (_sync) {
            _items = loaded;
            _index = new HashSet<T>(loaded);
            snapshot = loaded.ToArray();
            _snapshot = snapshot;
          }
        }
        Raise(this.Loaded, default(T), snapshot);
      }

      /// <summary>
      /// Replaces the stored item equal to this one, or adds it when there is none.
      /// </summary>
      public void Update(T item) {
        lock (_sync) {
          Upsert(item);
        }
        Raise(this.Changed, item, null);
      }

      public void Add(T item) {
        lock (_sync) {
          Upsert(item);
        }
        Raise(this.ItemAdded, item, null);
        Raise(this.Changed, item, null);
      }

      // Caller holds _sync.
      void Upsert(T item) {
        if (_index.Contains(item)) {
          //let's not overwrite -- this will be determined by
          //item.Equals()
          var position = _items.IndexOf(item);
          var existing = _items[position];
          _items[position] = item;
          // Swap the stored reference in the index for the new (equal) item.
          _index.Remove(existing);
          _index.Add(item);
        } else {
          _items.Add(item);
          _index.Add(item);
        }
        _snapshot = null;
      }

      public void Clear() {
        lock (_sync) {
          _items.Clear();
          _index.Clear();
          _snapshot = null;
        }
        Raise(this.Changed, default(T), null);
      }

      public bool Contains(T item) {
        lock (_sync) {
          return _index.Contains(item);
        }
      }

      public void CopyTo(T[] array, int arrayIndex) {
        Snapshot().CopyTo(array, arrayIndex);
      }

      public int Count {
        get {
          lock (_sync) {
            return _items.Count;
          }
        }
      }

      public bool IsReadOnly {
        get { return false; }
      }

      /// <summary>
      /// Removes the stored item equal to this one. Returns false, changing
      /// nothing, when there is no such item.
      /// </summary>
      public bool Remove(T item) {
        lock (_sync) {
          if (!_index.Remove(item)) {
            return false;
          }
          _items.Remove(item);
          _snapshot = null;
        }
        Raise(this.ItemRemoved, item, null);
        Raise(this.Changed, item, null);
        return true;
      }

      public IEnumerator<T> GetEnumerator() {
        return ((IEnumerable<T>)Snapshot()).GetEnumerator();
      }

      System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() {
        return Snapshot().GetEnumerator();
      }

      T[] Snapshot() {
        var snapshot = _snapshot;
        if (snapshot == null) {
          lock (_sync) {
            snapshot = _snapshot;
            if (snapshot == null) {
              snapshot = _items.ToArray();
              _snapshot = snapshot;
            }
          }
        }
        return snapshot;
      }

      /// <summary>
      /// Saves the list as it is at the time of the call, on a thread-pool
      /// thread. Await the returned task (or observe it) to know the data is on
      /// disk and to see any error.
      /// </summary>
      public Task SaveAsync() {
        long ticket;
        var items = Capture(out ticket);
        return Task.Run(() => { Write(items, ticket); });
      }

      public bool Save() {
        long ticket;
        var items = Capture(out ticket);
        Write(items, ticket);
        return true;
      }

      T[] Capture(out long ticket) {
        lock (_sync) {
          var snapshot = _snapshot;
          if (snapshot == null) {
            snapshot = _items.ToArray();
            _snapshot = snapshot;
          }
          ticket = ++_saveTicket;
          return snapshot;
        }
      }

      void Write(T[] items, long ticket) {
        if (!this.InMemory) {
          lock (_fileLock) {
            // Overlapping saves can reach this point out of order. If a newer
            // state is already on disk, this older one must not replace it.
            if (ticket > _writtenTicket) {
              WriteFile(items);
              _writtenTicket = ticket;
            }
          }
        }
        Raise(this.Saved, default(T), items);
      }

      // Crash-safe save: write a temporary file next to the data file, flush it
      // to disk, then swap it into place. Readers see either the old complete
      // file or the new complete file, never a partial one.
      // Caller holds _fileLock.
      void WriteFile(T[] items) {
        var path = this.DbPath;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
          using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
          using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) {
            JsonSerializer.CreateDefault().Serialize(writer, items);
            writer.Flush();
            stream.Flush(true);
          }
          if (!File.Exists(path)) {
            try {
              File.Move(temp, path);
              return;
            } catch (IOException) {
              // Another list instance created the file in the meantime;
              // fall through and replace it.
              if (!File.Exists(path)) throw;
            }
          }
          File.Replace(temp, path, null);
        } catch {
          try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
          throw;
        }
      }

      // Event args get their own copy of the items, built only when someone is
      // listening, so a handler can never reach the list's internal storage.
      void Raise(EventHandler handler, T item, IEnumerable<T> items) {
        if (handler == null) return;
        var args = new BiggyEventArgs<T>();
        args.Item = item;
        if (items != null) {
          args.Items = new List<T>(items);
        }
        handler.Invoke(this, args);
      }

    }
}
