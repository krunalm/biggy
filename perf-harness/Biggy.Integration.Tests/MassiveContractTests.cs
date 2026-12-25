using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Dynamic;
using System.Linq;
using Biggy;
using Biggy.Massive;
using Xunit;

namespace Biggy.Integration.Tests {

  /// <summary>
  /// Provider-independent contract for DBTable / MassiveList. Each concrete
  /// subclass binds it to one real database; the whole class is skipped when
  /// that provider's connection string is not configured.
  /// </summary>
  public abstract class MassiveContractTests : IDisposable {

    protected abstract string ConnectionString { get; }
    protected abstract DBTable NewTable(string table, string pk);
    protected abstract string CreateTransactionsSql(string table);
    protected abstract string CreateGadgetsSql(string table);
    // A table whose key the caller assigns (not database-generated).
    protected abstract DBTable NewKeyedTable(string table, string pk);
    // The provider's way of delimiting a reserved word used as a column name.
    protected abstract string Quote(string name);

    protected readonly string Table;
    protected readonly string GadgetTable;
    readonly bool _configured;

    protected MassiveContractTests() {
      _configured = !String.IsNullOrWhiteSpace(ConnectionString);
      if (!_configured) return;
      var suffix = Guid.NewGuid().ToString("N").Substring(0, 12);
      Table = "tx_" + suffix;
      GadgetTable = "gd_" + suffix;
      var admin = NewTable(Table, "TransactionId");
      admin.Execute(CreateTransactionsSql(Table));
      admin.Execute(CreateGadgetsSql(GadgetTable));
    }

    public void Dispose() {
      if (!_configured) return;
      var admin = NewTable(Table, "TransactionId");
      admin.Execute("DROP TABLE " + Table);
      admin.Execute("DROP TABLE " + GadgetTable);
    }

    // Without a connection string the tests are skipped, so the suite stays
    // green on a machine with no databases. CI sets BIGGY_TEST_REQUIRE_DATABASES
    // so that a lost connection string fails the run instead of quietly
    // testing nothing.
    void RequireDatabase() {
      if (!_configured && !String.IsNullOrEmpty(Environment.GetEnvironmentVariable("BIGGY_TEST_REQUIRE_DATABASES"))) {
        throw new InvalidOperationException(
          "BIGGY_TEST_REQUIRE_DATABASES is set but no connection string is configured for " + GetType().Name + ".");
      }
      Skip.If(!_configured, "No connection string configured for this provider.");
    }

    DBTable Transactions(string pk = "TransactionId") {
      return NewTable(Table, pk);
    }

    MassiveList<Transaction> NewList(string pk = "TransactionId") {
      return ProviderMassiveList<Transaction>.Create(NewTable, Table, pk);
    }

    List<Transaction> Rows() {
      return Transactions().All<Transaction>(orderBy: "TransactionId").ToList();
    }

    void Seed(int count) {
      var items = Enumerable.Range(1, count)
        .Select(i => new Transaction { Amount = i, Comment = "Transaction no. " + i, Identifier = "AA-" + i })
        .ToList();
      Transactions().BulkInsert(items);
    }

    // Expando keys keep the provider's column casing (PostgreSQL folds to lower).
    static object Field(object expando, string name) {
      var d = (IDictionary<string, object>)expando;
      return d.First(kv => kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    // ---------- keys and column names that are not the common case ----------

    [SkippableFact]
    public void A_guid_key_kept_in_a_text_column_can_be_inserted_found_updated_and_deleted() {
      RequireDatabase();
      var name = "gk_" + Guid.NewGuid().ToString("N").Substring(0, 12);
      var table = NewKeyedTable(name, "id");
      table.Execute("CREATE TABLE " + name + " (id varchar(40) PRIMARY KEY NOT NULL, name varchar(50) NULL)");
      try {
        var key = Guid.NewGuid();
        table.Insert(new { id = key, name = "a" });

        Assert.Equal(1, table.Update(new { name = "b" }, key));
        var found = table.All(where: "id = @0", args: key).Single();
        Assert.Equal("b", Field(found, "name"));
        Assert.Equal(1, table.Delete(key));
        Assert.Equal(0, table.Count());
      } finally {
        table.Execute("DROP TABLE " + name);
      }
    }

    [SkippableFact]
    public void Reserved_word_columns_and_columns_named_like_keywords_work() {
      RequireDatabase();
      var name = "rw_" + Guid.NewGuid().ToString("N").Substring(0, 12);
      var order = Quote("Order");
      var table = NewKeyedTable(name, "id");
      table.Execute("CREATE TABLE " + name + " (id int PRIMARY KEY NOT NULL, " + order + " int NULL, WhereFound varchar(20) NULL)");
      try {
        IDictionary<string, object> row = new ExpandoObject();
        row["id"] = 1;
        row[order] = 1;
        row["WhereFound"] = "x";
        table.Insert(row);

        IDictionary<string, object> change = new ExpandoObject();
        change[order] = 7;
        Assert.Equal(1, table.Update(change, 1));

        dynamic finder = table;
        var first = finder.First(WhereFound: "x");
        Assert.Equal(7, Convert.ToInt32(Field(first, "Order")));
        Assert.Equal(1, Enumerable.Count(finder.FindBy(WhereFound: "x")));
        Assert.Equal(1, table.Count(name, "WhereFound = @0", "x"));
      } finally {
        table.Execute("DROP TABLE " + name);
      }
    }

    // ---------- inserts ----------

    [SkippableFact]
    public void Insert_typed_assigns_the_generated_identity() {
      RequireDatabase();
      var item = new Transaction { Amount = 100, Comment = "I Overspent!", Identifier = "XXX" };

      Transactions().Insert(item);

      Assert.True(item.TransactionId > 0);
      var rows = Rows();
      Assert.Single(rows);
      Assert.Equal(item.TransactionId, rows[0].TransactionId);
      Assert.Equal(100m, rows[0].Amount);
      Assert.Equal("XXX", rows[0].Identifier);
    }

    [SkippableFact]
    public void Insert_twice_assigns_distinct_identities() {
      RequireDatabase();
      var a = new Transaction { Amount = 1, Identifier = "A" };
      var b = new Transaction { Amount = 2, Identifier = "B" };
      var table = Transactions();

      table.Insert(a);
      table.Insert(b);

      Assert.True(a.TransactionId > 0);
      Assert.True(b.TransactionId > a.TransactionId);
    }

    [SkippableFact]
    public void Insert_anonymous_returns_the_generated_identity() {
      RequireDatabase();

      var inserted = Transactions().Insert(new { Amount = 5m, Comment = "anon", Identifier = "YYZ" });

      Assert.True(Convert.ToInt32(Field(inserted, "TransactionId")) > 0);
      Assert.Single(Rows());
    }

    [SkippableFact]
    public void Insert_works_when_the_configured_pk_name_differs_in_case_from_the_property() {
      RequireDatabase();
      var item = new Transaction { Amount = 3, Identifier = "case" };

      Transactions(pk: "transactionid").Insert(item);

      Assert.True(item.TransactionId > 0);
      Assert.Equal(item.TransactionId, Rows().Single().TransactionId);
    }

    [SkippableFact]
    public void Insert_rejects_a_hostile_column_name_instead_of_running_it() {
      RequireDatabase();
      Seed(2);
      var form = new NameValueCollection();
      form.Add("Amount", "1");
      form.Add("Identifier", "form");
      // A form-field NAME that closes the column list, smuggles in a DELETE and
      // then re-opens a column list so the generated statement stays valid SQL.
      form.Add("Comment) VALUES (1, 'pwn', 'pwn'); DELETE FROM " + Table
        + "; INSERT INTO " + Table + " (Amount, Identifier, Comment", "x");

      Assert.ThrowsAny<Exception>(() => Transactions().Insert(form));

      // The injected DELETE must not have run.
      Assert.Equal(new[] { "AA-1", "AA-2" }, Rows().Select(t => t.Identifier));
    }

    // ---------- bulk insert ----------

    [SkippableFact]
    public void BulkInsert_inserts_every_row_across_batch_boundaries() {
      RequireDatabase();

      Seed(2500);

      Assert.Equal(2500, Transactions().Count());
    }

    [SkippableFact]
    public void BulkInsert_of_an_empty_list_is_a_no_op() {
      RequireDatabase();

      var affected = Transactions().BulkInsert(new List<Transaction>());

      Assert.Equal(0, affected);
      Assert.Equal(0, Transactions().Count());
    }

    [SkippableFact]
    public void BulkInsert_is_atomic_when_a_later_batch_fails() {
      RequireDatabase();
      var items = Enumerable.Range(1, 1500)
        .Select(i => new LooseTransaction { Amount = i, Comment = "c", Identifier = "L-" + i })
        .ToList();
      items[1499].Amount = null;   // violates NOT NULL in the last batch

      Assert.ThrowsAny<Exception>(() => Transactions().BulkInsert(items));

      Assert.Equal(0, Transactions().Count());
    }

    // ---------- reads ----------

    [SkippableFact]
    public void Typed_read_maps_a_database_NULL_to_null() {
      RequireDatabase();
      Transactions().Execute("INSERT INTO " + Table + " (Amount, Comment, Identifier) VALUES (1, NULL, NULL)");

      var row = Rows().Single();

      Assert.Null(row.Comment);
      Assert.Null(row.Identifier);
      Assert.Equal(1m, row.Amount);
    }

    [SkippableFact]
    public void Typed_read_converts_between_compatible_numeric_types() {
      RequireDatabase();
      Seed(3);

      var wide = Transactions().All<WideTransaction>(orderBy: "TransactionId").ToList();
      var count = Transactions().Query<CountRow>("SELECT COUNT(*) AS Total FROM " + Table).Single();

      Assert.Equal(3, wide.Count);
      Assert.Equal(2.0, wide[1].Amount);
      Assert.True(wide[1].TransactionId > 0);
      Assert.Equal(3, count.Total);
    }

    [SkippableFact]
    public void Dynamic_read_tolerates_duplicate_column_names() {
      RequireDatabase();
      Seed(1);

      var rows = Transactions().Query("SELECT TransactionId, TransactionId FROM " + Table).ToList();

      Assert.Single(rows);
    }

    [SkippableFact]
    public void Find_returns_the_row_with_that_key_typed_and_dynamic() {
      RequireDatabase();
      Seed(5);
      var id = Rows()[2].TransactionId;
      var table = Transactions();

      var typed = table.Find<Transaction>(id);
      var dyn = table.Find(id);

      Assert.Equal("AA-3", typed.Identifier);
      Assert.Equal("AA-3", (string)Field(dyn, "Identifier"));
      Assert.Null(table.Find<Transaction>(-1));
    }

    [SkippableFact]
    public void FirstOrDefault_filters_typed_and_dynamic() {
      RequireDatabase();
      Seed(5);
      var table = Transactions();

      var typed = table.FirstOrDefault<Transaction>("Identifier = @0", "AA-4");
      var dyn = table.FirstOrDefault("Identifier = @0", "AA-4");

      Assert.Equal(4m, typed.Amount);
      Assert.Equal("AA-4", (string)Field(dyn, "Identifier"));
    }

    [SkippableFact]
    public void All_honours_where_order_and_limit_in_every_spelling() {
      RequireDatabase();
      Seed(10);
      var table = Transactions();

      var limited = table.All<Transaction>(orderBy: "TransactionId", limit: 3).ToList();
      var bare = table.All<Transaction>(where: "Amount > @0", orderBy: "Amount DESC", args: new object[] { 7 }).ToList();
      var prefixed = table.All<Transaction>(where: "WHERE Amount > @0", orderBy: "ORDER BY Amount DESC", args: new object[] { 7 }).ToList();

      Assert.Equal(new[] { "AA-1", "AA-2", "AA-3" }, limited.Select(t => t.Identifier));
      Assert.Equal(new[] { "AA-10", "AA-9", "AA-8" }, bare.Select(t => t.Identifier));
      Assert.Equal(new[] { "AA-10", "AA-9", "AA-8" }, prefixed.Select(t => t.Identifier));
    }

    [SkippableFact]
    public void All_accepts_braces_in_the_where_clause() {
      RequireDatabase();
      Transactions().Insert(new Transaction { Amount = 1, Identifier = "{curly}" });

      var rows = Transactions().All<Transaction>(where: "Identifier = '{curly}'").ToList();

      Assert.Single(rows);
    }

    [SkippableFact]
    public void Count_returns_an_int_with_and_without_a_filter() {
      RequireDatabase();
      Seed(4);
      var table = Transactions();

      Assert.Equal(4, table.Count());
      Assert.Equal(1, table.Count(Table, "WHERE Identifier = @0", "AA-2"));
    }

    [SkippableFact]
    public void Dynamic_finders_work() {
      RequireDatabase();
      Seed(5);
      dynamic table = Transactions();

      var first = table.First(Identifier: "AA-2");
      var last = table.Last();
      var many = ((IEnumerable<dynamic>)table.FindBy(Identifier: "AA-3")).ToList();
      var count = table.Count(Identifier: "AA-4");

      Assert.Equal("AA-2", (string)Field(first, "Identifier"));
      Assert.Equal("AA-5", (string)Field(last, "Identifier"));
      Assert.Single(many);
      Assert.Equal(1, Convert.ToInt32(count));
    }

    [SkippableFact]
    public void Guid_values_round_trip() {
      RequireDatabase();
      var token = Guid.NewGuid();
      var gadgets = NewTable(GadgetTable, "Id");
      var gadget = new Gadget { Token = token, Name = "g" };

      gadgets.Insert(gadget);
      var byKey = gadgets.Find<Gadget>(gadget.Id);
      var byToken = gadgets.FirstOrDefault<Gadget>("Token = @0", token);

      Assert.Equal(token, byKey.Token);
      Assert.Equal(gadget.Id, byToken.Id);
    }

    // ---------- updates / deletes ----------

    [SkippableFact]
    public void Update_typed_persists_changes_including_a_new_null() {
      RequireDatabase();
      var item = new Transaction { Amount = 1, Comment = "to be cleared", Identifier = "U" };
      var table = Transactions();
      table.Insert(item);

      item.Identifier = "U2";
      item.Comment = null;
      var affected = table.Update(item);

      var row = Rows().Single();
      Assert.Equal(1, affected);
      Assert.Equal("U2", row.Identifier);
      Assert.Null(row.Comment);
    }

    [SkippableFact]
    public void Update_partial_anonymous_object_touches_only_named_columns() {
      RequireDatabase();
      var item = new Transaction { Amount = 9, Comment = "keep", Identifier = "P" };
      var table = Transactions();
      table.Insert(item);

      table.Update(new { Identifier = "P2" }, item.TransactionId);

      var row = Rows().Single();
      Assert.Equal("P2", row.Identifier);
      Assert.Equal("keep", row.Comment);
      Assert.Equal(9m, row.Amount);
    }

    [SkippableFact]
    public void Delete_removes_only_the_keyed_row() {
      RequireDatabase();
      Seed(3);
      var id = Rows()[1].TransactionId;

      var affected = Transactions().Delete(id);

      Assert.Equal(1, affected);
      Assert.Equal(new[] { "AA-1", "AA-3" }, Rows().Select(t => t.Identifier));
    }

    [SkippableFact]
    public void Delete_with_a_null_key_refuses_instead_of_emptying_the_table() {
      RequireDatabase();
      Seed(3);

      Assert.ThrowsAny<Exception>(() => Transactions().Delete(null));

      Assert.Equal(3, Rows().Count);
    }

    [SkippableFact]
    public void Save_inserts_new_objects_and_updates_existing_ones() {
      RequireDatabase();
      var table = Transactions();

      table.Save(new Transaction { Amount = 1, Identifier = "S1" }, new Transaction { Amount = 2, Identifier = "S2" });
      var rows = Rows();
      Assert.Equal(2, rows.Count);

      rows[0].Identifier = "S1-changed";
      table.Save(rows[0]);

      Assert.Equal(new[] { "S1-changed", "S2" }, Rows().Select(t => t.Identifier));
    }

    // ---------- MassiveList ----------

    [SkippableFact]
    public void List_add_inserts_and_loads_back() {
      RequireDatabase();
      var list = NewList();

      list.Add(new Transaction { Amount = 1, Identifier = "A" });
      list.Add(new Transaction { Amount = 2, Identifier = "B" });

      Assert.Equal(2, list.Count);
      Assert.All(list, t => Assert.True(t.TransactionId > 0));
      Assert.Equal(new[] { "A", "B" }, NewList().Select(t => t.Identifier));
    }

    [SkippableFact]
    public void List_add_of_an_equal_item_updates_the_database_row() {
      RequireDatabase();
      var list = NewList();
      list.Add(new Transaction { Amount = 1, Comment = "first", Identifier = "X" });

      list.Add(new Transaction { Amount = 2, Comment = "second", Identifier = "X" });

      var rows = Rows();
      Assert.Single(list);
      Assert.Single(rows);
      Assert.Equal("second", rows[0].Comment);
      Assert.Equal(2m, rows[0].Amount);
      Assert.Equal(rows[0].TransactionId, list.Single().TransactionId);
    }

    [SkippableFact]
    public void List_update_of_an_unknown_item_inserts_exactly_once() {
      RequireDatabase();
      var list = NewList();

      list.Update(new Transaction { Amount = 1, Identifier = "NEW" });

      Assert.Single(list);
      Assert.Single(Rows());
    }

    [SkippableFact]
    public void List_remove_deletes_the_matching_row_even_without_its_key() {
      RequireDatabase();
      Seed(3);
      var list = NewList();

      var removed = list.Remove(new Transaction { Identifier = "AA-2" });

      Assert.True(removed);
      Assert.Equal(2, list.Count);
      Assert.Equal(new[] { "AA-1", "AA-3" }, Rows().Select(t => t.Identifier));
    }

    [SkippableFact]
    public void List_remove_of_an_unknown_item_changes_nothing() {
      RequireDatabase();
      Seed(3);
      var list = NewList();

      var removed = list.Remove(new Transaction { Identifier = "nope" });

      Assert.False(removed);
      Assert.Equal(3, list.Count);
      Assert.Equal(3, Rows().Count);
    }

    [SkippableFact]
    public void List_works_when_the_pk_name_differs_in_case_from_the_property() {
      RequireDatabase();
      var list = NewList(pk: "transactionid");
      list.Add(new Transaction { Amount = 1, Identifier = "A" });
      list.Add(new Transaction { Amount = 2, Identifier = "B" });
      list.Add(new Transaction { Amount = 3, Identifier = "C" });

      list.Remove(list.First(t => t.Identifier == "B"));

      Assert.Equal(new[] { "A", "C" }, Rows().Select(t => t.Identifier));
    }

    [SkippableFact]
    public void List_addrange_clear_and_reload() {
      RequireDatabase();
      var list = NewList();
      var batch = Enumerable.Range(1, 50)
        .Select(i => new Transaction { Amount = i, Identifier = "R-" + i })
        .ToList();

      var affected = list.AddRange(batch);
      Assert.Equal(50, affected);
      Assert.Equal(50, list.Count);
      Assert.All(list, t => Assert.True(t.TransactionId > 0));

      list.Clear();
      Assert.Empty(list);
      Assert.Equal(0, Transactions().Count());

      Assert.Equal(0, list.AddRange(new List<Transaction>()));
    }
  }

  public class SqlServerMassiveTests : MassiveContractTests {
    protected override string ConnectionString {
      get { return Environment.GetEnvironmentVariable("BIGGY_TEST_SQLSERVER"); }
    }
    protected override DBTable NewTable(string table, string pk) {
      return new SqlServerTable(ConnectionString, table, pk);
    }
    protected override DBTable NewKeyedTable(string table, string pk) {
      return new SqlServerTable(ConnectionString, table, pk, pkIsIdentityColumn: false);
    }
    protected override string Quote(string name) {
      return "[" + name + "]";
    }
    protected override string CreateTransactionsSql(string table) {
      return "CREATE TABLE " + table + " (TransactionId int IDENTITY(1,1) PRIMARY KEY NOT NULL, "
        + "Amount money NOT NULL, Comment nvarchar(max) NULL, Identifier nvarchar(200) NULL)";
    }
    protected override string CreateGadgetsSql(string table) {
      return "CREATE TABLE " + table + " (Id int IDENTITY(1,1) PRIMARY KEY NOT NULL, "
        + "Token uniqueidentifier NOT NULL, Name nvarchar(200) NULL)";
    }
  }

  public class PostgresMassiveTests : MassiveContractTests {
    protected override string ConnectionString {
      get { return Environment.GetEnvironmentVariable("BIGGY_TEST_POSTGRES"); }
    }
    protected override DBTable NewTable(string table, string pk) {
      return new PostgresTable(ConnectionString, table, pk);
    }
    protected override DBTable NewKeyedTable(string table, string pk) {
      return new PostgresTable(ConnectionString, table, pk, pkIsIdentityColumn: false);
    }
    protected override string Quote(string name) {
      return "\"" + name + "\"";
    }
    protected override string CreateTransactionsSql(string table) {
      return "CREATE TABLE " + table + " (transactionid serial PRIMARY KEY, "
        + "amount numeric(18,2) NOT NULL, comment text NULL, identifier text NULL)";
    }
    protected override string CreateGadgetsSql(string table) {
      return "CREATE TABLE " + table + " (id serial PRIMARY KEY, token uuid NOT NULL, name text NULL)";
    }
  }
}
