---
name: jsonfs-database-engine
description: Guide development of the standalone AFS-backed JSON database engine, read acceleration, write caching, durability and FUSE repository compliance.
---

# JSON filesystem database engine

Read doc/epics/epic-jsonfs-database-engine.md before implementing. This is planned work, not implemented functionality.

- JSONfs is a first-class primary database as well as a possible backup store. Independent Git repository and NuGet package.
- Use original FUSE IRepository<TEntity,TKey> contract and schema/query semantics. All persistent access through AFS; no direct System.IO path bypass. Newtonsoft.Json.
- Database-owned read acceleration and write policy: evaluate existing caches, indexed in-memory model, Effort and alternatives before selecting dependencies. Cache is never an independent durable authority.
- All write-behind queues, retry, batching, backpressure, journal, replay and flush belong inside JSONfs. Synchronous public APIs; controlled internal worker without async/await. Write-through and durable versus explicitly volatile buffering must have documented acknowledgement boundaries.
- Preserve read-your-writes, ordered updates, deletes, key changes, dirty data and crash recovery. Provider durability is not assumed; AFS overwrite truncates on begin. Use a recoverable protocol or reject unsupported guarantees.
- Companion AFS performance epic: https://github.com/KornSW/AbstractFileSystem/blob/master/doc/epics/epic-high-frequency-storage.md . AFS optimizes its providers internally without extending IAfsRepository. Use exact keys and exact Directory listings where applicable; distinguish full-path and area glob semantics.
- Companion synchronous replication epic: https://github.com/SmartStandards/FUSE-fx.RepositoryContract/blob/master/doc/epics/epic-repository-replication.md . No dependency on replicator internals and no duplicate queue there.
- Audit existing JsonFileEngine experiments before replacing them. Benchmark local/SMB and memory models; conformance, crash and recovery tests mandatory. Follow SmartStandards development conventions.
