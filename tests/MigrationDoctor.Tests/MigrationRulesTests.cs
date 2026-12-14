using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using MigrationDoctor.Rules;
using Xunit;

namespace MigrationDoctor.Tests;

public sealed class MigrationRulesTests
{
    private readonly EfCoreRoslynParser _parser = new();
    private readonly MigrationRuleEngine _engine = new();

    [Fact]
    public void Analyze_DetectsAllEightHazardsOnUnsafeMigration()
    {
        const string code = """
            using Microsoft.EntityFrameworkCore.Migrations;

            public partial class HazardousMigration : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.DropColumn(name: "OldCol", table: "Users");
                    migrationBuilder.DropTable(name: "OldLogs");
                    migrationBuilder.AddColumn<string>(name: "TaxId", table: "Users", nullable: false);
                    migrationBuilder.RenameColumn(name: "Name", table: "Users", newName: "FullName");
                    migrationBuilder.AlterColumn<string>(name: "Bio", table: "Users", nullable: false);
                    migrationBuilder.Sql("TRUNCATE TABLE AuditEvents");
                    migrationBuilder.AddForeignKey(name: "FK_Orders_Users", table: "Orders", column: "UserId", principalTable: "Users");
                }

                protected override void Down(MigrationBuilder migrationBuilder)
                {
                }
            }
            """;

        var doc = _parser.Parse("/repo", "/repo/Migrations/HazardousMigration.cs", code)!;
        var report = _engine.Analyze("/repo", [doc]);

        Assert.Contains(report.Hazards, h => h.Code == "MD001" && h.Severity == HazardSeverity.Error);
        Assert.Contains(report.Hazards, h => h.Code == "MD002" && h.Severity == HazardSeverity.Error);
        Assert.Contains(report.Hazards, h => h.Code == "MD003" && h.Severity == HazardSeverity.Error);
        Assert.Contains(report.Hazards, h => h.Code == "MD004" && h.Severity == HazardSeverity.Error);
        Assert.Contains(report.Hazards, h => h.Code == "MD005" && h.Severity == HazardSeverity.Warning);
        Assert.Contains(report.Hazards, h => h.Code == "MD006" && h.Severity == HazardSeverity.Error);
        Assert.Contains(report.Hazards, h => h.Code == "MD007" && h.Severity == HazardSeverity.Warning);
        Assert.Contains(report.Hazards, h => h.Code == "MD008" && h.Severity == HazardSeverity.Info);
    }

    [Fact]
    public void Analyze_SafeExpandMigrationWithIndexedFkAndDown_HasZeroHazards()
    {
        const string code = """
            using Microsoft.EntityFrameworkCore.Migrations;

            public partial class SafeMigration : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.AddColumn<string>(name: "Nickname", table: "Users", nullable: true);
                    migrationBuilder.AddColumn<int>(name: "Status", table: "Users", nullable: false, defaultValue: 0);
                    migrationBuilder.CreateIndex(name: "IX_Orders_UserId", table: "Orders", column: "UserId")
                        .Annotation("Npgsql:CreatedConcurrently", true);
                    migrationBuilder.AddForeignKey(name: "FK_Orders_Users", table: "Orders", column: "UserId", principalTable: "Users");
                }

                protected override void Down(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.DropForeignKey(name: "FK_Orders_Users", table: "Orders");
                    migrationBuilder.DropIndex(name: "IX_Orders_UserId", table: "Orders");
                    migrationBuilder.DropColumn(name: "Status", table: "Users");
                    migrationBuilder.DropColumn(name: "Nickname", table: "Users");
                }
            }
            """;

        var doc = _parser.Parse("/repo", "/repo/Migrations/SafeMigration.cs", code)!;
        var report = _engine.Analyze("/repo", [doc]);

        Assert.Empty(report.Hazards);
    }

    [Fact]
    public void Analyze_HonorsInlineCommentAndConfigRuleSuppressions()
    {
        const string code = """
            using Microsoft.EntityFrameworkCore.Migrations;

            public partial class Phase2Contract : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    // migration-doctor-ignore: MD001 -- removed from app in v2.1
                    migrationBuilder.DropColumn(name: "LegacyCol", table: "Users");
                }

                protected override void Down(MigrationBuilder migrationBuilder)
                {
                }
            }
            """;

        var doc = _parser.Parse("/repo", "/repo/Migrations/Phase2Contract.cs", code)!;
        var config = new MigrationDoctorConfig(IgnoreRules: ["MD008"], IgnorePaths: []);
        var report = _engine.Analyze("/repo", [doc], config);

        Assert.Empty(report.Hazards);
    }

    [Fact]
    public void Analyze_DetectsEfCoreMD010_MD011_MD012_AndSkipsNewTablesForMD011()
    {
        const string code = """
            using Microsoft.EntityFrameworkCore.Migrations;

            public partial class ConstraintsAndBackfill : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    // Newly created table: unique index on NewAudit should NOT trigger MD011
                    migrationBuilder.CreateTable(name: "NewAudit", columns: table => new { Id = table.Column<int>() });
                    migrationBuilder.CreateIndex(name: "IX_NewAudit_Code", table: "NewAudit", column: "Code", unique: true);

                    // Existing table Users: triggers MD010, MD011, and MD012 (AlterColumn + UpdateData)
                    migrationBuilder.DropUniqueConstraint(name: "AK_Users_Legacy", table: "Users");
                    migrationBuilder.CreateIndex(name: "IX_Users_Email", table: "Users", column: "Email", unique: true);
                    migrationBuilder.AlterColumn<string>(name: "Name", table: "Users", nullable: true);
                    migrationBuilder.UpdateData(table: "Users", keyColumn: "Id", keyValue: 1, column: "Name", value: "Admin");
                }

                protected override void Down(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.DropTable(name: "NewAudit");
                }
            }
            """;

        var doc = _parser.Parse("/repo", "/repo/Migrations/ConstraintsAndBackfill.cs", code)!;
        var report = _engine.Analyze("/repo", [doc]);

        Assert.Single(report.Hazards, h => h.Code == "MD010");
        var md011 = Assert.Single(report.Hazards, h => h.Code == "MD011");
        Assert.Contains("Users", md011.Title);
        Assert.Single(report.Hazards, h => h.Code == "MD012");
    }
}
