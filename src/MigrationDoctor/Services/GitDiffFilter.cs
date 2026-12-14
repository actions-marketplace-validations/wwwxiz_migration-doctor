using System.Diagnostics;

namespace MigrationDoctor.Services;

/// <summary>
/// Queries git for added/modified files relative to a base git ref (e.g., "origin/main")
/// so Pull Requests only lint newly introduced or edited migrations.
/// </summary>
public static class GitDiffFilter
{
    public static HashSet<string> GetChangedFullPaths(string rootDir, string sinceRef)
        => GetChanges(rootDir, sinceRef).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Added, modified and renamed files since <paramref name="sinceRef"/>, by full path. Rename detection is forced
    /// on (<c>-M</c>), so a moved migration is <see cref="Models.ChangeKind.Renamed"/>, never mistaken for a new one.
    /// </summary>
    public static Dictionary<string, Models.ChangeKind> GetChanges(string rootDir, string sinceRef)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = rootDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("diff");
        psi.ArgumentList.Add("--name-status");
        psi.ArgumentList.Add("-M");
        psi.ArgumentList.Add("--diff-filter=ACMR");
        psi.ArgumentList.Add($"{sinceRef}...HEAD");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start git process.");

        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            // Fallback to two-dot diff (e.g., against working tree or shallow ref).
            return RunTwoDotFallback(rootDir, sinceRef, stderr);
        }

        return ParseGitPaths(rootDir, stdout);
    }

    private static Dictionary<string, Models.ChangeKind> RunTwoDotFallback(string rootDir, string sinceRef, string firstError)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = rootDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("diff");
        psi.ArgumentList.Add("--name-status");
        psi.ArgumentList.Add("-M");
        psi.ArgumentList.Add("--diff-filter=ACMR");
        psi.ArgumentList.Add(sinceRef);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"git diff failed: {firstError.Trim()}");

        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git diff against '{sinceRef}' failed: {stderr.Trim()}");
        }

        return ParseGitPaths(rootDir, stdout);
    }

    /// <summary>Parses <c>git diff --name-status</c> lines: <c>A\tpath</c>, <c>M\tpath</c>, <c>R087\told\tnew</c>.</summary>
    public static Dictionary<string, Models.ChangeKind> ParseGitPaths(string rootDir, string stdout, string? gitRoot = null)
    {
        // Resolve the top-level git directory so relative git paths map accurately to full paths.
        gitRoot ??= TryGetGitTopLevel(rootDir) ?? rootDir;
        var results = new Dictionary<string, Models.ChangeKind>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2 || parts[0].Length == 0)
            {
                continue;
            }

            var kind = parts[0][0] switch
            {
                'A' or 'C' => Models.ChangeKind.Added, // a copy is a new file too
                'R' => Models.ChangeKind.Renamed,
                _ => Models.ChangeKind.Modified
            };
            var path = parts[^1].Trim(); // for a rename, the new path
            results[Path.GetFullPath(Path.Combine(gitRoot, path))] = kind;
        }

        return results;
    }

    private static string? TryGetGitTopLevel(string workingDir)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("rev-parse");
            psi.ArgumentList.Add("--show-toplevel");

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit();
            return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output)
                ? Path.GetFullPath(output)
                : null;
        }
        catch
        {
            return null;
        }
    }
}
