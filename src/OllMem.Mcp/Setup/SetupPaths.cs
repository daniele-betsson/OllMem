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

        return SetupConsole.Resolve(name);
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
