using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Biggy.MassiveList.Characterization {

  // MassiveList behavior fixed by the audit, driven through the in-memory model.
  public class MassiveListBehaviorTests {

    private static InMemoryMassiveList<Account> NewList() {
      return new InMemoryMassiveList<Account>("Id");
    }

    [Fact]
    public void Update_of_an_unknown_item_inserts_it_exactly_once() {
      var list = NewList();

      list.Update(new Account { Code = "NEW" });

      Assert.Equal(1, list.Count);
      Assert.Equal(1, list.Backing.InsertCount);     // BUG-06: used to be 2
      Assert.Single(list.Backing.Store);
    }

    [Fact]
    public void Upsert_of_a_keyless_equal_item_updates_the_stored_row_and_adopts_its_key() {
      var list = NewList();
      list.Add(new Account { Code = "X", Name = "first" });
      var storedId = list.Single().Id;
      var replacement = new Account { Code = "X", Name = "second" };   // Id == 0

      list.Add(replacement);

      Assert.Equal(storedId, replacement.Id);                           // key carried over
      Assert.Equal("second", ((Account)list.Backing.Store.Single()).Name); // BUG-07: the row changed
    }

    [Fact]
    public void Remove_uses_the_stored_items_key() {
      var list = NewList();
      list.Add(new Account { Code = "A" });
      list.Add(new Account { Code = "B" });

      Assert.True(list.Remove(new Account { Code = "A" }));             // keyless equal

      Assert.Equal("B", ((Account)list.Backing.Store.Single()).Code);
    }

    [Fact]
    public void Remove_of_an_unknown_item_returns_false_and_raises_nothing() {
      var list = NewList();
      list.Add(new Account { Code = "A" });
      int events = 0;
      list.ItemRemoved += (s, e) => events++;
      list.Changed += (s, e) => events++;

      Assert.False(list.Remove(new Account { Code = "Z" }));

      Assert.Equal(0, events);
      Assert.Single(list.Backing.Store);
    }

    [Fact]
    public void Remove_raises_its_events_after_the_item_is_gone() {
      var list = NewList();
      list.Add(new Account { Code = "A" });
      int countSeenByHandler = -1;
      list.ItemRemoved += (s, e) => countSeenByHandler = list.Count;

      list.Remove(new Account { Code = "A" });

      Assert.Equal(0, countSeenByHandler);
    }

    [Fact]
    public void Reload_raises_Loaded_with_the_items() {
      var list = NewList();
      list.Add(new Account { Code = "A" });
      List<Account> loaded = null;
      list.Loaded += (s, e) => loaded = ((BiggyEventArgs<Account>)e).Items;

      list.Reload();

      Assert.Single(loaded);
    }

    [Fact]
    public void Empty_AddRange_is_a_no_op() {
      var list = NewList();

      Assert.Equal(0, list.AddRange(new List<Account>()));
      Assert.Equal(0, list.Backing.InsertCount);
    }

    [Fact]
    public void Enumeration_is_a_snapshot_unaffected_by_later_changes() {
      var list = NewList();
      list.Add(new Account { Code = "A" });
      list.Add(new Account { Code = "B" });

      var seen = new List<string>();
      foreach (var account in list) {
        seen.Add(account.Code);
        list.Add(new Account { Code = account.Code + "-copy" });   // would throw on a live List<T>
      }

      Assert.Equal(new[] { "A", "B" }, seen);
      Assert.Equal(4, list.Count);
    }

    [Fact]
    public void Concurrent_writers_and_readers_do_not_corrupt_the_list() {
      var list = NewList();
      const int writers = 8, perWriter = 400;
      var failures = new List<Exception>();
      var done = false;

      var readers = Enumerable.Range(0, 4).Select(r => Task.Run(() => {
        try {
          while (!Volatile.Read(ref done)) {
            var n = 0;
            foreach (var account in list) { if (account != null) n++; }
            Assert.True(list.Count >= 0 && n >= 0);
            list.Contains(new Account { Code = "w0-1" });
          }
        } catch (Exception x) { lock (failures) failures.Add(x); }
      })).ToArray();

      var writing = Enumerable.Range(0, writers).Select(w => Task.Run(() => {
        try {
          for (int i = 0; i < perWriter; i++) {
            list.Add(new Account { Code = "w" + w + "-" + i, Name = "n" });
            if (i % 50 == 49) list.Remove(new Account { Code = "w" + w + "-" + i });
          }
        } catch (Exception x) { lock (failures) failures.Add(x); }
      })).ToArray();

      Task.WaitAll(writing);
      Volatile.Write(ref done, true);
      Task.WaitAll(readers);

      Assert.Empty(failures);
      var expected = writers * (perWriter - perWriter / 50);
      Assert.Equal(expected, list.Count);
      Assert.Equal(expected, list.Distinct().Count());
      Assert.Equal(expected, list.Backing.Store.Count);
    }
  }
}
