# JSONfs implementation backlog

Current goal: testable decentralized MVP, not production certification. Read the normative engine epic. Maintain this file on every implementation change.

| ID | Status | Deliverable / evidence |
|---|---|---|
| J01 | BASELINE VERIFIED | Immutable AFS transport, checksum codec, version publication, basic causal graph and tombstones; foundation commit e192f3e. |
| J02 | BASELINE VERIFIED | Replace old repository with typed adapter, explicit schema context, basic CRUD, tracked snapshot merge, field patch, ordered key slots. |
| J03 | PARTIAL / UNVERIFIED | Explicit immutable schema registration implemented; remaining: Persist schema documents, validate schema/key compatibility and uniqueness, handle schema selection and migration. |
| J04 | OPEN | Integrate public FUSE filter evaluator (currently internal upstream); text search, mass update and full contract conformance. |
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
- No nonempty FUSE filter, text search, mass update or key change support. Unsupported methods throw. Do not claim full contract conformance.
- Cold requests read history; warm requests list fresh and reuse bounded cached immutable bodies. No persistent index yet. Incomplete files fail reads explicitly rather than hiding data. No retry recovery yet.
- Baseline 305e23c: CI run 53005735537 passed 5 tests each on net8/net48 and net10 build (0 warnings/errors). NuGet restore verified. CI 53007592602 passed all three target steps for cache/reconciliation increment 7f66d79.

## Current verification scope
The new local AFS tests cover disjoint branches, same-field conflicts, retired fields, patches, deletion, ordered missing slots and corrupt files. CI builds/tests net8/net48 and builds net10. RegisterSchema is explicit; active schema selection and migration validation remain open. No automatic GC. No production certification.

## Current increment
Bounded LRU is scoped to context, configurable count and serialized-byte budget (not exact managed heap). Always list fresh; cached immutable files assume no out-of-band modification. Repeated tracked writes advance the causal base. Explicit branch choice retains other versions physically; field-level resolution and causal reversal handling implemented; verification pending. Nested field paths, explicit operation IDs, uncertain commit recovery and exhaustive checkpoint concurrency tests remain open. No automatic GC.

## Causal register increment
Each top-level field retains its causally maximal assignments. Checkpoints preserve inherited assignments instead of creating artificial edits. Reverts remain assignments; resolution explicitly dominates inspected branches. This implementation retains full ancestry and does not permit GC. Lifecycle and graph scaling require further adversarial tests. Field resolution supports active non-key fields; arrays and nested objects remain atomic. Existing full-branch resolution is explicitly destructive to the active projection but retains immutable history.
