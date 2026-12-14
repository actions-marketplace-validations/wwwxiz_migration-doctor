# Changelog

All notable changes to **MigrationDoctor** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [2.6.0] - 2026-12-14

### Added
- Default-expression model: every parser now keeps the column default it finds (`DefaultExpression`) and how the database evaluates it (`DefaultKind`: Constant, NonVolatile, Volatile, Unknown, following PostgreSQL's volatility categories). Literal defaults (EF `defaultValue`, FluentMigrator `WithDefaultValue`, Django `default=`, Knex `defaultTo(0)`) are constants; SQL defaults (EF `defaultValueSql`, `WithDefault(SystemMethods.*)`, Alembic `server_default=sa.text(...)`/`sa.func.*`, Django `db_default=`, `knex.fn.now()`/`knex.raw(...)`, TypeORM `default`, SQL `DEFAULT ...`) are classified.
- Identity, serial and stored generated columns are recognised in SQL, EF Core (Npgsql/SQL Server identity annotations, stored `computedColumnSql`), FluentMigrator `.Identity()`, Alembic `sa.Identity()`/`sa.Computed()`, Django `AutoField`/stored `GeneratedField` and TypeORM `isGenerated`.
- **MD003 on PostgreSQL:** adding a column with a volatile or unknown default, or an identity/serial/stored generated column, is a warning: it rewrites the table under an ACCESS EXCLUSIVE lock.
- **MD003 on SQL Server:** a `NOT NULL` column with a constant default is reported as info stating it is online only on Enterprise edition / Azure SQL; a per-row default such as `NEWID()` is a warning.
- **MD003 / MD005 on MySQL:** `ALGORITHM=INSTANT` or `ALGORITHM=INPLACE, LOCK=NONE` lowers them to info; `ALGORITHM=COPY` or `LOCK=SHARED|EXCLUSIVE` raises MD005 to error.
- **MD005 on SQL Server:** `ALTER COLUMN ... WITH (ONLINE = ON)` lowers it to info.
- **MD005 on PostgreSQL:** widening `varchar(n)` to a longer `varchar` or `text` is not flagged when the old type is known (EF Core `oldType`, Alembic `existing_type`) and the collation and nullability don't tighten.

### Fixed
- TypeScript/JavaScript (and Go) migrations: an apostrophe or brace inside a `//` or `/* */` comment could hide the end of `up()`, so operations in `down()` were reported as if they ran on upgrade. Found on Directus, where 19 such findings came from `down()`.
- MD013 no longer reports "duplicate version" for EF Core, Knex, TypeORM or Prisma, which record each migration by its full name, so two files sharing a timestamp prefix (Directus `20211103A-…` / `20211103B-…`) don't conflict. The check stays for golang-migrate, Goose, FluentMigrator and Drizzle.
- Dated version prefixes such as `2022-03-14-12-33-name` are read as one version (202203141233) instead of the year alone.
- MD013's duplicate-version check parsed every sibling's version for every migration (O(n²)), adding about 0.4 s to a 576-file scan; versions are now parsed once per set.

### Changed
- MD003's display name is now "Non-Nullable or Table-Rewriting Column Addition" (was "Non-Nullable Column Without Default"), and its SARIF short description changed to match. The rule code `MD003` is unchanged, so suppressions, `rules` settings and SARIF `ruleId` matching keep working; only tools that match on the rule's name or description text are affected.
- With `database: auto` and no detected engine, findings are identical to 2.5.0. On the six-project benchmark the only changes are 4 Bitwarden PostgreSQL findings (1 added, 3 removed), listed in `docs/benchmark-diff-v2.6.0.md`.

## [2.5.0] - 2026-12-14

### Added
- Cross-file context (`AnalysisContext`): under `--since-ref`, a table created by a migration the diff adds counts as new for later migrations in the same folder, so MD003, MD005, MD009 and MD011 no longer flag it. Modified and renamed migrations (`git diff -M`, forced on) are treated as deployed. Without `--since-ref`, behaviour is unchanged.
- Under `--since-ref`, the other migrations in each changed migration's folder are read as context; findings are still reported only for changed files.
- **MD013 Migration Ordering Conflict**: several heads in an Alembic or Django migration graph (merge revisions, multi-line dependency tuples, other apps' dependencies, squashed `replaces` and Alembic `branch_labels` are handled), duplicate versions in EF Core, FluentMigrator (`[Migration(n)]`), Knex, TypeORM, Goose (SQL and Go share one namespace), golang-migrate, Prisma and Drizzle, and, under `--since-ref`, an added migration older than ones already on the base branch.

### Fixed
- Alembic merge revisions and other files that don't mention "alembic" in lowercase (e.g. only "used by Alembic.") are now recognised; Superset's history has 96 of them.

## [2.4.0] - 2026-12-14

### Added
- `rules` config setting: a level per rule (`off`, `info`, `warning`, `error`). `off` is the same as `ignoreRules`; findings lowered to `warning` still fail under `--strict`. Unknown codes or levels, and a rule both ignored and given a level, are config errors.
- Suppression expiry: `migration-doctor-ignore: MD001 until=2027-03-01 -- reason`. From that date the finding is reported again, with a note saying the suppression expired; an invalid date never suppresses. This makes builds time-dependent by design: a run can start failing on the expiry date with no code change.
- Per-project database auto-detection for `database: auto` (the default), from EF Core model snapshots and provider packages, `schema.prisma`, `package.json`, `go.mod`, `alembic.ini`, Django settings, `requirements.txt` and `pyproject.toml`. Each group of files is reported with its engine and where it came from (terminal, Markdown and JSON `databaseDetections`); a folder naming several engines stays engine-neutral.
- `docs/spec-roadmap-2026.md`: the locked three-phase roadmap spec.

### Fixed
- A file-level `migration-doctor-ignore` for MD008 now counts towards "Suppressed" and follows `requireSuppressionReason`, like every other rule.

## [2.3.1] - 2026-12-14

### Added
- SARIF output is now tested against the official OASIS SARIF 2.1.0 JSON schema, for an empty report and for real findings of every severity.
- README capability matrix: which rules each framework's parser detects, checked with a probe migration per rule and framework, with the known gaps listed.
- TypeORM `queryRunner.createIndex` and Knex `table.index()` on existing tables are now checked by MD009 (neither has a concurrent option).
- Knex `table.unique()` (MD011), `table.dropPrimary()` / `table.dropUnique()` (MD010), and migrations that only use `knex.raw(...)` are now read.
- Django `AddConstraint` with a `UniqueConstraint` (MD011) and `RemoveConstraint` (MD010, kind inferred from the name) are now read.

### Fixed
- Alembic `op.alter_column(..., new_column_name=...)` is reported as a rename (MD004), and as MD005 only when it also changes the type, nullability or default.

## [2.3.0] - 2026-12-14

### Added
- **`database` setting** (`.migrationdoctor.json`, `--database`, and the Action's `database` input): `postgresql`, `sqlserver`, `mysql` or `sqlite`. MD009 is skipped on MySQL and SQLite, and its message and fix are specific to PostgreSQL or SQL Server. Reports show the configured database.
- **`requireSuppressionReason` setting**: inline suppressions must say why (`migration-doctor-ignore: MD001 -- reason`). A finding with a reasonless suppression stays in the report, with a note.
- Reports show how many findings inline suppressions are hiding (`suppressedCount` in JSON).

### Changed
- `.migrationdoctor.json` is now validated: unknown settings (with a "did you mean" hint), unknown rule codes, wrong value types and invalid JSON stop the run with exit code 2 and name the file and the problem. Previously they were silently ignored.
- Inline suppression parsing reads rule codes, then treats the first other word as the start of the reason, so `migration-doctor-ignore: MD001 because ...` no longer reads `because` as a rule code.

## [2.2.0] - 2026-12-14

### Added
- **MD009 now checks EF Core and FluentMigrator `CreateIndex`** on existing tables. An index is treated as non-blocking when built with `.Annotation("Npgsql:CreatedConcurrently", true)` or `.Annotation("SqlServer:Online", true)` (EF Core), or `.WithOptions().Online()` / `.AsConcurrently()` (FluentMigrator). EF Core SQLite and MySQL migrations are skipped: SQLite has no online index build, and MySQL/InnoDB builds secondary indexes online by default.
- **MD012 now checks Django `RunPython`** steps in the same atomic migration as schema changes (`AddField`, `RemoveField`, renames and so on). Migrations with `atomic = False` are skipped, and an `AlterField` alone doesn't trigger it, since it may not change the database.

### Changed
- The safe EF Core sample now builds its index online, showing the safe form of the index rule.

## [2.1.1] - 2026-12-14

### Fixed
- **GitHub Action on Windows runners**: extract the prebuilt binary with PowerShell's `Expand-Archive` (Git Bash on GitHub's Windows runners has no `unzip`), which made v2.1.0 fail on Windows. Extraction or binary start-up failures now fall back to building from source unless `prebuilt: 'true'` is set.

## [2.1.0] - 2026-12-14

### Added
- **Prebuilt standalone binaries** (self-contained, no .NET required) attached to every GitHub Release for `linux-x64`, `linux-arm64`, `linux-musl-x64` (Alpine), `osx-x64`, `osx-arm64` and `win-x64`, with a `SHA256SUMS` file.
- **The GitHub Action now downloads the prebuilt binary** for its version and the runner, verifies its checksum, and runs it. It no longer installs the .NET SDK and compiles on every run, and falls back to building from source when no binary is available. New `prebuilt` input: `auto` (default), `true` (require the binary), `false` (always build from source).
- CI runs the Action end to end on Linux, macOS and Windows; the release workflow smoke-tests the binaries and verifies the published Action on all three operating systems.

### Changed
- Action inputs are passed to the shell through environment variables instead of being interpolated into the script.

## [2.0.3] - 2026-12-14

False-positive fixes found by running MigrationDoctor against the migration histories of Saleor (Django), Apache Superset (Alembic), Documenso (Prisma), Bitwarden (EF Core + DbUp SQL), Mattermost (golang-migrate) and dotnet/eShop (EF Core). Across those repos, errors dropped from 806 to 672 and warnings from 2,074 to 1,044.

### Fixed
- **MD010 no longer flags dropping foreign-key, CHECK or DEFAULT constraints**, which only relax the schema (ORMs routinely drop and re-create FKs). The constraint kind comes from Alembic's `type_=` or from common naming conventions (`*_fkey`, `FK_*`, `*_pkey`, `PK_*`, `*_key`, `UQ_*`, `DF_*`, `CK_*`). Primary key, unique and unrecognised constraints are still flagged.
- **Django `AlterField` is reported as Info (MD005)** with a pointer to `manage.py sqlmigrate`: it restates the whole field, so a `choices`/`help_text` change (no SQL) looks identical to a type change.
- **MD003 and MD005 skip tables created in the same migration**, which are still empty.
- **Django `ManyToManyField` is no longer treated as a column** (it creates a join table), removing false MD003 errors.
- **Alembic table names are read correctly** when the first argument is `op.f("...")` or `None`, and inside `with op.batch_alter_table("t") as batch_op:` blocks. `op.` no longer matches inside `batch_op.`.
- **`ADD COLUMN IF NOT EXISTS` and `ALTER TABLE IF EXISTS`** no longer produce a column named `IF`.
- **Multi-clause `ALTER TABLE` findings point at each clause's own line**, and repeated `ALTER COLUMN` clauses on one column are reported once.
- Identical findings are reported only once.

## [2.0.2] - 2026-12-14

### Fixed
- **Empty scans are no longer reported as safe.** When no migration files are found, the report now says "No Migrations Found / nothing was checked" instead of "Zero-Downtime Safe … Safe to deploy!", and `--strict` exits with code 1 so a wrong `path` or `filter` can't produce a green CI check. With `--since-ref`, an empty scan is reported as "No Migration Changes" and still passes.
- **Multi-clause `ALTER TABLE` statements are fully analyzed.** Statements such as Prisma's `ALTER TABLE "User" DROP COLUMN "name", ADD COLUMN "role" TEXT NOT NULL;` previously only had their first action checked; each comma-separated action is now analyzed (commas inside parentheses and quotes are respected).
- **Schema dumps, seed data and fixtures are no longer linted as migrations.** `.sql` files such as `schema.sql`, `structure.sql`, `*.schema.sql`, `schema_*/dump_*/seed_*` files and files under `seeds/`, `fixtures/`, `testdata/`, `dumps/`, `backups/` or `docker-entrypoint-initdb.d/` are skipped (Goose and `*.up.sql` files are always checked).

## [2.0.1] - 2026-12-14

### Fixed
- Resilient directory & file scanning (`IgnoreInaccessible = true`, skipping OS reparse points/junctions and locked files) so restricted system/container folders never crash `migration-doctor check` with `UnauthorizedAccessException`.

## [2.0.0] - 2026-12-12

### Added
- **Full C# / .NET Migration Coverage**:
  - `FluentMigratorRoslynParser` (Roslyn AST parser for `Migration`, `AutoReversingMigration`, and `ForwardOnlyMigration` fluent DDL/DML chains).
  - Enhanced `EfCoreRoslynParser` with `AddUniqueConstraint`, `DropPrimaryKey`, `DropUniqueConstraint`, `CreateIndex(unique: true)`, and `InsertData`/`UpdateData`/`DeleteData`.
- **Multi-Language ORM & SQL Adapters**:
  - `SqlMigrationParser` & `SqlStatementExtractor` covering **Prisma**, **Drizzle**, **Goose SQL** (`-- +goose Up`/`Down`), **golang-migrate** (`*.up.sql`/`*.down.sql`), and **DbUp / Raw SQL**.
  - `TypeScriptMigrationParser` covering **TypeORM** (`QueryRunner` & `.query(...)`) and **Knex** (`knex.schema` & `knex.raw(...)`).
  - `PythonMigrationParser` covering **Alembic** (`op.*`) and **Django Migrations** (`migrations.*`).
  - `GoMigrationParser` covering **Goose Go** code migrations (`goose.AddMigration*` & `tx.Exec*`).
- **4 New Senior DBA Zero-Downtime Rules (`MD009`–`MD012`)**:
  - `MD009`: Non-Concurrent Index Creation on existing tables (`CONCURRENTLY` / `ONLINE = ON`).
  - `MD010`: Destructive Primary Key / Unique Constraint Drop.
  - `MD011`: Unvalidated Unique Constraint / Unique Index on existing tables.
  - `MD012`: Mixed Schema DDL and Data Backfill DML in a single transactional migration.
- **CLI & GitHub Action Enhancements**:
  - `migration-doctor list-frameworks` command and `--filter <language-or-framework>` flag (plus `filter` input in `action.yml`).
  - Multi-language sample migrations under `samples/multi-language/`.

## [1.0.0] - 2026-12-12

### Added
- Initial release of `MigrationDoctor` (`Wwwxiz.MigrationDoctor` .NET 10 Global Tool & `wwwxiz/migration-doctor@v1` GitHub Action).
- Language-agnostic normalized migration AST (`IMigrationParser` -> `MigrationDocument` -> `IMigrationRule`).
- `EfCoreRoslynParser` powered by Roslyn (`Microsoft.CodeAnalysis.CSharp`) with exact 1-based line numbers, nested `CreateTable` foreign key extraction, `Down()` analysis, and inline `// migration-doctor-ignore: MD001` suppressions.
- 8 built-in zero-downtime rules (`MD001`–`MD008`) with Expand-Contract guidance.
- `--since-ref <git-ref>` mode to audit only newly added/changed migrations in Pull Requests.
- Terminal (`Spectre.Console`), Markdown, JSON, and line-accurate OASIS SARIF 2.1.0 reporters.
- `.migrationdoctor.json` configuration and `migration-doctor init`.
