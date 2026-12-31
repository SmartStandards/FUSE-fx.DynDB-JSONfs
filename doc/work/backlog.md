# JSONfs implementation backlog

Current goal: testable decentralized MVP, not production certification. Read the normative engine epic. Maintain this file on every implementation change.

| ID | Status | Deliverable / evidence |
|---|---|---|
| J01 | IMPLEMENTED / UNVERIFIED | Immutable AFS transport, checksum codec, version publication, basic causal graph and tombstones; foundation commit e192f3e. |
| J02 | IMPLEMENTED / UNVERIFIED | Replace old repository with typed adapter, explicit schema context, basic CRUD, tracked snapshot merge, field patch, ordered key slots. |
| J03 | PARTIAL / UNVERIFIED | Explicit immutable schema registration implemented; remaining: Persist schema documents, validate schema/key compatibility and uniqueness, handle schema selection and migration. |
| J04 | OPEN | Integrate public FUSE filter evaluator (currently internal upstream); text search, mass update and full contract conformance. |
| J05 | OPEN | Causal intent records, explicit conflict inspection/resolution and merge checkpoint publication; criss-cross ancestry; uncertain commit recovery and stable retry mutation IDs. |
| J06 | OPEN | Bounded immutable version cache, primary key catalog, secondary indexes, query freshness and efficient table scan. |
| J07 | OPEN | Safe retention proof and maintenance cleanup. No deletion until coverage and offline writers are addressed. |
| J08 | OPEN | Optional write-behind, durable spool, budgets/backpressure and diagnostics. |
| J09 | VERIFYING | Local integration tests and CI workflow added, demo entry point migrated; remaining: Build/test all targets, update demo and packaging, verify actual dependency releases. |
| J10 | OPEN | Real provider integration and benchmark matrix (local/SMB/OneDrive); failure injection and cross-process concurrency. |

## Known limitations
- Published versions are eventual-consistency intents. Strict concurrent insert uniqueness is not guaranteed. Same-field overlap and ambiguous ancestry fail explicitly.
- Initial graph resolver merges top-level fields using a unique maximal common ancestor. Nested concurrent edits are conservatively conflicting. No autonomous consolidation or GC.
- Untracked full updates replace all active supplied fields; tracked instances preserve unchanged and inactive fields. Fieldbags patch latest visible base. No strict validation of schema constraints yet.
- No nonempty FUSE filter, text search, mass update or key change support. Unsupported methods throw. Do not claim full contract conformance.
- All history is read on a cold request; no cache or persistent index yet. Incomplete files fail reads explicitly rather than hiding data. No retry recovery yet.
- No successful build or test results established at this point. Dependency versions selected from upstream repository version metadata, not verified NuGet availability. Demo and tests migrated; CI results pending.

## Current verification scope
The new local AFS tests cover disjoint branches, same-field conflicts, retired fields, patches, deletion, ordered missing slots and corrupt files. CI builds/tests net8/net48 and builds net10. RegisterSchema is explicit; active schema selection and migration validation remain open. No automatic GC. No production certification.
