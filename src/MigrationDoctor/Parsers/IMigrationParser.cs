using MigrationDoctor.Models;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Pluggable parser contract that translates a language-specific migration file
/// (e.g., C# EF Core today; FluentMigrator, TypeScript Prisma, Python Alembic, or Go Goose later)
/// into a normalized <see cref="MigrationDocument"/>.
/// </summary>
public interface IMigrationParser
{
    string Language { get; }
    string Framework { get; }
    IReadOnlyList<string> SupportedExtensions { get; }
    bool CanParse(string filePath, string content);
    MigrationDocument? Parse(string rootDir, string filePath, string content);
}
