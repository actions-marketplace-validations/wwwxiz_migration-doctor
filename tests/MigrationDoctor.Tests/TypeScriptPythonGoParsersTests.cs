using MigrationDoctor.Parsers;
using MigrationDoctor.Rules;
using Xunit;

namespace MigrationDoctor.Tests;

public sealed class TypeScriptPythonGoParsersTests
{
    private readonly MigrationRuleEngine _engine = new();

    [Fact]
    public void TypeScriptParser_TypeOrm_DetectsDropAddRenameAndRawQueryHazards()
    {
        var parser = new TypeScriptMigrationParser();
        const string ts = """
            import { MigrationInterface, QueryRunner, TableColumn, TableForeignKey } from "typeorm";

            export class UpdateUsers1734000001 implements MigrationInterface {
                public async up(queryRunner: QueryRunner): Promise<void> {
                    await queryRunner.dropColumn("users", "legacy_col");
                    await queryRunner.renameColumn("users", "fname", "first_name");
                    await queryRunner.addColumn("users", new TableColumn({ name: "tier", type: "varchar", isNullable: false }));
                    await queryRunner.createForeignKey("orders", new TableForeignKey({ columnNames: ["user_id"], referencedTableName: "users" }));
                    await queryRunner.query(`ALTER TABLE "users" DROP CONSTRAINT "UQ_users_code"`);
                }

                public async down(queryRunner: QueryRunner): Promise<void> {
                }
            }
            """;

        Assert.True(parser.CanParse("migrations/1734000001-UpdateUsers.ts", ts));
        Assert.False(parser.CanParse("tests/SomeTestFile.cs", ts));
        Assert.False(parser.CanParse("migrations/1734000001-UpdateUsers.spec.ts", ts));
        var doc = parser.Parse("/repo", "/repo/migrations/1734000001-UpdateUsers.ts", ts)!;
        Assert.Equal("TypeORM", doc.Framework);

        var report = _engine.Analyze("/repo", [doc]);
        Assert.Contains(report.Hazards, h => h.Code == "MD001");
        Assert.Contains(report.Hazards, h => h.Code == "MD003");
        Assert.Contains(report.Hazards, h => h.Code == "MD004");
        Assert.Contains(report.Hazards, h => h.Code == "MD007");
        Assert.Contains(report.Hazards, h => h.Code == "MD008");
        Assert.Contains(report.Hazards, h => h.Code == "MD010");
    }

    [Fact]
    public void TypeScriptParser_Knex_DetectsAlterTableHazardsAndSafeDown()
    {
        var parser = new TypeScriptMigrationParser();
        const string ts = """
            import type { Knex } from "knex";

            export async function up(knex: Knex): Promise<void> {
                await knex.schema.alterTable("accounts", (table) => {
                    table.dropColumn("old_token");
                    table.string("region").notNullable();
                    table.renameColumn("zip", "postal_code");
                });
            }

            export async function down(knex: Knex): Promise<void> {
                await knex.schema.alterTable("accounts", (table) => {
                    table.dropColumn("region");
                });
            }
            """;

        var doc = parser.Parse("/repo", "/repo/migrations/20261212_knex.ts", ts)!;
        Assert.Equal("Knex", doc.Framework);
        Assert.True(doc.HasDownOperations);

        var report = _engine.Analyze("/repo", [doc]);
        Assert.Contains(report.Hazards, h => h.Code == "MD001");
        Assert.Contains(report.Hazards, h => h.Code == "MD003");
        Assert.Contains(report.Hazards, h => h.Code == "MD004");
        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD008");
    }

    [Fact]
    public void PythonParser_Alembic_DetectsHazardsAndHonorsConcurrentIndexAndSuppression()
    {
        var parser = new PythonMigrationParser();
        const string py = """
            from alembic import op
            import sqlalchemy as sa

            def upgrade():
                # migration-doctor-ignore: MD001
                op.drop_column('users', 'retired_col')
                op.add_column('users', sa.Column('country', sa.String(2), nullable=False))
                op.create_index('ix_users_email', 'users', ['email'], postgresql_concurrently=True)
                op.create_index('ix_users_tier', 'users', ['tier'])

            def downgrade():
                op.drop_index('ix_users_tier', table_name='users')
            """;

        Assert.True(parser.CanParse("alembic/versions/001_users.py", py));
        var doc = parser.Parse("/repo", "/repo/alembic/versions/001_users.py", py)!;
        Assert.Equal("Alembic", doc.Framework);
        Assert.True(doc.HasDownOperations);

        var report = _engine.Analyze("/repo", [doc]);
        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD001");
        Assert.Contains(report.Hazards, h => h.Code == "MD003");
        // Only ix_users_tier should trigger MD009 (ix_users_email used postgresql_concurrently=True)
        var md009 = Assert.Single(report.Hazards, h => h.Code == "MD009");
        Assert.Equal(9, md009.LineNumber);
    }

    [Fact]
    public void PythonParser_Django_DetectsRemoveAddRenameAndConcurrentIndex()
    {
        var parser = new PythonMigrationParser();
        const string py = """
            from django.db import migrations, models

            class Migration(migrations.Migration):
                dependencies = []
                operations = [
                    migrations.RemoveField(model_name='order', name='legacy_note'),
                    migrations.AddField(model_name='order', name='currency', field=models.CharField(max_length=3)),
                    migrations.RenameField(model_name='order', old_name='amt', new_name='amount'),
                    migrations.AddIndex(model_name='order', index=models.Index(fields=['status'], name='order_status_idx')),
                    migrations.AddIndexConcurrently(model_name='order', index=models.Index(fields=['created_at'], name='order_created_idx')),
                ]
            """;

        var doc = parser.Parse("/repo", "/repo/billing/migrations/0002_order.py", py)!;
        Assert.Equal("Django", doc.Framework);

        var report = _engine.Analyze("/repo", [doc]);
        Assert.Contains(report.Hazards, h => h.Code == "MD001");
        Assert.Contains(report.Hazards, h => h.Code == "MD003");
        Assert.Contains(report.Hazards, h => h.Code == "MD004");
        Assert.Single(report.Hazards, h => h.Code == "MD009");
    }

    [Fact]
    public void GoParser_GooseGo_DetectsUpExecSqlAndEmptyDown()
    {
        var parser = new GoMigrationParser();
        const string go = """
            package migrations

            import (
                "context"
                "database/sql"
                "github.com/pressly/goose/v3"
            )

            func init() {
                goose.AddMigrationContext(upUsers, downUsers)
            }

            func upUsers(ctx context.Context, tx *sql.Tx) error {
                _, err := tx.ExecContext(ctx, `
                    ALTER TABLE users DROP COLUMN legacy_hash;
                    ALTER TABLE users ADD COLUMN mfa_enabled BOOLEAN NOT NULL;
                `)
                return err
            }

            func downUsers(ctx context.Context, tx *sql.Tx) error {
                return nil
            }
            """;

        Assert.True(parser.CanParse("migrations/001_users.go", go));
        var doc = parser.Parse("/repo", "/repo/migrations/001_users.go", go)!;
        Assert.Equal("Goose Code", doc.Framework);
        Assert.False(doc.HasDownOperations);

        var report = _engine.Analyze("/repo", [doc]);
        Assert.Contains(report.Hazards, h => h.Code == "MD001");
        Assert.Contains(report.Hazards, h => h.Code == "MD003");
        Assert.Contains(report.Hazards, h => h.Code == "MD008");
    }
}
