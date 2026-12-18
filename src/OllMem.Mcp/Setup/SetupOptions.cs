namespace OllMem.Mcp.Setup;

/// <summary>
/// <c>ollmem-mcp setup</c>'s flags: the same as install.sh's, so either answers
/// every question up front. A null value means "not given: ask".
/// </summary>
internal sealed class SetupOptions
{
    public const string Usage = """
        OllMem setup

        Usage: ollmem-mcp setup [options]

        Without options setup is fully interactive. Every question can also
        be answered up front with a flag; with --yes no questions are asked at all
        (unanswered ones take their default).

        Options:
          --mode mcp|api|both        How to use OllMem (MCP server, HTTP API, or both);
                                     mcp doesn't install the HTTP API, and offers to
                                     remove it from an installation that has it
                                     (with --yes: removes it without asking)
          --prefix PATH              Install directory            (default: ~/.ollmem)
          --port N                   HTTP API port                (default: the existing one, else 5021)
          --require-signature        Require Ed25519-signed API requests
          --matching ollama|local|simple|custom
                                     How memories are understood: models on an Ollama
                                     server (ollama, alias llm), models in-process with
                                     no server (local: ONNX embeddings + llama.cpp chat),
                                     keyword matching and rules (simple), or custom
          --embeddings ollama|onnx|simple   Meaning search backend (implies custom)
          --chat ollama|llamacpp|none       Fact-extraction backend (implies custom)
          --ollama-endpoint URL      Ollama server                (default: http://localhost:11434)
          --embed-model NAME         Ollama embedding model       (default: nomic-embed-text)
          --chat-model NAME          Ollama chat model            (default: llama3.2)
          --onnx-variant int8|fp32   In-process embedding model   (default: int8, 137 MB)
          --llamacpp-model SPEC      In-process chat model: ollama:<name>[:<tag>] (a model
                                     Ollama already downloaded), a .gguf path, or download
                                     (default: ollama:<chat model> if present, else download)
          --no-reembed               Don't re-embed stored memories after a search-model switch
          --persistence sqlite|git|firestore|memory   Where memories live
          --sqlite-path PATH         SQLite database file         (default: <prefix>/data/ollmem.db)
          --git-path PATH            Local memory repo            (default: <prefix>/memory)
          --git-remote URL           Remote to sync the memory repo with
          --git-branch NAME          Memory branch                (default: main)
          --git-sync N               Sync interval in seconds     (default: 60)
          --firestore-project ID     Google Cloud / Firebase project id (firestore persistence)
          --firestore-database ID    Firestore database id        (default: (default))
          --firestore-credentials PATH  Service-account JSON (default: Application Default Credentials)
          --deploy-firebase          Deploy the HTTP API to Firebase (Cloud Run + Hosting)
                                     so OllMem is reachable from everywhere (needs
                                     --mode api|both, --persistence firestore, gcloud CLI
                                     and an OllMem source checkout, see --source)
          --firebase-project ID      Firebase Hosting project     (default: --firestore-project)
          --cloud-region REGION      Cloud Run region             (default: us-central1)
          --source PATH              OllMem source checkout Cloud Run builds from
                                     (default: the current directory, if it is one)
          --master-key KEY           Base64 master encryption key (default: reuse existing, else generate)
          --service                  Start the HTTP API at login (systemd, launchd or a
                                     Windows scheduled task)
          --hooks-owner NAME         Owner identity for the agent hooks
                                     (default: the previous install's, else $OLLMEM_OWNER, else your login name)
          --hooks-clients LIST       Agents to offer hooks to, comma-separated: claude,cursor,copilot,gemini
                                     (default: every one found on this machine)
          --no-hooks                 Don't install any agent hooks
          --add-source DIR           Extra NuGet source for installing the OllMem.Api tool
          --yes, -y                  Non-interactive: never prompt, use flags/defaults
                                     (requires --mode, --matching (or --embeddings and
                                     --chat) and --persistence)
          --uninstall                Remove an installation (honours --prefix, --yes)
          --purge                    With --uninstall: also delete memories, config
                                     and the master key
          -h, --help                 Show this help

        Updating an installation (what update.sh runs after rebuilding the tools):
          --update                   Bring an installation up to the installed tools,
                                     keeping its configuration (honours --prefix, --yes)
          --add api|mcp|both         With --update: also install a component the original
                                     install skipped (the /graph dashboard needs the API)
          --models                   With --update: choose the models again (any model
                                     flag above implies it); only those lines change
          --hooks                    With --update: install hooks for every agent found
                                     without them (--hooks-clients, --hooks-owner apply)

        Other:
          --installations            List the installations on this machine (one per line)

        The API's login service on its own: ollmem-mcp service --help
        """;

    public string? Mode { get; private set; }
    public string? Prefix { get; private set; }
    public string? Port { get; private set; }
    public bool RequireSignature { get; private set; }
    public string? Matching { get; private set; }
    public string? Embeddings { get; private set; }
    public string? Chat { get; private set; }
    public string? OllamaEndpoint { get; private set; }
    public string? EmbedModel { get; private set; }
    public string? ChatModel { get; private set; }
    public string? OnnxVariant { get; private set; }
    public string? LlamaCppModel { get; private set; }
    public bool NoReembed { get; private set; }
    public string? Persistence { get; private set; }
    public string? SqlitePath { get; private set; }
    public string? GitPath { get; private set; }
    public string? GitRemote { get; private set; }
    public string? GitBranch { get; private set; }
    public string? GitSync { get; private set; }
    public string? FirestoreProject { get; private set; }
    public string? FirestoreDatabase { get; private set; }
    public string? FirestoreCredentials { get; private set; }
    public bool DeployFirebase { get; private set; }
    public string? FirebaseProject { get; private set; }
    public string? CloudRegion { get; private set; }
    public string? Source { get; private set; }
    public string? MasterKey { get; private set; }
    public bool Service { get; private set; }
    public string? HooksOwner { get; private set; }
    public string? HooksClients { get; private set; }
    public bool NoHooks { get; private set; }
    public string? AddSource { get; private set; }
    public bool Yes { get; private set; }
    public bool Uninstall { get; private set; }
    public bool Purge { get; private set; }
    public bool Help { get; private set; }

    /// <summary>List the installations the tools serve, one per line (for the installers' --uninstall).</summary>
    public bool Installations { get; private set; }

    // update (update.sh)
    public bool Update { get; private set; }
    public string? Add { get; private set; }
    public bool Models { get; private set; }
    public bool Hooks { get; private set; }

    /// <summary>Parses the flags; an unknown option or a missing value is an error message.</summary>
    public static (SetupOptions? Options, string? Error) Parse(string[] args)
    {
        var o = new SetupOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var flag = args[i];

            string Value()
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"{flag} needs a value");
                return args[++i];
            }

            try
            {
                switch (flag)
                {
                    case "--mode": o.Mode = Value(); break;
                    case "--prefix": o.Prefix = Value(); break;
                    case "--port": o.Port = Value(); break;
                    case "--require-signature": o.RequireSignature = true; break;
                    case "--matching": o.Matching = Value(); o.Models = true; break;
                    case "--embeddings": o.Embeddings = Value(); o.Models = true; break;
                    case "--chat": o.Chat = Value(); o.Models = true; break;
                    case "--ollama-endpoint": o.OllamaEndpoint = Value(); break;
                    case "--embed-model": o.EmbedModel = Value(); break;
                    case "--chat-model": o.ChatModel = Value(); break;
                    case "--onnx-variant": o.OnnxVariant = Value(); break;
                    case "--llamacpp-model": o.LlamaCppModel = Value(); break;
                    case "--no-reembed": o.NoReembed = true; break;
                    case "--persistence": o.Persistence = Value(); break;
                    case "--sqlite-path": o.SqlitePath = Value(); break;
                    case "--git-path": o.GitPath = Value(); break;
                    case "--git-remote": o.GitRemote = Value(); break;
                    case "--git-branch": o.GitBranch = Value(); break;
                    case "--git-sync": o.GitSync = Value(); break;
                    case "--firestore-project": o.FirestoreProject = Value(); break;
                    case "--firestore-database": o.FirestoreDatabase = Value(); break;
                    case "--firestore-credentials": o.FirestoreCredentials = Value(); break;
                    case "--deploy-firebase": o.DeployFirebase = true; break;
                    case "--firebase-project": o.FirebaseProject = Value(); break;
                    case "--cloud-region": o.CloudRegion = Value(); break;
                    case "--source": o.Source = Value(); break;
                    case "--master-key": o.MasterKey = Value(); break;
                    case "--service": o.Service = true; break;
                    case "--hooks-owner": o.HooksOwner = Value(); break;
                    case "--hooks-clients": o.HooksClients = Value(); break;
                    case "--no-hooks": o.NoHooks = true; break;
                    case "--add-source": o.AddSource = Value(); break;
                    case "--yes" or "-y": o.Yes = true; break;
                    case "--uninstall": o.Uninstall = true; break;
                    case "--purge": o.Purge = true; break;
                    case "-h" or "--help": o.Help = true; break;
                    case "--update": o.Update = true; break;
                    case "--add": o.Add = Value(); break;
                    case "--models": o.Models = true; break;
                    case "--hooks": o.Hooks = true; break;
                    case "--no-pull": break; // update.sh pulls; nothing to do here
                    case "--installations": o.Installations = true; break;
                    default: return (null, $"unknown option: {flag} (see --help)");
                }
            }
            catch (ArgumentException ex)
            {
                return (null, ex.Message);
            }
        }

        return (o, null);
    }
}
