# Epic: AFS-backed JSON filesystem database engine

Status: planned, not implemented. Architecture agreed 2026-12-31.
Companion: [Synchronous replication](https://github.com/SmartStandards/FUSE-fx.RepositoryContract/blob/master/doc/epics/epic-repository-replication.md).
Storage performance companion: [AFS fast paths](https://github.com/KornSW/AbstractFileSystem/blob/master/doc/epics/epic-high-frequency-storage.md).

## Motivation and scope
Build a first-class standalone primary database, not merely a backup adapter. Human-readable granular JSON files enable incremental NAS backups and portable recovery; indexes and memory acceleration should avoid naive filesystem scanning. SmartBroker.G2 is an initial consumer: EF/SQL Server primary, JSONfs secondary on NAS via AFS, synchronous repository decorator outside this package. The database engine owns all performance-related queues and caching. Keep the existing separate repository and NuGet package.

## Existing baseline
JsonFileEngine contains FilesystemRepository<TEntity,TKey>, FilesystemAccessContext, FilesystemRepositoryOptions, FilesystemIndexOptions, CsvIndexManager, FileChangeTracker, EntityAccessor, L1Cache and SimpleCache. Inspected repository constructor and query path still use System.IO directly and scan JSON files; existing options cover retries, cache TTL and capacity. One file per entity, CSV index concepts, Newtonsoft.Json, external keys. Legacy net48 project references older FUSE and AFS packages. Audit existing source and tests, retain sound concepts, consolidate competing implementations and provide migration for existing data. Modernize dependencies and targets consistently with the ecosystem.

## Binding design
- Original synchronous IRepository<TEntity,TKey> contract; existing FUSE query/filter, key and schema semantics; integrate IDataStore and universal adapters as appropriate.
- All persistent operations through AFS, including journal, indexes, metadata and recovery. No direct filesystem bypass or provider-specific paths. Do not extend IAfsRepository.
- JSON data and committed journal are authoritative; indexes and read models rebuildable.
- All buffering, retries, scheduling, cache and flush policy live here, never in the replication wrapper.
- No async/await; controlled worker thread and synchronous public methods. No Windows-only interop without approval.
- Newtonsoft.Json, safe canonical key encoding, explicit format versions, no unsafe type deserialization.
- Existing AFS contract supports OTP create/push/pull, exact key existence, attribute searches and value ranges. Use existing operations; cross-reference AFS epic for efficient provider implementations, not new interface methods.

## Top-down usage
A consumer configures an AFS provider and a JSONfs store with read cache and write policy, then obtains the standard typed repository. Standalone local primary and NAS secondary use exactly the same engine. SmartBroker passes the resulting repository alongside EF to the FUSE decorator; no application queue. API names are not yet fixed.

## Requirements
| ID | Requirement |
|---|---|
| J01 | Full typed repository semantics, including fieldbag differences, returned keys, missing keyed slots, mass updates, key changes, sorting before paging, counts and capability reporting. |
| J02 | Configurable no-cache, bounded L1 entity cache, or indexed in-memory working set. Read-your-writes even before flush. |
| J03 | Evaluate Effort, existing FUSE in-memory repositories, simple dictionary/index implementations and other embedded read models. Benchmark query semantics, EF6 vs modern .NET compatibility, memory, startup, licensing and maintenance; no unapproved dependency. |
| J04 | Configurable write-through, durable write-behind and explicitly opt-in volatile write-behind. |
| J05 | Bounded ordered immutable work queue; backpressure or explicit failure, never silent dropping. Batch/coalesce only if semantics preserved. |
| J06 | Controlled retries, degraded health, pending bytes/count, oldest pending age, durable checkpoint, explicit flush and shutdown drain deadline. |
| J07 | Crash-safe journal replay, idempotency, torn-tail detection, delete tombstones and key-change ordering. |
| J08 | Rebuildable indexes, schema-derived key/secondary indexes; warm indexed queries must avoid directory scans. |
| J09 | AFS-only file operations; provider-specific guarantees must be validated, not inferred. |
| J10 | Initial single coordinated writer per logical database; external modifications unsupported unless an explicit safe refresh policy is selected. |
| J11 | One JSON record per entity/key preferred, optional directory partitioning; safe reversible composite keys and collision/path traversal prevention. |
| J12 | Explicit initial load, validation, backup-source recovery and migration; NAS owns snapshots. |

## Read model
Evaluate existing L1Cache and SimpleCache first. A full memory read model can make filtering and projection independent of network latency, while bounded caches suit large databases. Use detached copies or immutable snapshots, index updates and logical deletes immediately on accepted writes. Never evict dirty data. Preserve FUSE custom field semantics, stable sorting and paging, missing keys and projections. Measure indexed warm reads, cold startup, memory pressure and rebuild. Effort is an investigation candidate, not an approved dependency or second authority.

## Durability and configuration
| Mode | Acknowledgement | Risk |
|---|---|---|
| WriteThrough (proposed default) | Durable provider-confirmed record or journal commit | Limited by actual provider guarantee |
| DurableWriteBehind | Replayable journal committed to configured durable storage before success; materialization later | Journal survival determines RPO |
| VolatileWriteBehind | Logical change accepted in memory | Acknowledged unflushed data may be lost |

For VM loss a local spool is not independent protection. A NAS journal incurs remote latency but can reduce per-entity materialization roundtrips. Do not claim zero loss for buffered mode or unsupported provider durability. Configurable queue byte/count limits, max flush delay, batch size, retry/backoff, cache TTL/bytes/count, index selection and shutdown deadline. Reject unsupported durable mode instead of silently downgrading. Keep a single ordered logical writer and synchronize readers with accepted changes; retry idempotently; checkpoint only verified durable data. Never replay older writes over newer state or resurrect deleted rows. Multi-entity atomic transactions are future scope unless proven.

## AFS storage and fast access
Use exact file keys when descriptor semantics permit; exact Directory filter for direct files; GetValueRange for subareas; narrow prefix/partition searches and batch LoadFileAttributes only when needed. Do not conflate Directory with FileFullName glob semantics. Avoid repeated capabilities/descriptor discovery, existence preflights and unnecessary metadata; preserve authorization and OTP completion. The AFS performance epic owns internal query planning, provider fast paths, session/listing optimizations and contract parity. No JSONfs-specific logic in AFS; only documentation cross-links.
The current IAfsRepository overwrite operation explicitly truncates on begin; it does not promise atomic replacement or fsync. Use a recoverable versioned-file/journal protocol with validated commits, preserving old valid data, or reject a mode the provider cannot guarantee. Never assume UpdateKey is atomic replacement. Audit local/SMB, FTP/SFTP and other provider semantics; preserve locks and cleanup OTPs. External NAS snapshots may catch an in-flight batch: recover to a verified checkpoint and report any inconsistency. No native snapshot scheduler.

## Development plan
1. Audit repository, AFS contracts/providers, existing tests and old format; baseline local and SMB performance.
2. Consolidate AFS storage and canonical keys, schema/manifest, safe write-through and crash recovery.
3. Complete contract semantics and shared conformance tests.
4. Benchmark read model alternatives; implement selected bounded/indexed strategies with correct invalidation.
5. Implement configurable ordered write-behind, durable journal, replay, flush and backpressure; fault injection.
6. Benchmark local/SMB and remote providers, coordinate generic AFS improvements; package independently.
7. Document configuration, limits, recovery and examples. SmartBroker integration is separate later work.

## Acceptance criteria
Contract conformance for every method, generated/external and composite keys, projection/filter/paging parity, concurrent read/write, mutation isolation, bounded memory, no direct filesystem access, no dirty eviction, restart during every commit phase, network outage and uncertain acknowledgement, retry/replay/delete/key-change, queue saturation, shutdown, full recovery from durable JSON/journal and externally captured NAS state. Benchmark p50/p95/p99 latency, throughput, memory, startup and recovery on 1k/10k/100k entities with local and SMB storage, cold/warm caches and mixed workloads. No arbitrary performance promises before baseline. Include tests proving unrelated directories are not scanned for keyed access and warm indexed queries do not require file enumeration.

## Open decisions
Exact API and configuration names, format migration, selected memory engine, AFS durable commit protocol, default bounds, supported provider matrix and measured performance targets. No implementation authorized by this epic alone.


## Owner clarification: incremental delivery and lossless schema evolution (2026-12-31)

Deliver usable vertical slices rapidly; do not defer basic CRUD until enterprise caching, indexing and journal features are complete. Preserve package and useful entry point identities, but remove experimental implementations and allow breaking changes. One JSON file per logical entity record is the mandatory initial layout. Keep storage, schema, query execution, indexing, caching and persistence coordination separate; initial implementations may be simple but must not falsely advertise unsupported capabilities.

The persisted full JObject is authoritative, not the current typed CLR projection. Store and expose the active FUSE SchemaRoot, support explicit schema registration and compare schema versions. Unknown/retired fields survive reads, full entity updates, partial field updates, cache eviction, restart and replication of the active projection. Merge only active writable fields into the original document; never silently replace the entire document with a typed projection. New optional fields may remain absent until written; defaults are a projection policy and must not silently overwrite old data. Reintroducing a compatible field exposes its retained value. Renames, incompatible type changes, key/index changes and new required fields need explicit migration rules; preserve original values or reject incompatible migration rather than coercing or discarding data. Explicit destructive purge is outside default behavior. Schema changes must not automatically rewrite all files. Validate unique indexes and schema compatibility before activation; rebuild derived indexes as needed. Test remove/re-add, update while hidden, nested JSON preservation, incompatible conversion, restart and failed migration. No automatic migration of the old experimental on-disk format is required.
