using System.Text.RegularExpressions;
using MigrationDoctor.Models;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Parses <c>.sql</c> migration files across TypeScript (Prisma, Drizzle),
/// Go (Goose <c>-- +goose Up</c>, golang-migrate <c>*.up.sql</c>), and C#/.NET (DbUp, Grate, Raw SQL).
/// </summary>
public sealed partial class SqlMigrationParser : IMigrationParser
{
    public string Language => "SQL";
    public string Framework => "SQL Migration";
    public IReadOnlyList<string> SupportedExtensions => [".sql"];

    [GeneratedRegex(@"\b(CREATE\s+TABLE|ALTER\s+TABLE|DROP\s+TABLE|CREATE\s+(?:UNIQUE\s+)?INDEX)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DdlKeywordRegex();

    public bool CanParse(string filePath, string content)
    {
        if (!filePath.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".down.sql", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (content.Contains("+goose Up", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".up.sql", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Schema dumps, seed data and fixtures contain DDL (often `DROP TABLE IF EXISTS`) but are never
        // applied as incremental migrations. Linting them only produces false positives.
        if (IsNonMigrationSqlFile(filePath))
        {
            return false;
        }

        return IsMigrationPath(filePath)
               || DdlKeywordRegex().IsMatch(content);
    }

    private static readonly HashSet<string> NonMigrationFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "schema", "structure", "dump", "seed", "seeds", "fixtures"
    };

    private static readonly string[] NonMigrationFilePrefixes = ["schema_", "schema-", "dump_", "dump-", "seed_", "seed-", "seeds_", "seeds-"];

    private static readonly HashSet<string> NonMigrationDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "seed", "seeds", "seeders", "fixtures", "testdata", "test-data", "dumps", "backups", "docker-entrypoint-initdb.d"
    };

    internal static bool IsNonMigrationSqlFile(string filePath)
    {
        var normalized = filePath.Replace('\\', '/');
        var fileName = Path.GetFileNameWithoutExtension(normalized);

        if (NonMigrationFileNames.Contains(fileName)
            || fileName.EndsWith(".schema", StringComparison.OrdinalIgnoreCase)
            || NonMigrationFilePrefixes.Any(p => fileName.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var dirSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).SkipLast(1);
        return dirSegments.Any(NonMigrationDirNames.Contains);
    }

    public MigrationDocument? Parse(string rootDir, string filePath, string content)
    {
        var lines = content.Split('\n');
        var normalizedPath = filePath.Replace('\\', '/');
        var relativePath = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
        var migrationName = Path.GetFileNameWithoutExtension(filePath);
        if (migrationName.EndsWith(".up", StringComparison.OrdinalIgnoreCase))
        {
            migrationName = migrationName[..^3];
        }
        else if (migrationName.Equals("migration", StringComparison.OrdinalIgnoreCase))
        {
            var parentDirName = Path.GetFileName(Path.GetDirectoryName(filePath));
            if (!string.IsNullOrWhiteSpace(parentDirName))
            {
                migrationName = parentDirName;
            }
        }

        var fileSuppressed = SuppressionParser.ExtractHeaderSuppressions(lines, Math.Min(lines.Length, 5));
        var operations = new List<MigrationOperation>();

        // 1. Go Goose SQL format (-- +goose Up / -- +goose Down)
        var gooseUpIdx = FindLineIndex(lines, "+goose Up");
        if (gooseUpIdx >= 0)
        {
            var gooseDownIdx = FindLineIndex(lines, "+goose Down");
            var upEndLine = gooseDownIdx >= 0 ? gooseDownIdx : lines.Length;

            SqlStatementExtractor.ExtractFromSqlDocument(lines, gooseUpIdx + 2, upEndLine, operations);

            var downOps = new List<MigrationOperation>();
            var hasDownSql = false;
            if (gooseDownIdx >= 0 && gooseDownIdx + 2 <= lines.Length)
            {
                SqlStatementExtractor.ExtractFromSqlDocument(lines, gooseDownIdx + 2, lines.Length, downOps);
                hasDownSql = downOps.Count > 0 || HasNonCommentLines(lines, gooseDownIdx + 1, lines.Length);
            }

            return new MigrationDocument(
                MigrationName: migrationName,
                Language: "Go / SQL",
                Framework: "Goose",
                FilePath: filePath,
                RelativePath: relativePath,
                ClassLineNumber: gooseUpIdx + 1,
                Operations: operations,
                HasDownOperations: hasDownSql,
                DownThrowsNotSupported: false,
                FileLevelSuppressedRules: fileSuppressed,
                SupportsDownRollback: true);
        }

        // 2. Standard SQL migration file (Prisma, Drizzle, golang-migrate, DbUp)
        SqlStatementExtractor.ExtractFromSqlDocument(lines, 1, lines.Length, operations);
        if (operations.Count == 0 && !IsMigrationPath(normalizedPath))
        {
            return null;
        }

        var (lang, framework, supportsDown, hasDown) = DetectSqlFramework(filePath, normalizedPath);

        return new MigrationDocument(
            MigrationName: migrationName,
            Language: lang,
            Framework: framework,
            FilePath: filePath,
            RelativePath: relativePath,
            ClassLineNumber: 1,
            Operations: operations,
            HasDownOperations: hasDown,
            DownThrowsNotSupported: false,
            FileLevelSuppressedRules: fileSuppressed,
            SupportsDownRollback: supportsDown);
    }

    private static (string Language, string Framework, bool SupportsDown, bool HasDown) DetectSqlFramework(
        string fullFilePath,
        string normalizedPath)
    {
        if (normalizedPath.EndsWith(".up.sql", StringComparison.OrdinalIgnoreCase))
        {
            var downPath = fullFilePath[..^7] + ".down.sql";
            var hasDownFile = File.Exists(downPath) && !string.IsNullOrWhiteSpace(File.ReadAllText(downPath));
            return ("Go / SQL", "golang-migrate", true, hasDownFile);
        }

        if (normalizedPath.Contains("/prisma/migrations/", StringComparison.OrdinalIgnoreCase)
            || normalizedPath.EndsWith("/migration.sql", StringComparison.OrdinalIgnoreCase))
        {
            return ("TypeScript / SQL", "Prisma", false, true);
        }

        if (normalizedPath.Contains("/drizzle/", StringComparison.OrdinalIgnoreCase))
        {
            return ("TypeScript / SQL", "Drizzle", false, true);
        }

        // DbUp / Grate / standalone SQL scripts are inherently forward-only.
        return ("SQL", "DbUp / Raw SQL", false, true);
    }

    private static bool IsMigrationPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/migrations/", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/drizzle/", StringComparison.OrdinalIgnoreCase);
    }

    private static int FindLineIndex(string[] lines, string marker)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool HasNonCommentLines(string[] lines, int startIdx, int endExclusive)
    {
        for (var i = startIdx; i < endExclusive && i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && !trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
