using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Data.Common;
using System.Dynamic;
using System.Linq;
using Biggy.Massive;
using Xunit;

namespace Biggy.MassiveList.Characterization {

  // DBTable behavior that needs no database: key detection, command building,
  // column-name validation, connection-string handling and the validators.
  public class DbTableBehaviorTests {

    public class Thing {
      public int Id { get; set; }
      public string Name { get; set; }
      public string Note { get; set; }
    }

    class Probe : DBTable {
      public Probe(string connection, string pk = "Id", bool identity = true)
        : base(connection, "things", pk, "", identity) { }
      public string ResolvedConnectionString { get { return ConnectionString; } }
    }

    static DBTable Table(string pk = "Id", bool identity = true) {
      return new DBTable("__none__", "things", pk, "", identity);
    }

    // ---------- primary keys (BUG-08, BUG-09) ----------

    [Fact]
    public void Primary_key_is_found_whatever_the_case_of_the_configured_name() {
      var table = Table(pk: "id");
      var thing = new Thing { Id = 7 };

      Assert.True(table.HasPrimaryKey(thing));
      Assert.Equal(7, table.GetPrimaryKey(thing));
      Assert.False(table.HasPrimaryKey(new { Name = "no key" }));
      Assert.Null(table.GetPrimaryKey(new { Name = "no key" }));
    }

    [Fact]
    public void IsKeySet_treats_unset_identity_values_as_no_key() {
      var identity = Table();
      var natural = Table(identity: false);

      Assert.False(identity.IsKeySet(null));
      Assert.False(identity.IsKeySet(DBNull.Value));
      Assert.False(identity.IsKeySet(0));
      Assert.False(identity.IsKeySet(0L));
      Assert.False(identity.IsKeySet(""));
      Assert.False(identity.IsKeySet(Guid.Empty));
      Assert.True(identity.IsKeySet(5));
      Assert.True(identity.IsKeySet("ABC"));
      Assert.True(identity.IsKeySet(Guid.NewGuid()));
      // With a caller-assigned key, zero is a legitimate value.
      Assert.True(natural.IsKeySet(0));
    }

    [Fact]
    public void BuildCommands_inserts_unsaved_objects_and_updates_saved_ones() {
      var table = Table();

      var commands = table.BuildCommands(
        new Thing { Name = "new" },
        new Thing { Id = 3, Name = "existing" },
        new { Name = "anonymous, no key" });

      Assert.StartsWith("INSERT INTO things", commands[0].CommandText);
      Assert.StartsWith("UPDATE things", commands[1].CommandText);
      Assert.StartsWith("INSERT INTO things", commands[2].CommandText);
    }

    [Fact]
    public void Update_without_a_key_value_is_refused() {
      var table = Table();

      Assert.Throws<InvalidOperationException>(() => table.Update(new Thing { Name = "unsaved" }));
      Assert.Throws<ArgumentNullException>(() => table.Update(new Thing { Name = "x" }, null));
    }

    // ---------- command building ----------

    [Fact]
    public void Insert_command_omits_the_identity_key_whatever_its_case() {
      var table = Table(pk: "ID");

      var cmd = table.CreateInsertCommand(new Thing { Id = 9, Name = "n", Note = null }.ToExpandoForTest());

      Assert.Equal("INSERT INTO things (Name,Note) \r\n VALUES (@0,@1)", cmd.CommandText);
      Assert.Equal(2, cmd.Parameters.Count);
      Assert.Equal(DBNull.Value, cmd.Parameters[1].Value);
    }

    [Fact]
    public void Insert_command_keeps_a_caller_assigned_key() {
      var table = Table(identity: false);

      var cmd = table.CreateInsertCommand(new Thing { Id = 9, Name = "n" }.ToExpandoForTest());

      Assert.Equal("INSERT INTO things (Id,Name,Note) \r\n VALUES (@0,@1,@2)", cmd.CommandText);
    }

    [Fact]
    public void Update_command_writes_nulls_and_never_sets_the_key() {
      var table = Table(pk: "id");

      var cmd = table.CreateUpdateCommand(new Thing { Id = 9, Name = "n", Note = null }.ToExpandoForTest(), 9);

      Assert.Equal("UPDATE things SET Name = @0, \r\nNote = @1 WHERE id = @2", cmd.CommandText);
      Assert.Equal(3, cmd.Parameters.Count);
      Assert.Equal(DBNull.Value, cmd.Parameters[1].Value);   // BUG-16: null is written
      Assert.Equal(9, cmd.Parameters[2].Value);
    }

    [Fact]
    public void Batch_insert_commands_respect_the_parameter_and_row_limits() {
      var table = Table();
      var many = Enumerable.Range(1, 2500).Select(i => new Thing { Name = "n" + i, Note = "x" }).ToList();

      var commands = table.CreateInsertBatchCommands(many);

      Assert.Equal(2500, commands.Sum(c => c.Parameters.Count) / 2);
      Assert.All(commands, c => {
        Assert.True(c.Parameters.Count < 2100);
        Assert.True(c.Parameters.Count / 2 <= 1000);
        Assert.StartsWith("INSERT INTO things (Name,Note) VALUES (@0,@1)", c.CommandText);
        Assert.EndsWith(")", c.CommandText);
      });
      Assert.Empty(table.CreateInsertBatchCommands(new List<Thing>()));
    }

    // ---------- SQL injection via column names (SEC-01) ----------

    [Theory]
    [InlineData("Name) VALUES ('x'); DROP TABLE things; --")]
    [InlineData("Name = 'x' --")]
    [InlineData("a b")]
    [InlineData("a;b")]
    [InlineData("1abc")]
    [InlineData("")]
    public void Unsafe_column_names_are_rejected_everywhere(string hostile) {
      var table = Table();
      var form = new NameValueCollection { { "Name", "ok" }, { hostile, "x" } };
      IDictionary<string, object> expando = new ExpandoObject();
      expando["Name"] = "ok";
      expando[hostile] = "x";

      Assert.Throws<InvalidOperationException>(() => table.BuildCommands(form));
      Assert.Throws<InvalidOperationException>(() => table.CreateInsertCommand(expando));
      Assert.Throws<InvalidOperationException>(() => table.CreateUpdateCommand(expando, 1));
      Assert.Throws<InvalidOperationException>(() => table.CreateInsertBatchCommands(new List<object> { expando }));
    }

    [Fact]
    public void Ordinary_and_unicode_identifiers_are_accepted() {
      var table = Table();
      IDictionary<string, object> expando = new ExpandoObject();
      expando["first_name"] = "a";
      expando["Größe"] = 1;
      expando["_x9"] = 2;

      var cmd = table.CreateInsertCommand(expando);

      Assert.Contains("(first_name,Größe,_x9)", cmd.CommandText);
    }

    // ---------- deletes (BUG-01) ----------

    [Fact]
    public void Delete_with_a_null_key_is_refused_before_any_sql_is_built() {
      Assert.Throws<ArgumentNullException>(() => Table().Delete(null));
    }

    [Fact]
    public void Delete_command_shapes() {
      var table = Table();

      Assert.Equal("DELETE FROM things WHERE Id=@0", table.CreateDeleteCommand(key: 4).CommandText);
      Assert.Equal("DELETE FROM things WHERE Name = @0", table.CreateDeleteCommand(where: "Name = @0", args: "x").CommandText);
      Assert.Equal("DELETE FROM things ", table.CreateDeleteCommand().CommandText);
    }

    // ---------- connection strings (CQ-01) ----------

    [Fact]
    public void A_literal_connection_string_is_accepted_in_place_of_a_name() {
      var probe = new Probe("Server=example;Database=db;User Id=u;Password=p");

      Assert.Equal("Server=example;Database=db;User Id=u;Password=p", probe.ResolvedConnectionString);
    }

    [Fact]
    public void Opening_without_a_connection_string_says_which_name_is_missing() {
      var ex = Assert.Throws<InvalidOperationException>(() => Table().OpenConnection());

      Assert.Contains("__none__", ex.Message);
    }

    // ---------- validators (BUG-19) ----------

    [Fact]
    public void Validators_report_null_once_and_do_not_throw() {
      var table = Table();

      table.ValidatesPresenceOf(null);
      table.ValidatesNumericalityOf(null);
      table.ValidateIsCurrency(null);

      Assert.Equal(new[] { "Required", "Should be a number", "Should be money" }, table.Errors);
    }

    [Fact]
    public void Validators_accept_good_values_and_reject_bad_ones() {
      var table = Table();

      table.ValidatesPresenceOf("x");
      table.ValidatesNumericalityOf(12);
      table.ValidatesNumericalityOf(1.5f);
      table.ValidatesNumericalityOf((byte)1);
      table.ValidateIsCurrency(12.5m);
      table.ValidateIsCurrency(decimal.MinValue);
      Assert.Empty(table.Errors);

      table.ValidatesPresenceOf("");
      table.ValidatesNumericalityOf("12");
      table.ValidateIsCurrency("twelve");
      Assert.Equal(3, table.Errors.Count);
    }
  }

  static class TestExpando {
    public static ExpandoObject ToExpandoForTest(this object o) {
      return Biggy.Extensions.ObjectExtensions.ToExpando(o);
    }
  }
}
