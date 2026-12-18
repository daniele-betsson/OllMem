namespace OllMem.Mcp.Setup;

/// <summary>
/// Deploys the HTTP API to Firebase: Firebase Hosting can't run .NET itself, so the
/// API runs on Cloud Run (built from the repository's Dockerfile) and Hosting fronts
/// it with a stable https://&lt;project&gt;.web.app URL. Both use the same Firestore
/// memory as the local install.
/// </summary>
internal sealed class FirebaseDeploy(SetupConsole ui)
{
    private const string Service = "ollmem-api";

    public string State { get; private set; } = "not requested";
    public string CloudRunUrl { get; private set; } = "";
    public string HostingUrl { get; private set; } = "";

    public async Task RunAsync(string prefix, string source, string firebaseProject, string region,
        string firestoreProject, string firestoreDatabase, string masterKey)
    {
        var deployDir = Path.Combine(prefix, "deploy", "firebase");

        ui.Info($"Deploying the OllMem API to Cloud Run (project: {firebaseProject}, region: {region})");
        ui.Note("Cloud Build builds the repo's Dockerfile remotely — the first run takes a few minutes.");
        ui.Note("The cloud API always requires Ed25519-signed requests (it is public).");

        // ^@^ makes '@' the list separator, so the base64 master key ('=', '+', '/')
        // passes through --set-env-vars unharmed.
        var envs = $"^@^OllMem__Firestore__ProjectId={firestoreProject}" +
                   $"@OllMem__Firestore__DatabaseId={firestoreDatabase}" +
                   $"@OllMem__MasterKeyBase64={masterKey}" +
                   "@OllMem__RequireSignature=true" +
                   "@OllMem__Ollama__Enabled=false";

        // gcloud may ask (enable an API, create the Artifact Registry repository):
        // interactively it gets the terminal; under --yes it takes its defaults.
        List<string> deploy =
        [
            "run", "deploy", Service,
            "--source", source,
            "--project", firebaseProject,
            "--region", region,
            "--allow-unauthenticated",
            "--set-env-vars", envs,
        ];
        if (ui.NonInteractive)
            deploy.Add("--quiet");
        var (deployCode, _) = await SetupConsole.RunAsync("gcloud", deploy, capture: false, timeoutSeconds: 3600,
            inheritInput: !ui.NonInteractive);
        if (deployCode != 0)
        {
            ui.Warn("Cloud Run deployment failed — fix the error above and re-run ollmem-mcp setup");
            State = "FAILED";
            return;
        }

        var (_, url) = await SetupConsole.RunAsync("gcloud",
            ["run", "services", "describe", Service, "--project", firebaseProject, "--region", region, "--format=value(status.url)"]);
        CloudRunUrl = url.Trim();
        State = "Cloud Run";

        if (!SetupConsole.OnPath("firebase"))
        {
            ui.Warn("firebase CLI not found — skipping the Firebase Hosting front (the Cloud Run URL works on its own)");
            ui.Note("install it later with: npm i -g firebase-tools, then re-run setup");
            return;
        }

        Directory.CreateDirectory(Path.Combine(deployDir, "public"));
        await File.WriteAllTextAsync(Path.Combine(deployDir, "firebase.json"), $$"""
            {
              "hosting": {
                "public": "public",
                "rewrites": [
                  { "source": "**", "run": { "serviceId": "{{Service}}", "region": "{{region}}" } }
                ]
              }
            }

            """);
        await File.WriteAllTextAsync(Path.Combine(deployDir, ".firebaserc"), $$"""
            { "projects": { "default": "{{firebaseProject}}" } }

            """);
        await File.WriteAllTextAsync(Path.Combine(deployDir, "public", "index.html"),
            "<!doctype html><title>OllMem</title><p>OllMem memory API. Try <a href=\"/health\">/health</a>.</p>\n");

        List<string> hosting = ["deploy", "--only", "hosting", "--project", firebaseProject];
        if (ui.NonInteractive)
            hosting.Add("--non-interactive");
        var (hostingCode, _) = await SetupConsole.RunAsync("firebase", hosting,
            capture: false, timeoutSeconds: 1800, workingDirectory: deployDir, inheritInput: !ui.NonInteractive);
        if (hostingCode == 0)
        {
            HostingUrl = $"https://{firebaseProject}.web.app";
            State = "Cloud Run + Firebase Hosting";
        }
        else
        {
            ui.Warn("Firebase Hosting deploy failed — the Cloud Run URL still works");
            ui.Note($"deploy config kept in {deployDir}; retry with: (cd {deployDir} && firebase deploy --only hosting)");
        }
    }
}
