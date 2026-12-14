using System.Text.RegularExpressions;
using MigrationDoctor.Models;

namespace MigrationDoctor.Rules;

/// <summary>
/// MD001: Dropping a column breaks rolling deployments while previous app instances still SELECT/INSERT it.
/// </summary>
public sealed class DestructiveColumnDropRule : IMigrationRule
{
    public string Code => "MD001";
    public string Name => "Destructive Column Drop";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        foreach (var op in document.Operations.Where(o => o.Kind == OperationKind.DropColumn))
        {
            if (RuleSuppression.IsSuppressed(Code, op, document))
            {
                continue;
            }

            var target = FormatTableCol(op.Table, op.Column);
            yield return new MigrationHazard(
                Code: Code,
                Title: $"Dropping column {target}",
                Severity: HazardSeverity.Error,
                FilePath: document.RelativePath,
                LineNumber: op.LineNumber,
                Message: $"Dropping {target} during a rolling deploy breaks running app pods that still reference the column.",
                ExpandContractFix: "Phase 1: Remove code references / add [NotMapped] (or modelBuilder.Ignore) and deploy. Phase 2: Drop the column in a separate follow-up release (add `// migration-doctor-ignore: MD001` once Phase 1 is live).");
        }
    }

    internal static string FormatTableCol(string? table, string? col)
        => !string.IsNullOrWhiteSpace(table) && !string.IsNullOrWhiteSpace(col)
            ? $"'{table}.{col}'"
            : !string.IsNullOrWhiteSpace(col)
                ? $"'{col}'"
                : "column";
}

/// <summary>
/// MD002: Dropping a table causes immediate data loss and crashes live queries during rolling deploys.
/// </summary>
public sealed class DestructiveTableDropRule : IMigrationRule
{
    public string Code => "MD002";
    public string Name => "Destructive Table Drop";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        foreach (var op in document.Operations.Where(o => o.Kind == OperationKind.DropTable))
        {
            if (RuleSuppression.IsSuppressed(Code, op, document))
            {
                continue;
            }

            var table = string.IsNullOrWhiteSpace(op.Table) ? "table" : $"'{op.Table}'";
            yield return new MigrationHazard(
                Code: Code,
                Title: $"Dropping table {table}",
                Severity: HazardSeverity.Error,
                FilePath: document.RelativePath,
                LineNumber: op.LineNumber,
                Message: $"Dropping {table} permanently destroys data and fails in-flight requests from previous app instances.",
                ExpandContractFix: "Stop all reads/writes to the table in an earlier deployment, verify zero traffic & back up data, then drop with `// migration-doctor-ignore: MD002`.");
        }
    }
}

/// <summary>
/// MD003: Adding a NOT NULL column without a default value fails on non-empty tables. On a known engine it also
/// flags additions that rewrite the table (PostgreSQL volatile defaults and identity/stored generated columns)
/// and states SQL Server's edition dependency.
/// </summary>
public sealed class NonNullableAddColumnWithoutDefaultRule : IMigrationRule
{
    public string Code => "MD003";
    public string Name => "Non-Nullable or Table-Rewriting Column Addition";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        var newlyCreatedTables = context.NewTables(document);

        foreach (var op in document.Operations.Where(o => o.Kind == OperationKind.AddColumn))
        {
            // A table created earlier in this same migration is still empty, so NOT NULL can't fail on it.
            if (RuleSuppression.IsSuppressed(Code, op, document) || NewTables.Contains(newlyCreatedTables, op.Table))
            {
                continue;
            }

            var target = DestructiveColumnDropRule.FormatTableCol(op.Table, op.Column);

            if (document.Database == DatabaseEngine.PostgreSql && RewritesOnPostgres(op))
            {
                var what = op.IsGenerated
                    ? "an identity, serial or stored generated column"
                    : $"a column whose default `{op.DefaultExpression}` is {(op.DefaultKind == DefaultKind.Volatile ? "volatile" : "not known to be non-volatile")}";
                yield return new MigrationHazard(
                    Code: Code,
                    Title: $"AddColumn {target} rewrites the table",
                    Severity: HazardSeverity.Warning,
                    FilePath: document.RelativePath,
                    LineNumber: op.LineNumber,
                    Message: $"On PostgreSQL, adding {what} computes a value for every existing row, so the table is rewritten under an ACCESS EXCLUSIVE lock that blocks reads and writes. Constant and non-volatile defaults such as now() are stored once and don't rewrite.",
                    ExpandContractFix: op.IsGenerated
                        ? "Add a plain nullable column, backfill it in batches, then attach the sequence/identity or switch to the generated value in a later migration."
                        : "Add the column without the default (or with a constant one), set the volatile default with a separate `ALTER COLUMN ... SET DEFAULT` (applies to new rows only), and backfill existing rows in batches.");
                continue;
            }

            if (op.IsNullable == false && !op.HasDefaultValue)
            {
                var online = document.Database == DatabaseEngine.MySql && op.OnlineDdl == OnlineDdl.MySqlOnline;
                yield return new MigrationHazard(
                    Code: Code,
                    Title: $"Non-nullable AddColumn {target} without default",
                    Severity: online ? HazardSeverity.Info : HazardSeverity.Error,
                    FilePath: document.RelativePath,
                    LineNumber: op.LineNumber,
                    Message: online
                        ? $"Adding non-nullable column {target} with no default: MySQL fills existing rows with the type's implicit default (0, '' ...), and the ALGORITHM/LOCK clause keeps the change online. Check that the implicit value is valid for your data."
                        : $"Adding non-nullable column {target} with no defaultValue/defaultValueSql will fail immediately if the table already contains rows.",
                    ExpandContractFix: "Expand: Add the column with `nullable: true` (or provide a constant `defaultValue`). Migrate: Backfill existing rows in batches. Contract: Enforce NOT NULL in a later migration.");
                continue;
            }

            if (document.Database == DatabaseEngine.SqlServer && op.IsNullable == false && op.HasDefaultValue && !op.IsGenerated)
            {
                var perRow = op.DefaultKind == DefaultKind.Volatile || (op.DefaultKind == DefaultKind.Unknown && op.DefaultExpression is not null);
                yield return new MigrationHazard(
                    Code: Code,
                    Title: perRow ? $"AddColumn {target} rewrites the table" : $"AddColumn {target}: online only on Enterprise / Azure SQL",
                    Severity: perRow ? HazardSeverity.Warning : HazardSeverity.Info,
                    FilePath: document.RelativePath,
                    LineNumber: op.LineNumber,
                    Message: perRow
                        ? $"On SQL Server, a NOT NULL column whose default `{op.DefaultExpression}` is evaluated per row is written into every existing row under a schema-modification lock."
                        : $"On SQL Server, adding NOT NULL column {target} with a constant default is a metadata-only change on Enterprise edition and Azure SQL. On Standard, Web and Express editions it writes the default into every row and holds a schema-modification lock for the duration.",
                    ExpandContractFix: "On Standard edition or a large table: add the column as nullable, backfill in batches, then add the default and NOT NULL in a later migration.");
            }
        }
    }

    /// <summary>PostgreSQL 11+ rewrites the table when the added column's value must be computed per row.</summary>
    internal static bool RewritesOnPostgres(MigrationOperation op)
        => op.IsGenerated
           || op.DefaultKind == DefaultKind.Volatile
           || (op.DefaultKind == DefaultKind.Unknown && op.DefaultExpression is not null);
}

/// <summary>
/// MD004: Renaming a column or table in-place breaks zero-downtime rolling deployments.
/// </summary>
public sealed class UnsafeRenameRule : IMigrationRule
{
    public string Code => "MD004";
    public string Name => "Unsafe Column or Table Rename";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        foreach (var op in document.Operations.Where(o => o.Kind is OperationKind.RenameColumn or OperationKind.RenameTable))
        {
            if (RuleSuppression.IsSuppressed(Code, op, document))
            {
                continue;
            }

            if (op.Kind == OperationKind.RenameColumn)
            {
                var from = DestructiveColumnDropRule.FormatTableCol(op.Table, op.Column);
                var to = string.IsNullOrWhiteSpace(op.NewName) ? "new name" : $"'{op.NewName}'";
                yield return new MigrationHazard(
                    Code: Code,
                    Title: $"In-place column rename {from} -> {to}",
                    Severity: HazardSeverity.Error,
                    FilePath: document.RelativePath,
                    LineNumber: op.LineNumber,
                    Message: $"Renaming {from} to {to} immediately breaks running app pods querying the old column name.",
                    ExpandContractFix: "Use Expand-Contract: 1) Add new nullable column, 2) Dual-write & backfill, 3) Switch reads to new column, 4) Drop old column in a later deploy.");
            }
            else
            {
                var from = string.IsNullOrWhiteSpace(op.Table) ? "table" : $"'{op.Table}'";
                var to = string.IsNullOrWhiteSpace(op.NewName) ? "new name" : $"'{op.NewName}'";
                yield return new MigrationHazard(
                    Code: Code,
                    Title: $"In-place table rename {from} -> {to}",
                    Severity: HazardSeverity.Error,
                    FilePath: document.RelativePath,
                    LineNumber: op.LineNumber,
                    Message: $"Renaming table {from} to {to} breaks in-flight queries from previous app instances.",
                    ExpandContractFix: "Create the new table (or compatibility view), dual-write & backfill data, switch reads, and drop the old table in a later release.");
            }
        }
    }
}

/// <summary>
/// MD005: AlterColumn can acquire exclusive table-rewrite locks or fail on incompatible existing data.
/// </summary>
public sealed class LockingAlterColumnRule : IMigrationRule
{
    public string Code => "MD005";
    public string Name => "Potentially Locking Column Alteration";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        var newlyCreatedTables = context.NewTables(document);

        foreach (var op in document.Operations.Where(o => o.Kind == OperationKind.AlterColumn))
        {
            if (RuleSuppression.IsSuppressed(Code, op, document) || NewTables.Contains(newlyCreatedTables, op.Table))
            {
                continue;
            }

            var target = DestructiveColumnDropRule.FormatTableCol(op.Table, op.Column);

            if (op.RequiresPriorState)
            {
                yield return new MigrationHazard(
                    Code: Code,
                    Title: $"AlterField on {target} (verify generated SQL)",
                    Severity: HazardSeverity.Info,
                    FilePath: document.RelativePath,
                    LineNumber: op.LineNumber,
                    Message: $"This migration restates the definition of {target}. It is a no-op in the database if only choices, help_text, verbose_name or validators changed, but a type, length or NOT NULL change can rewrite or lock the table.",
                    ExpandContractFix: "Check the generated SQL (Django: `python manage.py sqlmigrate <app> <migration>`). If it alters the column type or nullability on a large table, add a new column, backfill in batches, and swap.");
                continue;
            }
            // varchar(n) -> varchar(m >= n) / text is metadata-only on PostgreSQL, unless NOT NULL is also being added.
            var tightens = op.IsNullable == false && op.OldIsNullable != false;
            if (document.Database == DatabaseEngine.PostgreSql
                && DefaultExpressions.IsPostgresTextWidening(op.OldColumnType, op.ColumnType)
                && !tightens)
            {
                continue;
            }

            var extra = op.IsNullable == false && !op.HasDefaultValue
                ? " Tightening to NOT NULL scans the full table and fails if any NULL row remains."
                : " Changing column type/precision can trigger an exclusive table rewrite lock on large tables.";

            var (severity, note) = (document.Database, op.OnlineDdl) switch
            {
                (DatabaseEngine.MySql, OnlineDdl.MySqlOnline) =>
                    (HazardSeverity.Info, " The ALGORITHM/LOCK clause makes MySQL run the change online, or fail instead of locking if it can't."),
                (DatabaseEngine.MySql, OnlineDdl.MySqlOffline) =>
                    (HazardSeverity.Error, " ALGORITHM=COPY or LOCK=SHARED/EXCLUSIVE copies the table and blocks writes for the whole rebuild."),
                (DatabaseEngine.SqlServer, OnlineDdl.SqlServerOnline) =>
                    (HazardSeverity.Info, " WITH (ONLINE = ON) keeps the table available while the column is altered (Enterprise edition or Azure SQL)."),
                _ => (HazardSeverity.Warning, "")
            };

            yield return new MigrationHazard(
                Code: Code,
                Title: $"AlterColumn on {target}",
                Severity: severity,
                FilePath: document.RelativePath,
                LineNumber: op.LineNumber,
                Message: $"Altering {target} in-place may block concurrent reads/writes.{extra}{note}",
                ExpandContractFix: "Verify existing row sizes/nulls first; for large high-traffic tables, prefer adding a new column, backfilling in batches, and swapping.");
        }
    }
}

/// <summary>
/// MD006: Inspects raw SQL statements for destructive DDL/DML or locking index creation.
/// </summary>
public sealed partial class DangerousRawSqlRule : IMigrationRule
{
    public string Code => "MD006";
    public string Name => "Dangerous Raw SQL";

    [GeneratedRegex(@"\b(DROP\s+TABLE|DROP\s+COLUMN|TRUNCATE\s+TABLE|TRUNCATE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DestructiveDdlRegex();

    [GeneratedRegex(@"\b(DELETE\s+FROM|UPDATE)\s+[A-Za-z0-9_\[\]""\.]+(?![\s\S]*\bWHERE\b)", RegexOptions.IgnoreCase)]
    private static partial Regex UnfilteredWriteRegex();

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        foreach (var op in document.Operations.Where(o => o.Kind == OperationKind.RawSql && !string.IsNullOrWhiteSpace(o.RawSql)))
        {
            if (RuleSuppression.IsSuppressed(Code, op, document))
            {
                continue;
            }

            var sql = op.RawSql!;
            var ddlMatch = DestructiveDdlRegex().Match(sql);
            if (ddlMatch.Success)
            {
                yield return new MigrationHazard(
                    Code: Code,
                    Title: $"Destructive raw SQL ({ddlMatch.Value.ToUpperInvariant()})",
                    Severity: HazardSeverity.Error,
                    FilePath: document.RelativePath,
                    LineNumber: op.LineNumber,
                    Message: $"Raw SQL executes `{ddlMatch.Value.ToUpperInvariant()}`, which can destroy data or break live queries during rolling deploys.",
                    ExpandContractFix: "Decommission code references in an earlier release first, back up affected data, and document approval with `// migration-doctor-ignore: MD006`.");
                continue;
            }

            if (UnfilteredWriteRegex().IsMatch(sql))
            {
                yield return new MigrationHazard(
                    Code: Code,
                    Title: "Unfiltered UPDATE or DELETE in raw SQL",
                    Severity: HazardSeverity.Warning,
                    FilePath: document.RelativePath,
                    LineNumber: op.LineNumber,
                    Message: "Raw SQL runs an UPDATE or DELETE without a WHERE clause, risking full-table lock escalation and unintended data modification.",
                    ExpandContractFix: "Add an explicit WHERE filter and batch large data backfills in chunks (e.g., 1,000–5,000 rows per transaction).");
            }
        }
    }
}

/// <summary>
/// MD007: Flags Foreign Keys added without a supporting index on the referencing columns.
/// </summary>
public sealed class UnindexedForeignKeyRule : IMigrationRule
{
    public string Code => "MD007";
    public string Name => "Foreign Key Without Supporting Index";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        var indexes = document.Operations
            .Where(o => o.Kind == OperationKind.CreateIndex && !string.IsNullOrWhiteSpace(o.Table) && o.Columns is { Count: > 0 })
            .ToList();

        foreach (var fk in document.Operations.Where(o => o.Kind == OperationKind.AddForeignKey))
        {
            if (RuleSuppression.IsSuppressed(Code, fk, document))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(fk.Table) || fk.Columns is not { Count: > 0 })
            {
                continue;
            }

            // An index covers the FK if it is on the same table and its leading columns match the FK columns.
            var hasCoveringIndex = indexes.Any(idx =>
                idx.Table!.Equals(fk.Table, StringComparison.OrdinalIgnoreCase)
                && idx.Columns!.Count >= fk.Columns.Count
                && fk.Columns.Select((col, i) => idx.Columns[i].Equals(col, StringComparison.OrdinalIgnoreCase)).All(x => x));

            if (!hasCoveringIndex)
            {
                var colsText = string.Join(", ", fk.Columns);
                yield return new MigrationHazard(
                    Code: Code,
                    Title: $"Unindexed foreign key on '{fk.Table} ({colsText})'",
                    Severity: HazardSeverity.Warning,
                    FilePath: document.RelativePath,
                    LineNumber: fk.LineNumber,
                    Message: $"Foreign key on '{fk.Table} ({colsText})' has no matching CreateIndex in this migration, which can cause full table scans and lock contention on parent deletes/updates.",
                    ExpandContractFix: $"Add `migrationBuilder.CreateIndex(name: \"IX_{fk.Table}_{string.Join("_", fk.Columns)}\", table: \"{fk.Table}\", column: ...)` alongside the foreign key.");
            }
        }
    }
}

/// <summary>
/// MD008: Flags migrations whose Down() rollback method is empty or throws NotSupportedException.
/// </summary>
public sealed class IrreversibleMigrationRule : IMigrationRule
{
    public string Code => "MD008";
    public string Name => "Irreversible Migration (No Down Rollback)";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        if (!document.SupportsDownRollback || document.Operations.Count == 0)
        {
            yield break;
        }

        if (RuleSuppression.IsFileSuppressed(Code, document))
        {
            yield break;
        }

        if (!document.HasDownOperations || document.DownThrowsNotSupported)
        {
            var reason = document.DownThrowsNotSupported
                ? "throws NotSupportedException"
                : "is empty";

            yield return new MigrationHazard(
                Code: Code,
                Title: $"Irreversible migration '{document.MigrationName}'",
                Severity: HazardSeverity.Info,
                FilePath: document.RelativePath,
                LineNumber: document.ClassLineNumber,
                Message: $"Migration '{document.MigrationName}' has {document.Operations.Count} Up() operation(s), but Down() {reason}.",
                ExpandContractFix: "Implement matching rollback operations in Down() or document a forward-only recovery plan before deploying.");
        }
    }
}

/// <summary>
/// MD009: Flags non-concurrent index creation on existing tables (locks concurrent writes in PostgreSQL / SQL Server).
/// Skips tables newly created in the exact same migration.
/// </summary>
public sealed class NonConcurrentIndexCreationRule : IMigrationRule
{
    public string Code => "MD009";
    public string Name => "Non-Concurrent Index Creation";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        // MySQL/InnoDB builds secondary indexes online by default, and SQLite has no online build at all.
        if (document.Database is DatabaseEngine.MySql or DatabaseEngine.Sqlite)
        {
            yield break;
        }

        var newlyCreatedTables = context.NewTables(document);

        foreach (var idx in document.Operations.Where(o => o.Kind == OperationKind.CreateIndex && o.IsConcurrent == false))
        {
            if (RuleSuppression.IsSuppressed(Code, idx, document))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(idx.Table) && newlyCreatedTables.Contains(idx.Table))
            {
                continue;
            }

            var table = string.IsNullOrWhiteSpace(idx.Table) ? "existing table" : $"'{idx.Table}'";
            yield return new MigrationHazard(
                Code: Code,
                Title: $"Non-concurrent index creation on {table}",
                Severity: HazardSeverity.Warning,
                FilePath: document.RelativePath,
                LineNumber: idx.LineNumber,
                Message: document.Database switch
                {
                    DatabaseEngine.PostgreSql => $"A plain CREATE INDEX on PostgreSQL blocks INSERT/UPDATE/DELETE on {table} until the build finishes.",
                    DatabaseEngine.SqlServer => $"An offline index build on SQL Server blocks writes to {table} until the build finishes.",
                    _ => $"Creating an index on {table} without CONCURRENTLY / ONLINE = ON can block concurrent INSERT/UPDATE/DELETE traffic on large tables."
                },
                ExpandContractFix: document.Database switch
                {
                    DatabaseEngine.PostgreSql => "Use `CREATE INDEX CONCURRENTLY` outside a transaction: `.Annotation(\"Npgsql:CreatedConcurrently\", true)` (EF Core), `AddIndexConcurrently` with `atomic = False` (Django), `postgresql_concurrently=True` in an autocommit block (Alembic), or `-- +goose NO TRANSACTION` (Goose).",
                    DatabaseEngine.SqlServer => "Build the index online: `WITH (ONLINE = ON)` in SQL, `.Annotation(\"SqlServer:Online\", true)` (EF Core), or `.WithOptions().Online()` (FluentMigrator). Online builds need Enterprise edition or Azure SQL.",
                    _ => "Use `CREATE INDEX CONCURRENTLY` (PostgreSQL), `WITH (ONLINE = ON)` (SQL Server), `postgresql_concurrently=True` (Alembic), or `AddIndexConcurrently` (Django) outside a transaction. Set `database` in .migrationdoctor.json for engine-specific advice."
                });
        }
    }
}

/// <summary>
/// MD010: Flags dropping primary keys or unique/integrity constraints in-place.
/// </summary>
public sealed class DestructiveConstraintDropRule : IMigrationRule
{
    public string Code => "MD010";
    public string Name => "Destructive Constraint Drop";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        foreach (var op in document.Operations.Where(o => o.Kind == OperationKind.DropConstraint))
        {
            if (RuleSuppression.IsSuppressed(Code, op, document))
            {
                continue;
            }

            // Dropping a foreign key, CHECK or DEFAULT constraint only relaxes the schema: running app code
            // keeps working. ORMs (Prisma, EF Core, Alembic) also routinely drop and re-create FKs.
            if (op.ConstraintKind is ConstraintKinds.ForeignKey or ConstraintKinds.Check or ConstraintKinds.Default)
            {
                continue;
            }

            var kindLabel = string.IsNullOrWhiteSpace(op.ConstraintKind) ? "constraint" : op.ConstraintKind;
            var target = !string.IsNullOrWhiteSpace(op.Table) ? $" on '{op.Table}'" : string.Empty;

            yield return new MigrationHazard(
                Code: Code,
                Title: $"Dropping {kindLabel}{target}",
                Severity: HazardSeverity.Error,
                FilePath: document.RelativePath,
                LineNumber: op.LineNumber,
                Message: $"Dropping {kindLabel}{target} can break dependent foreign keys, logical replication, or uniqueness guarantees expected by running app pods.",
                ExpandContractFix: "Create replacement keys/indexes first, update dependent code & FKs in an earlier deploy, then drop with `migration-doctor-ignore: MD010`.");
        }
    }
}

/// <summary>
/// MD011: Flags adding a UNIQUE constraint or unique index on an existing table without pre-validation.
/// </summary>
public sealed class UniqueConstraintOnExistingTableRule : IMigrationRule
{
    public string Code => "MD011";
    public string Name => "Unique Constraint on Existing Table";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        var newlyCreatedTables = context.NewTables(document);

        var candidates = document.Operations.Where(o =>
            o.Kind == OperationKind.AddUniqueConstraint
            || (o.Kind == OperationKind.CreateIndex && o.IsUnique));

        foreach (var op in candidates)
        {
            if (RuleSuppression.IsSuppressed(Code, op, document))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(op.Table) && newlyCreatedTables.Contains(op.Table))
            {
                continue;
            }

            var table = string.IsNullOrWhiteSpace(op.Table) ? "existing table" : $"'{op.Table}'";
            yield return new MigrationHazard(
                Code: Code,
                Title: $"Unique constraint/index added to existing table {table}",
                Severity: HazardSeverity.Warning,
                FilePath: document.RelativePath,
                LineNumber: op.LineNumber,
                Message: $"Enforcing uniqueness on {table} scans the entire table and fails the deployment immediately if any duplicate rows exist in production.",
                ExpandContractFix: "Audit & deduplicate production rows first, build a `UNIQUE INDEX CONCURRENTLY`, and attach the constraint `USING INDEX` if needed.");
        }
    }
}

/// <summary>
/// MD012: Flags combining schema-altering DDL on existing tables with data-modifying DML backfills in the same migration.
/// </summary>
public sealed class MixedDdlAndDataBackfillRule : IMigrationRule
{
    private static readonly HashSet<OperationKind> SchemaAlteringKinds =
    [
        OperationKind.AddColumn,
        OperationKind.AlterColumn,
        OperationKind.DropColumn,
        OperationKind.RenameColumn,
        OperationKind.RenameTable,
        OperationKind.AddUniqueConstraint,
        OperationKind.DropConstraint
    ];

    public string Code => "MD012";
    public string Name => "Mixed Schema DDL and Data Backfill";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        // An operation that may be a no-op in the database (Django AlterField) doesn't count on its own.
        var hasSchemaDdl = document.Operations.Any(o => SchemaAlteringKinds.Contains(o.Kind) && !o.RequiresPriorState);
        if (!hasSchemaDdl)
        {
            yield break;
        }

        var firstBackfill = document.Operations.FirstOrDefault(o =>
            o.Kind == OperationKind.DataBackfill && !RuleSuppression.IsSuppressed(Code, o, document));

        if (firstBackfill is null)
        {
            yield break;
        }

        yield return new MigrationHazard(
            Code: Code,
            Title: "Mixed schema DDL and data backfill DML in single migration",
            Severity: HazardSeverity.Warning,
            FilePath: document.RelativePath,
            LineNumber: firstBackfill.LineNumber,
            Message: "Combining ALTER TABLE schema changes with data backfill (INSERT/UPDATE/DELETE) inside one transactional migration holds exclusive DDL locks until the entire backfill finishes.",
            ExpandContractFix: "Split into two steps: Migration 1 applies fast schema DDL only; Step 2 backfills data in small batched transactions outside the DDL lock.");
    }
}

/// <summary>
/// Tables created in the same migration are empty and unused by running app code, so changes to them
/// are safe for zero-downtime deploys.
/// </summary>
/// <summary>
/// MD013: Migration ordering conflicts. In Alembic and Django, two migrations that nothing depends on (two heads)
/// mean branches that were never merged, and the migrate command refuses to run. In version-ordered frameworks, two
/// migrations with one version collide, and a new migration whose version sorts before already-merged ones runs out
/// of order or not at all.
/// </summary>
public sealed class MigrationOrderingRule : IMigrationRule
{
    public string Code => "MD013";
    public string Name => "Migration Ordering Conflict";

    public IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context)
    {
        if (RuleSuppression.IsFileSuppressed(Code, document))
        {
            return [];
        }

        var family = MigrationSets.FamilyOf(document.Framework);
        if (MigrationSets.IsGraph(family))
        {
            return Heads(document, context, family);
        }

        return MigrationSets.IsVersioned(family) ? Versions(document, context) : [];
    }

    private IEnumerable<MigrationHazard> Heads(MigrationDocument document, AnalysisContext context, string family)
    {
        var graph = context.GraphOf(document);
        if (document.RevisionId is null || graph.HasBranchLabels)
        {
            yield break;
        }

        var heads = graph.Heads();
        if (heads.Count < 2 || !heads.Contains(document))
        {
            yield break;
        }

        var otherHeads = heads.Where(h => h != document).Select(h => $"'{h.MigrationName}'").ToList();
        var others = otherHeads.Count <= 3
            ? string.Join(", ", otherHeads)
            : $"{string.Join(", ", otherHeads.Take(3))} and {otherHeads.Count - 3} more";
        yield return Hazard(
            document,
            HazardSeverity.Error,
            "Multiple migration heads",
            $"Migration branches were never merged: nothing depends on '{document.MigrationName}' or on {others}. "
            + (family == "Alembic"
                ? "`alembic upgrade head` refuses to run with several heads."
                : "`manage.py migrate` refuses to run with conflicting leaf migrations."),
            family == "Alembic"
                ? "Create a merge revision: `alembic merge -m \"merge heads\" heads`, or point this migration's `down_revision` at the current head."
                : "Create a merge migration: `python manage.py makemigrations --merge`, or make this migration depend on the current latest one.");
    }

    private IEnumerable<MigrationHazard> Versions(MigrationDocument document, AnalysisContext context)
    {
        if (context.VersionOf(document) is not { } version)
        {
            yield break;
        }

        var duplicates = MigrationSets.KeysByVersion(MigrationSets.FamilyOf(document.Framework))
            ? context.SameVersion(document).ToList()
            : [];
        if (duplicates.Count > 0)
        {
            yield return Hazard(
                document,
                HazardSeverity.Error,
                $"Duplicate migration version {version}",
                $"'{document.MigrationName}' has the same version as {string.Join(", ", duplicates.Select(d => $"'{d.MigrationName}'"))}. Only one of them can be recorded as applied, so the other is skipped or the run fails, depending on the tool.",
                "Give this migration a new, later version (regenerate it, or rename its version prefix) so every migration in the folder has a unique version.");
        }

        if (!context.DiffScoped || document.Change != ChangeKind.Added)
        {
            yield break;
        }

        var newestMerged = context.SetOf(document)
            .Where(d => d.Change is ChangeKind.Unchanged or ChangeKind.Modified or ChangeKind.Renamed)
            .Select(d => (Doc: d, Version: context.VersionOf(d)))
            .Where(t => t.Version is { } v && v > version)
            .OrderByDescending(t => t.Version)
            .Select(t => t.Doc)
            .FirstOrDefault();
        if (newestMerged is not null)
        {
            yield return Hazard(
                document,
                HazardSeverity.Warning,
                $"Migration '{document.MigrationName}' is older than already-merged migrations",
                $"Its version {version} sorts before '{newestMerged.MigrationName}', which is already on the base branch. Databases that already ran the newer migrations will apply this one after them (EF Core, Knex, Prisma), reject it (Goose without -allow-missing) or never apply it (golang-migrate).",
                "Regenerate the migration so its version is later than every migration on the base branch.");
        }
    }

    private MigrationHazard Hazard(MigrationDocument document, HazardSeverity severity, string title, string message, string fix)
        => new(
            Code: Code,
            Title: title,
            Severity: severity,
            FilePath: document.RelativePath,
            LineNumber: Math.Max(1, document.ClassLineNumber),
            Message: message,
            ExpandContractFix: fix);
}

internal static class NewTables
{
    public static HashSet<string> In(MigrationDocument document) =>
        document.Operations
            .Where(o => o.Kind == OperationKind.CreateTable && !string.IsNullOrWhiteSpace(o.Table))
            .Select(o => o.Table!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static bool Contains(HashSet<string> newTables, string? table)
        => !string.IsNullOrWhiteSpace(table) && newTables.Contains(table);
}

/// <summary>How inline <c>migration-doctor-ignore</c> comments are applied during one evaluation.</summary>
/// <param name="Honor">False ignores every suppression, to count how many findings they hide.</param>
/// <param name="RequireReason">Only suppressions that give a reason hide findings (<c>requireSuppressionReason</c>).</param>
/// <param name="EnforceExpiry">Suppressions past their <c>until=</c> date (or with an invalid one) stop hiding findings.</param>
/// <param name="Today">The date expiry is checked against (UTC).</param>
internal sealed record SuppressionOptions(bool Honor, bool RequireReason, bool EnforceExpiry, DateOnly Today)
{
    /// <summary>Expired suppressions met during the evaluation: (relative file path, rule code) → the <c>until</c> value.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<(string File, string Code), string> Expired { get; } = new();

    public static SuppressionOptions Default => new(true, false, true, DateOnly.FromDateTime(DateTime.UtcNow));
}

internal static class RuleSuppression
{
    private static readonly AsyncLocal<SuppressionOptions?> Current = new();

    /// <summary>Applies <paramref name="options"/> to rule evaluations until the returned scope is disposed.</summary>
    public static IDisposable Use(SuppressionOptions options)
    {
        var previous = Current.Value;
        Current.Value = options;
        return new Scope(() => Current.Value = previous);
    }

    public static bool IsSuppressed(string ruleCode, MigrationOperation op, MigrationDocument doc)
        => IsFileSuppressed(ruleCode, doc)
           || (op.SuppressedRules is not null && Matches(op.SuppressedRules, ruleCode, doc));

    /// <summary>True when a file-level (header) comment suppresses <paramref name="ruleCode"/> for the whole file.</summary>
    public static bool IsFileSuppressed(string ruleCode, MigrationDocument doc)
        => Matches(doc.FileLevelSuppressedRules, ruleCode, doc);

    private static bool Matches(IReadOnlySet<string> set, string ruleCode, MigrationDocument doc)
    {
        var options = Current.Value ?? SuppressionOptions.Default;
        if (!options.Honor)
        {
            return false;
        }

        bool Has(string code)
        {
            if (!set.Contains(code)
                || (options.RequireReason && set.Contains(MigrationDoctor.Parsers.SuppressionParser.NoReasonPrefix + code)))
            {
                return false;
            }

            if (!options.EnforceExpiry || MigrationDoctor.Parsers.SuppressionParser.UntilOf(set, code) is not { } until)
            {
                return true;
            }

            if (DateOnly.TryParseExact(until, "yyyy-MM-dd", out var date) && options.Today < date)
            {
                return true;
            }

            options.Expired[(doc.RelativePath, ruleCode)] = until;
            return false;
        }

        return Has(ruleCode) || Has("*");
    }

    private sealed class Scope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
