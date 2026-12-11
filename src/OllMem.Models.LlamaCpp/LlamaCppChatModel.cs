using System.Text;
using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OllMem.Core.Abstractions;

namespace OllMem.Models.LlamaCpp;

/// <summary>
/// <see cref="IChatModel"/> that runs a GGUF model with llama.cpp inside this
/// process (through LLamaSharp): the model's own chat template, greedy
/// decoding, and a JSON grammar when the caller wants JSON, so the reply always
/// parses.
///
/// The model is loaded on the first question, not at startup, so a process
/// that never asks one (most MCP servers, most of the time) never pays for it.
/// Questions are answered one at a time; the weights are memory-mapped, so
/// several OllMem processes share one copy of the model in the page cache.
/// </summary>
public sealed class LlamaCppChatModel : IChatModel, IDisposable
{
    /// <summary>llama.cpp's JSON grammar (GBNF), trimmed to what a reply needs.</summary>
    internal const string JsonGrammar = """
        root   ::= object
        value  ::= object | array | string | number | ("true" | "false" | "null") ws
        object ::= "{" ws ( string ":" ws value ("," ws string ":" ws value)* )? "}" ws
        array  ::= "[" ws ( value ("," ws value)* )? "]" ws
        string ::= "\"" ( [^"\\\x7F\x00-\x1F] | "\\" (["\\bfnrt] | "u" [0-9a-fA-F]{4}) )* "\"" ws
        number ::= ("-"? ([0-9] | [1-9] [0-9]{0,15})) ("." [0-9]+)? ([eE] [-+]? [0-9] [1-9]{0,15})? ws
        ws     ::= | " " | "\n" [ \t]{0,20}
        """;

    private static readonly object LogSetupLock = new();
    private static ILogger? _nativeLogger;

    private readonly LlamaCppChatOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string? _path;
    private LLamaWeights? _weights;
    private ModelParams? _params;
    private volatile bool _failed;

    public LlamaCppChatModel(LlamaCppChatOptions options, ILogger<LlamaCppChatModel>? logger = null)
    {
        _options = options;
        _logger = logger ?? NullLogger<LlamaCppChatModel>.Instance;
        _path = options.Enabled ? OllamaModelLocator.Resolve(options.Model!) : null;
        RouteNativeLogs(_logger);
    }

    /// <summary>The model file in use, or null when it couldn't be found.</summary>
    public string? ModelPath => _path;

    /// <inheritdoc />
    public string Name => $"llama.cpp:{_options.Model}";

    /// <summary>
    /// The model file exists and hasn't failed to load. Checking costs a file
    /// lookup; loading waits for the first question.
    /// </summary>
    public bool IsAvailable => !_failed && _path is not null && File.Exists(_path);

    /// <summary>Whether the model has been loaded yet.</summary>
    public bool IsLoaded => _weights is not null;

    /// <summary>Why loading failed, if it did.</summary>
    public string? Problem { get; private set; }

    public async Task<string> ChatAsync(string system, string user, bool jsonMode, CancellationToken ct = default)
    {
        if (!IsAvailable)
            throw new InvalidOperationException(Problem ?? $"llama.cpp model not found: {_options.Model}");

        await _gate.WaitAsync(ct);
        try
        {
            var weights = Load();
            var prompt = BuildPrompt(weights, system, user);
            var inference = new InferenceParams
            {
                MaxTokens = _options.MaxTokens,
                SamplingPipeline = new DefaultSamplingPipeline
                {
                    Temperature = 0f,
                    Grammar = jsonMode ? new Grammar(JsonGrammar, "root") : null,
                },
            };

            var executor = new StatelessExecutor(weights, _params!);
            var reply = new StringBuilder();
            await foreach (var piece in executor.InferAsync(prompt, inference, ct))
                reply.Append(piece);
            return reply.ToString().Trim();
        }
        finally
        {
            _gate.Release();
        }
    }

    private LLamaWeights Load()
    {
        if (_weights is not null)
            return _weights;

        try
        {
            _params = new ModelParams(_path!)
            {
                ContextSize = _options.ContextSize,
                GpuLayerCount = _options.GpuLayerCount,
            };
            if (_options.Threads > 0)
                _params.Threads = _options.Threads;

            var started = System.Diagnostics.Stopwatch.StartNew();
            _weights = LLamaWeights.LoadFromFile(_params);
            _logger.LogInformation("Loaded chat model {Model} in {Elapsed} ms.", _path, started.ElapsedMilliseconds);
            return _weights;
        }
        catch (Exception ex)
        {
            // One failure decides it for the process: callers fall back to
            // their rules instead of paying for a doomed load on every call.
            _failed = true;
            Problem = ex.Message;
            _logger.LogError(ex, "Could not load chat model {Model}; chat features fall back to rules.", _path);
            throw;
        }
    }

    /// <summary>
    /// The model's own chat template applied to the two messages. A prompt that
    /// wouldn't leave room for the reply keeps the end of the user message,
    /// which for a transcript is the most recent part.
    /// </summary>
    private string BuildPrompt(LLamaWeights weights, string system, string user)
    {
        var budget = (int)_options.ContextSize - _options.MaxTokens;
        for (var attempt = 0; ; attempt++)
        {
            var template = new LLamaTemplate(weights) { AddAssistant = true };
            template.Add("system", system);
            template.Add("user", user);
            var prompt = Encoding.UTF8.GetString(template.Apply());

            var tokens = weights.Tokenize(prompt, add_bos: true, special: true, Encoding.UTF8).Length;
            if (tokens <= budget || user.Length == 0 || attempt == 4)
                return prompt;

            var keep = (int)(user.Length * (budget / (double)tokens) * 0.9);
            user = keep <= 0 ? "" : user[^keep..];
        }
    }

    // llama.cpp writes its own logs to stderr, which for an MCP server is the
    // client's log; route them through ILogger instead, errors at warning level
    // and the rest at debug.
    private static void RouteNativeLogs(ILogger logger)
    {
        lock (LogSetupLock)
        {
            var registered = _nativeLogger is not null;
            _nativeLogger = logger;
            if (registered)
                return;
            try
            {
                NativeLibraryConfig.All.WithLogCallback((level, message) =>
                {
                    if (level is LLamaLogLevel.Error or LLamaLogLevel.Warning)
                        _nativeLogger?.LogWarning("llama.cpp: {Message}", message.TrimEnd());
                    else
                        _nativeLogger?.LogDebug("llama.cpp: {Message}", message.TrimEnd());
                });
            }
            catch (InvalidOperationException)
            {
                // The native library was already loaded with its logging set.
            }
        }
    }

    public void Dispose()
    {
        _weights?.Dispose();
        _gate.Dispose();
    }
}
