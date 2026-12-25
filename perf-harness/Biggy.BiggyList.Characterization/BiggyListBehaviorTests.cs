using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Biggy;
using Newtonsoft.Json;
using Xunit;

namespace Biggy.BiggyList.Characterization {

  public class Widget {
    public string Sku { get; set; }
    public override bool Equals(object obj) {
      var w = obj as Widget;
      return w != null && this.Sku == w.Sku;
    }
    public override int GetHashCode() { return Sku == null ? 0 : Sku.GetHashCode(); }
  }

  // A named collection type, the natural way to subclass the list.
  public class Widgets : BiggyList<Widget> {
    public Widgets(string dbPath) : base(dbPath: dbPath) { }
  }

  // Serializing this throws part-way through the document.
  public class Explosive {
    public string Sku { get; set; }
    public bool Armed { get; set; }
    public string Payload {
      get {
        if (Armed) throw new InvalidOperationException("boom");
        return "safe";
      }
    }
    public override bool Equals(object obj) {
      var e = obj as Explosive;
      return e != null && this.Sku == e.Sku;
    }
    public override int GetHashCode() { return Sku == null ? 0 : Sku.GetHashCode(); }
  }

  // Tests that change the process's working directory must not run alongside
  // each other.
  [CollectionDefinition("working directory", DisableParallelization = true)]
  public class WorkingDirectoryCollection { }

  // BiggyList / BiggyDB behavior fixed by the audit.
  [Collection("working directory")]
  public class BiggyListBehaviorTests : IDisposable {
    private readonly string _dir;

    public BiggyListBehaviorTests() {
      _dir = Path.Combine(Path.GetTempPath(), "biggy-behavior-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(_dir);
    }

    public void Dispose() {
      try { Directory.Delete(_dir, true); } catch { }
    }

    private BiggyList<T> NewList<T>(string name) {
      return new BiggyList<T>(dbPath: _dir, dbName: name);
    }

    private string DataDir { get { return Path.Combine(_dir, "Data"); } }

    // ---------- path traversal (SEC-02) ----------

    [Theory]
    [InlineData("../escape")]
    [InlineData("..\\escape")]
    [InlineData("/tmp/rooted")]
    [InlineData("sub/dir")]
    [InlineData("c:evil")]
    [InlineData("..")]
    [InlineData(".")]
    public void A_db_name_that_is_not_a_plain_file_name_is_rejected(string name) {
      Assert.Throws<ArgumentException>(() => NewList<Product>(name));

      Assert.False(File.Exists(Path.Combine(_dir, "escape.json")));
    }

    [Fact]
    public void A_plain_db_name_is_lower_cased_into_the_data_directory() {
      var list = NewList<Product>("My-Products_2");

      Assert.Equal("my-products_2", list.DbName);
      Assert.Equal(Path.Combine(DataDir, "my-products_2.json"), list.DbPath);
    }

    // ---------- saving (BUG-11, BUG-12) ----------

    [Fact]
    public void Save_leaves_exactly_one_complete_file() {
      var list = NewList<Product>("p");
      list.Add(new Product { Sku = "A", Name = "a" });
      list.Save();
      list.Add(new Product { Sku = "B", Name = "b" });
      list.Save();

      Assert.Equal(new[] { "p.json" }, Directory.GetFiles(DataDir).Select(Path.GetFileName));
      var onDisk = JsonConvert.DeserializeObject<List<Product>>(File.ReadAllText(list.DbPath));
      Assert.Equal(new[] { "A", "B" }, onDisk.Select(p => p.Sku));
    }

    [Fact]
    public async Task SaveAsync_of_a_smaller_list_does_not_leave_stale_bytes() {
      var list = NewList<Product>("shrink");
      for (int i = 0; i < 200; i++) list.Add(new Product { Sku = "SKU-" + i, Name = "some longer name " + i });
      await list.SaveAsync();
      for (int i = 1; i < 200; i++) list.Remove(new Product { Sku = "SKU-" + i });

      await list.SaveAsync();

      var reloaded = NewList<Product>("shrink");
      Assert.Equal(new[] { "SKU-0" }, reloaded.Select(p => p.Sku));
    }

    [Fact]
    public async Task Non_ascii_text_round_trips_through_Save_and_SaveAsync() {
      const string name = "Größe ☃ 日本語 – ünïcödé";
      var sync = NewList<Product>("unicode-sync");
      sync.Add(new Product { Sku = "U", Name = name });
      sync.Save();
      var async = NewList<Product>("unicode-async");
      async.Add(new Product { Sku = "U", Name = name });
      await async.SaveAsync();

      Assert.Equal(name, NewList<Product>("unicode-sync").Single().Name);
      Assert.Equal(name, NewList<Product>("unicode-async").Single().Name);
    }

    [Fact]
    public void A_failed_save_keeps_the_previous_file_and_leaves_no_debris() {
      var list = NewList<Explosive>("boom");
      list.Add(new Explosive { Sku = "A" });
      list.Save();
      var before = File.ReadAllText(list.DbPath);

      list.Add(new Explosive { Sku = "B", Armed = true });
      Assert.ThrowsAny<Exception>(() => list.Save());

      Assert.Equal(before, File.ReadAllText(list.DbPath));
      Assert.Equal(new[] { "boom.json" }, Directory.GetFiles(DataDir).Select(Path.GetFileName));
    }

    [Fact]
    public void Save_raises_Saved_with_the_items() {
      var list = NewList<Product>("p");
      list.Add(new Product { Sku = "A" });
      List<Product> saved = null;
      list.Saved += (s, e) => saved = ((BiggyEventArgs<Product>)e).Items;

      Assert.True(list.Save());

      Assert.Single(saved);
    }

    // ---------- loading (BUG-21) ----------

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("   ")]
    public void An_empty_data_file_loads_as_an_empty_list(string content) {
      Directory.CreateDirectory(DataDir);
      File.WriteAllText(Path.Combine(DataDir, "empty.json"), content);

      var list = NewList<Product>("empty");
      list.Add(new Product { Sku = "A" });

      Assert.Single(list);
    }

    [Fact]
    public void Reload_raises_Loaded_and_replaces_the_contents() {
      var list = NewList<Product>("p");
      list.Add(new Product { Sku = "A" });
      list.Save();
      list.Add(new Product { Sku = "unsaved" });
      int loadedCount = -1;
      list.Loaded += (s, e) => loadedCount = ((BiggyEventArgs<Product>)e).Items.Count;

      list.Reload();

      Assert.Equal(1, loadedCount);
      Assert.Equal(new[] { "A" }, list.Select(p => p.Sku));
      Assert.DoesNotContain(new Product { Sku = "unsaved" }, list);
    }

    // ---------- in-memory mode (BUG-21) ----------

    [Fact]
    public void An_in_memory_list_never_touches_the_disk() {
      var root = Path.Combine(_dir, "never-created");
      var list = new BiggyList<Product>(dbPath: root, inMemory: true, dbName: "p");
      bool saved = false;
      list.Saved += (s, e) => saved = true;

      list.Add(new Product { Sku = "A" });
      Assert.True(list.Save());
      list.Reload();

      Assert.True(saved);
      Assert.Single(list);
      Assert.False(list.HasDbFile);
      Assert.False(Directory.Exists(root));
    }

    // ---------- naming and location (BUG-20, BUG-22) ----------

    [Fact]
    public void A_subclass_takes_its_default_name_from_the_item_type() {
      var widgets = new Widgets(_dir);

      Assert.Equal("widgets", widgets.DbName);
    }

    [Fact]
    public void The_current_directory_default_resolves_to_a_Data_folder() {
      var original = Directory.GetCurrentDirectory();
      var plain = Directory.CreateDirectory(Path.Combine(_dir, "app")).FullName;
      var debug = Directory.CreateDirectory(Path.Combine(_dir, "proj", "bin", "Debug")).FullName;
      try {
        Directory.SetCurrentDirectory(plain);
        var here = Directory.GetCurrentDirectory();
        var fromPlain = new BiggyList<Product>(dbName: "p");
        Assert.Equal(Path.Combine(here, "Data"), fromPlain.DbDirectory);
        Assert.False(Directory.Exists(Path.Combine(here, "current")));

        Directory.SetCurrentDirectory(debug);
        var projectRoot = new DirectoryInfo(Directory.GetCurrentDirectory()).Parent.Parent.FullName;
        var fromDebug = new BiggyList<Product>(dbName: "p");
        Assert.Equal(Path.Combine(projectRoot, "Data"), fromDebug.DbDirectory);
      } finally {
        Directory.SetCurrentDirectory(original);
      }
    }

    // ---------- events and membership (BUG-24) ----------

    [Fact]
    public void Remove_of_an_unknown_item_returns_false_and_raises_nothing() {
      var list = NewList<Product>("p");
      list.Add(new Product { Sku = "A" });
      int events = 0;
      list.ItemRemoved += (s, e) => events++;
      list.Changed += (s, e) => events++;

      Assert.False(list.Remove(new Product { Sku = "Z" }));

      Assert.Equal(0, events);
      Assert.Single(list);
    }

    [Fact]
    public void Remove_raises_its_events_after_the_item_is_gone() {
      var list = NewList<Product>("p");
      list.Add(new Product { Sku = "A" });
      int countSeenByHandler = -1;
      list.ItemRemoved += (s, e) => countSeenByHandler = list.Count;

      Assert.True(list.Remove(new Product { Sku = "A" }));

      Assert.Equal(0, countSeenByHandler);
    }

    [Fact]
    public void Update_replaces_or_adds_and_raises_Changed_once() {
      var list = NewList<Product>("p");
      list.Add(new Product { Sku = "A", Name = "old" });
      int changed = 0;
      list.Changed += (s, e) => changed++;

      list.Update(new Product { Sku = "A", Name = "new" });
      list.Update(new Product { Sku = "B", Name = "added" });

      Assert.Equal(2, changed);
      Assert.Equal(new[] { "new", "added" }, list.Select(p => p.Name));
    }

    [Fact]
    public void Enumeration_is_a_snapshot_unaffected_by_later_changes() {
      var list = NewList<Product>("p");
      list.Add(new Product { Sku = "A" });
      list.Add(new Product { Sku = "B" });

      var seen = new List<string>();
      foreach (var product in list) {
        seen.Add(product.Sku);
        list.Add(new Product { Sku = product.Sku + "-copy" });   // would throw on a live List<T>
      }

      Assert.Equal(new[] { "A", "B" }, seen);
      Assert.Equal(4, list.Count);
    }

    // ---------- thread safety (BUG-13) ----------

    [Fact]
    public void Concurrent_writers_readers_and_saves_do_not_corrupt_the_list_or_the_file() {
      var list = NewList<Product>("concurrent");
      const int writers = 8, perWriter = 400;
      var failures = new List<Exception>();
      var done = false;

      var readers = Enumerable.Range(0, 4).Select(r => Task.Run(() => {
        try {
          while (!Volatile.Read(ref done)) {
            var n = 0;
            foreach (var product in list) { if (product != null) n++; }
            Assert.True(n >= 0 && list.Count >= 0);
            list.Contains(new Product { Sku = "w0-1" });
            if (r == 0) list.Save();
          }
        } catch (Exception x) { lock (failures) failures.Add(x); }
      })).ToArray();

      var writing = Enumerable.Range(0, writers).Select(w => Task.Run(() => {
        try {
          for (int i = 0; i < perWriter; i++) {
            list.Add(new Product { Sku = "w" + w + "-" + i, Name = "n" });
            if (i % 50 == 49) list.Remove(new Product { Sku = "w" + w + "-" + i });
          }
        } catch (Exception x) { lock (failures) failures.Add(x); }
      })).ToArray();

      Task.WaitAll(writing);
      Volatile.Write(ref done, true);
      Task.WaitAll(readers);
      list.Save();

      Assert.Empty(failures);
      var expected = writers * (perWriter - perWriter / 50);
      Assert.Equal(expected, list.Count);
      Assert.Equal(expected, list.Distinct().Count());
      Assert.Equal(expected, NewList<Product>("concurrent").Count);
      Assert.Equal(new[] { "concurrent.json" }, Directory.GetFiles(DataDir).Select(Path.GetFileName));
    }

    // ---------- BiggyDB (BUG-04) ----------

    [Fact]
    public void BiggyDB_gives_each_collection_name_its_own_list_and_file() {
      dynamic db = new BiggyDB(_dir);

      db.Clowns.Add(new { Name = "Fully Dully", Age = 1002 });
      db.Products.Add(new { Sku = "A" });
      db.Products.Add(new { Sku = "B" });
      db.Clowns.Save();
      db.Products.Save();

      Assert.NotSame((object)db.Clowns, (object)db.Products);
      Assert.Same((object)db.Clowns, (object)db.clowns);       // one list per name, ignoring case
      Assert.Equal(1, (int)db.Clowns.Count);
      Assert.Equal(2, (int)db.Products.Count);
      Assert.Equal(new[] { "clowns.json", "products.json" },
        Directory.GetFiles(DataDir).Select(Path.GetFileName).OrderBy(n => n));

      dynamic reopened = new BiggyDB(_dir);
      Assert.Equal(1, (int)reopened.Clowns.Count);
      Assert.Equal(2, (int)reopened.Products.Count);
    }

    [Fact]
    public void BiggyDB_can_run_in_memory() {
      var root = Path.Combine(_dir, "never-created");
      dynamic db = new BiggyDB(root, inMemory: true);

      db.Things.Add(new { Id = 1 });
      db.Things.Save();

      Assert.Equal(1, (int)db.Things.Count);
      Assert.False(Directory.Exists(root));
    }
  }
}
