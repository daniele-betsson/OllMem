namespace OllMem.Core.Domain;

/// <summary>Where a recorded contradiction between two memories stands.</summary>
public enum ConflictState
{
    /// <summary>
    /// The reconciler judged that a newer memory replaces this one but was not
    /// confident enough to act on it: both stay current until it is resolved.
    /// </summary>
    Pending = 0,

    /// <summary>
    /// Superseded automatically, because the relation matched exactly or the
    /// reconciler was confident. Nobody has reviewed it; it can still be reversed.
    /// </summary>
    Applied = 1,

    /// <summary>Reviewed: the newer memory does replace this one.</summary>
    Confirmed = 2,

    /// <summary>Reviewed: the two are related but both true, so both stay current.</summary>
    BothValid = 3,

    /// <summary>Reviewed: neither is true, so both were archived.</summary>
    BothWrong = 4,

    /// <summary>Reviewed: the two are not about the same thing, so both stay current.</summary>
    FalsePositive = 5,
}

/// <summary>What a review decides about a recorded conflict.</summary>
public enum ConflictResolution
{
    /// <summary>The newer memory replaces the older one.</summary>
    Supersedes,

    /// <summary>Both are true; undo any supersession.</summary>
    BothValid,

    /// <summary>Neither is true; archive both.</summary>
    BothWrong,

    /// <summary>The reconciler was wrong to pair them; undo any supersession.</summary>
    FalsePositive,

    /// <summary>Put the pair back in the queue as pending, undoing any supersession.</summary>
    Reopened,
}

/// <summary>
/// A contradiction between this memory and a newer one, recorded on the older
/// (contested) memory. The record lives here rather than on the newer memory
/// because this is the memory whose state a supersession and its reversal
/// change: keeping both on one document is what lets a sync between machines
/// tell a later reversal from an earlier retirement.
/// </summary>
/// <param name="With">The newer memory that contradicts or replaced this one.</param>
/// <param name="Confidence">How sure the decision to supersede was, 0 to 1; 1 for an exact relation.</param>
/// <param name="State">Where it stands.</param>
/// <param name="Reason">Why the pair was judged to conflict, e.g. the reconciler's short justification.</param>
/// <param name="DetectedAt">When the conflict was recorded.</param>
public sealed record ConflictRecord(
    Guid With,
    double Confidence,
    ConflictState State,
    string? Reason,
    DateTimeOffset DetectedAt)
{
    /// <summary>Waiting for a review.</summary>
    public bool IsPending => State == ConflictState.Pending;

    /// <summary>
    /// A state in which the older memory is not superseded by <see cref="With"/>:
    /// pending, or reviewed as anything other than a replacement.
    /// </summary>
    public bool KeepsOlder => State is not (ConflictState.Applied or ConflictState.Confirmed);
}

/// <summary>A recorded conflict with both of its memories, for listing and review.</summary>
/// <param name="Older">The contested memory, which carries <paramref name="Record"/>.</param>
/// <param name="Newer">The memory that contradicts it.</param>
/// <param name="Record">The conflict as recorded.</param>
public sealed record MemoryConflict(MemoryNode Older, MemoryNode Newer, ConflictRecord Record);

/// <summary>What resolving a conflict did.</summary>
/// <param name="Conflict">The pair after the call.</param>
/// <param name="PreviousState">Where the conflict stood before.</param>
/// <param name="Changed">False when it already stood as asked and nothing changed.</param>
public sealed record ConflictResolutionResult(MemoryConflict Conflict, ConflictState PreviousState, bool Changed);

public static class Conflicts
{
    /// <summary>The confidence recorded for a supersession by exact relation.</summary>
    public const double RelationConfidence = 1.0;

    /// <summary>
    /// The confidence assumed for a semantic supersession whose reconciler
    /// gave none. Below the default auto-supersede threshold, so an unknown
    /// confidence is held for review rather than acted on.
    /// </summary>
    public const double UnknownConfidence = 0.5;

    /// <summary>Parse a resolution as tools and the API spell it: <c>both_valid</c>, <c>both-valid</c> or <c>BothValid</c>.</summary>
    public static ConflictResolution ParseResolution(string value) =>
        Key(value) switch
        {
            "supersedes" or "supersede" => ConflictResolution.Supersedes,
            "bothvalid" => ConflictResolution.BothValid,
            "bothwrong" => ConflictResolution.BothWrong,
            "falsepositive" => ConflictResolution.FalsePositive,
            "reopened" or "reopen" => ConflictResolution.Reopened,
            _ => throw new ArgumentException(
                "outcome must be one of: supersedes, both_valid, both_wrong, false_positive, reopened.", nameof(value)),
        };

    /// <summary>Parse a state filter; null or <c>all</c> means every state.</summary>
    public static ConflictState? ParseStateFilter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || Key(value) == "all")
            return null;

        foreach (var state in Enum.GetValues<ConflictState>())
        {
            if (Key(state.ToString()) == Key(value))
                return state;
        }

        throw new ArgumentException(
            "state must be one of: pending, applied, confirmed, both_valid, both_wrong, false_positive, all.",
            nameof(value));
    }

    /// <summary>The snake_case spelling tools and the API use, e.g. <c>both_valid</c>.</summary>
    public static string ToWireName(ConflictState state) => state switch
    {
        ConflictState.BothValid => "both_valid",
        ConflictState.BothWrong => "both_wrong",
        ConflictState.FalsePositive => "false_positive",
        _ => state.ToString().ToLowerInvariant(),
    };

    private static string Key(string value) =>
        value.Trim().Replace("_", "").Replace("-", "").Replace(" ", "").ToLowerInvariant();
}
