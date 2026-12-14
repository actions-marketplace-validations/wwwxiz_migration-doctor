using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using MigrationDoctor.Models;
using System.Text.RegularExpressions;
using OperationKind = MigrationDoctor.Models.OperationKind;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Uses Roslyn (<see cref="CSharpSyntaxTree"/>) to parse C# FluentMigrator
/// (<c>Migration</c>, <c>AutoReversingMigration</c>, <c>ForwardOnlyMigration</c>)
/// fluent DDL/DML chains into line-accurate normalized <see cref="MigrationOperation"/> items.
/// </summary>
public sealed class FluentMigratorRoslynParser : IMigrationParser
{
    private static readonly HashSet<string> SupportedBaseClasses = new(StringComparer.Ordinal)
    {
        "Migration",
        "AutoReversingMigration",
        "ForwardOnlyMigration"
    };

    private static readonly HashSet<string> FluentRoots = new(StringComparer.Ordinal)
    {
        "Create",
        "Alter",
        "Delete",
        "Rename",
        "Execute",
        "Insert",
        "Update"
    };

    public string Language => "C#";
    public string Framework => "FluentMigrator";
    public IReadOnlyList<string> SupportedExtensions => [".cs"];

    public bool CanParse(string filePath, string content)
    {
        if (!filePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (content.Contains("MigrationBuilder", StringComparison.Ordinal))
        {
            return false;
        }

        return content.Contains("FluentMigrator", StringComparison.Ordinal)
               || content.Contains("[Migration(", StringComparison.Ordinal)
               || content.Contains("AutoReversingMigration", StringComparison.Ordinal)
               || content.Contains("ForwardOnlyMigration", StringComparison.Ordinal);
    }

    public MigrationDocument? Parse(string rootDir, string filePath, string content)
    {
        var tree = CSharpSyntaxTree.ParseText(content, path: filePath);
        var root = tree.GetRoot();
        var lines = content.Split('\n');

        var migrationClass = root.DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .FirstOrDefault(cls => GetMatchedBaseClass(cls) is not null);

        if (migrationClass is null)
        {
            return null;
        }

        var baseClassName = GetMatchedBaseClass(migrationClass)!;
        var classLine = EfCoreRoslynParser.GetOneBasedLine(migrationClass);
        var fileSuppressed = SuppressionParser.ExtractHeaderSuppressions(lines, classLine);

        var upMethod = migrationClass.Members
            .OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(m => m.Identifier.Text.Equals("Up", StringComparison.Ordinal)
                                 && m.ParameterList.Parameters.Count == 0);

        var downMethod = migrationClass.Members
            .OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(m => m.Identifier.Text.Equals("Down", StringComparison.Ordinal)
                                 && m.ParameterList.Parameters.Count == 0);

        var operations = new List<MigrationOperation>();
        if (upMethod is not null)
        {
            foreach (var stmt in upMethod.DescendantNodes().OfType<ExpressionStatementSyntax>())
            {
                ParseFluentChainStatement(stmt, lines, operations);
            }
        }

        bool hasDownOps;
        bool downThrowsNotSupported;
        if (baseClassName.Equals("AutoReversingMigration", StringComparison.Ordinal))
        {
            hasDownOps = true;
            downThrowsNotSupported = false;
        }
        else if (baseClassName.Equals("ForwardOnlyMigration", StringComparison.Ordinal))
        {
            hasDownOps = false;
            downThrowsNotSupported = true;
        }
        else
        {
            downThrowsNotSupported = downMethod is not null && downMethod.DescendantNodes()
                .OfType<ThrowStatementSyntax>()
                .Any(t => t.ToString().Contains("NotSupportedException", StringComparison.Ordinal));

            hasDownOps = downMethod is not null && downMethod.DescendantNodes()
                .OfType<ExpressionStatementSyntax>()
                .Any(s => UnwindChain(s.Expression, out var r) && FluentRoots.Contains(r));
        }

        var relativePath = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');

        return new MigrationDocument(
            MigrationName: migrationClass.Identifier.Text,
            Language: Language,
            Framework: Framework,
            FilePath: filePath,
            RelativePath: relativePath,
            ClassLineNumber: classLine,
            Operations: operations,
            HasDownOperations: hasDownOps,
            DownThrowsNotSupported: downThrowsNotSupported,
            FileLevelSuppressedRules: fileSuppressed)
        {
            // [Migration(20240101120000)] or [Migration(42, "description")]: the version FluentMigrator runs by.
            DeclaredVersion = Regex.Match(migrationClass.AttributeLists.ToString(), @"\bMigration(?:Attribute)?\s*\(\s*(?<v>\d+)") is { Success: true } v
                ? v.Groups["v"].Value
                : null
        };
    }

    private static string? GetMatchedBaseClass(ClassDeclarationSyntax cls)
    {
        if (cls.BaseList is null)
        {
            return null;
        }

        foreach (var bt in cls.BaseList.Types)
        {
            var text = bt.Type.ToString();
            var simple = text.Contains('.') ? text[(text.LastIndexOf('.') + 1)..] : text;
            if (SupportedBaseClasses.Contains(simple))
            {
                return simple;
            }
        }

        return null;
    }

    private sealed record ChainCall(string Name, IReadOnlyList<string> StringArgs, int LineNumber, string RawArgs = "");

    /// <summary>
    /// The column default in a chain segment: <c>WithDefaultValue(x)</c> is a literal; <c>WithDefault(SystemMethods.X)</c>
    /// is a database function, mapped to its SQL so it can be classified.
    /// </summary>
    private static (string? Expression, bool IsSql) DefaultOf(IEnumerable<ChainCall> segment)
    {
        foreach (var call in segment)
        {
            if (call.Name == "WithDefaultValue")
            {
                return (call.RawArgs, false);
            }

            if (call.Name == "WithDefault")
            {
                var method = call.RawArgs.Split('.').Last().Trim();
                return (method switch
                {
                    "NewGuid" => "newid()",
                    "NewSequentialId" => "newsequentialid()",
                    "CurrentDateTime" or "CurrentUTCDateTime" or "CurrentDateTimeOffset" or "CurrentUTCDateTimeOffset" => "now()",
                    "CurrentUser" => "current_user",
                    _ => $"{method}()"
                }, true);
            }
        }

        return (null, false);
    }

    private static bool UnwindChain(ExpressionSyntax expr, out string rootIdentifier)
    {
        var calls = ExtractChain(expr, out rootIdentifier);
        return calls.Count > 0 && !string.IsNullOrWhiteSpace(rootIdentifier);
    }

    private static List<ChainCall> ExtractChain(ExpressionSyntax expr, out string rootIdentifier)
    {
        var reversed = new List<ChainCall>();
        ExpressionSyntax? current = expr;
        rootIdentifier = string.Empty;

        while (current is not null)
        {
            if (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
            {
                var args = inv.ArgumentList.Arguments
                    .Select(a => EfCoreRoslynParser.ExtractStringValue(a.Expression))
                    .Where(s => s is not null)
                    .Select(s => s!)
                    .ToList();

                reversed.Add(new ChainCall(ma.Name.Identifier.Text, args, EfCoreRoslynParser.GetOneBasedLine(inv), inv.ArgumentList.Arguments.ToString()));
                current = ma.Expression;
            }
            else if (current is MemberAccessExpressionSyntax propAccess)
            {
                current = propAccess.Expression;
                if (current is IdentifierNameSyntax id && id.Identifier.Text == "this")
                {
                    rootIdentifier = propAccess.Name.Identifier.Text;
                    break;
                }
            }
            else if (current is IdentifierNameSyntax id)
            {
                rootIdentifier = id.Identifier.Text;
                break;
            }
            else
            {
                break;
            }
        }

        reversed.Reverse();
        return reversed;
    }

    private static void ParseFluentChainStatement(
        ExpressionStatementSyntax stmt,
        string[] lines,
        List<MigrationOperation> operations)
    {
        var chain = ExtractChain(stmt.Expression, out var root);
        if (chain.Count == 0 || !FluentRoots.Contains(root))
        {
            return;
        }

        var line = EfCoreRoslynParser.GetOneBasedLine(stmt);
        var suppressed = SuppressionParser.ExtractLineSuppressions(lines, line);
        var first = chain[0];

        switch (root)
        {
            case "Delete":
            {
                if (first.Name == "Table" && first.StringArgs.Count > 0)
                {
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DropTable,
                        LineNumber: line,
                        Table: first.StringArgs[0],
                        SuppressedRules: suppressed));
                }
                else if (first.Name == "Column")
                {
                    var table = FindFirstArg(chain, "FromTable");
                    foreach (var colCall in chain.Where(c => c.Name == "Column" && c.StringArgs.Count > 0))
                    {
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.DropColumn,
                            LineNumber: colCall.LineNumber,
                            Table: table,
                            Column: colCall.StringArgs[0],
                            SuppressedRules: suppressed));
                    }
                }
                else if (first.Name is "PrimaryKey" or "UniqueConstraint")
                {
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DropConstraint,
                        LineNumber: line,
                        Table: FindFirstArg(chain, "FromTable"),
                        Column: first.StringArgs.FirstOrDefault(),
                        ConstraintKind: first.Name,
                        SuppressedRules: suppressed));
                }
                else if (first.Name == "FromTable")
                {
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DataBackfill,
                        LineNumber: line,
                        Table: first.StringArgs.FirstOrDefault(),
                        SuppressedRules: suppressed));
                }

                break;
            }

            case "Rename":
            {
                if (first.Name == "Column" && first.StringArgs.Count > 0)
                {
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.RenameColumn,
                        LineNumber: line,
                        Table: FindFirstArg(chain, "OnTable"),
                        Column: first.StringArgs[0],
                        NewName: FindFirstArg(chain, "To"),
                        SuppressedRules: suppressed));
                }
                else if (first.Name == "Table" && first.StringArgs.Count > 0)
                {
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.RenameTable,
                        LineNumber: line,
                        Table: first.StringArgs[0],
                        NewName: FindFirstArg(chain, "To"),
                        SuppressedRules: suppressed));
                }

                break;
            }

            case "Alter":
            {
                var table = first.Name == "Table"
                    ? first.StringArgs.FirstOrDefault()
                    : FindFirstArg(chain, "OnTable");

                if (first.Name == "Column" && first.StringArgs.Count > 0)
                {
                    var isNullable = chain.Any(c => c.Name == "NotNullable")
                        ? false
                        : chain.Any(c => c.Name == "Nullable") ? true : (bool?)null;
                    var hasDefault = chain.Any(c => c.Name is "WithDefaultValue" or "WithDefault");
                    var (defaultExpr, defaultIsSql) = DefaultOf(chain);

                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AlterColumn,
                        LineNumber: line,
                        Table: table,
                        Column: first.StringArgs[0],
                        IsNullable: isNullable,
                        HasDefaultValue: hasDefault,
                        SuppressedRules: suppressed,
                        DefaultExpression: defaultExpr,
                        DefaultIsSql: defaultIsSql));
                }
                else if (first.Name == "Table")
                {
                    // Walk segments starting at each AddColumn / AlterColumn inside Alter.Table(...)
                    EmitColumnSegments(chain, table, suppressed, operations);
                }

                break;
            }

            case "Create":
            {
                if (first.Name == "Table" && first.StringArgs.Count > 0)
                {
                    var tableName = first.StringArgs[0];
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.CreateTable,
                        LineNumber: line,
                        Table: tableName,
                        SuppressedRules: suppressed));

                    // Detect inline .WithColumn("UserId")...ForeignKey("Users", "Id")
                    string? currentCol = null;
                    foreach (var call in chain)
                    {
                        if (call.Name == "WithColumn" && call.StringArgs.Count > 0)
                        {
                            currentCol = call.StringArgs[0];
                        }
                        else if (call.Name == "ForeignKey" && currentCol is not null)
                        {
                            var refTable = call.StringArgs.Count >= 2 ? call.StringArgs[0] : call.StringArgs.FirstOrDefault();
                            if (call.StringArgs.Count >= 3)
                            {
                                refTable = call.StringArgs[1];
                            }

                            operations.Add(new MigrationOperation(
                                Kind: OperationKind.AddForeignKey,
                                LineNumber: call.LineNumber,
                                Table: tableName,
                                ReferencedTable: refTable,
                                Columns: [currentCol],
                                SuppressedRules: suppressed));
                        }
                    }
                }
                else if (first.Name == "ForeignKey")
                {
                    var table = FindFirstArg(chain, "FromTable");
                    var refTable = FindFirstArg(chain, "ToTable");
                    var cols = chain
                        .Where(c => c.Name is "ForeignColumn" or "ForeignColumns")
                        .SelectMany(c => c.StringArgs)
                        .ToList();

                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AddForeignKey,
                        LineNumber: line,
                        Table: table,
                        ReferencedTable: refTable,
                        Columns: cols,
                        SuppressedRules: suppressed));
                }
                else if (first.Name == "Index")
                {
                    var table = FindFirstArg(chain, "OnTable");
                    var cols = chain
                        .Where(c => c.Name == "OnColumn")
                        .SelectMany(c => c.StringArgs)
                        .ToList();
                    var isUnique = chain.Any(c => c.Name == "Unique");
                    // `.WithOptions().Online()` (SQL Server) or `.AsConcurrently()` (Postgres extension) build without blocking writes.
                    var isConcurrent = chain.Any(c => c.Name is "Online" or "AsConcurrently" or "Concurrently");

                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.CreateIndex,
                        LineNumber: line,
                        Table: table,
                        Columns: cols,
                        IsUnique: isUnique,
                        IsConcurrent: isConcurrent,
                        SuppressedRules: suppressed));
                }
                else if (first.Name == "UniqueConstraint")
                {
                    var table = FindFirstArg(chain, "OnTable");
                    var cols = chain
                        .Where(c => c.Name is "Column" or "Columns")
                        .SelectMany(c => c.StringArgs)
                        .ToList();

                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AddUniqueConstraint,
                        LineNumber: line,
                        Table: table,
                        Column: first.StringArgs.FirstOrDefault(),
                        Columns: cols,
                        IsUnique: true,
                        ConstraintKind: "UniqueConstraint",
                        SuppressedRules: suppressed));
                }

                break;
            }

            case "Insert":
                operations.Add(new MigrationOperation(
                    Kind: OperationKind.DataBackfill,
                    LineNumber: line,
                    Table: FindFirstArg(chain, "IntoTable"),
                    SuppressedRules: suppressed));
                break;

            case "Update":
                operations.Add(new MigrationOperation(
                    Kind: OperationKind.DataBackfill,
                    LineNumber: line,
                    Table: first.Name == "Table" ? first.StringArgs.FirstOrDefault() : null,
                    SuppressedRules: suppressed));
                break;

            case "Execute":
            {
                var sqlCall = chain.FirstOrDefault(c => c.Name == "Sql" && c.StringArgs.Count > 0);
                if (sqlCall is not null)
                {
                    SqlStatementExtractor.ExtractFromSqlSnippet(sqlCall.StringArgs[0], line, suppressed, operations, preserveRawSqlOperation: true);
                }

                break;
            }
        }
    }

    private static void EmitColumnSegments(
        List<ChainCall> chain,
        string? table,
        HashSet<string> suppressed,
        List<MigrationOperation> operations)
    {
        for (var i = 0; i < chain.Count; i++)
        {
            var call = chain[i];
            if (call.Name is not ("AddColumn" or "AlterColumn") || call.StringArgs.Count == 0)
            {
                continue;
            }

            var colName = call.StringArgs[0];
            bool? isNullable = call.Name == "AddColumn" ? false : null;
            var hasDefault = false;
            var isIdentity = false;
            var end = i + 1;

            for (var j = i + 1; j < chain.Count; j++, end++)
            {
                var next = chain[j];
                if (next.Name is "AddColumn" or "AlterColumn")
                {
                    break;
                }

                if (next.Name == "Identity")
                {
                    isIdentity = true;
                }

                if (next.Name == "NotNullable")
                {
                    isNullable = false;
                }
                else if (next.Name == "Nullable")
                {
                    isNullable = true;
                }
                else if (next.Name is "WithDefaultValue" or "WithDefault")
                {
                    hasDefault = true;
                }
            }

            var (defaultExpr, defaultIsSql) = DefaultOf(chain.Skip(i + 1).Take(end - i - 1));
            operations.Add(new MigrationOperation(
                Kind: call.Name == "AddColumn" ? OperationKind.AddColumn : OperationKind.AlterColumn,
                LineNumber: call.LineNumber,
                Table: table,
                Column: colName,
                IsNullable: isNullable,
                HasDefaultValue: hasDefault,
                SuppressedRules: suppressed,
                DefaultExpression: defaultExpr,
                DefaultIsSql: defaultIsSql,
                IsGenerated: isIdentity));
        }
    }

    private static string? FindFirstArg(List<ChainCall> chain, string methodName)
        => chain.FirstOrDefault(c => c.Name == methodName && c.StringArgs.Count > 0)?.StringArgs[0];
}
