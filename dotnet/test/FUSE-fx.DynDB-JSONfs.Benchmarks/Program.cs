using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Data.Fuse;
using System.Data.Fuse.JsonFileEngine;
using System.Data.ModelDescription;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Abstraction;
using System.Linq;
using Newtonsoft.Json;

namespace Jsonfs.Benchmarks {
  /// <summary>Reproducible local or mounted-filesystem workload with isolated fixtures.</summary>
  internal static class Program {
    /// <summary>Runs a benchmark of the requested size and emits machine-readable measurements.</summary>
    public static int Main(string[] args) {
      int count = 1000;
      if (args.Length > 0) { count = int.Parse(args[0], CultureInfo.InvariantCulture); }
      if (count < 100 || count > 100000) { throw new ArgumentOutOfRangeException(nameof(count)); }
      string parent = Path.GetTempPath();
      if (args.Length > 1) { parent = Path.GetFullPath(args[1]); }
      string root = Path.Combine(parent, "jsonfs-benchmark-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(root);
      try {
        Run(root, count);
        return 0;
      } finally {
        Directory.Delete(root, true);
      }
    }

    /// <summary>Measures initial writes, keyed reads, cold and warm scans, and external mutation visibility.</summary>
    private static void Run(string root, int count) {
      SchemaRoot schema = ModelReader.GetSchema(new Type[] { typeof(BenchmarkRecord) }, true);
      FilesystemAccessContext writer = new FilesystemAccessContext(new AfsLocalRepository(root), schema,
        cacheEntries: 0, resolvedCacheEntries: 0, predicateIndexEntries: 0);
      FilesystemRepository<BenchmarkRecord, int> typed = writer.Repo<BenchmarkRecord, int>();
      Measure("insert", writer, () => {
        for (int id = 1; id <= count; id++) {
          BenchmarkRecord row = new BenchmarkRecord { Id = id, Text = "ordinary", Amount = id };
          if (id % 100 == 0) { row.Text = "target"; }
          if (typed.TryAddEntity(row) != id) { throw new InvalidOperationException("Insert failed."); }
        }
        return count;
      });
      // Fixed budgets deliberately remain identical at every scale.
      FilesystemAccessContext reader = new FilesystemAccessContext(new AfsLocalRepository(root), schema,
        cacheEntries: 10000, cacheBytes: 67108864, resolvedCacheEntries: 10000,
        resolvedCacheBytes: 67108864, useBatchedInventory: true, predicateIndexEntries: 10000);
      IUniversalRepository native = reader.UniversalRepo();
      string name = nameof(BenchmarkRecord);
      int expected = count / 100;
      Measure("cold-search", reader, () => Check(native.CountBySearchExpression(name, "target"), expected));
      Measure("warm-search", reader, () => Check(native.CountBySearchExpression(name, "target"), expected));
      Measure("sorted-page", reader, () => Check(native.GetEntityFieldsBySearchExpression(name, "target",
        new string[] { "Id" }, new string[] { "^Id" }, 10, 0).Length, Math.Min(10, expected)));
      Measure("keyed-read-100", reader, () => {
        object[] keys = Enumerable.Range(1, 100).Select((id) => (object)id).ToArray();
        return Check(native.GetEntitiesByKey(name, keys).Count((row) => row != null), 100);
      });
      Measure("update-100", writer, () => {
        for (int id = 1; id <= 100; id++) {
          if (typed.TryUpdateEntityFields(new Dictionary<string, object> { { "Id", id }, { "Text", "target" } }) == null) {
            throw new InvalidOperationException("Update failed.");
          }
        }
        return 100;
      });
      Measure("post-update-search", reader, () => Check(native.CountBySearchExpression(name, "target"), expected + 99));
      Measure("delete-100", writer, () => Check(typed.TryDeleteEntities(Enumerable.Range(1, 100).ToArray()).Length, 100));
      Measure("post-delete-search", reader, () => Check(native.CountBySearchExpression(name, "target"), expected - 1));
      Console.WriteLine(JsonConvert.SerializeObject(new { phase = "fixture", records = count,
        files = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).LongCount(),
        runtime = Environment.Version.ToString(), os = Environment.OSVersion.ToString() }));
    }

    /// <summary>Validates result counts independently of elapsed time.</summary>
    private static int Check(int actual, int expected) {
      if (actual != expected) { throw new InvalidOperationException("Expected " + expected + ", got " + actual); }
      return actual;
    }

    /// <summary>Emits elapsed time and counter deltas for a successful phase.</summary>
    private static void Measure(string phase, FilesystemAccessContext context, Func<int> operation) {
      DatabaseDiagnostics before = context.GetDiagnostics();
      Stopwatch watch = Stopwatch.StartNew();
      int rows = operation();
      watch.Stop();
      DatabaseDiagnostics after = context.GetDiagnostics();
      Console.WriteLine(JsonConvert.SerializeObject(new {
        phase, rows, elapsedMs = watch.Elapsed.TotalMilliseconds,
        listings = after.ListingCalls - before.ListingCalls,
        reads = after.VersionReads - before.VersionReads,
        bytesRead = after.BytesRead - before.BytesRead,
        writes = after.Publications - before.Publications,
        bytesWritten = after.BytesPublished - before.BytesPublished,
        graphResolutions = after.GraphResolutions - before.GraphResolutions,
        resolvedHits = after.ResolvedCacheHits - before.ResolvedCacheHits,
        predicateEvaluations = after.PredicateEvaluations - before.PredicateEvaluations,
        predicateExclusions = after.PredicateExclusions - before.PredicateExclusions,
        managedBytes = GC.GetTotalMemory(false)
      }));
    }
  }

  [PrimaryIdentity("PK")]
  [PropertyGroup("PK", nameof(BenchmarkRecord.Id))]
  public sealed class BenchmarkRecord {
    private int _Id;
    private string _Text;
    private int _Amount;
    public int Id { get { return _Id; } set { _Id = value; } }
    public string Text { get { return _Text; } set { _Text = value; } }
    public int Amount { get { return _Amount; } set { _Amount = value; } }
  }
}
