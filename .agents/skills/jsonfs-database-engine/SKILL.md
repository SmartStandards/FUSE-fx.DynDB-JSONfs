---
name: jsonfs-database-engine
description: Guide development of the decentralized AFS-backed JSON database engine, immutable versions, causal merge, retention, schema evolution, performance and FUSE repository compliance.
---

# JSON filesystem database engine

Read doc/epics/epic-jsonfs-database-engine.md before implementing. This is the normative consolidated design; earlier mutable overwrite / mandatory coordinator proposals are superseded. Planned functionality, not an implemented guarantee.

- JSONfs is a first-class primary database and backup store. Retain independent repository, NuGet identity and useful entry points; remove experimental legacy code without compatibility requirements. Deliver usable vertical slices rapidly.
- Original synchronous FUSE IRepository<TEntity,TKey>; existing schema/query semantics; Newtonsoft.Json; all persistent access through unchanged IAfsRepository. No direct filesystem bypass, no async/await, no mandatory central writer service.
- Multiple independent writers are normal. Publish immutable uniquely named full JSON versions per logical entity, with parent IDs, stable mutation IDs, explicit changed-field intent, schema ID and integrity checksum. Never overwrite an existing version. Timestamps are sorting hints, not causality. One live checkpoint per record is a steady-state goal, not a hard invariant.
- Resolve version DAG and causal coverage; merge disjoint changes and identical replacements, report conflicting same-field changes explicitly. Preserve unknown/retired fields, nested data, null vs absent, tombstones and mutation identity. Never infer intent from stale detached DTOs; explicit base/patch API or documented blind update policy.
- Provider-acknowledged publication is not immediate global reconciliation or durable fsync. Incomplete files, delayed listings, uncertain uploads and duplicate retries require explicit handling. Do not promise strict uniqueness, cross-record atomicity or linearizability without real coordination.
- Retention initially OFF. Age alone never authorizes deletion. Prove surviving checkpoint coverage, late-writer policy, dedup and tombstone protection before enabling destructive GC. Conservative maintenance GC first; no independent destructive compaction without proof.
- Minimize remote calls: exact record area listing, cache validated versions, read only unknown candidates, one create/push for normal publication, skip no-ops, defer reconciliation and GC according to explicit freshness policy. No mandatory per-write logs, lock files, heartbeat, journal or index persistence. Measure actual provider requests, particularly OneDrive.
- Database-owned cache, index and optional bounded write-behind; immutable versions already act as remote history. Evaluate FUSE helpers and Effort/alternatives without unapproved dependencies. No duplicate cross-cutting infrastructure.
- Persist versioned FUSE schema; full JObject authoritative, typed projection hides inactive fields without destroying them. Incompatible migration explicit; no automatic mass rewrite.
- Companion AFS performance epic: https://github.com/KornSW/AbstractFileSystem/blob/master/doc/epics/epic-high-frequency-storage.md . AFS optimizes provider internals; no contract changes in this repo.
- Companion replication epic: https://github.com/SmartStandards/FUSE-fx.RepositoryContract/blob/master/doc/epics/epic-repository-replication.md . No replication-specific queue outside JSONfs.
- Conformance, two-independent-writer, causal merge, late writer, failure, retention and request-budget tests mandatory. Follow SmartStandards conventions; no unverified completion claims.

- Query semantics are owned by FUSE. Reuse its original public query/key/projection helpers; never copy or invent a second ExpressionTree evaluator. Request public entry points for internal helpers through the separate FUSE workstream. Use parity tests against FUSE implementations and verify any index candidate reduction is semantically equivalent before enabling it.

- Native IUniversalRepository is a required first-class JSONfs adapter. Runtime schema and field dictionaries must work without generated CLR types or typed-repository wrappers. Share the storage, merge, cache, index and mutation core with typed repositories. Reuse public FUSE helpers; native dictionary query semantics need a shared FUSE schema-driven evaluator, not a local competing implementation. Test typed/untyped parity and cross-adapter writes.
