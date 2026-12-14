using MigrationDoctor.Models;
using System.Diagnostics;
using MigrationDoctor.Rules;
using MigrationDoctor.Services;
using Xunit;

namespace MigrationDoctor.Tests;

public sealed class MultiLanguageEndToEndTests : IDisposable
{
    private readonly string _tempGitRepo;

    public MultiLanguageEndToEndTests()
    {
        _tempGitRepo = Path.Combine(Path.GetTempPath(), $"migration-doctor-git-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempGitRepo);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempGitRepo))
        {
            // Clear read-only attributes inside .git/objects/pack on Windows before deleting
            foreach (var file in Directory.EnumerateFiles(_tempGitRepo, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_tempGitRepo, recursive: true);
        }
    }

    [Theory]
    [InlineData("MD001", "ALTER TABLE users DROP COLUMN old_col;")]
    [InlineData("MD002", "DROP TABLE IF EXISTS old_logs;")]
    [InlineData("MD003", "ALTER TABLE users ADD COLUMN region VARCHAR(16) NOT NULL;")]
    [InlineData("MD004", "ALTER TABLE users RENAME COLUMN old_name TO new_name;")]
    [InlineData("MD004", "ALTER TABLE old_users RENAME TO users;")]
    [InlineData("MD005", "ALTER TABLE users ALTER COLUMN bio SET NOT NULL;")]
    [InlineData("MD006", "TRUNCATE TABLE audit_logs;")]
    [InlineData("MD006", "UPDATE users SET active = true;")]
    [InlineData("MD007", "ALTER TABLE orders ADD CONSTRAINT fk_orders_user FOREIGN KEY (user_id) REFERENCES users(id);")]
    [InlineData("MD009", "CREATE INDEX ix_users_email ON users(email);")]
    [InlineData("MD010", "ALTER TABLE users DROP CONSTRAINT uq_users_code;")]
    [InlineData("MD011", "ALTER TABLE users ADD CONSTRAINT uq_users_email UNIQUE (email);")]
    public void SqlMatrix_TriggersExpectedRuleAcrossDialects(string expectedCode, string sql)
    {
        var sqlFile = Path.Combine(_tempGitRepo, "migrations", "001_test.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(sqlFile)!);
        File.WriteAllText(sqlFile, sql);

        var discovery = new MigrationDiscovery();
        var (root, docs) = discovery.DiscoverAndParse(_tempGitRepo);
        var report = new MigrationRuleEngine().Analyze(root, docs);

        Assert.Contains(report.Hazards, h => h.Code == expectedCode);
    }

    [Fact]
    public void SafeTypeOrmMigration_HasZeroHazards()
    {
        var tsFile = Path.Combine(_tempGitRepo, "1734000002-SafeAddBio.ts");
        File.WriteAllText(tsFile, """
            import { MigrationInterface, QueryRunner, TableColumn } from "typeorm";
            export class SafeAddBio1734000002 implements MigrationInterface {
                public async up(queryRunner: QueryRunner): Promise<void> {
                    await queryRunner.addColumn("users", new TableColumn({ name: "bio", type: "text", isNullable: true }));
                }
                public async down(queryRunner: QueryRunner): Promise<void> {
                    await queryRunner.dropColumn("users", "bio");
                }
            }
            """);

        var (root, docs) = new MigrationDiscovery().DiscoverAndParse(_tempGitRepo);
        Assert.Single(docs);
        Assert.Empty(new MigrationRuleEngine().Analyze(root, docs).Hazards);
    }

    [Fact]
    public void SafeAlembicMigration_HasZeroHazards()
    {
        var pyFile = Path.Combine(_tempGitRepo, "002_safe_alembic.py");
        File.WriteAllText(pyFile, """
            from alembic import op
            import sqlalchemy as sa
            def upgrade():
                op.add_column('users', sa.Column('bio', sa.Text(), nullable=True))
                op.create_index('ix_users_bio', 'users', ['bio'], postgresql_concurrently=True)
            def downgrade():
                op.drop_index('ix_users_bio', table_name='users')
                op.drop_column('users', 'bio')
            """);

        var (root, docs) = new MigrationDiscovery().DiscoverAndParse(_tempGitRepo);
        Assert.Single(docs);
        Assert.Empty(new MigrationRuleEngine().Analyze(root, docs).Hazards);
    }

    [Fact]
    public void SafeDjangoMigration_HasZeroHazards()
    {
        var pyFile = Path.Combine(_tempGitRepo, "0003_safe_django.py");
        File.WriteAllText(pyFile, """
            from django.db import migrations, models
            class Migration(migrations.Migration):
                dependencies = []
                operations = [
                    migrations.AddField(model_name='user', name='bio', field=models.TextField(null=True)),
                    migrations.AddField(model_name='order', name='user', field=models.ForeignKey('user', on_delete=models.CASCADE, null=True)),
                ]
            """);

        var (root, docs) = new MigrationDiscovery().DiscoverAndParse(_tempGitRepo);
        Assert.Single(docs);
        Assert.Empty(new MigrationRuleEngine().Analyze(root, docs).Hazards);
    }

    [Fact]
    public void SafeGooseGoMigration_HasZeroHazards()
    {
        var goFile = Path.Combine(_tempGitRepo, "0004_safe_goose.go");
        File.WriteAllText(goFile, """
            package migrations
            import (
                "context"
                "database/sql"
                "github.com/pressly/goose/v3"
            )
            func init() { goose.AddMigrationContext(upSafe, downSafe) }
            func upSafe(ctx context.Context, tx *sql.Tx) error {
                _, err := tx.ExecContext(ctx, `ALTER TABLE users ADD COLUMN bio TEXT;`)
                return err
            }
            func downSafe(ctx context.Context, tx *sql.Tx) error {
                _, err := tx.ExecContext(ctx, `ALTER TABLE users DROP COLUMN bio;`)
                return err
            }
            """);

        var (root, docs) = new MigrationDiscovery().DiscoverAndParse(_tempGitRepo);
        Assert.Single(docs);
        Assert.Empty(new MigrationRuleEngine().Analyze(root, docs).Hazards);
    }

    [Fact]
    public void SamplesDirectory_MultiLanguageAndSafeSamplesBehaveAsDocumented()
    {
        var repoRoot = FindRepoRoot();
        var discovery = new MigrationDiscovery();
        var engine = new MigrationRuleEngine();

        // 1. Safe EF Core sample has 0 hazards
        var (safeRoot, safeDocs) = discovery.DiscoverAndParse(Path.Combine(repoRoot, "samples", "safe-migrations"));
        Assert.Single(safeDocs);
        Assert.Empty(engine.Analyze(safeRoot, safeDocs).Hazards);

        // 2. Multi-language sample discovers all 7 files across C#, Prisma, TypeORM, Alembic, Django, Goose SQL, and Goose Go
        var (mlRoot, mlDocs) = discovery.DiscoverAndParse(Path.Combine(repoRoot, "samples", "multi-language"));
        Assert.Equal(7, mlDocs.Count);

        var mlReport = engine.Analyze(mlRoot, mlDocs);
        Assert.Contains("FluentMigrator (C#)", mlReport.FrameworksDetected);
        Assert.Contains("Prisma (TypeScript / SQL)", mlReport.FrameworksDetected);
        Assert.Contains("TypeORM (TypeScript)", mlReport.FrameworksDetected);
        Assert.Contains("Alembic (Python)", mlReport.FrameworksDetected);
        Assert.Contains("Django (Python)", mlReport.FrameworksDetected);
        Assert.Contains("Goose (Go / SQL)", mlReport.FrameworksDetected);
        Assert.Contains("Goose Code (Go)", mlReport.FrameworksDetected);
        Assert.True(mlReport.ErrorCount >= 10);
    }

    [Fact]
    public void GitDiffSinceRef_OnlyAuditsNewlyAddedMigrationInPullRequest()
    {
        RunGit("init");
        RunGit("config", "user.email", "test@example.com");
        RunGit("config", "user.name", "Test User");
        RunGit("checkout", "-b", "main");

        // Old historical unsafe migration committed on main
        var oldMig = Path.Combine(_tempGitRepo, "migrations", "001_old_legacy.sql");
        Directory.CreateDirectory(Path.GetDirectoryName(oldMig)!);
        File.WriteAllText(oldMig, "DROP TABLE very_old_table;");
        RunGit("add", ".");
        RunGit("commit", "-m", "initial baseline");

        // Feature branch adds a brand-new safe migration
        RunGit("checkout", "-b", "feat/safe-add");
        var newSafeMig = Path.Combine(_tempGitRepo, "migrations", "002_safe_add.sql");
        File.WriteAllText(newSafeMig, "ALTER TABLE users ADD COLUMN nickname TEXT;");
        RunGit("add", ".");
        RunGit("commit", "-m", "add safe nullable nickname");

        var discovery = new MigrationDiscovery();
        var engine = new MigrationRuleEngine();

        // Full scan catches the old baseline DROP TABLE
        var (_, allDocs) = discovery.DiscoverAndParse(_tempGitRepo);
        Assert.Equal(2, allDocs.Count);
        Assert.Contains(engine.Analyze(_tempGitRepo, allDocs).Hazards, h => h.Code == "MD002");

        // --since-ref main audits ONLY 002_safe_add.sql -> 0 hazards! The old migration in the same folder is read
        // as context for cross-file checks, but nothing is reported on it.
        var (_, prDocs) = discovery.DiscoverAndParse(_tempGitRepo, sinceGitRef: "main");
        var onlyNew = Assert.Single(prDocs, d => d.InScope);
        Assert.Equal("002_safe_add", onlyNew.MigrationName);
        Assert.Equal(ChangeKind.Added, onlyNew.Change);
        var context = Assert.Single(prDocs, d => !d.InScope);
        Assert.Equal(ChangeKind.Unchanged, context.Change);

        var report = engine.Analyze(_tempGitRepo, prDocs);
        Assert.Equal(1, report.FilesScanned);
        Assert.Empty(report.Hazards);
    }

    private void RunGit(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = _tempGitRepo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir) && !File.Exists(Path.Combine(dir, "MigrationDoctor.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new DirectoryNotFoundException("Could not find MigrationDoctor.sln");
    }
}
