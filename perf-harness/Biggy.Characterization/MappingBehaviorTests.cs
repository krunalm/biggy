using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Biggy.Extensions;
using Xunit;

namespace Biggy.Characterization {

  /// <summary>
  /// Behavior of the row/object mapping added by the audit fixes: database NULL
  /// handling, type conversion, the per-reader mapper, duplicate columns and
  /// the member helpers. (ObjectExtensionsCharacterization pins what was there
  /// before; these describe what was missing.)
  /// </summary>
  public class MappingBehaviorTests {

    public enum Level { Low = 1, High = 2 }

    public class Row {
      public int Id { get; set; }
      public long Big { get; set; }
      public double Ratio { get; set; }
      public string Name { get; set; }
      public int? Maybe { get; set; }
      public DateTime When { get; set; }
      public Guid Token { get; set; }
      public Level Level { get; set; }
      public Level? MaybeLevel { get; set; }
      public string Label { get { return "row-" + Id; } }   // read-only
    }

    // ---------- NULL handling (BUG-05) ----------

    [Fact]
    public void Database_null_becomes_null_for_reference_and_nullable_properties() {
      var rdr = FakeDataReader.FromRows(
        new[] { "Id", "Name", "Maybe", "MaybeLevel" },
        new object[] { 1, DBNull.Value, DBNull.Value, DBNull.Value });
      Assert.True(rdr.Read());

      var row = rdr.ToSingle<Row>();

      Assert.Equal(1, row.Id);
      Assert.Null(row.Name);
      Assert.Null(row.Maybe);
      Assert.Null(row.MaybeLevel);
    }

    [Fact]
    public void Database_null_leaves_a_non_nullable_value_type_at_its_default() {
      var rdr = FakeDataReader.FromRows(
        new[] { "Id", "Big", "When" },
        new object[] { DBNull.Value, DBNull.Value, DBNull.Value });
      Assert.True(rdr.Read());

      var row = rdr.ToSingle<Row>();

      Assert.Equal(0, row.Id);
      Assert.Equal(0L, row.Big);
      Assert.Equal(default(DateTime), row.When);
    }

    // ---------- type conversion (BUG-15) ----------

    [Fact]
    public void Compatible_types_are_converted_to_the_property_type() {
      var token = Guid.NewGuid();
      var rdr = FakeDataReader.FromRows(
        new[] { "Id", "Big", "Ratio", "Maybe", "Token", "Level", "MaybeLevel", "Name" },
        new object[] { 7L, 8, 1.5m, (short)3, token.ToString(), 2, "low", 42 });
      Assert.True(rdr.Read());

      var row = rdr.ToSingle<Row>();

      Assert.Equal(7, row.Id);               // long   -> int
      Assert.Equal(8L, row.Big);             // int    -> long
      Assert.Equal(1.5, row.Ratio);          // decimal-> double
      Assert.Equal(3, row.Maybe);            // short  -> int?
      Assert.Equal(token, row.Token);        // string -> Guid
      Assert.Equal(Level.High, row.Level);   // int    -> enum
      Assert.Equal(Level.Low, row.MaybeLevel); // string -> enum?
      Assert.Equal("42", row.Name);          // int    -> string
    }

    [Fact]
    public void An_unconvertible_value_still_fails_loudly() {
      var rdr = FakeDataReader.FromRows(new[] { "When" }, new object[] { "not a date" });
      Assert.True(rdr.Read());

      Assert.ThrowsAny<Exception>(() => rdr.ToSingle<Row>());
    }

    // ---------- per-reader mapper (PERF-01) ----------

    [Fact]
    public void A_mapper_is_built_once_and_reused_for_every_row() {
      var rdr = FakeDataReader.FromRows(
        new[] { "ID", "name", "Unmapped" },
        new object[] { 1, "a", "x" },
        new object[] { 2, DBNull.Value, "y" },
        new object[] { 3, "c", "z" });

      var map = rdr.CreateMapper<Row>();
      var rows = new List<Row>();
      while (rdr.Read()) rows.Add(map(rdr));

      Assert.Equal(new[] { 1, 2, 3 }, rows.Select(r => r.Id));
      Assert.Equal(new[] { "a", null, "c" }, rows.Select(r => r.Name));
    }

    [Fact]
    public void A_column_repeated_in_the_result_set_maps_last_one_wins() {
      var rdr = FakeDataReader.FromRows(
        new[] { "Id", "Id" },
        new object[] { 1, 2 });
      Assert.True(rdr.Read());

      Assert.Equal(2, rdr.ToSingle<Row>().Id);
    }

    // ---------- dynamic reads (BUG-17) ----------

    [Fact]
    public void RecordToExpando_tolerates_duplicate_column_names() {
      var rdr = FakeDataReader.FromRows(
        new[] { "Id", "Id", "Name" },
        new object[] { 1, 2, "n" });
      Assert.True(rdr.Read());

      var d = (IDictionary<string, object>)rdr.RecordToExpando();

      Assert.Equal(2, d.Count);
      Assert.Equal(2, d["Id"]);
      Assert.Equal("n", d["Name"]);
    }

    // ---------- ToExpando ----------

    [Fact]
    public void ToExpando_copies_a_plain_dictionary() {
      var source = new Dictionary<string, object> { { "A", 1 }, { "B", null } };

      var d = (IDictionary<string, object>)source.ToExpando();

      Assert.Equal(2, d.Count);
      Assert.Equal(1, d["A"]);
      Assert.Null(d["B"]);
    }

    [Fact]
    public void ToExpando_rejects_null() {
      Assert.Throws<ArgumentNullException>(() => ((object)null).ToExpando());
    }

    // ---------- member helpers ----------

    [Fact]
    public void TryGetMember_finds_properties_and_keys_ignoring_case() {
      object value;
      var row = new Row { Id = 5, Name = "n" };
      var form = new NameValueCollection { { "Sku", "abc" } };
      var dictionary = new Dictionary<string, object> { { "Key", 9 } };

      Assert.True(ObjectExtensions.TryGetMember(row, "id", out value));
      Assert.Equal(5, value);
      Assert.True(ObjectExtensions.TryGetMember(row, "LABEL", out value));
      Assert.Equal("row-5", value);
      Assert.True(ObjectExtensions.TryGetMember(form, "SKU", out value));
      Assert.Equal("abc", value);
      Assert.True(ObjectExtensions.TryGetMember(dictionary, "key", out value));
      Assert.Equal(9, value);
      Assert.False(ObjectExtensions.TryGetMember(row, "Nope", out value));
    }

    [Fact]
    public void TrySetMember_converts_and_skips_what_it_cannot_write() {
      var row = new Row();

      Assert.True(ObjectExtensions.TrySetMember(row, "id", 12L));
      Assert.False(ObjectExtensions.TrySetMember(row, "Label", "x"));   // read-only
      Assert.False(ObjectExtensions.TrySetMember(row, "Nope", 1));
      Assert.False(ObjectExtensions.TrySetMember(new { Id = 1 }, "Id", 2)); // anonymous types are immutable

      Assert.Equal(12, row.Id);
    }

    [Fact]
    public void Members_lists_names_and_values_in_declaration_order() {
      var row = new Row { Id = 3, Name = "n" };

      var members = ObjectExtensions.Members(row).ToList();

      Assert.Equal("Id", members[0].Key);
      Assert.Equal(3, members[0].Value);
      Assert.Contains(members, m => m.Key == "Name" && (string)m.Value == "n");
      Assert.Equal(typeof(Row).GetProperties().Length, members.Count);
    }

    [Fact]
    public void CloneFromObject_copies_matching_members_with_conversion() {
      var target = new Row();

      target.CloneFromObject(new { id = 4L, NAME = "copied", Unrelated = true });

      Assert.Equal(4, target.Id);
      Assert.Equal("copied", target.Name);
    }
  }
}
