# JSONfs implementation backlog

Current goal: testable decentralized MVP, not production certification. Read the normative engine epic. Maintain this file on every implementation change.

| ID | Status | Deliverable / evidence |
|---|---|---|
| J01 | BASELINE VERIFIED | Immutable AFS transport, checksum codec, version publication, basic causal graph and tombstones; foundation commit e192f3e. |
| J02 | BASELINE VERIFIED | Replace old repository with typed adapter, explicit schema context, basic CRUD, tracked snapshot merge, field patch, ordered key slots. |
| J03 | PARTIAL / UNVERIFIED | Explicit immutable schema registration implemented; remaining: Persist schema documents, validate schema/key compatibility and uniqueness, handle schema selection and migration. |
| J04 | PARTIAL / VERIFYING | Public FUSE text search, sorting and paging integrated in EntityQueryEngine; CLR projection parity tests; remaining: Integrate public FUSE filter evaluator (currently internal upstream); text search, mass update and full contract conformance. |
| J05 | PARTIAL / VERIFYING | Head inspection, explicit branch selection and compatible checkpoint publication implemented; remaining: Causal intent records, explicit conflict inspection/resolution and merge checkpoint publication; criss-cross ancestry; uncertain commit recovery and stable retry mutation IDs. |
| J06 | PARTIAL / VERIFIED | Bounded immutable version body LRU; remaining: Bounded immutable version cache, primary key catalog, secondary indexes, query freshness and efficient table scan. |
| J07 | OPEN | Safe retention proof and maintenance cleanup. No deletion until coverage and offline writers are addressed. |
| J08 | OPEN | Optional write-behind, durable spool, budgets/backpressure and diagnostics. |
| J09 | BASELINE VERIFIED | Local integration tests and CI workflow added, demo entry point migrated; remaining: Build/test all targets, update demo and packaging, verify actual dependency releases. |
| J10 | OPEN | Real provider integration and benchmark matrix (local/SMB/OneDrive); failure injection and cross-process concurrency. |

## Known limitations
- Published versions are eventual-consistency intents. Strict concurrent insert uniqueness is not guaranteed. Same-field overlap and ambiguous ancestry fail explicitly.
- New causal register frontier merges top-level fields without relying on a unique common ancestor; verification pending. Nested concurrent edits are conservatively conflicting. Explicit consolidation supported; no autonomous consolidation or GC.
- Untracked full updates replace all active supplied fields; tracked instances preserve unchanged and inactive fields. Fieldbags patch latest visible base. No strict validation of schema constraints yet.
- No nonempty FUSE filter, mass update or key change support. Text search uses FUSE public helper. Unsupported methods throw. Do not claim full contract conformance.
- Cold requests read history; warm requests list fresh and reuse bounded cached immutable bodies. No persistent index yet. Incomplete files fail reads explicitly rather than hiding data. No retry recovery yet.
- Baseline 305e23c: CI run 53005735537 passed 5 tests each on net8/net48 and net10 build (0 warnings/errors). NuGet restore verified. CI 53007592602 passed all three target steps for cache/reconciliation increment 7f66d79.

## Current verification scope
The new local AFS tests cover disjoint branches, same-field conflicts, retired fields, patches, deletion, ordered missing slots and corrupt files. CI builds/tests net8/net48 and builds net10. RegisterSchema is explicit; active schema selection and migration validation remain open. No automatic GC. No production certification.

## Current increment
Bounded LRU is scoped to context, configurable count and serialized-byte budget (not exact managed heap). Always list fresh; cached immutable files assume no out-of-band modification. Repeated tracked writes advance the causal base. Explicit branch choice retains other versions physically; field-level resolution and causal reversal handling implemented; CI 53008536444 passed net8/net48 tests and net10 build. Nested field paths, explicit operation IDs, uncertain commit recovery and exhaustive checkpoint concurrency tests remain open. No automatic GC.

## Causal register increment
Each top-level field retains its causally maximal assignments. Checkpoints preserve inherited assignments instead of creating artificial edits. Reverts remain assignments; resolution explicitly dominates inspected branches. This implementation retains full ancestry and does not permit GC. Lifecycle and graph scaling require further adversarial tests. Field resolution supports active non-key fields; arrays and nested objects remain atomic. Existing full-branch resolution is explicitly destructive to the active projection but retains immutable history.

## Query integration decision
Use the original public FUSE WhereContentContains, ApplySorting, ApplyPaging, ConversionHelper.GetKeyExtractor and GetLabel. ExpressionTreeMapper, SelectorMapper and EntityToDictionaryMapper are public in upstream commit 791e8be; package integration remains pending. No copied evaluator, reflection access to internals, or mutation-based InMemoryRepository staging. The in-memory repository is only a parity test oracle. CLR property projection is schema-gated and preserves original value types. Nonempty structured filters remain unsupported until upstream publishes a public evaluator. Text search/sorting on inactive CLR properties need additional schema-bound validation, particularly for a schema that hides fields still present on the CLR type. No index pushdown without parity tests.

## Native universal repository workstream
- J11 PARTIAL / VERIFYING: native IUniversalRepository keyed CRUD, schema-only scalar mapping, refs, unfiltered scans, tracked fieldbags and shared store implemented; remaining: complete native IUniversalRepository with schema-only context, canonical key normalization and direct fieldbag CRUD over VersionedEntityStore; no runtime CLR type generation or typed repository wrappers. Share underlying stores/cache with typed facade.
- J12 OPEN: integrate public typed FUSE helpers when a package containing upstream 791e8be is available; remove local projection fallback and enable structured filters with parity tests.
- J13 OPEN / upstream prerequisite: shared schema-driven untyped FUSE query evaluation (structured filter, text search, sorting, paging, label/projection and key semantics). Native universal query and typed/untyped interoperability tests, including no generated types. No provider-specific alternative evaluator.

## Native CRUD increment
Native entities are dictionaries (JObject accepted as detached input), with schema-normalized scalar fields and ordered scalar/composite key components. Both adapters share VersionedEntityStore and VersionCache in the same context. Native composite keys accept FUSE ICompositeKey or ordered object[]; returned native composite keys are ordered object[] (interop tests pending). Native fieldbag reads do not instantiate CLR entities. Unsupported scalar/complex types fail explicitly. Native structured filters, sorting, text search and bulk mutation remain unsupported pending shared FUSE evaluation; no second evaluator. Unfiltered paging reuses FUSE ApplyPaging. Full schema constraints, default and generated values, exact difference semantics for non-scalars, and nested values remain open. Prior query CI 53010080065 failed 1/12 tests because the upstream in-memory oracle rejects null filter; test now uses ExpressionTree.Empty(). New CI pending.

## Source-build bridge
Native CRUD increment c116308 verified: CI 53020844864 passed 14 tests on each net8/net48 and net10 build. Typed structured filtering now calls public ExpressionTreeMapper and projection calls EntityToDictionaryMapper. Active root validation currently excludes extension-field paths pending explicit schema support. NuGet 3.1.3 is required for normal builds; optional FuseSourceRoot points to a source checkout, and CI can fall back to pinned upstream 8de837d. No binary committed, no release packaging with temporary source references. New verification pending. Native dictionary evaluator remains open.

## Native structured filter increment
CI 53026005205 verified published FUSE 3.1.3 (14 tests per net8/net48, net10 build). New additive FUSE accessor overload in upstream 4fc037c enables native structured filtering through the exact existing operator/grouping builder. JSONfs uses schema scalar/nullable types and direct JObject access; no generated entity classes. Package target 3.1.4 is anticipated, not confirmed published; pinned source fallback is updated. Native sorting, text search, complex field paths, extension fields, default/missing parity and full operator coverage remain open. New structured parity test pending CI. No production certification.

## Shared native sorting and search increment
CI 53029164425 verified the structured native predicate and source fallback. Upstream 681faa5 adds canonical field-access overloads for sorting and textual search; JSONfs now calls both for native rows and exposes all native search methods. Tests compare ordered pages, case-sensitive text search, numeric search and null values against typed results. Pending CI. Schema Filterable=0 cannot distinguish explicit exclusion from absent annotation, and ModelReader does not preserve all effective CLR search metadata. Native search defaults to supported scalar fields when no nonzero flag exists, otherwise uses explicitly marked fields; full annotation parity requires an explicit effective-metadata convention upstream. Do not claim complete parity across all schemas. Indexing and bulk mutation remain open. Package 3.1.5 is the anticipated next additive release; pinned source fallback covers publication lag.

## Resolved-record caching increment
CI 53031166309: 16/16 net8 tests passed including native sorting/search parity; net48 source build failed because upstream legacy packages.config vendor assemblies were not restored. CI now restores those vendor dependencies before net48 source build. Added bounded per-entity-scope resolved-record cache (1024 entries/16 MiB estimated serialized data, separate from body cache). Each lookup still lists fresh and compares exact sorted file inventory; only identical inventories reuse resolved snapshots and causal heads. No graph traversal or historical body reads on a warm unchanged record. Detached clones preserve isolation. Tombstones cached; missing records and failures not cached. Added external update/delete visibility test. Remaining: context-wide configurable budget, listing-lag overlay, batched provider discovery, secondary indexes, metrics and benchmarks. No index pushdown or retention yet. CI pending.
