using System.Diagnostics;
using OllMem.Core.Configuration;

namespace OllMem.Mcp.Setup;

/// <summary>
/// <c>ollmem-mcp service [install|uninstall|status|restart|logs]</c>: runs the HTTP
/// API of an installation as a login service, so it starts automatically and keeps
/// running in the background. macOS uses a launchd agent (com.ollmem.api), Linux a
/// systemd user service (ollmem-api), Windows a scheduled task at logon ("OllMem API").
/// </summary>
internal sealed class ServiceCommand
{
    private const string Usage = """
        OllMem API service manager

        Usage: ollmem-mcp service [command] [options]

        Commands:
          install     Install the login service and start the API now (default)
          uninstall   Stop the API and remove the login service
          status      Show service state and whether the API answers /health
          restart     Restart the running service (run after an update)
          logs        Tail the API log

        Options:
          --prefix PATH   OllMem installation                (default: ~/.ollmem)
          --yes, -y       Non-interactive: never prompt, take defaults
          -h, --help      Show this help
        """;

    private const string WindowsTask = "OllMem API";

    private static string Plist => Path.Combine(SetupPaths.Home, "Library", "LaunchAgents", "com.ollmem.api.plist");

    private static string Unit =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(SetupPaths.Home, ".config"),
            "systemd", "user", "ollmem-api.service");

    private SetupConsole _ui = null!;
    private string _prefix = "";
    private string _launcher = "";
    private string _log = "";
    private string _port = "5021";

    public async Task<int> RunAsync(string[] args)
    {
        string? command = null, prefix = null;
        var yes = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "install" or "uninstall" or "status" or "restart" or "logs" when command is null:
                    command = args[i];
                    break;
                case "--prefix" when i + 1 < args.Length:
                    prefix = args[++i];
                    break;
                case "--yes" or "-y":
                    yes = true;
                    break;
                case "-h" or "--help":
                    Console.WriteLine(Usage);
                    return 0;
                default:
                    await Console.Error.WriteLineAsync($"error: unknown argument: {args[i]} (see --help)");
                    return 2;
            }
        }

        _ui = new SetupConsole(yes || Console.IsInputRedirected);
        _prefix = Path.GetFullPath(SetupPaths.ExpandTilde(prefix ?? SetupPaths.DefaultPrefix));
        _launcher = Path.Combine(_prefix, "bin", OperatingSystem.IsWindows() ? "ollmem-api.cmd" : "ollmem-api");
        _log = Path.Combine(_prefix, "logs", "api.log");
        var envFile = Path.Combine(_prefix, OllMemEnvFile.FileName);
        if (File.Exists(envFile))
        {
            var env = OllMemEnvFile.Parse(File.ReadAllLines(envFile)).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value);
            _port = SetupCommand.PortFrom(env) ?? _port;
        }

        try
        {
            switch (command ?? "install")
            {
                case "install": await InstallAsync(); break;
                case "uninstall": await UninstallAsync(); break;
                case "status": await StatusAsync(); break;
                case "restart": await RestartAsync(); break;
                default: await LogsAsync(); break;
            }

            return 0;
        }
        catch (SetupAbortedException)
        {
            return 1;
        }
    }

    // ---------------------------------------------------------------- commands

    private async Task InstallAsync()
    {
        RequireInstall();
        Directory.CreateDirectory(Path.GetDirectoryName(_log)!);
        StopStrayApi();

        if (OperatingSystem.IsWindows())
        {
            var state = await new ApiService(_ui).InstallAsync(_prefix, _launcher);
            if (state.StartsWith("not installed", StringComparison.Ordinal))
                throw _ui.Die("could not register the scheduled task");
            _ui.Info($"scheduled task '{WindowsTask}' installed (starts at every logon)");
        }
        else if (OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Plist)!);
            await File.WriteAllTextAsync(Plist, $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0">
                <dict>
                  <key>Label</key><string>com.ollmem.api</string>
                  <key>ProgramArguments</key><array><string>{_launcher}</string></array>
                  <key>RunAtLoad</key><true/>
                  <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
                  <key>StandardOutPath</key><string>{_log}</string>
                  <key>StandardErrorPath</key><string>{_log}</string>
                </dict>
                </plist>

                """);
            await SetupConsole.RunAsync("launchctl", ["unload", Plist]);
            if ((await SetupConsole.RunAsync("launchctl", ["load", "-w", Plist])).Code != 0)
                throw _ui.Die($"could not load the launch agent — try: launchctl load -w {Plist}");
            _ui.Info("launchd agent com.ollmem.api installed (starts at every login)");
        }
        else if (SetupConsole.OnPath("systemctl"))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Unit)!);
            await File.WriteAllTextAsync(Unit, $"""
                [Unit]
                Description=OllMem memory HTTP API
                After=network-online.target

                [Service]
                ExecStart={_launcher}
                Restart=on-failure
                RestartSec=5
                StandardOutput=append:{_log}
                StandardError=append:{_log}

                [Install]
                WantedBy=default.target

                """);
            await SetupConsole.RunAsync("systemctl", ["--user", "daemon-reload"]);
            if ((await SetupConsole.RunAsync("systemctl", ["--user", "enable", "--now", "ollmem-api"])).Code != 0)
                throw _ui.Die("could not enable the service — try: systemctl --user enable --now ollmem-api");
            _ui.Info("systemd user service ollmem-api installed (starts at every login)");
            _ui.Note($"to keep it running while logged out: loginctl enable-linger {Environment.UserName}");
        }
        else
        {
            throw _ui.Die($"no supported service manager found (launchd/systemd) — start the API with: {_launcher}");
        }

        if (await WaitHealthyAsync(_port))
        {
            _ui.Note($"API is up: http://localhost:{_port}/health ✓");
            _ui.Note($"graph dashboard: http://localhost:{_port}/graph");
            _ui.Note($"logs: {_log}");
        }
        else
        {
            _ui.Warn($"the service is installed but the API does not answer yet — check {_log}");
        }
    }

    private async Task UninstallAsync()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || SetupConsole.OnPath("systemctl"))
            await new ApiService(_ui).RemoveAsync();
        _ui.Info("login service removed — the API no longer starts automatically");
        _ui.Note("your installation, configuration and memories are untouched");
        _ui.Note($"start the API manually any time with: {_launcher}");
    }

    private async Task StatusAsync()
    {
        _ui.Info(await LoadedAsync() ? "login service: installed" : "login service: not installed");
        if (await HealthyAsync(_port))
        {
            _ui.Note($"API answers on http://localhost:{_port}/health ✓");
            _ui.Note($"graph dashboard: http://localhost:{_port}/graph");
        }
        else if (Process.GetProcessesByName("ollmem-api").Length > 0)
        {
            _ui.Warn($"an ollmem-api process is running but /health does not answer — check {_log}");
        }
        else
        {
            _ui.Note("API is not running");
        }
    }

    private async Task RestartAsync()
    {
        RequireInstall();
        if (!await LoadedAsync())
            throw _ui.Die("no login service installed — run: ollmem-mcp service install");
        StopStrayApi();
        await RestartServiceAsync();
        if (await WaitHealthyAsync(_port))
            _ui.Info($"restarted — API answers on http://localhost:{_port}/health ✓");
        else
            _ui.Warn($"restarted, but the API does not answer yet — check {_log}");
    }

    private async Task LogsAsync()
    {
        if (!File.Exists(_log))
            throw _ui.Die($"no log file at {_log} yet — is the service installed?");

        // tail -n 50 -f
        using var stream = new FileStream(_log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var tail = new Queue<string>();
        while (await reader.ReadLineAsync() is { } line)
        {
            tail.Enqueue(line);
            if (tail.Count > 50)
                tail.Dequeue();
        }

        foreach (var line in tail)
            Console.WriteLine(line);
        while (true)
        {
            if (await reader.ReadLineAsync() is { } line)
                Console.WriteLine(line);
            else
                await Task.Delay(500);
        }
    }

    // ---------------------------------------------------------------- helpers

    private void RequireInstall()
    {
        if (!File.Exists(_launcher))
            throw _ui.Die($"no HTTP API installation found at {_prefix} — run the installer (or ./update.sh --add api) first");
    }

    /// <summary>
    /// A manually started API (a stray terminal) holds the port and the service can't
    /// bind it. Offer to stop it, but never the service's own process.
    /// </summary>
    private void StopStrayApi()
    {
        var servicePid = ServicePid();
        var strays = Process.GetProcessesByName("ollmem-api").Where(p => p.Id != servicePid).ToList();
        if (strays.Count == 0)
            return;
        _ui.Warn($"an ollmem-api from this installation is running outside the service and holds port {_port}");
        if (_ui.Confirm("Stop it so the service can take over?"))
        {
            foreach (var p in strays)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }

            Thread.Sleep(1000);
        }
        else
        {
            _ui.Warn("the service will fail to bind the port until that process exits");
        }
    }

    private static int? ServicePid()
    {
        if (OperatingSystem.IsLinux() && SetupConsole.OnPath("systemctl"))
        {
            var (code, output) = SetupConsole.RunAsync("systemctl", ["--user", "show", "-p", "MainPID", "--value", "ollmem-api"]).GetAwaiter().GetResult();
            if (code == 0 && int.TryParse(output.Trim(), out var pid) && pid != 0)
                return pid;
        }

        return null;
    }

    private static async Task<bool> LoadedAsync()
    {
        if (OperatingSystem.IsWindows())
            return (await SetupConsole.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command",
                $"if (Get-ScheduledTask -TaskName '{WindowsTask}' -ErrorAction SilentlyContinue) {{ exit 0 }} else {{ exit 1 }}"])).Code == 0;
        if (OperatingSystem.IsMacOS())
            return (await SetupConsole.RunAsync("launchctl", ["list", "com.ollmem.api"])).Code == 0;
        return SetupConsole.OnPath("systemctl") && (await SetupConsole.RunAsync("systemctl", ["--user", "is-enabled", "ollmem-api"])).Code == 0;
    }

    private static async Task RestartServiceAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            await SetupConsole.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command",
                $"Stop-ScheduledTask -TaskName '{WindowsTask}'; Get-Process ollmem-api -ErrorAction SilentlyContinue | Stop-Process -Force; Start-ScheduledTask -TaskName '{WindowsTask}'"]);
        }
        else if (OperatingSystem.IsMacOS())
        {
            var uid = (await SetupConsole.RunAsync("id", ["-u"])).Output.Trim();
            if ((await SetupConsole.RunAsync("launchctl", ["kickstart", "-k", $"gui/{uid}/com.ollmem.api"])).Code != 0)
            {
                await SetupConsole.RunAsync("launchctl", ["unload", Plist]);
                await SetupConsole.RunAsync("launchctl", ["load", "-w", Plist]);
            }
        }
        else
        {
            await SetupConsole.RunAsync("systemctl", ["--user", "restart", "ollmem-api"]);
        }
    }

    /// <summary>
    /// After an update: restarts the login service when one runs this installation's
    /// launcher (updating a second install must not restart the first one's API).
    /// </summary>
    public static async Task<bool> RestartIfRunningAsync(SetupConsole ui, string prefix, string launcher)
    {
        string? definition = OperatingSystem.IsWindows() ? Path.Combine(prefix, "bin", "start-ollmem-api.cmd")
            : OperatingSystem.IsMacOS() ? Plist
            : Unit;
        var runsThisInstall = File.Exists(definition) && File.ReadAllText(definition).Contains(OperatingSystem.IsWindows() ? "ollmem-api" : launcher, StringComparison.Ordinal);
        if (!runsThisInstall || !await LoadedAsync())
            return false;
        if (OperatingSystem.IsLinux() && (await SetupConsole.RunAsync("systemctl", ["--user", "is-active", "ollmem-api"])).Code != 0)
            return false;

        await RestartServiceAsync();
        ui.Note(OperatingSystem.IsWindows() ? $"restarted the scheduled task '{WindowsTask}'"
            : OperatingSystem.IsMacOS() ? "restarted the launchd service com.ollmem.api"
            : "restarted the systemd user service ollmem-api");
        return true;
    }

    public static async Task<bool> HealthyAsync(string port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            return (await http.GetAsync($"http://localhost:{port}/health")).IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    public static async Task<bool> WaitHealthyAsync(string port)
    {
        for (var i = 0; i < 30; i++)
        {
            if (await HealthyAsync(port))
                return true;
            await Task.Delay(1000);
        }

        return false;
    }
}
