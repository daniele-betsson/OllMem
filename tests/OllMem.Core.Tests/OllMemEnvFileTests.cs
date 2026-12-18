using OllMem.Core.Configuration;

namespace OllMem.Core.Tests;

public class OllMemEnvFileTests
{
    [Fact]
    public void Parse_ReadsTheFormatsInstallShAndSetupWrite()
    {
        string[] lines =
        [
            "# comment",
            "",
            "OLLMEM_GIT_PATH='C:\\code\\ollmem-memory'",
            "OllMem__Git__Branch=\"main\"",
            "export OLLMEM_OWNER=dave\\ smith",
            "OLLMEM_QUOTE='it'\\''s'",
            "not a variable line",
            "1BAD=x",
        ];

        var parsed = OllMemEnvFile.Parse(lines).ToDictionary(p => p.Key, p => p.Value);

        Assert.Equal(4, parsed.Count);
        Assert.Equal("C:\\code\\ollmem-memory", parsed["OLLMEM_GIT_PATH"]);
        Assert.Equal("main", parsed["OllMem__Git__Branch"]);
        Assert.Equal("dave smith", parsed["OLLMEM_OWNER"]);
        Assert.Equal("it's", parsed["OLLMEM_QUOTE"]);
    }

    [Fact]
    public void Quote_RoundTripsThroughParse()
    {
        // Arrange: a value with every character that needs care in a shell
        const string value = "a 'quoted' $value \\ with spaces";

        // Act
        var (_, parsed) = OllMemEnvFile.Parse([$"X={OllMemEnvFile.Quote(value)}"]).Single();

        // Assert
        Assert.Equal(value, parsed);
    }

    [Fact]
    public void Load_KeepsVariablesThatAreAlreadySet()
    {
        // Arrange: one variable already in the environment, one only in the file
        var path = Path.GetTempFileName();
        var preset = "OLLMEM_TEST_PRESET_" + Guid.NewGuid().ToString("N");
        var fromFile = "OLLMEM_TEST_FILE_" + Guid.NewGuid().ToString("N");
        File.WriteAllLines(path, [$"{preset}='file'", $"{fromFile}='file'"]);
        Environment.SetEnvironmentVariable(preset, "process");

        try
        {
            // Act
            var set = OllMemEnvFile.Load(path);

            // Assert
            Assert.Equal(1, set);
            Assert.Equal("process", Environment.GetEnvironmentVariable(preset));
            Assert.Equal("file", Environment.GetEnvironmentVariable(fromFile));
        }
        finally
        {
            Environment.SetEnvironmentVariable(preset, null);
            Environment.SetEnvironmentVariable(fromFile, null);
            File.Delete(path);
        }
    }

    [Fact]
    public void Load_MissingFileSetsNothing() =>
        Assert.Equal(0, OllMemEnvFile.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "ollmem.env")));
}
