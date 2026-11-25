using OllMem.Core.Abstractions;
using OllMem.Core.Domain;

namespace OllMem.Core.Administration;

/// <summary>
/// The person-only side of trust: list candidates, and confirm, reject or
/// restore memories. It is deliberately not an MCP tool or an API endpoint, so
/// an agent can't promote its own conclusions. Every change needs an
/// interactive terminal and a typed confirmation.
/// </summary>
/// <remarks>
/// The terminal check stops an agent's ordinary tool call, which runs without
/// one. It is not a security boundary against an agent that deliberately fakes
/// a terminal from a shell it has been given; the client's permission prompt is
/// what stands in the way of that.
/// </remarks>
public sealed class TrustCommand(
    IMemoryEngine engine, IVectorStore store, TextReader input, TextWriter output, bool interactive)
{
    private const int SuffixLength = 6;

    public const string Usage = """
        Usage: ollmem-mcp trust <command>

          list [--owner <owner>] [--rejected]   Unconfirmed candidates (or rejected memories)
          confirm <id>                          Confirm one candidate
          confirm-all --owner <owner>           Confirm every current candidate of an owner
          reject <id> --reason <text>           Judge a memory wrong; it leaves recall
          restore <id>                          Undo a rejection

        Changes need an interactive terminal: you are asked to type part of the id to confirm.
        """;

    public async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken ct = default)
    {
        if (args.Count == 0 || args[0] is "-h" or "--help" or "help")
        {
            await output.WriteLineAsync(Usage);
            return args.Count == 0 ? 2 : 0;
        }

        try
        {
            return args[0] switch
            {
                "list" => await ListAsync(args, ct),
                "confirm" => await ChangeOneAsync(args, "confirm", (id, _) => engine.ConfirmAsync(id, ct), ct),
                "reject" => await RejectAsync(args, ct),
                "restore" => await ChangeOneAsync(args, "restore", (id, _) => engine.RestoreAsync(id, ct), ct),
                "confirm-all" => await ConfirmAllAsync(args, ct),
                _ => await UnknownAsync(args[0]),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            await output.WriteLineAsync($"error: {ex.Message}");
            return 1;
        }
    }

    private async Task<int> UnknownAsync(string command)
    {
        await output.WriteLineAsync($"Unknown trust command '{command}'.\n\n{Usage}");
        return 2;
    }

    private async Task<int> ListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var owner = Option(args, "--owner");
        var trust = args.Contains("--rejected") ? MemoryTrust.Rejected : MemoryTrust.Candidate;
        if (trust == MemoryTrust.Rejected && owner is null)
            throw new ArgumentException("listing rejected memories needs --owner.");

        var nodes = await engine.ListByTrustAsync(trust, owner, ct);
        if (nodes.Count == 0)
        {
            await output.WriteLineAsync(trust == MemoryTrust.Candidate ? "No unconfirmed candidates." : "No rejected memories.");
            return 0;
        }

        foreach (var node in nodes)
            await WriteMemoryAsync(node);
        await output.WriteLineAsync($"{nodes.Count} {(trust == MemoryTrust.Candidate ? "candidate(s)" : "rejected")}.");
        return 0;
    }

    private async Task<int> RejectAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var reason = Option(args, "--reason");
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("reject needs --reason <text>.");
        return await ChangeOneAsync(args, "reject", (id, _) => engine.RejectAsync(id, reason, ct), ct);
    }

    private async Task<int> ChangeOneAsync(
        IReadOnlyList<string> args,
        string verb,
        Func<Guid, CancellationToken, ValueTask<MemoryNode?>> change,
        CancellationToken ct)
    {
        if (args.Count < 2 || !Guid.TryParse(args[1], out var id))
            throw new ArgumentException($"{verb} needs a memory id (a GUID).");
        if (!await RequireTerminalAsync())
            return 3;

        // Show what is about to change, so the person confirms the memory and not just an id.
        var preview = await store.GetAsync(id, ct);
        if (preview is null || preview.Status == MemoryStatus.Forgotten)
        {
            await output.WriteLineAsync($"No memory {id} (or it was forgotten).");
            return 1;
        }

        await WriteMemoryAsync(preview);

        var suffix = id.ToString("N")[^SuffixLength..];
        await output.WriteAsync($"Type the last {SuffixLength} characters of the id ({id}) to {verb} it: ");
        await output.FlushAsync(ct);
        var typed = (await input.ReadLineAsync(ct))?.Trim();
        if (!string.Equals(typed, suffix, StringComparison.OrdinalIgnoreCase))
        {
            await output.WriteLineAsync("Not confirmed; nothing changed.");
            return 4;
        }

        var node = await change(id, ct);
        if (node is null)
        {
            await output.WriteLineAsync($"No memory {id} (or it was forgotten).");
            return 1;
        }

        await output.WriteLineAsync($"Done: {id} is now {node.Trust} ({node.Status}).");
        return 0;
    }

    private async Task<int> ConfirmAllAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var owner = Option(args, "--owner") ?? throw new ArgumentException("confirm-all needs --owner <owner>.");
        if (!await RequireTerminalAsync())
            return 3;

        var candidates = (await engine.ListByTrustAsync(MemoryTrust.Candidate, owner, ct))
            .Where(n => n.Status.IsCurrent())
            .ToList();
        if (candidates.Count == 0)
        {
            await output.WriteLineAsync("No unconfirmed candidates.");
            return 0;
        }

        foreach (var node in candidates)
            await WriteMemoryAsync(node);
        await output.WriteAsync($"Type {candidates.Count} to confirm all {candidates.Count} of them: ");
        await output.FlushAsync(ct);
        var typed = (await input.ReadLineAsync(ct))?.Trim();
        if (typed != candidates.Count.ToString())
        {
            await output.WriteLineAsync("Not confirmed; nothing changed.");
            return 4;
        }

        foreach (var node in candidates)
            await engine.ConfirmAsync(node.Id, ct);
        await output.WriteLineAsync($"Confirmed {candidates.Count} memories.");
        return 0;
    }

    private async Task<bool> RequireTerminalAsync()
    {
        if (interactive)
            return true;

        await output.WriteLineAsync(
            "Refusing: trust changes need an interactive terminal, so a person makes them. " +
            "Run this command yourself in a terminal.");
        return false;
    }

    private async Task WriteMemoryAsync(MemoryNode node)
    {
        await output.WriteLineAsync($"{node.Id}  {node.Namespace.Key}  {node.Provenance}/{node.Trust}  {node.Status}");
        await output.WriteLineAsync($"    {node.Statement}");
    }

    private static string? Option(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == name)
                return args[i + 1];
        }

        return null;
    }
}
