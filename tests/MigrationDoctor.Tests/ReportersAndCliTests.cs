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
