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

  // What ends up in the file when saves, reloads and several list instances
  // overlap, and where a list looks for its file.
  [Collection("working directory")]
  public class BiggyListSaveOrderingTests : IDisposable {
    private readonly string _dir;

    public BiggyListSaveOrderingTests() {
      _dir = Path.Combine(Path.GetTempPath(), "biggy-ordering-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(_dir);
    }

    public void Dispose() {
      try { Directory.Delete(_dir, true); } catch { }
    }

    static List<Widget> OnDisk(BiggyList<Widget> list) {
      return JsonConvert.DeserializeObject<List<Widget>>(File.ReadAllText(list.DbPath));
    }

    [Fact]
    public void After_overlapping_saves_the_file_holds_everything_that_was_saved() {
      for (var round = 0; round < 150; round++) {
        var list = new BiggyList<Widget>(dbPath: _dir, dbName: "overlap" + round);
        var threads = Enumerable.Range(0, 8).Select(t => new Thread(() => {
          list.Add(new Widget { Sku = "w" + t });
          list.Save();
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        // Every Save has returned, so the last state must be on disk.
        Assert.Equal(8, OnDisk(list).Count);
      }
    }

    [Fact]
    public async Task SaveAsync_saves_the_list_as_it_was_when_called() {
      for (var round = 0; round < 50; round++) {
        var list = new BiggyList<Widget>(dbPath: _dir, dbName: "asof" + round);
        list.Add(new Widget { Sku = "kept" });

        var saving = list.SaveAsync();
        list.Clear();
        await saving;

        Assert.Equal("kept", OnDisk(list).Single().Sku);
      }
    }

    [Fact]
    public async Task A_later_save_is_never_overwritten_by_an_earlier_one() {
      for (var round = 0; round < 50; round++) {
        var list = new BiggyList<Widget>(dbPath: _dir, dbName: "later" + round);
        list.Add(new Widget { Sku = "first" });
        var earlier = list.SaveAsync();
        list.Add(new Widget { Sku = "second" });
        var later = list.SaveAsync();

        await Task.WhenAll(earlier, later);

        Assert.Equal(2, OnDisk(list).Count);
      }
    }

    [Fact]
    public void Reload_does_not_forget_a_save_made_while_it_reads()
    {
      var list = new BiggyList<Widget>(dbPath: _dir, dbName: "reload");
      list.Add(new Widget { Sku = "a" });
      list.Save();
      var stop = false;
      var n = 0;
      var saver = Task.Run(() => {
        while (!stop) {
          list.Add(new Widget { Sku = "s" + Interlocked.Increment(ref n) });
          list.Save();
        }
      });

      try {
        for (var i = 0; i < 200; i++) list.Reload();
      } finally {
        stop = true;
        saver.Wait();
      }
      list.Save();

      // Whatever was saved is still there: a reload may drop unsaved adds, but
      // must not make a later save erase items that were already on disk.
      var skus = new HashSet<string>(OnDisk(list).Select(w => w.Sku));
      Assert.Contains("a", skus);
      Assert.Equal(list.Count, skus.Count);
    }

    [Fact]
    public void Two_lists_can_create_the_same_new_file_at_once() {
      for (var round = 0; round < 150; round++) {
        var name = "shared" + round;
        var errors = new List<Exception>();
        var threads = Enumerable.Range(0, 4).Select(t => new Thread(() => {
          try {
            var list = new BiggyList<Widget>(dbPath: _dir, dbName: name);
            list.Add(new Widget { Sku = "w" + t });
            list.Save();
          } catch (Exception ex) {
            lock (errors) errors.Add(ex);
          }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        Assert.Empty(errors);
      }
      Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "Data"), "*.tmp"));
    }

    [Fact]
    public void A_file_at_the_old_default_location_is_still_read() {
      var original = Directory.GetCurrentDirectory();
      var cwd = Path.Combine(_dir, "app");
      Directory.CreateDirectory(Path.Combine(cwd, "current"));
      File.WriteAllText(Path.Combine(cwd, "current", "widgets.json"), "[{\"Sku\":\"old\"}]");
      try {
        Directory.SetCurrentDirectory(cwd);
        var here = Directory.GetCurrentDirectory();

        var list = new BiggyList<Widget>();
        Assert.Equal("old", list.Single().Sku);

        // Saving goes to the Data folder, which then takes precedence.
        list.Add(new Widget { Sku = "new" });
        list.Save();
        Assert.True(File.Exists(Path.Combine(here, "Data", "widgets.json")));
        Assert.Equal(2, new BiggyList<Widget>().Count);
        Assert.Contains("old", File.ReadAllText(Path.Combine(here, "current", "widgets.json")));
      } finally {
        Directory.SetCurrentDirectory(original);
      }
    }

    [Fact]
    public void BiggyDB_can_open_a_collection_once_its_file_is_repaired() {
      Directory.CreateDirectory(Path.Combine(_dir, "Data"));
      var file = Path.Combine(_dir, "Data", "clowns.json");
      File.WriteAllText(file, "{ this is not a list");
      dynamic db = new BiggyDB(_dir);

      Assert.ThrowsAny<JsonException>(() => { var broken = db.Clowns; });

      File.WriteAllText(file, "[{\"Name\":\"Fully Dully\"}]");
      Assert.Equal(1, db.Clowns.Count);
    }
  }
}
