using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Dynamic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Biggy.Massive;
using Xunit;

namespace Biggy.MassiveList.Characterization {

  // No Equals override: two instances are never equal, only their key says
  // they are the same row.
  public class Plain {
    public int Id { get; set; }
    public string Name { get; set; }
  }

  // MassiveList: which row an operation touches, and what happens when the
  // table is re-read while other threads write.
  public class MassiveListKeyAndConcurrencyTests {

    [Fact]
    public void Reload_does_not_lose_an_add_made_while_it_reads_the_table() {
      var list = new InMemoryMassiveList<Account>("Id");
      list.Add(new Account { Code = "A" });
      Thread writer = null;
      list.Backing.AfterRead = () => {
        list.Backing.AfterRead = null;
        // Arrives after the table was read but before the list takes the rows.
        writer = new Thread(() => list.Add(new Account { Code = "LATE" }));
        writer.Start();
        Thread.Sleep(150);
      };

      list.Reload();
      writer.Join();

      Assert.True(list.Contains(new Account { Code = "LATE" }));
      Assert.Equal(2, list.Count);
      Assert.Equal(2, list.Backing.Store.Count);
    }

    [Fact]
    public void AddRange_does_not_lose_an_add_made_while_it_reads_the_table_back() {
      var list = new InMemoryMassiveList<Account>("Id");
      Thread writer = null;
      list.Backing.AfterRead = () => {
        list.Backing.AfterRead = null;
        writer = new Thread(() => list.Add(new Account { Code = "LATE" }));
        writer.Start();
        Thread.Sleep(150);
      };

      list.AddRange(new List<Account> { new Account { Code = "A" }, new Account { Code = "B" } });
      writer.Join();

      Assert.Equal(3, list.Count);
      Assert.Equal(3, list.Backing.Store.Count);
    }

    [Fact]
    public void Loaded_handlers_get_their_own_copy_while_other_threads_add() {
      var list = new InMemoryMassiveList<Account>("Id");
      var seen = 0;
      list.Loaded += (s, e) => { seen += ((BiggyEventArgs<Account>)e).Items.Count; };
      var stop = false;
      var adder = Task.Run(() => {
        for (var i = 0; !stop; i++) list.Add(new Account { Code = "c" + i });
      });

      try {
        for (var i = 0; i < 300; i++) list.Reload();
      } finally {
        stop = true;
        adder.Wait();
      }

      Assert.True(seen >= 0);
      Assert.Equal(list.Backing.Store.Count, list.Count);
    }

    [Fact]
    public void A_stored_row_whose_key_is_zero_can_be_updated_and_removed() {
      var list = new InMemoryMassiveList<Account>("Id");
      list.Backing.Store.Add(new Account { Id = 0, Code = "Z", Name = "before" });
      list.Reload();

      list.Update(new Account { Code = "Z", Name = "after" });

      Assert.Equal("after", ((Account)list.Backing.Store.Single()).Name);
      Assert.True(list.Remove(new Account { Code = "Z" }));
      Assert.Empty(list.Backing.Store);
    }

    [Fact]
    public void Upsert_updates_the_row_of_the_stored_item_even_if_the_new_item_carries_another_key() {
      var list = new InMemoryMassiveList<Account>("Id");
      list.Add(new Account { Code = "a", Name = "a1" });   // Id 1
      list.Add(new Account { Code = "b", Name = "b1" });   // Id 2
      var incoming = new Account { Id = 2, Code = "a", Name = "a2" };

      list.Add(incoming);

      var rows = list.Backing.Store.Cast<Account>().OrderBy(a => a.Id).ToList();
      Assert.Equal(new[] { "a2", "b1" }, rows.Select(r => r.Name).ToArray());
      Assert.Equal(new[] { "a", "b" }, rows.Select(r => r.Code).ToArray());
      Assert.Equal(1, incoming.Id);
      Assert.Equal(new[] { 1, 2 }, list.Select(a => a.Id).OrderBy(i => i).ToArray());
    }

    [Fact]
    public void Remove_finds_the_stored_item_by_key_when_the_type_has_no_Equals() {
      var list = new InMemoryMassiveList<Plain>("Id");
      list.Add(new Plain { Name = "one" });
      list.Add(new Plain { Name = "two" });
      var firstId = list.First().Id;

      Assert.True(list.Remove(new Plain { Id = firstId }));
      Assert.False(list.Remove(new Plain { Id = 999 }));
      Assert.False(list.Remove(new Plain()));

      Assert.Equal("two", list.Single().Name);
      Assert.Equal("two", ((Plain)list.Backing.Store.Single()).Name);
    }
  }

  // DBTable: statement text and parameter binding that need no database.
  public class DbTableStatementTests {

    class Probe : DBTable {
      public Probe() : base("__none__", "things", "Id") { }
      public object UpdatedKey;
      public string Select(string where, string orderBy) {
        return string.Format(BuildSelect(where, orderBy, 0), "*", "things");
      }
      public override int Update(object o, object key) {
        UpdatedKey = key;
        return 1;
      }
    }

    static IDictionary<string, object> Row(params object[] namesAndValues) {
      IDictionary<string, object> row = new ExpandoObject();
      for (var i = 0; i < namesAndValues.Length; i += 2) {
        row[(string)namesAndValues[i]] = namesAndValues[i + 1];
      }
      return row;
    }

    [Fact]
    public void Delimited_column_names_are_accepted() {
      var table = new Probe();

      var update = table.CreateUpdateCommand(Row("[Order]", 7, "\"FirstName\"", "x"), 1);
      var insert = table.CreateInsertCommand(Row("[Order]", 7, "\"FirstName\"", "x"));

      Assert.Contains("[Order] = @0", update.CommandText);
      Assert.Contains("\"FirstName\" = @1", update.CommandText);
      Assert.Contains("([Order],\"FirstName\")", insert.CommandText);
    }

    [Theory]
    [InlineData("[a] = 1; DROP TABLE things; --]")]
    [InlineData("[a]]; DROP TABLE things; --]")]
    [InlineData("\"a\" = 1; DROP TABLE things; --\"")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    [InlineData("[a")]
    public void A_delimited_name_cannot_carry_sql(string hostile) {
      var table = new Probe();

      Assert.Throws<InvalidOperationException>(() => table.CreateUpdateCommand(Row(hostile, 1), 1));
      Assert.Throws<InvalidOperationException>(() => table.CreateInsertCommand(Row(hostile, 1)));
    }

    [Fact]
    public void A_condition_on_a_column_named_like_a_keyword_still_gets_its_keyword() {
      var table = new Probe();

      Assert.Equal("SELECT * FROM things WHERE WhereFound = @0", table.Select("WhereFound = @0", ""));
      Assert.Equal("SELECT * FROM things where x = 1", table.Select("where x = 1", ""));
      Assert.Equal("SELECT * FROM things WHERE(x = 1)", table.Select("WHERE(x = 1)", ""));
      Assert.Equal("SELECT * FROM things ORDER BY Order_By_Me", table.Select("", "Order_By_Me"));
      Assert.Equal("SELECT * FROM things order by x", table.Select("", "order by x"));
      Assert.Contains("WHERE WhereFound = 1", table.CreateDeleteCommand(where: "WhereFound = 1").CommandText);
    }

    [Fact]
    public void Bulk_insert_matches_values_to_columns_by_name() {
      var table = new Probe();
      var rows = new List<object> { Row("A", "a1", "B", "b1"), Row("B", "b2", "A", "a2") };

      var command = table.CreateInsertBatchCommands(rows).Single();

      Assert.Equal("INSERT INTO things (A,B) VALUES (@0,@1),(@2,@3)", command.CommandText);
      Assert.Equal(new object[] { "a1", "b1", "a2", "b2" },
        command.Parameters.Cast<DbParameter>().Select(p => p.Value).ToArray());
    }

    [Fact]
    public void Bulk_insert_refuses_records_with_different_columns() {
      var table = new Probe();
      var rows = new List<object> { Row("A", 1, "B", 2), Row("A", 3, "C", 4) };

      Assert.Throws<InvalidOperationException>(() => table.CreateInsertBatchCommands(rows));
    }

    [Fact]
    public void An_explicit_update_goes_by_the_key_the_object_carries_even_zero() {
      var table = new Probe();

      table.Update(new DbTableBehaviorTests.Thing { Id = 0, Name = "x" });

      Assert.Equal(0, table.UpdatedKey);
    }

    // A subclass may build its connection without the table's connection string.
    class OwnConnectionTable : DBTable {
      public OwnConnectionTable() : base("__none__", "things", "Id") { }
      public readonly FakeConnection Connection = new FakeConnection { ConnectionString = "fake" };
      protected override DbConnection CreateConnection() { return Connection; }
    }

    class FakeConnection : DbConnection {
      public bool Opened;
      public override string ConnectionString { get; set; }
      public override string Database { get { return "fake"; } }
      public override string DataSource { get { return "fake"; } }
      public override string ServerVersion { get { return "0"; } }
      public override ConnectionState State { get { return Opened ? ConnectionState.Open : ConnectionState.Closed; } }
      public override void ChangeDatabase(string databaseName) { }
      public override void Close() { Opened = false; }
      public override void Open() { Opened = true; }
      protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) { throw new NotSupportedException(); }
      protected override DbCommand CreateDbCommand() { throw new NotSupportedException(); }
    }

    [Fact]
    public void A_subclass_that_builds_its_own_connection_needs_no_connection_string() {
      var table = new OwnConnectionTable();

      using (var connection = table.OpenConnection()) {
        Assert.Same(table.Connection, connection);
        Assert.True(table.Connection.Opened);
      }
    }
  }
}
