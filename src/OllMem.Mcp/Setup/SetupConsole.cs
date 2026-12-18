using System.Diagnostics;
using System.Text;

namespace OllMem.Mcp.Setup;

/// <summary>
/// The installer's terminal: the same prompts as install.sh (ask, ask_secret,
/// confirm, choose), each honouring <c>--yes</c> by taking its default.
/// </summary>
internal sealed class SetupConsole(bool nonInteractive)
{
    private readonly bool _color = !Console.IsOutputRedirected;

    public bool NonInteractive { get; } = nonInteractive;

    private string Bold => _color ? "\u001b[1m" : "";
    private string Dim => _color ? "\u001b[2m" : "";
    private string Red => _color ? "\u001b[31m" : "";
    private string Green => _color ? "\u001b[32m" : "";
    private string Yellow => _color ? "\u001b[33m" : "";
    private string Reset => _color ? "\u001b[0m" : "";

    public void Line(string text = "") => Console.WriteLine(text);
    public void Info(string text) => Console.WriteLine($"{Green}==>{Reset} {text}");
    public void Note(string text) => Console.WriteLine($"    {Dim}{text}{Reset}");
    public void Warn(string text) => Console.WriteLine($"{Yellow}warning:{Reset} {text}");
    public void Heading(string text) => Console.WriteLine($"\n{Bold}{text}{Reset}");
    public string Emphasis(string text) => $"{Bold}{text}{Reset}";

    /// <summary>Stops the installer with an error, as install.sh's <c>die</c>.</summary>
    public SetupAbortedException Die(string text)
    {
        Console.Error.WriteLine($"{Red}error:{Reset} {text}");
        return new SetupAbortedException(text);
    }

    public string Ask(string prompt, string defaultValue = "")
    {
        if (NonInteractive)
            return defaultValue;
        Console.Write(defaultValue.Length > 0 ? $"{Bold}{prompt}{Reset} [{defaultValue}]: " : $"{Bold}{prompt}{Reset}: ");
        var answer = Console.ReadLine();
        return string.IsNullOrEmpty(answer) ? defaultValue : answer;
    }

    public string AskSecret(string prompt)
    {
        if (NonInteractive)
            return "";
        Console.Write($"{Bold}{prompt}{Reset}: ");
        var sb = new StringBuilder();
        if (Console.IsInputRedirected)
        {
            sb.Append(Console.ReadLine());
        }
        else
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                    break;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length > 0)
                        sb.Length--;
                    continue;
                }

                if (!char.IsControl(key.KeyChar))
                    sb.Append(key.KeyChar);
            }
        }

        Console.WriteLine();
        return sb.ToString();
    }

    public bool Confirm(string prompt, bool defaultYes = true)
    {
        if (NonInteractive)
            return defaultYes;
        Console.Write($"{Bold}{prompt}{Reset} [{(defaultYes ? "Y/n" : "y/N")}]: ");
        var answer = Console.ReadLine();
        if (string.IsNullOrEmpty(answer))
            return defaultYes;
        return answer[0] is 'y' or 'Y';
    }

    /// <summary>A numbered menu; returns the 1-based choice. Under --yes every menu must have a flag preset.</summary>
    public int Choose(string title, IReadOnlyList<string> options, int defaultOption = 1)
    {
        if (NonInteractive)
            throw Die($"internal: '{title}' has no flag preset — this is a bug");
        Console.WriteLine();
        Console.WriteLine($"{Bold}{title}{Reset}");
        for (var i = 0; i < options.Count; i++)
            Console.WriteLine($"  {i + 1}) {options[i]}");
        while (true)
        {
            Console.Write($"{Bold}Choose [1-{options.Count}]{Reset} [{defaultOption}]: ");
            var answer = Console.ReadLine();
            if (string.IsNullOrEmpty(answer))
                return defaultOption;
            if (int.TryParse(answer, out var n) && n >= 1 && n <= options.Count)
                return n;
            Warn($"please enter a number between 1 and {options.Count}");
        }
    }

    // ------------------------------------------------------------- processes

    /// <summary>Whether a command is on PATH (install.sh's <c>command -v</c>).</summary>
    public static bool OnPath(string name) => Resolve(name) is not null;

    /// <summary>A command's full path on PATH, or null. Passes over matches <paramref name="skip"/> accepts.</summary>
    public static string? Resolve(string name, Func<string, bool>? skip = null, string? searchPath = null)
    {
        if (Path.IsPathRooted(name))
            return File.Exists(name) ? name : null;
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var dir in (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions)
            {
                var candidate = Path.Combine(dir.Trim('"'), name + ext.ToLowerInvariant());
                if (File.Exists(candidate) && skip?.Invoke(candidate) != true)
                    return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Runs a command. Captured runs return its output; others share the console.
    /// stdin is never inherited (an MCP client's pipe must not leak into children).
    /// </summary>
    public static async Task<(int Code, string Output)> RunAsync(
        string file, IEnumerable<string> args, bool capture = true, int timeoutSeconds = 600,
        string? workingDirectory = null, IDictionary<string, string>? environment = null, bool inheritInput = false)
    {
        var info = new ProcessStartInfo(Resolve(file) ?? file)
        {
            RedirectStandardInput = !inheritInput,
            RedirectStandardOutput = capture,
            RedirectStandardError = capture,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var a in args)
            info.ArgumentList.Add(a);
        if (environment is not null)
        {
            foreach (var (k, v) in environment)
                info.Environment[k] = v;
        }

        Process p;
        try
        {
            p = Process.Start(info)!;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (127, $"{file}: {ex.Message}");
        }

        using (p)
        {
            if (!inheritInput)
                p.StandardInput.Close();
            var stdout = capture ? p.StandardOutput.ReadToEndAsync() : Task.FromResult("");
            var stderr = capture ? p.StandardError.ReadToEndAsync() : Task.FromResult("");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (124, "timed out");
            }

            return (p.ExitCode, await stdout + await stderr);
        }
    }
}

/// <summary>The installer stopped on purpose (install.sh's <c>die</c>); the message is already printed.</summary>
internal sealed class SetupAbortedException(string message) : Exception(message);
