using System.Diagnostics;
using System.Text.RegularExpressions;
using OllMem.Core.Configuration;

namespace OllMem.Mcp.Setup;

/// <summary>
/// <c>ollmem-mcp setup --update</c>, run by update.sh once the tools are rebuilt:
/// brings an existing installation up to the installed tools without changing its
/// configuration. It can add a component the install skipped (<c>--add api</c>),
/// change the models (<c>--models</c>, rewriting only those lines of ollmem.env),
/// refreshes the agents' hooks, restarts a running API service and smoke-tests it.
/// </summary>
internal sealed partial class SetupCommand
{
    // Every line a model block may have written, in this or an older format.
    [GeneratedRegex("^(# Matching:|# Models:|# Embeddings: in-process|OLLMEM_OLLAMA(_[A-Z_]*)?=|OllMem__Ollama__|OLLMEM_ONNX_[A-Z_]*=|OllMem__Onnx__|OLLMEM_LLAMACPP_[A-Z_]*=|OllMem__LlamaCpp__)")]
    private static partial Regex ModelLine();

    // The owner word as InstallHooksCommand.Quote writes it, read from the decoded command.
    [GeneratedRegex(@"hook session-start( --client [a-z]+)? --owner ('(?:[^']|'\\'')*'|""[^""]*""|\S+)")]
    private static partial Regex HookOwner();

    private async Task<int> UpdateAsync()
    {
        var ui = _ui;
        var opt = _opt;
        if (opt.Add is not (null or "api" or "mcp" or "both"))
            throw ui.Die("--add must be api, mcp or both");

        var prefix = Path.GetFullPath(SetupPaths.ExpandTilde(opt.Prefix ?? ui.Ask("OllMem installation to update", SetupPaths.DefaultPrefix)));
        var envFile = Path.Combine(prefix, OllMemEnvFile.FileName);
        if (!File.Exists(envFile))
            throw ui.Die($"no OllMem installation found at {prefix} — run the installer first");

        // A component is installed when its launcher is (or, from an install.sh
        // that built from source, its build output).
        var bin = Path.Combine(prefix, "bin");
        bool Has(string name, string app) =>
            File.Exists(Path.Combine(bin, name)) || File.Exists(Path.Combine(bin, name + ".cmd")) || Directory.Exists(Path.Combine(prefix, "app", app));
        var haveApi = Has("ollmem-api", "api");
        var haveMcp = Has("ollmem-mcp", "mcp");
        if (!haveApi && !haveMcp)
            throw ui.Die($"{prefix} contains no installed components — run the installer first");

        ui.Line();
        ui.Line(ui.Emphasis("OllMem updater"));
        ui.Note($"installation: {prefix}");
        ui.Note($"installed:    {(haveApi ? "HTTP API " : "")}{(haveMcp ? "MCP server" : "")}");

        // ---- Components: offer the API when it's missing (it serves the /graph dashboard).
        var addApi = opt.Add is "api" or "both" && !haveApi;
        var addMcp = opt.Add is "mcp" or "both" && !haveMcp;
        if (addApi && !CanGetApiTool())
        {
            ExplainMissingApiTool();
            throw ui.Die("the HTTP API can't be added from here");
        }

        // Not the default: an installation without the API usually chose that.
        if (!haveApi && !addApi && !ui.NonInteractive && CanGetApiTool())
        {
            ui.Line();
            ui.Note("This installation has no HTTP API: a local web server with the browser dashboard");
            ui.Note("(/graph), the admin panel and REST for your own apps. AI tools don't need it.");
            addApi = ui.Confirm("Add the HTTP API?", false);
        }

        var env = ReadEnv(envFile);
        var apiPort = "";
        if (haveApi || addApi)
        {
            // An existing install keeps its configured port; adding the API asks for one.
            apiPort = PortFrom(env) ?? "";
            if (apiPort.Length == 0)
            {
                apiPort = opt.Port ?? ui.Ask("Port for the HTTP API", "5021");
                if (!int.TryParse(apiPort, out var p) || p < 1 || p > 65535 || !apiPort.All(char.IsAsciiDigit))
                    throw ui.Die($"not a port number: {apiPort}");
            }
        }

        // ---- Models: kept as they are unless you ask to change them.
        var models = new ModelSetup(ui, opt, env, prefix);
        var changeModels = opt.Models;
        if (!changeModels && !ui.NonInteractive)
        {
            var (prevEmbed, prevChat) = PreviousModels(env);
            ui.Line();
            ui.Note($"models now: search {ModelSetup.Label(prevEmbed)}, extraction {ModelSetup.Label(prevChat)}");
            changeModels = ui.Confirm("Change how OllMem understands memories (Ollama, in-process models, or simple)?", false);
        }

        if (changeModels)
        {
            if (ui.NonInteractive && opt.Matching is null && opt.Embeddings is null && opt.Chat is null)
                throw ui.Die("--models with --yes needs --matching ollama|local|simple (or --embeddings and --chat)");
            await models.ChooseAsync();
        }

        var buildApi = haveApi || addApi;
        var buildMcp = haveMcp || addMcp;
        var apiTool = "";
        if (buildApi)
        {
            apiTool = await EnsureApiToolAsync(ask: !addApi) ?? "";
            if (apiTool.Length == 0)
            {
                buildApi = false;
                addApi = false;
            }
        }

        // ---- Configuration: only ever EXTENDED, never rewritten. A newly added API
        // gets its listen address appended; everything else stays byte-for-byte.
        if (addApi && !File.ReadAllLines(envFile).Any(l => l.StartsWith("ASPNETCORE_URLS=", StringComparison.Ordinal)))
        {
            File.Copy(envFile, envFile + ".bak", overwrite: true);
            await File.AppendAllTextAsync(envFile,
                $"\n# HTTP API listen address (added by ollmem-mcp setup --update on {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ})\n" +
                $"ASPNETCORE_URLS='http://localhost:{apiPort}'\n");
            ui.Note($"added the API listen address to {envFile} (previous version in ollmem.env.bak)");
        }

        if (changeModels)
        {
            RewriteModelLines(envFile, models.EnvBlock());
            ui.Note($"model settings rewritten in {envFile} (previous version in ollmem.env.bak)");
            await models.FetchAsync(modelsCommand);
        }

        // ---- Launchers: regenerated, so they run the installed tools (an install
        // from source moves onto them here; its build output goes).
        Directory.CreateDirectory(bin);
        var self = SetupPaths.Self();
        var mcpLauncher = buildMcp ? WriteLauncher(bin, "ollmem-mcp", self.File, self.Args, envFile, "Starts the OllMem MCP server (stdio)") : "";
        var apiLauncher = buildApi ? WriteLauncher(bin, "ollmem-api", apiTool, [], envFile, "Starts the OllMem HTTP API") : "";
        RemoveOldBuild(ui, prefix, buildApi, buildMcp);

        // Mirror the PATH choice made at install time: if any launcher of this
        // installation is already linked into ~/.local/bin, keep the set complete.
        var localBin = Path.Combine(SetupPaths.Home, ".local", "bin");
        var linked = new[] { "ollmem-api", "ollmem-mcp" }.Any(n => LinksInto(Path.Combine(localBin, n), prefix));
        if (linked)
        {
            if (buildApi)
                Link(Path.Combine(localBin, "ollmem-api"), apiLauncher);
            if (buildMcp)
                Link(Path.Combine(localBin, "ollmem-mcp"), mcpLauncher);
        }

        // ---- Agent hooks: refresh installed ones, offer them to agents found without them.
        var hooksState = new List<string>();
        var defaultPrefix = Path.GetFullPath(prefix) == Path.GetFullPath(SetupPaths.DefaultPrefix);
        var hookCommand = OperatingSystem.IsWindows() && defaultPrefix && self.Args.Length == 0 ? self.File : mcpLauncher;
        if (buildMcp && !opt.NoHooks)
        {
            var owner = HooksOwner(envFile);
            var offeredNote = false;
            var inMemory = File.ReadAllLines(envFile).Any(l => l.StartsWith("# Persistence: in-memory", StringComparison.Ordinal));
            foreach (var client in HookClientNames.Where(HookWanted))
            {
                var label = HookLabel(client);
                if (HookInstalled(client) && !HookRunsInstallation(client, prefix))
                {
                    hooksState.Add($"{label}: left as they are (they run another OllMem installation)");
                }
                else if (HookInstalled(client))
                {
                    owner ??= opt.HooksOwner ?? Environment.UserName;
                    ui.Line();
                    ui.Info($"Refreshing the {label} hooks");
                    hooksState.Add(await InstallHooksAsync(client, owner, hookCommand, envFile, update: true)
                        ? $"{label}: up to date (owner: {owner})"
                        : $"{label}: FAILED");
                }
                else if (!inMemory && HookPresent(client))
                {
                    var want = opt.Hooks;
                    if (!want && !ui.NonInteractive)
                    {
                        if (!offeredNote)
                        {
                            ui.Line();
                            ui.Note("OllMem can hook into your coding agents: a memory briefing at session start,");
                            ui.Note("a guard that blocks repeating a recorded dead end, and memory extraction");
                            ui.Note("when a session ends. Each agent's hook file is backed up first.");
                            offeredNote = true;
                        }

                        want = ui.Confirm($"Install OllMem's hooks for {label} ({HookFile(client)})?");
                    }

                    if (want)
                    {
                        if (opt.HooksOwner is not null)
                            owner = opt.HooksOwner;
                        else
                            owner ??= AskOwner(Environment.UserName);
                        ui.Info($"Installing the {label} hooks");
                        hooksState.Add(await InstallHooksAsync(client, owner, hookCommand, envFile, update: true)
                            ? $"{label}: installed (owner: {owner})"
                            : $"{label}: FAILED");
                    }
                    else
                    {
                        hooksState.Add($"{label}: not installed — add with: ./update.sh --hooks --hooks-clients {client}, or ollmem-mcp install-hooks --client {client} --owner <owner>");
                    }
                }
            }
        }

        // ---- Restart a running API service so the update takes effect immediately.
        var apiRestarted = buildApi && await ServiceCommand.RestartIfRunningAsync(ui, prefix, apiLauncher, apiPort);
        if (buildApi && !apiRestarted && haveApi && await ServiceCommand.HealthyAsync(apiPort))
            ui.Warn($"an ollmem-api is running on port {apiPort} outside a service — restart it yourself to pick up the update");

        // Re-embed after the API restart, so nothing running keeps writing vectors
        // from the old search model while this runs.
        if (changeModels && ReadEnv(envFile).GetValueOrDefault("OLLMEM_MASTER_KEY_BASE64") is { Length: > 0 })
            await models.OfferReembedAsync(self.File, envFile);

        // ---- Smoke test
        string smokeApi = "skipped", smokeMcp = "skipped";
        if (ui.Confirm("Run a quick smoke test of the updated build?"))
        {
            ui.Line();
            ui.Info("Running smoke tests");
            if (buildApi)
            {
                // A restarted service already answers; otherwise boot the launcher briefly.
                var ok = apiRestarted
                    ? await ServiceCommand.WaitHealthyAsync(apiPort)
                    : await SmokeTestApiAsync(apiLauncher, apiPort, Path.Combine(prefix, "smoke-api.log"));
                smokeApi = ok ? "passed" : "FAILED";
                if (ok)
                    ui.Note($"HTTP API answers on http://localhost:{apiPort}/health ✓");
                else
                    ui.Warn($"the HTTP API did not answer on /health — see {Path.Combine(prefix, "smoke-api.log")}");
            }

            if (buildMcp)
            {
                var ok = await SmokeTestMcpAsync(mcpLauncher, Path.Combine(prefix, "smoke-mcp.log"));
                smokeMcp = ok ? "passed" : "FAILED";
                if (ok)
                    ui.Note("MCP server answers the initialize handshake ✓");
                else
                    ui.Warn($"the MCP server did not answer — see {Path.Combine(prefix, "smoke-mcp.log")}(.err)");
            }
        }

        // ---- Summary
        ui.Line();
        ui.Line(ui.Emphasis("OllMem is up to date."));
        ui.Line();
        ui.Line($"  Installation:  {prefix}");
        ui.Line($"  Tools:         ollmem-mcp {ToolVersion()}");
        ui.Line(buildApi && buildMcp ? $"  Smoke test:    API {smokeApi}, MCP {smokeMcp}"
            : buildApi ? $"  Smoke test:    API {smokeApi}"
            : $"  Smoke test:    MCP {smokeMcp}");
        if (changeModels)
        {
            foreach (var line in models.Summary())
                ui.Line(line);
            ui.Note("               restart open agent sessions (Claude Code, Cursor, …): their");
            ui.Note("               ollmem-mcp servers keep the old models until they start again");
        }

        if (hooksState.Count > 0)
        {
            ui.Line("  Agent hooks:");
            foreach (var h in hooksState)
                ui.Line($"    - {h}");
        }

        ui.Line();
        if (buildApi)
        {
            if (addApi)
                ui.Line("  New component:        HTTP API (added to this installation)");
            ui.Line(apiRestarted
                ? "  API service:          restarted — the update is live"
                : $"  Start the HTTP API:   {apiLauncher}");
            ui.Line($"  Graph dashboard:      http://localhost:{apiPort}/graph");
            ui.Note("                      open it in a browser to explore your memory graph");
        }

        SetupPaths.RecordInstallation(prefix);
        return 0;
    }

    /// <summary>
    /// An install.sh that built from source ran app/api and app/mcp. Each goes once its
    /// launcher runs the installed tool; one whose launcher wasn't rewritten (the API
    /// tool could not be installed) stays, or that launcher would point at nothing.
    /// </summary>
    internal static void RemoveOldBuild(SetupConsole ui, string prefix, bool apiRewritten, bool mcpRewritten)
    {
        var app = Path.Combine(prefix, "app");
        if (!Directory.Exists(app))
            return;

        foreach (var (component, rewritten) in new[] { ("api", apiRewritten), ("mcp", mcpRewritten) })
        {
            var dir = Path.Combine(app, component);
            if (!Directory.Exists(dir))
                continue;
            if (rewritten)
                Directory.Delete(dir, recursive: true);
            else
                ui.Note($"kept the old build of the {(component == "api" ? "HTTP API" : "MCP server")} ({dir}): its launcher still runs it");
        }

        if (!Directory.EnumerateFileSystemEntries(app).Any())
        {
            Directory.Delete(app);
            ui.Note("removed the old build output (app/) — the launchers run the installed tools now");
        }
    }

    private static Dictionary<string, string> ReadEnv(string envFile) =>
        OllMemEnvFile.Parse(File.ReadAllLines(envFile)).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value);

    internal static string? PortFrom(IReadOnlyDictionary<string, string> env) =>
        env.GetValueOrDefault("ASPNETCORE_URLS") is { } urls && Regex.Match(urls, @"^http://localhost:(\d+)$") is { Success: true } m
            ? m.Groups[1].Value
            : null;

    private static (string Embed, string Chat) PreviousModels(IReadOnlyDictionary<string, string> env)
    {
        var ollama = env.GetValueOrDefault("OLLMEM_OLLAMA") ?? "";
        var embed = env.ContainsKey("OLLMEM_ONNX_MODEL_DIR") ? "onnx" : ollama != "off" ? "ollama" : "simple";
        var chat = env.ContainsKey("OLLMEM_LLAMACPP_MODEL") ? "llamacpp" : ollama != "off" ? "ollama" : "none";
        return (embed, chat);
    }

    /// <summary>Replaces the model block of ollmem.env in place, keeping every other line (backed up to .bak).</summary>
    private static void RewriteModelLines(string envFile, IEnumerable<string> block)
    {
        File.Copy(envFile, envFile + ".bak", overwrite: true);
        var kept = new List<string>();
        foreach (var line in File.ReadAllLines(envFile).Where(l => !ModelLine().IsMatch(l)))
        {
            // Squeeze runs of blank lines (cat -s).
            if (line.Length == 0 && kept.Count > 0 && kept[^1].Length == 0)
                continue;
            kept.Add(line);
        }

        while (kept.Count > 0 && kept[^1].Length == 0)
            kept.RemoveAt(kept.Count - 1);
        kept.Add("");
        kept.AddRange(block);
        File.WriteAllText(envFile, string.Join("\n", kept) + "\n");
        SetupPaths.Restrict(envFile);
    }

    /// <summary>The owner the existing hooks run as: ollmem.env first, else an installed session-start hook's command line.</summary>
    private static string? HooksOwner(string envFile)
    {
        if (ReadEnv(envFile).GetValueOrDefault("OLLMEM_OWNER") is { Length: > 0 } owner)
            return owner;
        foreach (var client in HookClientNames)
        {
            if (!HookInstalled(client))
                continue;
            foreach (var command in SessionStartCommands(File.ReadAllText(HookFile(client))))
            {
                if (HookOwnerOf(command) is { } found)
                    return found;
            }
        }

        return null;
    }

    /// <summary>The --owner of a session-start hook command, unquoted; null when it has none.</summary>
    internal static string? HookOwnerOf(string command)
    {
        if (HookOwner().Match(command) is not { Success: true } m)
            return null;
        var word = m.Groups[2].Value;
        return word.Length >= 2 && word[0] == '\'' && word[^1] == '\'' ? word[1..^1].Replace("'\\''", "'")
            : word.Length >= 2 && word[0] == '"' && word[^1] == '"' ? word[1..^1]
            : word;
    }

    private static string ToolVersion() =>
        typeof(SetupCommand).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "";
}
