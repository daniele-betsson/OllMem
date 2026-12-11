using OllMem.Core.Abstractions;
using OllMem.Core.Domain;
using OllMem.Core.Storage;

namespace OllMem.Core.Tests;

public class ProjectDomainTests
{
    private static readonly Namespace Agent = EngineFactory.AgentNamespace();

    [Theory]
    [InlineData("Py", "python")]
    [InlineData(" K8s ", "kubernetes")]
    [InlineData(".NET", "dotnet")]
    [InlineData("C#", "csharp")]
    [InlineData("Node.js", "nodejs")]
    [InlineData("GitHub Actions", "github-actions")]
    [InlineData("docker_compose", "docker")]
    [InlineData("c++", "c++")]
    [InlineData("rust", "rust")]
    public void Domains_are_normalised_and_aliases_resolved(string raw, string expected) =>
        Assert.Equal(expected, ProjectDomains.NormalizeDomain(raw));

    [Fact]
    public void Domain_lists_split_on_commas_and_come_back_sorted_and_unique()
    {
        Assert.Equal(["docker", "python", "rust"], ProjectDomains.NormalizeDomains(["rust, py", "Docker", "python"]));
        Assert.Throws<ArgumentException>(() => ProjectDomains.NormalizeDomain("  "));
        Assert.Throws<ArgumentException>(() => ProjectDomains.NormalizeDomain("!!!"));
        Assert.Equal("cpp", ProjectDomains.Slug("c++"));
        Assert.Equal("csharp", ProjectDomains.Slug("c#"));
    }

    [Fact]
    public async Task A_project_profile_is_stored_as_triples_and_redeclaring_supersedes_it()
    {
        var (engine, clock, _) = EngineFactory.Create();

        var first = await engine.SetProjectAsync(Agent, "OllMem", ["C#", "dotnet", "sqlite"], ".NET 10, ASP.NET Core");
        Assert.Equal(RememberOutcome.Created, first.Domains.Outcome);
        Assert.Equal(new GraphEdge("project:ollmem", "works_in_domains", "csharp, dotnet, sqlite"), first.Domains.Node.Edge);
        Assert.Equal("ollmem", first.Domains.Node.Project);
        Assert.Contains(ProjectDomains.ProfileTag, first.Domains.Node.Tags);
        Assert.Equal(["csharp", "dotnet", "sqlite"], first.Profile.Domains);
        Assert.Equal(".NET 10, ASP.NET Core", first.Profile.Stack);

        clock.Advance(TimeSpan.FromMinutes(1));
        var same = await engine.SetProjectAsync(Agent, "ollmem", ["sqlite", "dotnet", "cs"]);
        Assert.Equal(RememberOutcome.Refreshed, same.Domains.Outcome);
        Assert.Null(same.Stack);
        Assert.Equal(".NET 10, ASP.NET Core", same.Profile.Stack);

        clock.Advance(TimeSpan.FromMinutes(1));
        var changed = await engine.SetProjectAsync(Agent, "ollmem", ["csharp", "docker"]);
        Assert.Equal(RememberOutcome.Superseded, changed.Domains.Outcome);
        Assert.Equal(first.Domains.Node.Id, changed.Domains.SupersededId);

        // A second project's profile never touches the first, however alike they read.
        await engine.SetProjectAsync(Agent, "goliath", ["typescript", "docker"]);

        var all = await engine.ListProjectsAsync("owner1");
        Assert.Equal(["goliath", "ollmem"], all.Select(p => p.Name));
        Assert.Equal(["csharp", "docker"], all.Single(p => p.Name == "ollmem").Domains);

        var docker = await engine.ListProjectsAsync("owner1", "docker");
        Assert.Equal(2, docker.Count);
        var ts = await engine.ListProjectsAsync("owner1", "ts");
        Assert.Equal("goliath", Assert.Single(ts).Name);

        await Assert.ThrowsAsync<ArgumentException>(async () => await engine.SetProjectAsync(Agent, "x", []));
        await Assert.ThrowsAsync<ArgumentException>(async () => await engine.SetProjectAsync(Agent, " ", ["rust"]));
    }

    [Fact]
    public async Task Profiles_of_linked_owners_are_visible_and_unlinked_ones_are_not()
    {
        var links = new InMemoryOwnerLinkStore();
        var (engine, _, _) = EngineFactory.Create(ownerLinks: links);
        await engine.SetProjectAsync(EngineFactory.AgentNamespace("laptop"), "weave", ["kafka"]);
        await engine.SetProjectAsync(EngineFactory.AgentNamespace("stranger"), "secret", ["kafka"]);

        Assert.Empty(await engine.ListProjectsAsync("desktop"));
        await engine.LinkOwnersAsync("desktop", "laptop");
        Assert.Equal("weave", Assert.Single(await engine.ListProjectsAsync("desktop", "kafka")).Name);
        Assert.Empty(await engine.ListProjectsAsync("desktop", "kafka", includeLinkedOwners: false));
    }

    [Fact]
    public async Task A_domain_filtered_recall_reaches_every_project_declaring_the_domain()
    {
        var (engine, _, _) = EngineFactory.Create();
        await engine.SetProjectAsync(Agent, "engine", ["rust", "wasm"]);
        await engine.SetProjectAsync(Agent, "scraper", ["python"]);

        await engine.RememberAsync(Agent, "cargo build caches live in the target directory", labels: new WriteLabels("engine"));
        await engine.RememberAsync(Agent, "the scraper caches pages in redis", labels: new WriteLabels("scraper"));
        await engine.RememberAsync(Agent, "the cli caches crates offline with cargo vendor", labels: new WriteLabels("tools", ["rust"]));
        await engine.RememberAsync(Agent, "user prefers small focused caches");

        var rust = await engine.RecallAsync(Agent, "how are caches handled", topK: 10, filter: new RecallFilter(Domain: "rs"));
        var statements = rust.Select(r => r.Node.Statement).ToList();
        Assert.Contains("cargo build caches live in the target directory", statements);
        Assert.Contains("the cli caches crates offline with cargo vendor", statements);
        Assert.Contains("user prefers small focused caches", statements);
        Assert.DoesNotContain("the scraper caches pages in redis", statements);
        Assert.DoesNotContain(rust, r => ProjectDomains.IsProfile(r.Node) && r.Node.Project == "scraper");

        var strict = await engine.RecallAsync(
            Agent, "how are caches handled", topK: 10, filter: new RecallFilter(Domain: "rust", StrictProject: true));
        Assert.DoesNotContain(strict, r => r.Node.Project is null && !r.Node.Tags.Contains("rust"));
        Assert.Contains(strict, r => r.Node.Statement.StartsWith("the cli caches", StringComparison.Ordinal));

        // A domain and a project together reach either.
        var both = await engine.RecallAsync(
            Agent, "how are caches handled", topK: 10,
            filter: new RecallFilter(Project: "scraper", Domain: "rust", StrictProject: true));
        Assert.Contains(both, r => r.Node.Statement == "the scraper caches pages in redis");
        Assert.Contains(both, r => r.Node.Statement == "cargo build caches live in the target directory");
    }
}
