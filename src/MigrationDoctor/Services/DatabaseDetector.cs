using System.Text.RegularExpressions;
using MigrationDoctor.Models;

namespace MigrationDoctor.Services;

/// <summary>
/// Works out which database each migration file targets when <c>database</c> is <c>auto</c>: the nearest folder
/// (walking up from the migration to the scan root) whose project files or EF Core model snapshot name a
/// database driver or provider decides. A folder that names several engines leaves its files
/// generic, so a project that supports more than one database gets engine-neutral advice.
/// </summary>
public sealed partial class DatabaseDetector
{
    private readonly string _root;
    private readonly Dictionary<string, Signals> _folderCache = new(StringComparer.OrdinalIgnoreCase);

    public DatabaseDetector(string rootDirectory)
    {
        _root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>Returns the documents with <see cref="MigrationDocument.Database"/> and its source filled in.</summary>
    public IReadOnlyList<MigrationDocument> Apply(IReadOnlyList<MigrationDocument> documents)
        => documents.Select(d =>
        {
            var (engine, source) = Detect(d.FilePath);
            return d with { Database = engine, DatabaseSource = source };
        }).ToList();

    public (DatabaseEngine Engine, string? Source) Detect(string migrationFilePath)
    {
        var full = Path.GetFullPath(migrationFilePath);
        for (var dir = Path.GetDirectoryName(full); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (!_folderCache.TryGetValue(dir, out var signals))
            {
                signals = FromFolder(dir);
                _folderCache[dir] = signals;
            }

            if (Decide(signals, Relative(dir)) is { } result)
            {
                return result;
            }

            if (string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), _root, StringComparison.OrdinalIgnoreCase)
                || !IsUnder(dir, _root))
            {
                break;
            }
        }

        return (DatabaseEngine.Auto, null);
    }

    /// <summary>Engines named by one file or folder, each with the evidence that named it.</summary>
    private sealed class Signals : Dictionary<DatabaseEngine, string>
    {
        public void Add(DatabaseEngine engine, string evidence, string file) => TryAdd(engine, $"{evidence} in {file}");
    }

    private static (DatabaseEngine, string?)? Decide(Signals signals, string where)
    {
        return signals.Count switch
        {
            0 => null,
            1 => (signals.Keys.First(), "detected: " + signals.Values.First()),
            _ => (DatabaseEngine.Auto,
                $"generic: several engines in {(where.Length == 0 ? "the scan root" : where)} ({string.Join(", ", signals.Keys.Order().Select(DatabaseEngineNames.Display))})")
        };
    }

    // ---- signals in project files of one folder ----

    private static readonly (string Package, DatabaseEngine Engine)[] NuGetPackages =
    [
        ("Npgsql.EntityFrameworkCore.PostgreSQL", DatabaseEngine.PostgreSql),
        ("FluentMigrator.Runner.Postgres", DatabaseEngine.PostgreSql),
        ("Microsoft.EntityFrameworkCore.SqlServer", DatabaseEngine.SqlServer),
        ("FluentMigrator.Runner.SqlServer", DatabaseEngine.SqlServer),
        ("Pomelo.EntityFrameworkCore.MySql", DatabaseEngine.MySql),
        ("MySql.EntityFrameworkCore", DatabaseEngine.MySql),
        ("FluentMigrator.Runner.MySql", DatabaseEngine.MySql),
        ("Microsoft.EntityFrameworkCore.Sqlite", DatabaseEngine.Sqlite),
        ("FluentMigrator.Runner.SQLite", DatabaseEngine.Sqlite)
    ];

    // EF Core model snapshots call the provider's model builder extensions; annotation strings such as
    // "SqlServer:Clustered" are not used, because models shared across providers carry them all.
    [GeneratedRegex(@"\b(?<p>Npgsql|SqlServer|MySql)ModelBuilderExtensions\.")]
    private static partial Regex SnapshotProviderRegex();

    private static readonly (string Package, DatabaseEngine Engine)[] NpmPackages =
    [
        ("pg", DatabaseEngine.PostgreSql), ("postgres", DatabaseEngine.PostgreSql),
        ("mysql", DatabaseEngine.MySql), ("mysql2", DatabaseEngine.MySql),
        ("mssql", DatabaseEngine.SqlServer), ("tedious", DatabaseEngine.SqlServer),
        ("sqlite3", DatabaseEngine.Sqlite), ("better-sqlite3", DatabaseEngine.Sqlite)
    ];

    private static readonly (string Module, DatabaseEngine Engine)[] GoModules =
    [
        ("github.com/lib/pq", DatabaseEngine.PostgreSql), ("github.com/jackc/pgx", DatabaseEngine.PostgreSql),
        ("github.com/go-sql-driver/mysql", DatabaseEngine.MySql),
        ("github.com/microsoft/go-mssqldb", DatabaseEngine.SqlServer), ("github.com/denisenkom/go-mssqldb", DatabaseEngine.SqlServer),
        ("github.com/mattn/go-sqlite3", DatabaseEngine.Sqlite), ("modernc.org/sqlite", DatabaseEngine.Sqlite)
    ];

    private static readonly (string Package, DatabaseEngine Engine)[] PythonPackages =
    [
        ("psycopg2-binary", DatabaseEngine.PostgreSql), ("psycopg2", DatabaseEngine.PostgreSql),
        ("psycopg", DatabaseEngine.PostgreSql), ("asyncpg", DatabaseEngine.PostgreSql),
        ("mysqlclient", DatabaseEngine.MySql), ("pymysql", DatabaseEngine.MySql),
        ("mssql-django", DatabaseEngine.SqlServer)
    ];

    [GeneratedRegex(@"<PackageReference\s+Include\s*=\s*""(?<p>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PackageReferenceRegex();

    [GeneratedRegex(@"datasource\s+\w+\s*\{[^}]*?provider\s*=\s*""(?<p>\w+)""", RegexOptions.Singleline)]
    private static partial Regex PrismaProviderRegex();

    [GeneratedRegex(@"""dependencies""\s*:\s*\{(?<deps>[^}]*)\}", RegexOptions.Singleline)]
    private static partial Regex NpmDependenciesRegex();

    [GeneratedRegex(@"^\s*sqlalchemy\.url\s*=\s*(?<url>\S+)", RegexOptions.Multiline)]
    private static partial Regex AlembicUrlRegex();

    [GeneratedRegex(@"['""]ENGINE['""]\s*:\s*['""]django\.db\.backends\.(?<b>\w+)['""]")]
    private static partial Regex DjangoEngineRegex();

    [GeneratedRegex(@"(?im)^[\s""']*(?<p>[A-Za-z0-9_.\-]+)")]
    private static partial Regex RequirementLineRegex();

    private Signals FromFolder(string dir)
    {
        var signals = new Signals();
        if (!Directory.Exists(dir))
        {
            return signals;
        }

        foreach (var csproj in SafeFiles(dir, "*.csproj"))
        {
            var refs = PackageReferenceRegex().Matches(ReadSmall(csproj)).Select(m => m.Groups["p"].Value).ToList();
            foreach (var (package, engine) in NuGetPackages)
            {
                // Also matches wrappers that end in the provider package, e.g. Aspire.Npgsql.EntityFrameworkCore.PostgreSQL.
                var found = refs.FirstOrDefault(r => r.Equals(package, StringComparison.OrdinalIgnoreCase)
                                                     || r.EndsWith("." + package, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                {
                    signals.Add(engine, found, Relative(csproj));
                }
            }
        }

        foreach (var snapshot in SafeFiles(dir, "*ModelSnapshot.cs"))
        {
            foreach (Match m in SnapshotProviderRegex().Matches(ReadSmall(snapshot)))
            {
                var engine = m.Groups["p"].Value switch
                {
                    "Npgsql" => DatabaseEngine.PostgreSql,
                    "SqlServer" => DatabaseEngine.SqlServer,
                    _ => DatabaseEngine.MySql
                };
                signals.Add(engine, $"{m.Groups["p"].Value}ModelBuilderExtensions", Relative(snapshot));
            }
        }

        foreach (var schema in SafeFiles(dir, "schema.prisma"))
        {
            if (PrismaProviderRegex().Match(ReadSmall(schema)) is { Success: true } m && EngineFromName(m.Groups["p"].Value) is { } engine)
            {
                signals.Add(engine, $"provider \"{m.Groups["p"].Value}\"", Relative(schema));
            }
        }

        var packageJson = Path.Combine(dir, "package.json");
        if (File.Exists(packageJson) && NpmDependenciesRegex().Match(ReadSmall(packageJson)) is { Success: true } deps)
        {
            foreach (var (package, engine) in NpmPackages)
            {
                if (Regex.IsMatch(deps.Groups["deps"].Value, $@"""{Regex.Escape(package)}""\s*:"))
                {
                    signals.Add(engine, $"\"{package}\" dependency", Relative(packageJson));
                }
            }
        }

        var goMod = Path.Combine(dir, "go.mod");
        if (File.Exists(goMod))
        {
            // Indirect requirements are other modules' drivers, not this module's database.
            var text = string.Join('\n', ReadSmall(goMod).Split('\n').Where(l => !l.Contains("// indirect", StringComparison.Ordinal)));
            foreach (var (module, engine) in GoModules)
            {
                if (Regex.IsMatch(text, $@"(^|\s){Regex.Escape(module)}(/v\d+)?\s", RegexOptions.Multiline))
                {
                    signals.Add(engine, module, Relative(goMod));
                }
            }
        }

        var alembicIni = Path.Combine(dir, "alembic.ini");
        if (File.Exists(alembicIni)
            && AlembicUrlRegex().Match(ReadSmall(alembicIni)) is { Success: true } url
            && EngineFromName(url.Groups["url"].Value.Split(':', '+')[0]) is { } alembicEngine)
        {
            signals.Add(alembicEngine, "sqlalchemy.url", Relative(alembicIni));
        }

        if (File.Exists(Path.Combine(dir, "manage.py")))
        {
            // Django settings live beside manage.py in <project>/settings.py or <project>/settings/*.py.
            var settingsFiles = SafeDirectories(dir)
                .SelectMany(sub => SafeFiles(sub, "settings.py").Concat(SafeFiles(Path.Combine(sub, "settings"), "*.py")))
                .Concat(SafeFiles(dir, "settings.py"));
            foreach (var settings in settingsFiles)
            {
                foreach (Match m in DjangoEngineRegex().Matches(ReadSmall(settings)))
                {
                    if (EngineFromName(m.Groups["b"].Value) is { } engine)
                    {
                        signals.Add(engine, $"ENGINE django.db.backends.{m.Groups["b"].Value}", Relative(settings));
                    }
                }
            }
        }

        foreach (var name in new[] { "requirements.txt", "pyproject.toml" })
        {
            var file = Path.Combine(dir, name);
            if (!File.Exists(file))
            {
                continue;
            }

            var text = ReadSmall(file);
            if (name == "pyproject.toml")
            {
                text = MainPyprojectDependencies(text);
            }

            var names = RequirementLineRegex().Matches(text)
                .Select(m => m.Groups["p"].Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (package, engine) in PythonPackages)
            {
                if (names.Contains(package))
                {
                    signals.Add(engine, package, Relative(file));
                }
            }
        }

        return signals;
    }

    [GeneratedRegex(@"(?m)^\[(?<name>[^\]]+)\]\s*$")]
    private static partial Regex TomlSectionRegex();

    [GeneratedRegex(@"(?ms)^dependencies\s*=\s*\[(?<list>.*?)\][ \t]*$")]
    private static partial Regex PyprojectDependenciesRegex();

    /// <summary>
    /// The main dependencies of a pyproject.toml: <c>[project] dependencies</c> and <c>[tool.poetry.dependencies]</c>.
    /// Optional extras and dev groups are left out: a driver there is one of several a project supports.
    /// </summary>
    private static string MainPyprojectDependencies(string toml)
    {
        var sections = TomlSectionRegex().Matches(toml).ToList();
        var result = new System.Text.StringBuilder();
        for (var i = 0; i < sections.Count; i++)
        {
            var start = sections[i].Index + sections[i].Length;
            var end = i + 1 < sections.Count ? sections[i + 1].Index : toml.Length;
            var body = toml[start..end];
            switch (sections[i].Groups["name"].Value.Trim())
            {
                case "project":
                    if (PyprojectDependenciesRegex().Match(body) is { Success: true } deps)
                    {
                        result.AppendLine(deps.Groups["list"].Value);
                    }

                    break;
                case "tool.poetry.dependencies":
                    result.AppendLine(body);
                    break;
            }
        }

        return result.ToString();
    }

    private static DatabaseEngine? EngineFromName(string name) => name.Trim().ToLowerInvariant() switch
    {
        "postgresql" or "postgres" or "postgresql_psycopg2" or "postgis" => DatabaseEngine.PostgreSql,
        "mysql" or "mariadb" => DatabaseEngine.MySql,
        "sqlserver" or "mssql" => DatabaseEngine.SqlServer,
        "sqlite" or "sqlite3" => DatabaseEngine.Sqlite,
        _ => null
    };

    // ---- helpers ----

    private string Relative(string path)
    {
        var rel = Path.GetRelativePath(_root, path).Replace('\\', '/');
        return rel == "." ? "" : rel;
    }

    private static bool IsUnder(string dir, string root)
        => Path.GetFullPath(dir).StartsWith(root, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> SafeFiles(string dir, string pattern)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeDirectories(string dir)
    {
        try
        {
            return Directory.GetDirectories(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Reads at most 256 KB: project and settings files are small, and detection must never be slow.</summary>
    private static string ReadSmall(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            var buffer = new char[256 * 1024];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, read).Replace("\r\n", "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}
