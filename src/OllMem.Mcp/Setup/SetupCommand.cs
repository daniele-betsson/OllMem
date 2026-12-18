using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OllMem.Core.Configuration;
using OllMem.Core.Hooks;

namespace OllMem.Mcp.Setup;

/// <summary>
/// <c>ollmem-mcp setup</c>: the installer, in-process and on every OS. It asks the
/// questions install.sh asks (each also a flag, <c>--yes</c> for none), writes
/// <c>ollmem.env</c>, downloads the in-process models, registers the MCP server
/// with the AI tools it finds, installs the agents' hooks, can start the HTTP API
/// at login and deploy it to Firebase — and <c>--uninstall</c> takes it all away.
/// </summary>
/// <remarks>
/// It needs no bash, jq or openssl: JSON is edited with System.Text.Json and the key
/// comes from <see cref="RandomNumberGenerator"/>. Re-running is safe: the existing
/// key is kept and every file it edits is backed up first.
/// </remarks>
internal sealed partial class SetupCommand(Func<string[], Task<int>> modelsCommand)
{
    private static readonly string[] HookClientNames = ["claude", "cursor", "copilot", "gemini"];

    private SetupConsole _ui = null!;
    private SetupOptions _opt = null!;

    public async Task<int> RunAsync(string[] args)
    {
        var (options, error) = SetupOptions.Parse(args);
        if (options is null)
        {
            await Console.Error.WriteLineAsync($"error: {error}");
            return 2;
        }

        if (options.Help)
        {
            Console.WriteLine(SetupOptions.Usage);
            return 0;
        }

        if (options.Installations)
        {
            // For the installers' --uninstall: the tools stay while an installation uses them.
            foreach (var prefix in SetupPaths.Installations())
                Console.WriteLine(prefix);
            return 0;
        }

        _opt = options;
        _ui = new SetupConsole(options.Yes);
        try
        {
            if (!options.Yes && Console.IsInputRedirected)
                throw _ui.Die("no interactive terminal available — run from a shell, or use --yes with flags");
            if (options.HooksClients is { } list)
            {
                foreach (var c in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!HookClientNames.Contains(c))
                        throw _ui.Die($"--hooks-clients: unknown agent '{c}' (use: claude,cursor,copilot,gemini)");
                }
            }

            return options.Uninstall ? await UninstallAsync() : options.Update ? await UpdateAsync() : await InstallAsync();
        }
        catch (SetupAbortedException)
        {
            return 1;
        }
    }

    // ===================================================================== install

    private async Task<int> InstallAsync()
    {
        var ui = _ui;
        var opt = _opt;
        if (opt.Yes)
        {
            if (opt.Mode is null)
                throw ui.Die("--yes needs --mode mcp|api|both");
            if (opt.Matching is null && (opt.Embeddings is null || opt.Chat is null))
                throw ui.Die("--yes needs --matching ollama|local|simple (or --embeddings and --chat)");
            if (opt.Persistence is null)
                throw ui.Die("--yes needs --persistence sqlite|git|firestore|memory");
        }

        ui.Line();
        ui.Line(ui.Emphasis("OllMem setup"));
        ui.Note("portable AI memory layer — https://github.com/jonathansant/ollmem");

        // ---- 1. How do you want to use OllMem?
        var mode = opt.Mode switch
        {
            "mcp" => 1,
            "api" => 2,
            "both" => 3,
            null => ui.Choose("How do you want to use OllMem?",
            [
                "MCP server only — plug OllMem into Claude Desktop, Claude Code, Copilot, Cursor, Gemini… (the HTTP API is not installed)",
                "HTTP API only   — a local web server: REST for your own apps, the /graph dashboard and the /admin panel",
                "Both            — the MCP server, and the HTTP API installed with it (about 1 GB more disk space)",
            ]),
            _ => throw ui.Die("--mode must be mcp, api or both"),
        };
        var installMcp = mode is 1 or 3;
        var installApi = mode is 2 or 3;

        var prefix = Path.GetFullPath(SetupPaths.ExpandTilde(opt.Prefix ?? ui.Ask("Install directory", SetupPaths.DefaultPrefix)));

        // Known before any more questions: a chosen API that can't be had would
        // otherwise only show at the end.
        if (installApi && !CanGetApiTool())
        {
            ExplainMissingApiTool();
            if (!installMcp || ui.NonInteractive || !ui.Confirm("Continue with the MCP server only?"))
                throw ui.Die("the HTTP API can't be installed from here");
            installApi = false;
        }

        // "MCP server only" on an installation that has the API: take it out, or keep it.
        var removeApi = false;
        if (!installApi && HasApi(prefix))
        {
            ui.Note("This installation has the HTTP API (its dashboard, admin panel and REST API).");
            removeApi = ui.Confirm("Remove the HTTP API from it? (your memories stay)");
            installApi = !removeApi;
        }

        Directory.CreateDirectory(prefix);
        var envFile = Path.Combine(prefix, OllMemEnvFile.FileName);

        // Re-run safety: an existing installation's master key must not be lost, or
        // already-stored memories become permanently unreadable.
        var existing = File.Exists(envFile)
            ? OllMemEnvFile.Parse(File.ReadAllLines(envFile)).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value)
            : new Dictionary<string, string>();
        var existingKey = existing.GetValueOrDefault("OLLMEM_MASTER_KEY_BASE64") is { Length: > 0 } k ? k : null;
        var existingOwner = existing.GetValueOrDefault("OLLMEM_OWNER") is { Length: > 0 } o ? o : null;
        if (File.Exists(envFile))
        {
            ui.Warn($"existing OllMem configuration found at {envFile}");
            ui.Note("it will be backed up to ollmem.env.bak; your answers below replace it.");
            if (existingKey is not null)
                ui.Note("its master encryption key was found and can be kept.");
        }

        var apiPort = "5021";
        var requireSignature = opt.RequireSignature;
        if (installApi)
        {
            apiPort = opt.Port ?? ui.Ask("Port for the HTTP API", PortFrom(existing) ?? "5021");
            if (!int.TryParse(apiPort, out var p) || p < 1 || p > 65535 || !apiPort.All(char.IsAsciiDigit))
                throw ui.Die($"not a port number: {apiPort}");
            if (!requireSignature && ui.Confirm("Require Ed25519-signed API requests (advanced — off means the API trusts local callers)?", false))
                requireSignature = true;
        }

        // ---- 2. How should memories be understood?
        var models = new ModelSetup(ui, opt, existing, prefix);
        await models.ChooseAsync();

        // ---- 3. Where should memories live?
        var persistence = opt.Persistence switch
        {
            "sqlite" => 1,
            "git" => 2,
            "firestore" => 3,
            "memory" or "in-memory" or "none" => 4,
            null => ui.Choose("Where should memories live?",
            [
                "SQLite    — one database file on this machine, survives restarts (recommended)",
                "Git       — a git repo synced across all your machines (one shared memory)",
                "Firestore — Google Cloud database, shared by every machine and cloud agent",
                "In-memory — nothing survives a restart (demos and try-outs)",
            ]),
            _ => throw ui.Die("--persistence must be sqlite, git, firestore or memory"),
        };

        string sqlitePath = "", gitPath = "", gitRemote = "", gitBranch = "main", gitSync = "60";
        string firestoreProject = "", firestoreDatabase = "(default)", firestoreCredentials = "";
        var persistent = true;
        switch (persistence)
        {
            case 1:
                sqlitePath = SetupPaths.ExpandTilde(opt.SqlitePath ?? ui.Ask("SQLite database file", Path.Combine(prefix, "data", "ollmem.db")));
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(sqlitePath))!);
                break;
            case 2:
                gitPath = SetupPaths.ExpandTilde(opt.GitPath ?? ui.Ask("Local folder for the memory repo", Path.Combine(prefix, "memory")));
                gitRemote = opt.GitRemote ?? "";
                if (gitRemote.Length == 0 && !ui.NonInteractive)
                {
                    ui.Note("Give a remote (private!) repo URL to share memory across machines,");
                    ui.Note("or leave empty for local-only versioned memory.");
                    gitRemote = ui.Ask("Remote URL (e.g. git@github.com:you/ollmem-memory.git)");
                }

                gitBranch = opt.GitBranch ?? ui.Ask("Branch", "main");
                gitSync = opt.GitSync ?? ui.Ask("Sync interval in seconds (0 = only at startup/shutdown)", "60");
                if (gitRemote.Length > 0 && !ui.NonInteractive)
                {
                    if (gitRemote.StartsWith("https://", StringComparison.Ordinal))
                    {
                        ui.Line();
                        ui.Note("HTTPS remotes need credentials. SSH remotes (git@...) use your");
                        ui.Note("existing SSH keys and need nothing extra.");
                        if (ui.Confirm("Embed a personal access token (API key) in the remote URL?", false))
                        {
                            var user = ui.Ask("Git username", "git");
                            var token = ui.AskSecret("Personal access token (input hidden)");
                            if (token.Length == 0)
                                throw ui.Die("empty token");
                            gitRemote = $"https://{user}:{token}@{gitRemote["https://".Length..]}";
                            ui.Warn($"the token will be stored in {envFile} (permissions 600)");
                        }
                        else
                        {
                            ui.Note("OK — make sure a git credential helper (or SSH) can reach the remote.");
                        }
                    }
                    else
                    {
                        ui.Note("SSH remote — your existing SSH keys will be used, nothing to configure.");
                    }
                }

                break;
            case 3:
                firestoreProject = opt.FirestoreProject ?? "";
                if (firestoreProject.Length == 0 && !ui.NonInteractive)
                {
                    ui.Note("Firestore is Google's managed cloud database (generous free tier).");
                    ui.Note("You need a Google Cloud / Firebase project with Firestore enabled:");
                    ui.Note("  https://console.firebase.google.com → create project → Firestore Database");
                    firestoreProject = ui.Ask("Google Cloud / Firebase project id");
                }

                if (firestoreProject.Length == 0)
                    throw ui.Die("Firestore persistence needs a project id (--firestore-project)");
                firestoreDatabase = opt.FirestoreDatabase ?? ui.Ask("Firestore database id", "(default)");
                firestoreCredentials = opt.FirestoreCredentials ?? "";
                if (firestoreCredentials.Length == 0 && !ui.NonInteractive)
                {
                    ui.Note("Leave empty to use Application Default Credentials");
                    ui.Note("(gcloud auth application-default login), or give a service-account JSON.");
                    firestoreCredentials = ui.Ask("Service-account credentials file (optional)");
                }

                if (firestoreCredentials.Length > 0)
                    firestoreCredentials = SetupPaths.ExpandTilde(firestoreCredentials);
                break;
            default:
                persistent = false;
                break;
        }

        // ---- Optional cloud deployment (Firebase Hosting + Cloud Run)
        // Only meaningful with the HTTP API and Firestore persistence: the deployed
        // API and the local install then share the same cloud memory.
        var deployFirebase = false;
        string firebaseProject = "", cloudRegion = "us-central1";
        if (opt.DeployFirebase)
        {
            if (!installApi)
                throw ui.Die("--deploy-firebase needs the HTTP API (--mode api or both)");
            if (persistence != 3)
                throw ui.Die("--deploy-firebase needs --persistence firestore (cloud instances have no local disk to keep SQLite/git memory on)");
            deployFirebase = true;
        }
        else if (installApi && persistence == 3 && !ui.NonInteractive)
        {
            ui.Line();
            ui.Note("With Firestore persistence the HTTP API can also run in the cloud:");
            ui.Note("Cloud Run hosts the API, Firebase Hosting gives it a stable https URL,");
            ui.Note("and every machine or cloud agent talks to the same memory.");
            deployFirebase = ui.Confirm("Deploy the OllMem API to Firebase (Cloud Run + Hosting) after the local install?", false);
        }

        var deploySource = "";
        if (deployFirebase)
        {
            firebaseProject = opt.FirebaseProject ?? firestoreProject;
            if (opt.CloudRegion is not null)
                cloudRegion = opt.CloudRegion;
            else if (!ui.NonInteractive)
                cloudRegion = ui.Ask("Cloud Run region", "us-central1");

            // Cloud Build builds the repository's Dockerfile, so it needs the source.
            deploySource = Path.GetFullPath(SetupPaths.ExpandTilde(opt.Source ?? Environment.CurrentDirectory));
            if (!File.Exists(Path.Combine(deploySource, "OllMem.slnx")) || !File.Exists(Path.Combine(deploySource, "Dockerfile")))
                throw ui.Die($"--deploy-firebase builds OllMem from source: run setup in an OllMem checkout, or pass --source <checkout> ({deploySource} isn't one)");
        }

        // ---- Master encryption key: every memory is encrypted at rest.
        var masterKey = "";
        var newKey = false;
        if (persistent)
        {
            if (opt.MasterKey is not null)
            {
                masterKey = opt.MasterKey;
            }
            else if (ui.NonInteractive)
            {
                if (existingKey is not null)
                {
                    masterKey = existingKey;
                    ui.Note("reusing the master key from the existing installation");
                }
                else
                {
                    masterKey = RandomKey();
                    newKey = true;
                }
            }
            else if (existingKey is not null)
            {
                var choice = ui.Choose("Master encryption key (all memories are encrypted with it)",
                [
                    "Keep the key from the existing installation (recommended — stored memories stay readable)",
                    "Generate a new key (existing encrypted memories become UNREADABLE)",
                    "I already have one — I'll paste it",
                ]);
                switch (choice)
                {
                    case 1:
                        masterKey = existingKey;
                        break;
                    case 2:
                        if (!ui.Confirm("Really generate a new key? Memories stored so far can never be decrypted again", false))
                            throw ui.Die("aborted — re-run and keep the existing key");
                        masterKey = RandomKey();
                        newKey = true;
                        break;
                    default:
                        while (masterKey.Length == 0)
                            masterKey = ui.AskSecret("Paste your base64 master key (input hidden)").Trim();
                        break;
                }
            }
            else
            {
                var choice = ui.Choose("Master encryption key (all memories are encrypted with it)",
                [
                    "Generate a new key for me (first install on any machine)",
                    "I already have one — I'll paste it (e.g. this git memory is shared with another machine)",
                ]);
                if (choice == 1)
                {
                    masterKey = RandomKey();
                    newKey = true;
                }
                else
                {
                    while (masterKey.Length == 0)
                        masterKey = ui.AskSecret("Paste your base64 master key (input hidden)").Trim();
                }
            }
        }

        // ---- 4. Dependencies
        ui.Line();
        ui.Info("Checking dependencies");

        if (persistence == 2)
        {
            if (!SetupConsole.OnPath("git"))
                throw ui.Die("git-synced persistence needs git — install it with your package manager and re-run");
            // Validate the remote now, so a bad URL or token fails here and not at
            // first sync. An empty (brand-new) repo also passes this check.
            if (gitRemote.Length > 0)
            {
                var (code, _) = await SetupConsole.RunAsync("git", ["ls-remote", gitRemote, "HEAD"], timeoutSeconds: 60,
                    environment: new Dictionary<string, string>
                    {
                        ["GIT_TERMINAL_PROMPT"] = "0",
                        ["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes",
                    });
                if (code == 0)
                {
                    ui.Note("git remote is reachable");
                }
                else
                {
                    ui.Warn($"cannot reach {gitRemote} (bad URL, missing credentials, or the repo doesn't exist yet)");
                    if (ui.NonInteractive)
                        ui.Warn("continuing anyway — the first sync will fail until this is fixed");
                    else if (!ui.Confirm("Continue anyway?", false))
                        throw ui.Die("aborted — fix the remote and re-run");
                }
            }
        }

        // Google Cloud credentials — needed by Firestore persistence and deployment.
        if (persistence == 3)
        {
            if (firestoreCredentials.Length > 0)
            {
                if (!File.Exists(firestoreCredentials))
                    throw ui.Die($"credentials file not found: {firestoreCredentials}");
                ui.Note($"Firestore will authenticate with {firestoreCredentials}");
            }
            else if (Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS") is { Length: > 0 })
            {
                ui.Note("Firestore will authenticate with $GOOGLE_APPLICATION_CREDENTIALS");
            }
            else if (File.Exists(GcloudAdcPath()))
            {
                ui.Note("Firestore will authenticate with your gcloud Application Default Credentials");
            }
            else
            {
                ui.Warn("no Google Cloud credentials found — OllMem will fail to reach Firestore");
                ui.Note("fix it with: gcloud auth application-default login");
                ui.Note("or re-run with --firestore-credentials <service-account.json>");
                if (!ui.NonInteractive && !ui.Confirm("Continue anyway?"))
                    throw ui.Die("aborted — set up credentials and re-run");
            }
        }

        if (deployFirebase)
        {
            if (!SetupConsole.OnPath("gcloud"))
                throw ui.Die("deploying to Firebase needs the gcloud CLI — https://cloud.google.com/sdk/docs/install");
            if (!SetupConsole.OnPath("firebase"))
                ui.Warn("firebase CLI not found (npm i -g firebase-tools) — you'll get the Cloud Run URL, but the Firebase Hosting step will be skipped");
        }

        // Ollama — only when a model runs on it. Never auto-installed under --yes.
        if (models.UseOllama)
            await CheckOllamaAsync(models);

        // The HTTP API is its own tool (OllMem.Api).
        var apiTool = "";
        if (installApi)
        {
            apiTool = await EnsureApiToolAsync(ask: false) ?? "";
            if (apiTool.Length == 0)
                installApi = false;
        }
        else if (removeApi)
        {
            await RemoveApiAsync(prefix, PortFrom(existing));
        }

        // ---- 6. Write configuration
        if (File.Exists(envFile))
        {
            File.Copy(envFile, envFile + ".bak", overwrite: true);
            ui.Note("previous configuration backed up to ollmem.env.bak");
        }

        ui.Info($"Writing configuration to {envFile}");
        var lines = new List<string>
        {
            $"# OllMem configuration — generated by ollmem-mcp setup on {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}",
            "# Read by ollmem-mcp and ollmem-api when they start (and by the launchers in bin/).",
            "",
        };
        if (persistent)
        {
            lines.Add("# Master encryption key. LOSE THE KEY = LOSE THE MEMORIES. Back it up!");
            lines.Add($"OLLMEM_MASTER_KEY_BASE64='{masterKey}'");
            lines.Add($"OllMem__MasterKeyBase64='{masterKey}'");
            lines.Add("");
        }

        switch (persistence)
        {
            case 1:
                lines.Add("# Persistence: SQLite");
                lines.Add($"OLLMEM_SQLITE_PATH='{sqlitePath}'");
                lines.Add($"OllMem__Sqlite__Path='{sqlitePath}'");
                break;
            case 2:
                lines.Add("# Persistence: git-synced repo");
                lines.Add($"OLLMEM_GIT_PATH='{gitPath}'");
                lines.Add($"OllMem__Git__Path='{gitPath}'");
                if (gitRemote.Length > 0)
                {
                    lines.Add($"OLLMEM_GIT_REMOTE='{gitRemote}'");
                    lines.Add($"OllMem__Git__RemoteUrl='{gitRemote}'");
                }

                lines.Add($"OLLMEM_GIT_BRANCH='{gitBranch}'");
                lines.Add($"OllMem__Git__Branch='{gitBranch}'");
                lines.Add($"OLLMEM_GIT_SYNC_SECONDS='{gitSync}'");
                lines.Add($"OllMem__Git__SyncIntervalSeconds='{gitSync}'");
                break;
            case 3:
                lines.Add("# Persistence: Google Cloud Firestore");
                lines.Add($"OLLMEM_FIRESTORE_PROJECT='{firestoreProject}'");
                lines.Add($"OllMem__Firestore__ProjectId='{firestoreProject}'");
                lines.Add($"OLLMEM_FIRESTORE_DATABASE='{firestoreDatabase}'");
                lines.Add($"OllMem__Firestore__DatabaseId='{firestoreDatabase}'");
                if (firestoreCredentials.Length > 0)
                {
                    lines.Add($"OLLMEM_FIRESTORE_CREDENTIALS='{firestoreCredentials}'");
                    lines.Add($"OllMem__Firestore__CredentialsPath='{firestoreCredentials}'");
                }

                break;
            default:
                lines.Add("# Persistence: in-memory (nothing survives a restart)");
                break;
        }

        lines.Add("");
        lines.AddRange(models.EnvBlock());
        if (installApi)
        {
            lines.Add("");
            lines.Add("# HTTP API listen address");
            lines.Add($"ASPNETCORE_URLS='http://localhost:{apiPort}'");
            if (requireSignature)
            {
                lines.Add("");
                lines.Add("# API security: every /v1/* request must be Ed25519-signed.");
                lines.Add("# Mint a keypair with: POST /v1/keypair — see docs/user-guide/configuration.md");
                lines.Add("OllMem__RequireSignature='true'");
            }
        }

        await File.WriteAllTextAsync(envFile, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        SetupPaths.Restrict(envFile);

        // The in-process models, and memories already stored under another search model.
        await models.FetchAsync(modelsCommand);
        var self = SetupPaths.Self();
        if (persistent)
            await models.OfferReembedAsync(self.File, envFile);

        // ---- 7. Launchers: start the tools with this installation's ollmem.env.
        var bin = Directory.CreateDirectory(Path.Combine(prefix, "bin")).FullName;
        var defaultPrefix = Path.GetFullPath(prefix) == Path.GetFullPath(SetupPaths.DefaultPrefix);
        var mcpLauncher = installMcp ? WriteLauncher(bin, "ollmem-mcp", self.File, self.Args, envFile, "Starts the OllMem MCP server (stdio)") : "";
        var apiLauncher = installApi ? WriteLauncher(bin, "ollmem-api", apiTool, [], envFile, "Starts the OllMem HTTP API") : "";

        // MCP clients start the server directly. On Windows a .cmd launcher can't be
        // a client's command, so the tool runs itself, told where ollmem.env is.
        var mcpCommand = OperatingSystem.IsWindows() && self.Args.Length == 0 ? self.File : mcpLauncher;
        IReadOnlyDictionary<string, string>? mcpEnv = mcpCommand == self.File && !defaultPrefix
            ? new Dictionary<string, string> { ["OLLMEM_ENV_FILE"] = envFile }
            : null;

        // ---- 8. Smoke test — prove what was just installed actually runs.
        string smokeApi = "skipped", smokeMcp = "skipped";
        if (ui.Confirm("Run a quick smoke test of what was just installed?"))
        {
            ui.Line();
            ui.Info("Running smoke tests");
            if (installApi)
            {
                if (await SmokeTestApiAsync(apiLauncher, apiPort, Path.Combine(prefix, "smoke-api.log")))
                {
                    smokeApi = "passed";
                    ui.Note($"HTTP API answers on http://localhost:{apiPort}/health ✓");
                }
                else
                {
                    smokeApi = "FAILED";
                    ui.Warn($"the HTTP API did not answer on /health — see {Path.Combine(prefix, "smoke-api.log")}");
                }
            }

            if (installMcp)
            {
                if (await SmokeTestMcpAsync(mcpLauncher, Path.Combine(prefix, "smoke-mcp.log")))
                {
                    smokeMcp = "passed";
                    ui.Note("MCP server answers the initialize handshake ✓");
                }
                else
                {
                    smokeMcp = "FAILED";
                    ui.Warn($"the MCP server did not answer — see {Path.Combine(prefix, "smoke-mcp.log")}(.err)");
                }
            }
        }

        // ---- 9. PATH integration (the tools are on PATH already; the links run this installation's launchers)
        var linkedPath = false;
        if (!OperatingSystem.IsWindows() && ui.Confirm("Symlink the launchers into ~/.local/bin (so 'ollmem-api' / 'ollmem-mcp' just work)?"))
        {
            var localBin = Directory.CreateDirectory(Path.Combine(SetupPaths.Home, ".local", "bin")).FullName;
            if (installApi)
                Link(Path.Combine(localBin, "ollmem-api"), apiLauncher);
            if (installMcp)
                Link(Path.Combine(localBin, "ollmem-mcp"), mcpLauncher);
            linkedPath = true;
            if (!(Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Contains(localBin))
                ui.Note("~/.local/bin is not on your PATH — add: export PATH=\"$HOME/.local/bin:$PATH\"");
        }

        // ---- 10. Start on login (service) — HTTP API only
        var serviceState = "not installed";
        if (installApi && (opt.Service || (!ui.NonInteractive && ui.Confirm("Start the HTTP API automatically at login (background service)?", false))))
            serviceState = (await new ApiService(ui).InstallAsync(prefix, apiLauncher)).Summary;

        // ---- 11. Deploy to Firebase (Cloud Run + Firebase Hosting) — optional
        var deploy = new FirebaseDeploy(ui);
        if (deployFirebase)
        {
            ui.Line();
            await deploy.RunAsync(prefix, deploySource, firebaseProject, cloudRegion, firestoreProject, firestoreDatabase, masterKey);
        }

        // ---- 12. Register the MCP server with your AI tools
        var clients = new McpClients(ui);
        var hooksState = new List<string>();
        var snippet = Path.Combine(prefix, "mcp-config.json");
        if (installMcp)
        {
            await McpClients.WriteSnippetAsync(snippet, mcpCommand, mcpEnv);
            ui.Line();
            ui.Info("Registering the MCP server with your AI tools (detected ones only)");
            await clients.RegisterAsync(mcpCommand, snippet, mcpEnv);

            // Agent hooks: briefing at session start, dead-end guard before shell and
            // file-writing tool calls, memory extraction at session end. Hooks run
            // through a shell, so on Windows a custom install's .cmd launcher works.
            var hookCommand = OperatingSystem.IsWindows() && defaultPrefix && self.Args.Length == 0 ? self.File : mcpLauncher;
            var targets = HookClientNames.Where(c => HookWanted(c) && HookPresent(c)).ToList();
            if (targets.Count > 0)
            {
                if (opt.NoHooks)
                {
                    hooksState.Add("skipped (--no-hooks)");
                }
                else if (persistence == 4)
                {
                    hooksState.Add("skipped — in-memory persistence keeps nothing between hook runs");
                }
                else
                {
                    ui.Line();
                    ui.Info("Agent hooks: a memory briefing at session start, a guard that blocks repeating");
                    ui.Note("a recorded dead end, and memory extraction when a session ends.");
                    var owner = opt.HooksOwner;
                    foreach (var client in targets)
                    {
                        if (ui.Confirm($"Install OllMem's hooks for {HookLabel(client)} ({HookFile(client)})?"))
                        {
                            owner ??= AskOwner(existingOwner ?? Environment.GetEnvironmentVariable("OLLMEM_OWNER") ?? Environment.UserName);
                            if (await InstallHooksAsync(client, owner, hookCommand, envFile))
                                hooksState.Add($"{HookLabel(client)}: installed (owner: {owner})");
                            else
                                hooksState.Add($"{HookLabel(client)}: FAILED — run: ollmem-mcp install-hooks --client {client} --owner {owner}");
                        }
                        else
                        {
                            hooksState.Add($"{HookLabel(client)}: not installed — add later with: ollmem-mcp install-hooks --client {client} --owner <owner>");
                        }
                    }
                }
            }
        }

        // ---- 13. Summary
        ui.Line();
        ui.Line(ui.Emphasis("OllMem is installed."));
        ui.Line();
        ui.Line($"  Install dir:   {prefix}");
        ui.Line($"  Configuration: {envFile}");
        ui.Line(persistence switch
        {
            1 => $"  Persistence:   SQLite -> {sqlitePath}",
            2 => $"  Persistence:   git -> {gitPath}{(gitRemote.Length > 0 ? "  (remote: yes)" : "")}",
            3 => $"  Persistence:   Firestore -> project {firestoreProject} (database: {firestoreDatabase})",
            _ => "  Persistence:   in-memory (nothing survives a restart)",
        });
        foreach (var line in models.Summary())
            ui.Line(line);
        ui.Line(installApi && installMcp ? $"  Smoke test:    API {smokeApi}, MCP {smokeMcp}"
            : installApi ? $"  Smoke test:    API {smokeApi}"
            : $"  Smoke test:    MCP {smokeMcp}");
        ui.Line();

        if (installApi)
        {
            ui.Line(linkedPath
                ? $"  Start the HTTP API:   ollmem-api    (also: {apiLauncher})"
                : $"  Start the HTTP API:   {apiLauncher}");
            ui.Line($"                        -> http://localhost:{apiPort}  (try GET /health; dashboard at /graph)");
            ui.Line($"  Service:              {serviceState}");
            if (requireSignature)
                ui.Line("  Signing:              required — mint a keypair with POST /v1/keypair");
        }

        if (deployFirebase)
        {
            ui.Line($"  Cloud deployment:     {deploy.State}");
            if (deploy.HostingUrl.Length > 0)
                ui.Line($"                        -> {deploy.HostingUrl}  (use from everywhere)");
            if (deploy.CloudRunUrl.Length > 0)
                ui.Line($"                        -> {deploy.CloudRunUrl}  (direct Cloud Run URL)");
            if (deploy.State != "FAILED")
            {
                ui.Line("  Cloud signing:        the cloud API only accepts Ed25519-signed requests.");
                ui.Line("                        Mint a keypair on your LOCAL API (POST /v1/keypair) and");
                ui.Line("                        sign requests with it — see docs/user-guide/configuration.md");
            }
        }

        if (installMcp)
        {
            ui.Line($"  MCP server command:   {mcpCommand}");
            ui.Line($"  MCP client snippet:   {snippet}");
            if (clients.Registered.Count > 0)
            {
                ui.Line("  Registered with:");
                foreach (var r in clients.Registered)
                    ui.Line($"  - {r}");
            }

            if (hooksState.Count > 0)
            {
                ui.Line("  Agent hooks:");
                foreach (var h in hooksState)
                    ui.Line($"    - {h}");
            }

            if (clients.ManualHints.Count > 0)
            {
                ui.Line("  Not detected here — register manually if you use them:");
                foreach (var h in clients.ManualHints)
                    ui.Line($"  - {h}");
            }
        }

        ui.Line();
        if (newKey)
        {
            ui.Warn($"a new master encryption key was generated and stored in {envFile}.");
            ui.Line($"  {ui.Emphasis("Back it up somewhere safe — lose the key and the memories are gone.")}");
            if ((persistence == 2 && gitRemote.Length > 0) || persistence == 3)
            {
                ui.Line($"  Sharing memory across machines? Use the {ui.Emphasis("same key")} on every machine");
                ui.Line("  (choose 'I already have one' when installing there).");
            }

            ui.Line();
        }

        SetupPaths.RecordInstallation(prefix);
        ui.Note("uninstall any time with: ollmem-mcp setup --uninstall");
        ui.Note("docs: docs/user-guide/getting-started.md · docs/user-guide/configuration.md");
        return 0;
    }

    // =================================================================== uninstall

    private async Task<int> UninstallAsync()
    {
        var ui = _ui;
        var prefix = Path.GetFullPath(SetupPaths.ExpandTilde(_opt.Prefix ?? ui.Ask("OllMem install directory to remove", SetupPaths.DefaultPrefix)));
        if (!File.Exists(Path.Combine(prefix, OllMemEnvFile.FileName)) && !Directory.Exists(Path.Combine(prefix, "bin")) && !Directory.Exists(Path.Combine(prefix, "app")))
            throw ui.Die($"no OllMem installation found at {prefix}");

        ui.Line();
        ui.Line(ui.Emphasis($"Uninstalling OllMem from {prefix}"));
        ui.Note("removes: launchers, ~/.local/bin symlinks, services,");
        ui.Note("and the 'ollmem' entry from MCP client configs.");
        if (!_opt.Purge)
            ui.Note("keeps:   ollmem.env (master key!) and stored memories — use --purge to delete those too.");
        if (!ui.Confirm("Proceed?"))
            throw ui.Die("aborted");

        // Everything below that lives outside the prefix (the login service, MCP
        // client entries, agent hooks, ~/.local/bin links) is removed only when it
        // runs this installation: another installation on this machine keeps its own.
        var env = File.Exists(Path.Combine(prefix, OllMemEnvFile.FileName)) ? ReadEnv(Path.Combine(prefix, OllMemEnvFile.FileName)) : [];
        await new ApiService(ui).RemoveAsync(prefix, ServiceCommand.ApiLauncher(prefix), PortFrom(env));

        foreach (var name in new[] { "ollmem-api", "ollmem-mcp" })
        {
            var link = Path.Combine(SetupPaths.Home, ".local", "bin", name);
            if (LinksInto(link, prefix))
                File.Delete(link);
        }

        await new McpClients(ui).UnregisterAsync(prefix);

        foreach (var client in HookClientNames)
        {
            if (!HookInstalled(client))
                continue;
            if (!HookRunsInstallation(client, prefix))
            {
                ui.Note($"the {HookLabel(client)} hooks run another OllMem installation — left as they are");
                continue;
            }

            var code = await new InstallHooksCommand(new IndentedWriter(Console.Out), SetupPaths.Home, Environment.CurrentDirectory)
                .RunAsync(["--client", client, "--remove"]);
            if (code != 0)
                ui.Warn($"could not remove the OllMem hooks — delete them from {HookFile(client)} by hand");
        }

        // The installation itself.
        foreach (var dir in new[] { "app", "bin", "logs", "deploy" })
        {
            if (Directory.Exists(Path.Combine(prefix, dir)))
                Directory.Delete(Path.Combine(prefix, dir), recursive: true);
        }

        File.Delete(Path.Combine(prefix, "mcp-config.json"));
        foreach (var smoke in Directory.EnumerateFiles(prefix, "smoke-*.log*"))
            File.Delete(smoke);

        if (_opt.Purge || ui.Confirm("Also delete stored memories, ollmem.env and the MASTER KEY (irreversible)?", false))
        {
            Directory.Delete(prefix, recursive: true);
            ui.Info("OllMem removed completely, including all memories.");
        }
        else
        {
            ui.Info("OllMem removed.");
            ui.Note($"kept: {Path.Combine(prefix, OllMemEnvFile.FileName)} (contains the master key) and any data in {prefix}");
            ui.Note("re-running setup will pick the key up again; --uninstall --purge deletes everything.");
        }

        SetupPaths.ForgetInstallation(prefix);
        if (SetupPaths.Installations() is { Count: > 0 } others)
        {
            ui.Note($"the OllMem tools stay: {string.Join(", ", others)} still uses them");
        }
        else
        {
            ui.Note("the tools themselves: dotnet tool uninstall -g OllMem.Mcp (and OllMem.Api)");
        }

        return 0;
    }

    /// <summary>Whether <paramref name="link"/> is a symlink into <paramref name="prefix"/> (a relative target counts from the link's folder).</summary>
    private static bool LinksInto(string link, string prefix) =>
        new FileInfo(link).LinkTarget is { } target
        && SetupPaths.IsUnder(Path.GetFullPath(target, Path.GetDirectoryName(link)!), prefix);

    // ===================================================================== helpers

    private static string RandomKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static string GcloudAdcPath() =>
        Path.Combine(Environment.GetEnvironmentVariable("CLOUDSDK_CONFIG") is { Length: > 0 } c ? c
            : OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "gcloud")
            : Path.Combine(SetupPaths.Home, ".config", "gcloud"), "application_default_credentials.json");

    private async Task CheckOllamaAsync(ModelSetup models)
    {
        var ui = _ui;
        var endpoint = models.OllamaEndpoint;
        var local = endpoint.StartsWith("http://localhost", StringComparison.Ordinal) || endpoint.StartsWith("http://127.0.0.1", StringComparison.Ordinal);
        if (await ModelSetup.OllamaReachableAsync(endpoint))
        {
            ui.Note($"Ollama server reachable at {endpoint}");
        }
        else if (SetupConsole.OnPath("ollama"))
        {
            ui.Note("Ollama is installed but not running — start it with: ollama serve");
        }
        else if (ui.NonInteractive)
        {
            ui.Warn($"no Ollama server at {endpoint} — install it from https://ollama.com/download");
            ui.Warn("OllMem falls back to its built-in matching whenever Ollama is unreachable.");
        }
        else
        {
            ui.Warn($"no Ollama server at {endpoint} and no 'ollama' command found");
            if (local)
            {
                if (OperatingSystem.IsLinux() && ui.Confirm("Install Ollama now (runs the official installer from ollama.com)?"))
                {
                    await SetupConsole.RunAsync("sh", ["-c", "curl -fsSL https://ollama.com/install.sh | sh"], capture: false, inheritInput: true);
                }
                else if (OperatingSystem.IsMacOS() && SetupConsole.OnPath("brew") && ui.Confirm("Install Ollama now with Homebrew?"))
                {
                    await SetupConsole.RunAsync("brew", ["install", "ollama"], capture: false, inheritInput: true);
                }
                else if (OperatingSystem.IsWindows() && SetupConsole.OnPath("winget") && ui.Confirm("Install Ollama now with winget?"))
                {
                    await SetupConsole.RunAsync("winget", ["install", "--id", "Ollama.Ollama", "-e"], capture: false, inheritInput: true);
                }
                else
                {
                    ui.Note("install it from https://ollama.com/download and re-run, or continue:");
                    ui.Note("OllMem falls back to its built-in matching whenever Ollama is unreachable.");
                    if (!ui.Confirm("Continue without installing Ollama?"))
                        throw ui.Die("aborted");
                }
            }
            else
            {
                ui.Note("remote endpoint — make sure it is running before you start OllMem.");
            }
        }

        // Pull the models so first start doesn't stall (interactive only).
        if (!ui.NonInteractive && local && SetupConsole.OnPath("ollama"))
        {
            var pulls = new List<string>();
            if (models.EmbedBackend == "ollama")
                pulls.Add(models.EmbedModel);
            if (models.ChatBackend == "ollama")
                pulls.Add(models.ChatModel);
            if (pulls.Count > 0 && ui.Confirm($"Download the Ollama models now ({string.Join(' ', pulls)})?"))
            {
                if (!await ModelSetup.OllamaReachableAsync(endpoint))
                {
                    ui.Note("starting ollama in the background...");
                    Process.Start(new ProcessStartInfo(SetupConsole.Resolve("ollama")!, "serve")
                    {
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    });
                    await Task.Delay(3000);
                }

                foreach (var model in pulls)
                {
                    if ((await SetupConsole.RunAsync("ollama", ["pull", model], capture: false)).Code != 0)
                        ui.Warn($"could not pull {model} — run 'ollama pull {model}' later");
                }
            }
        }
    }

    /// <summary>
    /// The HTTP API ships as its own tool (OllMem.Api). Finds it, or installs it at
    /// this tool's version. Null when the API can't be used.
    /// </summary>
    /// <param name="ask">Whether to ask before installing: not when the API was just chosen.</param>
    private async Task<string?> EnsureApiToolAsync(bool ask)
    {
        var ui = _ui;
        if (SetupPaths.Tool("ollmem-api") is { } found)
            return found;

        ui.Line();
        if (!CanGetApiTool())
        {
            ExplainMissingApiTool();
            return null;
        }

        if (ask)
        {
            ui.Note("The HTTP API is a separate tool now: OllMem.Api.");
            if (!ui.Confirm("Install it (dotnet tool install -g OllMem.Api)?"))
            {
                ui.Warn("skipping the HTTP API tool");
                return null;
            }
        }

        ui.Info("Installing the HTTP API (OllMem.Api)");
        // The same version as this tool, so the API reads the same store and config.
        var version = ToolVersion() is { Length: > 0 } v ? v : null;
        List<string> install = ["tool", "install", "-g", "OllMem.Api"];
        if (version is not null)
            install.AddRange(["--version", version]);
        if (_opt.AddSource is not null)
            install.AddRange(["--add-source", _opt.AddSource]);

        var (code, _) = await SetupConsole.RunAsync("dotnet", install, capture: false);
        if (code == 0 && SetupPaths.Tool("ollmem-api") is { } installed)
            return installed;

        ui.Warn("installing OllMem.Api failed — see the output above; skipping the HTTP API");
        return null;
    }

    /// <summary>
    /// Whether the API tool is there or can be installed. One built from a checkout
    /// exists only in that installer run's package folder (--add-source): afterwards
    /// no package source has its version.
    /// </summary>
    private bool CanGetApiTool() =>
        SetupPaths.Tool("ollmem-api") is not null || _opt.AddSource is not null || !IsCheckoutBuild(ToolVersion());

    private void ExplainMissingApiTool()
    {
        _ui.Warn("the HTTP API isn't installed, and this ollmem-mcp was built from an OllMem checkout, so the API has to be too");
        _ui.Note("add it from the checkout with: ./update.sh --add api (on Windows: .\\install.ps1 --update --add api)");
    }

    /// <summary>Whether an installation has the HTTP API (its launcher).</summary>
    private static bool HasApi(string prefix) => File.Exists(ServiceCommand.ApiLauncher(prefix));

    /// <summary>
    /// Takes the HTTP API out of one installation: its login service, launcher and
    /// link. The tool is shared, so it goes only when no other installation has the API.
    /// </summary>
    private async Task RemoveApiAsync(string prefix, string? port)
    {
        _ui.Info("Removing the HTTP API");
        var launcher = ServiceCommand.ApiLauncher(prefix);
        await new ApiService(_ui).RemoveAsync(prefix, launcher, port);
        var link = Path.Combine(SetupPaths.Home, ".local", "bin", "ollmem-api");
        if (LinksInto(link, prefix))
            File.Delete(link);
        File.Delete(launcher);
        var oldBuild = Path.Combine(prefix, "app", "api");
        if (Directory.Exists(oldBuild))
            Directory.Delete(oldBuild, recursive: true);

        if (SetupPaths.Installations().FirstOrDefault(HasApi) is { } other)
        {
            _ui.Note($"the ollmem-api tool stays: {other} still uses it");
        }
        else if (SetupPaths.Tool("ollmem-api") is not null)
        {
            var (code, output) = await SetupConsole.RunAsync("dotnet", ["tool", "uninstall", "-g", "OllMem.Api"]);
            if (code == 0)
                _ui.Note("removed the OllMem.Api tool");
            else
                _ui.Warn($"could not remove the OllMem.Api tool (dotnet tool uninstall -g OllMem.Api): {output.Trim()}");
        }
    }

    /// <summary>Whether a tool version is the installers' own build of a checkout (0.0.0-local.&lt;time&gt;).</summary>
    internal static bool IsCheckoutBuild(string? version) =>
        version is not null && version.StartsWith("0.0.0-local.", StringComparison.Ordinal);

    /// <summary>
    /// A launcher in bin/ that starts a tool with this installation's ollmem.env: a
    /// bash script on Linux and macOS, a .cmd on Windows. Returns its path.
    /// </summary>
    private static string WriteLauncher(string bin, string name, string tool, string[] toolArgs, string envFile, string what)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(bin, name + ".cmd");
            var args = string.Concat(toolArgs.Select(a => $" \"{a}\""));
            File.WriteAllText(cmd,
                "@echo off\r\n" +
                $"rem {what} with the configuration from ollmem.env.\r\n" +
                $"set \"OLLMEM_ENV_FILE={envFile}\"\r\n" +
                (name == "ollmem-mcp" ? $"set \"OLLMEM_LAUNCHER={cmd}\"\r\n" : "") +
                $"\"{tool}\"{args} %*\r\n");
            return cmd;
        }

        var path = Path.Combine(bin, name);
        var sb = new StringBuilder();
        sb.Append("#!/usr/bin/env bash\n");
        sb.Append($"# {what} with the configuration from ollmem.env.\n");
        sb.Append("set -euo pipefail\n");
        sb.Append($"export OLLMEM_ENV_FILE={OllMemEnvFile.Quote(envFile)}\n");
        if (name == "ollmem-mcp")
        {
            sb.Append("# Lets 'ollmem-mcp install-hooks' point Claude Code's hooks at this launcher.\n");
            sb.Append($"export OLLMEM_LAUNCHER={OllMemEnvFile.Quote(path)}\n");
        }

        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot)
            sb.Append($"export DOTNET_ROOT={OllMemEnvFile.Quote(dotnetRoot)}\n");
        sb.Append($"exec {string.Join(' ', new[] { tool }.Concat(toolArgs).Select(OllMemEnvFile.Quote))} \"$@\"\n");
        File.WriteAllText(path, sb.ToString());
        SetupPaths.Restrict(path, executable: true);
        return path;
    }

    private static void Link(string link, string target)
    {
        if (File.Exists(link) || new FileInfo(link).LinkTarget is not null)
            File.Delete(link);
        File.CreateSymbolicLink(link, target);
    }

    private static async Task<bool> SmokeTestApiAsync(string launcher, string port, string log)
    {
        using var p = StartLogged(launcher, log, out var logTask);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            for (var i = 0; i < 30; i++)
            {
                try
                {
                    if ((await http.GetAsync($"http://localhost:{port}/health")).IsSuccessStatusCode)
                    {
                        Stop(p);
                        await logTask;
                        File.Delete(log);
                        return true;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                }

                if (p.HasExited)
                    break;
                await Task.Delay(1000);
            }

            return false;
        }
        finally
        {
            Stop(p);
        }
    }

    private static async Task<bool> SmokeTestMcpAsync(string launcher, string log)
    {
        const string request = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"ollmem-setup","version":"1.0"}}}""";
        var info = LauncherStart(launcher);
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        using var p = Process.Start(info)!;
        var errors = p.StandardError.ReadToEndAsync();
        // Keep stdin open after the request: closing it makes the server shut its
        // transport down before the initialize response is flushed.
        await p.StandardInput.WriteLineAsync(request);
        await p.StandardInput.FlushAsync();
        var read = p.StandardOutput.ReadLineAsync();
        var answered = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30))) == read && (await read)?.Contains("\"jsonrpc\"") == true;
        Stop(p);
        if (answered)
            return true;
        await File.WriteAllTextAsync(log, read.IsCompletedSuccessfully ? read.Result ?? "" : "");
        await File.WriteAllTextAsync(log + ".err", await errors);
        return false;
    }

    private static ProcessStartInfo LauncherStart(string launcher) =>
        OperatingSystem.IsWindows() && launcher.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", launcher }, UseShellExecute = false }
            : new ProcessStartInfo(launcher) { UseShellExecute = false };

    private static Process StartLogged(string launcher, string log, out Task logTask)
    {
        var info = LauncherStart(launcher);
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        var p = Process.Start(info)!;
        p.StandardInput.Close();
        var writer = new StreamWriter(log) { AutoFlush = true };
        var outTask = Pump(p.StandardOutput, writer);
        var errTask = Pump(p.StandardError, writer);
        logTask = Task.WhenAll(outTask, errTask).ContinueWith(_ => writer.Dispose(), TaskScheduler.Default);
        return p;

        static async Task Pump(StreamReader reader, StreamWriter writer)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (writer)
                    writer.WriteLine(line);
            }
        }
    }

    private static void Stop(Process p)
    {
        try
        {
            if (!p.HasExited)
                p.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }

    // ----------------------------------------------------------------- hooks

    /// <summary>
    /// The hooks' owner identity. It is asked right after a run of yes/no questions,
    /// so a bare "y" or "n" is taken as a slip, not a name, and asked again.
    /// </summary>
    private string AskOwner(string defaultOwner)
    {
        while (true)
        {
            var owner = _ui.Ask("Owner identity the hooks recall and remember as", defaultOwner).Trim();
            if (owner.ToLowerInvariant() is not ("y" or "yes" or "n" or "no"))
                return owner;
            _ui.Warn($"'{owner}' looks like an answer to a yes/no question — enter the owner name, or press Enter for {defaultOwner}");
        }
    }

    private bool HookWanted(string client) =>
        _opt.HooksClients is null || _opt.HooksClients.Split(',').Contains(client);

    private static bool HookPresent(string client) => client switch
    {
        "claude" => SetupConsole.OnPath("claude") || Directory.Exists(Path.Combine(SetupPaths.Home, ".claude")),
        "cursor" => SetupConsole.OnPath("cursor-agent") || Directory.Exists(Path.Combine(SetupPaths.Home, ".cursor")),
        "copilot" => SetupConsole.OnPath("copilot") || Directory.Exists(SetupPaths.CopilotHome),
        "gemini" => SetupConsole.OnPath("gemini") || Directory.Exists(Path.Combine(SetupPaths.Home, ".gemini")),
        _ => false,
    };

    private static string HookLabel(string client) => client switch
    {
        "claude" => "Claude Code",
        "cursor" => "Cursor",
        "copilot" => "GitHub Copilot CLI",
        _ => "Gemini CLI",
    };

    private static string HookFile(string client) => client switch
    {
        "claude" => Path.Combine(SetupPaths.Home, ".claude", "settings.json"),
        "cursor" => Path.Combine(SetupPaths.Home, ".cursor", "hooks.json"),
        "copilot" => Path.Combine(SetupPaths.CopilotHome, "hooks", "ollmem.json"),
        _ => Path.Combine(SetupPaths.Home, ".gemini", "settings.json"),
    };

    /// <summary>Whether an agent's OllMem hooks start the installation at <paramref name="prefix"/>.</summary>
    private static bool HookRunsInstallation(string client, string prefix) =>
        HookLaunchers(File.ReadAllText(HookFile(client))).Any(l => SetupPaths.RunsInstallation(l, null, prefix));

    /// <summary>The launchers the session-start hooks in a hook file run (unquoted).</summary>
    internal static IEnumerable<string> HookLaunchers(string hookFileJson) =>
        SessionStartCommands(hookFileJson).Select(c => HookLauncher().Match(c).Groups["p"].Value.Replace("'\\''", "'"));

    /// <summary>Every command in a hook file (any agent's layout) that runs <c>… hook session-start</c>.</summary>
    internal static IEnumerable<string> SessionStartCommands(string hookFileJson)
    {
        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(hookFileJson, documentOptions: new System.Text.Json.JsonDocumentOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (System.Text.Json.JsonException)
        {
            yield break;
        }

        var pending = new Stack<System.Text.Json.Nodes.JsonNode?>([root]);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case System.Text.Json.Nodes.JsonObject o:
                    foreach (var (_, v) in o)
                        pending.Push(v);
                    break;
                case System.Text.Json.Nodes.JsonArray a:
                    foreach (var v in a)
                        pending.Push(v);
                    break;
                case System.Text.Json.Nodes.JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String
                                                            && HookLauncher().IsMatch(v.GetValue<string>()):
                    yield return v.GetValue<string>();
                    break;
            }
        }
    }

    [GeneratedRegex("""^(?:&\s*)?(?:'(?<p>(?:[^']|'\\'')*)'|"(?<p>[^"]*)"|(?<p>\S+))\s+hook\s+session-start\b""")]
    private static partial Regex HookLauncher();

    /// <summary>
    /// Whether an agent's hook file has OllMem's session-start hook. Read as JSON: on
    /// Windows the launcher is double-quoted, which the file holds as \".
    /// </summary>
    private static bool HookInstalled(string client) =>
        File.Exists(HookFile(client))
        && HookLaunchers(File.ReadAllText(HookFile(client))).Any(l => l.Contains("ollmem", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Merges OllMem's hooks into an agent's hook file and records the owner in
    /// ollmem.env, so later runs (and the tools) know it.
    /// </summary>
    private async Task<bool> InstallHooksAsync(string client, string owner, string command, string envFile, bool update = false)
    {
        var code = await new InstallHooksCommand(new IndentedWriter(Console.Out), SetupPaths.Home, Environment.CurrentDirectory)
            .RunAsync(["--client", client, "--owner", owner, "--command", command]);
        if (code != 0)
        {
            _ui.Warn($"installing the {HookLabel(client)} hooks failed");
            return false;
        }

        if (!File.ReadAllLines(envFile).Any(l => l.StartsWith("OLLMEM_OWNER=", StringComparison.Ordinal)))
        {
            // An update only ever extends ollmem.env, keeping the previous version.
            if (update)
                File.Copy(envFile, envFile + ".bak", overwrite: true);
            var note = update ? $" (added by ollmem-mcp setup --update on {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ})" : "";
            await File.AppendAllTextAsync(envFile, $"\n# Owner identity of the agent hooks{note}\nOLLMEM_OWNER={ShellEscape(owner)}\n");
        }
        return true;
    }

    /// <summary>A value as bash's <c>printf %q</c> writes it: bare when safe, else backslash-escaped.</summary>
    private static string ShellEscape(string value)
    {
        var sb = new StringBuilder();
        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || "_./@%+=:,-".Contains(c)))
                sb.Append('\\');
            sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>Indents another command's output, as install.sh pipes it through sed.</summary>
    private sealed class IndentedWriter(TextWriter inner) : TextWriter
    {
        private bool _lineStart = true;

        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            if (_lineStart && value != '\n')
            {
                inner.Write("    ");
                _lineStart = false;
            }

            inner.Write(value);
            if (value == '\n')
                _lineStart = true;
        }
    }
}
