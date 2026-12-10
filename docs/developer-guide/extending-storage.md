# Extending storage

All persistence sits behind four interfaces. The in-memory defaults, the
SQLite backend, the git backend and the Firestore backend are four complete
implementations you can crib from:

| Interface | Role | In-memory | SQLite | Git | Firestore | Swap in… |
|-----------|------|-----------|--------|-----|-----------|----------|
| `IVectorStore` | nodes + similarity search | `InMemoryVectorStore` | `SqliteHybridStore` | `GitHybridStore` | `FirestoreHybridStore` | ANN index (HNSW, pgvector, …) |
| `IGraphStore` | relationship edges | `InMemoryGraphStore` | `SqliteHybridStore` | `GitHybridStore` | `FirestoreHybridStore` | a graph database |
| `IBlobStore` | content-addressed encrypted payloads | `InMemoryBlobStore` | `SqliteBlobStore` | `GitBlobStore` | `FirestoreBlobStore` | Walrus / IPFS / S3 |
| `IAuditLog` | append-only hash chain | `HashChainedAuditLog` | `SqliteAuditLog` | `GitAuditLog` | `FirestoreAuditLog` | an external ledger |

As with models, the mechanism is DI ordering: the core registers defaults with
`TryAdd*`, so **register your stores before `AddOllMemMemory()`** and they
replace the in-memory ones transparently.

```csharp
builder.Services.AddOllMemMyStorage(...);   // yours first
builder.Services.AddOllMemMemory();         // core fills the remaining slots
```

You don't have to implement all four — provide any subset and the defaults
cover the rest.

## `IVectorStore` — the semantic half

```csharp
public interface IVectorStore
{
    ValueTask UpsertAsync(MemoryNode node, CancellationToken ct = default);
    ValueTask<MemoryNode?> GetAsync(Guid id, CancellationToken ct = default);
    ValueTask<IReadOnlyList<(MemoryNode Node, double Similarity)>> SearchAsync(
        Namespace ns, float[] queryEmbedding, int topK, CancellationToken ct = default);
    ValueTask<IReadOnlyList<MemoryNode>> ListActiveAsync(Namespace ns, CancellationToken ct = default);
}
```

Contract notes:

- **Namespace isolation is yours to enforce.** `SearchAsync` /
  `ListActiveAsync` must only ever return nodes of the given namespace
  (`ns.Key` is the canonical partition key).
- `SearchAsync` returns only **active** nodes (`MemoryStatus.Active`), ranked
  by raw cosine similarity. Embeddings are L2-normalised, so a dot product is
  enough. Decay/reranking happens in the engine — don't apply it here.
- **Skip, don't crash, on dimension mismatch.** If a stored embedding's length
  differs from the query's (the database predates an embedding-model switch),
  exclude that node from search results. All three persistent backends do
  this.
- `UpsertAsync` is also how the engine updates access stats and marks nodes
  `Superseded` — treat it as insert-or-replace by `node.Id`.
- **Persist every field of `MemoryNode`**, including the experience fields
  `Outcome`, `Effort` and `Lesson` (dead ends and work outcomes). Old rows
  without them must read back as `ExperienceOutcome.None` and nulls.
- `ListOwnersActiveAsync(owners)` returns the current (active or
  deprioritised) nodes of every namespace those owners hold, matching owners
  case-insensitively. Recall reads it once per query and runs both the cosine
  scan and the BM25 lexical pass over it, so no lexical index is persisted.
  The default filters `ListOwnersHistoryAsync`; override it when your store
  can filter on status (all four built-in stores do, and their
  `SearchOwnersAsync` is built on it).
- `ListAllAsync()` returns **every** node in every namespace, whatever its
  status, tombstones included. Export and `migrate` read it, so a store that
  leaves anything out (forgotten tombstones especially) would let an erased
  memory come back on the other side. It has no default: implement it.
- `GetAsync(id)` must find a node whatever its status. Import uses it to merge
  by id; ids are global, and a node arriving under an id the store already
  holds in another namespace is refused.
- `ListDeadEndsAsync(owners)` has a default implementation that filters
  `ListOwnersHistoryAsync`. It runs before every recall and in the
  pre-tool-use hook, so override it when your store can filter on
  `outcome = Abandoned` and a current status directly (SQLite and Firestore do).

## `IGraphStore` — the relationship half

```csharp
public interface IGraphStore
{
    ValueTask AddAsync(Namespace ns, MemoryNode node, CancellationToken ct = default);
    ValueTask RemoveAsync(Namespace ns, Guid nodeId, CancellationToken ct = default);
    ValueTask<IReadOnlyList<GraphEdge>> NeighborsAsync(
        Namespace ns, string subject, string? predicate = null, CancellationToken ct = default);
    ValueTask<Guid?> FindByRelationAsync(
        Namespace ns, string subject, string predicate, CancellationToken ct = default);
}
```

Contract notes:

- `FindByRelationAsync` powers **conflict resolution** (REQ-2.2): it must
  return the currently-active node holding the `(subject, predicate)`
  relation, or null. Match the normalisation `GraphEdge.Create` applies
  (case-insensitive on subject/predicate).
- `RemoveAsync` is called when a node is superseded — the edge leaves the
  *graph view* while the node itself lives on in the vector store as history.

### The hybrid-store pattern

Vector and graph views must stay consistent: superseding a fact has to update
both atomically. All three persistent backends therefore implement
`IVectorStore` **and** `IGraphStore` in one class over one storage unit —
`SqliteHybridStore` (a single `memories` table), `GitHybridStore` (one JSON
document per node), `FirestoreHybridStore` (one `memories` collection,
equality-filter queries only so no composite indexes are needed) — and
register the same instance for both interfaces:

```csharp
services.TryAddSingleton<MyHybridStore>();
services.TryAddSingleton<IVectorStore>(sp => sp.GetRequiredService<MyHybridStore>());
services.TryAddSingleton<IGraphStore>(sp => sp.GetRequiredService<MyHybridStore>());
```

Strongly recommended for any backend where the two views can drift.

## `IBlobStore` — encrypted payloads

```csharp
public interface IBlobStore
{
    ValueTask<string> PutAsync(ReadOnlyMemory<byte> encrypted, CancellationToken ct = default);
    ValueTask<byte[]?> GetAsync(string blobRef, CancellationToken ct = default);
}
```

Contract notes:

- Payloads arrive **already encrypted** (AES-256-GCM, per-namespace key) — a
  blob store never sees plaintext, which is exactly what makes remote/
  decentralised backends (Walrus, IPFS, S3) safe targets.
- `PutAsync` returns a **content address**: a hash of the bytes (the shipped
  stores use SHA-256 hex). Identical payloads dedupe for free, references are
  independently verifiable, and — as the git backend exploits — content-
  addressed files can never merge-conflict. This is deliberately the contract
  a Walrus/IPFS CID would satisfy. `FirestoreBlobStore` uses the hash as the
  document id for the same reason: re-putting identical bytes is an idempotent
  overwrite, not a conflict.
- `GetAsync` returns null for an unknown reference rather than throwing.

## `IAuditLog` — the tamper-evident chain

```csharp
public interface IAuditLog
{
    ValueTask<AuditEntry> AppendAsync(AuditAction action, Namespace ns, Guid nodeId,
        string detail, CancellationToken ct = default);
    ValueTask<IReadOnlyList<AuditEntry>> ReadAsync(string? namespaceKey = null, CancellationToken ct = default);
    ValueTask<bool> VerifyAsync(CancellationToken ct = default);
}
```

Contract notes:

- Append-only, strictly ordered: each `AuditEntry.Hash` covers the entry's
  fields **plus** `PrevHash`, so any edit or deletion breaks `VerifyAsync`.
  Look at `Security/AuditChain.cs` for the canonical hashing helper — reuse it
  rather than inventing your own chaining.
- `ReadAsync(null)` returns everything; a namespace key filters to one
  namespace. `VerifyAsync` must always check the **whole** chain.
- Multi-writer backends can't share one chain (two writers would fork it).
  The git backend's answer: one append-only chain **per writer**
  (`audit/<writer-id>.jsonl`), each independently verifiable, `ReadAsync`
  merging them by timestamp. Copy that design for any distributed target.
  `FirestoreAuditLog` takes a different tack that also works for concurrent
  writers to one *shared* chain: `AppendAsync` runs inside a Firestore
  transaction that reads the tip (sequence + hash) from a meta document,
  writes the new entry, and advances the tip — Firestore's optimistic
  concurrency control on the transaction rejects (and the caller retries) if
  another writer raced it, so the chain never forks.

## Packaging a backend

Follow `OllMem.Storage.Sqlite` (simple), `OllMem.Storage.Firestore` (a managed
cloud service — no schema migrations, no connection pooling to hand-roll,
just an options class and a client SDK), or `OllMem.Storage.Git` (advanced —
options class, background sync, hosted-service lifecycle):

- One `AddOllMemMyStorage(...)` extension registering everything with
  `TryAdd*`, documented as "call before `AddOllMemMemory()`".
- Wire configuration in the hosts the way the existing backends do
  (`OllMem.Api/Program.cs` binds an `OllMem:*` section; `OllMem.Mcp/Program.cs`
  reads `OLLMEM_*` environment variables).
- Reuse the test suites: `SqlitePersistenceTests.cs`, `GitPersistenceTests.cs`
  and `FirestorePersistenceTests.cs` (gated on `FIRESTORE_EMULATOR_HOST` being
  set, so it's a no-op without a running emulator) in `tests/OllMem.Core.Tests`
  exercise the full store contract (persistence across restarts, supersede
  consistency, dimension-mismatch skipping, audit-chain integrity) and adapt
  readily to a new backend.

## Things every store must respect

1. **Namespace isolation** — never leak data across `ns.Key` boundaries; it's
   the security model, not just tidiness (REQ-1.1).
2. **Nothing is ever destroyed** — supersede marks and unlinks, it doesn't
   delete (REQ-4.1). Don't add hard deletes.
3. **Ciphertext only** — if your store logs, indexes or full-text-searches
   payload contents, something upstream is wrong; you should only ever hold
   encrypted bytes and non-sensitive metadata.
