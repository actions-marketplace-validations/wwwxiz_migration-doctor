using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using MigrationDoctor.Rules;

namespace MigrationDoctor.Services;

/// <summary>
/// Discovers candidate migration files in a directory or single file path,
/// applies ignore rules &amp; optional git-diff filtering, and parses them via registered
/// <see cref="IMigrationParser"/> adapters.
/// </summary>
public sealed class MigrationDiscovery
{
    private static readonly HashSet<string> DefaultIgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        ".vs",
        "node_modules",
        "TestResults",
        "artifacts"
    };

    private readonly IReadOnlyList<IMigrationParser> _parsers;

    public MigrationDiscovery(IEnumerable<IMigrationParser>? parsers = null)
    {
        _parsers = parsers?.ToList() ?? CreateDefaultParsers();
    }

    public static IReadOnlyList<IMigrationParser> CreateDefaultParsers() =>
    [
        new EfCoreRoslynParser(),
        new FluentMigratorRoslynParser(),
        new SqlMigrationParser(),
        new TypeScriptMigrationParser(),
        new PythonMigrationParser(),
        new GoMigrationParser()
    ];

    public (string RootDirectory, IReadOnlyList<MigrationDocument> Documents) DiscoverAndParse(
        string targetPath,
        MigrationDoctorConfig? config = null,
        string? sinceGitRef = null,
        string? languageOrFrameworkFilter = null)
    {
        var fullTarget = Path.GetFullPath(targetPath);

        // Support auditing a single migration file directly as well as a directory.
        if (File.Exists(fullTarget))
        {
            var parentDir = Path.GetDirectoryName(fullTarget) ?? fullTarget;
            var singleDoc = TryParseFile(parentDir, fullTarget);
            var singleList = singleDoc is not null && MatchesFilter(singleDoc, languageOrFrameworkFilter)
                ? new List<MigrationDocument> { singleDoc }
                : [];
            return (parentDir, singleList);
        }

        if (!Directory.Exists(fullTarget))
        {
            throw new DirectoryNotFoundException($"Target path does not exist: {fullTarget}");
        }

        var ignoredDirs = new HashSet<string>(DefaultIgnoredDirs, StringComparer.OrdinalIgnoreCase);
        if (config is not null)
        {
            foreach (var ignored in config.IgnorePaths)
            {
                var cleaned = ignored.Trim().Trim('/', '\\');
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    ignoredDirs.Add(cleaned);
                }
            }
        }

        Dictionary<string, ChangeKind>? changes = null;
        if (!string.IsNullOrWhiteSpace(sinceGitRef))
        {
            changes = GitDiffFilter.GetChanges(fullTarget, sinceGitRef);
        }

        var candidateFiles = EnumerateCandidateFiles(fullTarget, ignoredDirs)
            .Select(Path.GetFullPath)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var documents = new List<MigrationDocument>();
        foreach (var file in candidateFiles.Where(f => changes is null || changes.ContainsKey(f)))
        {
            var doc = TryParseFile(fullTarget, file);
            if (doc is not null && MatchesFilter(doc, languageOrFrameworkFilter))
            {
                documents.Add(changes is null ? doc : doc with { Change = changes[file] });
            }
        }

        if (changes is not null && documents.Count > 0)
        {
            // Cross-file checks (migration heads, versions, tables created earlier in the change) need the other
            // migrations of each changed migration's set. They are read as context only: rules don't report on them.
            var setRoots = documents.Select(d => MigrationSets.RootOf(d.FilePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in candidateFiles.Where(f => !changes.ContainsKey(f) && setRoots.Contains(MigrationSets.RootOf(f))))
            {
                var doc = TryParseFile(fullTarget, file);
                if (doc is not null && MatchesFilter(doc, languageOrFrameworkFilter))
                {
                    documents.Add(doc with { Change = ChangeKind.Unchanged, InScope = false });
                }
            }
        }

        return (fullTarget, documents);
    }

    private static bool MatchesFilter(MigrationDocument doc, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        return doc.Language.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || doc.Framework.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly EnumerationOptions SafeEnumeration = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private MigrationDocument? TryParseFile(string rootDir, string filePath)
    {
        var ext = Path.GetExtension(filePath);
        var matchingParsers = _parsers
            .Where(p => p.SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (matchingParsers.Count == 0)
        {
            return null;
        }

        string content;
        try
        {
            content = File.ReadAllText(filePath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }

        foreach (var parser in matchingParsers)
        {
            if (parser.CanParse(filePath, content))
            {
                var doc = parser.Parse(rootDir, filePath, content);
                if (doc is not null)
                {
                    return doc;
                }
            }
        }

        return null;
    }

    private static List<string> EnumerateCandidateFiles(string rootDir, HashSet<string> ignoredDirs)
    {
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();

            try
            {
                foreach (var file in Directory.EnumerateFiles(current, "*", SafeEnumeration))
                {
                    files.Add(file);
                }

                foreach (var subDir in Directory.EnumerateDirectories(current, "*", SafeEnumeration))
                {
                    var dirName = Path.GetFileName(subDir);
                    var relPath = Path.GetRelativePath(rootDir, subDir).Replace('\\', '/');
                    if (!ignoredDirs.Contains(dirName) && !ignoredDirs.Contains(relPath))
                    {
                        stack.Push(subDir);
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Gracefully skip OS-protected or unreadable directories (e.g., System32/WebThreatDefSvc).
            }
        }

        return files;
    }
}
