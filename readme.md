# FUSE-fx.DynDB-JSONfs

Experimental decentralized AFS-backed JSON database. Current code is an **unverified MVP candidate**; see [implementation backlog](doc/work/backlog.md) and [engine epic](doc/epics/epic-jsonfs-database-engine.md).

```csharp
SchemaRoot schema = ModelReader.GetSchema(new Type[] { typeof(Trade) }, true);
IAfsRepository storage = new AfsLocalRepository(rootFolder);
FilesystemAccessContext context = new FilesystemAccessContext(storage, schema);
context.RegisterSchema();
IRepository<Trade, int> trades = context.Repo<Trade, int>();
```

All writes publish immutable versions; no automatic deletion of history. Independent writers can publish concurrent intents. Reads reconcile compatible top-level edits and throw on unresolved overlap. No strict global uniqueness, transactions, automatic retention or arbitrary FUSE filtering yet. Use a new database directory; the experimental old file layout is not supported.

Run the net8 test project using dotnet test. Real OneDrive and SMB qualification is pending.

## Native schema-only access

```csharp
IUniversalRepository native = context.UniversalRepo();
Dictionary<string, object>[] rows = native.GetEntityFieldsByKey(
  "Trade", new object[] { 42 }, new string[] { "Id", "Balance" });
```

No entity CLR class or typed facade is needed. Native keyed CRUD, references and unfiltered scans are implemented; structured filters, sorting, text search and bulk updates await shared schema-driven FUSE support. Scalar schema types are explicitly supported; complex field types and full constraint semantics remain open.

## Temporary upstream source build
If the required FUSE package has not been published, clone FUSE-fx.RepositoryContract alongside this repository and pass `-p:FuseSourceRoot=<absolute-checkout-path>` to dotnet build/test. The project reference compiles the corresponding framework target directly. Normal builds use NuGet; do not publish packages from temporary source builds. CI pins the upstream source revision for reproducibility.

### Optional batched record discovery

Pass `useBatchedInventory: true` to FilesystemAccessContext only for a provider qualified for complete child-area wildcard listing. This replaces N+1 contract-level discovery calls with one table inventory query. Native backend roundtrips depend on the provider; exact listings remain default. The resolved snapshot cache has a shared context budget controlled by `resolvedCacheEntries` and `resolvedCacheBytes` (zero disables it).

### Diagnostics

`context.GetDiagnostics()` returns cumulative counters for one context, shared by typed and native repositories. Compare before/after snapshots to measure listing calls, version reads, bytes, acknowledged publications, cache hits, graph resolutions and native predicate exclusions. No record payloads or credentials are logged. Counter snapshots are individually atomic but not transactional; AFS contract calls are not equivalent to physical network requests.

### Scale benchmarks

Run the isolated workload from the repository root:

```powershell
dotnet run --project dotnet/test/FUSE-fx.DynDB-JSONfs.Benchmarks/FUSE-fx.DynDB-JSONfs.Benchmarks.csproj -c Release -- 1000
```

Use 10000 or 100000 for larger workloads. An optional second argument is an existing local or mounted filesystem parent directory. Only a newly generated benchmark child directory is populated and deleted. Supply the existing FuseSourceRoot MSBuild switch if the required NuGet package is unavailable. The benchmark emits JSON lines with elapsed times, counts and diagnostic deltas; no timing thresholds. CI runs the 1k workload, and the manually triggered scale workflow stores logs as an artifact. Real OneDrive tests require separate provider setup. Fixed cache budgets are held constant across scales.

### Explicit offline history compaction

`typed.CompactHistory(key, true)` or `context.UniversalRepo().CompactHistory(entityName, key, true)` packs complete logical ancestry into a verified checkpoint and then removes redundant physical files. **The caller must stop all readers/writers, upgrade all clients to archive-aware code, verify an independent backup and confirm a complete durable provider inventory before passing true.** This is a lossless physical file-count optimization, not bounded logical retention. Old publication receipts may no longer locate removed physical files. Maximum version size limits compaction. Automatic cleanup is not enabled. The normal Reconcile operation only publishes a merge checkpoint and never deletes files.

### Deferred publication

Use `writeMode: DatabaseWriteMode.VolatileWriteBehind` or `writeMode: DatabaseWriteMode.DurableWriteBehind, journalDirectory: localPath` on FilesystemAccessContext. Default is WriteThrough. Deferred mutations are locally visible; durable mode persists the exact immutable publication intent before returning. Call `FlushPendingWrites()` to publish in FIFO order; `PendingWrites` reports the remaining queue. Dispose releases the journal lease; durable pending intents survive restart. Volatile pending writes must be flushed before disposal. The local journal must be on reliable storage, outside the provider root, and owned by one context. Deferred modes start finite flush tasks on access (default batch 32), with one task per context and a retry gate (default five seconds after an I/O failure). No timer, recurring worker or autonomous retry loop. Set `flushBatchSize: 0` for fully manual draining. `TryTriggerFlush()` requests an eligible batch; `GetLastFlushError()` exposes failures. Disposal joins the active batch before releasing the journal lease. Without further access or explicit flushing, queued work may remain pending. A provider partial-file collision blocks the queue rather than overwriting history. Offline provider listing failures still fail reads. File flush and rename do not guarantee directory metadata durability on every OS/filesystem.


## Evolutionary multi-schema database (MVP)

Each client supplies an independent FUSE SchemaRoot as a projection, never as the globally active schema.
Schema identities are SHA256 fingerprints of immutable definitions. Shared entity and field names denote the same persistent semantics; ordered primary identity members and their declared types must remain identical. Optional additive fields, independent branches, hidden fields and distinct entity sets are permitted. A hidden field is not a deletion. Common fields must retain type and requiredness; required fields cannot be introduced into an existing entity when another registered projection omits them. Renaming is not a migration: it creates a distinct field unless an explicit external migration copies values. Field names must not be reused for a different meaning.

Guarded MVP mode uses guardSchemaEvolution: true for **every** writer. It registers the local schema synchronously before record operations and checks all discovered immutable schema registrations pairwise on startup, explicit registration and mutation admission/flush. Existing installations must register all historical schema definitions before enabling the guard; unregistered historical schemas and nonparticipating clients are not protected. The default remains legacy unguarded mode to avoid unexpected changes to existing installations. No mutable master schema, central coordinator or timer is introduced. Provider listings are eventually consistent; simultaneous incompatible registrations may both appear successful until discovery converges. Subsequent guarded checks fail closed, but this is not distributed atomic admission. Coordinate incompatible schema changes externally, including stopping all writers and draining journals. No automatic type conversion, required-field backfill, key rewrite or destructive migration is provided in MVP. Constraints beyond type/requiredness and semantic meaning require application-level enforcement. Use a new logical database for incompatible migrations and an explicit verified export/transform/import. Retain the source database until cutover is validated.

### Startup overloads

```csharp
using (FilesystemAccessContext local = new FilesystemAccessContext(@"D:\\Data\\Customers", schema)) { }
using (FilesystemAccessContext unc = new FilesystemAccessContext(@"\\\\nas\\share\\Customers", schema)) { }
using (FilesystemAccessContext remote = new FilesystemAccessContext(afsProvider, "/Customers", schema)) { }
```
The local overload creates the directory if needed and instantiates the original AfsLocalRepository. Provider roots are literal absolute AFS paths, not OS paths. All modes preserve the existing hashed database-name child directory and accept the same engine options. The original constructor remains supported. Local/UNC access uses operating-system credentials; no special Windows interop or SMB client is introduced.

### Provider failures and interrupted intents

Local AFS providers are switched to strict enumeration automatically. This requires AFS.Common containing the strict enumeration implementation (anticipated 2.5.1). For remote providers, listing exceptions must propagate; the contract cannot detect swallowed failures. `RepairPendingPublication(true)` is an explicit offline repair of the oldest queued intent, requiring all other clients stopped and a verified backup. Only empty or exact truncated-prefix content is eligible for deletion and recreation at the original immutable path. Valid divergent content, unreadable files and non-prefix corruption are rejected. The journal is retained until exact readback. No automatic destructive repair, timer or worker. Write-through receipts without retained payload cannot reconstruct missing bytes; restore from backup or use durable write-behind.
