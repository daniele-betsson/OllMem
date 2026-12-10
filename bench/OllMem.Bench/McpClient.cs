using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OllMem.Bench;

/// <summary>
/// A minimal MCP client over stdio: newline-delimited JSON-RPC to a spawned
/// ollmem-mcp. Calls are strictly sequential (the server runs piped calls in
/// parallel, which would make writes race reads and blur latency).
/// </summary>
public sealed class McpClient : IAsyncDisposable
{
    private readonly Process _process;
    private int _nextId;

    private McpClient(Process process) => _process = process;

    public static async Task<McpClient> StartAsync(string mcpDll, IReadOnlyDictionary<string, string> env)
    {
        var info = new ProcessStartInfo("dotnet", [mcpDll])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var (k, v) in env)
            info.Environment[k] = v;

        var process = Process.Start(info) ?? throw new InvalidOperationException("could not start ollmem-mcp");
        // Drain stderr (logs) so the pipe never fills and blocks the server.
        _ = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is not null) { }
        });

        var client = new McpClient(process);
        await client.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "ollmem-bench", ["version"] = "1" },
        });
        await client.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
        return client;
    }

    /// <summary>Call a tool; returns its text content, whether it was an error, and the wall time.</summary>
    public async Task<ToolResult> CallToolAsync(string name, object arguments)
    {
        var args = JsonSerializer.SerializeToNode(arguments)!.AsObject();
        // Leave out nulls so tool defaults apply.
        foreach (var key in args.Where(p => p.Value is null).Select(p => p.Key).ToList())
            args.Remove(key);

        var watch = Stopwatch.StartNew();
        var response = await RequestAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = args });
        watch.Stop();

        var result = response["result"] ?? throw new InvalidOperationException($"{name}: {response["error"]}");
        var text = result["content"]?[0]?["text"]?.GetValue<string>() ?? "";
        return new ToolResult(text, result["isError"]?.GetValue<bool>() == true, watch.Elapsed.TotalMilliseconds);
    }

    private async Task<JsonNode> RequestAsync(string method, JsonObject @params)
    {
        var id = Interlocked.Increment(ref _nextId);
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params });

        while (true)
        {
            var line = await _process.StandardOutput.ReadLineAsync()
                       ?? throw new InvalidOperationException("ollmem-mcp exited");
            if (line.Length == 0 || line[0] != '{')
                continue;
            var message = JsonNode.Parse(line)!;
            if (message["id"]?.GetValue<int>() == id)
                return message;
        }
    }

    private async Task SendAsync(JsonObject message)
    {
        await _process.StandardInput.WriteLineAsync(message.ToJsonString());
        await _process.StandardInput.FlushAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _process.StandardInput.Close();
        if (!_process.WaitForExit(5000))
            _process.Kill(entireProcessTree: true);
        await Task.CompletedTask;
        _process.Dispose();
    }
}

public readonly record struct ToolResult(string Text, bool IsError, double Milliseconds)
{
    public JsonNode Json => JsonNode.Parse(Text)!;
}
