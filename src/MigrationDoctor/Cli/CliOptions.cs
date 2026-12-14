using MigrationDoctor.Models;

namespace MigrationDoctor.Cli;

public enum OutputFormat
{
    Terminal,
    Markdown,
    Json,
    Sarif
}

public sealed record CliOptions(
    string Command,
    string TargetPath,
    OutputFormat Format,
    bool Strict,
    bool ShowHelp,
    bool ShowVersion,
    string? ConfigPath = null,
    string? SinceGitRef = null,
    string? Filter = null,
    string? ErrorMessage = null,
    DatabaseEngine? Database = null);

/// <summary>
/// Lightweight, zero-dependency CLI argument parser for MigrationDoctor.
/// </summary>
public static class CliParser
{
    private static readonly HashSet<string> KnownCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "check",
        "init",
        "list-frameworks"
    };

    public static CliOptions Parse(string[] args)
    {
        var command = "check";
        var targetPath = ".";
        var format = OutputFormat.Terminal;
        var strict = false;
        var showHelp = false;
        var showVersion = false;
        string? configPath = null;
        string? sinceRef = null;
        string? filter = null;
        DatabaseEngine? database = null;
        var positionalCount = 0;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (arg is "-h" or "--help")
            {
                showHelp = true;
                continue;
            }

            if (arg is "-v" or "--version")
            {
                showVersion = true;
                continue;
            }

            if (arg is "--strict")
            {
                strict = true;
                continue;
            }

            if (arg is "-c" or "--config")
            {
                if (i + 1 >= args.Length)
                {
                    return new CliOptions(command, targetPath, format, strict, false, false, configPath, sinceRef, filter,
                        "Missing value for --config. Expected a path to a .migrationdoctor.json file.");
                }

                configPath = args[++i];
                continue;
            }

            if (arg is "--since-ref")
            {
                if (i + 1 >= args.Length)
                {
                    return new CliOptions(command, targetPath, format, strict, false, false, configPath, sinceRef, filter,
                        "Missing value for --since-ref. Expected a git ref such as 'origin/main'.");
                }

                sinceRef = args[++i];
                continue;
            }

            if (arg is "--filter")
            {
                if (i + 1 >= args.Length)
                {
                    return new CliOptions(command, targetPath, format, strict, false, false, configPath, sinceRef, filter,
                        "Missing value for --filter. Expected a language or ORM name (e.g. 'C#', 'Prisma', 'Alembic').");
                }

                filter = args[++i];
                continue;
            }

            if (arg is "--database")
            {
                if (i + 1 >= args.Length || !DatabaseEngineNames.TryParse(args[i + 1], out var parsed))
                {
                    var got = i + 1 < args.Length ? $" (got '{args[i + 1]}')" : "";
                    return new CliOptions(command, targetPath, format, strict, false, false, configPath, sinceRef, filter,
                        $"Invalid --database value{got}. Expected: {DatabaseEngineNames.Expected}.");
                }

                database = parsed;
                i++;
                continue;
            }

            if (arg is "-f" or "--format")
            {
                if (i + 1 >= args.Length)
                {
                    return new CliOptions(command, targetPath, format, strict, false, false, configPath, sinceRef, filter,
                        "Missing value for --format. Expected: terminal, markdown, json, or sarif.");
                }

                var formatRaw = args[++i];
                if (!Enum.TryParse<OutputFormat>(formatRaw, ignoreCase: true, out format))
                {
                    return new CliOptions(command, targetPath, format, strict, false, false, configPath, sinceRef, filter,
                        $"Invalid --format value '{formatRaw}'. Expected: terminal, markdown, json, or sarif.");
                }

                continue;
            }

            if (arg.StartsWith('-'))
            {
                return new CliOptions(command, targetPath, format, strict, false, false, configPath, sinceRef, filter,
                    $"Unknown option '{arg}'. Run `migration-doctor --help` for usage.");
            }

            if (positionalCount == 0 && KnownCommands.Contains(arg))
            {
                command = arg.ToLowerInvariant();
                positionalCount++;
            }
            else
            {
                targetPath = arg;
                positionalCount++;
            }
        }

        return new CliOptions(command, targetPath, format, strict, showHelp, showVersion, configPath, sinceRef, filter, Database: database);
    }
}
