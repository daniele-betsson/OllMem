using System.Diagnostics;
using OllMem.Core.Domain;
using OllMem.Core.Embeddings;
using OllMem.Core.Engine;
using OllMem.Core.Extraction;
using OllMem.Core.Retrieval;
using OllMem.Core.Security;
using OllMem.Storage.Git;

namespace OllMem.Core.Tests;

/// <summary>
/// A remote that stops answering. Real git, with <c>core.sshCommand</c> pointed
/// at a command that sleeps, so fetch or push hang in a child process exactly as
/// they do when a connection stalls.
/// </summary>
public sealed class GitNetworkTimeoutTests : IAsyncLifetime
{
    private const string HungUrl = "git@hung.invalid:memory.git";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"ollmem-git-timeout-{Guid.NewGuid():N}");

    private readonly AesGcmPayloadCipher _cipher = AesGcmPayloadCipher.CreateEphemeral();
    private readonly List<GitStoreContext> _contexts = [];
    private readonly Namespace _ns = new("owner", MemoryScope.User, "u1");

    private string PidFile => Path.Combine(_root, "hung.pids");

    [Fact]
    public async Task A_hung_push_is_stopped_and_the_next_sync_catches_up()
    {
        var remote = CreateBareRemote();
        var ctx = NewContext("a", remote, timeoutSeconds: 2);
        var engine = NewEngine(ctx);
        HangPush(ctx.Root);
        await engine.RememberAsync(_ns, "User lives in Lisbon");

        Assert.False(await ctx.SyncAsync().AsTask().WaitAsync(Patience));
        await AssertHungProcessesStopped();

        RunGit(ctx.Root, "config", "--unset", "remote.origin.pushurl");
        Assert.True(await ctx.SyncAsync().AsTask().WaitAsync(Patience));

        var other = NewEngine(NewContext("b", remote));
        Assert.NotEmpty(await other.RecallAsync(_ns, "where does the user live", topK: 3));
    }

    [Fact]
    public async Task Memory_stays_usable_during_a_hung_push_and_cancelling_stops_git()
    {
        var ctx = NewContext("a", CreateBareRemote(), timeoutSeconds: 0);
        var engine = NewEngine(ctx);
        HangPush(ctx.Root);
        await engine.RememberAsync(_ns, "User lives in Lisbon");

        using var cancel = new CancellationTokenSource();
        var sync = ctx.SyncAsync(cancel.Token).AsTask();
        await WaitForHungProcess();

        await engine.RememberAsync(_ns, "User likes surfing").AsTask().WaitAsync(Patience);
        Assert.NotEmpty(await engine.RecallAsync(_ns, "surfing", topK: 3).AsTask().WaitAsync(Patience));
        Assert.False(sync.IsCompleted);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync.WaitAsync(Patience));
        await AssertHungProcessesStopped();

        RunGit(ctx.Root, "config", "--unset", "remote.origin.pushurl");
    }

    [Fact]
    public async Task Opening_the_store_does_not_wait_out_a_hung_fetch()
    {
        var path = Path.Combine(_root, "slow");
        Directory.CreateDirectory(path);
        RunGit(path, "init", "--initial-branch", "main");
        HangSsh(path);

        var watch = Stopwatch.StartNew();
        var ctx = await Task.Run(() => NewContext("slow", HungUrl, timeoutSeconds: 15, startupWaitSeconds: 1))
            .WaitAsync(Patience);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"opening took {watch.Elapsed}");
        await NewEngine(ctx).RememberAsync(_ns, "User lives in Lisbon").AsTask().WaitAsync(Patience);

        // Leave nothing for the final sync on dispose to hang on.
        RunGit(path, "config", "--unset", "core.sshCommand");
    }

    private void HangPush(string repo)
    {
        RunGit(repo, "config", "remote.origin.pushurl", HungUrl);
        HangSsh(repo);
    }

    private void HangSsh(string repo)
    {
        var pids = PidFile.Replace('\\', '/');
        RunGit(repo, "config", "ssh.variant", "simple");
        RunGit(repo, "config", "core.sshCommand", $"sh -c 'echo $$ >> \"{pids}\"; exec sleep 60' hung-ssh");
    }

    private async Task WaitForHungProcess()
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(PidFile) || !File.ReadAllText(PidFile).EndsWith('\n'))
        {
            Assert.True(watch.Elapsed < Patience, "the hung command never started");
            await Task.Delay(50);
        }
    }

    private async Task AssertHungProcessesStopped()
    {
        await WaitForHungProcess();
        foreach (var pid in File.ReadAllLines(PidFile).Select(int.Parse))
        {
            var watch = Stopwatch.StartNew();
            while (IsRunning(pid))
            {
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"process {pid} is still running");
                await Task.Delay(50);
            }
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private string CreateBareRemote()
    {
        var remote = Path.Combine(_root, "remote.git");
        Directory.CreateDirectory(remote);
        RunGit(remote, "init", "--bare", "--initial-branch", "main");
        return remote;
    }

    private GitStoreContext NewContext(
        string name, string remote, int timeoutSeconds = 120, int startupWaitSeconds = 30)
    {
        var ctx = new GitStoreContext(new GitStoreOptions
        {
            Path = Path.Combine(_root, name),
            RemoteUrl = remote,
            CommitDebounceMs = 0,
            SyncIntervalSeconds = 0,
            NetworkTimeoutSeconds = timeoutSeconds,
            StartupSyncWaitSeconds = startupWaitSeconds,
        });
        _contexts.Add(ctx);
        return ctx;
    }

    private OllMemMemoryEngine NewEngine(GitStoreContext ctx)
    {
        var hybrid = new GitHybridStore(ctx);
        return new OllMemMemoryEngine(
            new HashingEmbeddingService(256),
            hybrid,
            hybrid,
            new GitBlobStore(ctx),
            _cipher,
            new SoftDecayScorer(),
            new RuleBasedFactExtractor(),
            new GitAuditLog(ctx),
            clock: null,
            ownerLinks: new GitOwnerLinkStore(ctx),
            suppressions: new GitSuppressionStore(ctx));
    }

    private static void RunGit(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var ctx in _contexts)
            await ctx.DisposeAsync();

        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // best effort
        }
    }
}
