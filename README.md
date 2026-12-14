# 🛡️ MigrationDoctor

[![CI](https://github.com/wwwxiz/migration-doctor/actions/workflows/ci.yml/badge.svg)](https://github.com/wwwxiz/migration-doctor/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Wwwxiz.MigrationDoctor.svg)](https://www.nuget.org/packages/Wwwxiz.MigrationDoctor)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Wwwxiz.MigrationDoctor.svg)](https://www.nuget.org/packages/Wwwxiz.MigrationDoctor)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)

**MigrationDoctor** is a fast, **zero-database, multi-language** ORM migration safety & zero-downtime linter (**.NET Global Tool** + **GitHub Action**). Built C#-first with **Roslyn AST parsing** and a unified language-agnostic rule engine, it catches production-downtime hazards across **C#, SQL, TypeScript/JS, Python, and Go** migrations in milliseconds—with no live database connection required.

![MigrationDoctor Terminal Demo](docs/demo.svg)

> **Try it right now** on the included samples:
> ```bash
> migration-doctor check ./samples/unsafe-migrations
> migration-doctor check ./samples/multi-language
> migration-doctor check ./samples/safe-migrations --strict
> migration-doctor list-frameworks
> ```

---

## Supported Languages & ORM Frameworks

| Ecosystem | Supported Migration Frameworks | File Types | Inline Suppression |
| --- | --- | --- | --- |
| **C# / .NET** | **Entity Framework Core**, **FluentMigrator**, **DbUp / Grate** | `.cs`, `.sql` | `// migration-doctor-ignore: MD001` |
| **TypeScript / JS** | **Prisma**, **Drizzle**, **TypeORM**, **Knex** | `.sql`, `.ts`, `.js` | `//` or `-- migration-doctor-ignore: MD001` |
| **Python** | **Alembic** (SQLAlchemy), **Django Migrations** | `.py` | `# migration-doctor-ignore: MD001` |
| **Go** | **Goose** (`.sql` & `.go`), **golang-migrate** (`*.up.sql`) | `.sql`, `.go` | `--` or `// migration-doctor-ignore: MD001` |
| **Raw SQL** | PostgreSQL, SQL Server, MySQL / MariaDB DDL scripts | `.sql` | `-- migration-doctor-ignore: MD001` |

---

## Why MigrationDoctor?

Database migrations compile cleanly and pass unit tests—then take down production during rolling deployments:
- **`DropColumn` / `RenameColumn`** crashes live app pods still running the previous container version (`SELECT OldColumn ...`).
- **`AddColumn(nullable: false)` without a default** fails immediately on non-empty production tables or acquires an exclusive table-rewrite lock.
- **Non-concurrent index builds** (`CREATE INDEX` without `CONCURRENTLY` / `ONLINE = ON`) block live writes on large tables.
- **Mixed DDL + data backfills** hold exclusive schema locks across long `UPDATE` transactions.

MigrationDoctor parses your migration code statically in ~50ms, pinpoints the **exact `File:Line`**, and gives your team the exact **Expand-Contract** zero-downtime fix.

These failures cause real outages. Public write-ups from [GitLab](https://gitlab.com/gitlab-com/gl-infra/production/-/work_items/300) and [FireHydrant](https://firehydrant.com/blog/20210204-incident-retrospective/) describe about 90 minutes of degraded service each from index migrations. [Another postmortem](https://gist.github.com/dwbutler/1034446c1aba231ca8d8639d3be78c6b) records 25 minutes of downtime from one `ALTER TABLE` waiting for its lock.

---

## Proof: Tested on Real Projects

MigrationDoctor v2.6.0 was run over the full public migration histories of six open-source projects: **2,873 migration files** across Django, Alembic, Prisma, EF Core, SQL and golang-migrate. It needed no database, and each project took under 2.5 seconds on a laptop. The database engine was auto-detected for each project. Superset was left on engine-neutral advice, because it supports several engines.

![Findings per project on six open-source migration histories](docs/proof-benchmark.svg)

| Project | Framework | Migration files | Errors | Warnings |
| --- | --- | ---: | ---: | ---: |
| [Saleor](https://github.com/saleor/saleor) | Django | 1,445 | 426 | 248 |
| [Bitwarden server](https://github.com/bitwarden/server) | EF Core + SQL | 576 | 79 | 366 |
| [Apache Superset](https://github.com/apache/superset) | Alembic | 424 | 69 | 186 |
| [Mattermost](https://github.com/mattermost/mattermost) | golang-migrate | 244 | 24 | 55 |
| [Documenso](https://github.com/documenso/documenso) | Prisma | 173 | 65 | 277 |
| [eShop](https://github.com/dotnet/eShop) | EF Core | 11 | 12 | 12 |

Here are four of those findings, with the real source line from each project:

![Real findings from Documenso, Bitwarden and Mattermost migration histories](docs/proof-real-findings.svg)

These totals cover years of history, and most findings were safe when they shipped, because the table was new or small or the team handled the rollout by hand. A finding means the pattern needs a deliberate plan, not that a project shipped a bug. With `since-ref`, your team sees only the findings in its next pull request. Where a finding is intentional, as the Mattermost comment above shows, approve it inline with `migration-doctor-ignore: MD003`.

Running the tool on these histories also exposed its own false positives, which were then fixed. From v2.0.2 to v2.6.0, errors fell from 806 to 675 and warnings from 2,074 to 1,144. The same six projects at the same commits were used throughout. Later versions changed the numbers in three places:
- **Superset:** it now counts 424 files instead of 328, because v2.5.0 recognises its 96 Alembic merge revisions. They are empty, so they add no findings but let MD013 follow the revision graph.
- **v2.3.1 coverage fixes:** Django `AddConstraint(UniqueConstraint)` is now read, adding 10 MD011 warnings in Saleor. Alembic `alter_column(new_column_name=…)` is now a rename, turning 3 Superset MD005 warnings into MD004 errors.
- **Bitwarden:** in v2.6.0, PostgreSQL-aware checks add one finding (an identity column that rewrites a table) and drop three (`varchar` widenings that are metadata-only). [docs/benchmark-diff-v2.6.0.md](docs/benchmark-diff-v2.6.0.md) lists all four.

---

## Quick Start

### In CI: GitHub Action (no .NET needed)
The Action downloads a prebuilt, checksum-verified binary for the runner (Linux x64/arm64, Alpine, macOS, Windows), so Python, Node and Go projects don't need the .NET SDK. See [GitHub Action Usage](#github-action-usage).

### Locally: standalone binary (no .NET needed)
Download `migration-doctor-<os>-<arch>` from the [latest release](https://github.com/wwwxiz/migration-doctor/releases/latest) and put it on your `PATH`:
```bash
# Linux x64 (also: linux-arm64, linux-musl-x64, osx-arm64, osx-x64; Windows: migration-doctor-win-x64.zip)
curl -fsSL https://github.com/wwwxiz/migration-doctor/releases/latest/download/migration-doctor-linux-x64.tar.gz | tar -xz
./migration-doctor check .
```

### Or as a .NET Global Tool
```bash
dotnet tool install -g Wwwxiz.MigrationDoctor
```

### Audit Migrations (`check`)
```bash
# Audit all migrations across any supported language in the repository
migration-doctor check .

# Only audit NEW or modified migrations in a Pull Request (ideal for existing repos!)
migration-doctor check . --since-ref origin/main --strict

# Filter to a specific language or ORM framework
migration-doctor check . --filter "EF Core"
migration-doctor check . --filter "Prisma"

# Output Markdown, JSON, or line-accurate SARIF 2.1.0 (for GitHub Code Scanning)
migration-doctor check . --format markdown
migration-doctor check . --format json
migration-doctor check . --format sarif > migration-doctor.sarif
```

**What `--since-ref` sees.** Findings are reported only for migrations the pull request adds or changes. The other migrations in the same folder are still read, so cross-file checks work:
- A table created by a migration the pull request **adds** counts as new for its later migrations. Indexing it, adding a unique constraint or a `NOT NULL` column is then not flagged.
- A migration that was only modified or renamed is already deployed, so its tables are not new.
- MD013 sees the existing migration graph and versions.

Each framework's migrations folder is checked on its own, so services in a monorepo and Django apps never share state.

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
      - uses: wwwxiz/migration-doctor@v2
        with:
          path: '.'
          since-ref: 'origin/main'
          database: 'postgresql' # optional: postgresql | sqlserver | mysql | sqlite
          strict: 'false'
          write-summary: 'true'
          comment-pr: 'true'
```

The Action runs the prebuilt binary from the matching release (`v2` → the latest `v2.x.y`), verifying it against the release's `SHA256SUMS`. If no binary exists for the runner, it falls back to building from source. Set `prebuilt: 'false'` to always build from source, or `prebuilt: 'true'` to fail instead of falling back.

### GitHub Code Scanning (Line-Accurate SARIF 2.1.0)
Annotate exact migration lines directly on Pull Request diffs:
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

## Built-in Zero-Downtime Rules (`MD001`–`MD013`)

| Code | Name | Severity | Description |
| --- | --- | --- | --- |
| `MD001` | Destructive Column Drop | Error | Flags `DropColumn` / `RemoveField`, which crashes running pods querying that column during rolling deploys. |
| `MD002` | Destructive Table Drop | Error | Flags `DropTable` / `DeleteModel`, which destroys data and breaks in-flight requests. |
| `MD003` | Non-Nullable or Table-Rewriting Column Addition | Error / Warning / Info | Flags adding a `NOT NULL` column with no `defaultValue` / `DEFAULT`. On PostgreSQL, also warns when the new column rewrites the table: a volatile default (`gen_random_uuid()`, `nextval()`, an unknown function), or an identity, serial or stored generated column. On SQL Server, notes that a `NOT NULL` column with a constant default is online only on Enterprise / Azure SQL. |
| `MD004` | Unsafe Column or Table Rename | Error | Flags in-place `RenameColumn` / `RenameTable` / `RenameField` that breaks zero-downtime rolling deploys. |
| `MD005` | Potentially Locking AlterColumn | Warning | Flags `AlterColumn` / `AlterField` operations that may trigger table rewrites or fail on existing NULL rows. On PostgreSQL, widening `varchar(n)` to a longer `varchar` or `text` is not flagged when the old type is known (EF Core `oldType`, Alembic `existing_type`). MySQL `ALGORITHM=INSTANT` / `ALGORITHM=INPLACE, LOCK=NONE` and SQL Server `WITH (ONLINE = ON)` lower it to info; MySQL `ALGORITHM=COPY` / `LOCK=SHARED\|EXCLUSIVE` raises it to error. |
| `MD006` | Dangerous Raw SQL | Error / Warning | Flags `DROP TABLE/COLUMN`, `TRUNCATE`, or unfiltered `UPDATE`/`DELETE` without `WHERE`. |
| `MD007` | Foreign Key Without Supporting Index | Warning | Flags Foreign Keys missing a covering `CreateIndex` on referencing columns. |
| `MD008` | Irreversible Migration | Info | Flags reversible frameworks whose `Down()` / `downgrade()` method is empty or throws. |
| `MD009` | Non-Concurrent Index Creation | Warning | Flags `CREATE INDEX` on existing tables without `CONCURRENTLY` / `ONLINE = ON` / `postgresql_concurrently=True`. |
| `MD010` | Destructive Constraint Drop | Error | Flags dropping Primary Keys or Unique/integrity constraints in-place. |
| `MD011` | Unique Constraint on Existing Table | Warning | Flags adding unvalidated `UNIQUE` constraints/indexes on existing tables without prior deduplication. |
| `MD012` | Mixed Schema DDL & Data Backfill | Warning | Flags combining `ALTER TABLE` schema DDL with data backfill DML (`INSERT`/`UPDATE`/`DELETE`) in one transactional migration. |
| `MD013` | Migration Ordering Conflict | Error / Warning | Flags unmerged Alembic or Django branches (several heads; merge and squashed migrations are understood), and two migrations with the same version in frameworks that record migrations by version number (golang-migrate, Goose, FluentMigrator, Drizzle). With `--since-ref`, also warns when a new migration's version sorts before migrations already on the base branch. |

### Capability Matrix

What each framework's parser detects. Every cell was checked with a probe migration written in that framework's own API, and the rule fires on all of them. "SQL files" covers Prisma, Drizzle, DbUp / Grate, golang-migrate and Goose `.sql` migrations, plus raw SQL embedded in any framework (`migrationBuilder.Sql`, `Execute.Sql`, `queryRunner.query`, `knex.raw`, `op.execute`, `RunSQL`, Goose `Exec`).

| Rule | EF Core | FluentMigrator | TypeORM | Knex | Alembic | Django | Goose (Go) | SQL files |
| --- | :-: | :-: | :-: | :-: | :-: | :-: | :-: | :-: |
| MD001 Drop column | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| MD002 Drop table | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| MD003 `NOT NULL` without default, table-rewriting add | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| MD004 Rename column | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| MD005 Alter column | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ ¹ | ✅ | ✅ |
| MD006 Raw `DELETE` / `TRUNCATE` | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| MD007 FK without index | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| MD008 No rollback | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | n/a ² |
| MD009 Blocking index build | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| MD010 Drop primary key / unique | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ ³ | ✅ | ✅ |
| MD011 Unique on existing table | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| MD012 Backfill with schema change | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| MD013 Ordering conflict | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ ⁴ |

1. Django `AlterField` is reported as info, because whether it changes the database depends on the previous field definition; check it with `manage.py sqlmigrate`.
2. Prisma and Drizzle have no down migrations, so there is nothing to check.
3. Django `RemoveConstraint` doesn't say what kind of constraint it drops, so the kind is inferred from its name (`uq_`, `_pkey`, `ck_` and so on); check constraints are not flagged.
4. Prisma, Drizzle, golang-migrate and Goose `.sql` files; DbUp-style scripts have no version, so they are not checked.

Parsing method: EF Core and FluentMigrator are read with the Roslyn C# compiler, so formatting, named arguments and chained calls don't matter. The other frameworks are read with patterns over the source, so a table or column name held in a variable is reported without the name. Three rules adjust to the configured or detected `database`; with `auto` and nothing detected, they behave the same on every engine:
- **MD009** is skipped on MySQL and SQLite, and gives PostgreSQL- or SQL Server-specific fixes.
- **MD003** reads each column default and classifies it the way PostgreSQL does:
  - **Constant:** a literal, or a value the framework writes out, such as EF `defaultValue` or Django `default=`.
  - **Non-volatile:** evaluated once, such as `now()` or `CURRENT_TIMESTAMP`.
  - **Volatile or unknown:** evaluated per row, such as `gen_random_uuid()`, `nextval()` or `NEWID()`.
- **MD005** recognises PostgreSQL `varchar` widening and the MySQL and SQL Server online hints.

---

## Configuration (`.migrationdoctor.json`)

```bash
migration-doctor init .
```

```json
{
  "ignoreRules": ["MD008"],
  "ignorePaths": ["samples"],
  "rules": { "MD012": "warning", "MD006": "off" },
  "database": "auto",
  "requireSuppressionReason": true
}
```

| Setting | What it does |
| --- | --- |
| `ignoreRules` | Rule codes to turn off for the whole project. |
| `ignorePaths` | Folders or files to skip. |
| `rules` | A level per rule: `off`, `info`, `warning` or `error`. `off` is the same as listing the rule in `ignoreRules`. Under `--strict`, warnings still fail the build; `info` never does. |
| `database` | `auto` (default), `postgresql`, `sqlserver`, `mysql` or `sqlite`. Tunes the rules to how that engine locks: for example, MD009 is skipped on MySQL, which builds indexes online by default, and its fix names the exact EF Core annotation for your engine. With `auto`, each migration folder gets the engine its nearest project names (see below). `--database` on the command line overrides it. |
| `requireSuppressionReason` | When `true`, an inline suppression only counts if it says why: `migration-doctor-ignore: MD001 -- column unused since v2.4`. A finding with a reasonless suppression stays in the report, with a note. |

**Database auto-detection.** Starting from each migration's folder and walking up, the first folder that names a database decides:
- EF Core model snapshot (`NpgsqlModelBuilderExtensions` and the like) or the provider package in a `.csproj`.
- `provider` in `schema.prisma`; `dependencies` in `package.json` (`pg`, `mysql2`, `mssql`, `better-sqlite3`, …).
- Direct requirements in `go.mod` (`lib/pq`, `pgx`, …); `sqlalchemy.url` in `alembic.ini`.
- Django `ENGINE` in the settings beside `manage.py`; main dependencies in `requirements.txt` / `pyproject.toml` (`psycopg`, `mysqlclient`, …).

So in a monorepo, each service gets its own engine. A folder that names several engines stays engine-neutral, and the report says which engine every group of files was checked for and where that came from:

```
Database: PostgreSQL (detected: Npgsql.EntityFrameworkCore.PostgreSQL in src/Data/Data.csproj)
```

JSON output carries the same information as `databaseDetections: [{ "engine", "source", "files" }]`.

**Suppressions that expire.** Add `until=YYYY-MM-DD` after the rule codes to make an approval temporary:

```sql
-- migration-doctor-ignore: MD001 until=2027-03-01 -- column unused since v5, dropped after the March release
```

From that date (UTC) the finding comes back, with the note `The inline suppression for MD001 expired on 2027-03-01.` An invalid date never suppresses. Because of this, a build can start failing on the expiry date with no code change: that is the point.

The file is checked strictly: a misspelled setting, an unknown rule code or a value of the wrong type stops the run with exit code 2 and names the problem, so a typo can't silently turn a check off. Reports also show how many findings inline suppressions are hiding.

---

## Multi-Language Roadmap

- [x] **C# — Entity Framework Core** (`EfCoreRoslynParser` via Roslyn AST)
- [x] **C# — FluentMigrator & DbUp / Raw SQL** (`FluentMigratorRoslynParser` & `SqlMigrationParser`)
- [x] **TypeScript / JS — Prisma, Drizzle, TypeORM, & Knex** (`SqlMigrationParser` & `TypeScriptMigrationParser`)
- [x] **Python — Alembic & Django Migrations** (`PythonMigrationParser`)
- [x] **Go — Goose (`.sql` & `.go`) & golang-migrate** (`SqlMigrationParser` & `GoMigrationParser`)

## Contributing

Contributions—new zero-downtime rules (`MD013+`) and additional ORM adapters—are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md).

## Security

See [SECURITY.md](SECURITY.md) for reporting vulnerabilities.

## License

MIT © [wwwxiz](LICENSE)
