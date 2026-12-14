using System.Text.Json;
using MigrationDoctor.Cli;
using MigrationDoctor.Models;
using MigrationDoctor.Reporters;
using MigrationDoctor.Services;
using Xunit;

namespace MigrationDoctor.Tests;

public sealed class ReportersAndCliTests : IDisposable
{
    private readonly string _tempRoot;

    public ReportersAndCliTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"migration-doctor-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CliParser_ParsesSinceRefFormatStrictAndInit()
    {
        var check = CliParser.Parse(["check", "./src", "--since-ref", "origin/main", "--format", "sarif", "--strict"]);
        Assert.Null(check.ErrorMessage);
        Assert.Equal("check", check.Command);
        Assert.Equal("./src", check.TargetPath);
        Assert.Equal("origin/main", check.SinceGitRef);
        Assert.Equal(OutputFormat.Sarif, check.Format);
        Assert.True(check.Strict);

        var init = CliParser.Parse(["init", "."]);
        Assert.Null(init.ErrorMessage);
        Assert.Equal("init", init.Command);

        var list = CliParser.Parse(["list-frameworks"]);
        Assert.Null(list.ErrorMessage);
        Assert.Equal("list-frameworks", list.Command);

        var filtered = CliParser.Parse(["check", ".", "--filter", "Prisma"]);
        Assert.Null(filtered.ErrorMessage);
        Assert.Equal("Prisma", filtered.Filter);
    }

    [Fact]
    public void MigrationDiscovery_FilterIsolatesRequestedLanguageOrFramework()
    {
        var prismaFile = Path.Combine(_tempRoot, "prisma", "migrations", "001_init", "migration.sql");
        var alembicFile = Path.Combine(_tempRoot, "alembic", "versions", "001_init.py");
        Directory.CreateDirectory(Path.GetDirectoryName(prismaFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(alembicFile)!);

        File.WriteAllText(prismaFile, "ALTER TABLE \"User\" DROP COLUMN \"old\";");
        File.WriteAllText(alembicFile, "from alembic import op\ndef upgrade():\n    op.drop_column('users', 'old')\ndef downgrade():\n    pass\n");

        var discovery = new MigrationDiscovery();
        var (_, allDocs) = discovery.DiscoverAndParse(_tempRoot);
        Assert.Equal(2, allDocs.Count);

        var (_, prismaOnly) = discovery.DiscoverAndParse(_tempRoot, languageOrFrameworkFilter: "Prisma");
        var single = Assert.Single(prismaOnly);
        Assert.Equal("Prisma", single.Framework);
    }

    [Fact]
    public void MigrationDiscovery_GracefullySkipsExclusivelyLockedFiles()
    {
        var validSql = Path.Combine(_tempRoot, "001_valid.sql");
        var lockedSql = Path.Combine(_tempRoot, "002_locked.sql");
        File.WriteAllText(validSql, "ALTER TABLE users DROP COLUMN old_col;");
        File.WriteAllText(lockedSql, "ALTER TABLE users DROP COLUMN other_col;");

        using var exclusiveLock = new FileStream(lockedSql, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var (_, docs) = new MigrationDiscovery().DiscoverAndParse(_tempRoot);
        var onlyReadable = Assert.Single(docs);
        Assert.Equal("001_valid", onlyReadable.MigrationName);
    }

    [Fact]
    public void ConfigLoader_CreatesAndLoadsStarterConfig()
    {
        var created = ConfigLoader.WriteStarterConfig(_tempRoot, out var path);
        Assert.True(created);
        Assert.True(File.Exists(path));

        var loaded = ConfigLoader.Load(_tempRoot);
        Assert.Contains("samples", loaded.IgnorePaths);
    }

    private static MigrationReport EmptyReport(string? sinceRef = null) =>
        new MigrationReport(
            RootDirectory: "/repo",
            TimestampUtc: DateTimeOffset.UtcNow,
            FilesScanned: 0,
            TotalOperations: 0,
            FrameworksDetected: [],
            Hazards: []) { SinceGitRef = sinceRef };

    [Fact]
    public void EmptyScan_WithoutSinceRef_IsNotReportedAsSafe()
    {
        var report = EmptyReport();

        var md = MarkdownReporter.Format(report);
        Assert.Contains("No Migrations Found", md);
        Assert.Contains("nothing was checked", md);
        Assert.DoesNotContain("Safe to deploy", md);
        Assert.DoesNotContain("Zero-Downtime Safe", md);

        var writer = new StringWriter();
        var console = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings
        {
            Ansi = Spectre.Console.AnsiSupport.No,
            ColorSystem = Spectre.Console.ColorSystemSupport.NoColors,
            Out = new Spectre.Console.AnsiConsoleOutput(writer)
        });
        TerminalReporter.Render(report, console);
        var terminalText = writer.ToString();
        Assert.Contains("NO MIGRATIONS FOUND", terminalText);
        Assert.DoesNotContain("Safe to deploy", terminalText);

        Assert.Equal(0, ExitCodePolicy.For(report, strict: false));
        Assert.Equal(1, ExitCodePolicy.For(report, strict: true));
    }

    [Fact]
    public void EmptyScan_WithSinceRef_MeansNoMigrationChangesAndPassesStrict()
    {
        var report = EmptyReport("origin/main");

        var md = MarkdownReporter.Format(report);
        Assert.Contains("No Migration Changes", md);
        Assert.Contains("origin/main", md);
        Assert.DoesNotContain("Safe to deploy", md);

        Assert.Equal(0, ExitCodePolicy.For(report, strict: true));
    }

    [Fact]
    public void MigrationDiscovery_SkipsSchemaDumpsAndSeedFiles()
    {
        var migration = Path.Combine(_tempRoot, "db", "migrations", "001_drop.sql");
        var schemaDump = Path.Combine(_tempRoot, "db", "schema.sql");
        var seed = Path.Combine(_tempRoot, "db", "seeds", "users.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(migration)!);
        Directory.CreateDirectory(Path.GetDirectoryName(seed)!);

        File.WriteAllText(migration, "ALTER TABLE users DROP COLUMN legacy;");
        File.WriteAllText(schemaDump, "DROP TABLE IF EXISTS users;\nCREATE TABLE users (id int primary key);");
        File.WriteAllText(seed, "TRUNCATE users;\nINSERT INTO users VALUES (1);");

        var (_, docs) = new MigrationDiscovery().DiscoverAndParse(_tempRoot);

        var only = Assert.Single(docs);
        Assert.Equal("001_drop", only.MigrationName);
    }

    [Fact]
    public void SarifAndMarkdownReporters_IncludeExactLineNumbers()
    {
        var report = new MigrationReport(
            RootDirectory: "/repo",
            TimestampUtc: DateTimeOffset.UtcNow,
            FilesScanned: 1,
            TotalOperations: 1,
            FrameworksDetected: ["EF Core (C#)"],
            Hazards:
            [
                new MigrationHazard(
                    Code: "MD001",
                    Title: "Dropping column 'Users.LegacyCol'",
                    Severity: HazardSeverity.Error,
                    FilePath: "Migrations/20261212_Drop.cs",
                    LineNumber: 14,
                    Message: "Breaks rolling deploys.",
                    ExpandContractFix: "Use 2-phase Expand-Contract.")
            ]);

        var md = MarkdownReporter.Format(report);
        Assert.Contains("Migrations/20261212_Drop.cs:14", md);
        Assert.Contains("High Downtime Risk", md);

        var sarif = SarifReporter.Format(report);
        using var doc = JsonDocument.Parse(sarif);
        Assert.Equal("2.1.0", doc.RootElement.GetProperty("version").GetString());

        var result = doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];
        Assert.Equal("MD001", result.GetProperty("ruleId").GetString());
        var phys = result.GetProperty("locations")[0].GetProperty("physicalLocation");
        Assert.Equal("Migrations/20261212_Drop.cs", phys.GetProperty("artifactLocation").GetProperty("uri").GetString());
        Assert.Equal(14, phys.GetProperty("region").GetProperty("startLine").GetInt32());
    }
}
