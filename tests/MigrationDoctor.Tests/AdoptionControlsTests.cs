using MigrationDoctor.Cli;
using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using MigrationDoctor.Reporters;
using MigrationDoctor.Rules;
using MigrationDoctor.Services;
using Xunit;

namespace MigrationDoctor.Tests;

/// <summary>Phase 1 of docs/spec-roadmap-2026.md: severity overrides, suppression expiry, database auto-detection.</summary>
public sealed class AdoptionControlsTests
{
    private readonly EfCoreRoslynParser _parser = new();
    private readonly MigrationRuleEngine _engine = new();
    private static readonly DateOnly Today = new(2027, 3, 1);

    /// <summary>Drops a column (MD001, error) with an empty Down (MD008, error).</summary>
    private const string DropMigration = """
        using Microsoft.EntityFrameworkCore.Migrations;

        public partial class Change : Migration
        {
            protected override void Up(MigrationBuilder migrationBuilder)
            {
                {{COMMENT}}
                migrationBuilder.DropColumn(name: "Legacy", table: "Orders");
            }

            protected override void Down(MigrationBuilder migrationBuilder) { }
        }
        """;

    private MigrationReport Analyze(string comment = "", MigrationDoctorConfig? config = null, DateOnly? today = null)
    {
        var doc = _parser.Parse("/repo", "/repo/Migrations/20240101_Change.cs", DropMigration.Replace("{{COMMENT}}", comment))!;
        return _engine.Analyze("/repo", [doc], config, today ?? Today);
    }

    private static MigrationDoctorConfig Config(string json) => ConfigLoader.Parse(json, "cfg.json");

    // ---------- 1.1 severity overrides ----------

    [Fact]
    public void Rules_ParsesEveryLevel_CaseInsensitively()
    {
        var config = Config("""{ "rules": { "md001": "Info", "MD006": "off", "MD008": "warning", "MD012": "ERROR" } }""");

        Assert.Equal(RuleLevel.Info, config.RuleLevels!["MD001"]);
        Assert.Equal(RuleLevel.Off, config.RuleLevels["MD006"]);
        Assert.Equal(RuleLevel.Warning, config.RuleLevels["MD008"]);
        Assert.Equal(RuleLevel.Error, config.RuleLevels["MD012"]);
        Assert.Contains("MD006", config.DisabledRules);
    }

    [Theory]
    [InlineData("""{ "rules": { "MD099": "warning" } }""", "unknown rule 'MD099' in \"rules\"")]
    [InlineData("""{ "rules": { "MD008": "warn" } }""", "MD008 must be one of: off, info, warning, error (got \"warn\")")]
    [InlineData("""{ "rules": { "MD008": 1 } }""", "MD008 must be one of: off, info, warning, error (got 1)")]
    [InlineData("""{ "rules": ["MD008"] }""", "\"rules\" must be an object of rule code to level")]
    [InlineData("""{ "ignoreRules": ["MD008"], "rules": { "MD008": "warning" } }""", "MD008 is in \"ignoreRules\" and also set to \"warning\" in \"rules\"; keep one.")]
    public void Rules_InvalidValues_AreConfigErrors(string json, string expected)
    {
        var ex = Assert.Throws<ConfigException>(() => Config(json));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Rules_IgnoreRulesAndOff_ForTheSameRule_IsAllowed()
    {
        var config = Config("""{ "ignoreRules": ["MD008"], "rules": { "MD008": "off" } }""");
        Assert.Contains("MD008", config.DisabledRules);
    }

    [Fact]
    public void Rules_LoweredToWarning_FailsOnlyUnderStrict()
    {
        var report = Analyze(config: Config("""{ "rules": { "MD001": "warning", "MD008": "warning" } }"""));

        Assert.All(report.Hazards, h => Assert.Equal(HazardSeverity.Warning, h.Severity));
        Assert.Equal(0, ExitCodePolicy.For(report, strict: false));
        Assert.Equal(1, ExitCodePolicy.For(report, strict: true));
    }

    [Fact]
    public void Rules_LoweredToInfo_NeverFails()
    {
        var report = Analyze(config: Config("""{ "rules": { "MD001": "info", "MD008": "info" } }"""));

        Assert.Equal(2, report.InfoCount);
        Assert.Equal(0, ExitCodePolicy.For(report, strict: true));
    }

    [Fact]
    public void Rules_RaisedToError_ShowsInSarifLevel()
    {
        var doc = _parser.Parse("/repo", "/repo/Migrations/20240101_Index.cs", """
            using Microsoft.EntityFrameworkCore.Migrations;
            public partial class Index : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.CreateIndex(name: "IX_Orders_CustomerId", table: "Orders", column: "CustomerId");
                }
                protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropIndex(name: "IX_Orders_CustomerId", table: "Orders");
            }
            """)!;
        var report = _engine.Analyze("/repo", [doc], Config("""{ "rules": { "MD009": "error" } }"""), Today);

        Assert.Equal(HazardSeverity.Error, Assert.Single(report.Hazards).Severity);
        Assert.Contains("\"level\": \"error\"", SarifReporter.Format(report));
    }

    [Fact]
    public void Rules_Off_BehavesExactlyLikeIgnoreRules()
    {
        var viaOff = Analyze(config: Config("""{ "rules": { "MD008": "off" } }"""));
        var viaIgnore = Analyze(config: Config("""{ "ignoreRules": ["MD008"] }"""));

        Assert.Equal(viaIgnore.Hazards, viaOff.Hazards);
        Assert.Equal(viaIgnore.SuppressedCount, viaOff.SuppressedCount);
        Assert.DoesNotContain(viaOff.Hazards, h => h.Code == "MD008");
    }

    [Fact]
    public void Rules_DoNotUnhideSuppressedFindings()
    {
        var report = Analyze("// migration-doctor-ignore: MD001 -- column unused since v5",
            Config("""{ "rules": { "MD001": "error" } }"""));

        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD001");
        Assert.Equal(1, report.SuppressedCount);
    }

    // ---------- 1.2 suppression expiry ----------

    [Fact]
    public void Until_IsParsedAfterTheCodes_AndTheRestIsTheReason()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SuppressionParser.ParseInto("-- migration-doctor-ignore: MD001, MD003 until=2027-03-01 -- column unused since v5", set);

        Assert.Equal("2027-03-01", SuppressionParser.UntilOf(set, "MD001"));
        Assert.Equal("2027-03-01", SuppressionParser.UntilOf(set, "MD003"));
        Assert.DoesNotContain(SuppressionParser.NoReasonPrefix + "MD001", set);
    }

    [Fact]
    public void Until_InTheFuture_HidesTheFinding()
    {
        var report = Analyze("// migration-doctor-ignore: MD001 until=2027-03-02 -- dropped after the March release");

        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD001");
        Assert.Equal(1, report.SuppressedCount);
    }

    [Theory]
    [InlineData("2027-03-01")] // on the date itself
    [InlineData("2026-12-31")] // after it
    public void Until_Reached_ShowsTheFindingWithANote(string until)
    {
        var report = Analyze($"// migration-doctor-ignore: MD001 until={until} -- dropped after the March release");

        var md001 = Assert.Single(report.Hazards, h => h.Code == "MD001");
        Assert.Equal(HazardSeverity.Error, md001.Severity);
        Assert.EndsWith($"The inline suppression for MD001 expired on {until}.", md001.Message);
        Assert.Equal(0, report.SuppressedCount);
    }

    [Theory]
    [InlineData("2027-02-30")]
    [InlineData("soon")]
    [InlineData("")]
    public void Until_Invalid_NeverSuppresses(string until)
    {
        var report = Analyze($"// migration-doctor-ignore: MD001 until={until} -- dropped after the March release");

        var md001 = Assert.Single(report.Hazards, h => h.Code == "MD001");
        Assert.EndsWith($"The inline suppression for MD001 has an invalid until date \"{until}\"; use YYYY-MM-DD.", md001.Message);
    }

    [Fact]
    public void Until_WorksForFileLevelAndWildcardSuppressions()
    {
        var code = "// migration-doctor-ignore: * until=2027-01-01 -- legacy file\n" + DropMigration.Replace("{{COMMENT}}", "");
        var doc = _parser.Parse("/repo", "/repo/Migrations/20240101_Change.cs", code)!;

        var expired = _engine.Analyze("/repo", [doc], null, Today);
        Assert.Contains(expired.Hazards, h => h.Code == "MD001" && h.Message.EndsWith("The inline suppression for MD001 expired on 2027-01-01."));
        Assert.Contains(expired.Hazards, h => h.Code == "MD008" && h.Message.EndsWith("The inline suppression for MD008 expired on 2027-01-01."));

        var active = _engine.Analyze("/repo", [doc], null, new DateOnly(2026, 12, 31));
        Assert.Empty(active.Hazards);
        Assert.Equal(2, active.SuppressedCount);
    }

    [Fact]
    public void Until_AloneIsNotAReason_AndBothNotesAppearWhenBothApply()
    {
        var config = Config("""{ "requireSuppressionReason": true }""");

        var notExpired = Analyze("// migration-doctor-ignore: MD001 until=2027-06-01", config);
        var refused = Assert.Single(notExpired.Hazards, h => h.Code == "MD001");
        Assert.Contains("was ignored because it gives no reason", refused.Message);
        Assert.DoesNotContain("expired", refused.Message);

        var expired = Analyze("// migration-doctor-ignore: MD001 until=2027-01-01", config);
        var both = Assert.Single(expired.Hazards, h => h.Code == "MD001");
        Assert.Contains("expired on 2027-01-01", both.Message);
        Assert.Contains("was ignored because it gives no reason", both.Message);
    }

    [Fact]
    public void Until_AppliesToSqlComments()
    {
        var sql = """
            -- migration-doctor-ignore: MD001 until=2027-01-01 -- column unused since v5
            ALTER TABLE orders DROP COLUMN legacy;
            """;
        var doc = new SqlMigrationParser().Parse("/repo", "/repo/migrations/001_drop.sql", sql)!;

        var hazard = Assert.Single(_engine.Analyze("/repo", [doc], null, Today).Hazards, h => h.Code == "MD001");
        Assert.EndsWith("The inline suppression for MD001 expired on 2027-01-01.", hazard.Message);
    }

    // ---------- 1.3 database auto-detection ----------

    private sealed class TempRepo : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("md-detect-").FullName;

        public string Write(string relativePath, string content = "")
        {
            var full = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return full;
        }

        public (DatabaseEngine Engine, string? Source) Detect(string migration) => new DatabaseDetector(Root).Detect(Write(migration));

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private const string Csproj = """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="{0}" /></ItemGroup></Project>""";

    [Theory]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL", DatabaseEngine.PostgreSql)]
    [InlineData("Aspire.Npgsql.EntityFrameworkCore.PostgreSQL", DatabaseEngine.PostgreSql)]
    [InlineData("Microsoft.EntityFrameworkCore.SqlServer", DatabaseEngine.SqlServer)]
    [InlineData("Pomelo.EntityFrameworkCore.MySql", DatabaseEngine.MySql)]
    [InlineData("Microsoft.EntityFrameworkCore.Sqlite", DatabaseEngine.Sqlite)]
    [InlineData("FluentMigrator.Runner.Postgres", DatabaseEngine.PostgreSql)]
    public void Detects_ProviderPackage_InTheNearestCsproj(string package, DatabaseEngine expected)
    {
        using var repo = new TempRepo();
        repo.Write("src/Data/Data.csproj", string.Format(Csproj, package));

        var (engine, source) = repo.Detect("src/Data/Migrations/20240101_Init.cs");

        Assert.Equal(expected, engine);
        Assert.Equal($"detected: {package} in src/Data/Data.csproj", source);
    }

    [Fact]
    public void Detects_EfSnapshotProvider_ButNotAnnotationStrings()
    {
        using var repo = new TempRepo();
        repo.Write("pg/Migrations/AppModelSnapshot.cs", """
            modelBuilder.HasAnnotation("SqlServer:Clustered", false);
            NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(modelBuilder);
            """);
        repo.Write("shared/Migrations/AppModelSnapshot.cs", """modelBuilder.HasAnnotation("SqlServer:Clustered", false);""");

        Assert.Equal(DatabaseEngine.PostgreSql, repo.Detect("pg/Migrations/20240101_Init.cs").Engine);
        Assert.Equal((DatabaseEngine.Auto, (string?)null), repo.Detect("shared/Migrations/20240101_Init.cs"));
    }

    [Theory]
    [InlineData("prisma/schema.prisma", "generator client {\n  provider = \"prisma-client-js\"\n}\ndatasource db {\n  provider = \"mysql\"\n  url = env(\"DATABASE_URL\")\n}", "prisma/migrations/20240101_init/migration.sql", DatabaseEngine.MySql)]
    [InlineData("package.json", "{ \"dependencies\": { \"knex\": \"^3\", \"pg\": \"^8\" } }", "migrations/20240101_init.js", DatabaseEngine.PostgreSql)]
    [InlineData("go.mod", "module x\n\nrequire (\n\tgithub.com/jackc/pgx/v5 v5.5.0\n\tgithub.com/go-sql-driver/mysql v1.8.0 // indirect\n)\n", "db/migrations/001_init.sql", DatabaseEngine.PostgreSql)]
    [InlineData("alembic.ini", "[alembic]\nsqlalchemy.url = postgresql+psycopg://localhost/app\n", "alembic/versions/a1_init.py", DatabaseEngine.PostgreSql)]
    [InlineData("requirements.txt", "Django==5.0\nmysqlclient>=2.2\n", "shop/migrations/0001_initial.py", DatabaseEngine.MySql)]
    [InlineData("pyproject.toml", "[project]\ndependencies = [\n  \"django>=5\",\n  \"psycopg[binary]>=3.1\",\n]\n\n[project.optional-dependencies]\nmysql = [\"mysqlclient\"]\n", "shop/migrations/0001_initial.py", DatabaseEngine.PostgreSql)]
    public void Detects_EachEcosystemsProjectFile(string projectFile, string content, string migration, DatabaseEngine expected)
    {
        using var repo = new TempRepo();
        repo.Write(projectFile, content.Replace("\n", "\r\n")); // CRLF files are common on Windows checkouts

        Assert.Equal(expected, repo.Detect(migration).Engine);
    }

    [Fact]
    public void Detects_DjangoEngine_InSettingsBesideManagePy()
    {
        using var repo = new TempRepo();
        repo.Write("manage.py");
        repo.Write("mysite/settings.py", "DATABASES = {'default': {'ENGINE': 'django.db.backends.postgresql', 'NAME': 'app'}}");

        var (engine, source) = repo.Detect("shop/migrations/0001_initial.py");

        Assert.Equal(DatabaseEngine.PostgreSql, engine);
        Assert.Equal("detected: ENGINE django.db.backends.postgresql in mysite/settings.py", source);
    }

    [Fact]
    public void Ignores_DevDependenciesAndOptionalExtras()
    {
        using var repo = new TempRepo();
        repo.Write("package.json", """{ "dependencies": { "knex": "^3" }, "devDependencies": { "sqlite3": "^5" } }""");
        repo.Write("pyproject.toml", "[project]\ndependencies = [\"alembic\"]\n\n[project.optional-dependencies]\npostgres = [\"psycopg2-binary\"]\n");

        Assert.Equal((DatabaseEngine.Auto, (string?)null), repo.Detect("migrations/20240101_init.js"));
    }

    [Fact]
    public void TwoEnginesInOneFolder_IsGeneric_WithTheReason()
    {
        using var repo = new TempRepo();
        repo.Write("api/package.json", """{ "dependencies": { "pg": "^8", "better-sqlite3": "^9" } }""");

        var (engine, source) = repo.Detect("api/migrations/20240101_init.js");

        Assert.Equal(DatabaseEngine.Auto, engine);
        Assert.Equal("generic: several engines in api (PostgreSQL, SQLite)", source);
    }

    [Fact]
    public void NearestFolderWins_SoMonorepoServicesGetTheirOwnEngine()
    {
        using var repo = new TempRepo();
        repo.Write("package.json", """{ "dependencies": { "mysql2": "^3" } }""");
        repo.Write("services/billing/Billing.csproj", string.Format(Csproj, "Microsoft.EntityFrameworkCore.SqlServer"));
        repo.Write("services/orders/Orders.csproj", string.Format(Csproj, "Npgsql.EntityFrameworkCore.PostgreSQL"));

        Assert.Equal(DatabaseEngine.SqlServer, repo.Detect("services/billing/Migrations/1_Init.cs").Engine);
        Assert.Equal(DatabaseEngine.PostgreSql, repo.Detect("services/orders/Migrations/1_Init.cs").Engine);
        Assert.Equal(DatabaseEngine.MySql, repo.Detect("web/migrations/20240101_init.js").Engine);
    }

    private static MigrationDocument IndexDoc(string path, DatabaseEngine engine, string? source) =>
        new EfCoreRoslynParser().Parse("/repo", path, """
            using Microsoft.EntityFrameworkCore.Migrations;
            public partial class Index : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.CreateIndex(name: "IX_Orders_CustomerId", table: "Orders", column: "CustomerId");
                }
                protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropIndex(name: "IX_Orders_CustomerId", table: "Orders");
            }
            """)! with { Database = engine, DatabaseSource = source };

    [Fact]
    public void Report_ListsEachDetection_AndRulesUseEachFilesEngine()
    {
        var docs = new[]
        {
            IndexDoc("/repo/orders/Migrations/1_Index.cs", DatabaseEngine.PostgreSql, "detected: Npgsql.EntityFrameworkCore.PostgreSQL in orders/Orders.csproj"),
            IndexDoc("/repo/legacy/Migrations/1_Index.cs", DatabaseEngine.MySql, "detected: Pomelo.EntityFrameworkCore.MySql in legacy/Legacy.csproj")
        };

        var report = _engine.Analyze("/repo", docs, null, Today);

        Assert.Equal(DatabaseEngine.Auto, report.Database); // mixed engines
        Assert.Equal(2, report.DatabaseDetections.Count);
        Assert.Equal(
            [
                "PostgreSQL (detected: Npgsql.EntityFrameworkCore.PostgreSQL in orders/Orders.csproj): 1 file(s)",
                "MySQL / MariaDB (detected: Pomelo.EntityFrameworkCore.MySql in legacy/Legacy.csproj): 1 file(s)"
            ],
            DatabaseEngineNames.Describe(report));

        // MD009 is skipped on MySQL and fires on PostgreSQL, per file.
        var md009 = Assert.Single(report.Hazards, h => h.Code == "MD009");
        Assert.Contains("orders", md009.FilePath);
        Assert.Contains("CONCURRENTLY", md009.ExpandContractFix);
    }

    [Theory]
    [InlineData("config", "PostgreSQL (from config)")]
    [InlineData("--database", "PostgreSQL (from --database)")]
    public void ExplicitDatabase_BeatsDetection_AndSaysWhereItCameFrom(string origin, string expected)
    {
        var doc = IndexDoc("/repo/Migrations/1_Index.cs", DatabaseEngine.MySql, "detected: Pomelo.EntityFrameworkCore.MySql in Data.csproj");
        var config = MigrationDoctorConfig.Empty with { Database = DatabaseEngine.PostgreSql, DatabaseOrigin = origin };

        var report = _engine.Analyze("/repo", [doc], config, Today);

        Assert.Equal(DatabaseEngine.PostgreSql, report.Database);
        Assert.Equal([expected], DatabaseEngineNames.Describe(report));
        Assert.Contains(report.Hazards, h => h.Code == "MD009");
    }

    [Theory]
    [InlineData(null, "Not detected (engine-neutral advice; set \"database\" in .migrationdoctor.json)")]
    [InlineData("generic: several engines in api (PostgreSQL, SQLite)", "Generic (several engines in api (PostgreSQL, SQLite); engine-neutral advice)")]
    public void Output_ExplainsWhenNoEngineIsUsed(string? source, string expected)
    {
        var report = _engine.Analyze("/repo", [IndexDoc("/repo/Migrations/1_Index.cs", DatabaseEngine.Auto, source)], null, Today);

        Assert.Equal([expected], DatabaseEngineNames.Describe(report));
        Assert.Contains($"| Database | {expected} |", MarkdownReporter.Format(report));
    }
}
