using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Data;
using System.Data.Common;
using System.Dynamic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace Biggy.Extensions {
  public static class ObjectExtensions {

    // Cache the reflected property set per type so the write/bulk-insert paths
    // (ToExpando -> Insert/Update/BulkInsert/BuildCommands) don't re-reflect on
    // every object. Immutable for a given Type. (Perf finding F2.)
    static readonly ConcurrentDictionary<Type, PropertyInfo[]> _propertyCache =
      new ConcurrentDictionary<Type, PropertyInfo[]>();

    static PropertyInfo[] GetCachedProperties(Type type) {
      // Instance properties only: a static property or an indexer is not a
      // column, and neither can be read off an instance by name.
      return _propertyCache.GetOrAdd(type, t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.GetIndexParameters().Length == 0).ToArray());
    }

    // Compiled getter/setter delegates that replace the reflective PropertyInfo.
    // Get/SetValue calls (the dominant cost left after F1/F2) on the mapping hot
    // paths. They are cached PER TYPE as arrays index-aligned with the cached
    // PropertyInfo[], so the hot loops do an O(1) array index instead of a
    // per-element dictionary lookup. A null slot means "not compilable"
    // (read-only/write-only/indexed/non-public accessor) and the caller falls
    // back to reflection, preserving the original behavior exactly (including its
    // throw when a column matches a read-only property).
    // (Compiled-accessors refactor; see PERF_REFACTOR_compiled_accessors.md.)
    sealed class TypeAccessors {
      public PropertyInfo[] Props;
      public Func<object, object>[] Getters;
      public Action<object, object>[] Setters;
      // Per property: the type a value must have before it is handed to the
      // setter (the property type with Nullable<> stripped), and whether the
      // property can hold null at all.
      public Type[] TargetTypes;
      public bool[] AcceptsNull;
      // Case-insensitive property-name -> index into the arrays above.
      public Dictionary<string, int> IndexByName;
    }

    static readonly ConcurrentDictionary<Type, TypeAccessors> _accessorCache =
      new ConcurrentDictionary<Type, TypeAccessors>();

    static TypeAccessors GetAccessors(Type type) {
      return _accessorCache.GetOrAdd(type, t => {
        var props = GetCachedProperties(t);
        var getters = new Func<object, object>[props.Length];
        var setters = new Action<object, object>[props.Length];
        var targets = new Type[props.Length];
        var acceptsNull = new bool[props.Length];
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < props.Length; i++) {
          getters[i] = BuildGetter(props[i]);
          setters[i] = BuildSetter(props[i]);
          var propertyType = props[i].PropertyType;
          var underlying = Nullable.GetUnderlyingType(propertyType);
          targets[i] = underlying ?? propertyType;
          acceptsNull[i] = !propertyType.IsValueType || underlying != null;
          if (props[i].GetIndexParameters().Length == 0 && !byName.ContainsKey(props[i].Name)) {
            byName.Add(props[i].Name, i);
          }
        }
        return new TypeAccessors {
          Props = props, Getters = getters, Setters = setters,
          TargetTypes = targets, AcceptsNull = acceptsNull, IndexByName = byName
        };
      });
    }

    static Func<object, object> BuildGetter(PropertyInfo p) {
      // Only public, parameterless getters get a compiled delegate; anything
      // else returns null so the caller falls back to reflection.
      if (p.GetIndexParameters().Length != 0 || p.GetGetMethod(false) == null) return null;
      var o = Expression.Parameter(typeof(object), "o");
      var body = Expression.Convert(
        Expression.Property(Expression.Convert(o, p.DeclaringType), p),
        typeof(object));
      return Expression.Lambda<Func<object, object>>(body, o).Compile();
    }

    static Action<object, object> BuildSetter(PropertyInfo p) {
      // Only public, parameterless setters get a compiled delegate; anything
      // else returns null so the caller falls back to reflection (which can write
      // non-public members and preserves the original throw on read-only props).
      if (p.GetIndexParameters().Length != 0 || p.GetSetMethod(false) == null) return null;
      var o = Expression.Parameter(typeof(object), "o");
      var v = Expression.Parameter(typeof(object), "v");
      var assign = Expression.Assign(
        Expression.Property(Expression.Convert(o, p.DeclaringType), p),
        Expression.Convert(v, p.PropertyType));
      return Expression.Lambda<Action<object, object>>(assign, o, v).Compile();
    }


    // Converts a value read from the database into the type a property expects.
    // Only called when the runtime type differs from the target, so the common
    // exact-match case stays on the fast path. Anything it cannot convert is
    // returned unchanged and the setter reports the mismatch.
    static object Coerce(object value, Type target) {
      if (target.IsInstanceOfType(value)) return value;
      if (target.IsEnum) {
        var name = value as string;
        if (name != null) return Enum.Parse(target, name, true);
        // Enum.ToObject takes integers only; a numeric/decimal column is common.
        return IsFractional(value)
          ? Enum.ToObject(target, decimal.ToInt64(WholeNumber(value, target)))
          : Enum.ToObject(target, value);
      }
      if (target == typeof(Guid)) {
        var text = value as string;
        if (text != null) return new Guid(text);
        var bytes = value as byte[];
        if (bytes != null) return new Guid(bytes);
        return value;
      }
      if (target == typeof(string)) {
        // Binary data has no meaningful text form; let the setter report it.
        if (value is byte[]) return value;
        return Convert.ToString(value, CultureInfo.InvariantCulture);
      }
      if (value is IConvertible && typeof(IConvertible).IsAssignableFrom(target)) {
        // A decimal such as an identity read back as numeric(18,0) converts to
        // an integer property; one with a fraction would be silently rounded.
        if (IsFractional(value) && IsIntegral(target)) {
          value = WholeNumber(value, target);
        }
        return Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
      }
      return value;
    }

    static bool IsFractional(object value) {
      return value is decimal || value is double || value is float;
    }

    static bool IsIntegral(Type type) {
      switch (Type.GetTypeCode(type)) {
        case TypeCode.Byte:
        case TypeCode.SByte:
        case TypeCode.Int16:
        case TypeCode.UInt16:
        case TypeCode.Int32:
        case TypeCode.UInt32:
        case TypeCode.Int64:
        case TypeCode.UInt64:
          return true;
        default:
          return false;
      }
    }

    static decimal WholeNumber(object value, Type target) {
      var number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
      if (number != decimal.Truncate(number)) {
        throw new InvalidCastException(
          "Cannot convert " + Convert.ToString(value, CultureInfo.InvariantCulture) + " to " + target.Name
          + " without losing its fractional part.");
      }
      return number;
    }

    // Writes one value into property p of item: database NULLs become null (or
    // leave a non-nullable value type at its default) and compatible types are
    // converted.
    static void Assign(TypeAccessors acc, int p, object item, object value) {
      if (value == null || value is DBNull) {
        if (!acc.AcceptsNull[p]) return;
        value = null;
      } else if (value.GetType() != acc.TargetTypes[p]) {
        value = Coerce(value, acc.TargetTypes[p]);
      }
      var setter = acc.Setters[p];
      if (setter != null) {
        setter(item, value);
      } else {
        // Not compilable (read-only, non-public): reflection reports it.
        acc.Props[p].SetValue(item, value, null);
      }
    }

    /// <summary>
    /// Reads a named member from a POCO, an ExpandoObject / dictionary or a
    /// NameValueCollection. The name is matched exactly first, then ignoring case.
    /// </summary>
    internal static bool TryGetMember(object o, string name, out object value) {
      value = null;
      if (o == null || name == null) return false;
      var dictionary = o as IDictionary<string, object>;
      if (dictionary != null) {
        if (dictionary.TryGetValue(name, out value)) return true;
        foreach (var pair in dictionary) {
          if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) {
            value = pair.Value;
            return true;
          }
        }
        return false;
      }
      var collection = o as NameValueCollection;
      if (collection != null) {
        foreach (var key in collection.AllKeys) {
          if (key != null && key.Equals(name, StringComparison.OrdinalIgnoreCase)) {
            value = collection[key];
            return true;
          }
        }
        return false;
      }
      var acc = GetAccessors(o.GetType());
      int index;
      if (!acc.IndexByName.TryGetValue(name, out index)) return false;
      var getter = acc.Getters[index];
      value = getter != null ? getter(o) : acc.Props[index].GetValue(o, null);
      return true;
    }

    /// <summary>
    /// Writes a named member on a POCO or dictionary, converting the value to
    /// the property type. Returns false when there is no such writable member.
    /// </summary>
    internal static bool TrySetMember(object o, string name, object value) {
      if (o == null || name == null) return false;
      var dictionary = o as IDictionary<string, object>;
      if (dictionary != null) {
        foreach (var key in dictionary.Keys) {
          if (key.Equals(name, StringComparison.OrdinalIgnoreCase)) {
            dictionary[key] = value;
            return true;
          }
        }
        dictionary[name] = value;
        return true;
      }
      var acc = GetAccessors(o.GetType());
      int index;
      if (!acc.IndexByName.TryGetValue(name, out index)) return false;
      if (acc.Props[index].GetSetMethod(false) == null) return false;
      Assign(acc, index, o, value);
      return true;
    }

    /// <summary>
    /// The member names and values of an object in declaration order, without
    /// building an ExpandoObject for plain classes.
    /// </summary>
    internal static IEnumerable<KeyValuePair<string, object>> Members(object o) {
      if (o == null) throw new ArgumentNullException("o");
      if (o is IDictionary<string, object> || o is NameValueCollection) {
        return (IDictionary<string, object>)o.ToExpando();
      }
      return PropertyMembers(o);
    }

    static IEnumerable<KeyValuePair<string, object>> PropertyMembers(object o) {
      var acc = GetAccessors(o.GetType());
      var props = acc.Props;
      var getters = acc.Getters;
      for (int i = 0; i < props.Length; i++) {
        var getter = getters[i];
        yield return new KeyValuePair<string, object>(
          props[i].Name, getter != null ? getter(o) : props[i].GetValue(o, null));
      }
    }

    public static void CloneFromObject(this object o, object record) {
      foreach (var member in Members(record)) {
        TrySetMember(o, member.Key, member.Value);
      }
    }

    /// <summary>
    /// Extension method for adding in a bunch of parameters
    /// </summary>
    public static void AddParams(this DbCommand cmd, params object[] args) {
      foreach (var item in args) {
        AddParam(cmd, item);
      }
    }

    /// <summary>
    /// Extension for adding single parameter
    /// </summary>
    public static void AddParam(this DbCommand cmd, object item) {
      var p = cmd.CreateParameter();
      p.ParameterName = string.Format("@{0}", cmd.Parameters.Count);
      if (item == null) {
        p.Value = DBNull.Value;
      } else {
        if (item.GetType() == typeof(Guid)) {
          p.Value = item.ToString();
          p.DbType = DbType.String;
          p.Size = 4000;
        } else if (item.GetType() == typeof(ExpandoObject)) {
          var d = (IDictionary<string, object>)item;
          p.Value = d.Values.FirstOrDefault();
        } else {
          p.Value = item;
        }
        if (item.GetType() == typeof(string)) {
          p.Size = ((string)item).Length > 4000 ? -1 : 4000;
        }
      }
      cmd.Parameters.Add(p);
    }

    /// <summary>
    /// Turns an IDataReader to a Dynamic list of things
    /// </summary>
    public static List<dynamic> ToExpandoList(this IDataReader rdr) {
      var result = new List<dynamic>();
      while (rdr.Read()) {
        result.Add(rdr.RecordToExpando());
      }
      return result;
    }

    public static dynamic RecordToExpando(this IDataReader rdr) {
      dynamic e = new ExpandoObject();
      var d = e as IDictionary<string, object>;
      for (int i = 0; i < rdr.FieldCount; i++) {
        var value = rdr[i];
        // Indexer, not Add: a result set may repeat a column name (joins); the
        // last one wins instead of throwing.
        d[rdr.GetName(i)] = DBNull.Value.Equals(value) ? null : value;
      }
      return e;
    }

    public static List<T> ToList<T>(this IDataReader rdr) where T : new() {
      var result = new List<T>();
      var map = rdr.CreateMapper<T>();
      while (rdr.Read()) {
        result.Add(map(rdr));
      }
      return result;
    }

    public static T ToSingle<T>(this IDataReader rdr) where T : new() {
      return rdr.CreateMapper<T>()(rdr);
    }

    /// <summary>
    /// Builds a row-to-object mapper for the reader's current result set. The
    /// column/property matching (case-insensitive by name) is worked out once
    /// here, so mapping each row is a straight walk over the matched pairs
    /// rather than a properties-by-columns name comparison per row.
    /// Database NULLs become null and compatible types are converted.
    /// </summary>
    public static Func<IDataRecord, T> CreateMapper<T>(this IDataReader rdr) where T : new() {
      // typeof(T) == item.GetType() under the new() constraint.
      var acc = GetAccessors(typeof(T));
      var props = acc.Props;
      var fieldCount = rdr.FieldCount;
      var names = new string[fieldCount];
      for (int i = 0; i < fieldCount; i++) {
        names[i] = rdr.GetName(i);
      }
      // Same pairing, in the same order, as matching every property against
      // every column: a column may feed several properties and vice versa.
      var ordinals = new List<int>(fieldCount);
      var targets = new List<int>(fieldCount);
      for (int p = 0; p < props.Length; p++) {
        for (int i = 0; i < fieldCount; i++) {
          if (names[i].Equals(props[p].Name, StringComparison.InvariantCultureIgnoreCase)) {
            ordinals.Add(i);
            targets.Add(p);
          }
        }
      }
      var ordinalArray = ordinals.ToArray();
      var targetArray = targets.ToArray();
      return record => {
        var item = new T();
        for (int n = 0; n < ordinalArray.Length; n++) {
          Assign(acc, targetArray[n], item, record.GetValue(ordinalArray[n]));
        }
        return item;
      };
    }

    /// <summary>
    /// Turns the object into an ExpandoObject
    /// </summary>
    public static dynamic ToExpando(this object o) {
      if (o == null) throw new ArgumentNullException("o");
      if (o.GetType() == typeof(ExpandoObject)) return o; //shouldn't have to... but just in case
      var result = new ExpandoObject();
      var d = result as IDictionary<string, object>; //work with the Expando as a Dictionary
      var nv = o as NameValueCollection;
      var dictionary = o as IDictionary<string, object>;
      if (nv != null) {
        foreach (var key in nv.AllKeys) {
          d[key] = nv[key];
        }
      } else if (dictionary != null) {
        foreach (var pair in dictionary) {
          d[pair.Key] = pair.Value;
        }
      } else {
        var acc = GetAccessors(o.GetType());
        var props = acc.Props;
        var getters = acc.Getters;
        for (int i = 0; i < props.Length; i++) {
          var getter = getters[i];
          d.Add(props[i].Name, getter != null ? getter(o) : props[i].GetValue(o, null));
        }
      }
      return result;
    }

    /// <summary>
    /// Turns the object into a Dictionary
    /// </summary>
    public static IDictionary<string, object> ToDictionary(this object thingy) {
      return (IDictionary<string, object>)thingy.ToExpando();
    }
  }


}
