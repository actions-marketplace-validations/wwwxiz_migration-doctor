using System.Reflection;
using MigrationDoctor.Cli;
using MigrationDoctor.Models;
using MigrationDoctor.Reporters;
using MigrationDoctor.Rules;
using MigrationDoctor.Services;
using Spectre.Console;

var options = CliParser.Parse(args);

if (!string.IsNullOrWhiteSpace(options.ErrorMessage))
{
    Console.Error.WriteLine($"Error: {options.ErrorMessage}");
    return 2;
}

if (options.ShowVersion)
{
    var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "2.0.0";
    Console.WriteLine($"MigrationDoctor v{version}");
    return 0;
}

if (options.ShowHelp)
{
    PrintHelp();
    return 0;
}

try
{
    if (options.Command == "init")
    {
        return RunInit(options.TargetPath);
    }

    if (options.Command == "list-frameworks")
    {
        PrintSupportedFrameworks();
        return 0;
    }

    var config = ConfigLoader.Load(options.TargetPath, options.ConfigPath);
    if (options.Database is { } database)
    {
        config = config with { Database = database, DatabaseOrigin = "--database" };
    }

    var discovery = new MigrationDiscovery();
    var (rootDir, documents) = discovery.DiscoverAndParse(options.TargetPath, config, options.SinceGitRef, options.Filter);
    if (config.Database == DatabaseEngine.Auto)
    {
        documents = new DatabaseDetector(rootDir).Apply(documents);
    }

    var engine = new MigrationRuleEngine();
    var report = engine.Analyze(rootDir, documents, config) with { SinceGitRef = options.SinceGitRef };

    switch (options.Format)
    {
        case OutputFormat.Json:
            Console.WriteLine(JsonReporter.Format(report));
            break;
        case OutputFormat.Sarif:
            Console.WriteLine(SarifReporter.Format(report));
            break;
        case OutputFormat.Markdown:
            Console.WriteLine(MarkdownReporter.Format(report));
            break;
        default:
            TerminalReporter.Render(report);
            break;
    }

    return ExitCodePolicy.For(report, options.Strict);
}
catch (ConfigException ex)
{
    Console.Error.WriteLine($"Config error: {ex.Message}");
    return 2;
}
catch (FileNotFoundException ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 2;
}
catch (DirectoryNotFoundException ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Unexpected error: {ex.Message}");
    return 2;
}

static int RunInit(string targetPath)
{
    var created = ConfigLoader.WriteStarterConfig(targetPath, out var filePath);
    if (created)
    {
        AnsiConsole.MarkupLine($"[green]Created starter config:[/] {Markup.Escape(filePath)}");
    }
    else
    {
        AnsiConsole.MarkupLine($"[yellow]Config already exists:[/] {Markup.Escape(filePath)}");
    }

    return 0;
}

static void PrintSupportedFrameworks()
{
    var table = new Table()
        .Border(TableBorder.Rounded)
        .Title("[bold cyan]Supported Languages & ORM Migration Frameworks[/]")
        .AddColumn("[bold]Language[/]")
        .AddColumn("[bold]Frameworks[/]")
        .AddColumn("[bold]Extensions[/]")
        .AddColumn("[bold]Inline Suppression[/]");

    table.AddRow("C#", "Entity Framework Core, FluentMigrator", ".cs", "// migration-doctor-ignore: MD001");
    table.AddRow("SQL (.NET / Go / TS)", "DbUp, Grate, Raw SQL", ".sql", "-- migration-doctor-ignore: MD001");
    table.AddRow("TypeScript / JS", "Prisma, Drizzle, TypeORM, Knex", ".sql, .ts, .js", "// or -- migration-doctor-ignore: MD001");
    table.AddRow("Python", "Alembic (SQLAlchemy), Django Migrations", ".py", "# migration-doctor-ignore: MD001");
    table.AddRow("Go", "Goose (.sql & .go), golang-migrate (*.up.sql)", ".sql, .go", "-- or // migration-doctor-ignore: MD001");

    AnsiConsole.Write(table);
}

static void PrintHelp()
{
    Console.WriteLine("""
        MigrationDoctor — Multi-Language Zero-Database ORM Migration Safety Linter

        USAGE:
          migration-doctor [command] [path] [options]

        COMMANDS:
          check [path]          Audit ORM migrations for zero-downtime deployment hazards (default)
          list-frameworks       Display all supported languages and ORM migration frameworks
          init [path]           Create a starter .migrationdoctor.json configuration file

        OPTIONS:
          -f, --format <fmt>    Output format: terminal | markdown | json | sarif (default: terminal)
          --since-ref <ref>     Only audit migration files added/changed since git ref (e.g. origin/main)
          --filter <name>       Filter by language or framework (e.g. "C#", "EF Core", "Prisma", "Alembic", "Goose")
          -c, --config <path>   Path to a .migrationdoctor.json configuration file
          --database <engine>   Target database for engine-specific advice: postgresql | sqlserver | mysql | sqlite
                                (default: detected per project from its project files)
          --strict              Exit with code 1 on warnings as well as errors
          -h, --help            Show help information
          -v, --version         Show version number

        INLINE SUPPRESSION:
          Add `// migration-doctor-ignore: MD001 -- reason` (or `--` in SQL, `#` in Python) above an intentional
          Phase 2 change. Set "requireSuppressionReason": true in .migrationdoctor.json to make the reason mandatory.

        EXAMPLES:
          migration-doctor check .
          migration-doctor check . --since-ref origin/main --strict
          migration-doctor check . --filter "EF Core"
          migration-doctor check . --format sarif > migration-doctor.sarif
          migration-doctor list-frameworks
        """);
}
