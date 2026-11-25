using System.Text.Json;
using OllMem.Core.Abstractions;
using OllMem.Core.Storage;

namespace OllMem.Storage.Git;

/// <summary>
/// Git-backed topic suppressions: one JSON file per (owner, topic) under
/// <c>suppressions/</c>, named from the normalised pair so two machines
/// suppressing the same topic write the same file, and unsuppressing is a
/// plain file deletion that syncs like any other.
/// </summary>
public sealed class GitSuppressionStore : ISuppressionStore
{
    private readonly GitStoreContext _ctx;

    public GitSuppressionStore(GitStoreContext ctx) => _ctx = ctx;

    public async ValueTask AddAsync(TopicSuppression suppression, CancellationToken ct = default)
    {
        var s = InMemorySuppressionStore.Normalize(suppression);

        await _ctx.Gate.WaitAsync(ct);
        try
        {
            var path = PathFor(s.Owner, s.Topic);
            var existing = File.Exists(path) ? Read(path) : null;

            // Keep the original creation time when the reason is only updated.
            var document = existing is null ? s : s with { CreatedAt = existing.CreatedAt };
            if (existing == document)
                return;

            Directory.CreateDirectory(_ctx.SuppressionsDirectory);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(document, GitJson.Document) + "\n", ct);
            _ctx.NotifyChanged();
        }
        finally
        {
            _ctx.Gate.Release();
        }
    }

    public async ValueTask<bool> RemoveAsync(string owner, string topic, CancellationToken ct = default)
    {
        await _ctx.Gate.WaitAsync(ct);
        try
        {
            var path = PathFor(owner.Trim().ToLowerInvariant(), topic.Trim().ToLowerInvariant());
            if (!File.Exists(path))
                return false;

            File.Delete(path);
            _ctx.NotifyChanged();
            return true;
        }
        finally
        {
            _ctx.Gate.Release();
        }
    }

    public async ValueTask<IReadOnlyList<TopicSuppression>> ListAsync(
        IReadOnlySet<string> owners, CancellationToken ct = default)
    {
        var match = new HashSet<string>(owners.Select(o => o.Trim().ToLowerInvariant()));

        await _ctx.Gate.WaitAsync(ct);
        try
        {
            if (!Directory.Exists(_ctx.SuppressionsDirectory))
                return [];

            return Directory.EnumerateFiles(_ctx.SuppressionsDirectory, "*.json")
                .Select(Read)
                .OfType<TopicSuppression>()
                .Where(s => match.Contains(s.Owner))
                .OrderBy(s => s.Topic, StringComparer.Ordinal)
                .ToList();
        }
        finally
        {
            _ctx.Gate.Release();
        }
    }

    private string PathFor(string owner, string topic) => Path.Combine(
        _ctx.SuppressionsDirectory, $"{Uri.EscapeDataString(owner)}__{Uri.EscapeDataString(topic)}.json");

    private static TopicSuppression? Read(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<TopicSuppression>(File.ReadAllText(file), GitJson.Document);
        }
        catch (JsonException)
        {
            // A torn or foreign file must not take recall down; skip it.
            return null;
        }
    }
}
