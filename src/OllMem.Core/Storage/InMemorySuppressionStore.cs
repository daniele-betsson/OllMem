using System.Collections.Concurrent;
using OllMem.Core.Abstractions;

namespace OllMem.Core.Storage;

/// <summary>Thread-safe in-memory <see cref="ISuppressionStore"/>.</summary>
public sealed class InMemorySuppressionStore : ISuppressionStore
{
    private readonly ConcurrentDictionary<(string Owner, string Topic), TopicSuppression> _items = new();

    public ValueTask AddAsync(TopicSuppression suppression, CancellationToken ct = default)
    {
        var normalized = Normalize(suppression);
        _items[(normalized.Owner, normalized.Topic)] = normalized;
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> RemoveAsync(string owner, string topic, CancellationToken ct = default) =>
        ValueTask.FromResult(_items.TryRemove((owner.Trim().ToLowerInvariant(), topic.Trim().ToLowerInvariant()), out _));

    public ValueTask<IReadOnlyList<TopicSuppression>> ListAsync(
        IReadOnlySet<string> owners, CancellationToken ct = default)
    {
        var match = new HashSet<string>(owners.Select(o => o.Trim().ToLowerInvariant()));
        return ValueTask.FromResult<IReadOnlyList<TopicSuppression>>(
            _items.Values.Where(s => match.Contains(s.Owner)).OrderBy(s => s.Topic, StringComparer.Ordinal).ToList());
    }

    /// <summary>Lower-case and trim owner and topic, the form every store keeps them in.</summary>
    public static TopicSuppression Normalize(TopicSuppression s) => s with
    {
        Owner = s.Owner.Trim().ToLowerInvariant(),
        Topic = s.Topic.Trim().ToLowerInvariant(),
        Reason = string.IsNullOrWhiteSpace(s.Reason) ? null : s.Reason.Trim(),
    };
}
