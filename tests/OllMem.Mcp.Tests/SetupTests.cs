using System.Text.Json.Nodes;
using OllMem.Core.Hooks;
using OllMem.Mcp.Setup;

namespace OllMem.Mcp.Tests;

/// <summary>
/// What `ollmem-mcp setup` and `ollmem-mcp service` decide on their own: which
/// installation a service, an MCP client entry or a hook belongs to, and what an
/// update may delete. Uninstalling or updating one installation must leave
/// another installation's service, registrations and hooks alone.
/// </summary>
public class SetupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ollmem-setup-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string Prefix(string name) => Path.Combine(_root, name);

    // ------------------------------------------------------------ service definitions

    [Fact]
    public void A_service_definition_runs_only_the_launcher_it_names()
    {
        // Arrange: a plist for ~/.ollmem, and a second installation at ~/.ollmem2
        var first = Path.Combine(Prefix(".ollmem"), "bin", "ollmem-api");
        var second = Path.Combine(Prefix(".ollmem2"), "bin", "ollmem-api");
        var plist = ApiService.PlistText("com.ollmem.api", first, "/tmp/api.log");

        // Act + Assert
        Assert.True(ApiService.DefinitionRuns(plist, first));
        Assert.False(ApiService.DefinitionRuns(plist, second));
        Assert.False(ApiService.DefinitionRuns(plist, first[..^1]));
    }

    [Fact]
    public void A_unit_quotes_its_launcher_and_logs_to_the_installation()
    {
        // Arrange: a path with a space and a % (a systemd specifier)
        const string launcher = "/home/me/my ollmem/100%/bin/ollmem-api";
        const string log = "/home/me/my ollmem/100%/logs/api.log";

        // Act
        var unit = ApiService.UnitText(launcher, log);

        // Assert
        Assert.Contains("ExecStart=\"/home/me/my ollmem/100%%/bin/ollmem-api\"", unit);
        Assert.Contains("StandardOutput=append:/home/me/my ollmem/100%%/logs/api.log", unit);
        Assert.Contains("StandardError=append:/home/me/my ollmem/100%%/logs/api.log", unit);
        Assert.True(ApiService.DefinitionRuns(unit, launcher));
    }

    [Fact]
    public void A_unit_written_by_the_old_service_sh_still_counts()
    {
        // Arrange: service.sh wrote ExecStart unquoted
        const string unit = "[Service]\nExecStart=/home/me/.ollmem/bin/ollmem-api\nRestart=on-failure\n";

        // Act + Assert
        Assert.True(ApiService.DefinitionRuns(unit, "/home/me/.ollmem/bin/ollmem-api"));
        Assert.False(ApiService.DefinitionRuns(unit, "/home/me/.ollmem/bin/ollmem-ap"));
    }

    [Fact]
    public void A_plist_escapes_xml_in_paths()
    {
        // Act
        var plist = ApiService.PlistText("com.ollmem.api", "/Users/a&b/bin/ollmem-api", "/Users/a&b/logs/api.log");

        // Assert
        Assert.Contains("<string>/Users/a&amp;b/bin/ollmem-api</string>", plist);
        Assert.DoesNotContain("a&b", plist);
        Assert.True(ApiService.DefinitionRuns(plist, "/Users/a&b/bin/ollmem-api"));
    }

    // ------------------------------------------------------------ paths

    [Fact]
    public void IsUnder_does_not_match_a_sibling_that_shares_a_prefix()
    {
        Assert.True(SetupPaths.IsUnder(Path.Combine(Prefix(".ollmem"), "bin", "x"), Prefix(".ollmem")));
        Assert.False(SetupPaths.IsUnder(Path.Combine(Prefix(".ollmem2"), "bin", "x"), Prefix(".ollmem")));
        Assert.False(SetupPaths.IsUnder(Prefix(".ollmem"), Prefix(".ollmem")));
    }

    [Fact]
    public void A_launcher_runs_the_installation_it_lives_in()
    {
        var launcher = Path.Combine(Prefix("a"), "bin", "ollmem-mcp");

        Assert.True(SetupPaths.RunsInstallation(launcher, null, Prefix("a")));
        Assert.False(SetupPaths.RunsInstallation(launcher, null, Prefix("b")));
        Assert.False(SetupPaths.RunsInstallation("", null, Prefix("a")));
    }

    [Fact]
    public void The_tool_itself_runs_the_installation_its_env_file_names_else_the_default_one()
    {
        // Arrange: the global tool, as MCP clients on Windows and hooks run it
        var tool = Path.Combine(SetupPaths.Home, ".dotnet", "tools", OperatingSystem.IsWindows() ? "ollmem-mcp.exe" : "ollmem-mcp");
        var custom = Prefix("custom");

        // Act + Assert: with OLLMEM_ENV_FILE, that installation
        Assert.True(SetupPaths.RunsInstallation(tool, Path.Combine(custom, "ollmem.env"), custom));
        Assert.False(SetupPaths.RunsInstallation(tool, Path.Combine(custom, "ollmem.env"), SetupPaths.DefaultPrefix));

        // without, the default installation (also for a bare command name)
        Assert.True(SetupPaths.RunsInstallation(tool, null, SetupPaths.DefaultPrefix));
        Assert.True(SetupPaths.RunsInstallation("ollmem-mcp", null, SetupPaths.DefaultPrefix));
        Assert.False(SetupPaths.RunsInstallation("ollmem-mcp", null, custom));

        // some other program called ollmem-mcp elsewhere is no installation's
        Assert.False(SetupPaths.RunsInstallation(Path.Combine(_root, "elsewhere", "ollmem-mcp"), null, SetupPaths.DefaultPrefix));
    }

    // ------------------------------------------------------------ MCP client entries

    [Fact]
    public void A_json_server_entry_is_matched_by_command_and_env_file()
    {
        var a = Prefix("a");
        var entry = new JsonObject { ["command"] = Path.Combine(a, "bin", "ollmem-mcp"), ["args"] = new JsonArray() };
        var tool = new JsonObject
        {
            ["command"] = "ollmem-mcp",
            ["env"] = new JsonObject { ["OLLMEM_ENV_FILE"] = Path.Combine(a, "ollmem.env") },
        };

        Assert.True(McpClients.RunsInstallation(entry, a));
        Assert.False(McpClients.RunsInstallation(entry, Prefix("b")));
        Assert.True(McpClients.RunsInstallation(tool, a));
        Assert.False(McpClients.RunsInstallation(tool, SetupPaths.DefaultPrefix));
    }

    [Fact]
    public void Claude_codes_mcp_get_answer_is_parsed()
    {
        // Arrange: `claude mcp get ollmem`, with and without an environment
        const string plain = """
            ollmem:
              Scope: User config (available in all your projects)
              Status: ✔ Connected
              Type: stdio
              Command: /Users/me/.ollmem/bin/ollmem-mcp
              Args:
              Environment:

            To remove this server, run: claude mcp remove ollmem -s user
            """;
        const string withEnv = """
            ollmem:
              Type: stdio
              Command: C:\Users\me\.dotnet\tools\ollmem-mcp.exe
              Args:
              Environment:
                OLLMEM_ENV_FILE=D:\OllMem\ollmem.env
            """;

        // Act + Assert
        Assert.Equal(("/Users/me/.ollmem/bin/ollmem-mcp", (string?)null), McpClients.ClaudeCodeEntry(plain));
        Assert.Equal((@"C:\Users\me\.dotnet\tools\ollmem-mcp.exe", (string?)@"D:\OllMem\ollmem.env"), McpClients.ClaudeCodeEntry(withEnv));
    }

    [Fact]
    public void Codexs_ollmem_tables_are_parsed_and_others_ignored()
    {
        string[] toml =
        [
            "[mcp_servers.other]",
            "command = \"/usr/bin/other\"",
            "",
            "[mcp_servers.ollmem]",
            "command = \"C:\\\\Users\\\\me\\\\.dotnet\\\\tools\\\\ollmem-mcp.exe\"",
            "args = []",
            "",
            "[mcp_servers.ollmem.env]",
            "OLLMEM_ENV_FILE = \"D:\\\\OllMem\\\\ollmem.env\"",
        ];

        var (command, envFile) = McpClients.CodexEntry(toml);

        Assert.Equal(@"C:\Users\me\.dotnet\tools\ollmem-mcp.exe", command);
        Assert.Equal(@"D:\OllMem\ollmem.env", envFile);
    }

    // ------------------------------------------------------------ hooks

    [Theory]
    [InlineData("claude")]
    [InlineData("cursor")]
    [InlineData("copilot")]
    [InlineData("gemini")]
    public async Task Hooks_written_for_windows_or_posix_give_back_their_launcher(string client)
    {
        foreach (var windows in new[] { false, true })
        {
            // Arrange: a launcher with a space, which must be quoted
            var home = Path.Combine(_root, $"home-{client}-{windows}");
            var launcher = windows ? @"C:\Users\Jo Smith\.ollmem\bin\ollmem-mcp.cmd" : "/Users/Jo Smith/.ollmem/bin/ollmem-mcp";
            var file = Path.Combine(home, "hooks.json");
            var exit = await new InstallHooksCommand(TextWriter.Null, home, home, windows: windows)
                .RunAsync(["--client", client, "--owner", "jo smith", "--command", launcher, "--settings", file]);
            Assert.Equal(0, exit);
            var json = await File.ReadAllTextAsync(file);

            // Act
            var launchers = SetupCommand.HookLaunchers(json).Distinct().ToList();
            var owners = SetupCommand.SessionStartCommands(json).Select(SetupCommand.HookOwnerOf).Distinct().ToList();

            // Assert
            Assert.Equal([launcher], launchers);
            Assert.Equal(["jo smith"], owners);
        }
    }

    [Fact]
    public async Task On_windows_copilot_also_gets_a_powershell_command()
    {
        // Arrange
        var file = Path.Combine(_root, "copilot.json");
        const string launcher = @"C:\Users\Jo Smith\.dotnet\tools\ollmem-mcp.exe";

        // Act
        await new InstallHooksCommand(TextWriter.Null, _root, _root, windows: true)
            .RunAsync(["--client", "copilot", "--owner", "jo", "--command", launcher, "--settings", file]);
        var hooks = JsonNode.Parse(await File.ReadAllTextAsync(file))!["hooks"]!;

        // Assert: bash and cmd read the double-quoted path; PowerShell needs & before it
        var start = hooks["sessionStart"]![0]!;
        Assert.Equal($"\"{launcher}\" hook session-start --client copilot --owner jo", start["bash"]!.GetValue<string>());
        Assert.Equal($"& '{launcher}' hook session-start --client copilot --owner 'jo'", start["powershell"]!.GetValue<string>());
        var pre = hooks["preToolUse"]![0]!;
        Assert.EndsWith(" || true", pre["bash"]!.GetValue<string>());
        Assert.EndsWith("; exit 0", pre["powershell"]!.GetValue<string>());
    }

    [Fact]
    public async Task Posix_hooks_get_no_powershell_command()
    {
        var file = Path.Combine(_root, "copilot.json");

        await new InstallHooksCommand(TextWriter.Null, _root, _root, windows: false)
            .RunAsync(["--client", "copilot", "--owner", "jo", "--command", "/opt/ollmem-mcp", "--settings", file]);

        Assert.DoesNotContain("powershell", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public void A_hook_file_that_isnt_json_has_no_launchers() =>
        Assert.Empty(SetupCommand.HookLaunchers("{ not json"));

    [Theory]
    [InlineData("'/a/ollmem-mcp' hook session-start --owner 'it'\\''s me'", "it's me")]
    [InlineData("\"C:\\x\\ollmem-mcp.exe\" hook session-start --client cursor --owner \"jo smith\"", "jo smith")]
    [InlineData("ollmem-mcp hook session-start --owner jo", "jo")]
    [InlineData("ollmem-mcp hook pre-tool-use --owner jo", null)]
    public void The_hook_owner_is_read_back_unquoted(string command, string? owner) =>
        Assert.Equal(owner, SetupCommand.HookOwnerOf(command));

    // ------------------------------------------------------------ update

    [Fact]
    public void An_update_keeps_an_old_build_whose_launcher_was_not_rewritten()
    {
        // Arrange: an install.sh source build with both components
        var prefix = Prefix("old");
        Directory.CreateDirectory(Path.Combine(prefix, "app", "api"));
        Directory.CreateDirectory(Path.Combine(prefix, "app", "mcp"));
        var ui = new SetupConsole(nonInteractive: true);

        // Act: the API tool could not be installed, so only the MCP launcher was rewritten
        SetupCommand.RemoveOldBuild(ui, prefix, apiRewritten: false, mcpRewritten: true);

        // Assert
        Assert.True(Directory.Exists(Path.Combine(prefix, "app", "api")));
        Assert.False(Directory.Exists(Path.Combine(prefix, "app", "mcp")));

        // Act: a later update rewrites the API launcher too
        SetupCommand.RemoveOldBuild(ui, prefix, apiRewritten: true, mcpRewritten: true);

        // Assert: nothing is left, so app/ goes
        Assert.False(Directory.Exists(Path.Combine(prefix, "app")));
    }

    [Fact]
    public void A_launcher_on_PATH_is_never_taken_for_the_tool_it_starts()
    {
        // Arrange: an installation whose launcher is linked into ~/.local/bin, ahead of the real tool
        var name = "ollmem-api" + (OperatingSystem.IsWindows() ? ".exe" : "");
        string Touch(params string[] parts)
        {
            var path = Path.Combine([_root, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
            return path;
        }

        Touch("inst", "ollmem.env");
        var launcher = Touch("inst", "bin", name);
        var tool = Touch("tools", name);
        var linked = Prefix("linked");
        Directory.CreateDirectory(linked);
        if (!OperatingSystem.IsWindows()) // links need a privilege there
            File.CreateSymbolicLink(Path.Combine(linked, name), launcher);
        var launchers = string.Join(Path.PathSeparator, linked, Path.GetDirectoryName(launcher));

        // Act + Assert
        Assert.Null(SetupPaths.ToolOnPath("ollmem-api", launchers));
        Assert.Equal(tool, SetupPaths.ToolOnPath("ollmem-api", launchers + Path.PathSeparator + Path.GetDirectoryName(tool)));
    }

    [Theory]
    [InlineData("0.0.0-local.20261218085112", true)]
    [InlineData("0.1.0", false)]
    [InlineData(null, false)]
    public void Only_the_installers_own_builds_count_as_checkout_builds(string? version, bool expected) =>
        Assert.Equal(expected, SetupCommand.IsCheckoutBuild(version));

    [Fact]
    public void Installations_is_an_option_of_its_own()
    {
        var (options, error) = SetupOptions.Parse(["--installations"]);

        Assert.Null(error);
        Assert.True(options!.Installations);
    }
}
