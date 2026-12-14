using System.Numerics;
using System.Text.RegularExpressions;
using MigrationDoctor.Models;

namespace MigrationDoctor.Rules;

/// <summary>
/// Groups migrations into sets: one framework's migrations in one folder (Prisma: the <c>migrations</c> folder
/// that holds one folder per migration). A set is the unit for every cross-file check, so two services in a
/// monorepo, or two Django apps, never share state.
/// </summary>
public static partial class MigrationSets
{
    /// <summary>The folder that holds a migration's set.</summary>
    public static string RootOf(string migrationFilePath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(migrationFilePath)) ?? "";
        return Path.GetFileName(migrationFilePath).Equals("migration.sql", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(dir) ?? dir
            : dir;
    }

    /// <summary>Frameworks that share one version namespace (Goose SQL and Go migrations live side by side).</summary>
    public static string FamilyOf(string framework) => framework switch
    {
        "Goose Code" => "Goose",
        _ => framework
    };

    public static (string Family, string Root) KeyOf(MigrationDocument doc) => (FamilyOf(doc.Framework), RootOf(doc.FilePath));

    /// <summary>Frameworks that order migrations by a version or timestamp, where an older new migration is a problem.</summary>
    public static bool IsVersioned(string family) => family is
        "EF Core" or "FluentMigrator" or "Knex" or "TypeORM" or "Goose" or "golang-migrate" or "Prisma" or "Drizzle";

    /// <summary>
    /// Frameworks that record a migration by its version number, so two files with one version conflict.
    /// EF Core, Knex, TypeORM and Prisma record the full name, so a shared timestamp prefix is allowed.
    /// </summary>
    public static bool KeysByVersion(string family) => family is "FluentMigrator" or "Goose" or "golang-migrate" or "Drizzle";

    /// <summary>Frameworks whose migrations form a dependency graph, where two heads mean an unmerged branch.</summary>
    public static bool IsGraph(string family) => family is "Alembic" or "Django";

    // Digit groups joined by - or . are one version: 2022-03-14-12-33-name, 1.2.3_name.
    [GeneratedRegex(@"^(?<v>\d+(?:[-.]\d+)*)")]
    private static partial Regex LeadingDigitsRegex();

    [GeneratedRegex(@"(?<v>\d{13})$")]
    private static partial Regex TypeOrmTimestampRegex();

    /// <summary>
    /// The version a migration sorts by: FluentMigrator's declared version, else the leading digits of the file
    /// (or, for Prisma, folder) name, else TypeORM's 13-digit class-name timestamp. Null when there is none.
    /// </summary>
    public static BigInteger? VersionOf(MigrationDocument doc)
    {
        if (doc.DeclaredVersion is { } declared && BigInteger.TryParse(declared, out var d))
        {
            return d;
        }

        var name = Path.GetFileName(doc.FilePath).Equals("migration.sql", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileName(Path.GetDirectoryName(doc.FilePath)) ?? ""
            : Path.GetFileName(doc.FilePath);
        if (LeadingDigitsRegex().Match(name) is { Success: true } lead && BigInteger.TryParse(lead.Groups["v"].Value.Replace("-", "").Replace(".", ""), out var v))
        {
            return v;
        }

        return FamilyOf(doc.Framework) == "TypeORM"
               && TypeOrmTimestampRegex().Match(doc.MigrationName) is { Success: true } ts
               && BigInteger.TryParse(ts.Groups["v"].Value, out var t)
            ? t
            : null;
    }
}

/// <summary>
/// What the engine knows across files before any rule runs. Built once per analysis; rules only read it.
/// </summary>
public sealed class AnalysisContext
{
    public static AnalysisContext Empty { get; } = new([], diffScoped: false);

    private readonly Dictionary<string, HashSet<string>> _priorNewTables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string, string), IReadOnlyList<MigrationDocument>> _sets = new();

    /// <summary>True under <c>--since-ref</c>: documents carry <see cref="MigrationDocument.Change"/>.</summary>
    public bool DiffScoped { get; }

    public AnalysisContext(IReadOnlyList<MigrationDocument> documents, bool diffScoped)
    {
        DiffScoped = diffScoped;
        foreach (var group in documents.GroupBy(MigrationSets.KeyOf))
        {
            var ordered = Order(group.Key.Family, group.ToList());
            _sets[group.Key] = ordered;
            if (diffScoped)
            {
                TrackNewTables(ordered);
            }
        }
    }

    private readonly Dictionary<(string, string), MigrationGraph> _graphs = new();
    private readonly Dictionary<(string, string), ILookup<BigInteger, MigrationDocument>> _versions = new();
    private readonly Dictionary<MigrationDocument, BigInteger?> _versionOf = new(ReferenceEqualityComparer.Instance);

    /// <summary><see cref="MigrationSets.VersionOf"/>, parsed once per document.</summary>
    public BigInteger? VersionOf(MigrationDocument doc)
    {
        if (!_versionOf.TryGetValue(doc, out var version))
        {
            _versionOf[doc] = version = MigrationSets.VersionOf(doc);
        }

        return version;
    }

    /// <summary>The other migrations in <paramref name="doc"/>'s set that have the same version.</summary>
    public IEnumerable<MigrationDocument> SameVersion(MigrationDocument doc)
    {
        if (VersionOf(doc) is not { } version)
        {
            return [];
        }

        var key = MigrationSets.KeyOf(doc);
        if (!_versions.TryGetValue(key, out var byVersion))
        {
            _versions[key] = byVersion = SetOf(doc)
                .Where(d => VersionOf(d) is not null)
                .ToLookup(d => VersionOf(d)!.Value);
        }

        return byVersion[version].Where(d => d.FilePath != doc.FilePath);
    }

    /// <summary>The dependency graph of <paramref name="doc"/>'s set (Alembic, Django).</summary>
    public MigrationGraph GraphOf(MigrationDocument doc)
    {
        var key = MigrationSets.KeyOf(doc);
        if (!_graphs.TryGetValue(key, out var graph))
        {
            graph = MigrationGraph.Build(SetOf(doc));
            _graphs[key] = graph;
        }

        return graph;
    }

    /// <summary>All migrations in <paramref name="doc"/>'s set (context-only ones included), in run order.</summary>
    public IReadOnlyList<MigrationDocument> SetOf(MigrationDocument doc)
        => _sets.TryGetValue(MigrationSets.KeyOf(doc), out var set) ? set : [doc];

    /// <summary>
    /// Tables <paramref name="doc"/> may treat as new: created earlier in the same file, or (under <c>--since-ref</c>
    /// only) created by an earlier migration of the same set that the diff adds. A modified or renamed migration is
    /// already deployed, so tables it created are not new.
    /// </summary>
    public HashSet<string> NewTables(MigrationDocument doc)
    {
        var tables = Rules.NewTables.In(doc);
        if (_priorNewTables.TryGetValue(doc.FilePath, out var prior))
        {
            tables.UnionWith(prior);
        }

        return tables;
    }

    public bool IsNewTable(MigrationDocument doc, string? table)
        => !string.IsNullOrWhiteSpace(table) && NewTables(doc).Contains(table);

    private void TrackNewTables(IReadOnlyList<MigrationDocument> ordered)
    {
        // table -> created by a migration the diff adds (true) or by one already deployed (false)
        var state = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in ordered)
        {
            _priorNewTables[doc.FilePath] = state.Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = doc.Change == ChangeKind.Added;
            foreach (var op in doc.Operations)
            {
                if (string.IsNullOrWhiteSpace(op.Table))
                {
                    continue;
                }

                switch (op.Kind)
                {
                    case OperationKind.CreateTable:
                        state[op.Table] = added;
                        break;
                    case OperationKind.DropTable:
                        state.Remove(op.Table);
                        break;
                    case OperationKind.RenameTable when !string.IsNullOrWhiteSpace(op.NewName):
                        var wasNew = state.Remove(op.Table, out var isNew) && isNew;
                        state[op.NewName] = wasNew;
                        break;
                }
            }
        }
    }

    /// <summary>Graph sets in dependency order, versioned sets by version, anything else by file name.</summary>
    private static IReadOnlyList<MigrationDocument> Order(string family, List<MigrationDocument> docs)
    {
        var byName = docs.OrderBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase).ToList();
        if (MigrationSets.IsGraph(family))
        {
            return MigrationGraph.Build(byName).TopologicalOrder()
                .Concat(byName.Where(d => d.RevisionId is null))
                .ToList();
        }

        return byName
            .OrderBy(d => MigrationSets.VersionOf(d) ?? BigInteger.MinusOne)
            .ThenBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

/// <summary>
/// An Alembic or Django migration graph. Django squashed migrations stand in for the migrations they replace,
/// and merge migrations (several parents) join branches, so only genuinely unmerged branches leave several heads.
/// </summary>
public sealed class MigrationGraph
{
    private readonly List<MigrationDocument> _nodes;
    private readonly Dictionary<string, string> _canonical = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MigrationDocument> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _parents = new(StringComparer.Ordinal);

    private MigrationGraph(List<MigrationDocument> docs)
    {
        _nodes = docs.Where(d => d.RevisionId is not null).ToList();
        foreach (var doc in _nodes)
        {
            _byId.TryAdd(doc.RevisionId!, doc);
        }

        var parentsOf = _nodes.ToDictionary(d => d, d => (IReadOnlyList<string>)d.Parents);
        var replacesOf = _nodes.ToDictionary(d => d, d => (IReadOnlyList<string>)d.Replaces);
        if (_nodes.Any(d => d.Framework == "Django"))
        {
            // Django lists dependencies as (app_label, name) for every app. Only this app's own entries are graph
            // edges. Its label defaults to the app's folder name; a custom label is the one whose names most often
            // match migrations in this folder.
            var entries = _nodes.SelectMany(d => d.Parents.Concat(d.Replaces))
                .Select(SplitAppName)
                .Where(t => _byId.ContainsKey(t.Name))
                .ToList();
            var folderLabel = Path.GetFileName(Path.GetDirectoryName(MigrationSets.RootOf(_nodes[0].FilePath)));
            var ownLabel = entries.Any(t => t.App == folderLabel)
                ? folderLabel
                : entries.GroupBy(t => t.App, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count())
                    .Select(g => g.Key)
                    .FirstOrDefault();
            IReadOnlyList<string> Own(IReadOnlyList<string> entries) => entries
                .Select(SplitAppName)
                .Where(t => t.App == ownLabel)
                .Select(t => t.Name)
                .ToList();
            parentsOf = _nodes.ToDictionary(d => d, d => Own(d.Parents));
            replacesOf = _nodes.ToDictionary(d => d, d => Own(d.Replaces));
        }

        // A squashed migration replaces older ones: every reference to a replaced migration is a reference to it.
        foreach (var squash in _nodes.Where(d => replacesOf[d].Count > 0))
        {
            foreach (var replaced in replacesOf[squash])
            {
                _canonical.TryAdd(replaced, squash.RevisionId!);
            }
        }

        foreach (var doc in _nodes)
        {
            var id = Canonical(doc.RevisionId!);
            var parents = _parents.TryGetValue(id, out var existing) ? existing : _parents[id] = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parent in parentsOf[doc].Select(Canonical).Where(p => p != id))
            {
                parents.Add(parent);
            }
        }
    }

    private static (string App, string Name) SplitAppName(string entry)
    {
        var slash = entry.IndexOf('/');
        return slash < 0 ? ("", entry) : (entry[..slash], entry[(slash + 1)..]);
    }

    public static MigrationGraph Build(IReadOnlyList<MigrationDocument> docs) => new(docs.ToList());

    /// <summary>True when any migration declares Alembic <c>branch_labels</c>: separate heads are then by design.</summary>
    public bool HasBranchLabels => _nodes.Any(d => d.HasBranchLabels);

    private string Canonical(string id) => _canonical.TryGetValue(id, out var c) && _byId.ContainsKey(c) ? c : id;

    /// <summary>Migrations nothing depends on. More than one means an unmerged branch.</summary>
    public IReadOnlyList<MigrationDocument> Heads()
    {
        var referenced = _parents.Values.SelectMany(p => p).ToHashSet(StringComparer.Ordinal);
        return _parents.Keys
            .Where(id => !referenced.Contains(id) && _byId.ContainsKey(id))
            .Select(id => _byId[id])
            .OrderBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Parents before children; ties and cycles fall back to file name order. Documents without an id come last.</summary>
    public IReadOnlyList<MigrationDocument> TopologicalOrder()
    {
        var result = new List<MigrationDocument>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);

        void Visit(string id)
        {
            if (done.Contains(id) || !visiting.Add(id))
            {
                return;
            }

            foreach (var parent in _parents.TryGetValue(id, out var ps) ? ps.Order(StringComparer.Ordinal).ToList() : [])
            {
                Visit(parent);
            }

            visiting.Remove(id);
            if (done.Add(id) && _byId.TryGetValue(id, out var doc))
            {
                result.Add(doc);
            }
        }

        foreach (var doc in _nodes.OrderBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase))
        {
            Visit(Canonical(doc.RevisionId!));
        }

        // Replaced migrations that still exist run where their squash runs; keep them (after it) for completeness.
        result.AddRange(_nodes.Where(d => !result.Contains(d)));
        return result;
    }
}
