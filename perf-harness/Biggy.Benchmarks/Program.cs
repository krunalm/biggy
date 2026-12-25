using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Biggy;
using Biggy.Characterization;
using Biggy.Extensions;
using Biggy.Massive;
using Biggy.MassiveList.Characterization;

namespace Biggy.Benchmarks {

  public class Row {
    public int TransactionId { get; set; }
    public decimal Amount { get; set; }
    public string Comment { get; set; }
    public string Identifier { get; set; }
  }

  // Contract-compliant item (Equals + GetHashCode on Sku) for the BiggyList
  // bulk-add scenario (F4).
  public class BItem {
    public string Sku { get; set; }
    public string Name { get; set; }
    public override bool Equals(object obj) {
      var p = obj as BItem;
      return p != null && this.Sku == p.Sku;
    }
    public override int GetHashCode() { return Sku == null ? 0 : Sku.GetHashCode(); }
  }

  // Contract-compliant item for the MassiveList bulk-add scenario (F7): Id is the
  // identity PK assigned by the in-memory model; Equals/GetHashCode key on Code.
  public class MItem {
    public int Id { get; set; }
    public string Code { get; set; }
    public string Name { get; set; }
    public override bool Equals(object obj) {
      var p = obj as MItem;
      return p != null && this.Code == p.Code;
    }
    public override int GetHashCode() { return Code == null ? 0 : Code.GetHashCode(); }
  }

  // A wider row (20 columns) for the read path: per-row name matching grows
  // with properties x columns, so width is where PERF-01 shows.
  public class WideRow {
    public int C01 { get; set; } public int C02 { get; set; } public int C03 { get; set; } public int C04 { get; set; }
    public int C05 { get; set; } public decimal C06 { get; set; } public decimal C07 { get; set; } public decimal C08 { get; set; }
    public decimal C09 { get; set; } public decimal C10 { get; set; } public string C11 { get; set; } public string C12 { get; set; }
    public string C13 { get; set; } public string C14 { get; set; } public string C15 { get; set; } public string C16 { get; set; }
    public string C17 { get; set; } public string C18 { get; set; } public string C19 { get; set; } public string C20 { get; set; }
  }

  internal static class Program {
    private const int RowCount = 10_000;   // matches the test workload (_qtyCrapTons)
    private const int BiggyCount = 5_000;  // smaller: pre-fix BiggyList.Add is O(n^2)
    private const int Iterations = 40;
    private const int Warmup = 8;

    private static readonly string[] Columns =
      { "TransactionId", "Amount", "Comment", "Identifier" };

    private static List<object[]> _readerRows;
    private static List<Row> _objects;
    private static string[] _wideColumns;
    private static List<object[]> _wideRows;

    private static void Main() {
      Build();

      Console.WriteLine($"Biggy mapping micro-benchmark | rows={RowCount} | iters={Iterations} | runtime={Environment.Version}");
      Console.WriteLine(new string('-', 72));

      Measure("F1 ToList<T>     (reader -> List<Row>)", () => {
        var rdr = new FakeDataReader(Columns, _readerRows);
        return rdr.ToList<Row>().Count;
      });

      Measure("F2 ToExpando     (Row -> ExpandoObject)", () => {
        int n = 0;
        foreach (var o in _objects) { var _ = o.ToExpando(); n++; }
        return n;
      });

      Measure("F3 RecordToExpando (reader -> dynamic)", () => {
        var rdr = new FakeDataReader(Columns, _readerRows);
        return rdr.ToExpandoList().Count;
      });

      // F4: bulk-add of distinct items into a fresh BiggyList. Fewer iterations
      // because the pre-fix path is O(n^2). The list is never Saved, so this
      // measures the in-memory upsert membership cost only (the temp dir keeps
      // the constructor happy and is constant overhead across before/after).
      var biggyDir = Path.Combine(Path.GetTempPath(), "biggy-bench-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(biggyDir);
      Measure($"F4 BiggyList.Add x{BiggyCount} (bulk upsert)", () => {
        var list = new BiggyList<BItem>(dbPath: biggyDir, dbName: "bench");
        for (int i = 0; i < BiggyCount; i++) {
          list.Add(new BItem { Sku = "SKU-" + i, Name = "n" + i });
        }
        return list.Count;
      }, iterations: 5, warmup: 2);
      try { Directory.Delete(biggyDir, true); } catch { }

      // F7: bulk-add distinct items into a fresh MassiveList (in-memory model,
      // so this measures the in-memory membership/upsert cost only - the same
      // O(n^2) _items.Contains pattern as BiggyList).
      Measure($"F7 MassiveList.Add x{BiggyCount} (bulk upsert)", () => {
        var list = new InMemoryMassiveList<MItem>("Id");
        for (int i = 0; i < BiggyCount; i++) {
          list.Add(new MItem { Code = "C-" + i, Name = "n" + i });
        }
        return list.Count;
      }, iterations: 5, warmup: 2);

      Console.WriteLine(new string('-', 72));

      // PERF-01: typed read of a 20-column result set.
      Measure("P1 ToList<T> wide (20 cols x 10k rows)", () => {
        var rdr = new FakeDataReader(_wideColumns, _wideRows);
        return rdr.ToList<WideRow>().Count;
      });

      // PERF-03: building the batched INSERT commands for a bulk insert (no
      // database: commands are built against an unopened connection).
      var table = new DBTable("__none__", "things", "TransactionId");
      Measure("P3 BulkInsert command build (10k rows)", () => {
        var commands = table.CreateInsertBatchCommands(_objects);
        int n = 0;
        foreach (var c in commands) { n += c.Parameters.Count; c.Dispose(); }
        return n;
      });

      // PERF-04: reading the primary key of 10k objects.
      Measure("P4 GetPrimaryKey x10k", () => {
        int n = 0;
        foreach (var o in _objects) { if (table.GetPrimaryKey(o) != null) n++; }
        return n;
      });

      // PERF-06: JSON store save and load of 10k items.
      var storeDir = Path.Combine(Path.GetTempPath(), "biggy-bench-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(storeDir);
      var store = new BiggyList<BItem>(dbPath: storeDir, dbName: "store");
      for (int i = 0; i < RowCount; i++) {
        store.Add(new BItem { Sku = "SKU-" + i, Name = "name " + i });
      }
      Measure("P6 BiggyList.Save (10k items)", () => {
        store.Save();
        return store.Count;
      }, iterations: 20, warmup: 3);
      Measure("P6 BiggyList load (10k items)", () => {
        return new BiggyList<BItem>(dbPath: storeDir, dbName: "store").Count;
      }, iterations: 20, warmup: 3);
      try { Directory.Delete(storeDir, true); } catch { }
    }

    private static void Build() {
      _readerRows = new List<object[]>(RowCount);
      _objects = new List<Row>(RowCount);
      for (int i = 1; i <= RowCount; i++) {
        _readerRows.Add(new object[] { i, (decimal)i, "Transaction no. " + i, "AA-" + i });
        _objects.Add(new Row { TransactionId = i, Amount = i, Comment = "Transaction no. " + i, Identifier = "AA-" + i });
      }

      _wideColumns = Enumerable.Range(1, 20).Select(n => "C" + n.ToString("00")).ToArray();
      _wideRows = new List<object[]>(RowCount);
      for (int i = 1; i <= RowCount; i++) {
        var values = new object[20];
        for (int c = 0; c < 20; c++) {
          values[c] = c < 5 ? (object)(i + c) : c < 10 ? (object)(decimal)(i + c) : "value " + i + "-" + c;
        }
        _wideRows.Add(values);
      }
    }

    private static void Measure(string name, Func<int> action, int iterations = Iterations, int warmup = Warmup) {
      for (int i = 0; i < warmup; i++) action();

      var times = new double[iterations];
      long allocStart = GC.GetAllocatedBytesForCurrentThread();
      for (int i = 0; i < iterations; i++) {
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        times[i] = sw.Elapsed.TotalMilliseconds;
      }
      long allocEnd = GC.GetAllocatedBytesForCurrentThread();

      Array.Sort(times);
      double median = times[iterations / 2];
      double best = times[0];
      double allocPerPassMb = (allocEnd - allocStart) / (double)iterations / (1024.0 * 1024.0);

      Console.WriteLine($"{name,-42}  median={median,7:F3} ms  best={best,7:F3} ms  alloc={allocPerPassMb,7:F2} MB/pass");
    }
  }
}
