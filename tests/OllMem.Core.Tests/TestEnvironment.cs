using System.Runtime.CompilerServices;

namespace OllMem.Core.Tests;

internal static class TestEnvironment
{
    /// <summary>
    /// The API and MCP programs read ~/.ollmem/ollmem.env at startup. Point that at
    /// a file that doesn't exist, so tests hosting them never pick up a developer's
    /// real configuration (their storage, models and key).
    /// </summary>
    [ModuleInitializer]
    internal static void IgnoreTheDevelopersEnvFile() =>
        Environment.SetEnvironmentVariable(
            "OLLMEM_ENV_FILE",
            Path.Combine(Path.GetTempPath(), "ollmem-tests-" + Guid.NewGuid().ToString("N"), "ollmem.env"));
}
