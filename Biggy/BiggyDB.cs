using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Dynamic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Biggy {

  /// <summary>
  /// Dynamic front door: db.Clowns is a BiggyList of dynamic stored in
  /// clowns.json. Each collection name gets its own list (names are matched
  /// ignoring case, as the file name is lower-cased), created on first use.
  /// </summary>
  public class BiggyDB : DynamicObject {

    readonly ConcurrentDictionary<string, Lazy<BiggyList<dynamic>>> _lists =
      new ConcurrentDictionary<string, Lazy<BiggyList<dynamic>>>(StringComparer.OrdinalIgnoreCase);
    readonly string _dbPath;
    readonly bool _inMemory;

    public BiggyDB() : this("current", false) { }

    /// <param name="dbPath">The directory that will contain the "Data" folder (see BiggyList).</param>
    /// <param name="inMemory">Keep every collection in memory only.</param>
    public BiggyDB(string dbPath, bool inMemory = false) {
      _dbPath = dbPath;
      _inMemory = inMemory;
    }

    public override bool TryGetMember(GetMemberBinder binder, out object result) {
      result = _lists.GetOrAdd(binder.Name, name => new Lazy<BiggyList<dynamic>>(
        () => new BiggyList<dynamic>(dbPath: _dbPath, inMemory: _inMemory, dbName: name))).Value;
      return true;
    }

    public override IEnumerable<string> GetDynamicMemberNames() {
      return _lists.Keys;
    }
  }
}
