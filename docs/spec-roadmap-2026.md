# MigrationDoctor roadmap spec: adoption controls, cross-file context, engine-aware rules

Status: **locked** (2026-12-14). Three phases, shipped in order. Each phase is a minor release.

Shared principles:

- A setting the tool can't apply is an error, never a silent no-op (same rule as today's strict config validation).
- When the tool falls back to less precise behaviour (unknown engine, ambiguous project), it says so in the output.
- Rules stay stateless functions of `(document, context)`. All state lives in the engine.

---

## Phase 1: adoption controls (v2.4.0)

### 1.1 Per-rule severity overrides

**Contract.** New config key `rules`, an object of rule code → level:

```json
{ "rules": { "MD008": "warning", "MD012": "info", "MD006": "off" } }
```

- Levels: `off`, `info`, `warning`, `error` (case-insensitive).
- A finding's severity becomes the configured level. SARIF `level`, the terminal, Markdown and JSON all show the overridden severity.
- `off` behaves exactly like listing the code in `ignoreRules`: the rule does not run, and its findings are not counted as suppressed.
- Exit codes are unchanged in meaning: `error` fails the build; `warning` fails it under `--strict` (warnings as errors); `info` never fails it.

**Edge cases.**

- Unknown rule code, unknown level or non-string level → config error (exit 2), with the known codes or levels listed.
- A code both in `ignoreRules` and in `rules` with a level other than `off` → config error ("MD008 is in ignoreRules and also set to warning in rules; keep one").
- Overrides apply after suppressions: a suppressed finding stays hidden regardless of its level.

**Acceptance.**

- `"MD008": "warning"` turns an MD008 error into a warning; the run exits 0 without `--strict` and 1 with it.
- `"MD001": "info"` makes a drop-column finding info; exit 0 even with `--strict`.
- `"MD006": "off"` gives the same report as `"ignoreRules": ["MD006"]`.
- Each config error above exits 2 with a message naming the key and value.

### 1.2 Suppression expiry: `until=YYYY-MM-DD`

**Contract.** An inline suppression may carry an expiry after its rule codes:

```sql
-- migration-doctor-ignore: MD001 until=2027-03-01 -- column unused since v5, dropped after the March release
```

- The suppression applies while today's date (UTC) is **before** the `until` date. On and after that date it no longer hides the finding.
- An expired suppression emits the original finding, unchanged in severity, with this note appended to the message: `The inline suppression for MD001 expired on 2027-03-01.`
- `until=` may be combined with any reason and with `*`. It applies to every code in that comment.
- Works for line-level and file-level (header) suppressions, in every comment style.

**Edge cases.**

- An invalid date (`until=2027-02-30`, `until=soon`) never suppresses: the finding is emitted with the note `The inline suppression for MD001 has an invalid until date "2027-02-30"; use YYYY-MM-DD.`
- `until=` alone doesn't count as a reason under `requireSuppressionReason`. If both problems apply, both notes are added.
- Expired suppressions are not counted in "Suppressed".
- Builds become time-dependent by design: a run can start failing on the expiry date with no code change. This is documented in the README.

**Acceptance.**

- With today < `until`: the finding is hidden and counted as suppressed.
- With today ≥ `until`: the finding is shown with the expiry note, and "Suppressed" does not count it.
- The invalid-date case shows the finding with the invalid-date note.
- Tests use an injected clock (no dependence on the real date).

### 1.3 Per-project database auto-detection (`database: auto`)

**Contract.** When `database` is `auto` (the default) and `--database` isn't given, each migration file gets an engine from the nearest project that names one:

1. **Walking up from the file's folder to the scan root**, the first folder with any signal decides:
   - EF Core `*ModelSnapshot.cs`: the provider's `NpgsqlModelBuilderExtensions` / `SqlServerModelBuilderExtensions` / `MySqlModelBuilderExtensions` call. Annotation strings (`"SqlServer:Clustered"`) are **not** used: models shared across providers carry all of them (seen in Bitwarden).
   - `*.csproj`: `Npgsql.EntityFrameworkCore.PostgreSQL`, `Microsoft.EntityFrameworkCore.SqlServer`, `Pomelo.EntityFrameworkCore.MySql` / `MySql.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Sqlite`, the matching `FluentMigrator.Runner.*` packages, and wrappers ending in them (`Aspire.Npgsql.EntityFrameworkCore.PostgreSQL`).
   - `schema.prisma`: `provider = "postgresql" | "mysql" | "sqlserver" | "sqlite"`.
   - `package.json` (`dependencies` only, not dev): `pg`, `postgres`, `mysql`, `mysql2`, `mssql`, `tedious`, `sqlite3`, `better-sqlite3`.
   - `go.mod`: `lib/pq`, `jackc/pgx`, `go-sql-driver/mysql`, `go-mssqldb`, `go-sqlite3`, `modernc.org/sqlite`; `// indirect` requirements are ignored.
   - `alembic.ini`: the `sqlalchemy.url` scheme.
   - Django: `ENGINE` in `settings.py` or `settings/*.py` beside `manage.py`.
   - `requirements.txt` / `pyproject.toml`: `psycopg`, `psycopg2`, `asyncpg`, `mysqlclient`, `pymysql`, `mssql-django`.
2. If that folder names **more than one** engine, the file is **generic** (`auto`), with the reason recorded.
3. No signal anywhere → generic.

An explicit `database` in config or `--database` overrides detection for every file.

**Output.** The detected engine and where it came from are always reported:

- Terminal and Markdown: `Database: PostgreSQL (detected: Npgsql.EntityFrameworkCore.PostgreSQL in src/Data/Data.csproj)`. Several projects → one line per engine with its file count. Nothing found → `Database: not detected (engine-neutral advice; set "database" in .migrationdoctor.json)`. Ambiguous → `generic (several engines in src/Api: PostgreSQL, SQLite)`.
- JSON: `databaseDetections: [{ engine, source, files }]`.

**Edge cases.**

- A monorepo with a PostgreSQL service and a SQL Server service: each service's files get their own engine.
- Detection reads only small text files (project files, settings, `go.mod`); results are cached per folder.
- Detection never fails a run: unreadable files are skipped.

**Acceptance.**

- Fixtures for every source above detect the right engine.
- A folder with two engines → generic, with the reason in the output.
- Two sibling projects with different engines → two detections in one report.
- An explicit `database` beats detection, and the output says `(from config)` or `(from --database)`.
- MD009 behaves per file according to its detected engine (skipped on MySQL/SQLite).

---

## Phase 2: cross-file context (v2.5.0)

### 2.1 `AnalysisContext`

**Contract.**

- `MigrationRuleEngine` builds one `AnalysisContext` before rules run. It orders documents per framework, using each framework's own ordering key.
- `IMigrationRule.Evaluate(MigrationDocument doc, AnalysisContext ctx)` replaces `Evaluate(doc)`, and `NewTables.In(doc)` becomes `ctx.IsNewTable(doc, table)`.
- A table counts as new for a document when it is created:
  - earlier in the same file (today's behaviour); or
  - in an earlier migration of the same framework and project, **only when `--since` is given** and that migration's file was **added** in the diff (`git diff --diff-filter=A`). A modified file belongs to a deployed migration, so its tables are not new.
- Without `--since`, behaviour is identical to today: same-file only.

**Edge cases.**

- A table created in an added migration but dropped and recreated in a modified one → not new.
- A rename of a new table carries its "new" status to the new name.
- Different frameworks or projects never share state.

**Acceptance.**

- In a PR that adds two migrations, `CreateTable(invoices)` then `CreateIndex(invoices)`: no MD009/MD011/MD003 on the second.
- The same pair where the first file was only modified: the findings stay.
- A full scan (no `--since`) matches the v2.4 benchmark counts on the six benchmark repos.

### 2.2 Migration ID checks (new rule, MD013)

**Contract.**

- **Alembic and Django: multiple heads.** Two migrations in the same chain (Alembic) or the same app (Django) have the same parent → error. "Run `alembic merge` / `makemigrations --merge`."
- **EF Core, FluentMigrator, Knex, TypeORM, Goose, golang-migrate, Prisma:**
  - Duplicate version/ID within a project → error.
  - Out of order (only with `--since`): an added migration whose version sorts before the newest migration already on the base ref → warning. "It will run after newer migrations on databases that already have them."

**Edge cases.**

- Goose `allow-missing` users can turn MD013 off or down via `rules`.
- Timestamps compare numerically, not as strings of different lengths.

**Acceptance.** One fixture per framework for each check, plus no MD013 findings on the six benchmark repos' current heads.

**Implementation notes (v2.5.0).**
- A set is one framework family's migrations in one folder (Prisma: the `migrations` folder). Goose SQL and Go migrations share a family.
- Django's own app label is the app folder name when dependencies use it, otherwise the label whose names most often match the folder's migrations.
- Squashed migrations (`replaces`) stand in for the ones they replace. Alembic `branch_labels` disables the head check for that folder.
- Under `--since-ref`, siblings of changed migrations are parsed as context (`InScope = false`) and never reported on.


---

## Phase 3: engine-aware rules (v2.6.0)

### 3.1 Default expressions in the model

**Contract.**

- `MigrationOperation` gains `string? DefaultExpression` and a computed `DefaultKind`: `None | Constant | NonVolatile | Volatile | Unknown`.
- Every parser keeps the expression it already finds:
  - EF `defaultValue` (Constant) vs `defaultValueSql` (classified).
  - FluentMigrator `WithDefaultValue` vs `WithDefault(SystemMethods.*)`.
  - Alembic `server_default`, Knex `defaultTo`, TypeORM `default`, SQL `DEFAULT …`.
  - Django `default=` (Constant, because Django computes it once in Python) vs `db_default` (classified).
- Classification follows PostgreSQL's categories:
  - `Volatile`: `gen_random_uuid()`, `uuid_generate_v4()`, `random()`, `clock_timestamp()`, `nextval()`, `timeofday()`.
  - `NonVolatile`: `now()`, `CURRENT_TIMESTAMP`, `CURRENT_DATE`, `transaction_timestamp()`, `statement_timestamp()`; literals and casts of literals are `Constant`.
  - Any other function → `Unknown` (treated as volatile).

### 3.2 Engine-aware MD003 / MD005, and table-rewrite detection

- **PostgreSQL (11+ assumed):**
  - Adding a column with a `Volatile`/`Unknown` default rewrites the table, whether nullable or not → warning (new finding; missed today).
  - Adding `GENERATED … AS IDENTITY` or `GENERATED ALWAYS AS (…) STORED` also rewrites → warning (`SqlStatementExtractor` currently treats these as a default).
  - `NOT NULL` with a `Constant`/`NonVolatile` default stays unflagged.
- **SQL Server:** adding a `NOT NULL` column with a constant default is metadata-only on Enterprise edition / Azure SQL. The advice states the edition dependency rather than assuming it.
- **MySQL:** `ALGORITHM=INSTANT` / `ALGORITHM=INPLACE, LOCK=NONE` on `ALTER TABLE` lowers MD003/MD005 to info. `ALGORITHM=COPY` or `LOCK=EXCLUSIVE` keeps or raises them.
- **SQL Server `ONLINE = ON`** outside index builds (e.g. `ALTER COLUMN … WITH (ONLINE = ON)`) lowers MD005 to info.
- **MD005 on PostgreSQL:** widening `varchar(n)` → `varchar(m>n)` / `text` is metadata-only → not flagged. Other type changes stay errors.

**Acceptance.**

- One fixture per bullet, per engine. With `auto` and no detection, the output is identical to v2.5.
- The six-repo benchmark: every changed finding is listed in the release notes, and each one checked by hand.

**Implementation notes (v2.6.0).**
- New `MigrationOperation` fields:
  - `DefaultExpression` and `DefaultIsSql`; a literal default is Constant without classification.
  - `IsGenerated`.
  - `OnlineDdl` (`MySqlOnline`, `MySqlOffline`, `SqlServerOnline`).
  - `OldColumnType` and `OldIsNullable`.
- Unknown defaults rewrite only when the expression was actually read. A default the parser couldn't read never adds a finding.
- Django `db_default` counts as SQL only for `Now()`, `RandomUUID()`, `Random()`, `Func` and `RawSQL`. Python values such as `Decimal(0)` or `{}` are constants.
- A change of EF Core collation keeps MD005, even when the type widens.
- Engine hints apply only when the engine is configured or detected, so `auto` with no detection matches v2.5.


---

## Deferred

- **Baseline file** (accept existing findings in a legacy repo). `--since` already gives diff-only adoption in CI; revisit if users ask for full-scan gating.
- **Detecting a column drop shipped in the same PR as the app code change**: out of scope.
