namespace MigrationDoctor.Models;

/// <summary>
/// Language-agnostic normalized database migration operation kinds.
/// </summary>
public enum OperationKind
{
    DropColumn,
    DropTable,
    AddColumn,
    AlterColumn,
    RenameColumn,
    RenameTable,
    CreateTable,
    CreateIndex,
    AddForeignKey,
    AddUniqueConstraint,
    DropConstraint,
    DataBackfill,
    RawSql
}

/// <summary>
/// Normalized <see cref="MigrationOperation.ConstraintKind"/> values, plus inference of the kind
/// from common constraint naming conventions when the migration doesn't state it.
/// </summary>
public static class ConstraintKinds
{
    public const string PrimaryKey = "PrimaryKey";
    public const string UniqueConstraint = "UniqueConstraint";
    public const string ForeignKey = "ForeignKey";
    public const string Check = "Check";
    public const string Default = "Default";
    public const string Constraint = "Constraint";

    /// <summary>
    /// Infers a constraint kind from its name: Postgres defaults (<c>t_col_fkey</c>, <c>t_pkey</c>, <c>t_col_key</c>,
    /// <c>t_col_check</c>), EF Core / SQL Server prefixes (<c>FK_</c>, <c>PK_</c>, <c>UQ_</c>/<c>AK_</c>, <c>CK_</c>, <c>DF_</c>)
    /// and Alembic/Rails style prefixes (<c>fk_</c>, <c>uq_</c>, <c>ck_</c>).
    /// </summary>
    public static string FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Constraint;
        }

        var n = name.Trim().Trim('"', '[', ']', '`').ToLowerInvariant();

        if (n.StartsWith("fk_") || n.StartsWith("fk-") || System.Text.RegularExpressions.Regex.IsMatch(n, @"_(fkey\d*|fk)$"))
        {
            return ForeignKey;
        }

        if (n.StartsWith("pk_") || n.StartsWith("pk-") || n.EndsWith("_pkey"))
        {
            return PrimaryKey;
        }

        if (n.StartsWith("df_") || n.EndsWith("_default"))
        {
            return Default;
        }

        if (n.StartsWith("ck_") || n.StartsWith("chk_") || n.EndsWith("_check"))
        {
            return Check;
        }

        if (n.StartsWith("uq_") || n.StartsWith("ak_") || n.StartsWith("uk_") || n.EndsWith("_key") || n.EndsWith("_unique") || n.EndsWith("_uniq"))
        {
            return UniqueConstraint;
        }

        return Constraint;
    }
}

/// <summary>
/// Severity level for a zero-downtime or migration safety hazard.
/// </summary>
public enum HazardSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// A single normalized DDL/DML operation extracted from a migration file
/// across C# (EF Core, FluentMigrator), SQL (DbUp, Prisma, Drizzle, Goose, golang-migrate),
/// TypeScript (TypeORM, Knex), Python (Alembic, Django), and Go (Goose).
/// </summary>
/// <param name="RequiresPriorState">
/// True when the operation states only the column's new definition (e.g. Django <c>AlterField</c>), so whether it
/// changes the database at all depends on the previous model state, which a static scan can't see.
/// </param>
public sealed record MigrationOperation(
    OperationKind Kind,
    int LineNumber,
    string? Table = null,
    string? Column = null,
    string? NewName = null,
    bool? IsNullable = null,
    bool HasDefaultValue = false,
    string? ColumnType = null,
    string? ReferencedTable = null,
    IReadOnlyList<string>? Columns = null,
    string? RawSql = null,
    bool IsUnique = false,
    bool? IsConcurrent = null,
    string? ConstraintKind = null,
    IReadOnlySet<string>? SuppressedRules = null,
    bool RequiresPriorState = false,
    string? DefaultExpression = null,
    bool DefaultIsSql = false,
    bool IsGenerated = false,
    OnlineDdl OnlineDdl = OnlineDdl.None,
    string? OldColumnType = null,
    bool? OldIsNullable = null)
{
    /// <summary>
    /// How the database evaluates the column default: <see cref="DefaultKind.Constant"/> for a value the
    /// framework writes as a literal, otherwise the volatility of <see cref="DefaultExpression"/> as SQL.
    /// </summary>
    public DefaultKind DefaultKind => !HasDefaultValue && DefaultExpression is null
        ? DefaultKind.None
        : DefaultExpression is null
            ? DefaultKind.Unknown
            : DefaultIsSql ? DefaultExpressions.Classify(DefaultExpression) : DefaultKind.Constant;
}

/// <summary>PostgreSQL's view of a column default; <see cref="Unknown"/> is treated as volatile.</summary>
public enum DefaultKind
{
    None,
    Constant,
    NonVolatile,
    Volatile,
    Unknown
}

/// <summary>An online/offline hint written on an <c>ALTER TABLE</c> statement.</summary>
public enum OnlineDdl
{
    None,

    /// <summary>MySQL <c>ALGORITHM=INSTANT</c>, or <c>ALGORITHM=INPLACE</c> with <c>LOCK=NONE</c>.</summary>
    MySqlOnline,

    /// <summary>MySQL <c>ALGORITHM=COPY</c>, or <c>LOCK=SHARED</c>/<c>LOCK=EXCLUSIVE</c>.</summary>
    MySqlOffline,

    /// <summary>SQL Server <c>WITH (ONLINE = ON)</c>.</summary>
    SqlServerOnline
}

/// <summary>
/// Normalized representation of one parsed migration file.
/// </summary>
public sealed record MigrationDocument(
    string MigrationName,
    string Language,
    string Framework,
    string FilePath,
    string RelativePath,
    int ClassLineNumber,
    IReadOnlyList<MigrationOperation> Operations,
    bool HasDownOperations,
    bool DownThrowsNotSupported,
    IReadOnlySet<string> FileLevelSuppressedRules,
    bool SupportsDownRollback = true)
{
    /// <summary>The database the migration targets; <see cref="DatabaseEngine.Auto"/> when unknown.</summary>
    public DatabaseEngine Database { get; init; } = DatabaseEngine.Auto;

    /// <summary>
    /// Where <see cref="Database"/> came from, e.g. "Npgsql.EntityFrameworkCore.PostgreSQL in src/Data/Data.csproj",
    /// "config", or why it stayed generic. Null when nothing was found.
    /// </summary>
    public string? DatabaseSource { get; init; }

    /// <summary>How the file changed relative to <c>--since-ref</c>; <see cref="ChangeKind.NotDiffed"/> on a full scan.</summary>
    public ChangeKind Change { get; init; } = ChangeKind.NotDiffed;

    /// <summary>
    /// False for a migration that was read only as context (a sibling of a changed migration under <c>--since-ref</c>):
    /// rules don't report on it, but it informs cross-file checks such as migration heads and versions.
    /// </summary>
    public bool InScope { get; init; } = true;

    /// <summary>
    /// The migration's own id in a dependency graph (Alembic <c>revision</c>, Django migration name). Null for
    /// frameworks that order migrations by version number instead.
    /// </summary>
    public string? RevisionId { get; init; }

    /// <summary>Graph parents (Alembic <c>down_revision</c>, same-app Django <c>dependencies</c>); two or more for a merge migration.</summary>
    public IReadOnlyList<string> Parents { get; init; } = [];

    /// <summary>Migrations a Django squashed migration replaces (<c>replaces</c>).</summary>
    public IReadOnlyList<string> Replaces { get; init; } = [];

    /// <summary>True when an Alembic migration declares <c>branch_labels</c>: several heads are then intentional.</summary>
    public bool HasBranchLabels { get; init; }

    /// <summary>A version stated in the migration itself (FluentMigrator <c>[Migration(n)]</c>); otherwise it comes from the file name.</summary>
    public string? DeclaredVersion { get; init; }
}

/// <summary>How a migration file changed relative to the <c>--since-ref</c> base.</summary>
public enum ChangeKind
{
    /// <summary>Full scan: no diff was taken.</summary>
    NotDiffed,

    /// <summary>A new file in the diff (<c>git diff --diff-filter=A</c>).</summary>
    Added,

    /// <summary>An existing file whose content changed: it is (or may be) already deployed.</summary>
    Modified,

    /// <summary>An existing file that was moved or renamed: already deployed, not new.</summary>
    Renamed,

    /// <summary>Not in the diff: read only as context.</summary>
    Unchanged
}

/// <summary>One group of scanned files that share an engine and the source it was taken from.</summary>
public sealed record DatabaseDetection(DatabaseEngine Engine, string? Source, int Files);

/// <summary>
/// A single actionable migration safety hazard reported by an <c>IMigrationRule</c>.
/// </summary>
public sealed record MigrationHazard(
    string Code,
    string Title,
    HazardSeverity Severity,
    string FilePath,
    int LineNumber,
    string Message,
    string ExpandContractFix);

/// <summary>
/// Complete report returned by the migration analysis engine.
/// </summary>
public sealed record MigrationReport(
    string RootDirectory,
    DateTimeOffset TimestampUtc,
    int FilesScanned,
    int TotalOperations,
    IReadOnlyList<string> FrameworksDetected,
    IReadOnlyList<MigrationHazard> Hazards)
{
    public int ErrorCount => Hazards.Count(h => h.Severity == HazardSeverity.Error);
    public int WarningCount => Hazards.Count(h => h.Severity == HazardSeverity.Warning);
    public int InfoCount => Hazards.Count(h => h.Severity == HazardSeverity.Info);

    /// <summary>
    /// The git ref used with <c>--since-ref</c>, if any. When set, scanning zero files is expected
    /// (the change touched no migrations); when unset, zero files usually means a wrong path or filter.
    /// </summary>
    public string? SinceGitRef { get; init; }

    /// <summary>
    /// The one engine every scanned file was analysed for; <see cref="DatabaseEngine.Auto"/> when unknown or when
    /// files target different engines (see <see cref="DatabaseDetections"/>).
    /// </summary>
    public DatabaseEngine Database { get; init; } = DatabaseEngine.Auto;

    /// <summary>Which engine each group of scanned files was analysed for, and where that came from.</summary>
    public IReadOnlyList<DatabaseDetection> DatabaseDetections { get; init; } = [];

    /// <summary>Findings hidden by inline <c>migration-doctor-ignore</c> comments.</summary>
    public int SuppressedCount { get; init; }

    /// <summary>True when nothing was scanned, so the report cannot claim the migrations are safe.</summary>
    public bool NothingScanned => FilesScanned == 0;
}

/// <summary>
/// Optional per-repository configuration loaded from .migrationdoctor.json.
/// </summary>
public sealed record MigrationDoctorConfig(
    IReadOnlyList<string> IgnoreRules,
    IReadOnlyList<string> IgnorePaths,
    DatabaseEngine Database = DatabaseEngine.Auto,
    bool RequireSuppressionReason = false,
    IReadOnlyDictionary<string, RuleLevel>? RuleLevels = null)
{
    public static MigrationDoctorConfig Empty { get; } = new([], []);

    /// <summary>Where <see cref="Database"/> came from when it isn't <see cref="DatabaseEngine.Auto"/>: "config" or "--database".</summary>
    public string DatabaseOrigin { get; init; } = "config";

    /// <summary>Rules that don't run: <c>ignoreRules</c> plus every rule set to <c>off</c> in <c>rules</c>.</summary>
    public IReadOnlySet<string> DisabledRules =>
        IgnoreRules
            .Concat((RuleLevels ?? new Dictionary<string, RuleLevel>()).Where(kv => kv.Value == RuleLevel.Off).Select(kv => kv.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}

/// <summary>A per-rule level from the <c>rules</c> config setting.</summary>
public enum RuleLevel
{
    Off,
    Info,
    Warning,
    Error
}

/// <summary>
/// The database a project's migrations run against. Lock behaviour differs by engine, so rules can tune
/// their severity and fix text to it. <see cref="Auto"/> means unknown: rules give engine-neutral advice.
/// </summary>
public enum DatabaseEngine
{
    Auto,
    PostgreSql,
    SqlServer,
    MySql,
    Sqlite
}

public static class DatabaseEngineNames
{
    public const string Expected = "postgresql, sqlserver, mysql, sqlite";

    public static bool TryParse(string? value, out DatabaseEngine engine)
    {
        engine = (value ?? "").Trim().ToLowerInvariant() switch
        {
            "postgresql" or "postgres" or "pg" => DatabaseEngine.PostgreSql,
            "sqlserver" or "mssql" or "azuresql" => DatabaseEngine.SqlServer,
            "mysql" or "mariadb" => DatabaseEngine.MySql,
            "sqlite" => DatabaseEngine.Sqlite,
            "auto" => DatabaseEngine.Auto,
            _ => (DatabaseEngine)(-1)
        };
        return Enum.IsDefined(engine);
    }

    /// <summary>
    /// One line per group of files in <see cref="MigrationReport.DatabaseDetections"/>, saying which engine the
    /// rules used and where it came from, e.g. "PostgreSQL (detected: Npgsql.EntityFrameworkCore.PostgreSQL in src/Data/Data.csproj)".
    /// </summary>
    public static IReadOnlyList<string> Describe(MigrationReport report)
    {
        var groups = report.DatabaseDetections;
        return groups.Select(g =>
        {
            var text = g.Engine == DatabaseEngine.Auto
                ? g.Source is { } why && why.StartsWith("generic: ", StringComparison.Ordinal)
                    ? $"Generic ({why["generic: ".Length..]}; engine-neutral advice)"
                    : "Not detected (engine-neutral advice; set \"database\" in .migrationdoctor.json)"
                : g.Source is { } source ? $"{Display(g.Engine)} ({source})" : Display(g.Engine);
            return groups.Count > 1 ? $"{text}: {g.Files} file(s)" : text;
        }).ToList();
    }

    public static string Display(DatabaseEngine engine) => engine switch
    {
        DatabaseEngine.PostgreSql => "PostgreSQL",
        DatabaseEngine.SqlServer => "SQL Server",
        DatabaseEngine.MySql => "MySQL / MariaDB",
        DatabaseEngine.Sqlite => "SQLite",
        _ => "Not set (engine-neutral advice)"
    };
}
