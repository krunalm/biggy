using System;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Biggy.Extensions;
using Biggy.Massive;

namespace Biggy {

  /// <summary>
  /// An in-memory list of T backed by a database table: reads are served from
  /// memory, every change is written through to the table first.
  ///
  /// T must implement GetHashCode consistently with Equals (the same Equals that
  /// decides whether Add inserts or updates), and must expose the table's
  /// primary key as a property.
  ///
  /// The list itself is safe to share between threads. Enumerating it walks a
  /// snapshot, so a loop is never disturbed by a concurrent change. The items
  /// are your objects and are not protected: do not mutate one while another
  /// thread reads it.
  /// </summary>
  public class MassiveList<T> : ICollection<T> where T : new(){

    readonly object _sync = new object();
    List<T> _items = null;
    // Membership index kept in sync with _items so Add/Contains are amortized
    // O(1) instead of O(n) (perf finding F7 - bulk Add was O(n^2)).
    HashSet<T> _index = null;
    // Cached copy handed to enumerators; dropped on every change and rebuilt
    // on the next read, so read-heavy use pays for one copy per change.
    volatile T[] _snapshot = null;

    [Obsolete("Not used by MassiveList.")]
    public string DbDirectory { get; set; }
    [Obsolete("Not used by MassiveList.")]
    public bool InMemory { get; set; }
    public string TableName { get; set; }
    public string ConnectionString { get; set; }
    public DBTable Model { get; set; }

    public event EventHandler ItemRemoved;
    public event EventHandler ItemAdded;
    public event EventHandler Changed;
    /// <summary>Raised after Reload() (and AddRange, which reloads).</summary>
    public event EventHandler Loaded;


    public MassiveList(string connectionStringName, string tableName = "guess", string primaryKeyName = "id") {
      // Null-safe so the model can be substituted (e.g. in tests) without a
      // configured connection string; a real model still fails at connect time.
      var connSetting = string.IsNullOrEmpty(connectionStringName)
        ? null
        : ConfigurationManager.ConnectionStrings[connectionStringName];
      this.ConnectionString = connSetting == null ? null : connSetting.ConnectionString;
      if (tableName!="guess") {
        this.TableName = tableName;
      } else {
        this.TableName = Inflector.Inflector.Pluralize(typeof(T).Name).ToLowerInvariant();
      }
      this.Model = CreateModel(connectionStringName, this.TableName, primaryKeyName);
      this.Reload();
    }

    // Seam for substituting the data model (e.g. an in-memory DBTable in tests).
    // Default behavior is unchanged: a real DBTable bound to the connection.
    protected virtual DBTable CreateModel(string connectionStringName, string tableName, string primaryKeyName) {
      return new DBTable(connectionStringName, tableName, primaryKeyName);
    }

    public IEnumerable<T> Query(string sql, params object[] args) {
      return this.Model.Query<T>(sql, args);
    }

    public void Purge() {
      this.Clear();
    }

    /// <summary>Replaces the list's contents with the rows now in the table.</summary>
    public void Reload() {
      T[] snapshot;
      lock (_sync) {
        snapshot = LoadFromTable();
      }
      Raise(this.Loaded, default(T), snapshot);
    }

    // Caller holds _sync, as every writer does while it talks to the table, so
    // the read and the swap cannot interleave with an Add, Update or Remove.
    T[] LoadFromTable() {
      var loaded = this.Model.All<T>().ToList();
      _items = loaded;
      _index = new HashSet<T>(loaded);
      var snapshot = loaded.ToArray();
      _snapshot = snapshot;
      return snapshot;
    }

    /// <summary>
    /// Replaces the stored item equal to this one (in the table and in memory),
    /// or inserts it when there is none.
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

    // Caller holds _sync. The table is written before memory so a failed
    // statement leaves the list as it was.
    void Upsert(T item) {
      if (_index.Contains(item)) {
        //let's not overwrite -- this will be determined by
        //item.Equals()
        var position = _items.IndexOf(item);
        var existing = _items[position];
        this.Model.Update(item, KeyOfStoredItem(item, existing));
        _items[position] = item;
        // Swap the stored reference in the index for the new (equal) item.
        _index.Remove(existing);
        _index.Add(item);
      } else {
        this.Model.Insert(item);
        _items.Add(item);
        _index.Add(item);
      }
      _snapshot = null;
    }

    // The key of the row an incoming item replaces: always the key of the item
    // already stored, because that is the row the list holds. An equal item
    // usually arrives without a key (it was built by the caller, not loaded),
    // or - when Equals compares something other than the key - with a
    // different one; either way the stored key is carried over to it. Only
    // when the stored item has no key at all is the incoming item's used.
    object KeyOfStoredItem(T incoming, T existing) {
      var key = this.Model.GetPrimaryKey(existing);
      // A stored item came from the table, so whatever key it carries is a real
      // one - including 0, which IsKeySet reads as "not saved yet" for a new item.
      if (DBTable.HasKeyValue(key)) {
        if (!Equals(key, this.Model.GetPrimaryKey(incoming))) {
          ObjectExtensions.TrySetMember(incoming, this.Model.PrimaryKeyField, key);
        }
        return key;
      }
      key = this.Model.GetPrimaryKey(incoming);
      if (!this.Model.IsKeySet(key)) {
        throw new InvalidOperationException(
          "Can't update this item: neither it nor the stored item has a value for the primary key '"
          + this.Model.PrimaryKeyField + "'.");
      }
      return key;
    }

    public int AddRange(List<T> items) {
      if (items == null) throw new ArgumentNullException("items");
      if (items.Count == 0) return 0;
      int affected;
      T[] snapshot;
      lock (_sync) {
        affected = this.Model.BulkInsert(items);
        // The rows got their keys in the database; read them back.
        snapshot = LoadFromTable();
      }
      Raise(this.Loaded, default(T), snapshot);
      Raise(this.Changed, default(T), null);
      return affected;
    }

    /// <summary>Removes every item, and every row in the table.</summary>
    public void Clear() {
      lock (_sync) {
        this.Model.DeleteWhere("");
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
    /// Removes the stored item equal to this one - or, failing that, the stored
    /// item with the same primary key - from the table and from memory.
    /// Returns false, changing nothing, when there is no such item.
    /// </summary>
    public bool Remove(T item) {
      T existing;
      lock (_sync) {
        var position = _index.Contains(item) ? _items.IndexOf(item) : IndexOfKey(this.Model.GetPrimaryKey(item));
        if (position < 0) {
          return false;
        }
        existing = _items[position];
        // Delete by the STORED item's key; the argument may be a keyless equal.
        var key = this.Model.GetPrimaryKey(existing);
        if (!DBTable.HasKeyValue(key)) {
          throw new InvalidOperationException(
            "Can't remove this item: it has no value for the primary key '" + this.Model.PrimaryKeyField + "'.");
        }
        this.Model.Delete(key);
        _items.RemoveAt(position);
        _index.Remove(existing);
        _snapshot = null;
      }
      Raise(this.ItemRemoved, existing, null);
      Raise(this.Changed, existing, null);
      return true;
    }

    // Caller holds _sync. For types that do not override Equals, an item built
    // by the caller never equals the stored one; its key still identifies it.
    int IndexOfKey(object key) {
      if (!this.Model.IsKeySet(key)) {
        return -1;
      }
      for (var i = 0; i < _items.Count; i++) {
        if (Equals(key, this.Model.GetPrimaryKey(_items[i]))) {
          return i;
        }
      }
      return -1;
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
