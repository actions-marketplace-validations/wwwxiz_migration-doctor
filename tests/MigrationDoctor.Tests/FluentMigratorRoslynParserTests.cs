using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using MigrationDoctor.Rules;
using Xunit;

namespace MigrationDoctor.Tests;

public sealed class FluentMigratorRoslynParserTests
{
    private readonly FluentMigratorRoslynParser _parser = new();
    private readonly MigrationRuleEngine _engine = new();

    [Fact]
    public void Parse_ExtractsFluentMigratorChainsAndDetectsHazards()
    {
        const string code = """
            using FluentMigrator;

            [Migration(2026121201)]
            public class AlterAccounts : Migration
            {
                public override void Up()
                {
                    Delete.Column("OldCode").FromTable("Accounts");
                    Delete.Table("LegacyAudit");
                    Alter.Table("Accounts").AddColumn("Region").AsString(32).NotNullable();
                    Rename.Column("Email").OnTable("Accounts").To("PrimaryEmail");
                    Create.ForeignKey("FK_Orders_Accounts").FromTable("Orders").ForeignColumn("AccountId").ToTable("Accounts");
                    Delete.PrimaryKey("PK_Accounts").FromTable("Accounts");
                    Create.UniqueConstraint("UQ_Accounts_TaxId").OnTable("Accounts").Column("TaxId");
                    Update.Table("Accounts").Set(new { Active = true }).AllRows();
                }

                public override void Down()
                {
                }
            }
            """;

        Assert.True(_parser.CanParse("Migrations/AlterAccounts.cs", code));
        var doc = _parser.Parse("/repo", "/repo/Migrations/AlterAccounts.cs", code);
        Assert.NotNull(doc);
        Assert.Equal("FluentMigrator", doc.Framework);
        Assert.False(doc.HasDownOperations);

        var report = _engine.Analyze("/repo", [doc]);
        Assert.Contains(report.Hazards, h => h.Code == "MD001");
        Assert.Contains(report.Hazards, h => h.Code == "MD002");
        Assert.Contains(report.Hazards, h => h.Code == "MD003");
        Assert.Contains(report.Hazards, h => h.Code == "MD004");
        Assert.Contains(report.Hazards, h => h.Code == "MD007");
        Assert.Contains(report.Hazards, h => h.Code == "MD008");
        Assert.Contains(report.Hazards, h => h.Code == "MD010");
        Assert.Contains(report.Hazards, h => h.Code == "MD011");
        Assert.Contains(report.Hazards, h => h.Code == "MD012");
    }

    [Fact]
    public void Parse_AutoReversingMigration_IsTreatedAsReversibleAndSafe()
    {
        const string code = """
            using FluentMigrator;

            [Migration(2026121202)]
            public class SafeAutoReversing : AutoReversingMigration
            {
                public override void Up()
                {
                    Create.Table("Invoices")
                        .WithColumn("Id").AsInt32().PrimaryKey()
                        .WithColumn("AccountId").AsInt32().ForeignKey("Accounts", "Id");

                    Create.Index("IX_Invoices_AccountId").OnTable("Invoices").OnColumn("AccountId");
                }
            }
            """;

        var doc = _parser.Parse("/repo", "/repo/Migrations/SafeAutoReversing.cs", code)!;
        Assert.True(doc.HasDownOperations);

        var report = _engine.Analyze("/repo", [doc]);
        Assert.Empty(report.Hazards);
    }

    [Fact]
    public void Parse_ForwardOnlyMigration_FlagsMD008()
    {
        const string code = """
            using FluentMigrator;

            [Migration(2026121203)]
            public class OneWayAddNullable : ForwardOnlyMigration
            {
                public override void Up()
                {
                    Alter.Table("Accounts").AddColumn("Nickname").AsString(64).Nullable();
                }
            }
            """;

        var doc = _parser.Parse("/repo", "/repo/Migrations/OneWayAddNullable.cs", code)!;
        var report = _engine.Analyze("/repo", [doc]);

        var hazard = Assert.Single(report.Hazards);
        Assert.Equal("MD008", hazard.Code);
    }

    [Fact]
    public void CreateIndex_WithOnlineOption_IsNotFlagged()
    {
        var parser = new FluentMigratorRoslynParser();
        const string code = """
            using FluentMigrator;

            [Migration(2026121299)]
            public class AddIndexes : Migration
            {
                public override void Up()
                {
                    Create.Index("IX_Orders_Status").OnTable("Orders").OnColumn("Status").Ascending().WithOptions().Online();
                    Create.Index("IX_Orders_Date").OnTable("Orders").OnColumn("Date");
                }

                public override void Down() { }
            }
            """;

        var doc = parser.Parse("/repo", "/repo/Migrations/2026121299_AddIndexes.cs", code)!;
        var report = new MigrationDoctor.Rules.MigrationRuleEngine().Analyze("/repo", [doc]);

        var md009 = Assert.Single(report.Hazards, h => h.Code == "MD009");
        Assert.Contains("'Orders'", md009.Title);
        Assert.Equal(9, md009.LineNumber);
    }
}
