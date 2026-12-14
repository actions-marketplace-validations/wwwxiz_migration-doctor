using MigrationDoctor.Models;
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

    [Fact]
    public void PythonParser_Alembic_KeepsTablePositionWithOpFAndNoneNames()
    {
        var parser = new PythonMigrationParser();
        const string py = """
            from alembic import op
            import sqlalchemy as sa

            def upgrade():
                op.create_table("query", sa.Column("id", sa.Integer(), nullable=False))
                op.create_index(op.f("ix_query_user_id"), "query", ["user_id"], unique=False)
                op.create_unique_constraint(None, "query", ["client_id"])
                op.create_index(op.f("ix_dashboards_slug"), "dashboards", ["slug"], unique=False)
                op.drop_constraint(None, "columns", type_="foreignkey")
                op.drop_constraint("tables_pkey", "tables", type_="primary")

            def downgrade():
                op.drop_table("query")
            """;

        var doc = parser.Parse("/repo", "/repo/alembic/versions/abc_query.py", py)!;
        var report = _engine.Analyze("/repo", [doc]);

        // The index and unique constraint on the new "query" table are not flagged...
        Assert.DoesNotContain(report.Hazards, h => h.Title.Contains("'query'"));
        // ...but the index on the existing "dashboards" table is, with its table name.
        Assert.Single(report.Hazards, h => h.Code == "MD009" && h.Title.Contains("'dashboards'"));
        // Dropping a foreign key is not destructive; dropping a primary key is.
        var md010 = Assert.Single(report.Hazards, h => h.Code == "MD010");
        Assert.Contains("PrimaryKey on 'tables'", md010.Title);
    }

    [Fact]
    public void PythonParser_Django_IgnoresManyToManyAndNewModelsAndDowngradesAlterField()
    {
        var parser = new PythonMigrationParser();
        const string py = """
            from django.db import migrations, models

            class Migration(migrations.Migration):
                dependencies = []
                operations = [
                    migrations.CreateModel(name="Address", fields=[("id", models.AutoField(primary_key=True))]),
                    migrations.AddField(model_name="address", name="city", field=models.CharField(max_length=64)),
                    migrations.AddField(model_name="user", name="addresses", field=models.ManyToManyField(to="account.Address")),
                    migrations.AlterField(
                        model_name="orderevent",
                        name="type",
                        field=models.CharField(choices=[("PLACED", "placed")], max_length=255),
                    ),
                    migrations.AlterField(model_name="user", name="groups", field=models.ManyToManyField(to="auth.Group")),
                ]
            """;

        var doc = parser.Parse("/repo", "/repo/account/migrations/0001_initial.py", py)!;
        var report = _engine.Analyze("/repo", [doc]);

        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD003");
        var alter = Assert.Single(report.Hazards, h => h.Code == "MD005");
        Assert.Equal(MigrationDoctor.Models.HazardSeverity.Info, alter.Severity);
        Assert.Contains("orderevent.type", alter.Title);
    }

    [Fact]
    public void PythonParser_AlembicBatchMode_UsesTheBlockTable()
    {
        var parser = new PythonMigrationParser();
        const string py = """
            from alembic import op
            import sqlalchemy as sa

            def upgrade():
                with op.batch_alter_table("query") as batch_op:
                    batch_op.create_unique_constraint("client_id", ["client_id"])
                    batch_op.drop_column("legacy")
                with op.batch_alter_table("datasources", naming_convention=conv) as batch_op:
                    batch_op.create_index("ix_ds_name", ["name"])
                    batch_op.drop_constraint("fk_datasources_cluster", type_="foreignkey")

            def downgrade():
                pass
            """;

        var doc = parser.Parse("/repo", "/repo/alembic/versions/abc_batch.py", py)!;
        var report = _engine.Analyze("/repo", [doc]);

        Assert.Contains(report.Hazards, h => h.Code == "MD011" && h.Title.EndsWith("'query'"));
        Assert.Contains(report.Hazards, h => h.Code == "MD001" && h.Title.Contains("'query.legacy'"));
        Assert.Contains(report.Hazards, h => h.Code == "MD009" && h.Title.Contains("'datasources'"));
        Assert.DoesNotContain(report.Hazards, h => h.Code == "MD010");
        Assert.DoesNotContain(report.Hazards, h => h.Title.Contains("existing table existing table"));
    }

    [Fact]
    public void PythonParser_PositionalArgs_KeepPositionsAndSkipKeywords()
    {
        var args = PythonMigrationParser.ExtractTopLevelPositionalStrings(
            "op.f('ix_a'), 'orders', ['a, b'], sa.Column('x', sa.Integer()), None, unique=False, name='n'");

        Assert.Equal(["ix_a", "orders", null, null, null], args);
    }

    [Theory]
    [InlineData("migrations.AddField(model_name='order', name='region', field=models.CharField(max_length=2, null=True)),", "", true)]
    [InlineData("migrations.AddField(model_name='order', name='region', field=models.CharField(max_length=2, null=True)),", "    atomic = False", false)]
    [InlineData("migrations.AlterField(model_name='order', name='status', field=models.CharField(max_length=20)),", "", false)]
    public void PythonParser_Django_RunPythonBackfillNextToSchemaChange(string schemaOp, string atomicLine, bool expectMd012)
    {
        var parser = new PythonMigrationParser();
        var py = $$"""
            from django.db import migrations, models

            def backfill(apps, schema_editor):
                pass

            class Migration(migrations.Migration):
            {{atomicLine}}
                dependencies = []
                operations = [
                    {{schemaOp}}
                    migrations.RunPython(backfill, migrations.RunPython.noop),
                ]
            """;

        var doc = parser.Parse("/repo", "/repo/shop/migrations/0004_region.py", py)!;
        var report = _engine.Analyze("/repo", [doc]);

        Assert.Equal(expectMd012, report.Hazards.Any(h => h.Code == "MD012"));
    }

    [Fact]
    public void Apostrophes_InComments_DoNotHideTheEndOfUp()
    {
        // Directus 20230927A-themes.ts: three apostrophes in a comment used to swallow down() into up().
        var doc = new TypeScriptMigrationParser().Parse("/repo", "/repo/migrations/20230927A-themes.ts", """
            import type { Knex } from 'knex';

            export async function up(knex: Knex): Promise<void> {
                /**
                 * Knex doesn't support it (you'll see), so we'll do it by hand { not code }
                 */
                // and here's another
                await knex.schema.alterTable('users', (table) => {
                    table.string('appearance');
                });
            }

            export async function down(knex: Knex): Promise<void> {
                await knex.schema.alterTable('users', (table) => {
                    table.renameColumn('appearance', 'theme');
                    table.dropColumn('theme_dark');
                });
            }
            """)!;

        Assert.DoesNotContain(doc.Operations, o => o.Kind is OperationKind.RenameColumn or OperationKind.DropColumn);
        Assert.Contains(doc.Operations, o => o.Kind == OperationKind.AddColumn && o.Column == "appearance");
    }
}
