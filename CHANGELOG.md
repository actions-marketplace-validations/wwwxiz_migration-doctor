# Changelog

All notable changes to **MigrationDoctor** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - 2026-12-12

### Added
- Initial release of `MigrationDoctor` (`Wwwxiz.MigrationDoctor` .NET 10 Global Tool & `wwwxiz/migration-doctor@v1` GitHub Action).
- Language-agnostic normalized migration AST (`IMigrationParser` -> `MigrationDocument` -> `IMigrationRule`).
- `EfCoreRoslynParser` powered by Roslyn (`Microsoft.CodeAnalysis.CSharp`) with exact 1-based line numbers, nested `CreateTable` foreign key extraction, `Down()` analysis, and inline `// migration-doctor-ignore: MD001` suppressions.
- 8 built-in zero-downtime rules (`MD001`–`MD008`) with Expand-Contract guidance.
- `--since-ref <git-ref>` mode to audit only newly added/changed migrations in Pull Requests.
- Terminal (`Spectre.Console`), Markdown, JSON, and line-accurate OASIS SARIF 2.1.0 reporters.
- `.migrationdoctor.json` configuration and `migration-doctor init`.
