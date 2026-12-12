# Contributing to MigrationDoctor

Thank you for helping make database deployments safer across the open-source community!

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)

## Local Setup

```bash
git clone https://github.com/wwwxiz/migration-doctor.git
cd migration-doctor

dotnet build -c Release
dotnet test
dotnet run --project src/MigrationDoctor -- check ./samples/unsafe-migrations
```

## Adding a New Zero-Downtime Rule (`MD009+`)

1. Implement `IMigrationRule` in `src/MigrationDoctor/Rules/BuiltInMigrationRules.cs`.
2. Register it in `MigrationRuleEngine.CreateDefaultRules()` and `SarifReporter.GetRuleShortDescription()`.
3. Add unit tests in `tests/MigrationDoctor.Tests/MigrationRulesTests.cs`.
4. Document the rule in `README.md`.

## Adding a New Language / ORM Adapter (`IMigrationParser`)

1. Implement `IMigrationParser` under `src/MigrationDoctor/Parsers/` (mapping ORM DDL calls to normalized `MigrationOperation` items).
2. Register the parser in `MigrationDiscovery`.
3. Add parser unit tests under `tests/MigrationDoctor.Tests/`.
