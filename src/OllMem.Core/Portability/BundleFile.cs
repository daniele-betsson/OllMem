using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using OllMem.Core.Abstractions;

namespace OllMem.Core.Portability;

/// <summary>
/// Reads and writes a <see cref="MemoryBundle"/> as a signed JSON file:
/// <code>
/// { "format": "ollmem-bundle", "version": 1,
///   "payload": { ...the bundle... },
///   "signature": { "algorithm": "ed25519", "publicKey": "...", "value": "..." } }
/// </code>
/// The signature covers the payload in compact form. Every file is signed:
/// with the caller's key when given, otherwise with a one-off key whose
/// public half is in the file, which still proves the file wasn't altered;
/// an importer that pins the expected public key also proves who wrote it.
/// </summary>
public static class BundleFile
{
    public const string Format = "ollmem-bundle";
    public const int Version = 1;

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web)
    {
        // The same encoder on both sides keeps the signed bytes stable.
        Encoder = JavaScriptEncoder.Default,
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions FileJson = new(PayloadJson) { WriteIndented = true };

    /// <summary>Serialise and sign. Returns the file text and the public key that verifies it.</summary>
    public static (string Json, string PublicKeyHex) Write(
        MemoryBundle bundle, ISignatureScheme scheme, string? privateKeyHex = null, string? publicKeyHex = null)
    {
        if (privateKeyHex is null)
            (publicKeyHex, privateKeyHex) = scheme.GenerateKeyPair();
        else if (publicKeyHex is null)
            throw new ArgumentException("A signing key needs its public key.", nameof(publicKeyHex));

        var payload = JsonSerializer.SerializeToNode(bundle, PayloadJson)!;
        var signature = scheme.Sign(privateKeyHex, Canonical(payload));

        var file = new JsonObject
        {
            ["format"] = Format,
            ["version"] = Version,
            ["payload"] = payload,
            ["signature"] = new JsonObject
            {
                ["algorithm"] = "ed25519",
                ["publicKey"] = publicKeyHex,
                ["value"] = signature,
            },
        };

        return (file.ToJsonString(FileJson), publicKeyHex!);
    }

    /// <summary>
    /// Parse and verify. Throws <see cref="InvalidDataException"/> when the
    /// file isn't a bundle, the signature doesn't verify, or it was signed by
    /// a key other than <paramref name="expectedPublicKeyHex"/>.
    /// </summary>
    public static (MemoryBundle Bundle, string PublicKeyHex) Read(
        string json, ISignatureScheme scheme, string? expectedPublicKeyHex = null)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Not a bundle: {ex.Message}", ex);
        }

        if (root?["format"]?.GetValue<string>() != Format)
            throw new InvalidDataException("Not an OllMem bundle (format is not 'ollmem-bundle').");
        if (root["version"]?.GetValue<int>() is not Version)
            throw new InvalidDataException($"Unsupported bundle version; this build reads version {Version}.");

        var payload = root["payload"] ?? throw new InvalidDataException("The bundle has no payload.");
        var publicKey = root["signature"]?["publicKey"]?.GetValue<string>();
        var value = root["signature"]?["value"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(publicKey) || string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException("The bundle is not signed.");

        if (expectedPublicKeyHex is not null
            && !string.Equals(publicKey, expectedPublicKeyHex.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The bundle was signed by a different key than the one expected.");

        bool verified;
        try
        {
            verified = scheme.Verify(publicKey, Canonical(payload), value);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException)
        {
            verified = false;
        }

        if (!verified)
            throw new InvalidDataException("The bundle's signature does not verify: it was altered or damaged.");

        var bundle = payload.Deserialize<MemoryBundle>(PayloadJson)
                     ?? throw new InvalidDataException("The bundle payload is empty.");
        return (bundle, publicKey.ToLowerInvariant());
    }

    private static byte[] Canonical(JsonNode payload) => Encoding.UTF8.GetBytes(payload.ToJsonString(PayloadJson));
}
