using MigrationDoctor.Cli;
using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using MigrationDoctor.Rules;
using MigrationDoctor.Services;
using Xunit;

namespace MigrationDoctor.Tests;

public sealed class ConfigAndSuppressionTests
{
    private readonly EfCoreRoslynParser _parser = new();
    private readonly MigrationRuleEngine _engine = new();

    private const string IndexAndDrop = """
        using Microsoft.EntityFrameworkCore.Migrations;

        public partial class Change : Migration
        {
            protected override void Up(MigrationBuilder migrationBuilder)
            {
                migrationBuilder.CreateIndex(name: "IX_Orders_CustomerId", table: "Orders", column: "CustomerId");
                {{DROP_COMMENT}}
                migrationBuilder.DropColumn(name: "Legacy", table: "Orders");
            }

            protected override void Down(MigrationBuilder migrationBuilder) { }
        }
        """;

    private MigrationReport Analyze(string dropComment, MigrationDoctorConfig? config = null)
    {
        var code = IndexAndDrop.Replace("{{DROP_COMMENT}}", dropComment);
        var doc = _parser.Parse("/repo", "/repo/Migrations/20240101_Change.cs", code)!;
        return _engine.Analyze("/repo", [doc], config);
    }

    // ---------- config validation ----------

    [Fact]
    public void Config_ValidFile_ParsesAllSettings()
    {
        var config = ConfigLoader.Parse("""
            {
              // comments and trailing commas are fine
              "ignoreRules": ["md008"],
              "ignorePaths": ["samples"],
              "database": "Postgres",
              "requireSuppressionReason": true,
            }
            """, "cfg.json");

        Assert.Equal(["md008"], config.IgnoreRules);
        Assert.Equal(["samples"], config.IgnorePaths);
        Assert.Equal(DatabaseEngine.PostgreSql, config.Database);
        Assert.True(config.RequireSuppressionReason);
    }

    [Theory]
    [InlineData("""{ "ignorPaths": ["x"] }""", "unknown setting \"ignorPaths\". Did you mean \"ignorePaths\"?")]
    [InlineData("""{ "ignoreRules": ["MD01"] }""", "unknown rule 'MD01'")]
    [InlineData("""{ "ignoreRules": "MD001" }""", "\"ignoreRules\" must be a list of strings")]
    [InlineData("""{ "database": "oracle" }""", "\"database\" must be one of: postgresql, sqlserver, mysql, sqlite")]
    [InlineData("""{ "requireSuppressionReason": "yes" }""", "must be true or false")]
    [InlineData("""[]""", "must contain a JSON object")]
    [InlineData("{\n  \"ignoreRules\": [\n  bad\n}", "invalid JSON at line 3")]
    public void Config_Problems_AreReportedWithFileAndCause(string json, string expected)
    {
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.Parse(json, "/repo/.migrationdoctor.json"));
        Assert.StartsWith("/repo/.migrationdoctor.json: ", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    // ---------- database engine ----------

    [Fact]
    public void Cli_DatabaseOption_IsParsedAndValidated()
    {
        Assert.Equal(DatabaseEngine.SqlServer, CliParser.Parse(["check", ".", "--database", "mssql"]).Database);
        Assert.Null(CliParser.Parse(["check", "."]).Database);
        Assert.Contains("Invalid --database value (got 'db2')", CliParser.Parse(["check", ".", "--database", "db2"]).ErrorMessage);
    }

    [Theory]
    [InlineData(DatabaseEngine.MySql, false, null)]
    [InlineData(DatabaseEngine.Sqlite, false, null)]
    [InlineData(DatabaseEngine.PostgreSql, true, "Npgsql:CreatedConcurrently")]
    [InlineData(DatabaseEngine.SqlServer, true, "SqlServer:Online")]
    [InlineData(DatabaseEngine.Auto, true, "CREATE INDEX CONCURRENTLY")]
    public void Database_TunesTheIndexRule(DatabaseEngine database, bool flagged, string? fixMentions)
    {
        var report = Analyze("", MigrationDoctorConfig.Empty with { Database = database });

        var md009 = report.Hazards.SingleOrDefault(h => h.Code == "MD009");
        Assert.Equal(flagged, md009 is not null);
        if (fixMentions is not null)
        {
            Assert.Contains(fixMentions, md009!.ExpandContractFix);
        }

        Assert.Equal(database, report.Database);
    }

    // ---------- suppressions ----------

    [Theory]
    [InlineData("// migration-doctor-ignore: MD001 -- Legacy unused since v2.4", new[] { "MD001" }, true)]
    [InlineData("// migration-doctor-ignore: MD001, MD004 phase 2 of rename", new[] { "MD001", "MD004" }, true)]
    [InlineData("// migration-doctor-ignore: MD001", new[] { "MD001" }, false)]
    [InlineData("/* migration-doctor-ignore: MD001 */", new[] { "MD001" }, false)]
    [InlineData("-- migration-doctor-ignore: * -- legacy data import", new[] { "*" }, true)]
    public void SuppressionParser_ReadsCodesAndWhetherAReasonIsGiven(string line, string[] codes, bool hasReason)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SuppressionParser.ParseInto(line, set);

        foreach (var code in codes)
        {
            Assert.Contains(code, set);
            Assert.Equal(!hasReason, set.Contains(SuppressionParser.NoReasonPrefix + code));
        }

        Assert.Equal(codes.Length * (hasReason ? 1 : 2), set.Count);
    }

    [Fact]
    public void Suppression_WithoutReason_IsHonoredByDefault_AndCounted()
    {
        var report = Analyze("// migration-doctor-ignore: MD001");

        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD001");
        Assert.Equal(1, report.SuppressedCount);
    }

    [Fact]
    public void RequireSuppressionReason_KeepsReasonlessFindingsVisibleWithANote()
    {
        var config = MigrationDoctorConfig.Empty with { RequireSuppressionReason = true };

        var reasonless = Analyze("// migration-doctor-ignore: MD001", config);
        var md001 = Assert.Single(reasonless.Hazards, h => h.Code == "MD001");
        Assert.Contains("was ignored because it gives no reason", md001.Message);
        Assert.Equal(0, reasonless.SuppressedCount);

        var withReason = Analyze("// migration-doctor-ignore: MD001 -- Legacy unused since v2.4", config);
        Assert.DoesNotContain(withReason.Hazards, h => h.Code == "MD001");
        Assert.Equal(1, withReason.SuppressedCount);

        // The note is only added where a suppression was refused.
        Assert.DoesNotContain("no reason", Assert.Single(withReason.Hazards, h => h.Code == "MD009").Message);
    }
}
