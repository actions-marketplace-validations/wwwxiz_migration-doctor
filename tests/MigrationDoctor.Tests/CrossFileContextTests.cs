using System.Diagnostics;
using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using MigrationDoctor.Rules;
using MigrationDoctor.Services;
using Xunit;

namespace MigrationDoctor.Tests;

/// <summary>Phase 2 of docs/spec-roadmap-2026.md: cross-file context (diff-scoped new tables) and MD013.</summary>
public sealed class CrossFileContextTests
{
    private readonly MigrationRuleEngine _engine = new();

    private static MigrationDocument Sql(string path, string sql, ChangeKind change = ChangeKind.NotDiffed, bool inScope = true)
        => new SqlMigrationParser().Parse("/repo", path, sql)! with { Change = change, InScope = inScope };

    private static MigrationDocument Py(string path, string code, ChangeKind change = ChangeKind.NotDiffed, bool inScope = true)
        => new PythonMigrationParser().Parse("/repo", path, code)! with { Change = change, InScope = inScope };

    private static MigrationDocument Ef(string path, string up, ChangeKind change = ChangeKind.NotDiffed)
        => new EfCoreRoslynParser().Parse("/repo", path, $$"""
            using Microsoft.EntityFrameworkCore.Migrations;
            public partial class M : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder) { {{up}} }
                protected override void Down(MigrationBuilder migrationBuilder) { migrationBuilder.Sql("SELECT 1"); }
            }
            """)! with { Change = change };

    private IReadOnlyList<MigrationHazard> Analyze(params MigrationDocument[] docs) => _engine.Analyze("/repo", docs).Hazards;

    private const string CreateInvoices = "CREATE TABLE invoices (id int PRIMARY KEY, customer_id int);";
    private const string IndexInvoices = "CREATE INDEX ix_invoices_customer ON invoices (customer_id);";

    // ---------- 2.1 diff-scoped new tables ----------

    [Fact]
    public void TableCreatedByAnAddedMigration_IsNewForLaterAddedMigrations()
    {
        var hazards = Analyze(
            Sql("/repo/migrations/001_create.sql", CreateInvoices, ChangeKind.Added),
            Sql("/repo/migrations/002_index.sql", IndexInvoices, ChangeKind.Added));

        Assert.DoesNotContain(hazards, h => h.Code == "MD009");
    }

    [Theory]
    [InlineData(ChangeKind.Modified)]
    [InlineData(ChangeKind.Renamed)]
    [InlineData(ChangeKind.Unchanged)]
    public void TableCreatedByADeployedMigration_IsNotNew(ChangeKind firstChange)
    {
        var hazards = Analyze(
            Sql("/repo/migrations/001_create.sql", CreateInvoices, firstChange, inScope: firstChange != ChangeKind.Unchanged),
            Sql("/repo/migrations/002_index.sql", IndexInvoices, ChangeKind.Added));

        Assert.Contains(hazards, h => h.Code == "MD009" && h.FilePath.EndsWith("002_index.sql"));
    }

    [Fact]
    public void FullScan_KeepsSameFileOnlyBehaviour()
    {
        var hazards = Analyze(
            Sql("/repo/migrations/001_create.sql", CreateInvoices),
            Sql("/repo/migrations/002_index.sql", IndexInvoices));

        Assert.Contains(hazards, h => h.Code == "MD009");
    }

    [Fact]
    public void NewTables_CoverMd003AndMd011Too()
    {
        var hazards = Analyze(
            Sql("/repo/migrations/001_create.sql", CreateInvoices, ChangeKind.Added),
            Sql("/repo/migrations/002_more.sql", """
                ALTER TABLE invoices ADD COLUMN total int NOT NULL;
                CREATE UNIQUE INDEX ux_invoices_customer ON invoices (customer_id);
                """, ChangeKind.Added));

        Assert.DoesNotContain(hazards, h => h.Code is "MD003" or "MD009" or "MD011");
    }

    [Fact]
    public void DropAndRecreateInADeployedMigration_IsNotNew()
    {
        var hazards = Analyze(
            Sql("/repo/migrations/001_create.sql", CreateInvoices, ChangeKind.Added),
            Sql("/repo/migrations/002_recreate.sql", "DROP TABLE invoices;\n" + CreateInvoices, ChangeKind.Modified),
            Sql("/repo/migrations/003_index.sql", IndexInvoices, ChangeKind.Added));

        Assert.Contains(hazards, h => h.Code == "MD009" && h.FilePath.EndsWith("003_index.sql"));
    }

    [Fact]
    public void RenamingANewTable_CarriesItsNewStatus()
    {
        var hazards = Analyze(
            Sql("/repo/migrations/001_create.sql", CreateInvoices, ChangeKind.Added),
            Sql("/repo/migrations/002_rename.sql", "ALTER TABLE invoices RENAME TO bills;", ChangeKind.Added),
            Sql("/repo/migrations/003_index.sql", "CREATE INDEX ix_bills_customer ON bills (customer_id);", ChangeKind.Added));

        Assert.DoesNotContain(hazards, h => h.Code == "MD009");
    }

    [Fact]
    public void Monorepo_SetsAreScopedByFrameworkAndFolder()
    {
        // Service A creates "invoices"; service B indexes its own, long-lived "invoices" table.
        var hazards = Analyze(
            Sql("/repo/services/a/migrations/001_create.sql", CreateInvoices, ChangeKind.Added),
            Sql("/repo/services/b/migrations/001_index.sql", IndexInvoices, ChangeKind.Added));

        Assert.Contains(hazards, h => h.Code == "MD009" && h.FilePath.Contains("services/b"));
    }

    [Fact]
    public void ContextOnlyDocuments_AreNeverReported()
    {
        var report = _engine.Analyze("/repo",
        [
            Sql("/repo/migrations/001_drop.sql", "DROP TABLE legacy;", ChangeKind.Unchanged, inScope: false),
            Sql("/repo/migrations/002_add.sql", "ALTER TABLE users ADD COLUMN nickname text;", ChangeKind.Added)
        ]);

        Assert.Equal(1, report.FilesScanned);
        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD002");
    }

    // ---------- git: added vs renamed ----------

    [Fact]
    public void GitNameStatus_RenamedAndCopiedFiles()
    {
        var changes = GitDiffFilter.ParseGitPaths("/repo", "A\tm/002_add.sql\nM\tm/001_old.sql\nR097\tm/old_name.sql\tm/003_moved.sql\nC100\tm/a.sql\tm/004_copy.sql\n", gitRoot: "/repo");

        Assert.Equal(ChangeKind.Added, changes[Path.GetFullPath("/repo/m/002_add.sql")]);
        Assert.Equal(ChangeKind.Modified, changes[Path.GetFullPath("/repo/m/001_old.sql")]);
        Assert.Equal(ChangeKind.Renamed, changes[Path.GetFullPath("/repo/m/003_moved.sql")]);
        Assert.Equal(ChangeKind.Added, changes[Path.GetFullPath("/repo/m/004_copy.sql")]);
        Assert.False(changes.ContainsKey(Path.GetFullPath("/repo/m/old_name.sql")));
    }

    [Fact]
    public void Git_RenamedMigration_IsNotTreatedAsNew()
    {
        var repo = Directory.CreateTempSubdirectory("md-rename-").FullName;
        try
        {
            void Git(params string[] args)
            {
                var psi = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                foreach (var a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!;
                p.WaitForExit();
                Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
            }

            Git("init", "-q", "-b", "main");
            Git("config", "user.email", "t@example.com");
            Git("config", "user.name", "T");
            Git("config", "diff.renames", "false"); // the tool must force rename detection itself
            Directory.CreateDirectory(Path.Combine(repo, "migrations"));
            File.WriteAllText(Path.Combine(repo, "migrations", "001_create.sql"), CreateInvoices + "\n-- padding so the rename is detected\n");
            Git("add", ".");
            Git("commit", "-q", "-m", "base");

            Git("checkout", "-q", "-b", "feature");
            Git("mv", "migrations/001_create.sql", "migrations/001_create_invoices.sql");
            File.WriteAllText(Path.Combine(repo, "migrations", "002_index.sql"), IndexInvoices);
            Git("add", ".");
            Git("commit", "-q", "-m", "rename and index");

            var (_, docs) = new MigrationDiscovery().DiscoverAndParse(repo, sinceGitRef: "main");

            Assert.Equal(ChangeKind.Renamed, Assert.Single(docs, d => d.MigrationName == "001_create_invoices").Change);
            Assert.Equal(ChangeKind.Added, Assert.Single(docs, d => d.MigrationName == "002_index").Change);
            Assert.Contains(_engine.Analyze(repo, docs).Hazards, h => h.Code == "MD009" && h.FilePath.EndsWith("002_index.sql"));
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(repo, recursive: true);
        }
    }

    // ---------- 2.2 MD013: graph heads ----------

    private static string Alembic(string revision, string downRevision, string extra = "") => $$"""
        from alembic import op

        revision = "{{revision}}"
        down_revision = {{downRevision}}
        {{extra}}

        def upgrade():
            pass


        def downgrade():
            pass
        """;

    [Fact]
    public void Alembic_TwoHeads_AreReported_OnEachHead()
    {
        var hazards = Analyze(
            Py("/repo/alembic/versions/a_base.py", Alembic("a", "None")),
            Py("/repo/alembic/versions/b_feature.py", Alembic("b", "\"a\"")),
            Py("/repo/alembic/versions/c_other.py", Alembic("c", "\"a\"")));

        var md013 = hazards.Where(h => h.Code == "MD013").ToList();
        Assert.Equal(2, md013.Count);
        Assert.All(md013, h => Assert.Equal(HazardSeverity.Error, h.Severity));
        Assert.Contains("alembic merge", md013[0].ExpandContractFix);
    }

    [Fact]
    public void Alembic_MergeRevision_ResolvesTheBranches()
    {
        // A merge revision usually has an empty upgrade() and only says "used by Alembic." in a comment.
        var merge = """
            # revision identifiers, used by Alembic.
            revision = "d"
            down_revision = ("b",
                             "c")

            def upgrade():
                pass
            """;
        var hazards = Analyze(
            Py("/repo/alembic/versions/a_base.py", Alembic("a", "None")),
            Py("/repo/alembic/versions/b_feature.py", Alembic("b", "\"a\"")),
            Py("/repo/alembic/versions/c_other.py", Alembic("c", "\"a\"")),
            Py("/repo/alembic/versions/d_merge.py", merge));

        Assert.DoesNotContain(hazards, h => h.Code == "MD013");
    }

    [Fact]
    public void Alembic_BranchLabels_MakeSeveralHeadsIntentional()
    {
        var hazards = Analyze(
            Py("/repo/alembic/versions/a_base.py", Alembic("a", "None")),
            Py("/repo/alembic/versions/b_feature.py", Alembic("b", "\"a\"")),
            Py("/repo/alembic/versions/c_plugin.py", Alembic("c", "None", "branch_labels = (\"plugin\",)")));

        Assert.DoesNotContain(hazards, h => h.Code == "MD013");
    }

    [Fact]
    public void Alembic_UnderSince_OnlyTheChangedHeadIsReported()
    {
        var hazards = Analyze(
            Py("/repo/alembic/versions/a_base.py", Alembic("a", "None"), ChangeKind.Unchanged, inScope: false),
            Py("/repo/alembic/versions/b_main.py", Alembic("b", "\"a\""), ChangeKind.Unchanged, inScope: false),
            Py("/repo/alembic/versions/c_pr.py", Alembic("c", "\"a\""), ChangeKind.Added));

        var md013 = Assert.Single(hazards, h => h.Code == "MD013");
        Assert.EndsWith("c_pr.py", md013.FilePath);
        Assert.Contains("'b_main'", md013.Message);
    }

    private static string Django(string name, string dependencies, string extra = "") => $$"""
        from django.db import migrations


        class Migration(migrations.Migration):
            {{extra}}
            dependencies = [{{dependencies}}]

            operations = []
        """;

    [Fact]
    public void Django_MergeMigration_WithMultiLineTuples_ResolvesTheBranches()
    {
        var hazards = Analyze(
            Py("/repo/shop/migrations/0001_initial.py", Django("0001_initial", "")),
            Py("/repo/shop/migrations/0002_a.py", Django("0002_a", "(\"shop\", \"0001_initial\")")),
            Py("/repo/shop/migrations/0002_b.py", Django("0002_b", "(\"shop\", \"0001_initial\")")),
            Py("/repo/shop/migrations/0003_merge.py", Django("0003_merge", "\n        (\n            \"shop\",\n            \"0002_a\",\n        ),\n        (\"shop\", \"0002_b\"),\n    ")));

        Assert.DoesNotContain(hazards, h => h.Code == "MD013");
    }

    [Fact]
    public void Django_ConflictingLeaves_AreReported()
    {
        var hazards = Analyze(
            Py("/repo/shop/migrations/0001_initial.py", Django("0001_initial", "")),
            Py("/repo/shop/migrations/0002_a.py", Django("0002_a", "(\"shop\", \"0001_initial\")")),
            Py("/repo/shop/migrations/0002_b.py", Django("0002_b", "(\"shop\", \"0001_initial\")")));

        Assert.Equal(2, hazards.Count(h => h.Code == "MD013"));
        Assert.Contains("makemigrations --merge", hazards.First(h => h.Code == "MD013").ExpandContractFix);
    }

    [Fact]
    public void Django_OtherAppsDependencies_AreNotParents()
    {
        // ("accounts", "0002_a") shares a name with this app's 0002_a but is another app's migration.
        var hazards = Analyze(
            Py("/repo/shop/migrations/0001_initial.py", Django("0001_initial", "(\"accounts\", \"0001_initial\")")),
            Py("/repo/shop/migrations/0002_a.py", Django("0002_a", "(\"shop\", \"0001_initial\")")),
            Py("/repo/shop/migrations/0003_b.py", Django("0003_b", "(\"shop\", \"0002_a\"), (\"accounts\", \"0002_a\")")));

        Assert.DoesNotContain(hazards, h => h.Code == "MD013");
    }

    [Fact]
    public void Django_SquashedMigration_StandsInForTheMigrationsItReplaces()
    {
        var hazards = Analyze(
            Py("/repo/shop/migrations/0001_initial.py", Django("0001_initial", "")),
            Py("/repo/shop/migrations/0002_a.py", Django("0002_a", "(\"shop\", \"0001_initial\")")),
            Py("/repo/shop/migrations/0001_squashed_0002_a.py", Django("0001_squashed_0002_a", "", "replaces = [(\"shop\", \"0001_initial\"), (\"shop\", \"0002_a\")]")),
            Py("/repo/shop/migrations/0003_b.py", Django("0003_b", "(\"shop\", \"0002_a\")")));

        Assert.DoesNotContain(hazards, h => h.Code == "MD013");
    }

    // ---------- 2.2 MD013: versions ----------

    [Fact]
    public void DuplicateVersion_IsAnError_OnBothFiles()
    {
        var hazards = Analyze(
            Sql("/repo/db/migrations/000002_add_a.up.sql", "ALTER TABLE t ADD COLUMN a int;"),
            Sql("/repo/db/migrations/000002_add_b.up.sql", "ALTER TABLE t ADD COLUMN b int;"));

        var md013 = hazards.Where(h => h.Code == "MD013").ToList();
        Assert.Equal(2, md013.Count);
        Assert.All(md013, h => Assert.Equal("Duplicate migration version 2", h.Title));
    }

    [Fact]
    public void SharedTimestamp_IsNotADuplicate_WhereTheFullNameIsTheKey()
    {
        // EF Core, Knex, TypeORM and Prisma record the whole migration name.
        var ef = Analyze(
            Ef("/repo/Migrations/20240101120000_AddA.cs", "migrationBuilder.Sql(\"SELECT 1\");"),
            Ef("/repo/Migrations/20240101120000_AddB.cs", "migrationBuilder.Sql(\"SELECT 2\");"));
        var knex = Analyze(
            new TypeScriptMigrationParser().Parse("/repo", "/repo/migrations/20211103A-set-unique.js", "exports.up = function (knex) { return knex.raw('SELECT 1'); };\nexports.down = function (knex) { return knex.raw('SELECT 1'); };")!,
            new TypeScriptMigrationParser().Parse("/repo", "/repo/migrations/20211103B-update.js", "exports.up = function (knex) { return knex.raw('SELECT 2'); };\nexports.down = function (knex) { return knex.raw('SELECT 1'); };")!);

        Assert.DoesNotContain(ef, h => h.Code == "MD013");
        Assert.DoesNotContain(knex, h => h.Code == "MD013");
    }

    [Fact]
    public void DatedPrefixes_AreReadAsOneVersion()
    {
        var a = Sql("/repo/m/2022-03-14-12-33-delete.sql", "ALTER TABLE t ADD COLUMN a int;");
        Assert.Equal(System.Numerics.BigInteger.Parse("202203141233"), MigrationSets.VersionOf(a));
        Assert.Equal(System.Numerics.BigInteger.Parse("2"), MigrationSets.VersionOf(Sql("/repo/m/000002_add.up.sql", "ALTER TABLE t ADD COLUMN a int;")));
    }

    [Fact]
    public void GooseSqlAndGoMigrations_ShareOneVersionNamespace()
    {
        var go = new GoMigrationParser().Parse("/repo", "/repo/db/migrations/00002_add.go", """
            package migrations

            import "github.com/pressly/goose/v3"

            func init() { goose.AddMigration(up, down) }

            func up(tx *sql.Tx) error { _, err := tx.Exec("ALTER TABLE t ADD COLUMN c int;"); return err }

            func down(tx *sql.Tx) error { _, err := tx.Exec("ALTER TABLE t DROP COLUMN c;"); return err }
            """)!;
        var sql = Sql("/repo/db/migrations/00002_other.sql", "-- +goose Up\nALTER TABLE u ADD COLUMN d int;\n-- +goose Down\nALTER TABLE u DROP COLUMN d;\n");

        Assert.Equal(2, Analyze(go, sql).Count(h => h.Code == "MD013"));
    }

    [Fact]
    public void GolangMigrateUpAndDownFiles_AreNotDuplicates()
    {
        var hazards = Analyze(Sql("/repo/db/migrations/000001_init.up.sql", "CREATE TABLE t (id int);"));
        Assert.DoesNotContain(hazards, h => h.Code == "MD013");
    }

    [Fact]
    public void FluentMigrator_UsesTheDeclaredVersion()
    {
        MigrationDocument Fm(string path, long version) => new FluentMigratorRoslynParser().Parse("/repo", path, $$"""
            using FluentMigrator;
            [Migration({{version}})]
            public class M{{version}} : Migration
            {
                public override void Up() { Execute.Sql("SELECT 1"); }
                public override void Down() { Execute.Sql("SELECT 1"); }
            }
            """)!;

        Assert.Equal(2, Analyze(Fm("/repo/Migrations/AddA.cs", 7), Fm("/repo/Migrations/AddB.cs", 7)).Count(h => h.Code == "MD013"));
        Assert.DoesNotContain(Analyze(Fm("/repo/Migrations/AddA.cs", 7), Fm("/repo/Migrations/AddB.cs", 8)), h => h.Code == "MD013");
    }

    [Fact]
    public void AddedMigrationOlderThanMergedOnes_IsAWarning_OnlyUnderSince()
    {
        MigrationDocument[] Docs(ChangeKind added, ChangeKind existing) =>
        [
            Sql("/repo/db/migrations/20240301000000_newer.up.sql", "ALTER TABLE t ADD COLUMN a int;", existing, inScope: existing != ChangeKind.Unchanged),
            Sql("/repo/db/migrations/20240201000000_branch.up.sql", "ALTER TABLE t ADD COLUMN b int;", added)
        ];

        var md013 = Assert.Single(Analyze(Docs(ChangeKind.Added, ChangeKind.Unchanged)), h => h.Code == "MD013");
        Assert.Equal(HazardSeverity.Warning, md013.Severity);
        Assert.Contains("20240301000000_newer", md013.Message);
        Assert.Contains("golang-migrate", md013.Message);

        Assert.DoesNotContain(Analyze(Docs(ChangeKind.NotDiffed, ChangeKind.NotDiffed)), h => h.Code == "MD013");
        Assert.DoesNotContain(Analyze(Docs(ChangeKind.Modified, ChangeKind.Unchanged)), h => h.Code == "MD013");
    }

    [Fact]
    public void Versions_CompareNumerically_AcrossLengths()
    {
        var hazards = Analyze(
            Sql("/repo/db/migrations/00009_old.sql", "-- +goose Up\nSELECT 1;\n", ChangeKind.Unchanged, inScope: false),
            Sql("/repo/db/migrations/20240101000000_new.sql", "-- +goose Up\nSELECT 1;\n", ChangeKind.Added));

        Assert.DoesNotContain(hazards, h => h.Code == "MD013"); // 20240101000000 > 9, though "0" < "2" as text the other way
    }

    [Fact]
    public void Md013_CanBeSuppressedAndOverridden()
    {
        var docs = new[]
        {
            Sql("/repo/db/migrations/000002_add_a.up.sql", "ALTER TABLE t ADD COLUMN a int;"),
            Sql("/repo/db/migrations/000002_add_b.up.sql", "ALTER TABLE t ADD COLUMN b int;")
        };

        var report = _engine.Analyze("/repo", docs, ConfigLoader.Parse("""{ "rules": { "MD013": "warning" } }""", "cfg.json"));
        Assert.Equal(2, report.Hazards.Count(h => h.Code == "MD013"));
        Assert.All(report.Hazards.Where(h => h.Code == "MD013"), h => Assert.Equal(HazardSeverity.Warning, h.Severity));
        Assert.DoesNotContain(_engine.Analyze("/repo", docs, ConfigLoader.Parse("""{ "rules": { "MD013": "off" } }""", "cfg.json")).Hazards, h => h.Code == "MD013");
    }
}
