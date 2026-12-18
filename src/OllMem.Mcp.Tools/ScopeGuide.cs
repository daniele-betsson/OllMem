namespace OllMem.Mcp;

/// <summary>
/// How to choose <c>scope</c> and <c>scopeId</c>, worded once for the tool
/// descriptions, the server instructions and the errors an agent sees when it
/// leaves them out or gets them wrong.
/// </summary>
public static class ScopeGuide
{
    public const string Scope =
        "Who the memory is about. user: the person (preferences, environment, corrections that hold in any project). " +
        "agent: the work (project facts and decisions, lessons, fixes, dead ends, outcomes). " +
        "session: only matters in this conversation. If unsure, use agent.";

    public const string ScopeId =
        "Which one within the scope, the same value every time. user: the owner id. agent: your agent id, e.g. " +
        "'claude-code' or 'cursor'. session: the session id.";

    public const string RecallScope =
        "Where to look first: user for questions about the person, agent for anything about the work. Other scopes " +
        "are searched too, ranked lower. Default agent.";

    public const string RecallScopeId =
        "Optional: user: the owner id. agent: your agent id, e.g. 'claude-code' or 'cursor'. session: the session " +
        "id. Left out, no single scopeId is favoured.";
}
