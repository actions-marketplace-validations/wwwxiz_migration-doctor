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
        new MixedDdlAndDataBackfillRule(),
        new MigrationOrderingRule()
    ];

    /// <param name="today">The date suppression expiry is checked against; defaults to today (UTC).</param>
    public MigrationReport Analyze(
        string rootDirectory,
        IReadOnlyList<MigrationDocument> documents,
        MigrationDoctorConfig? config = null,
        DateOnly? today = null)
    {
        var disabledRules = config?.DisabledRules ?? new HashSet<string>();
        var activeRules = _rules
            .Where(r => !disabledRules.Contains(r.Code))
            .ToList();

        // An explicit engine (config or --database) wins over per-file detection.
        var configured = config?.Database ?? DatabaseEngine.Auto;
        var docs = configured == DatabaseEngine.Auto
            ? documents
            : documents.Select(d => d with { Database = configured, DatabaseSource = config!.DatabaseOrigin == "config" ? "from config" : $"from {config.DatabaseOrigin}" }).ToList();

        // Cross-file state is built from every document, including context-only ones (siblings of a changed
        // migration under --since-ref); rules report only on documents in scope.
        var context = new AnalysisContext(docs, diffScoped: docs.Any(d => d.Change != ChangeKind.NotDiffed));
        var scoped = docs.Where(d => d.InScope).ToList();

        var date = today ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var requireReason = config?.RequireSuppressionReason == true;

        List<MigrationHazard> Evaluate(SuppressionOptions options)
        {
            using var _ = RuleSuppression.Use(options);
            return scoped
                .SelectMany(doc => activeRules.SelectMany(rule => rule.Evaluate(doc, context)))
                .Distinct() // records compare by value: an identical finding repeated is pure noise
                .ToList();
        }

        var unsuppressed = Evaluate(new SuppressionOptions(Honor: false, RequireReason: false, EnforceExpiry: false, date));
        var enforced = new SuppressionOptions(Honor: true, requireReason, EnforceExpiry: true, date);
        var final = Evaluate(enforced);

        // Findings a suppression comment would hide, but that stay visible because it expired or gives no reason
        // (requireSuppressionReason), get a note saying why. Each cause is checked on its own, so both can apply.
        var relaxed = Evaluate(enforced with { RequireReason = false, EnforceExpiry = false }).ToHashSet();
        var shownByExpiry = Evaluate(enforced with { RequireReason = false }).ToHashSet();
        var shownByReasonRule = requireReason
            ? Evaluate(enforced with { EnforceExpiry = false }).ToHashSet()
            : [];
        var found = final.Select(h =>
        {
            var message = h.Message;
            var coveredByComment = !relaxed.Contains(h);
            if (coveredByComment && shownByExpiry.Contains(h) && enforced.Expired.TryGetValue((h.FilePath, h.Code), out var until))
            {
                message += DateOnly.TryParseExact(until, "yyyy-MM-dd", out _)
                    ? $" The inline suppression for {h.Code} expired on {until}."
                    : $" The inline suppression for {h.Code} has an invalid until date \"{until}\"; use YYYY-MM-DD.";
            }

            if (coveredByComment && shownByReasonRule.Contains(h))
            {
                message += $" An inline suppression for {h.Code} was ignored because it gives no reason: write `migration-doctor-ignore: {h.Code} -- <why>`.";
            }

            var severity = config?.RuleLevels is { } levels && levels.TryGetValue(h.Code, out var level)
                ? level switch
                {
                    RuleLevel.Info => HazardSeverity.Info,
                    RuleLevel.Warning => HazardSeverity.Warning,
                    _ => HazardSeverity.Error
                }
                : h.Severity;

            return h with { Message = message, Severity = severity };
        }).ToList();

        var hazards = found
            .OrderByDescending(h => h.Severity)
            .ThenBy(h => h.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.LineNumber)
            .ThenBy(h => h.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var frameworks = scoped
            .Select(d => $"{d.Framework} ({d.Language})")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new MigrationReport(
            RootDirectory: rootDirectory,
            TimestampUtc: DateTimeOffset.UtcNow,
            FilesScanned: scoped.Count,
            TotalOperations: scoped.Sum(d => d.Operations.Count),
            FrameworksDetected: frameworks,
            Hazards: hazards)
        {
            Database = configured != DatabaseEngine.Auto
                ? configured
                : scoped.Count > 0 && scoped.All(d => d.Database == scoped[0].Database) ? scoped[0].Database : DatabaseEngine.Auto,
            DatabaseDetections = scoped
                .GroupBy(d => (d.Database, d.DatabaseSource))
                .Select(g => new DatabaseDetection(g.Key.Database, g.Key.DatabaseSource, g.Count()))
                .OrderByDescending(d => d.Files)
                .ThenBy(d => d.Source, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            SuppressedCount = Math.Max(0, unsuppressed.Count - hazards.Count)
        };
    }
}
