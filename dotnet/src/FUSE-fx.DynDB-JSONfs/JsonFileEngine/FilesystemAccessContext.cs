using System;
using System.Collections.Generic;
using System.Data.ModelDescription;
using System.IO.Abstraction;
using System.IO;
using System.Linq;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace System.Data.Fuse.JsonFileEngine {
  /// <summary>Explicit schema and repository lifecycle for a logical JSON database.</summary>
  public sealed class FilesystemAccessContext : IDisposable {
    private readonly AfsVersionStorage _Storage;
    private readonly DiagnosticCounters _Diagnostics = new DiagnosticCounters();
    private readonly VersionCache _Cache;
    private readonly ResolvedRecordCache _Resolved;
    private readonly PredicateResultIndex _Predicates;
    private readonly SchemaRoot _Schema;
    private readonly string _Root;
    private readonly string _SchemaId;
    private readonly SchemaRegistry _Registry;

    private readonly Dictionary<Type, object> _Repositories = new Dictionary<Type, object>();
    private readonly Dictionary<string, VersionedEntityStore> _Stores = new Dictionary<string, VersionedEntityStore>(StringComparer.Ordinal);
    private FilesystemUniversalRepository _Universal;

    /// <summary>Opens a database in a local directory, mounted volume or UNC share.
    /// Uses the original AFS local provider; no separate filesystem engine is created.
    /// </summary>
    public FilesystemAccessContext(string localRootPath, SchemaRoot schema, string databaseName = "jsondb", int maxVersionBytes = 16777216, int cacheEntries = 2048, long cacheBytes = 33554432, int resolvedCacheEntries = 1024, long resolvedCacheBytes = 16777216, bool useBatchedInventory = false, int predicateIndexEntries = 8192, long maxPendingVisibilityBytes = 67108864, DatabaseWriteMode writeMode = DatabaseWriteMode.WriteThrough, string journalDirectory = null, int flushBatchSize = 32, int flushRetryDelayMilliseconds = 5000, bool guardSchemaEvolution = false)
      : this(CreateLocalProvider(localRootPath), schema, databaseName, maxVersionBytes, cacheEntries, cacheBytes, resolvedCacheEntries, resolvedCacheBytes, useBatchedInventory, predicateIndexEntries, maxPendingVisibilityBytes, writeMode, journalDirectory, flushBatchSize, flushRetryDelayMilliseconds, guardSchemaEvolution) {
    }

    /// <summary>Opens a database below an explicit absolute provider-relative AFS directory.</summary>
    public FilesystemAccessContext(IAfsRepository storage, string providerRootPath, SchemaRoot schema, string databaseName = "jsondb", int maxVersionBytes = 16777216, int cacheEntries = 2048, long cacheBytes = 33554432, int resolvedCacheEntries = 1024, long resolvedCacheBytes = 16777216, bool useBatchedInventory = false, int predicateIndexEntries = 8192, long maxPendingVisibilityBytes = 67108864, DatabaseWriteMode writeMode = DatabaseWriteMode.WriteThrough, string journalDirectory = null, int flushBatchSize = 32, int flushRetryDelayMilliseconds = 5000, bool guardSchemaEvolution = false)
      : this(storage, schema, databaseName, maxVersionBytes, cacheEntries, cacheBytes, resolvedCacheEntries, resolvedCacheBytes, useBatchedInventory, predicateIndexEntries, maxPendingVisibilityBytes, writeMode, journalDirectory, flushBatchSize, flushRetryDelayMilliseconds, guardSchemaEvolution, providerRootPath) {
    }

    /// <summary>Normalizes an OS directory and creates it when necessary.</summary>
    private static IAfsRepository CreateLocalProvider(string localRootPath) {
      if (string.IsNullOrWhiteSpace(localRootPath)) { throw new ArgumentException("Local root path required.", nameof(localRootPath)); }
      string fullPath = Path.GetFullPath(localRootPath);
      Directory.CreateDirectory(fullPath);
      return new AfsLocalRepository(fullPath, true);
    }

    /// <summary>Normalizes a literal AFS directory without allowing traversal or wildcard filters.</summary>
    private static string NormalizeProviderRoot(string rootPath) {
      if (string.IsNullOrWhiteSpace(rootPath) || !rootPath.StartsWith("/", StringComparison.Ordinal)) {
        throw new ArgumentException("Absolute AFS root path required.", nameof(rootPath));
      }
      if (rootPath.IndexOfAny(new char[] { '\\', '*', '?', '[', ']', '{', '}', '!', ':', '\0' }) >= 0 ||
          rootPath.Split('/').Any((segment) => segment == "." || segment == "..")) {
        throw new ArgumentException("AFS root must be a literal directory without traversal.", nameof(rootPath));
      }
      return string.Join("/", rootPath.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries).Select((segment) => segment)).Insert(0, "/").TrimEnd('/');
    }

    /// <summary>Opens a database with an explicitly supplied FUSE schema.</summary>
    public FilesystemAccessContext(IAfsRepository storage, SchemaRoot schema, string databaseName = "jsondb", int maxVersionBytes = 16777216, int cacheEntries = 2048, long cacheBytes = 33554432, int resolvedCacheEntries = 1024, long resolvedCacheBytes = 16777216, bool useBatchedInventory = false, int predicateIndexEntries = 8192, long maxPendingVisibilityBytes = 67108864, DatabaseWriteMode writeMode = DatabaseWriteMode.WriteThrough, string journalDirectory = null, int flushBatchSize = 32, int flushRetryDelayMilliseconds = 5000, bool guardSchemaEvolution = false, string rootPath = "/") {
      if (schema == null) { throw new ArgumentNullException(nameof(schema)); }
      AfsLocalRepository local = storage as AfsLocalRepository;
      if (local != null) { local.EnableStrictEnumeration(); }
      if (string.IsNullOrWhiteSpace(databaseName)) { throw new ArgumentException("Database name required.", nameof(databaseName)); }
      _Resolved = new ResolvedRecordCache(resolvedCacheEntries, resolvedCacheBytes);
      _Predicates = new PredicateResultIndex(predicateIndexEntries);
      _Cache = new VersionCache(cacheEntries, cacheBytes, _Diagnostics);
      _Root = NormalizeProviderRoot(rootPath) + "/jsondb-" + VersionCodec.Hash(databaseName);
      JObject snapshot = JObject.FromObject(schema);
      _Schema = snapshot.ToObject<SchemaRoot>();
      _SchemaId = VersionCodec.Hash(VersionCodec.Canonical(snapshot).ToString(Formatting.None));
      _Storage = new AfsVersionStorage(storage, maxVersionBytes, _Diagnostics, useBatchedInventory, maxPendingVisibilityBytes, writeMode, journalDirectory, _Root, flushBatchSize, flushRetryDelayMilliseconds);
      _Registry = new SchemaRegistry(_Storage, _Root);
      try {
        if (guardSchemaEvolution) {
          this.RegisterSchema();
          _Storage.SetPublicationGuard(() => _Registry.Check(_Schema));
        }
        _Storage.TryTriggerFlush();
      } catch {
        _Storage.Dispose();
        throw;
      }
    }

    /// <summary>Returns the number of deferred provider publications.</summary>
    public int PendingWrites { get { return _Storage.PendingWrites(); } }

    /// <summary>Requests a finite deferred flush if the retry gate permits it.</summary>
    public bool TryTriggerFlush() {
      return _Storage.TryTriggerFlush();
    }

    /// <summary>Reports the last deferred flush error without silently discarding queued writes.</summary>
    public Exception GetLastFlushError() {
      return _Storage.GetLastFlushError();
    }

    /// <summary>Synchronously drains up to the requested number of queued intents.</summary>
    public int FlushPendingWrites(int maximum = int.MaxValue) {
      return _Storage.FlushPendingWrites(maximum);
    }

    /// <summary>Repairs an interrupted queued publication under explicitly confirmed exclusive maintenance.</summary>
    public bool RepairPendingPublication(bool offlineMaintenanceConfirmed) {
      return _Storage.RepairPendingPublication(offlineMaintenanceConfirmed);
    }

    /// <summary>Closes the local spool lease. Durable unflushed intents survive restart.</summary>
    public void Dispose() {
      _Storage.Dispose();
    }

    /// <summary>Returns cumulative, thread-safe operation counters for this database context.</summary>
    public DatabaseDiagnostics GetDiagnostics() {
      return _Diagnostics.Snapshot();
    }

    /// <summary>Verifies a previously attempted publication, including after a context restart.
    /// No mutation is replayed. An unconfirmed result must not be interpreted as a failed write.
    /// Only paths within this logical database are accepted.
    /// </summary>
    public PublicationRecoveryStatus VerifyPublication(PublicationReceipt receipt) {
      if (receipt == null) { throw new ArgumentNullException(nameof(receipt)); }
      string path = receipt.VersionPath;
      if (!path.StartsWith(_Root + "/", StringComparison.Ordinal) ||
          path.IndexOf('\\') >= 0 || path.Split('/').Any((segment) => segment == "." || segment == "..") ||
          !path.EndsWith(".json", StringComparison.Ordinal)) {
        throw new ArgumentException("Receipt is outside the database scope.", nameof(receipt));
      }
      return _Storage.VerifyPublication(receipt);
    }

    /// <summary>Persists the configured schema as an immutable version. Call during explicit database installation or schema registration.</summary>
    public void RegisterSchema() {
      _Registry.Check(_Schema);
      string area = _Root + "/schemas/" + _SchemaId;
      JObject document = JObject.FromObject(_Schema);
      foreach (string file in _Storage.List(area)) {
        JObject stored = VersionCodec.Decode(_Storage.Read(file));
        if (!JToken.DeepEquals(VersionCodec.Canonical(stored), VersionCodec.Canonical(document))) {
          throw new InvalidOperationException("Schema identity collision.");
        }
        return;
      }
      string name = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".json";
      // Schema definitions must be visible before records refer to them, including deferred modes.
      _Storage.PublishSchema(area + "/" + name, VersionCodec.Encode(document));
      _Registry.Check(_Schema);
    }

    /// <summary>Checks all currently known immutable projections without changing the database.</summary>
    public void ValidateSchemaCompatibility() {
      _Registry.Check(_Schema);
    }

    /// <summary>Returns a detached copy of the active schema.</summary>
    public SchemaRoot GetSchemaRoot() {
      return JObject.FromObject(_Schema).ToObject<SchemaRoot>();
    }

    /// <summary>Returns the shared storage scope for an active schema entity.</summary>
    internal VersionedEntityStore GetStore(string entityName) {
      lock (_Repositories) {
        if (!_Schema.Entities.Any((entity) => entity.Name == entityName)) { throw new ArgumentException("Unknown schema entity: " + entityName); }
        VersionedEntityStore store;
        if (!_Stores.TryGetValue(entityName, out store)) {
          store = new VersionedEntityStore(_Storage, _Root + "/records-" + VersionCodec.Hash(entityName), _SchemaId, _Cache, _Resolved, _Predicates, _Diagnostics);
          _Stores.Add(entityName, store);
        }
        return store;
      }
    }

    /// <summary>Obtains the native universal repository without registering CLR types.</summary>
    public FilesystemUniversalRepository UniversalRepo() {
      lock (_Repositories) {
        if (_Universal == null) { _Universal = new FilesystemUniversalRepository(this, _Storage.GetOriginIdentity() + _Root); }
        return _Universal;
      }
    }

    /// <summary>Obtains a typed repository using the FUSE schema key definition.</summary>
    public FilesystemRepository<TEntity, TKey> Repo<TEntity, TKey>() where TEntity : class {
      lock (_Repositories) {
        object existing;
        if (_Repositories.TryGetValue(typeof(TEntity), out existing)) {
          return (FilesystemRepository<TEntity, TKey>)existing;
        }
        FilesystemRepository<TEntity, TKey> repository = new FilesystemRepository<TEntity, TKey>(
          this.GetStore(typeof(TEntity).Name),
          this.GetSchemaRoot(), _Storage.GetOriginIdentity() + _Root + "/" + typeof(TEntity).Name);
        _Repositories.Add(typeof(TEntity), repository);
        return repository;
      }
    }
  }
}
