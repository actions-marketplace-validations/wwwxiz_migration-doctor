using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using MigrationDoctor.Rules;
using Xunit;

namespace MigrationDoctor.Tests;

public sealed class SqlMigrationParserTests : IDisposable
{
    private readonly SqlMigrationParser _parser = new();
    private readonly MigrationRuleEngine _engine = new();
    private readonly string _tempRoot;

    public SqlMigrationParserTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"migration-doctor-sql-{Guid.NewGuid():N}");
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
    public void Parse_PrismaMigrationSql_DetectsFrameworkAndHazardsWithoutFalseMD008()
    {
        var path = "/repo/prisma/migrations/20261212_alter_user/migration.sql";
        const string sql = """
            ALTER TABLE "User" DROP COLUMN "oldBio";
            ALTER TABLE "User" ADD COLUMN "country" TEXT NOT NULL;
            CREATE INDEX "User_country_idx" ON "User"("country");
            ALTER TABLE "User" ADD CONSTRAINT "User_email_key" UNIQUE ("email");
            """;

        Assert.True(_parser.CanParse(path, sql));
        var doc = _parser.Parse("/repo", path, sql)!;

        Assert.Equal("Prisma", doc.Framework);
        Assert.Equal("20261212_alter_user", doc.MigrationName);
        Assert.False(doc.SupportsDownRollback);

        var report = _engine.Analyze("/repo", [doc]);
        Assert.Contains(report.Hazards, h => h.Code == "MD001");
        Assert.Contains(report.Hazards, h => h.Code == "MD003");
        Assert.Contains(report.Hazards, h => h.Code == "MD009");
        Assert.Contains(report.Hazards, h => h.Code == "MD011");
        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD008");
    }

    [Fact]
    public void Parse_MultiClauseAlterTable_AnalyzesEveryClause()
    {
        // Prisma emits one ALTER TABLE per table with comma-separated actions.
        var path = "/repo/prisma/migrations/20240201000000_drop_name/migration.sql";
        const string sql = """
            -- AlterTable
            ALTER TABLE "User" DROP COLUMN "name",
            ADD COLUMN     "role" TEXT NOT NULL,
            ADD COLUMN     "balance" NUMERIC(10,2) NOT NULL DEFAULT 0,
            ALTER COLUMN "email" SET NOT NULL;
            """;

        var doc = _parser.Parse("/repo", path, sql)!;
        var report = _engine.Analyze("/repo", [doc]);

        Assert.Contains(report.Hazards, h => h.Code == "MD001" && h.Title.Contains("User.name"));
        var md003 = Assert.Single(report.Hazards, h => h.Code == "MD003");
        Assert.Contains("User.role", md003.Title); // NUMERIC(10,2) with DEFAULT must not be flagged or mis-split
        Assert.Contains(report.Hazards, h => h.Code == "MD005" && h.Title.Contains("User.email"));
    }

    [Fact]
    public void Parse_MultiClauseAlterTable_ReportsEachClauseAtItsOwnLineAndMergesSameColumn()
    {
        var path = "/repo/prisma/migrations/20230621_float/migration.sql";
        const string sql = """
            -- AlterTable
            ALTER TABLE "Field" ALTER COLUMN "positionX" SET DEFAULT 0,
            ALTER COLUMN "positionX" SET DATA TYPE DECIMAL(65,30),

            ALTER COLUMN "positionY" SET NOT NULL,
            DROP COLUMN "legacy";
            """;

        var doc = _parser.Parse("/repo", path, sql)!;
        var report = _engine.Analyze("/repo", [doc]);

        var x = Assert.Single(report.Hazards, h => h.Code == "MD005" && h.Title.Contains("Field.positionX"));
        Assert.Equal(2, x.LineNumber);
        Assert.Equal(5, Assert.Single(report.Hazards, h => h.Code == "MD005" && h.Title.Contains("Field.positionY")).LineNumber);
        Assert.Equal(6, Assert.Single(report.Hazards, h => h.Code == "MD001").LineNumber);
    }

    [Theory]
    [InlineData("ALTER TABLE \"Signature\" DROP CONSTRAINT \"Signature_recipientId_fkey\";")]
    [InlineData("ALTER TABLE [Orders] DROP CONSTRAINT [FK_Orders_Customers_CustomerId];")]
    [InlineData("ALTER TABLE [Orders] DROP CONSTRAINT [DF_Orders_Status];")]
    [InlineData("ALTER TABLE orders DROP CONSTRAINT orders_total_check;")]
    public void Parse_DroppingForeignKeyCheckOrDefaultConstraint_IsNotFlagged(string sql)
    {
        var doc = _parser.Parse("/repo", "/repo/migrations/001.sql", sql)!;
        Assert.DoesNotContain(_engine.Analyze("/repo", [doc]).Hazards, h => h.Code == "MD010");
    }

    [Theory]
    [InlineData("ALTER TABLE \"User\" DROP CONSTRAINT \"User_pkey\";", "PrimaryKey")]
    [InlineData("ALTER TABLE users DROP CONSTRAINT users_email_key;", "UniqueConstraint")]
    [InlineData("ALTER TABLE users DROP CONSTRAINT some_rule;", "Constraint")]
    public void Parse_DroppingPrimaryKeyUniqueOrUnknownConstraint_IsStillFlagged(string sql, string kind)
    {
        var doc = _parser.Parse("/repo", "/repo/migrations/001.sql", sql)!;
        var hazard = Assert.Single(_engine.Analyze("/repo", [doc]).Hazards, h => h.Code == "MD010");
        Assert.StartsWith($"Dropping {kind}", hazard.Title);
    }

    [Fact]
    public void Parse_IfExistsAndIfNotExists_ParseTheRealTableAndColumn()
    {
        const string sql = """
            ALTER TABLE translations
            ADD COLUMN IF NOT EXISTS state varchar(20) NOT NULL;
            ALTER TABLE IF EXISTS accounts DROP COLUMN IF EXISTS legacy;
            """;

        var doc = _parser.Parse("/repo", "/repo/migrations/000150_state.up.sql", sql)!;
        var report = _engine.Analyze("/repo", [doc]);

        Assert.Contains(report.Hazards, h => h.Code == "MD003" && h.Title.Contains("'translations.state'"));
        Assert.Contains(report.Hazards, h => h.Code == "MD001" && h.Title.Contains("'accounts.legacy'"));
    }

    [Theory]
    [InlineData("/repo/db/schema.sql")]
    [InlineData("/repo/db/structure.sql")]
    [InlineData("/repo/schema_dump_2024.sql")]
    [InlineData("/repo/app.schema.sql")]
    [InlineData("/repo/db/seeds/users.sql")]
    [InlineData("/repo/docker-entrypoint-initdb.d/01.sql")]
    public void CanParse_SkipsSchemaDumpsSeedsAndFixtures(string path)
    {
        const string sql = "DROP TABLE IF EXISTS users;\nCREATE TABLE users (id int primary key);";
        Assert.False(_parser.CanParse(path, sql));
    }

    [Theory]
    [InlineData("/repo/db/migrations/001_init.sql")]
    [InlineData("/repo/drizzle/0000_init.sql")]
    [InlineData("/repo/scripts/Script0001-AddUsers.sql")]
    public void CanParse_StillAcceptsRealMigrations(string path)
    {
        const string sql = "ALTER TABLE users ADD COLUMN notes TEXT;";
        Assert.True(_parser.CanParse(path, sql));
    }

    [Fact]
    public void Parse_ConcurrentIndexAndDefaultValue_PassCleanly()
    {
        var path = "/repo/drizzle/0001_safe.sql";
        const string sql = """
            ALTER TABLE "orders" ADD COLUMN "notes" TEXT;
            ALTER TABLE "orders" ADD COLUMN "priority" INT NOT NULL DEFAULT 0;
            CREATE INDEX CONCURRENTLY "orders_priority_idx" ON "orders"("priority");
            -- migration-doctor-ignore: MD001
            ALTER TABLE "orders" DROP COLUMN "retired_flag";
            """;

        var doc = _parser.Parse("/repo", path, sql)!;
        Assert.Equal("Drizzle", doc.Framework);

        var report = _engine.Analyze("/repo", [doc]);
        Assert.Empty(report.Hazards);
    }

    [Fact]
    public void Parse_SqlServerOnlineIndex_IsTreatedAsConcurrent()
    {
        var path = "/repo/migrations/002_sqlserver.sql";
        const string sql = """
            CREATE NONCLUSTERED INDEX [IX_Invoices_CreatedAt] ON [dbo].[Invoices] ([CreatedAt] DESC) WITH (ONLINE = ON);
            """;

        var doc = _parser.Parse("/repo", path, sql)!;
        var report = _engine.Analyze("/repo", [doc]);
        Assert.Empty(report.Hazards);
    }

    [Fact]
    public void Parse_GooseSql_SplitsUpAndDownCorrectly()
    {
        var path = "/repo/db/migrations/2026121201_goose.sql";
        const string sql = """
            -- +goose Up
            ALTER TABLE payments ADD COLUMN memo TEXT;

            -- +goose Down
            ALTER TABLE payments DROP COLUMN memo;
            """;

        var doc = _parser.Parse("/repo", path, sql)!;
        Assert.Equal("Goose", doc.Framework);
        Assert.True(doc.HasDownOperations);

        // Notice DROP COLUMN is only in +goose Down, so Up should have 0 hazards!
        var report = _engine.Analyze("/repo", [doc]);
        Assert.Empty(report.Hazards);
    }

    [Fact]
    public void Parse_GolangMigrate_ChecksSiblingDownSqlFile()
    {
        var upPath = Path.Combine(_tempRoot, "0001_add_notes.up.sql");
        var downPath = Path.Combine(_tempRoot, "0001_add_notes.down.sql");
        File.WriteAllText(upPath, "ALTER TABLE users ADD COLUMN notes TEXT;");

        // Without .down.sql -> flags MD008
        var docWithoutDown = _parser.Parse(_tempRoot, upPath, File.ReadAllText(upPath))!;
        Assert.Equal("golang-migrate", docWithoutDown.Framework);
        Assert.False(docWithoutDown.HasDownOperations);
        Assert.Single(_engine.Analyze(_tempRoot, [docWithoutDown]).Hazards, h => h.Code == "MD008");

        // With .down.sql -> 0 hazards, and .down.sql itself is skipped by CanParse
        File.WriteAllText(downPath, "ALTER TABLE users DROP COLUMN notes;");
        Assert.False(_parser.CanParse(downPath, File.ReadAllText(downPath)));

        var docWithDown = _parser.Parse(_tempRoot, upPath, File.ReadAllText(upPath))!;
        Assert.True(docWithDown.HasDownOperations);
        Assert.Empty(_engine.Analyze(_tempRoot, [docWithDown]).Hazards);
    }
}
