using System.Diagnostics;
using System.Text;

namespace OllMem.Storage.Git;

internal sealed record GitResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Success => ExitCode == 0;
}

/// <summary>
/// Minimal async wrapper around the <c>git</c> CLI. Shelling out (rather than
/// binding a native library) keeps the store dependency-free and means remote
/// access uses whatever credentials the machine's git already has — SSH keys,
/// credential helpers, <c>gh auth</c> — which is exactly what a store shared
/// across personal machines needs.
/// </summary>
internal sealed class GitCli
{
    private readonly string _workingDirectory;

    private readonly TimeSpan? _networkTimeout;

    public GitCli(string workingDirectory, TimeSpan? networkTimeout = null)
    {
        _workingDirectory = workingDirectory;
        _networkTimeout = networkTimeout;
    }

    // The commands that talk to a remote, and so can stall on it for ever. Local
    // commands are never interrupted: killing one can leave index.lock behind.
    private static bool UsesNetwork(string[] args) =>
        args is ["fetch" or "push" or "pull" or "clone" or "ls-remote", ..];

    public async Task<GitResult> RunAsync(CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = _workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        // A store must never hang a headless agent on an interactive
        // credential prompt; fail the operation and keep memory local instead.
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start 'git'. Is git installed and on PATH?");

        if (!UsesNetwork(args))
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);

            return new GitResult(process.ExitCode, await output, await error);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_networkTimeout is { } limit)
            deadline.CancelAfter(limit);

        // WaitAsync, because a helper git leaves behind can hold the pipes open
        // after git itself has gone, and a pipe read can't always be cancelled.
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            return new GitResult(
                process.ExitCode,
                await stdout.WaitAsync(deadline.Token),
                await stderr.WaitAsync(deadline.Token));
        }
        catch (OperationCanceledException)
        {
            // The transfer runs in child processes (ssh, git-remote-https), so
            // the whole tree has to go, not just git.
            Kill(process);
            ct.ThrowIfCancellationRequested();
            return new GitResult(
                TimedOutExitCode, "",
                $"git {args[0]} timed out after {_networkTimeout!.Value.TotalSeconds:0} s and was stopped");
        }
    }

    private const int TimedOutExitCode = 124;

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // It exited, or part of the tree did, while we were stopping it.
        }
    }

    public async Task<GitResult> RunCheckedAsync(CancellationToken ct, params string[] args)
    {
        var result = await RunAsync(ct, args);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed with exit code {result.ExitCode}: {result.StdErr.Trim()}");
        }

        return result;
    }
}
