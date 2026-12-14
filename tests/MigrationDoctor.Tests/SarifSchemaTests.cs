using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using MigrationDoctor.Reporters;
using MigrationDoctor.Rules;
using NJsonSchema;
using Xunit;

namespace MigrationDoctor.Tests;

/// <summary>
/// Validates SARIF output against the official OASIS SARIF 2.1.0 JSON schema, which is what
/// GitHub Code Scanning and other SARIF consumers expect.
/// </summary>
public sealed class SarifSchemaTests
{
    private static readonly Lazy<JsonSchema> Schema = new(() =>
        JsonSchema.FromJsonAsync(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schemas", "sarif-schema-2.1.0.json")))
            .GetAwaiter().GetResult());

    private static void AssertValid(string sarif)
    {
        var errors = Schema.Value.Validate(sarif);
        Assert.True(errors.Count == 0, "SARIF schema violations:\n" + string.Join("\n", errors.Select(e => $"{e.Path}: {e.Kind}")));
    }

    [Fact]
    public void Validator_RejectsInvalidSarif()
    {
        // Guards the guard: a missing required "runs" and a wrong "version" must fail.
        Assert.NotEmpty(Schema.Value.Validate("""{ "version": "9.9", "$schema": "x" }"""));
    }

    [Fact]
    public void EmptyReport_IsValidSarif()
    {
        var report = new MigrationReport("/repo", DateTimeOffset.UtcNow, 0, 0, [], []);
        AssertValid(SarifReporter.Format(report));
    }

    [Fact]
    public void RealFindingsOfEverySeverity_AreValidSarif()
    {
        const string code = """
            using Microsoft.EntityFrameworkCore.Migrations;

            public partial class Risky : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.DropColumn(name: "Legacy", table: "Users");
                    migrationBuilder.RenameColumn(name: "Total", table: "Orders", newName: "Amount");
                    migrationBuilder.CreateIndex(name: "IX_Orders_CustomerId", table: "Orders", column: "CustomerId");
                    migrationBuilder.AddColumn<string>(name: "Region", table: "Orders", nullable: true);
                    migrationBuilder.Sql("UPDATE Orders SET Region = 'EU' -- \"quoted\" <text> & more");
                }

                protected override void Down(MigrationBuilder migrationBuilder) { }
            }
            """;

        var doc = new EfCoreRoslynParser().Parse("/repo", "/repo/Migrations/20240101_Risky.cs", code)!;
        var report = new MigrationRuleEngine().Analyze("/repo", [doc]);

        Assert.Contains(report.Hazards, h => h.Severity == HazardSeverity.Error);
        Assert.Contains(report.Hazards, h => h.Severity == HazardSeverity.Warning);
        Assert.Contains(report.Hazards, h => h.Severity == HazardSeverity.Info);
        AssertValid(SarifReporter.Format(report));
    }
}
