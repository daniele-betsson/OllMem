namespace OllMem.Mcp.Setup;

/// <summary>
/// Starts the HTTP API at login: a systemd user service (Linux), a launchd agent
/// (macOS) or a per-user scheduled task (Windows) — and takes it away again.
/// </summary>
internal sealed class ApiService(SetupConsole ui)
{
    private const string WindowsTask = "OllMem API";

    private static string SystemdUnit =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(SetupPaths.Home, ".config"),
            "systemd", "user", "ollmem-api.service");

    private static string LaunchdPlist => Path.Combine(SetupPaths.Home, "Library", "LaunchAgents", "com.ollmem.api.plist");

    /// <summary>Installs and starts the service; returns the summary line.</summary>
    public async Task<string> InstallAsync(string prefix, string apiLauncher)
    {
        if (OperatingSystem.IsWindows())
            return await InstallWindowsTaskAsync(prefix, apiLauncher);

        if (OperatingSystem.IsLinux() && SetupConsole.OnPath("systemctl"))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SystemdUnit)!);
            await File.WriteAllTextAsync(SystemdUnit, $"""
                [Unit]
                Description=OllMem memory HTTP API
                After=network-online.target

                [Service]
                ExecStart={apiLauncher}
                Restart=on-failure
                RestartSec=5

                [Install]
                WantedBy=default.target

                """);
            if ((await SetupConsole.RunAsync("systemctl", ["--user", "daemon-reload"])).Code == 0
                && (await SetupConsole.RunAsync("systemctl", ["--user", "enable", "--now", "ollmem-api"])).Code == 0)
            {
                ui.Note("manage it with: systemctl --user status|stop|restart ollmem-api");
                ui.Note($"to keep it running while logged out: loginctl enable-linger {Environment.UserName}");
                return "systemd user service 'ollmem-api' (enabled + started)";
            }

            ui.Warn("wrote the systemd unit but could not enable it; run: systemctl --user enable --now ollmem-api");
            return $"unit written to {SystemdUnit} (could not enable — no user session?)";
        }

        if (OperatingSystem.IsMacOS())
        {
            var logs = Directory.CreateDirectory(Path.Combine(prefix, "logs")).FullName;
            Directory.CreateDirectory(Path.GetDirectoryName(LaunchdPlist)!);
            await File.WriteAllTextAsync(LaunchdPlist, $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0">
                <dict>
                  <key>Label</key><string>com.ollmem.api</string>
                  <key>ProgramArguments</key><array><string>{apiLauncher}</string></array>
                  <key>RunAtLoad</key><true/>
                  <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
                  <key>StandardOutPath</key><string>{logs}/api.log</string>
                  <key>StandardErrorPath</key><string>{logs}/api.log</string>
                </dict>
                </plist>

                """);
            await SetupConsole.RunAsync("launchctl", ["unload", LaunchdPlist]);
            if ((await SetupConsole.RunAsync("launchctl", ["load", "-w", LaunchdPlist])).Code == 0)
                return $"launchd agent com.ollmem.api (loaded; logs in {logs}/api.log)";
            ui.Warn("wrote the launchd plist but could not load it");
            return $"plist written to {LaunchdPlist} (could not load — run: launchctl load -w {LaunchdPlist})";
        }

        ui.Warn("no supported service manager found (systemd/launchd) — start the API manually");
        return "not installed";
    }

    /// <summary>
    /// A per-user scheduled task at logon (no admin), running the API launcher
    /// under a headless console so no window shows, logging to the logs folder.
    /// </summary>
    private async Task<string> InstallWindowsTaskAsync(string prefix, string apiLauncher)
    {
        var logs = Directory.CreateDirectory(Path.Combine(prefix, "logs")).FullName;
        var script = Path.Combine(prefix, "bin", "start-ollmem-api.cmd");
        await File.WriteAllTextAsync(script,
            "@echo off\r\n" +
            "rem Starts the OllMem HTTP API at logon, logging to logs\\api.log. Written by ollmem-mcp setup.\r\n" +
            $"call \"{apiLauncher}\" >> \"{Path.Combine(logs, "api.log")}\" 2>&1\r\n");

        var ps =
            "$ErrorActionPreference = 'Stop'; " +
            $"$a = New-ScheduledTaskAction -Execute 'conhost.exe' -Argument '--headless \"{script.Replace("'", "''")}\"'; " +
            "$t = New-ScheduledTaskTrigger -AtLogOn -User \"$env:USERDOMAIN\\$env:USERNAME\"; " +
            "$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1); " +
            $"Register-ScheduledTask -TaskName '{WindowsTask}' -Action $a -Trigger $t -Settings $s -Force | Out-Null; " +
            $"Start-ScheduledTask -TaskName '{WindowsTask}'";
        var (code, output) = await SetupConsole.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", ps]);
        if (code == 0)
        {
            ui.Note($"manage it in Task Scheduler, or: Start-ScheduledTask / Stop-ScheduledTask -TaskName '{WindowsTask}'");
            return $"scheduled task '{WindowsTask}' (at logon, started; logs in {Path.Combine(logs, "api.log")})";
        }

        ui.Warn($"could not register the scheduled task: {output.Trim()}");
        return $"not installed (start it yourself: {script})";
    }

    /// <summary>Stops and removes whichever service install created.</summary>
    public async Task RemoveAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            await SetupConsole.RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command",
                $"Stop-ScheduledTask -TaskName '{WindowsTask}' -ErrorAction SilentlyContinue; " +
                $"Unregister-ScheduledTask -TaskName '{WindowsTask}' -Confirm:$false -ErrorAction SilentlyContinue; " +
                "Get-Process ollmem-api -ErrorAction SilentlyContinue | Stop-Process -Force"]);
            return;
        }

        if (SetupConsole.OnPath("systemctl"))
        {
            await SetupConsole.RunAsync("systemctl", ["--user", "disable", "--now", "ollmem-api"]);
            File.Delete(SystemdUnit);
            await SetupConsole.RunAsync("systemctl", ["--user", "daemon-reload"]);
        }

        if (OperatingSystem.IsMacOS())
        {
            await SetupConsole.RunAsync("launchctl", ["unload", LaunchdPlist]);
            File.Delete(LaunchdPlist);
        }
    }
}
