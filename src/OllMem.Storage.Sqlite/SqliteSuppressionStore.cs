using System.Globalization;
using OllMem.Core.Abstractions;
using OllMem.Core.Storage;

namespace OllMem.Storage.Sqlite;

/// <summary>Persistent per-owner topic suppressions in the <c>suppressions</c> table.</summary>
public sealed class SqliteSuppressionStore : ISuppressionStore
{
    private readonly SqliteStoreContext _ctx;

    public SqliteSuppressionStore(SqliteStoreContext ctx) => _ctx = ctx;

    public async ValueTask AddAsync(TopicSuppression suppression, CancellationToken ct = default)
    {
        var s = InMemorySuppressionStore.Normalize(suppression);
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO suppressions (owner, topic, reason, created_at) VALUES ($owner, $topic, $reason, $createdAt)
            ON CONFLICT(owner, topic) DO UPDATE SET reason = excluded.reason
            """;
        cmd.Parameters.AddWithValue("$owner", s.Owner);
        cmd.Parameters.AddWithValue("$topic", s.Topic);
        cmd.Parameters.AddWithValue("$reason", (object?)s.Reason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$createdAt", s.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask<bool> RemoveAsync(string owner, string topic, CancellationToken ct = default)
    {
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM suppressions WHERE owner = $owner AND topic = $topic";
        cmd.Parameters.AddWithValue("$owner", owner.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$topic", topic.Trim().ToLowerInvariant());
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async ValueTask<IReadOnlyList<TopicSuppression>> ListAsync(
        IReadOnlySet<string> owners, CancellationToken ct = default)
    {
        if (owners.Count == 0)
            return [];

        var normalized = owners.Select(o => o.Trim().ToLowerInvariant()).Distinct().ToList();
        await using var conn = _ctx.OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT owner, topic, reason, created_at FROM suppressions " +
            $"WHERE owner IN ({string.Join(", ", normalized.Select((_, i) => $"$o{i}"))}) ORDER BY topic";
        for (var i = 0; i < normalized.Count; i++)
            cmd.Parameters.AddWithValue($"$o{i}", normalized[i]);

        var list = new List<TopicSuppression>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new TopicSuppression(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return list;
    }
}
