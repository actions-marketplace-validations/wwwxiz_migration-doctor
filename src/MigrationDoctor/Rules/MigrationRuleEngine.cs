using MigrationDoctor.Models;

namespace MigrationDoctor.Rules;

/// <summary>
/// Evaluates all registered <see cref="IMigrationRule"/> rules against normalized
/// <see cref="MigrationDocument"/> files and compiles a <see cref="MigrationReport"/>.
/// </summary>
public sealed class MigrationRuleEngine
{
    private readonly IReadOnlyList<IMigrationRule> _rules;

    public MigrationRuleEngine(IEnumerable<IMigrationRule>? rules = null)
    {
        _rules = rules?.ToList() ?? CreateDefaultRules();
    }

    public static IReadOnlyList<IMigrationRule> CreateDefaultRules() =>
    [
        new DestructiveColumnDropRule(),
        new DestructiveTableDropRule(),
        new NonNullableAddColumnWithoutDefaultRule(),
        new UnsafeRenameRule(),
        new LockingAlterColumnRule(),
        new DangerousRawSqlRule(),
        new UnindexedForeignKeyRule(),
        new IrreversibleMigrationRule(),
        new NonConcurrentIndexCreationRule(),
        new DestructiveConstraintDropRule(),
        new UniqueConstraintOnExistingTableRule(),
        new MixedDdlAndDataBackfillRule()
    ];

    public MigrationReport Analyze(
        string rootDirectory,
        IReadOnlyList<MigrationDocument> documents,
        MigrationDoctorConfig? config = null)
    {
        var ignoredRules = (config?.IgnoreRules ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var activeRules = _rules
            .Where(r => !ignoredRules.Contains(r.Code))
            .ToList();

        var hazards = documents
            .SelectMany(doc => activeRules.SelectMany(rule => rule.Evaluate(doc)))
            .Distinct() // records compare by value: an identical finding repeated is pure noise
            .OrderByDescending(h => h.Severity)
            .ThenBy(h => h.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.LineNumber)
            .ThenBy(h => h.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var frameworks = documents
            .Select(d => $"{d.Framework} ({d.Language})")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new MigrationReport(
            RootDirectory: rootDirectory,
            TimestampUtc: DateTimeOffset.UtcNow,
            FilesScanned: documents.Count,
            TotalOperations: documents.Sum(d => d.Operations.Count),
            FrameworksDetected: frameworks,
            Hazards: hazards);
    }
}
