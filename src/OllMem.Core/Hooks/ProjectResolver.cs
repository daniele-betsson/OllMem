namespace OllMem.Core.Hooks;

/// <summary>
/// Names the project a session works on the way the memory policy asks for:
/// the repository name. A git worktree is named after its main repository, not
/// after the worktree's own (often generated) directory name. Outside a
/// repository there is no project.
/// </summary>
public static class ProjectResolver
{
    public static string? FromDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        try
        {
            var start = new DirectoryInfo(directory);
            for (var dir = start; dir is not null; dir = dir.Parent)
            {
                var git = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(git))
                    return Normalize(dir.Name);
                if (File.Exists(git))
                    return Normalize(MainRepositoryName(git) ?? dir.Name);
            }

            // Not a repository (a home directory, say): no project rather than a guess.
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // A worktree's .git file reads "gitdir: <main>/.git/worktrees/<name>".
    private static string? MainRepositoryName(string gitFile)
    {
        var line = File.ReadLines(gitFile).FirstOrDefault()?.Trim();
        if (line is null || !line.StartsWith("gitdir:", StringComparison.Ordinal))
            return null;

        var gitDir = line["gitdir:".Length..].Trim().Replace('\\', '/');
        var marker = gitDir.IndexOf("/.git/worktrees/", StringComparison.Ordinal);
        if (marker <= 0)
            return null;

        return Path.GetFileName(gitDir[..marker]);
    }

    private static string? Normalize(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : name.Trim().ToLowerInvariant();
}
