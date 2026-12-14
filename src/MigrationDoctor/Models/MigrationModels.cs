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
    IReadOnlySet<string>? SuppressedRules = null);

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
    bool SupportsDownRollback = true);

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

    /// <summary>True when nothing was scanned, so the report cannot claim the migrations are safe.</summary>
    public bool NothingScanned => FilesScanned == 0;
}

/// <summary>
/// Optional per-repository configuration loaded from .migrationdoctor.json.
/// </summary>
public sealed record MigrationDoctorConfig(
    IReadOnlyList<string> IgnoreRules,
    IReadOnlyList<string> IgnorePaths)
{
    public static MigrationDoctorConfig Empty { get; } = new([], []);
}
