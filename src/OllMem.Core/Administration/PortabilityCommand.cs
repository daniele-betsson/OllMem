using System.Text.Json;
using OllMem.Core.Abstractions;
using OllMem.Core.Portability;

namespace OllMem.Core.Administration;

/// <summary>
/// <c>ollmem-mcp export|import|keygen</c>: move memory between machines and
/// backends as a signed bundle (see <see cref="BundleFile"/>). <c>migrate</c>
/// is the two together, from one store straight into another, and lives in
/// the MCP host because it opens two stores.
/// </summary>
public sealed class PortabilityCommand(IMemoryEngine engine, ISignatureScheme scheme, TextWriter output, TextWriter error)
{
    public const string Usage = """
        ollmem-mcp export [--owner ID]... [--no-linked] [--out FILE] [--key-file FILE]
            Write a signed bundle of the store (or of the given owners and, unless
            --no-linked, the owners linked to them) to FILE, or to stdout.
        ollmem-mcp import FILE [--dry-run] [--expect-key HEX] [--as-candidates] [--reembed]
            Merge a bundle into the store. A memory forgotten here never comes
            back, trust is never raised, and the later edit wins.
        ollmem-mcp migrate --from SPEC --to SPEC [--dry-run] [--reembed]
            Copy one store into another; SPEC is sqlite:PATH, git:PATH or
            firestore:PROJECT[/DATABASE].
        ollmem-mcp keygen
            Print a new Ed25519 key pair as JSON, for --key-file and --expect-key.
        """;

    public async Task<int> RunAsync(string mode, string[] args, CancellationToken ct = default)
    {
        try
        {
            return mode switch
            {
                "export" => await ExportAsync(args, ct),
                "import" => await ImportAsync(args, ct),
                "keygen" => KeyGen(),
                _ => Fail($"unknown command '{mode}'"),
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException or JsonException)
        {
            return Fail(ex.Message);
        }
    }

    private async Task<int> ExportAsync(string[] args, CancellationToken ct)
    {
        var owners = new List<string>();
        string? outPath = null, keyFile = null;
        var linked = true;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--owner": owners.Add(Value(args, ref i)); break;
                case "--no-linked": linked = false; break;
                case "--out": outPath = Value(args, ref i); break;
                case "--key-file": keyFile = Value(args, ref i); break;
                default: return Fail($"export: unexpected argument '{args[i]}'");
            }
        }

        var (pub, priv) = keyFile is null ? (null, null) : ReadKeyFile(keyFile);
        var bundle = await engine.ExportAsync(owners, linked, ct);
        var (json, publicKey) = BundleFile.Write(bundle, scheme, priv, pub);

        if (outPath is null)
            await output.WriteLineAsync(json);
        else
            await File.WriteAllTextAsync(outPath, json, ct);

        // Progress goes to stderr so stdout stays a clean bundle.
        await error.WriteLineAsync(
            $"exported {bundle.Memories.Count} memories, {bundle.OwnerLinks.Count} owner links and " +
            $"{bundle.Suppressions.Count} suppressions{(outPath is null ? "" : $" to {outPath}")}");
        await error.WriteLineAsync($"signed by {publicKey}{(keyFile is null ? " (one-off key)" : "")}");
        await error.WriteLineAsync("the bundle holds memory text in plaintext: keep it private");
        return 0;
    }

    private async Task<int> ImportAsync(string[] args, CancellationToken ct)
    {
        string? path = null, expectKey = null;
        bool dryRun = false, asCandidates = false, reembed = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dry-run": dryRun = true; break;
                case "--as-candidates": asCandidates = true; break;
                case "--reembed": reembed = true; break;
                case "--expect-key": expectKey = Value(args, ref i); break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal) || path is not null)
                        return Fail($"import: unexpected argument '{args[i]}'");
                    path = args[i];
                    break;
            }
        }

        if (path is null)
            return Fail("import: give the bundle file (or - for stdin)");

        var json = path == "-" ? await Console.In.ReadToEndAsync(ct) : await File.ReadAllTextAsync(path, ct);
        var (bundle, signer) = BundleFile.Read(json, scheme, expectKey);
        await output.WriteLineAsync($"bundle of {bundle.Memories.Count} memories from {bundle.CreatedAt:u}, signed by {signer}");

        var result = await engine.ImportAsync(bundle, new ImportOptions(dryRun, asCandidates, reembed), ct);
        await output.WriteLineAsync(Describe(result));
        return 0;
    }

    private int KeyGen()
    {
        var (pub, priv) = scheme.GenerateKeyPair();
        output.WriteLine(JsonSerializer.Serialize(new { publicKeyHex = pub, privateKeyHex = priv }));
        return 0;
    }

    /// <summary>A one-line summary of an import, shared with <c>migrate</c>.</summary>
    public static string Describe(ImportResult r) =>
        $"{(r.DryRun ? "would import" : "imported")}: {r.Created} new, {r.Updated} updated, {r.Unchanged} unchanged, " +
        $"{r.Erased} erased, {r.SkippedForgotten} kept forgotten, {r.SkippedOtherOwners} skipped (other owner), " +
        $"{r.Reembedded} re-embedded, {r.Superseded} superseded, {r.OwnerLinksAdded} owner links, " +
        $"{r.SuppressionsAdded} suppressions";

    private static (string Public, string Private) ReadKeyFile(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        return root.TryGetProperty("publicKeyHex", out var pub) && root.TryGetProperty("privateKeyHex", out var priv)
            ? (pub.GetString()!, priv.GetString()!)
            : throw new InvalidDataException(
                $"{path} must hold {{\"publicKeyHex\": ..., \"privateKeyHex\": ...}} (see ollmem-mcp keygen)");
    }

    private static string Value(string[] args, ref int i) =>
        ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");

    private int Fail(string message)
    {
        error.WriteLine($"ollmem-mcp: {message}");
        error.WriteLine(Usage);
        return 2;
    }
}
