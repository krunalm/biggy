using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Npgsql;
using Biggy.Extensions;

namespace Biggy.Massive {

  /// <summary>
  /// DBTable for PostgreSQL. Only the places where PostgreSQL differs from SQL
  /// Server are overridden: the connection type, how a row limit is written,
  /// how a generated key is returned and how Guids are sent.
  /// </summary>
  public class PGTable : DBTable {

    public PGTable(string connectionStringName,
      string tableName = "",
      string primaryKeyField = "",
      string descriptorField = "",
      bool pkIsIdentityColumn = true)
      : base(connectionStringName, tableName, primaryKeyField, descriptorField, pkIsIdentityColumn) { }


    // Provider-correct connection factory; base OpenConnection() opens it. This
    // keeps both OpenConnection and the null-connection command-creation path
    // (CreateCommand) building Npgsql objects rather than SqlClient ones.
    protected override DbConnection CreateConnection() {
      return new NpgsqlConnection(this.ConnectionString);
    }

    // PostgreSQL limits rows with a trailing LIMIT rather than SELECT TOP n.
    protected override string BuildSelect(string where, string orderBy, int limit) {
      string sql = "SELECT {0} FROM {1}" + BuildWhereAndOrderBy(where, orderBy);
      if (limit > 0) {
        sql += " LIMIT " + limit;
      }
      return sql;
    }

    // INSERT ... RETURNING hands back the generated key in the same statement.
    protected override string AppendIdentityFetch(string insertSql) {
      return insertSql + " RETURNING " + this.PrimaryKeyField;
    }

    // A Guid may be headed for a uuid column or for a text column that holds
    // guids. Sent as text PostgreSQL rejects it for uuid, sent as uuid it
    // rejects it for text - so it goes as an untyped literal and the server
    // gives it the type of whatever it is compared with or stored in.
    protected override void AddParameter(DbCommand cmd, object value) {
      if (value is Guid) {
        var p = new NpgsqlParameter();
        p.ParameterName = string.Format("@{0}", cmd.Parameters.Count);
        p.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Unknown;
        p.Value = value.ToString();
        cmd.Parameters.Add(p);
      } else {
        base.AddParameter(cmd, value);
      }
    }

  }
}
