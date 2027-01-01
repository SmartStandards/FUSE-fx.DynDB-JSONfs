using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Data.ModelDescription;
using System.IO;
using System.IO.Abstraction;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace System.Data.Fuse.JsonFileEngine.Tests {
  /// <summary>Local AFS integration tests with independently constructed database clients.</summary>
  [TestClass]
  public class VersionedDatabaseTests {
    private string _Root;

    /// <summary>Creates an isolated temporary database.</summary>
    [TestInitialize]
    public void Initialize() {
      _Root = Path.Combine(Path.GetTempPath(), "jsonfs-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(_Root);
    }

    /// <summary>Removes the test-only filesystem fixture.</summary>
    [TestCleanup]
    public void Cleanup() {
      Directory.Delete(_Root, true);
    }

    /// <summary>Creates a schema for the test record.</summary>
    private SchemaRoot Schema(bool includeRetired = true) {
      SchemaRoot schema = ModelReader.GetSchema(new Type[] { typeof(TestRecord) }, true);
      if (!includeRetired) {
        EntitySchema entity = schema.Entities.Single((item) => item.Name == nameof(TestRecord));
        entity.Fields = entity.Fields.Where((field) => field.Name != nameof(TestRecord.Retired)).ToArray();
      }
      return schema;
    }

    /// <summary>Constructs an independent client against the same AFS directory.</summary>
    private FilesystemRepository<TestRecord, int> Open(bool includeRetired = true) {
      FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema(includeRetired));
      return context.Repo<TestRecord, int>();
    }

    /// <summary>Verifies that disjoint concurrent edits survive independently published versions.</summary>
    [TestMethod]
    public void ConcurrentDisjointUpdates() {
      FilesystemRepository<TestRecord, int> first = this.Open();
      FilesystemRepository<TestRecord, int> second = this.Open();
      Assert.AreEqual(42, first.TryAddEntity(new TestRecord { Id = 42, Left = "old", Right = "old" }));
      TestRecord a = first.GetEntitiesByKey(new int[] { 42 })[0];
      TestRecord b = second.GetEntitiesByKey(new int[] { 42 })[0];
      a.Left = "A";
      b.Right = "B";
      first.TryUpdateEntity(a);
      second.TryUpdateEntity(b);
      TestRecord result = this.Open().GetEntitiesByKey(new int[] { 42 })[0];
      Assert.AreEqual("A", result.Left);
      Assert.AreEqual("B", result.Right);
      Assert.AreEqual(3, Directory.GetFiles(_Root, "*.json", SearchOption.AllDirectories).Length);
    }

    /// <summary>Verifies that incompatible edits do not silently select a winner.</summary>
    [TestMethod]
    public void ConcurrentSameFieldConflict() {
      FilesystemRepository<TestRecord, int> first = this.Open();
      FilesystemRepository<TestRecord, int> second = this.Open();
      first.TryAddEntity(new TestRecord { Id = 42, Left = "old" });
      TestRecord a = first.GetEntitiesByKey(new int[] { 42 })[0];
      TestRecord b = second.GetEntitiesByKey(new int[] { 42 })[0];
      a.Left = "A";
      b.Left = "B";
      first.TryUpdateEntity(a);
      second.TryUpdateEntity(b);
      Assert.ThrowsException<EntityConflictException>(() => this.Open().GetEntitiesByKey(new int[] { 42 }));
    }

    /// <summary>Verifies hidden fields remain stored across schema projections.</summary>
    [TestMethod]
    public void RetiredFieldsSurvive() {
      this.Open().TryAddEntity(new TestRecord { Id = 42, Left = "old", Retired = "keep" });
      FilesystemRepository<TestRecord, int> current = this.Open(false);
      TestRecord entity = current.GetEntitiesByKey(new int[] { 42 })[0];
      Assert.IsNull(entity.Retired);
      entity.Left = "new";
      current.TryUpdateEntity(entity);
      TestRecord restored = this.Open().GetEntitiesByKey(new int[] { 42 })[0];
      Assert.AreEqual("keep", restored.Retired);
      Assert.AreEqual("new", restored.Left);
    }

    /// <summary>Verifies explicit patches and tombstones with ordered missing slots.</summary>
    [TestMethod]
    public void PatchAndDelete() {
      FilesystemRepository<TestRecord, int> repository = this.Open();
      repository.TryAddEntity(new TestRecord { Id = 42, Left = "old" });
      repository.TryUpdateEntityFields(new Dictionary<string, object> { { "Id", 42 }, { "Left", "new" } });
      TestRecord[] records = repository.GetEntitiesByKey(new int[] { 99, 42, 42 });
      Assert.IsNull(records[0]);
      Assert.AreEqual("new", records[1].Left);
      Assert.AreEqual("new", records[2].Left);
      CollectionAssert.AreEqual(new int[] { 42 }, repository.TryDeleteEntities(new int[] { 42 }));
      Assert.IsNull(this.Open().GetEntitiesByKey(new int[] { 42 })[0]);
    }

    /// <summary>Repeated updates of the same tracked object advance its causal base.</summary>
    [TestMethod]
    public void RepeatedTrackedUpdates() {
      FilesystemRepository<TestRecord, int> repository = this.Open();
      repository.TryAddEntity(new TestRecord { Id = 42, Left = "old" });
      TestRecord record = repository.GetEntitiesByKey(new int[] { 42 })[0];
      record.Left = "first";
      repository.TryUpdateEntity(record);
      record.Left = "second";
      repository.TryUpdateEntity(record);
      Assert.AreEqual("second", this.Open().GetEntitiesByKey(new int[] { 42 })[0].Left);
    }

    /// <summary>Reconciliation publishes a common descendant without deleting either branch.</summary>
    [TestMethod]
    public void ReconcileCompatibleHeads() {
      FilesystemRepository<TestRecord, int> first = this.Open();
      FilesystemRepository<TestRecord, int> second = this.Open();
      first.TryAddEntity(new TestRecord { Id = 42 });
      TestRecord a = first.GetEntitiesByKey(new int[] { 42 })[0];
      TestRecord b = second.GetEntitiesByKey(new int[] { 42 })[0];
      a.Left = "A";
      b.Right = "B";
      first.TryUpdateEntity(a);
      second.TryUpdateEntity(b);
      Assert.AreEqual(2, first.InspectHeads(42).Length);
      Assert.IsTrue(first.Reconcile(42));
      Assert.IsFalse(second.Reconcile(42));
      Assert.AreEqual(1, second.InspectHeads(42).Length);
      Assert.AreEqual("A", second.GetEntitiesByKey(new int[] { 42 })[0].Left);
      Assert.AreEqual("B", second.GetEntitiesByKey(new int[] { 42 })[0].Right);
    }

    /// <summary>Explicit branch selection acknowledges the exact competing heads.</summary>
    [TestMethod]
    public void ResolveConflictingHeads() {
      FilesystemRepository<TestRecord, int> first = this.Open();
      FilesystemRepository<TestRecord, int> second = this.Open();
      first.TryAddEntity(new TestRecord { Id = 42, Left = "old" });
      TestRecord a = first.GetEntitiesByKey(new int[] { 42 })[0];
      TestRecord b = second.GetEntitiesByKey(new int[] { 42 })[0];
      a.Left = "A";
      b.Left = "B";
      first.TryUpdateEntity(a);
      second.TryUpdateEntity(b);
      Newtonsoft.Json.Linq.JObject[] heads = first.InspectHeads(42);
      string[] ids = heads.Select((head) => (string)head["id"]).ToArray();
      string selected = (string)heads.Single((head) => (string)head["data"]["Left"] == "B")["id"];
      Assert.ThrowsException<EntityConflictException>(() => first.ResolveConflict(42, new string[] { selected }, selected));
      first.ResolveConflict(42, ids, selected);
      Assert.AreEqual("B", second.GetEntitiesByKey(new int[] { 42 })[0].Left);
    }

    /// <summary>A revert is a causal assignment, not an unchanged field.</summary>
    [TestMethod]
    public void RevertConflictsWithConcurrentEdit() {
      FilesystemRepository<TestRecord, int> first = this.Open();
      FilesystemRepository<TestRecord, int> second = this.Open();
      first.TryAddEntity(new TestRecord { Id = 42, Left = "old" });
      TestRecord a = first.GetEntitiesByKey(new int[] { 42 })[0];
      TestRecord b = second.GetEntitiesByKey(new int[] { 42 })[0];
      a.Left = "temporary";
      first.TryUpdateEntity(a);
      a.Left = "old";
      first.TryUpdateEntity(a);
      b.Left = "other";
      second.TryUpdateEntity(b);
      Assert.ThrowsException<EntityConflictException>(() => this.Open().GetEntitiesByKey(new int[] { 42 }));
    }

    /// <summary>Field resolution keeps disjoint changes from both branches.</summary>
    [TestMethod]
    public void FieldResolutionPreservesDisjointChanges() {
      FilesystemRepository<TestRecord, int> first = this.Open();
      FilesystemRepository<TestRecord, int> second = this.Open();
      first.TryAddEntity(new TestRecord { Id = 42, Left = "old" });
      TestRecord a = first.GetEntitiesByKey(new int[] { 42 })[0];
      TestRecord b = second.GetEntitiesByKey(new int[] { 42 })[0];
      a.Left = "A";
      a.Right = "keep";
      b.Left = "B";
      first.TryUpdateEntity(a);
      second.TryUpdateEntity(b);
      string[] heads = first.InspectHeads(42).Select((head) => (string)head["id"]).ToArray();
      first.ResolveFields(42, heads, new Dictionary<string, object> { { "Left", "chosen" } });
      TestRecord result = this.Open().GetEntitiesByKey(new int[] { 42 })[0];
      Assert.AreEqual("chosen", result.Left);
      Assert.AreEqual("keep", result.Right);
    }

    /// <summary>Compares the query pipeline directly with FUSE's in-memory implementation.</summary>
    [TestMethod]
    public void TextSearchSortingPagingParity() {
      FilesystemRepository<TestRecord, int> repository = this.Open();
      System.Data.Fuse.Convenience.InMemoryRepository<TestRecord, int> reference =
        new System.Data.Fuse.Convenience.InMemoryRepository<TestRecord, int>(this.Schema(), true);
      foreach (TestRecord record in new TestRecord[] {
        new TestRecord { Id = 1, Left = "Alpha" },
        new TestRecord { Id = 2, Left = "alpha" },
        new TestRecord { Id = 3, Left = "Beta" }
      }) {
        repository.TryAddEntity(record);
        reference.TryAddEntity(new TestRecord { Id = record.Id, Left = record.Left });
      }
      foreach (string search in new string[] { "alpha", "Alpha", "Beta", "missing", "" }) {
        string[] sort = new string[] { "^Id" };
        CollectionAssert.AreEqual(
          reference.GetEntitiesBySearchExpression(search, sort, 1, 0).Select((item) => item.Id).ToArray(),
          repository.GetEntitiesBySearchExpression(search, sort, 1, 0).Select((item) => item.Id).ToArray());
        Assert.AreEqual(reference.CountBySearchExpression(search), repository.CountBySearchExpression(search));
      }
      CollectionAssert.AreEqual(reference.GetEntities(ExpressionTree.Empty(), new string[] { "^Id" }, 1, 1).Select((item) => item.Id).ToArray(),
        repository.GetEntities(null, new string[] { "^Id" }, 1, 1).Select((item) => item.Id).ToArray());
    }

    /// <summary>Checks that projected values keep their original CLR types and missing slots.</summary>
    [TestMethod]
    public void ProjectionPreservesClrTypes() {
      FilesystemRepository<TestRecord, int> repository = this.Open();
      repository.TryAddEntity(new TestRecord { Id = 42, Left = "value" });
      Dictionary<string, object>[] fields = repository.GetEntityFieldsByKey(new int[] { 99, 42 }, new string[] { "Id", "Left" });
      Assert.IsNull(fields[0]);
      Assert.IsInstanceOfType(fields[1]["Id"], typeof(int));
      Assert.AreEqual(42, fields[1]["Id"]);
      Assert.AreEqual("value", fields[1]["Left"]);
    }

    /// <summary>Uses a runtime-only schema with no matching CLR entity class.</summary>
    [TestMethod]
    public void NativeSchemaOnlyCrud() {
      SchemaRoot schema = new SchemaRoot {
        Entities = new EntitySchema[] {
          new EntitySchema {
            Name = "RuntimeOnlyRecord", PrimaryKeyIndexName = "PK",
            Indices = new IndexSchema[] { new IndexSchema { Name = "PK", MemberFieldNames = new string[] { "Id" } } },
            Fields = new FieldSchema[] {
              new FieldSchema { Name = "Id", Type = "Int32" },
              new FieldSchema { Name = "Title", Type = "String", IdentityLabel = true }
            }
          }
        }
      };
      IUniversalRepository repository = new FilesystemAccessContext(new AfsLocalRepository(_Root), schema).UniversalRepo();
      CollectionAssert.AreEqual(new string[] { "RuntimeOnlyRecord" }, repository.GetEntityNames());
      Assert.AreEqual(42, repository.TryAddEntity("RuntimeOnlyRecord", new Dictionary<string, object> { { "Id", 42 }, { "Title", "first" } }));
      Dictionary<string, object>[] rows = repository.GetEntityFieldsByKey("RuntimeOnlyRecord", new object[] { 99, 42 }, new string[] { "Id", "Title" });
      Assert.IsNull(rows[0]);
      Assert.IsInstanceOfType(rows[1]["Id"], typeof(int));
      Assert.AreEqual("first", rows[1]["Title"]);
      repository.TryUpdateEntityFields("RuntimeOnlyRecord", new Dictionary<string, object> { { "Id", 42 }, { "Title", "second" } });
      Assert.AreEqual("second", repository.GetEntityRefsByKey("RuntimeOnlyRecord", new object[] { 42 })[0].Label);
      Assert.AreEqual(1, repository.CountAll("RuntimeOnlyRecord"));
      Assert.AreEqual(1, repository.TryDeleteEntities("RuntimeOnlyRecord", new object[] { 42 }).Length);
      Assert.IsFalse(repository.ContainsKey("RuntimeOnlyRecord", 42));
    }

    /// <summary>Typed and universal clients access one record graph and preserve disjoint tracked edits.</summary>
    [TestMethod]
    public void NativeTypedInteroperation() {
      FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema());
      FilesystemRepository<TestRecord, int> typed = context.Repo<TestRecord, int>();
      IUniversalRepository native = context.UniversalRepo();
      typed.TryAddEntity(new TestRecord { Id = 42, Left = "old", Right = "old" });
      TestRecord record = typed.GetEntitiesByKey(new int[] { 42 })[0];
      Dictionary<string, object> bag = (Dictionary<string, object>)native.GetEntitiesByKey(nameof(TestRecord), new object[] { 42 })[0];
      record.Left = "typed";
      bag["Right"] = "native";
      typed.TryUpdateEntity(record);
      native.TryUpdateEntity(nameof(TestRecord), bag);
      TestRecord resolved = this.Open().GetEntitiesByKey(new int[] { 42 })[0];
      Assert.AreEqual("typed", resolved.Left);
      Assert.AreEqual("native", resolved.Right);
      Assert.AreEqual(1, native.CountAll(nameof(TestRecord)));
    }

    /// <summary>Checks native and typed structured queries against the same immutable records.</summary>
    [TestMethod]
    public void NativeStructuredQueryParity() {
      FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema());
      FilesystemRepository<TestRecord, int> typed = context.Repo<TestRecord, int>();
      IUniversalRepository native = context.UniversalRepo();
      typed.TryAddEntity(new TestRecord { Id = 1, Left = "alpha" });
      typed.TryAddEntity(new TestRecord { Id = 2, Left = "beta" });
      typed.TryAddEntity(new TestRecord { Id = 3, Left = "Alpha" });
      System.Linq.Expressions.Expression<Func<TestRecord, bool>> predicate =
        (record) => record.Id > 1 && (record.Left == "ALPHA" || record.Id == 2);
      ExpressionTree filter = System.Data.Fuse.LinqSupport.ExpressionTreeMapper.BuildTreeFromLinqExpression(predicate);
      int[] expected = typed.GetEntities(filter, new string[0], 100, 0).Select((record) => record.Id).OrderBy((id) => id).ToArray();
      int[] actual = native.GetEntityFields(nameof(TestRecord), filter, new string[] { "Id" }, new string[0], 100, 0)
        .Select((row) => (int)row["Id"]).OrderBy((id) => id).ToArray();
      CollectionAssert.AreEqual(new int[] { 2, 3 }, expected);
      CollectionAssert.AreEqual(expected, actual);
      Assert.AreEqual(expected.Length, native.Count(nameof(TestRecord), filter));
    }

    /// <summary>Compares native and typed multi-field sorting, paging and scalar text search.</summary>
    [TestMethod]
    public void NativeSearchAndSortingParity() {
      FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema());
      FilesystemRepository<TestRecord, int> typed = context.Repo<TestRecord, int>();
      IUniversalRepository native = context.UniversalRepo();
      foreach (TestRecord record in new TestRecord[] {
        new TestRecord { Id = 1, Left = "Alpha", Right = "group" },
        new TestRecord { Id = 2, Left = "Alpha", Right = "group" },
        new TestRecord { Id = 3, Left = "Beta", Right = "group" },
        new TestRecord { Id = 4, Left = null, Right = "other" }
      }) { typed.TryAddEntity(record); }
      string[] sort = new string[] { " Right ", " ^Id " };
      foreach (string search in new string[] { "Alpha", "alpha", "group", "2", "missing", "", null }) {
        int[] expected = typed.GetEntitiesBySearchExpression(search, sort, 2, 0).Select((row) => row.Id).ToArray();
        int[] actual = native.GetEntityFieldsBySearchExpression(nameof(TestRecord), search, new string[] { "Id" }, sort, 2, 0)
          .Select((row) => (int)row["Id"]).ToArray();
        CollectionAssert.AreEqual(expected, actual);
        Assert.AreEqual(typed.CountBySearchExpression(search), native.CountBySearchExpression(nameof(TestRecord), search));
      }
      CollectionAssert.AreEqual(
        typed.GetEntities(null, sort, 2, 1).Select((row) => row.Id).ToArray(),
        native.GetEntityFields(nameof(TestRecord), null, new string[] { "Id" }, sort, 2, 1).Select((row) => (int)row["Id"]).ToArray());
    }

    /// <summary>Checks that warm resolved records never hide externally published versions or tombstones.</summary>
    [TestMethod]
    public void ResolvedCacheObservesExternalMutations() {
      FilesystemRepository<TestRecord, int> reader = this.Open();
      FilesystemRepository<TestRecord, int> writer = this.Open();
      writer.TryAddEntity(new TestRecord { Id = 42, Left = "initial" });
      Assert.AreEqual("initial", reader.GetEntitiesByKey(new int[] { 42 })[0].Left);
      TestRecord detached = reader.GetEntitiesByKey(new int[] { 42 })[0];
      detached.Left = "not published";
      Assert.AreEqual("initial", reader.GetEntitiesByKey(new int[] { 42 })[0].Left);
      writer.TryUpdateEntityFields(new Dictionary<string, object> { { "Id", 42 }, { "Left", "external" } });
      Assert.AreEqual("external", reader.GetEntitiesByKey(new int[] { 42 })[0].Left);
      writer.TryDeleteEntities(new int[] { 42 });
      Assert.IsNull(reader.GetEntitiesByKey(new int[] { 42 })[0]);
      Assert.IsNull(reader.GetEntitiesByKey(new int[] { 42 })[0]);
    }

    /// <summary>Compares batched discovery with exact area listings across writes and tombstones.</summary>
    [TestMethod]
    public void BatchedInventoryMatchesExactListings() {
      FilesystemAccessContext batchContext = new FilesystemAccessContext(
        new AfsLocalRepository(_Root), this.Schema(), useBatchedInventory: true);
      FilesystemRepository<TestRecord, int> batch = batchContext.Repo<TestRecord, int>();
      FilesystemRepository<TestRecord, int> writer = this.Open();
      for (int id = 1; id <= 12; id++) {
        writer.TryAddEntity(new TestRecord { Id = id, Left = "initial" });
      }
      Assert.AreEqual(12, batch.CountAll());
      writer.TryUpdateEntityFields(new Dictionary<string, object> { { "Id", 3 }, { "Left", "changed" } });
      writer.TryDeleteEntities(new int[] { 4 });
      writer.TryAddEntity(new TestRecord { Id = 13, Left = "added" });
      TestRecord[] expected = writer.GetEntities(null, new string[] { "Id" }, 0, 0);
      TestRecord[] actual = batch.GetEntities(null, new string[] { "Id" }, 0, 0);
      CollectionAssert.AreEqual(expected.Select((row) => row.Id).ToArray(), actual.Select((row) => row.Id).ToArray());
      CollectionAssert.AreEqual(expected.Select((row) => row.Left).ToArray(), actual.Select((row) => row.Left).ToArray());
      Assert.AreEqual(12, batchContext.UniversalRepo().CountAll(nameof(TestRecord)));
    }

    /// <summary>Checks that negative indexed outcomes cannot hide newly matching external versions.</summary>
    [TestMethod]
    public void PredicateIndexInvalidatesOnExternalMutation() {
      FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema(),
        resolvedCacheEntries: 0, predicateIndexEntries: 32);
      IUniversalRepository native = context.UniversalRepo();
      FilesystemRepository<TestRecord, int> writer = this.Open();
      writer.TryAddEntity(new TestRecord { Id = 1, Left = "missing" });
      writer.TryAddEntity(new TestRecord { Id = 2, Left = "target" });
      System.Linq.Expressions.Expression<Func<TestRecord, bool>> predicate = (record) => record.Left == "target";
      ExpressionTree filter = System.Data.Fuse.LinqSupport.ExpressionTreeMapper.BuildTreeFromLinqExpression(predicate);
      string name = nameof(TestRecord);
      Assert.AreEqual(1, native.Count(name, filter));
      Assert.AreEqual(1, native.Count(name, filter));
      Assert.AreEqual(1, native.CountBySearchExpression(name, "target"));
      writer.TryUpdateEntityFields(new Dictionary<string, object> { { "Id", 1 }, { "Left", "target" } });
      Assert.AreEqual(2, native.Count(name, filter));
      Assert.AreEqual(2, native.CountBySearchExpression(name, "target"));
      writer.TryDeleteEntities(new int[] { 2 });
      Assert.AreEqual(1, native.Count(name, filter));
      Assert.AreEqual(1, native.CountBySearchExpression(name, "target"));
    }

    /// <summary>Measures cold and warm query operation counts, without unstable timing assertions.</summary>
    [TestMethod]
    public void WarmQueryDiagnostics() {
      FilesystemRepository<TestRecord, int> writer = this.Open();
      for (int id = 1; id <= 24; id++) {
        writer.TryAddEntity(new TestRecord { Id = id, Left = id == 1 ? "target" : "other" });
      }
      FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema(),
        useBatchedInventory: true);
      IUniversalRepository native = context.UniversalRepo();
      Assert.AreEqual(1, native.CountBySearchExpression(nameof(TestRecord), "target"));
      DatabaseDiagnostics cold = context.GetDiagnostics();
      Assert.AreEqual(1L, cold.ListingCalls);
      Assert.AreEqual(24L, cold.VersionReads);
      Assert.AreEqual(24L, cold.GraphResolutions);
      Assert.AreEqual(24L, cold.PredicateEvaluations);
      Assert.AreEqual(1, native.CountBySearchExpression(nameof(TestRecord), "target"));
      DatabaseDiagnostics warm = context.GetDiagnostics();
      Assert.AreEqual(1L, warm.ListingCalls - cold.ListingCalls);
      Assert.AreEqual(0L, warm.VersionReads - cold.VersionReads);
      Assert.AreEqual(0L, warm.GraphResolutions - cold.GraphResolutions);
      Assert.AreEqual(23L, warm.PredicateExclusions - cold.PredicateExclusions);
      Assert.AreEqual(1L, warm.PredicateEvaluations - cold.PredicateEvaluations);
      Assert.AreEqual(1L, warm.ResolvedCacheHits - cold.ResolvedCacheHits);
      Assert.AreEqual(0L, warm.Publications);
    }

    /// <summary>Verifies a portable receipt after restarting the context, without replaying a mutation.</summary>
    [TestMethod]
    public void PublicationReceiptVerification() {
      FilesystemRepository<TestRecord, int> writer = this.Open();
      writer.TryAddEntity(new TestRecord { Id = 42, Left = "committed" });
      string file = Directory.GetFiles(_Root, "*.json", SearchOption.AllDirectories).Single();
      byte[] bytes = File.ReadAllBytes(file);
      string digest;
      using (System.Security.Cryptography.SHA256 algorithm = System.Security.Cryptography.SHA256.Create()) {
        digest = BitConverter.ToString(algorithm.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
      }
      string path = "/" + file.Substring(_Root.Length).TrimStart(Path.DirectorySeparatorChar).Replace(Path.DirectorySeparatorChar, '/');
      PublicationReceipt receipt = new PublicationReceipt(path, digest, bytes.LongLength);
      FilesystemAccessContext recovered = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema());
      Assert.AreEqual(PublicationRecoveryStatus.Confirmed, recovered.VerifyPublication(receipt));
      Assert.AreEqual(0L, recovered.GetDiagnostics().Publications);
      PublicationReceipt mismatch = new PublicationReceipt(path, new string('0', 64), bytes.LongLength);
      Assert.AreEqual(PublicationRecoveryStatus.DifferentContent, recovered.VerifyPublication(mismatch));
      File.Delete(file);
      Assert.AreEqual(PublicationRecoveryStatus.Unconfirmed, recovered.VerifyPublication(receipt));
      Assert.ThrowsException<ArgumentException>(() => recovered.VerifyPublication(
        new PublicationReceipt("/other/database.json", digest, bytes.LongLength)));
    }

    /// <summary>Exercises bulk mutation through both adapters with deduplication and fixed selection.</summary>
    [TestMethod]
    public void TypedAndNativeMassupdate() {
      FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema());
      FilesystemRepository<TestRecord, int> typed = context.Repo<TestRecord, int>();
      IUniversalRepository native = context.UniversalRepo();
      typed.TryAddEntity(new TestRecord { Id = 1, Left = "target", Right = "keep" });
      typed.TryAddEntity(new TestRecord { Id = 2, Left = "target", Right = "keep" });
      typed.TryAddEntity(new TestRecord { Id = 3, Left = "other", Right = "keep" });
      Assert.IsTrue(typed.GetCapabilities().SupportsMassupdate);
      Assert.IsTrue(native.GetCapabilities().SupportsMassupdate);
      CollectionAssert.AreEquivalent(new int[] { 1, 2 }, typed.MassupdateBySearchExpression("target",
        new Dictionary<string, object> { { "Left", "changed" } }));
      CollectionAssert.AreEqual(new object[] { 1, 3 }, native.MassupdateByKeys(nameof(TestRecord),
        new object[] { 1, 1, 99, 3 }, new Dictionary<string, object> { { "Right", "bulk" } }));
      System.Linq.Expressions.Expression<Func<TestRecord, bool>> predicate = (record) => record.Left == "changed";
      ExpressionTree filter = System.Data.Fuse.LinqSupport.ExpressionTreeMapper.BuildTreeFromLinqExpression(predicate);
      CollectionAssert.AreEquivalent(new object[] { 1, 2 }, native.Massupdate(nameof(TestRecord), filter,
        new Dictionary<string, object> { { "Left", "final" } }));
      Assert.AreEqual("final", typed.GetEntitiesByKey(new int[] { 1 })[0].Left);
      Assert.AreEqual("bulk", typed.GetEntitiesByKey(new int[] { 1 })[0].Right);
      Assert.AreEqual("keep", typed.GetEntitiesByKey(new int[] { 2 })[0].Right);
      long writes = context.GetDiagnostics().Publications;
      Assert.ThrowsException<ArgumentException>(() => typed.MassupdateByKeys(new int[] { 1 }, new Dictionary<string, object> { { "Id", 9 } }));
      Assert.ThrowsException<ArgumentException>(() => native.MassupdateByKeys(nameof(TestRecord), new object[] { 1 },
        new Dictionary<string, object> { { "Id", 9 } }));
      Assert.AreEqual(writes, context.GetDiagnostics().Publications);
    }

    /// <summary>Proves packed history survives restart and an edit based on an older detached snapshot.</summary>
    [TestMethod]
    public void OfflineHistoryCompactionPreservesAncestry() {
      FilesystemRepository<TestRecord, int> first = this.Open();
      first.TryAddEntity(new TestRecord { Id = 42, Left = "old", Right = "old" });
      FilesystemRepository<TestRecord, int> stale = this.Open();
      TestRecord original = stale.GetEntitiesByKey(new int[] { 42 })[0];
      first.TryUpdateEntityFields(new Dictionary<string, object> { { "Id", 42 }, { "Left", "new" } });
      Assert.ThrowsException<InvalidOperationException>(() => first.CompactHistory(42, false));
      HistoryCompactionResult compacted = first.CompactHistory(42, true);
      Assert.AreEqual(2, compacted.DeletedFiles.Length);
      Assert.AreEqual(0, compacted.RemainingFiles.Length);
      Assert.AreEqual(1, Directory.GetFiles(_Root, "*.json", SearchOption.AllDirectories).Length);
      Assert.AreEqual("new", this.Open().GetEntitiesByKey(new int[] { 42 })[0].Left);
      original.Right = "stale edit";
      stale.TryUpdateEntity(original);
      TestRecord result = this.Open().GetEntitiesByKey(new int[] { 42 })[0];
      Assert.AreEqual("new", result.Left);
      Assert.AreEqual("stale edit", result.Right);
      FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema());
      Assert.IsTrue(context.UniversalRepo().Reconcile(nameof(TestRecord), 42));
      HistoryCompactionResult again = context.UniversalRepo().CompactHistory(nameof(TestRecord), 42, true);
      Assert.AreEqual(3, again.DeletedFiles.Length);
      Assert.AreEqual(1, Directory.GetFiles(_Root, "*.json", SearchOption.AllDirectories).Length);
      Assert.AreEqual("stale edit", this.Open().GetEntitiesByKey(new int[] { 42 })[0].Right);
    }

    /// <summary>Proves compaction preserves a tombstone instead of resurrecting a record.</summary>
    [TestMethod]
    public void OfflineCompactionPreservesTombstone() {
      FilesystemRepository<TestRecord, int> repository = this.Open();
      repository.TryAddEntity(new TestRecord { Id = 42 });
      repository.TryDeleteEntities(new int[] { 42 });
      Assert.AreEqual(2, repository.CompactHistory(42, true).DeletedFiles.Length);
      Assert.IsNull(this.Open().GetEntitiesByKey(new int[] { 42 })[0]);
      Assert.AreEqual(1, Directory.GetFiles(_Root, "*.json", SearchOption.AllDirectories).Length);
    }

    /// <summary>Verifies durable local acknowledgment, restart and stable publication identity.</summary>
    [TestMethod]
    public void DurableWriteBehindRestartsAndFlushes() {
      string journal = Path.Combine(Path.GetTempPath(), "jsonfs-journal-" + Guid.NewGuid().ToString("N"));
      try {
        using (FilesystemAccessContext first = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema(),
          writeMode: DatabaseWriteMode.DurableWriteBehind, journalDirectory: journal, flushBatchSize: 0)) {
          FilesystemRepository<TestRecord, int> typed = first.Repo<TestRecord, int>();
          typed.TryAddEntity(new TestRecord { Id = 42, Left = "queued" });
          typed.TryUpdateEntityFields(new Dictionary<string, object> { { "Id", 42 }, { "Left", "updated" } });
          Assert.AreEqual(2, first.PendingWrites);
          Assert.AreEqual("updated", typed.GetEntitiesByKey(new int[] { 42 })[0].Left);
          Assert.IsNull(this.Open().GetEntitiesByKey(new int[] { 42 })[0]);
          Assert.AreEqual(0L, first.GetDiagnostics().Publications);
        }
        using (FilesystemAccessContext recovered = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema(),
          writeMode: DatabaseWriteMode.DurableWriteBehind, journalDirectory: journal, flushBatchSize: 0)) {
          Assert.AreEqual(2, recovered.PendingWrites);
          Assert.AreEqual("updated", recovered.Repo<TestRecord, int>().GetEntitiesByKey(new int[] { 42 })[0].Left);
          Assert.AreEqual(1, recovered.FlushPendingWrites(1));
          Assert.AreEqual("queued", this.Open().GetEntitiesByKey(new int[] { 42 })[0].Left);
          Assert.AreEqual(1, recovered.FlushPendingWrites());
          Assert.AreEqual(0, recovered.PendingWrites);
        }
        Assert.AreEqual("updated", this.Open().GetEntitiesByKey(new int[] { 42 })[0].Left);
        Assert.AreEqual(2, Directory.GetFiles(_Root, "*.json", SearchOption.AllDirectories).Length);
      } finally {
        if (Directory.Exists(journal)) { Directory.Delete(journal, true); }
      }
    }

    /// <summary>Verifies volatile acknowledgment and explicit drain.</summary>
    [TestMethod]
    public void VolatileWriteBehindFlushes() {
      using (FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema(),
        writeMode: DatabaseWriteMode.VolatileWriteBehind, flushBatchSize: 0)) {
        context.Repo<TestRecord, int>().TryAddEntity(new TestRecord { Id = 42, Left = "queued" });
        Assert.AreEqual(1, context.PendingWrites);
        Assert.AreEqual(1, context.UniversalRepo().CountAll(nameof(TestRecord)));
        Assert.AreEqual(1, context.FlushPendingWrites());
        Assert.AreEqual(0, context.PendingWrites);
        Assert.AreEqual("queued", this.Open().GetEntitiesByKey(new int[] { 42 })[0].Left);
      }
    }

    /// <summary>Checks that normal access triggers a finite deferred publication without a timer.</summary>
    [TestMethod]
    public void PassiveWriteBehindPublishesOnDemand() {
      using (FilesystemAccessContext context = new FilesystemAccessContext(new AfsLocalRepository(_Root), this.Schema(),
        writeMode: DatabaseWriteMode.VolatileWriteBehind, flushBatchSize: 1)) {
        context.Repo<TestRecord, int>().TryAddEntity(new TestRecord { Id = 42, Left = "passive" });
        Assert.IsTrue(System.Threading.SpinWait.SpinUntil(() => context.PendingWrites == 0, 10000));
        Assert.IsNull(context.GetLastFlushError());
        Assert.AreEqual("passive", this.Open().GetEntitiesByKey(new int[] { 42 })[0].Left);
      }
    }

    /// <summary>Independent optional schema extensions coexist and merge without discarding unknown fields.</summary>
    [TestMethod]
    public void GuardedIndependentSchemaEvolution() {
      SchemaRoot left = this.Schema(false);
      left.Entities[0].Fields = left.Entities[0].Fields.Where((field) => field.Name != "Right").ToArray();
      SchemaRoot right = this.Schema(false);
      right.Entities[0].Fields = right.Entities[0].Fields.Where((field) => field.Name != "Left").ToArray();
      foreach (FieldSchema field in left.Entities[0].Fields.Concat(right.Entities[0].Fields)) {
        if (field.Name != "Id") { field.Required = false; }
      }
      SchemaRoot full = this.Schema(false);
      foreach (FieldSchema field in full.Entities[0].Fields) {
        if (field.Name != "Id") { field.Required = false; }
      }
      using (FilesystemAccessContext a = new FilesystemAccessContext(new AfsLocalRepository(_Root), left, guardSchemaEvolution: true))
      using (FilesystemAccessContext b = new FilesystemAccessContext(new AfsLocalRepository(_Root), right, guardSchemaEvolution: true))
      using (FilesystemAccessContext c = new FilesystemAccessContext(new AfsLocalRepository(_Root), full, guardSchemaEvolution: true)) {
        FilesystemRepository<TestRecord, int> typed = a.Repo<TestRecord, int>();
        IUniversalRepository native = b.UniversalRepo();
        typed.TryAddEntity(new TestRecord { Id = 42, Left = "old" });
        TestRecord original = typed.GetEntitiesByKey(new int[] { 42 })[0];
        Dictionary<string, object> other = (Dictionary<string, object>)native.GetEntitiesByKey(nameof(TestRecord), new object[] { 42 })[0];
        original.Left = "A";
        other["Right"] = "B";
        typed.TryUpdateEntity(original);
        native.TryUpdateEntity(nameof(TestRecord), other);
        TestRecord result = c.Repo<TestRecord, int>().GetEntitiesByKey(new int[] { 42 })[0];
        Assert.AreEqual("A", result.Left);
        Assert.AreEqual("B", result.Right);
        a.ValidateSchemaCompatibility();
        SchemaRoot incompatible = this.Schema(false);
        incompatible.Entities[0].Fields.Single((field) => field.Name == "Left").Type = "Int32";
        Assert.ThrowsException<SchemaCompatibilityException>(() =>
          new FilesystemAccessContext(new AfsLocalRepository(_Root), incompatible, guardSchemaEvolution: true));
        SchemaRoot required = this.Schema(false);
        required.Entities[0].Fields.Single((field) => field.Name == "Right").Required = true;
        Assert.ThrowsException<SchemaCompatibilityException>(() =>
          new FilesystemAccessContext(new AfsLocalRepository(_Root), required, guardSchemaEvolution: true));
      }
    }

    /// <summary>Both startup overloads address the same physical database and isolate sibling roots.</summary>
    [TestMethod]
    public void LocalAndProviderRootOverloads() {
      string directory = Path.Combine(_Root, "shared");
      using (FilesystemAccessContext local = new FilesystemAccessContext(directory, this.Schema())) {
        local.Repo<TestRecord, int>().TryAddEntity(new TestRecord { Id = 42, Left = "shared" });
      }
      IAfsRepository provider = new AfsLocalRepository(_Root);
      using (FilesystemAccessContext scoped = new FilesystemAccessContext(provider, "/shared/", this.Schema())) {
        Assert.AreEqual("shared", scoped.Repo<TestRecord, int>().GetEntitiesByKey(new int[] { 42 })[0].Left);
      }
      using (FilesystemAccessContext isolated = new FilesystemAccessContext(provider, "/other", this.Schema())) {
        Assert.IsNull(isolated.Repo<TestRecord, int>().GetEntitiesByKey(new int[] { 42 })[0]);
      }
      Assert.ThrowsException<ArgumentException>(() => new FilesystemAccessContext(provider, "/../outside", this.Schema()));
    }

    /// <summary>A partially published durable intent is retained and repaired only under explicit maintenance.</summary>
    [TestMethod]
    public void RepairInterruptedDurablePublication() {
      string journal = Path.Combine(Path.GetTempPath(), "jsonfs-journal-" + Guid.NewGuid().ToString("N"));
      try {
        using (FilesystemAccessContext context = new FilesystemAccessContext(_Root, this.Schema(),
          writeMode: DatabaseWriteMode.DurableWriteBehind, journalDirectory: journal, flushBatchSize: 0)) {
          context.Repo<TestRecord, int>().TryAddEntity(new TestRecord { Id = 42, Left = "repair" });
          string intentFile = Directory.GetFiles(journal, "*.intent").Single();
          Newtonsoft.Json.Linq.JObject intent = (Newtonsoft.Json.Linq.JObject)Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(intentFile))["payload"];
          byte[] expected = Convert.FromBase64String((string)intent["bytes"]);
          string target = Path.Combine(_Root, ((string)intent["path"]).TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
          Directory.CreateDirectory(Path.GetDirectoryName(target));
          File.WriteAllBytes(target, expected.Take(12).ToArray());
          Assert.ThrowsException<IOException>(() => context.FlushPendingWrites());
          Assert.AreEqual(1, context.PendingWrites);
          Assert.ThrowsException<InvalidOperationException>(() => context.RepairPendingPublication(false));
          Assert.IsTrue(context.RepairPendingPublication(true));
          Assert.AreEqual(0, context.PendingWrites);
          CollectionAssert.AreEqual(expected, File.ReadAllBytes(target));
          Assert.AreEqual("repair", this.Open().GetEntitiesByKey(new int[] { 42 })[0].Left);
        }
      } finally {
        if (Directory.Exists(journal)) { Directory.Delete(journal, true); }
      }
    }

    /// <summary>Missing provider root must fail rather than report a missing record.</summary>
    [TestMethod]
    public void UnavailableLocalRootFailsClosed() {
      string directory = Path.Combine(_Root, "lost");
      using (FilesystemAccessContext context = new FilesystemAccessContext(directory, this.Schema())) {
        FilesystemRepository<TestRecord, int> repository = context.Repo<TestRecord, int>();
        Directory.Delete(directory);
        Assert.ThrowsException<IOException>(() => repository.GetEntitiesByKey(new int[] { 42 }));
      }
    }

    /// <summary>Verifies a torn version does not turn a record into a false absence.</summary>
    [TestMethod]
    public void DamagedVersionFailsClosed() {
      FilesystemRepository<TestRecord, int> repository = this.Open();
      repository.TryAddEntity(new TestRecord { Id = 42 });
      string file = Directory.GetFiles(_Root, "*.json", SearchOption.AllDirectories).Single();
      File.WriteAllText(file, "{}");
      Assert.ThrowsException<InvalidDataException>(() => this.Open().GetEntitiesByKey(new int[] { 42 }));
    }
  }

  [PrimaryIdentity("PK")]
  [PropertyGroup("PK", nameof(TestRecord.Id))]
  public class TestRecord {
    private int _Id;
    private string _Left;
    private string _Right;
    private string _Retired;
    public int Id { get { return _Id; } set { _Id = value; } }
    public string Left { get { return _Left; } set { _Left = value; } }
    public string Right { get { return _Right; } set { _Right = value; } }
    public string Retired { get { return _Retired; } set { _Retired = value; } }
  }
}
