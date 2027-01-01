# Epic: Decentralized versioned JSON filesystem database

Status: **approved direction / design in progress / not implemented**. Consolidated 2026-12-31.
This document replaces the earlier mutable-file, mandatory journal and central-coordinator proposals in this epic. Git history retains them.
Companions: [FUSE synchronous replication](https://github.com/SmartStandards/FUSE-fx.RepositoryContract/blob/master/doc/epics/epic-repository-replication.md), [AFS storage fast paths](https://github.com/KornSW/AbstractFileSystem/blob/master/doc/epics/epic-high-frequency-storage.md).

## 1. Motivation and scope

A first-class JSON database usable as primary storage or as a secondary repository for SmartBroker.G2 (EF/SQL Server primary, AFS/NAS secondary). Many independent processes can write the same logical database. OneDrive is the high-latency, quota-limited worst case. Optimize for minimal remote calls, not minimal CPU. No mandatory central coordinator, lock files, per-mutation audit files, heartbeat writes, global index updates or separate remote journal. Preserve every accepted concurrent intent until resolved; never silently lose fields.

Retain Git repository, NuGet package FUSE-fx.DynDB-JSONfs, namespace System.Data.Fuse.JsonFileEngine, shared-project structure and useful FilesystemAccessContext / FilesystemRepository<TEntity,TKey> entry points. Remove experimental CSV WAL/index, duplicate caches, local-only file watcher and direct System.IO persistence. No backward compatibility or legacy data migration. Modernize all NuGet references, packaging and tests consistently for existing targets net48/net8/net10, subject to verified upstream compatibility. No changes to FUSE or AFS from this implementation. Original synchronous IRepository<TEntity,TKey>; Newtonsoft.Json; no async/await; controlled worker threads if needed; follow SmartStandards skills.

## 2. Why immutable versions

Current AFS has no portable compare-and-swap or atomic read-modify-write. Local overwrite truncates on begin; OneDrive spools then uploads with conflictBehavior=replace and no conditional revision in inspected path; remote base spools before commit. OTP alone does not provide distributed locking. A mutable document plus timestamp, read-back or retry cannot prevent lost updates. Instead publish a new, uniquely named immutable file for every changed logical record. Multiple versions can temporarily exist; one surviving full checkpoint per entity is the steady-state goal, not a hard invariant. No global mutable head pointer. All authoritative state resides in valid immutable versions; cache/index/manifest hints are derived. Optional stronger consistency may later use genuinely coordinated or provider-conditional mechanisms, never required for basic decentralized operation.

## 3. Physical layout and identity

Example (illustrative, layout versioned):
    /db/schema/<schema-id>.json
    /db/records/<type-id>/<shard>/<canonical-key>/<utc-sort-hint>-<version-id>.json

Stable schema type identifiers, canonical FUSE key representation (including composite keys), safe bounded lowercase encoding/hash, verify actual canonical key in envelope to detect collisions. No path traversal, case-folding collision, locale-specific encoding or unbounded filename length. Per-record area enables one exact Directory listing; benchmark flat sharded areas vs per-record areas for table scans. Sharding algorithm immutable for a layout version; no folder per version. File names include UTC timestamp for ordering only and full random UUID or equally collision-resistant identifier. Clock skew, duplicate timestamps, offline writers and late upload visibility are normal; timestamps never determine causal order, winner or cleanup safety. Use exact Directory filters and keys; do not assume arbitrary DMS keys are paths. Initially support path-key providers with verified behavior; reject incompatible providers explicitly.

Version envelope (illustrative):
    {
      "_meta": {
        "formatVersion": 1,
        "typeId": "Trade",
        "key": [4711],
        "versionId": "full-uuid",
        "parents": ["full-parent-uuid"],
        "schemaId": "schema-content-hash",
        "mutationIds": ["stable-operation-uuid"],
        "createdUtc": "2026-12-31T16:51:02Z",
        "kind": "snapshot",
        "coverage": {},
        "integrity": "sha256-of-canonical-payload"
      },
      "data": {"Id":4711,"Balance":1500,"Rating":4},
      "intent": [
        {"path":"/Balance","before":{"present":true,"value":1000},
         "after":{"present":true,"value":1500}}
      ]
    }

Metadata separate from user fields. Full lossless JObject per live version; intent stores original and proposed values only for changed paths, with explicit missing/null distinction. Parents identify causal predecessors; merges can reference multiple parents. A delete is a tombstone version, never a direct physical delete. Version identity separate from stable logical operation identity. Integrity covers all semantic content including identity, parents, data and intent (exclude checksum itself); deterministic canonical encoding and strict parse/size limits. Integrity detects torn/corrupt content, not malicious tampering. Reject malformed, mismatched key/path, cyclic or inconsistent versions. No arbitrary type activation. Keep complete content in memory before publishing, one OTP push when possible.

## 4. Publication protocol and acknowledgements

1. Capture immutable base snapshot or explicit patch and stable operation ID. Validate against active schema and key.
2. Compute actual intent, preserving inactive fields. Skip unchanged mutation, including identical replays already proven applied.
3. Build complete envelope and checksum. Allocate fresh version filename. Never overwrite an existing version. Use TryBeginCreateNewFile and a single final TryPushFileContent for small documents. Verify returned intended key; only consider publication successful after provider acknowledgement. Cleanup OTP according to provider semantics; ContentOperationComplete may commit partial push, not abort, so invalid content must remain invalid.
4. On uncertain outcome, targeted read of attempted version; if valid and identical, acknowledge; if absent/incomplete and retry is permitted, publish fresh filename with same operation ID. Do not truncate or overwrite uncertain attempt. Deduplicate logical mutation across attempts, including numeric deltas. If no proof, surface unknown outcome, not definite failure.
5. Update local immutable cache/read-your-writes overlay. Optionally discover competing versions immediately, on next read, or during bounded background reconciliation. No mandatory second write for conflict-free publication.

AFS create can expose an empty file before final content, and remote create behavior may not guarantee exclusive creation; collision-resistant unique filenames and validation are essential. Readers ignore incomplete candidates for resolved view but track/retry them; never declare conflict-free completeness if listing/read failed. A corrupt or incomplete sole version is not a nonexistent entity. Never clean a candidate solely because it is old by client clock. Provider acknowledgement is not proof of fsync, independent NAS survival or atomic visibility. Validate provider-specific durability; no universal zero-RPO guarantee.

Acknowledgement modes:
- Published (proposed default): valid version accepted by provider; not a promise of resolved global state or immediate visibility to other instances.
- PublishAndReconcile: publish and attempt fresh discovery/merge; still no linearizability because concurrent or delayed versions may arrive later. Report unresolved conflict explicitly including accepted mutation ID.
- VolatileWriteBehind: explicitly opt-in; pending changes visible locally, may be lost on process/VM failure.
- DurableWriteBehind: optional later, replayable spool with explicit durability domain; immutable versions already act as remote history, do not add mandatory remote WAL. Local spool is not NAS backup.

Original IRepository cannot carry rich publication status on all methods; success in default mode means published intent, not globally unique/serializable success. Explicit JSONfs status/patch API, diagnostics and exceptions distinguish pending, published, conflicted, unknown and rejected. Do not silently downgrade existing FUSE guarantees or advertise unsupported capabilities.

## 5. Discovery and version graph

List exact record area, compare names with cached version catalog, fetch only new/unknown or invalidated candidates. No repeated root traversal or per-file stat calls. Listing must be complete for the scope (all pages); partial/stale listings are not evidence of absence. Read cache may retain a locally published valid version even if listing is delayed. Never infer heads solely from newest filename. Resolve valid DAG by parent/coverage references, retaining all maximal incomparable heads. Missing parent may be delayed, compacted or genuinely lost; distinguish via proven checkpoint coverage, not age. Missing evidence yields pending/unresolved, never destructive guess. Cache validated graph and immutable base snapshots; incremental resolution avoids rereading known versions. On reads return resolved state or explicit conflict, not arbitrarily latest timestamp. Optional stale-resolved read must expose freshness and conflict status outside ordinary IRepository; default unresolved read fails explicitly. Do not persist a merge simply because a read happened unless configured reconciliation policy requires it.

For multiple concurrent merges: each may publish a distinct valid merge with overlapping ancestry. Collapse identical semantic results in memory; deduplicate by causal operation IDs, not file count. A subsequent consolidator may publish a common descendant; deterministic merge of identical inputs and rules must produce the same semantic state independent of listing order. Never double-apply deltas or treat two equivalent merges as independent user edits. No endless merge of identical heads: suppress duplicate publication within process, debounce/recheck before publishing, permit competing equivalent checkpoints until safe consolidation.

## 6. Merge model and caller intent

Three-way merge uses original base, current valid branch(es), and proposed intent. Disjoint fields merge, identical replacements coalesce, incompatible concurrent same-field replacements default to explicit unresolved conflict. Sequential changes causally following earlier changes are not conflicts. Use actual common ancestry and per-operation provenance; not a naive merge of full snapshots or arbitrary pairwise fold. Support N heads, shared ancestors, criss-cross merges and duplicate retry. Deterministic path ordering and stable policy version; do not resolve based on local clock. Preserve unknown fields and nested JSON, explicit null versus absent/removal; arrays atomic by default. Optional policies: explicit last-writer-wins with deterministic logical tie-break, numeric delta, set union, custom deterministic resolver. Numeric delta/set operations require explicit intent and deduplication; never infer increments from replacement. For initial slice support disjoint/equal replacements and reject overlapping/ancestor-path conflicts; defer sophisticated policies until causal coverage is proven.

Typed reads associate a detached object with immutable original snapshot (e.g. weak identity map); full updates on tracked objects compute only changed active fields. Detached/transported DTOs cannot reveal original intent. Proposed default: reject ambiguous blind full update or explicitly define it as replacing all active fields against a fresh observed base, never claim stale conflict detection. Offer JSONfs-specific explicit base revision/patch API, without modifying IRepository. Fieldbag is a patch; unversioned fieldbag has no original caller base, so semantics are patch against latest observed state, not protection against stale user decisions. Do not mutate caller-owned references. Patch paths validated against active schema, protected identity and writable fields.

Concurrent delete/edit, delete/recreate and key change require explicit conflict handling; no stale resurrection. Tombstones retain causal identity even after live versions cleaned. Concurrent inserts on same key produce an explicit duplicate-create conflict, not a silent upsert. Strict global TryAdd/unique constraints cannot be guaranteed with independent eventually visible writers: expose limitations and use explicitly supported mode or refuse strict operation. TryUpdateKey is cross-key and not atomic; initially capability false, later explicit migration protocol with recoverable intent. Massupdate applies independently per affected key, with partial success reporting; no cross-entity transaction claim.

## 7. Retention: correctness before storage economy

A timeout of seconds is a cleanup scheduling hint only. With arbitrarily delayed writers and eventual listings, age alone cannot prove a version is safe to remove. A new snapshot referencing deleted parent IDs is insufficient if later branches need common ancestry or operation deduplication. Never use timestamp ordering to discard a branch.

Phase 1: retention OFF by default; immutable publication and reconciliation without destructive cleanup. This gives rapid usable and testable core with no irreversible GC race.

Phase 2: checkpoint/compaction protocol, explicitly designed and tested. A checkpoint includes resolved full JObject, causal coverage of absorbed versions/operations (including tombstones and unresolved conflicts if applicable), retained provenance or self-contained intents sufficient for later merge. Coverage must prove exact membership; approximate Bloom filters may accelerate negative lookup but cannot authorize deletion. A version can be a cleanup candidate only if a validated surviving checkpoint causally covers it, the data and relevant intents are represented, the checkpoint itself is protected, and it is not an unresolved head, incomplete/uncertain publication, or required merge base. Concurrent checkpoints/cleanup must not delete each other's only surviving coverage; do not implement independent destructive GC without a proven invariant. Conservative first GC: explicitly coordinated maintenance window, all writers quiesced, complete fresh inventory, durable verified checkpoint and backup/restore test; retain tombstones and enough ancestry. No per-write coordinator required.

Phase 3: evaluate autonomous GC with monotonic checkpoint coverage, explicit bounded stale-writer/epoch policy, and a durable protection mechanism for active checkpoints; never promise bounded history plus arbitrary offline edits plus exact dedup without retained causal information. If old base is outside retained coverage, reject/rebase with explicit conflict, or retain history. Original before-values in new intent help a late merge but alone do not prove all ancestors/operations or delete history; require sufficient provenance. Tombstone purge only after explicit safe epoch/administrative policy; otherwise keep it. No client clock-based lease expiry or deletion of unknown incomplete files. Budget cleanup by max operations/bytes, time window, jitter and rate limit; prefer batch native operations only through existing contract if available. Current IAfsRepository delete is per file, so estimate one logical delete per obsolete version. Do not claim batch API exists. Default proposed scheduling after proof: sweep on configurable interval/threshold, e.g. 10–30 min, minimum age 24h as an operational floor, not correctness proof. Do not activate automatic cleanup until accepted.

## 8. Schema evolution and indexes

Persist immutable versioned FUSE SchemaRoot documents; explicit schema registration and active-schema selection. Schema IDs content-derived and stable; concurrent incompatible schema activation is administrative/explicit conflict, not timestamp winner. Schema publication is rare, not per entity write. Version includes schema ID; support older readers/writers only within explicitly compatible schema evolution. Full JObject remains authority, typed TEntity is projection. Removed fields remain physically stored and hidden, including through merge, rewrite, restart and replication of active fields. Re-add compatible field reveals original value. Added optional fields may remain absent; default is projection only. Rename, incompatible type, required fields and key changes require explicit migration preserving original value or reject. No automatic mass rewrite. Index definitions from FUSE schema; indexes rebuildable, initially in-memory primary key/version catalog, then secondary and query planning. Strict uniqueness across records requires stronger coordination or explicit eventual conflict semantics; don't claim it in v1. Avoid global index write per entity. Query completeness with stale cache must be explicit; cold table scan may require enumeration across record areas, warm indexed queries should not. Use shared FUSE filtering/sorting/paging functions where public and suitable, avoid competing semantics. Existing InMemoryRepository is List-backed and returns mutable references; evaluate helpers, not blindly reuse as storage. Effort and alternatives optional benchmark candidates.

## 9. Performance and capacity calculation

Logical operations count, not actual HTTP: OTP begin/push may cause multiple backend calls; OneDrive create currently reserves empty file then uploads content, plus folder resolution. Pull obtains download info then content. Listing may page. Delete may do lookup then request. Benchmark actual request counts with instrumented provider, no assumed provider batching.

| Workload | Logical hot path (ideal, excluding cold catalog/schema) |
|---|---|
| Warm cache read | 0 |
| Cold point read, one known valid version | 1 exact listing + 1 version read |
| Publish from known base | 1 version create/push; optional listing deferred |
| Cold patch | 1 listing + reads of relevant versions + 1 publication |
| Two concurrent disjoint changes | 2 publications + discovery, unknown version reads + 1 merge publication (possibly redundant merges under races) |
| Unchanged update | 0 writes |
| Retention | 1 delete per obsolete file; no hot-path delete |

Model: U changed logical mutations/day, c merge publications per mutation on average, r extra retry publications per mutation, d obsolete versions deleted/day, L listings/day, R version reads/day. Logical creates = U(1+c+r); remote cost approximately creates*C + d*D + L*P + R*G, where C,D,P,G are measured native request counts per operation. In steady state after retention, d approximately creates minus growth in surviving record count; deferring deletion changes timing, not total work. No journal/lock writes. Example 10,000 mutations/day, 2% merge publications, no retries, 4 KiB/version: 10,200 creates, ~40 MiB/day payload before retention, ~1.2 GiB over 30 days, and approximately 10,200 eventual deletes/day at steady record count. Excludes existing live data, directory metadata, JSON envelope overhead if 4 KiB is payload only, retries, listings and provider versions. Illustrative C=2,D=1,P=1,G=2 gives 30,600 native requests/day just for creates/deletes; 5,000 listings and 3,000 reads add 11,000 -> 41,600/day. These are hypothetical cost coefficients, not measured OneDrive quotas. OneDrive may be unsuitable at this write rate without coalescing or a different provider. 100k records × 4 KiB = ~391 MiB live payload, before history/index overhead. Retention off grows linearly; budget bytes/files and expose health. Coalesce only causally compatible unpublished intents in optional write-behind; do not erase acknowledged operations or conflict information. Apply backpressure, bounded concurrency, jitter, provider throttling/retry-after, no retry storm. No polling every key on timer; use targeted refresh and bounded partition scans.

## 10. Internal ownership and first vertical slices

| Component | Responsibility |
|---|---|
| FilesystemAccessContext | Explicit FUSE schema, shared database lifecycle, repository factory |
| FilesystemRepository<TEntity,TKey> | Original contract, capability honesty, detached projections |
| AfsVersionStorage | Existing IAfsRepository only, exact areas, unique publication, validation, OTP |
| VersionCodec / VersionGraphResolver | Canonical envelope, DAG, heads, provenance, read resolution |
| EntityMergeEngine | Intent, lossless field merge, deterministic conflict reporting |
| SchemaRegistry | Immutable schema and compatibility / active projection |
| EntityQueryEngine / IndexManager | FUSE queries and rebuildable catalogs/indexes |
| EntityCache / WriteCoordinator | Local cache and optional bounded write-behind; no mandatory shared server |
| VersionRetentionManager | Initially disabled; later proven checkpoint/GC |
| Diagnostics | Publication/conflict/unknown state, cache freshness, provider budgets |

Fast-forward increments; each commits a usable tested slice, no dummy success or multiple legacy paths:
1. Entkernung, modern dependencies, AFS adapter, codec, schema registration, basic create/read, unique files, integrity, two-client publication test.
2. Update/field patches, graph resolution, disjoint merge, overlapping conflict, tombstones, typed repository CRUD and query baseline. No destructive GC; unsupported strict capabilities false.
3. Full repository conformance as feasible, schema projection/evolution, cache/index baseline, query freshness, conflict inspection/explicit resolution, partial outcomes. Packaging and demo.
4. Provider failure/uncertain commit, retry dedup and benchmarks local/SMB and OneDrive; refine listing layout, cost and quotas.
5. Safe checkpoint/retention proof and maintenance GC, then autonomous GC only if proven; optional write-behind, stronger consistency and enterprise features after initial usable core.

## 11. Acceptance matrix

- Two independently instantiated clients/processes publish same base concurrently; no overwrite; both disjoint changes recover even when listing order reverses or timestamps skew.
- Same-field conflict, identical update, nested paths, arrays, absent/null, three or more heads, overlapping merges and criss-cross ancestry; deterministic result or explicit conflict.
- Late writer after checkpoint, duplicate operation with fresh filename, delayed listing, incomplete/corrupt file, uncertain upload, retry, crash at each OTP step; no lost accepted intent or double delta.
- Concurrent create, delete/edit, stale resurrection, key change, strict uniqueness limitations, partial mass update; honest FUSE results/capabilities.
- Schema remove/re-add, hidden fields on full/partial merge, incompatible types and simultaneous schema changes.
- Retention disabled initially; later tests prove surviving coverage, concurrent GC/checkpoint races, missing ancestors, tombstone protection, offline writer cutoff and crash mid-cleanup. No destructive cleanup on partial inventory.
- Conformance against current original FUSE contract; missing keyed slots, sorting before paging, fieldbag differences, no direct filesystem access.
- Instrumented calls for warm reads, publish, no-op, cold point read, two-way merge, table scan and cleanup. Real provider tests when infrastructure available; p50/p95/p99, throughput, calls/bytes, throttling, file count, memory and recovery at 1k/10k/100k entities. Do not claim unrun tests or performance.

## 12. Owner decisions pending (proposed defaults)

Q1: Publication success vs immediate best-effort reconciliation? Proposed Published default, optional PublishAndReconcile; no global linearizability.
Q2: Same-field incompatible changes? Proposed explicit conflict, no automatic last-writer-wins.
Q3: Maximum stale/offline write horizon and retention? Proposed no destructive automatic GC until proven; later configurable bounded horizon (e.g. 7 days) with explicit rebase/rejection, or unlimited history/provenance if indefinite offline editing required.
Q4: Detached full entity update with no original revision? Proposed explicit blind-replace opt-in or reject; fieldbags patch latest observed state. Need decide usability vs stale protection for ordinary FUSE clients.
Q5: Strict unique constraints, TryAdd and cross-key transactions? Proposed no strict global guarantee in decentralized mode; explicit conflict or unsupported capability, optional coordinated mode later.
Q6: Storage layout per-record areas vs flat sharded filenames? Prototype and benchmark both; proposed per-record exact area for initial slice; no user decision needed before measurement.
Q7: Target workload/quotas for OneDrive? Gather expected records, writes/day and acceptable freshness; no invented SLA.

Proceed with non-destructive initial implementation using defaults that do not foreclose alternatives. Do not claim this design has been proven by implementation or benchmarks.

## Owner requirement: native universal repository
Provide the existing IUniversalRepository contract directly over the schema-driven JSON engine, without runtime CLR type generation, typed repository wrappers or typed materialization for native fieldbag operations. Typed IRepository<TEntity,TKey> and universal adapters share version storage, causal merge, cache, indexes, key normalization, schema visibility, mutation and query semantics. A runtime SchemaRoot without entity CLR types must suffice for universal operations. Reuse public FUSE query helpers (upstream commit 791e8be); a shared schema-driven untyped query evaluator is an upstream prerequisite for full native query parity. Do not copy the typed evaluator or invent a second interpretation of FUSE operators. Implement native keyed read/patch/publication and schema discovery independently of this prerequisite, then add structured filtering, textual search, sorting/paging, refs, counts and bulk updates using canonical shared semantics. Test typed/untyped interoperation on the same records, composite keys, retired fields, null/missing values, conflicts and no runtime type generation. Do not advertise capabilities prematurely.


## Evolutionary multi-schema database (MVP)

Each client supplies an independent FUSE SchemaRoot as a projection, never as the globally active schema.
Schema identities are SHA256 fingerprints of immutable definitions. Shared entity and field names denote the same persistent semantics; ordered primary identity members and their declared types must remain identical. Optional additive fields, independent branches, hidden fields and distinct entity sets are permitted. A hidden field is not a deletion. Common fields must retain type and requiredness; required fields cannot be introduced into an existing entity when another registered projection omits them. Renaming is not a migration: it creates a distinct field unless an explicit external migration copies values. Field names must not be reused for a different meaning.

Guarded MVP mode uses guardSchemaEvolution: true for **every** writer. It registers the local schema synchronously before record operations and checks all discovered immutable schema registrations pairwise on startup, explicit registration and mutation admission/flush. Existing installations must register all historical schema definitions before enabling the guard; unregistered historical schemas and nonparticipating clients are not protected. The default remains legacy unguarded mode to avoid unexpected changes to existing installations. No mutable master schema, central coordinator or timer is introduced. Provider listings are eventually consistent; simultaneous incompatible registrations may both appear successful until discovery converges. Subsequent guarded checks fail closed, but this is not distributed atomic admission. Coordinate incompatible schema changes externally, including stopping all writers and draining journals. No automatic type conversion, required-field backfill, key rewrite or destructive migration is provided in MVP. Constraints beyond type/requiredness and semantic meaning require application-level enforcement. Use a new logical database for incompatible migrations and an explicit verified export/transform/import. Retain the source database until cutover is validated.
