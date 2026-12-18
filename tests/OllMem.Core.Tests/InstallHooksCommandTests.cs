using System.Text.Json.Nodes;
using OllMem.Core.Hooks;

namespace OllMem.Core.Tests;

/// <summary>
/// install-hooks against settings files in a temp HOME and project directory;
/// the real ~/.claude/settings.json is never touched.
/// </summary>
public sealed class InstallHooksCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ollmem-install-{Guid.NewGuid():N}");
    private string Home => Path.Combine(_root, "home");
    private string Work => Path.Combine(_root, "work");
    private string UserSettings => Path.Combine(Home, ".claude", "settings.json");
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero));

    public InstallHooksCommandTests()
    {
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Work);
    }

    private async Task<(int Exit, string Out)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var exit = await new InstallHooksCommand(output, Home, Work, _clock).RunAsync(args);
        return (exit, output.ToString());
    }

    private static JsonObject Load(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    private string Backups(string path) =>
        string.Join(",", Directory.GetFiles(Path.GetDirectoryName(path)!, "settings.json.ollmem-backup-*").Select(Path.GetFileName));

    [Fact]
    public async Task A_fresh_install_writes_all_three_hooks()
    {
        var (exit, output) = await RunAsync("--owner", "jonathansant", "--command", "/opt/ollmem/bin/ollmem-mcp");

        Assert.Equal(0, exit);
        Assert.Contains("Installed OllMem hooks", output);
        var hooks = Load(UserSettings)["hooks"]!.AsObject();

        var start = hooks["SessionStart"]![0]!.AsObject();
        Assert.Null(start["matcher"]);
        Assert.Equal("/opt/ollmem/bin/ollmem-mcp hook session-start --owner jonathansant",
            start["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal("command", start["hooks"]![0]!["type"]!.GetValue<string>());

        var pre = hooks["PreToolUse"]![0]!.AsObject();
        Assert.Equal("Edit|Write|MultiEdit|Bash|PowerShell", pre["matcher"]!.GetValue<string>());
        Assert.Equal(10, pre["hooks"]![0]!["timeout"]!.GetValue<int>());

        var end = hooks["SessionEnd"]![0]!.AsObject();
        Assert.Equal(60, end["hooks"]![0]!["timeout"]!.GetValue<int>());
        Assert.Equal("", Backups(UserSettings));
    }

    [Fact]
    public async Task Existing_settings_are_kept_backed_up_and_a_rerun_changes_nothing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettings)!);
        var original = """
            {
              "model": "opus",
              "permissions": { "allow": ["Bash(git add:*)", "Bash(npm run build && npm test)"] },
              "hooks": {
                "PreToolUse": [
                  { "matcher": "Bash", "hooks": [ { "type": "command", "command": "~/.claude/hooks/block-rm.sh" } ] }
                ],
                "Stop": [ { "hooks": [ { "type": "command", "command": "say done" } ] } ]
              },
              "env": { "FOO": "bär" }
            }
            """;
        await File.WriteAllTextAsync(UserSettings, original);

        var (exit, output) = await RunAsync("--owner", "me");
        Assert.Equal(0, exit);
        Assert.Contains("Backed up", output);
        var backup = Path.Combine(Path.GetDirectoryName(UserSettings)!, "settings.json.ollmem-backup-20261125-100000");
        Assert.Equal(original, await File.ReadAllTextAsync(backup));

        var settings = Load(UserSettings);
        Assert.Equal("opus", settings["model"]!.GetValue<string>());
        Assert.Equal("bär", settings["env"]!["FOO"]!.GetValue<string>());
        Assert.Equal("say done", settings["hooks"]!["Stop"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
        var pre = settings["hooks"]!["PreToolUse"]!.AsArray();
        Assert.Equal(2, pre.Count);
        Assert.Equal("~/.claude/hooks/block-rm.sh", pre[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal("ollmem-mcp hook pre-tool-use --owner me", pre[1]!["hooks"]![0]!["command"]!.GetValue<string>());

        // Unescaped characters stay unescaped.
        var text = await File.ReadAllTextAsync(UserSettings);
        Assert.Contains("npm run build && npm test", text);
        Assert.Contains("bär", text);

        // Idempotent: the second run leaves the file and the backups alone.
        _clock.Advance(TimeSpan.FromMinutes(5));
        var (again, againOut) = await RunAsync("--owner", "me");
        Assert.Equal(0, again);
        Assert.Contains("already installed", againOut);
        Assert.Equal(text, await File.ReadAllTextAsync(UserSettings));
        Assert.Equal("settings.json.ollmem-backup-20261125-100000", Backups(UserSettings));
    }

    [Fact]
    public async Task A_new_launcher_or_owner_updates_the_entries_in_place()
    {
        await RunAsync("--owner", "me", "--command", "/old/ollmem-mcp");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await RunAsync("--owner", "me2", "--command", "/new path/ollmem-mcp");

        var hooks = Load(UserSettings)["hooks"]!.AsObject();
        foreach (var name in new[] { "SessionStart", "PreToolUse", "SessionEnd" })
        {
            var group = Assert.Single(hooks[name]!.AsArray());
            Assert.StartsWith("'/new path/ollmem-mcp' hook ", group!["hooks"]![0]!["command"]!.GetValue<string>());
            Assert.EndsWith("--owner me2", group["hooks"]![0]!["command"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task An_ollmem_handler_sharing_a_group_is_moved_out_and_the_other_handler_kept()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettings)!);
        await File.WriteAllTextAsync(UserSettings, """
            { "hooks": { "SessionEnd": [ { "hooks": [
                { "type": "command", "command": "ollmem-mcp hook session-end --owner old" },
                { "type": "command", "command": "notify-send bye" } ] } ] } }
            """);

        await RunAsync("--owner", "me");

        var groups = Load(UserSettings)["hooks"]!["SessionEnd"]!.AsArray();
        Assert.Equal(2, groups.Count);
        Assert.Equal("notify-send bye", Assert.Single(groups[0]!["hooks"]!.AsArray())!["command"]!.GetValue<string>());
        Assert.Equal("ollmem-mcp hook session-end --owner me", groups[1]!["hooks"]![0]!["command"]!.GetValue<string>());
    }

    [Fact]
    public async Task Dry_run_writes_nothing_and_project_targets_the_working_directory()
    {
        var (exit, output) = await RunAsync("--owner", "me", "--dry-run");
        Assert.Equal(0, exit);
        Assert.Contains("Dry run", output);
        Assert.Contains("hook session-start --owner me", output);
        Assert.False(File.Exists(UserSettings));

        var (projectExit, _) = await RunAsync("--owner", "me", "--project");
        Assert.Equal(0, projectExit);
        Assert.True(File.Exists(Path.Combine(Work, ".claude", "settings.json")));
        Assert.False(File.Exists(UserSettings));
    }

    [Fact]
    public async Task A_settings_file_that_is_not_an_object_is_left_alone()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettings)!);
        await File.WriteAllTextAsync(UserSettings, "{ not json");
        var (exit, output) = await RunAsync("--owner", "me");
        Assert.Equal(1, exit);
        Assert.Contains("nothing changed", output);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(UserSettings));

        await File.WriteAllTextAsync(UserSettings, """{ "hooks": [] }""");
        Assert.Equal(1, (await RunAsync("--owner", "me")).Exit);
        Assert.Equal("""{ "hooks": [] }""", await File.ReadAllTextAsync(UserSettings));
    }

    [Fact]
    public async Task Remove_takes_out_only_ollmem_handlers_and_needs_no_owner()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettings)!);
        await File.WriteAllTextAsync(UserSettings, """
            { "model": "opus", "hooks": { "SessionEnd": [ { "hooks": [
                { "type": "command", "command": "notify-send bye" } ] } ] } }
            """);
        await RunAsync("--owner", "me");

        var (exit, output) = await RunAsync("--remove");

        Assert.Equal(0, exit);
        Assert.Contains("Removed OllMem hooks", output);
        var root = Load(UserSettings);
        Assert.Equal("opus", root["model"]!.GetValue<string>());
        var hooks = root["hooks"]!.AsObject();
        Assert.Null(hooks["SessionStart"]);
        Assert.Null(hooks["PreToolUse"]);
        Assert.Equal("notify-send bye",
            Assert.Single(Assert.Single(hooks["SessionEnd"]!.AsArray())!["hooks"]!.AsArray())!["command"]!.GetValue<string>());

        var (again, againOutput) = await RunAsync("--remove");
        Assert.Equal(0, again);
        Assert.Contains("nothing changed", againOutput);
    }

    [Fact]
    public async Task Remove_drops_an_emptied_hooks_object_and_tolerates_a_missing_file()
    {
        var (missing, missingOutput) = await RunAsync("--remove");
        Assert.Equal(0, missing);
        Assert.Contains("does not exist", missingOutput);
        Assert.False(File.Exists(UserSettings));

        await RunAsync("--owner", "me");
        await RunAsync("--remove");
        Assert.Null(Load(UserSettings)["hooks"]);
    }

    [Theory]
    [InlineData("ollmem-mcp", "ollmem-mcp")]
    [InlineData("/a b/ollmem", "'/a b/ollmem'")]
    [InlineData("it's", "'it'\\''s'")]
    [InlineData("a@b.com", "a@b.com")]
    public void Quote_only_wraps_words_the_shell_would_split(string word, string expected) =>
        Assert.Equal(expected, InstallHooksCommand.Quote(word));

    // On Windows an agent may run a hook through cmd, which has no single quotes;
    // bash keeps a backslash before a letter inside double quotes.
    [Theory]
    [InlineData(@"C:\Program Files\ollmem-mcp.exe", "\"C:\\Program Files\\ollmem-mcp.exe\"")]
    [InlineData(@"C:\tools\ollmem-mcp.exe", "\"C:\\tools\\ollmem-mcp.exe\"")]
    [InlineData("jo smith", "\"jo smith\"")]
    [InlineData("ollmem-mcp", "ollmem-mcp")]
    public void Quote_on_windows_uses_double_quotes(string word, string expected) =>
        Assert.Equal(expected, InstallHooksCommand.Quote(word, windows: true));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
