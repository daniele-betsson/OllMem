namespace OllMem.Core.Configuration;

/// <summary>
/// Loads <c>ollmem.env</c> (written by <c>install.sh</c> or <c>ollmem-mcp setup</c>)
/// into the process environment, so <c>ollmem-mcp</c> and <c>ollmem-api</c> find
/// their configuration when they start directly, e.g. as a .NET global tool,
/// rather than through a launcher script that sources the file first.
/// </summary>
/// <remarks>
/// A variable that is already set wins over the file, so a launcher that sourced
/// the file, or an explicit override, behaves exactly as before. The file is
/// <c>$OLLMEM_ENV_FILE</c> if set, else <c>$OLLMEM_HOME/ollmem.env</c>, else
/// <c>~/.ollmem/ollmem.env</c>. Lines are <c>KEY=value</c>, <c>KEY='value'</c> or
/// <c>KEY="value"</c>; blank lines and <c>#</c> comments are skipped.
/// </remarks>
public static class OllMemEnvFile
{
    public const string FileName = "ollmem.env";

    /// <summary>The OllMem home folder: <c>$OLLMEM_HOME</c>, else <c>~/.ollmem</c>.</summary>
    public static string HomeDirectory() =>
        Environment.GetEnvironmentVariable("OLLMEM_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollmem");

    /// <summary>The env file this process reads.</summary>
    public static string DefaultPath() =>
        Environment.GetEnvironmentVariable("OLLMEM_ENV_FILE") is { Length: > 0 } file
            ? file
            : Path.Combine(HomeDirectory(), FileName);

    /// <summary>
    /// Sets every variable in the file that the environment doesn't have yet.
    /// Returns the number of variables set; 0 when the file doesn't exist.
    /// </summary>
    public static int Load(string? path = null)
    {
        path ??= DefaultPath();
        if (!File.Exists(path))
            return 0;

        var set = 0;
        foreach (var (key, value) in Parse(File.ReadAllLines(path)))
        {
            if (Environment.GetEnvironmentVariable(key) is not null)
                continue;
            Environment.SetEnvironmentVariable(key, value);
            set++;
        }

        return set;
    }

    /// <summary>The variables a file's lines define, in order (a later line wins on read).</summary>
    public static IEnumerable<(string Key, string Value)> Parse(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            if (line.StartsWith("export ", StringComparison.Ordinal))
                line = line[7..].TrimStart();

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = line[..eq].Trim();
            if (!IsName(key))
                continue;

            yield return (key, Unquote(line[(eq + 1)..]));
        }
    }

    /// <summary>A value as the file should hold it: single-quoted, shell-safe.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("'\\''", "'");
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");

        // Unquoted, as bash's printf %q writes simple values: drop escaping backslashes.
        var sb = new System.Text.StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
                i++;
            sb.Append(value[i]);
        }

        return sb.ToString();
    }

    private static bool IsName(string key) =>
        key.Length > 0
        && (char.IsAsciiLetter(key[0]) || key[0] == '_')
        && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
