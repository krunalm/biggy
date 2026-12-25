using System;
using System.Collections.Generic;
using System.Linq;
using Biggy.Extensions;
using Xunit;

namespace Biggy.Characterization {

  /// <summary>
  /// Conversions and object shapes at the edges of the row/object mapping.
  /// </summary>
  public class MappingEdgeCaseTests {

    public enum Level { Low = 1, High = 2 }

    public class Row {
      public int Id { get; set; }
      public Level Level { get; set; }
      public string Name { get; set; }
    }

    public class WithStatic {
      public static string Shared { get; set; }
      public int Id { get; set; }
      public string Name { get; set; }
    }

    public class WithIndexer {
      public int Id { get; set; }
      public string this[int i] { get { return "x" + i; } }
    }

    static T Read<T>(string[] columns, params object[] values) where T : new() {
      var rdr = FakeDataReader.FromRows(columns, values);
      Assert.True(rdr.Read());
      return rdr.ToSingle<T>();
    }

    [Fact]
    public void An_enum_can_be_read_from_a_decimal_column() {
      Assert.Equal(Level.High, Read<Row>(new[] { "Level" }, 2m).Level);
      Assert.Equal(Level.Low, Read<Row>(new[] { "Level" }, 1d).Level);
    }

    [Fact]
    public void A_whole_decimal_converts_to_an_integer_property() {
      Assert.Equal(42, Read<Row>(new[] { "Id" }, 42m).Id);
      Assert.Equal(42, Read<Row>(new[] { "Id" }, 42.0d).Id);
    }

    [Fact]
    public void A_fraction_is_never_rounded_into_an_integer_property() {
      Assert.Throws<InvalidCastException>(() => Read<Row>(new[] { "Id" }, 2.5m));
      Assert.Throws<InvalidCastException>(() => Read<Row>(new[] { "Id" }, 3.5d));
      Assert.Throws<InvalidCastException>(() => Read<Row>(new[] { "Level" }, 1.5m));
    }

    [Fact]
    public void Binary_data_is_not_turned_into_text() {
      Assert.Throws<InvalidCastException>(() => Read<Row>(new[] { "Name" }, new byte[] { 1, 2, 3 }));
    }

    [Fact]
    public void A_type_with_a_static_property_maps_its_instance_properties() {
      var row = Read<WithStatic>(new[] { "Id", "Name", "Shared" }, 7, "n", "ignored");

      Assert.Equal(7, row.Id);
      Assert.Equal("n", row.Name);
      var members = (IDictionary<string, object>)row.ToExpando();
      Assert.Equal(new[] { "Id", "Name" }, members.Keys.OrderBy(k => k).ToArray());
    }

    [Fact]
    public void A_type_with_an_indexer_maps_its_ordinary_properties() {
      var row = Read<WithIndexer>(new[] { "Id" }, 7);

      Assert.Equal(7, row.Id);
      var members = (IDictionary<string, object>)row.ToExpando();
      Assert.Equal(new[] { "Id" }, members.Keys.ToArray());
    }
  }
}
