using System.Globalization;
using System.Text.Json;
using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Embeddings;
using Microsoft.Data.Sqlite;

namespace OllMem.Storage.Sqlite;

/// <summary>
/// SQLite-backed hybrid datastore (PRD REQ-3.1). A single <c>memories</c> table
/// is both the vector index and the knowledge graph: vector search scans the
/// embeddings, while graph queries read the subject/predicate/object columns.
/// Because both views share one row per memory, superseding a fact (flipping its
/// status) removes it from graph and vector results atomically.
/// </summary>
public sealed class SqliteHybridStore : IVectorStore, IGraphStore
{
    private readonly SqliteStoreContext _ctx;

    public SqliteHybridStore(SqliteStoreContext ctx) => _ctx = ctx;

    // ---- IVectorStore -------------------------------------------------------

    public async ValueTask UpsertAsync(MemoryNode node, CancellationToken ct = default)
    {
        await using var conn = _ctx.OpenConnection();
        await UpsertAsync(conn, node, ct);
    }

    public async ValueTask<MemoryNode?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM memories WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async ValueTask<IReadOnlyList<(MemoryNode Node, double Similarity)>> SearchAsync(
        Namespace ns, float[] queryEmbedding, int topK, CancellationToken ct = default)
    {
        var active = await ListActiveAsync(ns, ct);
        return active
            // Rows embedded by a different model (different dimensionality) are
            // in an incompatible vector space; skip them rather than crash.
            .Where(n => n.Embedding.Length == queryEmbedding.Length)
            .Select(n => (Node: n, Similarity: HashingEmbeddingService.CosineSimilarity(queryEmbedding, n.Embedding)))
            .OrderByDescending(x => x.Similarity)
            .Take(Math.Max(0, topK))
            .ToList();
    }

    public async ValueTask<IReadOnlyList<(MemoryNode Node, double Similarity)>> SearchOwnersAsync(
        IReadOnlySet<string> owners, float[] queryEmbedding, int topK, CancellationToken ct = default) =>
        (await ListOwnersActiveAsync(owners, ct))
            .Where(n => n.Embedding.Length == queryEmbedding.Length)
            .Select(n => (Node: n, Similarity: HashingEmbeddingService.CosineSimilarity(queryEmbedding, n.Embedding)))
            .OrderByDescending(x => x.Similarity)
            .Take(Math.Max(0, topK))
            .ToList();

    public async ValueTask<IReadOnlyList<MemoryNode>> ListOwnersActiveAsync(
        IReadOnlySet<string> owners, CancellationToken ct = default)
    {
        if (owners.Count == 0)
            return [];

        // Filter in SQL so rows belonging to other owners never get read back
        // and their embeddings never get decoded. lower() keeps the match
        // case-insensitive (the owner column preserves the caller's casing,
        // unlike namespace_key) without needing a schema migration.
        var normalized = owners.Select(o => o.Trim().ToLowerInvariant()).ToList();
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {Columns} FROM memories " +
            $"WHERE status IN (0, 3) AND lower(owner) IN ({string.Join(", ", normalized.Select((_, i) => $"$o{i}"))})";
        for (var i = 0; i < normalized.Count; i++)
            cmd.Parameters.AddWithValue($"$o{i}", normalized[i]);

        var results = new List<MemoryNode>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            results.Add(Map(reader));
        return results;
    }

    public async ValueTask<IReadOnlyList<MemoryNode>> ListActiveAsync(
        Namespace ns, CancellationToken ct = default)
    {
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {Columns} FROM memories WHERE namespace_key = $ns AND status IN (0, 3)";
        cmd.Parameters.AddWithValue("$ns", ns.Key);

        var list = new List<MemoryNode>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Map(reader));
        return list;
    }

    public async ValueTask<IReadOnlyList<MemoryNode>> ListAllAsync(CancellationToken ct = default)
    {
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM memories";

        var list = new List<MemoryNode>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Map(reader));
        return list;
    }

    public async ValueTask<IReadOnlyList<MemoryNode>> ListAllActiveAsync(CancellationToken ct = default)
    {
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM memories WHERE status IN (0, 3)";

        var list = new List<MemoryNode>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Map(reader));
        return list;
    }

    public async ValueTask<IReadOnlyList<MemoryNode>> ListHistoryAsync(
        Namespace ns, CancellationToken ct = default)
    {
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM memories WHERE namespace_key = $ns";
        cmd.Parameters.AddWithValue("$ns", ns.Key);

        var list = new List<MemoryNode>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Map(reader));
        return list;
    }

    public async ValueTask<IReadOnlyList<MemoryNode>> ListOwnersHistoryAsync(
        IReadOnlySet<string> owners, CancellationToken ct = default)
    {
        if (owners.Count == 0)
            return [];

        // Filter in SQL for the same reason SearchOwnersAsync does: rows
        // belonging to other owners are never read back at all.
        var normalized = owners.Select(o => o.Trim().ToLowerInvariant()).ToList();
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {Columns} FROM memories " +
            $"WHERE lower(owner) IN ({string.Join(", ", normalized.Select((_, i) => $"$o{i}"))})";
        for (var i = 0; i < normalized.Count; i++)
            cmd.Parameters.AddWithValue($"$o{i}", normalized[i]);

        var list = new List<MemoryNode>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Map(reader));
        return list;
    }

    public async ValueTask<IReadOnlyList<MemoryNode>> ListDeadEndsAsync(
        IReadOnlySet<string> owners, CancellationToken ct = default)
    {
        if (owners.Count == 0)
            return [];

        var normalized = owners.Select(o => o.Trim().ToLowerInvariant()).ToList();
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {Columns} FROM memories " +
            $"WHERE outcome = {(int)ExperienceOutcome.Abandoned} AND status IN (0, 3) " +
            $"AND lower(owner) IN ({string.Join(", ", normalized.Select((_, i) => $"$o{i}"))})";
        for (var i = 0; i < normalized.Count; i++)
            cmd.Parameters.AddWithValue($"$o{i}", normalized[i]);

        var list = new List<MemoryNode>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Map(reader));
        return list;
    }

    // ---- IGraphStore --------------------------------------------------------

    // The row is written by the vector upsert; the graph view is the same table,
    // so AddAsync is an idempotent upsert and keeps the two views consistent.
    public ValueTask AddAsync(Namespace ns, MemoryNode node, CancellationToken ct = default) =>
        UpsertAsync(node, ct);

    // Retiring or archiving flips status out of the current set, which graph
    // queries already exclude, so the edge "disappears" without losing the row
    // (history is preserved, REQ-4.1).
    public ValueTask RemoveAsync(Namespace ns, Guid nodeId, CancellationToken ct = default) =>
        ValueTask.CompletedTask;

    public async ValueTask<IReadOnlyList<GraphEdge>> NeighborsAsync(
        Namespace ns, string subject, string? predicate = null, CancellationToken ct = default)
    {
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT subject, predicate, object FROM memories " +
            "WHERE namespace_key = $ns AND subject = $subject AND status IN (0, 3)" +
            (predicate is null ? "" : " AND predicate = $predicate");
        cmd.Parameters.AddWithValue("$ns", ns.Key);
        cmd.Parameters.AddWithValue("$subject", subject.Trim().ToLowerInvariant());
        if (predicate is not null)
            cmd.Parameters.AddWithValue("$predicate", predicate.Trim().ToLowerInvariant());

        var edges = new List<GraphEdge>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            edges.Add(new GraphEdge(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return edges;
    }

    public async ValueTask<Guid?> FindByRelationAsync(
        Namespace ns, string subject, string predicate, CancellationToken ct = default)
    {
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT id FROM memories " +
            "WHERE namespace_key = $ns AND subject = $subject AND predicate = $predicate AND status IN (0, 3) " +
            "LIMIT 1";
        cmd.Parameters.AddWithValue("$ns", ns.Key);
        cmd.Parameters.AddWithValue("$subject", subject.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$predicate", predicate.Trim().ToLowerInvariant());

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is string s ? Guid.Parse(s) : null;
    }

    // ---- helpers ------------------------------------------------------------

    private const string Columns =
        "id, namespace_key, owner, scope, scope_id, statement, subject, predicate, object, " +
        "embedding, blob_ref, created_at, last_accessed_at, access_count, status, superseded_by, retired_at, " +
        "project, tags, provenance, trust, reinstate_hints, status_reason, updated_at, outcome, effort, lesson, " +
        "conflict_with, conflict_confidence, conflict_state, conflict_reason, conflict_detected_at, true_from, true_until";

    private static async ValueTask UpsertAsync(SqliteConnection conn, MemoryNode node, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO memories
                (id, namespace_key, owner, scope, scope_id, statement, subject, predicate, object,
                 embedding, blob_ref, created_at, last_accessed_at, access_count, status, superseded_by,
                 retired_at, project, tags, provenance, trust, reinstate_hints, status_reason, updated_at,
                 outcome, effort, lesson,
                 conflict_with, conflict_confidence, conflict_state, conflict_reason, conflict_detected_at,
                 true_from, true_until)
            VALUES
                ($id, $ns, $owner, $scope, $scopeId, $statement, $subject, $predicate, $object,
                 $embedding, $blobRef, $createdAt, $lastAccessedAt, $accessCount, $status, $supersededBy,
                 $retiredAt, $project, $tags, $provenance, $trust, $hints, $statusReason, $updatedAt,
                 $outcome, $effort, $lesson,
                 $conflictWith, $conflictConfidence, $conflictState, $conflictReason, $conflictDetectedAt,
                 $trueFrom, $trueUntil)
            ON CONFLICT(id) DO UPDATE SET
                statement = excluded.statement,
                subject = excluded.subject,
                predicate = excluded.predicate,
                object = excluded.object,
                embedding = excluded.embedding,
                blob_ref = excluded.blob_ref,
                last_accessed_at = excluded.last_accessed_at,
                access_count = excluded.access_count,
                status = excluded.status,
                superseded_by = excluded.superseded_by,
                retired_at = excluded.retired_at,
                project = excluded.project,
                tags = excluded.tags,
                trust = excluded.trust,
                reinstate_hints = excluded.reinstate_hints,
                status_reason = excluded.status_reason,
                updated_at = excluded.updated_at,
                outcome = excluded.outcome,
                effort = excluded.effort,
                lesson = excluded.lesson,
                conflict_with = excluded.conflict_with,
                conflict_confidence = excluded.conflict_confidence,
                conflict_state = excluded.conflict_state,
                conflict_reason = excluded.conflict_reason,
                conflict_detected_at = excluded.conflict_detected_at,
                true_from = excluded.true_from,
                true_until = excluded.true_until;
            """;
        cmd.Parameters.AddWithValue("$id", node.Id.ToString());
        cmd.Parameters.AddWithValue("$ns", node.Namespace.Key);
        cmd.Parameters.AddWithValue("$owner", node.Namespace.Owner);
        cmd.Parameters.AddWithValue("$scope", (int)node.Namespace.Scope);
        cmd.Parameters.AddWithValue("$scopeId", node.Namespace.ScopeId);
        cmd.Parameters.AddWithValue("$statement", node.Statement);
        cmd.Parameters.AddWithValue("$subject", node.Edge.Subject);
        cmd.Parameters.AddWithValue("$predicate", node.Edge.Predicate);
        cmd.Parameters.AddWithValue("$object", node.Edge.Object);
        cmd.Parameters.AddWithValue("$embedding", EmbeddingCodec.ToBytes(node.Embedding));
        cmd.Parameters.AddWithValue("$blobRef", (object?)node.BlobRef ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$createdAt", Iso(node.CreatedAt));
        cmd.Parameters.AddWithValue("$lastAccessedAt", Iso(node.LastAccessedAt));
        cmd.Parameters.AddWithValue("$accessCount", node.AccessCount);
        cmd.Parameters.AddWithValue("$status", (int)node.Status);
        cmd.Parameters.AddWithValue("$supersededBy", (object?)node.SupersededBy?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue(
            "$retiredAt", node.RetiredAt is { } retired ? Iso(retired) : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$project", (object?)node.Project ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tags", JsonList(node.Tags));
        cmd.Parameters.AddWithValue("$provenance", (int)node.Provenance);
        cmd.Parameters.AddWithValue("$trust", (int)node.Trust);
        cmd.Parameters.AddWithValue("$hints", JsonList(node.ReinstateHints));
        cmd.Parameters.AddWithValue("$statusReason", (object?)node.StatusReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue(
            "$updatedAt", node.UpdatedAt is { } updated ? Iso(updated) : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$outcome", (int)node.Outcome);
        cmd.Parameters.AddWithValue("$effort", (object?)node.Effort ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lesson", (object?)node.Lesson ?? DBNull.Value);
        var conflict = node.Conflict;
        cmd.Parameters.AddWithValue("$conflictWith", (object?)conflict?.With.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$conflictConfidence", (object?)conflict?.Confidence ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$conflictState", (object?)(int?)conflict?.State ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$conflictReason", (object?)conflict?.Reason ?? DBNull.Value);
        cmd.Parameters.AddWithValue(
            "$conflictDetectedAt", conflict is null ? DBNull.Value : Iso(conflict.DetectedAt));
        cmd.Parameters.AddWithValue("$trueFrom", node.TrueFrom is { } trueFrom ? Iso(trueFrom) : DBNull.Value);
        cmd.Parameters.AddWithValue("$trueUntil", node.TrueUntil is { } trueUntil ? Iso(trueUntil) : DBNull.Value);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static MemoryNode Map(SqliteDataReader r)
    {
        var ns = new Namespace(r.GetString(2), (MemoryScope)r.GetInt32(3), r.GetString(4));
        return new MemoryNode
        {
            Id = Guid.Parse(r.GetString(0)),
            Namespace = ns,
            Statement = r.GetString(5),
            Edge = new GraphEdge(r.GetString(6), r.GetString(7), r.GetString(8)),
            Embedding = EmbeddingCodec.FromBytes((byte[])r["embedding"]),
            BlobRef = r.IsDBNull(10) ? null : r.GetString(10),
            CreatedAt = ParseIso(r.GetString(11)),
            LastAccessedAt = ParseIso(r.GetString(12)),
            AccessCount = r.GetInt32(13),
            Status = (MemoryStatus)r.GetInt32(14),
            SupersededBy = r.IsDBNull(15) ? null : Guid.Parse(r.GetString(15)),
            RetiredAt = r.IsDBNull(16) ? null : ParseIso(r.GetString(16)),
            Project = r.IsDBNull(17) ? null : r.GetString(17),
            Tags = ParseList(r.IsDBNull(18) ? null : r.GetString(18)),
            Provenance = r.IsDBNull(19) ? MemoryProvenance.Unknown : (MemoryProvenance)r.GetInt32(19),
            Trust = r.IsDBNull(20) ? MemoryTrust.Accepted : (MemoryTrust)r.GetInt32(20),
            ReinstateHints = ParseList(r.IsDBNull(21) ? null : r.GetString(21)),
            StatusReason = r.IsDBNull(22) ? null : r.GetString(22),
            UpdatedAt = r.IsDBNull(23) ? null : ParseIso(r.GetString(23)),
            Outcome = r.IsDBNull(24) ? ExperienceOutcome.None : (ExperienceOutcome)r.GetInt32(24),
            Effort = r.IsDBNull(25) ? null : r.GetInt32(25),
            Lesson = r.IsDBNull(26) ? null : r.GetString(26),
            Conflict = r.IsDBNull(27)
                ? null
                : new ConflictRecord(
                    Guid.Parse(r.GetString(27)),
                    r.IsDBNull(28) ? Conflicts.UnknownConfidence : r.GetDouble(28),
                    r.IsDBNull(29) ? ConflictState.Pending : (ConflictState)r.GetInt32(29),
                    r.IsDBNull(30) ? null : r.GetString(30),
                    r.IsDBNull(31) ? ParseIso(r.GetString(11)) : ParseIso(r.GetString(31))),
            TrueFrom = r.IsDBNull(32) ? null : ParseIso(r.GetString(32)),
            TrueUntil = r.IsDBNull(33) ? null : ParseIso(r.GetString(33)),
        };
    }

    // Lists are small (a memory's tags or hints), so a JSON array in a TEXT
    // column is enough; nothing queries inside them in SQL.
    private static object JsonList(IReadOnlyList<string> values) =>
        values.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(values);

    private static IReadOnlyList<string> ParseList(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<string>>(json) ?? [];

    private static string Iso(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseIso(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
