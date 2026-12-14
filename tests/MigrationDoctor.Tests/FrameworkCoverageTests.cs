using MigrationDoctor.Models;
using MigrationDoctor.Parsers;
using MigrationDoctor.Rules;
using Xunit;

namespace MigrationDoctor.Tests;

/// <summary>
/// Regression tests for constructs listed as gaps in the README capability matrix before 2.3.1.
/// </summary>
public sealed class FrameworkCoverageTests
{
    private readonly MigrationRuleEngine _engine = new();

    private IReadOnlyList<string> Codes(IMigrationParser parser, string path, string content)
    {
        Assert.True(parser.CanParse(path, content), $"{parser.GetType().Name} should recognise {path}");
        var doc = parser.Parse("/repo", path, content)!;
        return _engine.Analyze("/repo", [doc]).Hazards.Select(h => h.Code).ToList();
    }

    private static string Knex(string up) => $$"""
        exports.up = function (knex) {
          return {{up}};
        };

        exports.down = function (knex) {
          return knex.raw('SELECT 1');
        };
        """;

    [Fact]
    public void TypeOrm_CreateIndex_OnExistingTable_IsFlagged()
    {
        const string ts = """
            import { MigrationInterface, QueryRunner, Table, TableIndex } from "typeorm";
            export class AddIndexes1700000000000 implements MigrationInterface {
                public async up(queryRunner: QueryRunner): Promise<void> {
                    await queryRunner.createTable(new Table({ name: "invoice", columns: [] }));
                    await queryRunner.createIndex("invoice", new TableIndex({ name: "ix_invoice", columnNames: ["id"] }));
                    await queryRunner.createIndex("orders", new TableIndex({ name: "ix_orders", columnNames: ["customer_id"] }));
                }
                public async down(queryRunner: QueryRunner): Promise<void> { await queryRunner.query(`SELECT 1`); }
            }
            """;

        var codes = Codes(new TypeScriptMigrationParser(), "/repo/src/migrations/1700000000000-AddIndexes.ts", ts);
        Assert.Single(codes, c => c == "MD009"); // only the existing "orders" table
    }

    [Theory]
    [InlineData("knex.schema.alterTable('orders', (table) => {\n    table.index(['customer_id']);\n  })", "MD009")]
    [InlineData("knex.schema.alterTable('users', (table) => {\n    table.unique(['email', 'tenant_id']);\n  })", "MD011")]
    [InlineData("knex.schema.alterTable('users', (table) => {\n    table.dropPrimary();\n  })", "MD010")]
    [InlineData("knex.schema.alterTable('users', (table) => {\n    table.dropUnique(['email']);\n  })", "MD010")]
    [InlineData("knex.raw('DELETE FROM sessions')", "MD006")]
    public void Knex_Constructs_AreDetected(string up, string expected)
    {
        var codes = Codes(new TypeScriptMigrationParser(), "/repo/migrations/20240101_change.js", Knex(up));
        Assert.Contains(expected, codes);
    }

    [Fact]
    public void Knex_IndexAndUnique_OnNewTable_AreNotFlagged()
    {
        var codes = Codes(new TypeScriptMigrationParser(), "/repo/migrations/20240101_create.js",
            Knex("knex.schema.createTable('invoices', (table) => {\n    table.increments('id');\n    table.index(['id']);\n    table.unique(['id']);\n  })"));

        Assert.DoesNotContain("MD009", codes);
        Assert.DoesNotContain("MD011", codes);
    }

    [Theory]
    [InlineData("""op.alter_column("users", "name", new_column_name="full_name")""", new[] { "MD004" }, new[] { "MD005" })]
    [InlineData("""op.alter_column("users", "name", new_column_name="full_name", existing_type=sa.String())""", new[] { "MD004" }, new[] { "MD005" })]
    [InlineData("""op.alter_column("users", "name", new_column_name="full_name", nullable=False)""", new[] { "MD004", "MD005" }, new string[0])]
    [InlineData("""op.alter_column("users", "name", nullable=False)""", new[] { "MD005" }, new[] { "MD004" })]
    public void Alembic_AlterColumn_SeparatesRenameFromDefinitionChange(string call, string[] expected, string[] notExpected)
    {
        var py = $$"""
            from alembic import op
            import sqlalchemy as sa

            revision = "b2"
            down_revision = "a1"


            def upgrade():
                {{call}}


            def downgrade():
                op.execute("SELECT 1")
            """;

        var codes = Codes(new PythonMigrationParser(), "/repo/alembic/versions/b2_rename.py", py);
        foreach (var code in expected) Assert.Contains(code, codes);
        foreach (var code in notExpected) Assert.DoesNotContain(code, codes);
    }

    [Theory]
    [InlineData("""migrations.AddConstraint(model_name="user", constraint=models.UniqueConstraint(fields=["email", "tenant"], name="uq_user_email")),""", "MD011")]
    [InlineData("""migrations.RemoveConstraint(model_name="user", name="uq_user_email"),""", "MD010")]
    public void Django_ConstraintOperations_AreDetected(string operation, string expected)
    {
        var codes = Codes(new PythonMigrationParser(), "/repo/accounts/migrations/0007_constraints.py", Django(operation));
        Assert.Contains(expected, codes);
    }

    [Theory]
    [InlineData("""migrations.AddConstraint(model_name="order", constraint=models.CheckConstraint(check=models.Q(total__gte=0), name="ck_order_total")),""")]
    [InlineData("""migrations.RemoveConstraint(model_name="order", name="ck_order_total"),""")]
    public void Django_CheckConstraints_AreNotFlagged(string operation)
    {
        var codes = Codes(new PythonMigrationParser(), "/repo/shop/migrations/0008_checks.py", Django(operation));
        Assert.DoesNotContain("MD010", codes);
        Assert.DoesNotContain("MD011", codes);
    }

    private static string Django(string operation) => $$"""
        from django.db import migrations, models


        class Migration(migrations.Migration):
            dependencies = [("app", "0006_previous")]

            operations = [
                {{operation}}
            ]
        """;
}
