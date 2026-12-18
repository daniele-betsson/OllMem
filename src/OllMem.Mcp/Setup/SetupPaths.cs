namespace OllMem.Mcp.Setup;

/// <summary>Where things live, per OS, as install.sh decides it.</summary>
internal static class SetupPaths
{
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>A leading ~ becomes the home folder (install.sh's expand_tilde).</summary>
    public static string ExpandTilde(string path) =>
        path == "~" ? Home
        : path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal) ? Path.Combine(Home, path[2..])
        : path;

    public static string DefaultPrefix => Path.Combine(Home, ".ollmem");

    private static string ConfigHome =>
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(Home, ".config");

    private static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    public static string ClaudeDesktopConfig =>
        OperatingSystem.IsWindows() ? Path.Combine(AppData, "Claude", "claude_desktop_config.json")
        : OperatingSystem.IsMacOS() ? Path.Combine(Home, "Library", "Application Support", "Claude", "claude_desktop_config.json")
        : Path.Combine(ConfigHome, "Claude", "claude_desktop_config.json");

    public static string VsCodeUserDir =>
        OperatingSystem.IsWindows() ? Path.Combine(AppData, "Code", "User")
        : OperatingSystem.IsMacOS() ? Path.Combine(Home, "Library", "Application Support", "Code", "User")
        : Path.Combine(ConfigHome, "Code", "User");

    public static string CursorMcpConfig => Path.Combine(Home, ".cursor", "mcp.json");

    public static string CopilotHome =>
        Environment.GetEnvironmentVariable("COPILOT_HOME") is { Length: > 0 } c ? c : Path.Combine(Home, ".copilot");

    public static string CopilotMcpConfig => Path.Combine(Home, ".copilot", "mcp-config.json");

    public static string GeminiConfig => Path.Combine(Home, ".gemini", "settings.json");

    public static string CodexConfig =>
        Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } c ? c : Path.Combine(Home, ".codex"), "config.toml");

    /// <summary>
    /// This tool's own executable and the arguments that start it: the global-tool
    /// launcher, or <c>dotnet OllMem.Mcp.dll</c> when run from a build.
    /// </summary>
    public static (string File, string[] Args) Self()
    {
        var process = Environment.ProcessPath ?? "ollmem-mcp";
        return Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? (process, [typeof(SetupPaths).Assembly.Location])
            : (process, []);
    }

    /// <summary>A sibling global tool (e.g. ollmem-api) next to this one, else on PATH; null when absent.</summary>
    public static string? Tool(string name)
    {
        var self = Environment.ProcessPath;
        if (self is not null && !Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(self)!, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
            if (File.Exists(sibling))
                return sibling;
        }

        return ToolOnPath(name);
    }

    /// <summary>
    /// The tool on PATH, passing over an installation's own launcher (install.sh links
    /// those into ~/.local/bin under the tools' names). Taking one for the tool would
    /// write a launcher that runs itself for ever.
    /// </summary>
    internal static string? ToolOnPath(string name, string? searchPath = null) =>
        SetupConsole.Resolve(name, IsLauncher, searchPath);

    // A launcher, or a link to one: it sits in the bin/ beside an installation's ollmem.env.
    private static bool IsLauncher(string path)
    {
        var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);
        return Path.GetDirectoryName(target) is { } bin
            && Path.GetFileName(bin).Equals("bin", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(bin) is { } prefix
            && File.Exists(Path.Combine(prefix, OllMem.Core.Configuration.OllMemEnvFile.FileName));
    }

    // ------------------------------------------------------------ per-user data

    /// <summary>
    /// OllMem's per-user data outside any installation (the list of installations):
    /// %LOCALAPPDATA%\OllMem, ~/Library/Application Support/OllMem or ~/.local/share/OllMem.
    /// </summary>
    /// <remarks>
    /// Built from <see cref="Home"/> on macOS and Linux rather than from
    /// SpecialFolder.LocalApplicationData, which on macOS asks the system for the
    /// account's home and ignores $HOME, unlike everything else setup writes.
    /// </remarks>
    public static string DataDirectory =>
        Path.Combine(
            OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : OperatingSystem.IsMacOS() ? Path.Combine(Home, "Library", "Application Support")
            : Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg ? xdg
            : Path.Combine(Home, ".local", "share"),
            "OllMem");

    private static string InstallationsFile => Path.Combine(DataDirectory, "installations");

    /// <summary>Whether an installation is there: uninstall removes its bin/ (and keeps ollmem.env).</summary>
    public static bool IsInstalled(string prefix) => Directory.Exists(Path.Combine(prefix, "bin"));

    /// <summary>Every installation on this machine that the tools serve: the ones setup recorded, and the default one.</summary>
    public static IReadOnlyList<string> Installations()
    {
        var recorded = File.Exists(InstallationsFile) ? File.ReadAllLines(InstallationsFile) : [];
        return recorded.Append(DefaultPrefix)
            .Where(p => p.Length > 0)
            .Select(p => Path.GetFullPath(p))
            .Distinct(PathComparer)
            .Where(IsInstalled)
            .ToList();
    }

    public static void RecordInstallation(string prefix) => WriteInstallations(Installations().Append(Path.GetFullPath(prefix)));

    public static void ForgetInstallation(string prefix) =>
        WriteInstallations(Installations().Where(p => !PathComparer.Equals(p, Path.GetFullPath(prefix))));

    private static void WriteInstallations(IEnumerable<string> prefixes)
    {
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllLines(InstallationsFile, prefixes.Distinct(PathComparer));
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // ------------------------------------------------------------ what belongs to an installation

    /// <summary>Whether <paramref name="path"/> is inside <paramref name="directory"/>.</summary>
    public static bool IsUnder(string path, string directory)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
            return full.StartsWith(dir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a command that starts OllMem (an MCP client's server, an agent's hook)
    /// runs the installation at <paramref name="prefix"/>: one of its launchers, or the
    /// ollmem-mcp tool itself, which reads the ollmem.env <paramref name="envFile"/> names
    /// (its OLLMEM_ENV_FILE), else the default installation's.
    /// </summary>
    public static bool RunsInstallation(string command, string? envFile, string prefix)
    {
        if (command.Length == 0)
            return false;
        if (Path.IsPathRooted(command) && IsUnder(command, prefix))
            return true;
        if (!IsTool(command))
            return false;
        return envFile is { Length: > 0 }
            ? IsUnder(envFile, prefix)
            : PathComparer.Equals(Path.GetFullPath(prefix), Path.GetFullPath(DefaultPrefix));
    }

    // The ollmem-mcp tool: a bare name, or the executable in the .NET tools folder.
    private static bool IsTool(string command)
    {
        if (!Path.GetFileNameWithoutExtension(command).Equals("ollmem-mcp", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Path.IsPathRooted(command))
            return !command.Contains('/') && !command.Contains('\\');
        var dir = Path.GetDirectoryName(Path.GetFullPath(command));
        var self = Environment.ProcessPath is { } p ? Path.GetDirectoryName(p) : null;
        return PathComparer.Equals(dir, Path.Combine(Home, ".dotnet", "tools")) || (self is not null && PathComparer.Equals(dir, self));
    }

    /// <summary>Owner-only permissions on Unix (install.sh's chmod 600 / 700).</summary>
    public static void Restrict(string path, bool executable = false)
    {
        if (OperatingSystem.IsWindows())
            return;
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (executable)
            mode |= UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(path, mode);
    }
}
