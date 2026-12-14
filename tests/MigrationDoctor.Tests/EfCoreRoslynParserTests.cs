using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using Xunit;

namespace MigrationDoctor.Tests;

public sealed class EfCoreRoslynParserTests
{
    private readonly EfCoreRoslynParser _parser = new();

    [Fact]
    public void CanParse_SkipsDesignerAndSnapshotFiles()
    {
        const string code = "public partial class Init : Migration { protected override void Up(MigrationBuilder migrationBuilder) {} }";

        Assert.True(_parser.CanParse("Migrations/20261212_Init.cs", code));
        Assert.False(_parser.CanParse("Migrations/20261212_Init.Designer.cs", code));
        Assert.False(_parser.CanParse("Migrations/AppDbContextModelSnapshot.cs", code));
    }

    [Fact]
    public void Parse_ExtractsLineNumbersArgumentsNestedForeignKeysAndSuppressions()
    {
        const string code = """
            using Microsoft.EntityFrameworkCore.Migrations;

            public partial class AddOrders : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.CreateTable(
                        name: "Orders",
                        columns: table => new { Id = table.Column<int>(), UserId = table.Column<int>() },
                        constraints: table =>
                        {
                            table.ForeignKey(
                                name: "FK_Orders_Users",
                                column: x => x.UserId,
                                principalTable: "Users");
                        });

                    // migration-doctor-ignore: MD001 -- Phase 2 cleanup
                    migrationBuilder.DropColumn(name: "OldFlag", table: "Users");
                }

                protected override void Down(MigrationBuilder migrationBuilder)
                {
                    throw new NotSupportedException();
                }
            }
            """;

        var doc = _parser.Parse("/repo", "/repo/Migrations/AddOrders.cs", code);

        Assert.NotNull(doc);
        Assert.Equal("AddOrders", doc.MigrationName);
        Assert.True(doc.DownThrowsNotSupported);
        Assert.False(doc.HasDownOperations);
        Assert.Equal(3, doc.Operations.Count);

        var createTable = Assert.Single(doc.Operations, o => o.Kind == OperationKind.CreateTable);
        Assert.Equal("Orders", createTable.Table);
        Assert.Equal(7, createTable.LineNumber);

        var nestedFk = Assert.Single(doc.Operations, o => o.Kind == OperationKind.AddForeignKey);
        Assert.Equal("Orders", nestedFk.Table);
        Assert.Equal("Users", nestedFk.ReferencedTable);
        Assert.Equal(["UserId"], nestedFk.Columns);

        var dropCol = Assert.Single(doc.Operations, o => o.Kind == OperationKind.DropColumn);
        Assert.Equal("Users", dropCol.Table);
        Assert.Equal("OldFlag", dropCol.Column);
        Assert.NotNull(dropCol.SuppressedRules);
        Assert.Contains("MD001", dropCol.SuppressedRules);
    }

    [Fact]
    public void CreateIndex_OnExistingTable_IsFlaggedUnlessBuiltOnline()
    {
        const string code = """
            using Microsoft.EntityFrameworkCore.Migrations;

            public partial class AddIndexes : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.CreateTable(name: "Invoices", columns: table => new { Id = table.Column<int>() });
                    migrationBuilder.CreateIndex(name: "IX_Invoices_Id", table: "Invoices", column: "Id");
                    migrationBuilder.CreateIndex(name: "IX_Orders_CustomerId", table: "Orders", column: "CustomerId");
                    migrationBuilder.CreateIndex(name: "IX_Orders_Status", table: "Orders", column: "Status")
                        .Annotation("Npgsql:CreatedConcurrently", true);
                    migrationBuilder.CreateIndex(name: "IX_Orders_Date", table: "Orders", column: "Date")
                        .Annotation("SqlServer:Online", true);
                }

                protected override void Down(MigrationBuilder migrationBuilder) { }
            }
            """;

        var doc = _parser.Parse("/repo", "/repo/Migrations/20240101_AddIndexes.cs", code)!;
        var report = new MigrationDoctor.Rules.MigrationRuleEngine().Analyze("/repo", [doc]);

        // Only the plain index on the existing Orders table blocks writes.
        var md009 = Assert.Single(report.Hazards, h => h.Code == "MD009");
        Assert.Equal(9, md009.LineNumber);
    }

    [Theory]
    [InlineData("/repo/util/SqliteMigrations/Migrations/20240101_AddIndex.cs")]
    [InlineData("/repo/util/MySqlMigrations/Migrations/20240101_AddIndex.cs")]
    public void CreateIndex_InSqliteOrMySqlMigration_IsNotFlagged(string path)
    {
        const string code = """
            using Microsoft.EntityFrameworkCore.Migrations;

            public partial class AddIndex : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.CreateIndex(name: "IX_Orders_CustomerId", table: "Orders", column: "CustomerId");
                }

                protected override void Down(MigrationBuilder migrationBuilder) { }
            }
            """;

        var doc = _parser.Parse("/repo", path, code)!;
        var report = new MigrationDoctor.Rules.MigrationRuleEngine().Analyze("/repo", [doc]);

        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD009");
    }
}
