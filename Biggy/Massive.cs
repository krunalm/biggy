using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Configuration;
using System.Data;
using System.Data.Common;
using System.Dynamic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Data.SqlClient;
using System.Text.RegularExpressions;
using Biggy.Extensions;

namespace Biggy.Massive
{

  /// <summary>
  /// A class that wraps your database table in Dynamic Funtime.
  ///
  /// SQL safety: values always travel as parameters, and column names taken from
  /// the objects you pass in are validated before they reach a statement. The
  /// table name, primary key name and the <c>where</c>, <c>orderBy</c> and
  /// <c>columns</c> arguments are raw SQL fragments supplied by your code -
  /// never build them from user input.
  /// </summary>
  public class DBTable : DynamicObject {

    protected string ConnectionString;
    readonly string _connectionStringName;

    // Column names come from object property names / dictionary keys, which may
    // originate outside the program (e.g. a posted form), so only identifiers
    // are allowed through to SQL text: a plain name, or one delimited as
    // [name] or "name" (for reserved words and case-sensitive columns). A
    // delimited name cannot contain its own delimiter, so it cannot end early.
    static readonly Regex _columnName = new Regex(
      @"^(?:[\p{L}_][\p{L}\p{Nd}_]*|\[[^\[\]]+\]|""[^""]+"")$", RegexOptions.CultureInvariant);

    public static DBTable Open(string connectionStringName) {
      dynamic dm = new DBTable(connectionStringName);
      return dm;
    }

    /// <param name="connectionStringName">
    /// The name of a connection string in the application's configuration file,
    /// or a literal connection string (anything containing '=' that is not a
    /// configured name).
    /// </param>
    public DBTable(string connectionStringName, string tableName = "",
      string primaryKeyField = "", string descriptorField = "", bool pkIsIdentityColumn = true)
    {
      TableName = string.IsNullOrEmpty(tableName) ? this.GetType().Name : tableName;
      PrimaryKeyField = string.IsNullOrEmpty(primaryKeyField) ? "ID" : primaryKeyField;
      DescriptorField = descriptorField;
      PkIsIdentityColumn = pkIsIdentityColumn;
      _connectionStringName = connectionStringName;
      // Null-safe so a subclass (e.g. an in-memory model in tests) can be built
      // without a configured connection string; OpenConnection() reports the
      // missing configuration when a connection is actually needed.
      var connSetting = string.IsNullOrEmpty(connectionStringName)
        ? null
        : ConfigurationManager.ConnectionStrings[connectionStringName];
      if (connSetting != null) {
        ConnectionString = connSetting.ConnectionString;
      } else if (connectionStringName != null && connectionStringName.IndexOf('=') >= 0) {
        ConnectionString = connectionStringName;
      }
    }

    /// <summary>
    /// Conventionally introspects the object passed in for a field that
    /// looks like a PK. If you've named your PrimaryKeyField, this becomes easy.
    /// The name is matched ignoring case.
    /// </summary>
    public virtual bool HasPrimaryKey(object o)
    {
      object ignored;
      return ObjectExtensions.TryGetMember(o, PrimaryKeyField, out ignored);
    }

    /// <summary>
    /// If the object passed in has a property with the same name as your PrimaryKeyField
    /// it is returned here.
    /// </summary>
    public virtual object GetPrimaryKey(object o)
    {
      object result;
      ObjectExtensions.TryGetMember(o, PrimaryKeyField, out result);
      return result;
    }

    /// <summary>
    /// True when a key value identifies a stored row: not null, not empty and,
    /// for database-generated (identity) keys, not zero. An object whose key is
    /// not set has not been saved yet.
    /// </summary>
    public virtual bool IsKeySet(object key) {
      if (key == null || key is DBNull) return false;
      var text = key as string;
      if (text != null) return text.Length > 0;
      if (key is Guid) return (Guid)key != Guid.Empty;
      if (PkIsIdentityColumn && IsNumeric(key)) {
        return Convert.ToDecimal(key, CultureInfo.InvariantCulture) != 0m;
      }
      return true;
    }

    // True when a key carries any value at all. Weaker than IsKeySet: it lets
    // 0 through, for a row that really is stored under key 0.
    internal static bool HasKeyValue(object key) {
      return key != null && !(key is DBNull) && !(key is string && ((string)key).Length == 0);
    }

    // True when sql begins with the keyword itself - "where x = 1" but not a
    // condition on a column that merely starts with it, like "WhereFound = 1".
    static bool StartsWithKeyword(string sql, string keyword) {
      if (!sql.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)) return false;
      if (sql.Length == keyword.Length) return true;
      var next = sql[keyword.Length];
      return !char.IsLetterOrDigit(next) && next != '_';
    }

    static bool IsNumeric(object value) {
      switch (Type.GetTypeCode(value.GetType())) {
        case TypeCode.Byte:
        case TypeCode.SByte:
        case TypeCode.Int16:
        case TypeCode.UInt16:
        case TypeCode.Int32:
        case TypeCode.UInt32:
        case TypeCode.Int64:
        case TypeCode.UInt64:
        case TypeCode.Single:
        case TypeCode.Double:
        case TypeCode.Decimal:
          return true;
        default:
          return false;
      }
    }

    public virtual string PrimaryKeyField { get; set; }
    public virtual bool PkIsIdentityColumn { get; set; }
    public virtual string TableName { get; set; }
    public string DescriptorField { get; protected set; }

    bool IsPrimaryKeyColumn(string name) {
      return name != null && name.Equals(PrimaryKeyField, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Throws unless the name is an identifier (plain, [bracketed] or
    /// "quoted"). Called for every column name taken from an object before it
    /// is written into a statement.
    /// </summary>
    protected virtual void EnsureColumnName(string name) {
      if (name == null || !_columnName.IsMatch(name)) {
        throw new InvalidOperationException(
          "'" + name + "' is not a valid column name. Use letters, digits and underscores, or delimit the name as [name] or \"name\".");
      }
    }

    /// <summary>
    /// Enumerates the reader yielding the result - thanks to Jeroen Haegebaert
    /// </summary>
    public virtual IEnumerable<T> Query<T>(string sql, params object[] args) where T : new() {
      using (var conn = OpenConnection())
      using (var cmd = CreateCommand(sql, conn, args))
      using (var rdr = cmd.ExecuteReader()) {
        var map = rdr.CreateMapper<T>();
        while (rdr.Read()) {
          yield return map(rdr);
        }
      }
    }

    public virtual IEnumerable<T> Query<T>(string sql, DbConnection connection, params object[] args) where T : new() {
      using (var cmd = CreateCommand(sql, connection, args))
      using (var rdr = cmd.ExecuteReader()) {
        var map = rdr.CreateMapper<T>();
        while (rdr.Read()) {
          yield return map(rdr);
        }
      }
    }

    /// <summary>
    /// Enumerates the reader yielding the result - thanks to Jeroen Haegebaert
    /// </summary>
    public virtual IEnumerable<dynamic> Query(string sql, params object[] args) {
      using (var conn = OpenConnection())
      using (var cmd = CreateCommand(sql, conn, args))
      using (var rdr = cmd.ExecuteReader()) {
        while (rdr.Read()) {
          yield return rdr.RecordToExpando();
        }
      }
    }

    public virtual IEnumerable<dynamic> Query(string sql, DbConnection connection, params object[] args) {
      using (var cmd = CreateCommand(sql, connection, args))
      using (var rdr = cmd.ExecuteReader()) {
        while (rdr.Read()) {
          yield return rdr.RecordToExpando();
        }
      }
    }

    /// <summary>
    /// Returns a single result
    /// </summary>
    public virtual object Scalar(string sql, params object[] args) {
      using (var conn = OpenConnection())
      using (var cmd = CreateCommand(sql, conn, args)) {
        return cmd.ExecuteScalar();
      }
    }

    /// <summary>
    /// Creates a DBCommand that you can use for loving your database.
    /// </summary>
    public virtual DbCommand CreateCommand(string sql, DbConnection conn, params object[] args) {
      // Several callers (CreateInsertCommand/CreateUpdateCommand/CreateDeleteCommand/
      // CreateInsertBatchCommands) build a command up front with conn == null and
      // set Connection later. When no connection is supplied, create the command
      // from an UNOPENED, provider-correct connection (no database round trip)
      // and leave its Connection null for the caller to assign.
      DbCommand result;
      if (conn != null) {
        result = conn.CreateCommand();
      } else {
        using (var factory = CreateConnection()) {
          result = factory.CreateCommand();
        }
      }
      result.Connection = conn;
      result.CommandText = sql;
      if (args != null) {
        foreach (var arg in args) {
          AddParameter(result, arg);
        }
      }
      return result;
    }

    /// <summary>
    /// Adds the next positional parameter (@0, @1, ...) to a command. Provider
    /// subclasses override this where a value needs provider-specific typing.
    /// </summary>
    protected virtual void AddParameter(DbCommand cmd, object value) {
      cmd.AddParam(value);
    }

    /// <summary>
    /// Returns an OpenConnection
    /// </summary>
    public virtual DbConnection OpenConnection() {
      var result = CreateConnection();
      // A subclass may build its connection some other way, so only complain
      // when the connection really has nothing to connect with.
      if (string.IsNullOrEmpty(this.ConnectionString) && string.IsNullOrEmpty(result.ConnectionString)) {
        result.Dispose();
        throw new InvalidOperationException(
          "No connection string is available for '" + _connectionStringName + "'. Pass the name of a "
          + "connection string from the application's configuration file, or a literal connection string.");
      }
      try {
        result.Open();
      } catch {
        result.Dispose();
        throw;
      }
      return result;
    }

    /// <summary>
    /// Creates a new, unopened provider connection. Overridden by provider
    /// subclasses (e.g. PGTable) so command/connection creation stays
    /// provider-correct.
    /// </summary>
    protected virtual DbConnection CreateConnection() {
      //hard-code this, the overrides for PG etc will reset this.
      return new SqlConnection(this.ConnectionString);
    }

    /// <summary>
    /// Builds a set of Insert and Update commands based on the passed-on objects.
    /// These objects can be POCOs, Anonymous, NameValueCollections, or Expandos.
    /// Objects carrying a primary key value (see <see cref="IsKeySet"/>) become
    /// UPDATEs; everything else becomes an INSERT.
    /// </summary>
    public virtual List<DbCommand> BuildCommands(params object[] things) {
      var commands = new List<DbCommand>();
      foreach (var item in things) {
        var key = GetPrimaryKey(item);
        if (IsKeySet(key)) {
          commands.Add(CreateUpdateCommand(item.ToExpando(), key));
        } else {
          commands.Add(CreateInsertCommand(item.ToExpando()));
        }
      }
      return commands;
    }

    public virtual int Execute(DbCommand command) {
      return Execute(new DbCommand[] { command });
    }

    public virtual int Execute(string sql, params object[] args) {
      using (var command = CreateCommand(sql, null, args)) {
        return Execute(command);
      }
    }

    /// <summary>
    /// Executes a series of DBCommands in a transaction
    /// </summary>
    public virtual int Execute(IEnumerable<DbCommand> commands) {
      var result = 0;
      using (var conn = OpenConnection()) {
        using (var tx = conn.BeginTransaction()) {
          foreach (var cmd in commands) {
            cmd.Connection = conn;
            cmd.Transaction = tx;
            result += cmd.ExecuteNonQuery();
          }
          tx.Commit();
        }
      }
      return result;
    }

    int ExecuteAndDispose(List<DbCommand> commands) {
      try {
        return Execute(commands);
      } finally {
        foreach (var command in commands) {
          command.Dispose();
        }
      }
    }

    /// <summary>
    /// Returns all records complying with the passed-in WHERE clause and arguments,
    /// ordered as specified, limited (TOP) by limit.
    /// </summary>
    public virtual IEnumerable<dynamic> All(string where = "", string orderBy = "", int limit = 0, string columns = "*", params object[] args) {
      string sql = BuildSelect(where, orderBy, limit);
      return Query(string.Format(sql, columns, TableName), args);
    }

    public virtual IEnumerable<T> All<T>(string where = "", string orderBy = "", int limit = 0, string columns = "*", params object[] args) where T : new() {
      string sql = BuildSelect(where, orderBy, limit);
      return Query<T>(string.Format(sql, columns, TableName), args);
    }

    /// <summary>
    /// Builds a SELECT as a format string: {0} is the column list and {1} the
    /// table name. Override to change how the row limit is expressed.
    /// </summary>
    protected virtual string BuildSelect(string where, string orderBy, int limit) {
      string sql = limit > 0 ? "SELECT TOP " + limit + " {0} FROM {1}" : "SELECT {0} FROM {1}";
      return sql + BuildWhereAndOrderBy(where, orderBy);
    }

    /// <summary>
    /// Returns " WHERE ... ORDER BY ..." for the given fragments (either may
    /// already carry its keyword), escaped for use inside a format string.
    /// </summary>
    protected static string BuildWhereAndOrderBy(string where, string orderBy) {
      var sql = new StringBuilder();
      if (!string.IsNullOrWhiteSpace(where)) {
        var clause = where.Trim();
        sql.Append(StartsWithKeyword(clause, "where") ? " " : " WHERE ").Append(clause);
      }
      if (!string.IsNullOrWhiteSpace(orderBy)) {
        var clause = orderBy.Trim();
        sql.Append(StartsWithKeyword(clause, "order by") ? " " : " ORDER BY ").Append(clause);
      }
      // The result is later passed through string.Format.
      return sql.ToString().Replace("{", "{{").Replace("}", "}}");
    }

    string SelectSql(string where, string orderBy, int limit, string columns) {
      return string.Format(BuildSelect(where, orderBy, limit), columns, TableName);
    }

    /// <summary>
    /// Returns a single row from the database
    /// </summary>
    public virtual T FirstOrDefault<T>(string where, params object[] args) where T: new() {
      return Query<T>(SelectSql(where, "", 1, "*"), args).FirstOrDefault();
    }

    /// <summary>
    /// Returns a single row from the database
    /// </summary>
    public virtual T Find<T>(object key) where T : new() {
      return Query<T>(SelectSql(PrimaryKeyField + " = @0", "", 1, "*"), key).FirstOrDefault();
    }

    /// <summary>
    /// Returns a single row from the database
    /// </summary>
    public virtual dynamic FirstOrDefault(string where, params object[] args) {
      return Query(SelectSql(where, "", 1, "*"), args).FirstOrDefault();
    }

    /// <summary>
    /// Returns a single row from the database
    /// </summary>
    public virtual dynamic Find(object key) {
      return Query(SelectSql(PrimaryKeyField + " = @0", "", 1, "*"), key).FirstOrDefault();
    }

    /// <summary>
    /// This will return an Expando as a Dictionary
    /// </summary>
    public virtual IDictionary<string, object> ItemAsDictionary(ExpandoObject item){
      return (IDictionary<string, object>)item;
    }

    //Checks to see if a key is present based on the passed-in value
    public virtual bool ItemContainsKey(string key, ExpandoObject item) {
      var dc = ItemAsDictionary(item);
      return dc.ContainsKey(key);
    }

    /// <summary>
    /// Executes a set of objects as Insert or Update commands based on their property settings, within a transaction.
    /// These objects can be POCOs, Anonymous, NameValueCollections, or Expandos. Objects
    /// with a primary key value will be saved as UPDATEs, the rest as INSERTs.
    /// </summary>
    public virtual int Save(params object[] things) {
      foreach (var item in things) {
        if (!IsValid(item)) {
          throw new InvalidOperationException("Can't save this item: " + String.Join("; ", Errors.ToArray()));
        }
      }
      return ExecuteAndDispose(BuildCommands(things));
    }

    public virtual DbCommand CreateInsertCommand(dynamic expando) {
      var settings = (IDictionary<string, object>)expando;
      var sbKeys = new StringBuilder();
      var sbVals = new StringBuilder();
      var stub = "INSERT INTO {0} ({1}) \r\n VALUES ({2})";
      DbCommand result = CreateCommand(stub, null);
      int counter = 0;
      foreach (var item in settings) {
        // The database generates identity keys; never send one.
        if (PkIsIdentityColumn && IsPrimaryKeyColumn(item.Key)) continue;
        EnsureColumnName(item.Key);
        if (counter > 0) {
          sbKeys.Append(',');
          sbVals.Append(',');
        }
        sbKeys.Append(item.Key);
        sbVals.Append('@').Append(counter);
        AddParameter(result, item.Value);
        counter++;
      }
      if (counter == 0) {
        result.Dispose();
        throw new InvalidOperationException("Can't parse this object to the database - there are no properties set");
      }
      result.CommandText = string.Format(stub, TableName, sbKeys, sbVals);
      return result;
    }

    public virtual List<DbCommand> CreateInsertBatchCommands<T>(List<T> newRecords) {
      // The magic SQL Server Parameter Limit:
      var MAGIC_PARAMETER_LIMIT = 2100;
      var MAGIC_ROW_VALUE_LIMIT = 1000;
      int paramCounter = 0;
      int rowValueCounter = 0;
      var commands = new List<DbCommand>();
      if (newRecords == null || newRecords.Count == 0) {
        return commands;
      }

      // The first record supplies the column list:
      var fieldNames = new List<string>();
      foreach (var field in ObjectExtensions.Members(newRecords[0])) {
        // Remove identity column - "can't touch this..."
        if (PkIsIdentityColumn && IsPrimaryKeyColumn(field.Key)) continue;
        EnsureColumnName(field.Key);
        fieldNames.Add(field.Key);
      }
      if (fieldNames.Count == 0) {
        throw new InvalidOperationException("Can't parse these objects to the database - there are no properties set");
      }

      // Get the core of the INSERT statement, then append each set of field params per record:
      var sqlStub = string.Format("INSERT INTO {0} ({1}) VALUES ", TableName, string.Join(",", fieldNames));
      var sbSql = new StringBuilder(sqlStub);
      var dbCommand = CreateCommand("", null);
      var values = new object[fieldNames.Count];
      const string differentShape = "Every record in a bulk insert must have the same set of properties.";

      foreach (var item in newRecords) {
        // Things explode if you exceed the param limit for SQL Server:
        if (paramCounter + fieldNames.Count >= MAGIC_PARAMETER_LIMIT || rowValueCounter >= MAGIC_ROW_VALUE_LIMIT) {
          // Add the current command to the list, then start over with another:
          dbCommand.CommandText = sbSql.ToString();
          commands.Add(dbCommand);
          sbSql = new StringBuilder(sqlStub);
          paramCounter = 0;
          rowValueCounter = 0;
          dbCommand = CreateCommand("", null);
        }

        // Line this record's values up with the column list. Records of one
        // type list their members in the same order, so that is the fast path;
        // anything else (expandos, dictionaries) is matched up by name.
        int fieldCounter = 0;
        bool sameOrder = true;
        foreach (var field in ObjectExtensions.Members(item)) {
          // Can't insert against an Identity field:
          if (PkIsIdentityColumn && IsPrimaryKeyColumn(field.Key)) continue;
          if (fieldCounter < fieldNames.Count
              && string.Equals(field.Key, fieldNames[fieldCounter], StringComparison.OrdinalIgnoreCase)) {
            values[fieldCounter] = field.Value;
          } else {
            sameOrder = false;
          }
          fieldCounter++;
        }
        if (fieldCounter != fieldNames.Count) {
          throw new InvalidOperationException(differentShape);
        }
        if (!sameOrder) {
          var byName = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
          foreach (var field in ObjectExtensions.Members(item)) {
            byName[field.Key] = field.Value;
          }
          for (int i = 0; i < fieldNames.Count; i++) {
            if (!byName.TryGetValue(fieldNames[i], out values[i])) {
              throw new InvalidOperationException(differentShape);
            }
          }
        }

        // Make a whole record to insert (we are inserting like this - (@0,@1,@2), (@3,@4,@5), (etc, etc, etc) . . .
        sbSql.Append(rowValueCounter == 0 ? "(" : ",(");
        for (int i = 0; i < values.Length; i++) {
          if (i > 0) sbSql.Append(',');
          sbSql.Append('@').Append(paramCounter);
          AddParameter(dbCommand, values[i]);
          paramCounter++;
        }
        sbSql.Append(')');
        rowValueCounter++;
      }
      dbCommand.CommandText = sbSql.ToString();
      commands.Add(dbCommand);
      return commands;
    }

    /// <summary>
    /// Creates a command for use with transactions - internal stuff mostly, but here for you to play with.
    /// Every member of the object is written, including nulls (which set the column to NULL).
    /// </summary>
    public virtual DbCommand CreateUpdateCommand(dynamic expando, object key) {
      var settings = (IDictionary<string, object>)expando;
      var sbKeys = new StringBuilder();
      var stub = "UPDATE {0} SET {1} WHERE {2} = @{3}";
      DbCommand result = CreateCommand(stub, null);
      int counter = 0;
      foreach (var item in settings) {
        if (IsPrimaryKeyColumn(item.Key)) continue;
        EnsureColumnName(item.Key);
        if (counter > 0) {
          sbKeys.Append(", \r\n");
        }
        sbKeys.Append(item.Key).Append(" = @").Append(counter);
        AddParameter(result, item.Value);
        counter++;
      }
      if (counter == 0) {
        result.Dispose();
        throw new InvalidOperationException("No parsable object was sent in - could not divine any name/value pairs");
      }
      //add the key
      AddParameter(result, key);
      result.CommandText = string.Format(stub, TableName, sbKeys, PrimaryKeyField, counter);
      return result;
    }

    /// <summary>
    /// Removes one or more records from the DB according to the passed-in WHERE.
    /// With neither a key nor a WHERE this deletes every row in the table.
    /// </summary>
    public virtual DbCommand CreateDeleteCommand(string where = "", object key = null, params object[] args) {
      var sql = string.Format("DELETE FROM {0} ", TableName);
      if (key != null) {
        sql += string.Format("WHERE {0}=@0", PrimaryKeyField);
        args = new object[] { key };
      }
      else if (!string.IsNullOrWhiteSpace(where)) {
        sql += StartsWithKeyword(where.Trim(), "where") ? where : "WHERE " + where;
      }
      return CreateCommand(sql, null, args);
    }

    public bool IsValid(dynamic item) {
      Errors.Clear();
      Validate(item);
      return Errors.Count == 0;
    }

    //Temporary holder for error messages
    public IList<string> Errors = new List<string>();

    /// <summary>
    /// Appends the statement that returns the key generated by an INSERT, so the
    /// insert and the key fetch travel as one command in one scope.
    /// </summary>
    protected virtual string AppendIdentityFetch(string insertSql) {
      return insertSql + ";\r\nSELECT SCOPE_IDENTITY() AS newID";
    }

    /// <summary>
    /// Adds a record to the database. You can pass in an Anonymous object, an ExpandoObject,
    /// A regular old POCO, or a NameValueColletion from a Request.Form or Request.QueryString
    /// </summary>
    /// <remarks>
    /// Every name in the object becomes a column in the statement, so the
    /// mass-assignment caution on <see cref="Update(object, object)"/> applies
    /// here too: do not pass a raw Request.Form.
    /// </remarks>
    public virtual dynamic Insert(object o) {
      ExpandoObject ex = o.ToExpando();
      if (!IsValid(ex)) {
        throw new InvalidOperationException("Can't insert: " + String.Join("; ", Errors.ToArray()));
      }
      if (!BeforeSave(ex)) {
        return null;
      }
      using (var conn = OpenConnection())
      using (DbCommand cmd = CreateInsertCommand(ex)) {
        cmd.Connection = conn;
        if (PkIsIdentityColumn) {
          cmd.CommandText = AppendIdentityFetch(cmd.CommandText);
          AssignGeneratedKey(o, ex, cmd.ExecuteScalar());
        } else {
          cmd.ExecuteNonQuery();
        }
        Inserted(ex);
      }
      return ex;
    }

    // Stores the database-generated key on the expando and, where it has a
    // writable key property, on the object the caller passed in.
    void AssignGeneratedKey(object original, IDictionary<string, object> record, object generated) {
      if (generated == null || generated is DBNull) {
        return; // the table generated no key
      }
      var key = NormalizeGeneratedKey(generated);
      var keyName = PrimaryKeyField;
      foreach (var name in record.Keys) {
        if (IsPrimaryKeyColumn(name)) {
          keyName = name;
          break;
        }
      }
      record[keyName] = key;
      if (!ReferenceEquals(original, record)) {
        ObjectExtensions.TrySetMember(original, PrimaryKeyField, key);
      }
    }

    // SCOPE_IDENTITY() is numeric(38,0): hand back an int when it fits (as this
    // API always has), otherwise a long.
    static object NormalizeGeneratedKey(object generated) {
      if (!IsNumeric(generated)) return generated;
      var number = Convert.ToDecimal(generated, CultureInfo.InvariantCulture);
      if (number >= int.MinValue && number <= int.MaxValue) return (int)number;
      return (long)number;
    }

    /// <summary>
    /// Inserts a large range - does not check for existing entires, and assumes all
    /// included records are new records. Order of magnitude more performant than standard
    /// Insert method for multiple sequential inserts. The whole range is inserted in
    /// one transaction: either every record is stored or none is.
    /// </summary>
    /// <param name="items"></param>
    /// <returns></returns>
    public virtual int BulkInsert<T>(List<T> items) {
      if (items == null) throw new ArgumentNullException("items");
      if (items.Count == 0) return 0;
      return ExecuteAndDispose(CreateInsertBatchCommands(items));
    }

    /// <summary>
    /// Updates a record in the database. You can pass in an Anonymous object, an ExpandoObject,
    /// A regular old POCO, or a NameValueCollection from a Request.Form or Request.QueryString
    /// </summary>
    /// <remarks>
    /// Every name in the object becomes a column in the statement. A raw
    /// Request.Form therefore lets the caller of your page set any column of
    /// the table (mass assignment): copy the fields you mean to accept into
    /// an object of your own rather than passing the form straight through.
    /// </remarks>
    public virtual int Update(object o, object key) {
      if (key == null) throw new ArgumentNullException("key");
      ExpandoObject ex = o.ToExpando();
      if (!IsValid(ex)) {
        throw new InvalidOperationException("Can't Update: " + String.Join("; ", Errors.ToArray()));
      }
      var result = 0;
      if (BeforeSave(ex)) {
        using (DbCommand command = CreateUpdateCommand(ex, key)) {
          result = Execute(command);
        }
        Updated(ex);
      }
      return result;
    }


    public virtual int Update<T>(T o)
    {
      var key = GetPrimaryKey(o);
      // An explicit update goes by whatever key the object carries (0 included);
      // only an object with no key value at all cannot be located.
      if (!HasKeyValue(key))
      {
        throw new InvalidOperationException("No Primary Key Specified - Can't parse unique record to update");
      }
      return this.Update(o, key);
    }

    /// <summary>
    /// Removes the record with the given primary key.
    /// </summary>
    public virtual int Delete(object key) {
      // A missing key must never widen into "delete everything".
      if (key == null) throw new ArgumentNullException("key");
      var deleted = this.Find(key);
      var result = 0;
      if (BeforeDelete(deleted)) {
        using (var command = CreateDeleteCommand(key: key)) {
          result = Execute(command);
        }
        Deleted(deleted);
      }
      return result;
    }

    /// <summary>
    /// Removes one or more records from the DB according to the passed-in WHERE.
    /// An empty WHERE removes every record in the table.
    /// </summary>
    public virtual int DeleteWhere(string where = "", params object[] args) {
      using (var command = CreateDeleteCommand(where: where, args: args)) {
        return Execute(command);
      }
    }

    public void DefaultTo(string key, object value, dynamic item) {
      if (!ItemContainsKey(key, item)) {
        var dc = (IDictionary<string, object>)item;
        dc[key] = value;
      }
    }

    //Hooks
    public virtual void Validate(dynamic item) { }
    public virtual void Inserted(dynamic item) { }
    public virtual void Updated(dynamic item) { }
    public virtual void Deleted(dynamic item) { }
    public virtual bool BeforeDelete(dynamic item) { return true; }
    public virtual bool BeforeSave(dynamic item) { return true; }

    //validation methods
    public virtual void ValidatesPresenceOf(object value, string message = "Required") {
      if (value == null || String.IsNullOrEmpty(value.ToString())) {
        Errors.Add(message);
      }
    }

    //fun methods
    public virtual void ValidatesNumericalityOf(object value, string message = "Should be a number") {
      if (value == null || !IsNumeric(value)) {
        Errors.Add(message);
      }
    }

    public virtual void ValidateIsCurrency(object value, string message = "Should be money") {
      decimal val;
      if (value == null || !decimal.TryParse(Convert.ToString(value, CultureInfo.CurrentCulture), NumberStyles.Currency, CultureInfo.CurrentCulture, out val)) {
        Errors.Add(message);
      }
    }

    public int Count() {
      return Count(TableName);
    }

    public int Count(string tableName, string where = "", params object[] args) {
      // COUNT(*) is an int on SQL Server and a bigint on PostgreSQL.
      return Convert.ToInt32(Scalar("SELECT COUNT(*) FROM " + tableName + BuildWhereClause(where), args), CultureInfo.InvariantCulture);
    }

    static string BuildWhereClause(string where) {
      if (string.IsNullOrWhiteSpace(where)) return "";
      var clause = where.Trim();
      return (StartsWithKeyword(clause, "where") ? " " : " WHERE ") + clause;
    }

    /// <summary>
    /// A helpful query tool
    /// </summary>
    public override bool TryInvokeMember(InvokeMemberBinder binder, object[] args, out object result) {
      //parse the method
      var constraints = new List<string>();
      var counter = 0;
      var info = binder.CallInfo;
      // accepting named args only... SKEET!
      if (info.ArgumentNames.Count != args.Length) {
          throw new InvalidOperationException("Please use named arguments for this type of query - the column name, orderby, columns, etc");
      }
      //first should be "FindBy, Last, Single, First"
      var op = binder.Name;
      var columns = " * ";
      string orderBy = PrimaryKeyField;
      var whereArgs = new List<object>();

      //loop the named args - see if we have order, columns and constraints
      for (int i = 0; i < args.Length; i++) {
        var name = info.ArgumentNames[i];
        switch (name.ToLowerInvariant())
        {
            case "orderby":
                orderBy = Convert.ToString(args[i], CultureInfo.InvariantCulture);
                break;
            case "columns":
                columns = Convert.ToString(args[i], CultureInfo.InvariantCulture);
                break;
            default:
                EnsureColumnName(name);
                constraints.Add(string.Format("{0} = @{1}", name, counter));
                whereArgs.Add(args[i]);
                counter++;
                break;
        }
      }

      //Build the WHERE bits
      string where = string.Join(" AND ", constraints.ToArray());
      var whereClause = BuildWhereClause(where);
      var whereValues = whereArgs.ToArray();
      var operation = op.ToLowerInvariant();
      if (operation == "count") {
        result = Scalar("SELECT COUNT(*) FROM " + TableName + whereClause, whereValues);
      }
      else if (operation == "sum" || operation == "max" || operation == "min" || operation == "avg") {
        result = Scalar("SELECT " + operation.ToUpperInvariant() + "(" + columns + ") FROM " + TableName + whereClause, whereValues);
      } else {
        var justOne = op.StartsWith("First", StringComparison.Ordinal) || op.StartsWith("Last", StringComparison.Ordinal)
          || op.StartsWith("Get", StringComparison.Ordinal) || op.StartsWith("Single", StringComparison.Ordinal);

        //Be sure to sort by DESC on the PK (PK Sort is the default)
        if (op.StartsWith("Last", StringComparison.Ordinal)) {
          orderBy = orderBy + " DESC";
        }

        if (justOne) {
          //return a single record - and only ask the database for one
          result = Query(SelectSql(where, orderBy, 1, columns), whereValues).FirstOrDefault();
        } else {
          //return lots
          result = Query(SelectSql(where, orderBy, 0, columns), whereValues);
        }
      }
      return true;
    }
  }
}
