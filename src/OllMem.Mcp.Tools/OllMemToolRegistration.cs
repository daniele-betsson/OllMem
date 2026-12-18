using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;

namespace OllMem.Mcp;

/// <summary>Registers the ollmem_* tools the same way for the stdio server and the HTTP endpoint.</summary>
public static class OllMemToolRegistration
{
    /// <summary>
    /// Add the tools, and a check that names any required argument a call left
    /// out. Without it the SDK fails while binding the arguments, and the agent
    /// sees only "An error occurred invoking …", which it can't act on. Add
    /// filters that fill arguments in before calling this.
    /// </summary>
    public static IMcpServerBuilder WithOllMemTools(this IMcpServerBuilder builder) =>
        builder
            .WithToolsFromAssembly(typeof(OllMemMemoryTools).Assembly)
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, ct) =>
            {
                if (context.MatchedPrimitive is ModelContextProtocol.Server.McpServerTool tool &&
                    MissingArguments(tool.ProtocolTool, context.Params?.Arguments) is { } problem)
                {
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = problem }],
                    };
                }

                return await next(context, ct);
            }));

    /// <summary>What to tell the agent about the required arguments it left out, or null when none is missing.</summary>
    internal static string? MissingArguments(Tool tool, IDictionary<string, JsonElement>? arguments)
    {
        if (!tool.InputSchema.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array)
            return null;

        var missing = required.EnumerateArray()
            .Select(r => r.GetString()!)
            .Where(name => arguments is null || !arguments.TryGetValue(name, out var value) ||
                           value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            .ToList();
        if (missing.Count == 0)
            return null;

        // The descriptions say how to choose a value, so the agent can retry at once.
        tool.InputSchema.TryGetProperty("properties", out var properties);
        var lines = missing.Select(name =>
            properties.ValueKind == JsonValueKind.Object &&
            properties.TryGetProperty(name, out var property) &&
            property.TryGetProperty("description", out var description)
                ? $"- {name}: {description.GetString()}"
                : $"- {name}");
        return $"{tool.Name} needs {string.Join(", ", missing)}. Call it again with:\n{string.Join('\n', lines)}";
    }
}
