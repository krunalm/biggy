using System;
using Biggy;
using Biggy.Massive;

namespace Biggy.Integration.Tests {

  // Row type used throughout. Equality is keyed on Identifier (the business
  // key) so MassiveList upsert semantics can be exercised; TransactionId is the
  // database-generated identity.
  public class Transaction {
    public int TransactionId { get; set; }
    public decimal Amount { get; set; }
    public string Comment { get; set; }
    public string Identifier { get; set; }

    public override bool Equals(object obj) {
      var t = obj as Transaction;
      return t != null && this.Identifier == t.Identifier;
    }
    public override int GetHashCode() {
      return Identifier == null ? 0 : Identifier.GetHashCode();
    }
  }

  // Same table, but Amount is nullable so a NULL can be sent to a NOT NULL
  // column to force a mid-batch failure.
  public class LooseTransaction {
    public int TransactionId { get; set; }
    public decimal? Amount { get; set; }
    public string Comment { get; set; }
    public string Identifier { get; set; }
  }

  // Property types deliberately differ from the column types (int / numeric).
  public class WideTransaction {
    public long TransactionId { get; set; }
    public double Amount { get; set; }
    public string Comment { get; set; }
    public string Identifier { get; set; }
  }

  public class CountRow {
    public int Total { get; set; }
  }

  public class Gadget {
    public int Id { get; set; }
    public Guid Token { get; set; }
    public string Name { get; set; }
  }

  // The tables under test are bound to a literal connection string taken from
  // the environment instead of a named entry in App.config.
  public class SqlServerTable : DBTable {
    public SqlServerTable(string connectionString, string tableName, string primaryKeyField, bool pkIsIdentityColumn = true)
      : base("__none__", tableName, primaryKeyField, "", pkIsIdentityColumn) {
      this.ConnectionString = connectionString;
    }
  }

  public class PostgresTable : PGTable {
    public PostgresTable(string connectionString, string tableName, string primaryKeyField, bool pkIsIdentityColumn = true)
      : base("__none__", tableName, primaryKeyField, "", pkIsIdentityColumn) {
      this.ConnectionString = connectionString;
    }
  }

  public class ProviderMassiveList<T> : MassiveList<T> where T : new() {
    // Assigned before the base constructor runs CreateModel().
    [ThreadStatic] static Func<string, string, DBTable> _factory;

    public static ProviderMassiveList<T> Create(Func<string, string, DBTable> factory, string tableName, string primaryKeyName) {
      _factory = factory;
      try {
        return new ProviderMassiveList<T>(tableName, primaryKeyName);
      } finally {
        _factory = null;
      }
    }

    ProviderMassiveList(string tableName, string primaryKeyName) : base("__none__", tableName, primaryKeyName) { }

    protected override DBTable CreateModel(string connectionStringName, string tableName, string primaryKeyName) {
      return _factory(tableName, primaryKeyName);
    }
  }
}
