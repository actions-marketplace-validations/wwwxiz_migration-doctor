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
    IEnumerable<MigrationHazard> Evaluate(MigrationDocument document);
}
