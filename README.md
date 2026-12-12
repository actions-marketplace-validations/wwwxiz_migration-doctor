# 🛡️ MigrationDoctor

[![CI](https://github.com/wwwxiz/migration-doctor/actions/workflows/ci.yml/badge.svg)](https://github.com/wwwxiz/migration-doctor/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Wwwxiz.MigrationDoctor.svg)](https://www.nuget.org/packages/Wwwxiz.MigrationDoctor)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Wwwxiz.MigrationDoctor.svg)](https://www.nuget.org/packages/Wwwxiz.MigrationDoctor)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)

**MigrationDoctor** is a fast, **zero-database** ORM migration safety & zero-downtime linter (**.NET Global Tool** + **GitHub Action**). It uses **Roslyn AST parsing** to catch production-downtime hazards in **C# Entity Framework Core** migrations in milliseconds—with no live database connection required.

![MigrationDoctor Terminal Demo](docs/demo.svg)

> **Try it right now** on the included sample migrations:
> ```bash
> migration-doctor check ./samples/unsafe-migrations
> migration-doctor check ./samples/safe-migrations --strict
> ```

---

## Why MigrationDoctor?

Database migrations compile cleanly and pass unit tests—then take down production during rolling deployments:
- **`DropColumn` / `RenameColumn`** crashes live app pods still running the previous container version (`SELECT OldColumn ...`).
- **`AddColumn(nullable: false)` without a default** fails immediately on non-empty production tables or acquires an exclusive table-rewrite lock.
- **Unindexed Foreign Keys** cause lock amplification and full table scans on `JOIN` and `DELETE`.
- **EF Core has no built-in zero-downtime migration linter**, and external schema tools require spinning up a temporary database in CI.

MigrationDoctor parses your migration code statically in ~50ms, pinpoints the **exact `File.cs:Line`**, and gives your team the exact **Expand-Contract** zero-downtime fix.

---

## Quick Start

### Install as a .NET Global Tool
```bash
dotnet tool install -g Wwwxiz.MigrationDoctor
```

### Audit Migrations (`check`)
```bash
# Audit all migrations in the repository
migration-doctor check .

# Only audit NEW or modified migrations in a Pull Request (ideal for existing repos!)
migration-doctor check . --since-ref origin/main --strict

# Output Markdown, JSON, or line-accurate SARIF 2.1.0 (for GitHub Code Scanning)
migration-doctor check . --format markdown
migration-doctor check . --format json
migration-doctor check . --format sarif > migration-doctor.sarif
```

### Safe Expand-Contract Example (Before → After)

```diff
 protected override void Up(MigrationBuilder migrationBuilder)
 {
-    // ❌ MD003 ERROR: Fails or locks non-empty production tables!
-    migrationBuilder.AddColumn<string>(
-        name: "BillingRegion",
-        table: "Invoices",
-        nullable: false);
+    // ✅ Expand Phase: Add as nullable first, backfill in batches, enforce NOT NULL in next release
+    migrationBuilder.AddColumn<string>(
+        name: "BillingRegion",
+        table: "Invoices",
+        nullable: true);
 }
```

When intentionally executing **Phase 2 (Contract)** after old app instances are gone, document approval inline:

```csharp
// migration-doctor-ignore: MD001 -- LegacyTaxCode removed from app code in v2.4
migrationBuilder.DropColumn(name: "LegacyTaxCode", table: "Invoices");
```

---

## GitHub Action Usage

### Pull Request Comments & Job Summary
```yaml
name: Migration Safety Check

on:
  pull_request:
    branches: [main]

jobs:
  migration-doctor:
    runs-on: ubuntu-latest
    permissions:
      contents: read
      pull-requests: write # only needed if comment-pr is 'true'
    steps:
      - uses: actions/checkout@v7
        with:
          fetch-depth: 0 # needed when using since-ref
      - uses: wwwxiz/migration-doctor@v1
        with:
          path: '.'
          since-ref: 'origin/main'
          strict: 'false'
          write-summary: 'true'
          comment-pr: 'true'
```

### GitHub Code Scanning (Line-Accurate SARIF 2.1.0)
Annotate exact `migrationBuilder.*` C# lines directly on Pull Request diffs:
```yaml
- name: Run MigrationDoctor (SARIF)
  run: migration-doctor check . --since-ref origin/main --format sarif > migration-doctor.sarif
  continue-on-error: true

- name: Upload SARIF to GitHub Security
  uses: github/codeql-action/upload-sarif@v3
  with:
    sarif_file: migration-doctor.sarif
```

---

## Built-in Zero-Downtime Rules

| Code | Name | Severity | Description |
| --- | --- | --- | --- |
| `MD001` | Destructive Column Drop | Error | Flags `DropColumn`, which crashes running pods querying that column during rolling deploys. |
| `MD002` | Destructive Table Drop | Error | Flags `DropTable`, which destroys data and breaks in-flight requests. |
| `MD003` | Non-Nullable Column Without Default | Error | Flags `AddColumn(nullable: false)` with no `defaultValue` / `defaultValueSql`. |
| `MD004` | Unsafe Column or Table Rename | Error | Flags in-place `RenameColumn` / `RenameTable` that breaks zero-downtime rolling deploys. |
| `MD005` | Potentially Locking AlterColumn | Warning | Flags `AlterColumn` operations that may trigger table rewrites or fail on existing NULL rows. |
| `MD006` | Dangerous Raw SQL | Error / Warning | Flags `DROP TABLE/COLUMN`, `TRUNCATE`, or unfiltered `UPDATE`/`DELETE` without `WHERE` in `.Sql(...)`. |
| `MD007` | Foreign Key Without Supporting Index | Warning | Flags `AddForeignKey` / `table.ForeignKey` missing a covering `CreateIndex` on referencing columns. |
| `MD008` | Irreversible Migration | Info | Flags migrations whose `Down()` rollback method is empty or throws `NotSupportedException`. |

---

## Configuration (`.migrationdoctor.json`)

```bash
migration-doctor init .
```

```json
{
  "ignoreRules": ["MD008"],
  "ignorePaths": ["samples"]
}
```

---

## Multi-Language Roadmap

MigrationDoctor's core rule engine evaluates a language-agnostic `MigrationDocument` IR via pluggable `IMigrationParser` adapters:
- [x] **C# — Entity Framework Core** (`EfCoreRoslynParser` via Roslyn AST)
- [ ] **C# — FluentMigrator & Raw SQL** (`FluentMigratorRoslynParser`)
- [ ] **TypeScript — Prisma & Drizzle**
- [ ] **Python — Alembic & Django**
- [ ] **Go — Goose & golang-migrate**

## Contributing

Contributions—especially new zero-downtime rules (`MD009+`) and language adapters (`IMigrationParser`)—are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md).

## Security

See [SECURITY.md](SECURITY.md) for reporting vulnerabilities.

## License

MIT © [wwwxiz](LICENSE)
