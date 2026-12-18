using System.Diagnostics;
using System.Security;
using System.Text.RegularExpressions;

namespace OllMem.Mcp.Setup;

/// <summary>
/// Starts the HTTP API at login: a systemd user service (Linux), a launchd agent
/// (macOS) or a per-user scheduled task (Windows) — and takes it away again.
/// </summary>
/// <remarks>
/// There is one such service per user, so everything that stops, restarts or removes
/// it first checks that it runs this installation's launcher: working on a second
/// installation never touches the first one's API. <c>$OLLMEM_SERVICE_SUFFIX</c>
/// renames the service (com.ollmem.api-test, ollmem-api-test, "OllMem API-test"), so
/// a test installation can have a service of its own next to a real one.
/// </remarks>
internal sealed partial class ApiService(SetupConsole ui)
{
    private static string Suffix => Environment.GetEnvironmentVariable("OLLMEM_SERVICE_SUFFIX") ?? "";

    public static string LaunchdLabel => "com.ollmem.api" + Suffix;
    public static string SystemdName => "ollmem-api" + Suffix;
    public static string WindowsTask => "OllMem API" + Suffix;

    public static string Plist => Path.Combine(SetupPaths.Home, "Library", "LaunchAgents", LaunchdLabel + ".plist");

    public static string SystemdUnit =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(SetupPaths.Home, ".config"),
            "systemd", "user", SystemdName + ".service");

    /// <summary>The script the Windows task runs (it logs, which a task action can't).</summary>
    public static string WindowsScript(string prefix) => Path.Combine(prefix, "bin", "start-ollmem-api.cmd");

    public static string LogFile(string prefix) => Path.Combine(prefix, "logs", "api.log");

    /// <summary>The file that defines the service on this OS (the task's script on Windows).</summary>
    public static string Definition(string prefix) =>
        OperatingSystem.IsWindows() ? WindowsScript(prefix)
        : OperatingSystem.IsMacOS() ? Plist
        : SystemdUnit;

    // ------------------------------------------------------------------ install

    /// <summary>Installs and starts the service; the summary line, and whether it worked.</summary>
    public async Task<(bool Ok, string Summary)> InstallAsync(string prefix, string apiLauncher)
    {
        var log = LogFile(prefix);
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        if (await DefinedAsync() && !await RunsThisInstallAsync(prefix, apiLauncher))
            ui.Note("the login service ran another OllMem installation; it now runs this one");

        if (OperatingSystem.IsWindows())
            return await InstallWindowsTaskAsync(prefix, apiLauncher, log);

        if (OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Plist)!);
            await File.WriteAllTextAsync(Plist, PlistText(LaunchdLabel, apiLauncher, log));
            await SetupConsole.RunAsync("launchctl", ["unload", Plist]);
            if ((await SetupConsole.RunAsync("launchctl", ["load", "-w", Plist])).Code == 0)
                return (true, $"launchd agent {LaunchdLabel} (loaded; logs in {log})");
            ui.Warn("wrote the launchd plist but could not load it");
            return (false, $"plist written to {Plist} (could not load — run: launchctl load -w {Plist})");
        }

        if (SetupConsole.OnPath("systemctl"))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SystemdUnit)!);
            await File.WriteAllTextAsync(SystemdUnit, UnitText(apiLauncher, log));
            if ((await SetupConsole.RunAsync("systemctl", ["--user", "daemon-reload"])).Code == 0
                && (await SetupConsole.RunAsync("systemctl", ["--user", "enable", "--now", SystemdName])).Code == 0)
            {
                ui.Note($"manage it with: systemctl --user status|stop|restart {SystemdName}");
                ui.Note($"to keep it running while logged out: loginctl enable-linger {Environment.UserName}");
                return (true, $"systemd user service '{SystemdName}' (enabled + started; logs in {log})");
            }

            ui.Warn($"wrote the systemd unit but could not enable it; run: systemctl --user enable --now {SystemdName}");
            return (false, $"unit written to {SystemdUnit} (could not enable — no user session?)");
        }

        ui.Warn("no supported service manager found (systemd/launchd) — start the API manually");
        return (false, "not installed");
    }

    /// <summary>The launchd agent: paths are XML-escaped.</summary>
    internal static string PlistText(string label, string launcher, string log) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{SecurityElement.Escape(label)}</string>
          <key>ProgramArguments</key><array><string>{SecurityElement.Escape(launcher)}</string></array>
          <key>RunAtLoad</key><true/>
          <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
          <key>StandardOutPath</key><string>{SecurityElement.Escape(log)}</string>
          <key>StandardErrorPath</key><string>{SecurityElement.Escape(log)}</string>
        </dict>
        </plist>

        """;

    /// <summary>
    /// The systemd unit: the launcher is quoted (a path with a space is one word),
    /// and output goes to the installation's log, which <c>service logs</c> tails.
    /// </summary>
    internal static string UnitText(string launcher, string log) => $"""
        [Unit]
        Description=OllMem memory HTTP API
        After=network-online.target

        [Service]
        ExecStart="{SystemdEscape(launcher)}"
        Restart=on-failure
        RestartSec=5
        StandardOutput=append:{SystemdPath(log)}
        StandardError=append:{SystemdPath(log)}

        [Install]
        WantedBy=default.target

        """;

    // Inside a double-quoted ExecStart word: backslash and quote are escaped, and %
    // (a unit specifier) is doubled.
    private static string SystemdEscape(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%");

    // append: takes the rest of the line as the path; only % needs doubling.
    private static string SystemdPath(string value) => value.Replace("%", "%%");

    /// <summary>
    /// A per-user scheduled task at logon (no admin), running the API launcher
    /// under a headless console so no window shows, logging to the logs folder.
    /// </summary>
    private async Task<(bool, string)> InstallWindowsTaskAsync(string prefix, string apiLauncher, string log)
    {
        var script = WindowsScript(prefix);
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        await File.WriteAllTextAsync(script,
            "@echo off\r\n" +
            "rem Starts the OllMem HTTP API at logon, logging to logs\\api.log. Written by ollmem-mcp setup.\r\n" +
            $"call \"{apiLauncher}\" >> \"{log}\" 2>&1\r\n");

        var ps =
            "$ErrorActionPreference = 'Stop'; " +
            $"$a = New-ScheduledTaskAction -Execute 'conhost.exe' -Argument '--headless \"{PsLiteral(script)}\"'; " +
            "$t = New-ScheduledTaskTrigger -AtLogOn -User \"$env:USERDOMAIN\\$env:USERNAME\"; " +
            "$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1); " +
            $"Register-ScheduledTask -TaskName '{PsLiteral(WindowsTask)}' -Action $a -Trigger $t -Settings $s -Force | Out-Null; " +
            $"Start-ScheduledTask -TaskName '{PsLiteral(WindowsTask)}'";
        var (code, output) = await PowerShellAsync(ps);
        if (code == 0)
        {
            ui.Note($"manage it in Task Scheduler, or: Start-ScheduledTask / Stop-ScheduledTask -TaskName '{WindowsTask}'");
            return (true, $"scheduled task '{WindowsTask}' (at logon, started; logs in {log})");
        }

        ui.Warn($"could not register the scheduled task: {output.Trim()}");
        return (false, $"not installed (start it yourself: {script})");
    }

    // ------------------------------------------------------------------ state

    /// <summary>Whether a service is defined at all (for any installation).</summary>
    public static async Task<bool> DefinedAsync()
    {
        if (OperatingSystem.IsWindows())
            return (await PowerShellAsync($"if (Get-ScheduledTask -TaskName '{PsLiteral(WindowsTask)}' -ErrorAction SilentlyContinue) {{ exit 0 }} else {{ exit 1 }}")).Code == 0;
        return File.Exists(Definition(""));
    }

    /// <summary>Whether the service manager has the service loaded / enabled.</summary>
    public static async Task<bool> LoadedAsync()
    {
        if (OperatingSystem.IsWindows())
            return await DefinedAsync();
        if (OperatingSystem.IsMacOS())
            return (await SetupConsole.RunAsync("launchctl", ["list", LaunchdLabel])).Code == 0;
        return SetupConsole.OnPath("systemctl") && (await SetupConsole.RunAsync("systemctl", ["--user", "is-enabled", SystemdName])).Code == 0;
    }

    /// <summary>Whether the defined service runs this installation (its launcher, or on Windows its start script).</summary>
    public static async Task<bool> RunsThisInstallAsync(string prefix, string apiLauncher)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = WindowsScript(prefix);
            var (code, output) = await PowerShellAsync(
                $"$t = Get-ScheduledTask -TaskName '{PsLiteral(WindowsTask)}' -ErrorAction SilentlyContinue; if ($t) {{ $t.Actions | ForEach-Object {{ $_.Arguments }} }}");
            return code == 0 && output.Contains(script, StringComparison.OrdinalIgnoreCase);
        }

        var definition = Definition(prefix);
        return File.Exists(definition) && DefinitionRuns(await File.ReadAllTextAsync(definition), apiLauncher);
    }

    /// <summary>
    /// Whether a plist or unit runs this launcher: as a whole word, so a launcher
    /// that is a prefix of another (~/.ollmem vs ~/.ollmem2) does not count.
    /// </summary>
    internal static bool DefinitionRuns(string definition, string launcher) =>
        definition.Contains($"<string>{SecurityElement.Escape(launcher)}</string>", StringComparison.Ordinal)
        || definition.Contains($"ExecStart=\"{SystemdEscape(launcher)}\"", StringComparison.Ordinal)
        || definition.Split('\n').Any(l => l.TrimEnd('\r') == $"ExecStart={launcher}");

    /// <summary>The PID of the service's running API process, where the service manager says.</summary>
    public static async Task<int?> ServicePidAsync()
    {
        if (OperatingSystem.IsMacOS())
        {
            var (code, output) = await SetupConsole.RunAsync("launchctl", ["list", LaunchdLabel]);
            if (code == 0 && LaunchdPid().Match(output) is { Success: true } m)
                return int.Parse(m.Groups[1].Value);
        }
        else if (OperatingSystem.IsLinux() && SetupConsole.OnPath("systemctl"))
        {
            var (code, output) = await SetupConsole.RunAsync("systemctl", ["--user", "show", "-p", "MainPID", "--value", SystemdName]);
            if (code == 0 && int.TryParse(output.Trim(), out var pid) && pid != 0)
                return pid;
        }

        return null;
    }

    [GeneratedRegex("\"PID\" = (\\d+);")]
    private static partial Regex LaunchdPid();

    // ------------------------------------------------------------------ stop / restart / remove

    /// <summary>
    /// Stops and removes the service, but only when it runs this installation.
    /// Returns whether there was one to remove.
    /// </summary>
    public async Task<bool> RemoveAsync(string prefix, string apiLauncher, string? port)
    {
        if (!await RunsThisInstallAsync(prefix, apiLauncher))
        {
            if (await DefinedAsync())
                ui.Note("the login service runs another OllMem installation — left as it is");
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            await PowerShellAsync(
                $"Stop-ScheduledTask -TaskName '{PsLiteral(WindowsTask)}' -ErrorAction SilentlyContinue; " +
                $"Unregister-ScheduledTask -TaskName '{PsLiteral(WindowsTask)}' -Confirm:$false -ErrorAction SilentlyContinue");
            // Ending the task ends its console, not always the API under it.
            await StopOllMemApiOnPortAsync(port);
            File.Delete(WindowsScript(prefix));
            return true;
        }

        if (OperatingSystem.IsMacOS())
        {
            await SetupConsole.RunAsync("launchctl", ["unload", Plist]);
            File.Delete(Plist);
            return true;
        }

        if (SetupConsole.OnPath("systemctl"))
            await SetupConsole.RunAsync("systemctl", ["--user", "disable", "--now", SystemdName]);
        File.Delete(SystemdUnit);
        if (SetupConsole.OnPath("systemctl"))
            await SetupConsole.RunAsync("systemctl", ["--user", "daemon-reload"]);
        return true;
    }

    /// <summary>Restarts the service (the caller checked it runs this installation).</summary>
    public static async Task RestartAsync(string? port)
    {
        if (OperatingSystem.IsWindows())
        {
            await PowerShellAsync($"Stop-ScheduledTask -TaskName '{PsLiteral(WindowsTask)}' -ErrorAction SilentlyContinue");
            await StopOllMemApiOnPortAsync(port);
            await PowerShellAsync($"Start-ScheduledTask -TaskName '{PsLiteral(WindowsTask)}'");
        }
        else if (OperatingSystem.IsMacOS())
        {
            var uid = (await SetupConsole.RunAsync("id", ["-u"])).Output.Trim();
            if ((await SetupConsole.RunAsync("launchctl", ["kickstart", "-k", $"gui/{uid}/{LaunchdLabel}"])).Code != 0)
            {
                await SetupConsole.RunAsync("launchctl", ["unload", Plist]);
                await SetupConsole.RunAsync("launchctl", ["load", "-w", Plist]);
            }
        }
        else
        {
            await SetupConsole.RunAsync("systemctl", ["--user", "restart", SystemdName]);
        }
    }

    /// <summary>Stops the API listening on <paramref name="port"/>, if it is an OllMem API.</summary>
    private static async Task StopOllMemApiOnPortAsync(string? port)
    {
        if (port is null || await ListenerAsync(port) is not { } pid || !IsOllMemApi(pid))
            return;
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

    // ------------------------------------------------------------------ processes

    /// <summary>The PID listening on a local TCP port, or null (none, or no tool to tell).</summary>
    public static async Task<int?> ListenerAsync(string port)
    {
        if (OperatingSystem.IsWindows())
        {
            var (code, output) = await PowerShellAsync(
                $"Get-NetTCPConnection -LocalPort {int.Parse(port)} -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty OwningProcess");
            return code == 0 && int.TryParse(output.Trim(), out var winPid) ? winPid : null;
        }

        if (SetupConsole.OnPath("lsof"))
        {
            var (code, output) = await SetupConsole.RunAsync("lsof", ["-nP", $"-iTCP:{port}", "-sTCP:LISTEN", "-t"]);
            if (code == 0 && int.TryParse(output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out var pid))
                return pid;
            return null;
        }

        if (SetupConsole.OnPath("ss"))
        {
            var (code, output) = await SetupConsole.RunAsync("ss", ["-Hltnp", $"sport = :{port}"]);
            if (code == 0 && SsPid().Match(output) is { Success: true } m)
                return int.Parse(m.Groups[1].Value);
        }

        return null;
    }

    [GeneratedRegex(@"pid=(\d+)")]
    private static partial Regex SsPid();

    /// <summary>
    /// Whether a process is an OllMem HTTP API: the ollmem-api tool, or (an install
    /// built from source by the old install.sh) dotnet running OllMem.Api.dll.
    /// </summary>
    public static bool IsOllMemApi(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.ProcessName.Equals("ollmem-api", StringComparison.OrdinalIgnoreCase))
                return true;
            return p.ProcessName.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                   && CommandLine(pid)?.Contains("OllMem.Api.dll", StringComparison.Ordinal) == true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string? CommandLine(int pid)
    {
        if (OperatingSystem.IsLinux() && File.Exists($"/proc/{pid}/cmdline"))
            return File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' ');
        if (OperatingSystem.IsWindows())
            return null;
        var (code, output) = SetupConsole.RunAsync("ps", ["-o", "command=", "-p", pid.ToString()]).GetAwaiter().GetResult();
        return code == 0 ? output : null;
    }

    // ------------------------------------------------------------------ PowerShell

    private static Task<(int Code, string Output)> PowerShellAsync(string command) =>
        SetupConsole.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", command]);

    /// <summary>A value inside a single-quoted PowerShell string.</summary>
    private static string PsLiteral(string value) => value.Replace("'", "''");
}
