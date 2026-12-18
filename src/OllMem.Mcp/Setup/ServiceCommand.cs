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
        _launcher = ApiLauncher(_prefix);
        _log = ApiService.LogFile(_prefix);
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

    /// <summary>An installation's API launcher.</summary>
    public static string ApiLauncher(string prefix) =>
        Path.Combine(prefix, "bin", OperatingSystem.IsWindows() ? "ollmem-api.cmd" : "ollmem-api");

    // ---------------------------------------------------------------- commands

    private async Task InstallAsync()
    {
        RequireInstall();
        await StopStrayApiAsync();

        var (ok, summary) = await new ApiService(_ui).InstallAsync(_prefix, _launcher);
        if (!ok)
            throw _ui.Die(summary);
        _ui.Info($"login service installed: {summary}");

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
        if (!await new ApiService(_ui).RemoveAsync(_prefix, _launcher, _port))
        {
            _ui.Info($"no login service runs the installation at {_prefix} — nothing to remove");
            return;
        }

        _ui.Info("login service removed — the API no longer starts automatically");
        _ui.Note("your installation, configuration and memories are untouched");
        _ui.Note($"start the API manually any time with: {_launcher}");
    }

    private async Task StatusAsync()
    {
        var loaded = await ApiService.LoadedAsync();
        var ours = await ApiService.RunsThisInstallAsync(_prefix, _launcher);
        _ui.Info(loaded && ours ? "login service: installed"
            : ours ? "login service: defined but not loaded"
            : loaded ? "login service: installed for another OllMem installation"
            : "login service: not installed");
        if (await HealthyAsync(_port))
        {
            _ui.Note($"API answers on http://localhost:{_port}/health ✓");
            _ui.Note($"graph dashboard: http://localhost:{_port}/graph");
        }
        else if (await ApiService.ListenerAsync(_port) is { } pid)
        {
            _ui.Warn($"process {pid} holds port {_port} but /health does not answer — check {_log}");
        }
        else
        {
            _ui.Note("API is not running");
        }
    }

    private async Task RestartAsync()
    {
        RequireInstall();
        if (!await ApiService.LoadedAsync() || !await ApiService.RunsThisInstallAsync(_prefix, _launcher))
            throw _ui.Die($"no login service runs the installation at {_prefix} — run: ollmem-mcp service install");
        await StopStrayApiAsync();
        await ApiService.RestartAsync(_port);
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
    /// A manually started API (a stray terminal) holds this installation's port and
    /// the service can't bind it. Offer to stop that one process: never the service's
    /// own, nor anything that isn't an OllMem API, nor an API on another port.
    /// </summary>
    private async Task StopStrayApiAsync()
    {
        if (await ApiService.ListenerAsync(_port) is not { } pid)
            return;
        if (pid == await ApiService.ServicePidAsync())
            return;
        if (OperatingSystem.IsWindows() && await ApiService.RunsThisInstallAsync(_prefix, _launcher))
            return; // the task's API (Windows can't say which process the task started)
        if (!ApiService.IsOllMemApi(pid))
        {
            _ui.Warn($"port {_port} is held by another program (process {pid}) — the API can't start until it is free");
            return;
        }

        _ui.Warn($"an OllMem API (process {pid}) is running outside the service and holds port {_port}");
        if (!_ui.Confirm("Stop it so the service can take over?"))
        {
            _ui.Warn("the service will fail to bind the port until that process exits");
            return;
        }

        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TimeoutException)
        {
        }
    }

    /// <summary>
    /// After an update: restarts the login service when it runs this installation's
    /// launcher (updating a second install must not restart the first one's API).
    /// </summary>
    public static async Task<bool> RestartIfRunningAsync(SetupConsole ui, string prefix, string launcher, string port)
    {
        if (!await ApiService.RunsThisInstallAsync(prefix, launcher) || !await ApiService.LoadedAsync())
            return false;
        if (OperatingSystem.IsLinux() && (await SetupConsole.RunAsync("systemctl", ["--user", "is-active", ApiService.SystemdName])).Code != 0)
            return false;

        await ApiService.RestartAsync(port);
        ui.Note(OperatingSystem.IsWindows() ? $"restarted the scheduled task '{ApiService.WindowsTask}'"
            : OperatingSystem.IsMacOS() ? $"restarted the launchd service {ApiService.LaunchdLabel}"
            : $"restarted the systemd user service {ApiService.SystemdName}");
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
