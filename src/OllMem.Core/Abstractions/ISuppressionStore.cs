namespace OllMem.Core.Abstractions;

/// <summary>A topic an owner has asked recall to stop surfacing.</summary>
/// <param name="Owner">The owner it applies to, lower-cased.</param>
/// <param name="Topic">The topic, lower-cased; matched as a substring of statements and triples.</param>
/// <param name="Reason">Why it was suppressed, if given.</param>
/// <param name="CreatedAt">When it was suppressed.</param>
public sealed record TopicSuppression(string Owner, string Topic, string? Reason, DateTimeOffset CreatedAt)
{
    /// <summary>Whether the text mentions this topic (case-insensitive substring).</summary>
    public bool Matches(string text) => text.Contains(Topic, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Per-owner topic suppressions. Stored with the memory (and synced with it),
/// so a topic suppressed on one machine is suppressed on every machine.
/// </summary>
public interface ISuppressionStore
{
    /// <summary>Add or replace a suppression. Topics are compared case-insensitively.</summary>
    ValueTask AddAsync(TopicSuppression suppression, CancellationToken ct = default);

    /// <summary>Remove a suppression; returns whether one existed.</summary>
    ValueTask<bool> RemoveAsync(string owner, string topic, CancellationToken ct = default);

    /// <summary>Every suppression belonging to any of <paramref name="owners"/>.</summary>
    ValueTask<IReadOnlyList<TopicSuppression>> ListAsync(IReadOnlySet<string> owners, CancellationToken ct = default);
}
