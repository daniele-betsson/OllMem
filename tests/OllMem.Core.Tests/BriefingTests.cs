using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Tests;

public class BriefingTests
{
    private static readonly Namespace User = EngineFactory.UserNamespace();
    private static readonly Namespace Agent = EngineFactory.AgentNamespace();

    [Fact]
    public async Task Briefing_gathers_every_section_for_a_project()
    {
        var (engine, clock, _) = EngineFactory.Create();

        var staleFact = await engine.RememberAsync(Agent, "The CI image is built nightly",
            GraphEdge.Create("ci image", "built", "nightly"), new WriteLabels("ollmem"));
        clock.Advance(TimeSpan.FromDays(120));

        await engine.RememberAsync(User, "User prefers tabs over spaces", GraphEdge.Create("user", "prefers", "tabs"));

        await engine.RememberAsync(Agent, "Deploys go through Cloud Run",
            GraphEdge.Create("deploys", "go through", "Cloud Run"), new WriteLabels("ollmem"));
        await engine.RememberAsync(Agent, "Goliath deploys to Firebase",
            GraphEdge.Create("goliath deploys", "go to", "Firebase"), new WriteLabels("goliath"));
        await engine.RememberAsync(Agent, "Tests run with dotnet test",
            GraphEdge.Create("tests", "run with", "dotnet test"), new WriteLabels("ollmem"));
        clock.Advance(TimeSpan.FromDays(1));
        await engine.RememberAsync(Agent, "Tests run with dotnet test --no-build",
            GraphEdge.Create("tests", "run with", "dotnet test --no-build"), new WriteLabels("ollmem"));

        await engine.LogAbandonedAsync(Agent, "onnxruntime on alpine", "SIGILL on musl", "debian-slim",
            labels: new WriteLabels("ollmem"));
        await engine.LogAbandonedAsync(Agent, "firebase emulator in ci", "flaky", labels: new WriteLabels("goliath"));
        await engine.ExtractAndStoreAsync(Agent, "User: I use Rider", new WriteLabels("ollmem"));
        await engine.SuppressTopicAsync("owner1", "pisource");
        await engine.RememberAsync(Agent, "pisource.org mirrors are slow", labels: new WriteLabels("ollmem"));

        var briefing = await engine.BriefingAsync("owner1", "OllMem");

        Assert.Equal("ollmem", briefing.Project);
        Assert.Equal("onnxruntime on alpine", Assert.Single(briefing.DeadEnds).Edge.Subject);
        Assert.Contains(briefing.Preferences, n => n.Statement.Contains("tabs"));
        Assert.Contains(briefing.ProjectFacts, n => n.Statement.Contains("Cloud Run"));
        Assert.DoesNotContain(briefing.ProjectFacts, n => n.Statement.Contains("Firebase"));
        Assert.DoesNotContain(briefing.ProjectFacts, n => n.IsDeadEnd);

        var change = Assert.Single(briefing.RecentChanges);
        Assert.Equal("Tests run with dotnet test", change.Previous.Statement);
        Assert.Equal("Tests run with dotnet test --no-build", change.Current!.Statement);

        Assert.Equal(staleFact.Node.Id, Assert.Single(briefing.Stale).Id);
        Assert.Equal(1, briefing.StaleCount);
        Assert.Equal(1, briefing.CandidateCount);
        Assert.Equal("pisource", Assert.Single(briefing.Suppressions).Topic);
        Assert.DoesNotContain(briefing.ProjectFacts, n => n.Statement.Contains("pisource"));

        var text = briefing.ToText();
        Assert.Contains("Dead ends - do not retry these:\n- onnxruntime on alpine: SIGILL on musl Instead: debian-slim", text);
        Assert.Contains("User preferences:\n- User prefers tabs over spaces", text);
        Assert.Contains("Project facts (ollmem):", text);
        Assert.Contains("Tests run with dotnet test --no-build (was: Tests run with dotnet test)", text);
        Assert.Contains($"[{staleFact.Node.Id}]", text);
        Assert.Contains("ollmem-mcp trust list", text);
        Assert.Contains("Suppressed topics (never bring up): pisource", text);
        Assert.DoesNotContain("Firebase", text);
        Assert.DoesNotContain("pisource.org", text);
    }

    [Fact]
    public async Task Without_a_project_it_lists_agent_lessons_that_belong_to_no_project()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.RememberAsync(Agent, "Always run the formatter before committing");
        await engine.RememberAsync(Agent, "Ollmem tests are offline", labels: new WriteLabels("ollmem"));

        var briefing = await engine.BriefingAsync("owner1");

        Assert.Null(briefing.Project);
        Assert.Equal("Always run the formatter before committing", Assert.Single(briefing.ProjectFacts).Statement);
        Assert.Contains("Agent lessons:", briefing.ToText());
    }

    [Fact]
    public async Task Briefing_is_a_read_not_a_use()
    {
        var (engine, _, audit) = EngineFactory.Create();
        var fact = await engine.RememberAsync(User, "User prefers tabs", GraphEdge.Create("user", "prefers", "tabs"));
        var entries = (await audit.ReadAsync()).Count;

        await engine.BriefingAsync("owner1");

        Assert.Equal(entries, (await audit.ReadAsync()).Count);
        Assert.Equal(0, (await engine.GetAsync("owner1", fact.Node.Id))!.Node.AccessCount);
    }

    [Fact]
    public async Task Session_memories_rejected_ones_and_unlinked_owners_stay_out()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.RememberAsync(EngineFactory.SessionNamespace(), "Working on the hooks right now");
        var rejected = await engine.RememberAsync(User, "User hates tests", GraphEdge.Create("user", "hates", "tests"));
        await engine.RejectAsync(rejected.Node.Id, "wrong");
        await engine.RememberAsync(new Namespace("stranger", MemoryScope.User, "u1"), "Stranger likes cats",
            GraphEdge.Create("user", "likes", "cats"));

        var briefing = await engine.BriefingAsync("owner1");

        Assert.True(briefing.IsEmpty);
        Assert.Contains("No memories yet", briefing.ToText());
    }

    [Fact]
    public async Task The_text_stays_compact_with_a_large_store()
    {
        var (engine, _, _) = EngineFactory.Create();
        for (var i = 0; i < 60; i++)
        {
            await engine.RememberAsync(User, $"User preference number {i} " + new string('x', 300),
                GraphEdge.Create("user", $"pref {i}", $"value {i}"));
            await engine.RememberAsync(Agent, $"Project fact number {i}", GraphEdge.Create($"fact {i}", "is", $"{i}"),
                new WriteLabels("ollmem"));
            await engine.LogAbandonedAsync(Agent, $"approach number{i} variant", "failed", labels: new WriteLabels("ollmem"));
        }

        var text = (await engine.BriefingAsync("owner1", "ollmem")).ToText();

        // 8 preferences and dead ends, 10 facts, snippets capped at 160 characters.
        Assert.True(text.Length < 5_000, $"briefing was {text.Length} characters");
    }
}
