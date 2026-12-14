using MigrationDoctor.Models;

namespace MigrationDoctor.Rules;

/// <summary>
/// Language-agnostic zero-downtime migration rule evaluated against a normalized <see cref="MigrationDocument"/>.
/// Works identically across C# EF Core today and future language adapters (FluentMigrator, Prisma, Alembic, Goose).
/// </summary>
public interface IMigrationRule
{
    string Code { get; }
    string Name { get; }
    /// <param name="context">What is known across files (migration sets, tables created earlier in the change).</param>
    IEnumerable<MigrationHazard> Evaluate(MigrationDocument document, AnalysisContext context);
}
