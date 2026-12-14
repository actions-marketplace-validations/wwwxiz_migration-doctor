using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text.RegularExpressions;
using MigrationDoctor.Models;
using OperationKind = MigrationDoctor.Models.OperationKind;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Uses Roslyn (<see cref="CSharpSyntaxTree"/>) to parse C# Entity Framework Core
/// <c>: Migration</c> classes into line-accurate normalized <see cref="MigrationOperation"/> items
/// with zero database connection or MSBuild compilation required.
/// </summary>
public sealed class EfCoreRoslynParser : IMigrationParser
{
    public string Language => "C#";
    public string Framework => "EF Core";
    public IReadOnlyList<string> SupportedExtensions => [".cs"];

    public bool CanParse(string filePath, string content)
    {
        if (!filePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return content.Contains("MigrationBuilder", StringComparison.Ordinal)
               && content.Contains("Migration", StringComparison.Ordinal);
    }

    public MigrationDocument? Parse(string rootDir, string filePath, string content)
    {
        var tree = CSharpSyntaxTree.ParseText(content, path: filePath);
        var root = tree.GetRoot();
        var lines = content.Split('\n');

        var migrationClass = root.DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .FirstOrDefault(IsMigrationClass);

        if (migrationClass is null)
        {
            return null;
        }

        var classLine = GetOneBasedLine(migrationClass);
        var fileSuppressed = SuppressionParser.ExtractHeaderSuppressions(lines, classLine);

        var upMethod = FindLifecycleMethod(migrationClass, "Up");
        var downMethod = FindLifecycleMethod(migrationClass, "Down");

        var operations = new List<MigrationOperation>();
        if (upMethod is not null)
        {
            var builderParam = upMethod.ParameterList.Parameters.FirstOrDefault()?.Identifier.Text ?? "migrationBuilder";
            // SQLite has no online index build, and MySQL/InnoDB builds secondary indexes online by default,
            // so for both the blocking-index rule doesn't apply.
            var providerHint = filePath.Replace('\\', '/');
            var isSqlite = providerHint.Contains("sqlite", StringComparison.OrdinalIgnoreCase)
                           || providerHint.Contains("mysql", StringComparison.OrdinalIgnoreCase)
                           || content.Contains("\"Sqlite:", StringComparison.Ordinal)
                           || content.Contains("\"MySql:", StringComparison.Ordinal);
            ExtractUpOperations(upMethod, builderParam, lines, operations, isSqlite);
        }

        var (hasDownOps, downThrowsNotSupported) = InspectDownMethod(downMethod);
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
            FileLevelSuppressedRules: fileSuppressed);
    }

    private static bool IsMigrationClass(ClassDeclarationSyntax cls)
    {
        if (cls.BaseList is null)
        {
            return false;
        }

        // Must have a lifecycle method taking MigrationBuilder so we don't collide with FluentMigrator.
        var hasBuilderMethod = cls.Members
            .OfType<MethodDeclarationSyntax>()
            .Any(m => m.ParameterList.Parameters.Count == 1
                      && m.ParameterList.Parameters[0].Type?.ToString().Contains("MigrationBuilder", StringComparison.Ordinal) == true);

        if (!hasBuilderMethod)
        {
            return false;
        }

        foreach (var baseType in cls.BaseList.Types)
        {
            var typeText = baseType.Type.ToString();
            if (typeText.Equals("Migration", StringComparison.Ordinal)
                || typeText.EndsWith(".Migration", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static MethodDeclarationSyntax? FindLifecycleMethod(ClassDeclarationSyntax cls, string methodName)
    {
        return cls.Members
            .OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(m => m.Identifier.Text.Equals(methodName, StringComparison.Ordinal)
                                 && m.ParameterList.Parameters.Count == 1);
    }

    private static void ExtractUpOperations(
        MethodDeclarationSyntax upMethod,
        string builderParam,
        string[] sourceLines,
        List<MigrationOperation> operations,
        bool isSqlite)
    {
        foreach (var invocation in upMethod.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
            {
                continue;
            }

            var targetName = memberAccess.Expression.ToString();
            if (!targetName.Equals(builderParam, StringComparison.Ordinal))
            {
                continue;
            }

            var methodName = GetSimpleMethodName(memberAccess.Name);
            var line = GetOneBasedLine(invocation);
            var suppressed = SuppressionParser.ExtractLineSuppressions(sourceLines, line);
            var args = invocation.ArgumentList.Arguments;

            switch (methodName)
            {
                case "DropColumn":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DropColumn,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 1),
                        Column: GetStringArg(args, "name", positionalIndex: 0),
                        SuppressedRules: suppressed));
                    break;

                case "DropTable":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DropTable,
                        LineNumber: line,
                        Table: GetStringArg(args, "name", positionalIndex: 0),
                        SuppressedRules: suppressed));
                    break;

                case "AddColumn":
                {
                    var isNullable = GetBoolArg(args, "nullable") ?? false;
                    var hasDefault = HasNonNullArg(args, "defaultValue")
                                     || HasNonNullArg(args, "defaultValueSql")
                                     || HasNonNullArg(args, "computedColumnSql");
                    var (defaultExpr, defaultIsSql) = DefaultOf(args);

                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AddColumn,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 1),
                        Column: GetStringArg(args, "name", positionalIndex: 0),
                        IsNullable: isNullable,
                        HasDefaultValue: hasDefault,
                        ColumnType: GetStringArg(args, "type") ?? GetGenericTypeArg(memberAccess.Name),
                        SuppressedRules: suppressed,
                        DefaultExpression: defaultExpr,
                        DefaultIsSql: defaultIsSql,
                        IsGenerated: (HasNonNullArg(args, "computedColumnSql") && GetBoolArg(args, "stored") == true)
                                     || HasIdentityAnnotation(invocation)));
                    break;
                }

                case "AlterColumn":
                {
                    var isNullable = GetBoolArg(args, "nullable");
                    var hasDefault = HasNonNullArg(args, "defaultValue") || HasNonNullArg(args, "defaultValueSql");
                    var (defaultExpr, defaultIsSql) = DefaultOf(args);

                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AlterColumn,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 1),
                        Column: GetStringArg(args, "name", positionalIndex: 0),
                        IsNullable: isNullable,
                        HasDefaultValue: hasDefault,
                        ColumnType: GetStringArg(args, "type") ?? GetGenericTypeArg(memberAccess.Name),
                        SuppressedRules: suppressed,
                        DefaultExpression: defaultExpr,
                        DefaultIsSql: defaultIsSql,
                        // A collation change rewrites indexes, so only a same-collation type change can be a pure widening.
                        OldColumnType: GetStringArg(args, "collation") == GetStringArg(args, "oldCollation") ? GetStringArg(args, "oldType") : null,
                        OldIsNullable: GetBoolArg(args, "oldNullable")));
                    break;
                }

                case "RenameColumn":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.RenameColumn,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 1),
                        Column: GetStringArg(args, "name", positionalIndex: 0),
                        NewName: GetStringArg(args, "newName", positionalIndex: 2),
                        SuppressedRules: suppressed));
                    break;

                case "RenameTable":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.RenameTable,
                        LineNumber: line,
                        Table: GetStringArg(args, "name", positionalIndex: 0),
                        NewName: GetStringArg(args, "newName", positionalIndex: 2),
                        SuppressedRules: suppressed));
                    break;

                case "CreateTable":
                {
                    var tableName = GetStringArg(args, "name", positionalIndex: 0);
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.CreateTable,
                        LineNumber: line,
                        Table: tableName,
                        SuppressedRules: suppressed));

                    ExtractNestedCreateTableForeignKeys(invocation, tableName, sourceLines, operations);
                    break;
                }

                case "CreateIndex":
                {
                    var cols = GetColumnsListArg(args, singleName: "column", multiName: "columns");
                    var isUnique = GetBoolArg(args, "unique") ?? false;
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.CreateIndex,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 1),
                        Columns: cols,
                        IsUnique: isUnique,
                        IsConcurrent: isSqlite ? null : HasOnlineIndexAnnotation(invocation),
                        SuppressedRules: suppressed));
                    break;
                }

                case "AddUniqueConstraint":
                {
                    var cols = GetColumnsListArg(args, singleName: "column", multiName: "columns");
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AddUniqueConstraint,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 1),
                        Column: GetStringArg(args, "name", positionalIndex: 0),
                        Columns: cols,
                        IsUnique: true,
                        ConstraintKind: "UniqueConstraint",
                        SuppressedRules: suppressed));
                    break;
                }

                case "DropPrimaryKey":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DropConstraint,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 1),
                        Column: GetStringArg(args, "name", positionalIndex: 0),
                        ConstraintKind: "PrimaryKey",
                        SuppressedRules: suppressed));
                    break;

                case "DropUniqueConstraint":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DropConstraint,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 1),
                        Column: GetStringArg(args, "name", positionalIndex: 0),
                        ConstraintKind: "UniqueConstraint",
                        SuppressedRules: suppressed));
                    break;

                case "AddForeignKey":
                {
                    var cols = GetColumnsListArg(args, singleName: "column", multiName: "columns");
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AddForeignKey,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 1),
                        ReferencedTable: GetStringArg(args, "principalTable"),
                        Columns: cols,
                        SuppressedRules: suppressed));
                    break;
                }

                case "InsertData":
                case "UpdateData":
                case "DeleteData":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DataBackfill,
                        LineNumber: line,
                        Table: GetStringArg(args, "table", positionalIndex: 0),
                        SuppressedRules: suppressed));
                    break;

                case "Sql":
                {
                    var sqlText = GetStringArg(args, "sql", positionalIndex: 0);
                    SqlStatementExtractor.ExtractFromSqlSnippet(sqlText, line, suppressed, operations, preserveRawSqlOperation: true);
                    break;
                }
            }
        }
    }

    private static void ExtractNestedCreateTableForeignKeys(
        InvocationExpressionSyntax createTableCall,
        string? tableName,
        string[] sourceLines,
        List<MigrationOperation> operations)
    {
        foreach (var nestedCall in createTableCall.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (nestedCall.Expression is not MemberAccessExpressionSyntax ma
                || !GetSimpleMethodName(ma.Name).Equals("ForeignKey", StringComparison.Ordinal))
            {
                continue;
            }

            var line = GetOneBasedLine(nestedCall);
            var suppressed = SuppressionParser.ExtractLineSuppressions(sourceLines, line);
            var args = nestedCall.ArgumentList.Arguments;
            var cols = ExtractLambdaOrStringColumns(args);

            operations.Add(new MigrationOperation(
                Kind: OperationKind.AddForeignKey,
                LineNumber: line,
                Table: tableName,
                ReferencedTable: GetStringArg(args, "principalTable"),
                Columns: cols,
                SuppressedRules: suppressed));
        }
    }

    private static (bool HasOperations, bool ThrowsNotSupported) InspectDownMethod(MethodDeclarationSyntax? downMethod)
    {
        if (downMethod is null)
        {
            return (false, false);
        }

        var throwsNotSupported = downMethod.DescendantNodes()
            .OfType<ThrowStatementSyntax>()
            .Any(t => t.ToString().Contains("NotSupportedException", StringComparison.Ordinal))
            || downMethod.DescendantNodes()
                .OfType<ThrowExpressionSyntax>()
                .Any(t => t.ToString().Contains("NotSupportedException", StringComparison.Ordinal));

        var builderParam = downMethod.ParameterList.Parameters.FirstOrDefault()?.Identifier.Text ?? "migrationBuilder";
        var hasInvocations = downMethod.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Any(inv => inv.Expression is MemberAccessExpressionSyntax ma
                        && ma.Expression.ToString().Equals(builderParam, StringComparison.Ordinal));

        return (hasInvocations, throwsNotSupported);
    }

    private static string GetSimpleMethodName(SimpleNameSyntax nameSyntax)
        => nameSyntax is GenericNameSyntax g ? g.Identifier.Text : nameSyntax.Identifier.Text;

    private static string? GetGenericTypeArg(SimpleNameSyntax nameSyntax)
        => nameSyntax is GenericNameSyntax g && g.TypeArgumentList.Arguments.Count > 0
            ? g.TypeArgumentList.Arguments[0].ToString()
            : null;

    internal static ArgumentSyntax? FindArg(SeparatedSyntaxList<ArgumentSyntax> args, string name, int? positionalIndex = null)
    {
        var named = args.FirstOrDefault(a =>
            a.NameColon is not null
            && a.NameColon.Name.Identifier.Text.Equals(name, StringComparison.Ordinal));

        if (named is not null)
        {
            return named;
        }

        if (positionalIndex is int idx && idx < args.Count && args[idx].NameColon is null)
        {
            var allPositionalUpToIdx = true;
            for (var i = 0; i <= idx; i++)
            {
                if (args[i].NameColon is not null)
                {
                    allPositionalUpToIdx = false;
                    break;
                }
            }

            if (allPositionalUpToIdx)
            {
                return args[idx];
            }
        }

        return null;
    }

    internal static string? GetStringArg(SeparatedSyntaxList<ArgumentSyntax> args, string name, int? positionalIndex = null)
    {
        var arg = FindArg(args, name, positionalIndex);
        return arg is null ? null : ExtractStringValue(arg.Expression);
    }

    private static bool? GetBoolArg(SeparatedSyntaxList<ArgumentSyntax> args, string name)
    {
        var arg = FindArg(args, name);
        if (arg is null)
        {
            return null;
        }

        return arg.Expression switch
        {
            LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.TrueLiteralExpression) => true,
            LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.FalseLiteralExpression) => false,
            _ => null
        };
    }

    private static bool HasNonNullArg(SeparatedSyntaxList<ArgumentSyntax> args, string name)
    {
        var arg = FindArg(args, name);
        if (arg is null)
        {
            return false;
        }

        return arg.Expression is not LiteralExpressionSyntax lit || !lit.IsKind(SyntaxKind.NullLiteralExpression);
    }

    private static IReadOnlyList<string> GetColumnsListArg(
        SeparatedSyntaxList<ArgumentSyntax> args,
        string singleName,
        string multiName)
    {
        var single = GetStringArg(args, singleName);
        if (!string.IsNullOrWhiteSpace(single))
        {
            return [single];
        }

        var multiArg = FindArg(args, multiName);
        if (multiArg is null)
        {
            return [];
        }

        return multiArg.Expression.DescendantNodesAndSelf()
            .OfType<LiteralExpressionSyntax>()
            .Where(l => l.IsKind(SyntaxKind.StringLiteralExpression))
            .Select(l => l.Token.ValueText)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static IReadOnlyList<string> ExtractLambdaOrStringColumns(SeparatedSyntaxList<ArgumentSyntax> args)
    {
        var strCols = GetColumnsListArg(args, "column", "columns");
        if (strCols.Count > 0)
        {
            return strCols;
        }

        var lambdaArg = FindArg(args, "column") ?? FindArg(args, "columns");
        if (lambdaArg?.Expression is not LambdaExpressionSyntax lambda)
        {
            return [];
        }

        return lambda.Body.DescendantNodesAndSelf()
            .OfType<MemberAccessExpressionSyntax>()
            .Select(ma => ma.Name.Identifier.Text)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    internal static string? ExtractStringValue(ExpressionSyntax expr)
    {
        return expr switch
        {
            LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression) => lit.Token.ValueText,
            LiteralExpressionSyntax lit when lit.Token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)
                                             || lit.Token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) => lit.Token.ValueText,
            InterpolatedStringExpressionSyntax interp => string.Concat(interp.Contents.Select(c => c.ToString())),
            _ => null
        };
    }

    /// <summary>
    /// EF Core marks a non-blocking index build with a chained annotation, e.g.
    /// <c>migrationBuilder.CreateIndex(...).Annotation("Npgsql:CreatedConcurrently", true)</c>
    /// or <c>.Annotation("SqlServer:Online", true)</c>.
    /// </summary>
    private static bool HasOnlineIndexAnnotation(InvocationExpressionSyntax createIndexCall)
    {
        SyntaxNode current = createIndexCall;
        while (current.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax chained } member)
        {
            if (GetSimpleMethodName(member.Name) == "Annotation"
                && chained.ArgumentList.Arguments is [var key, var value, ..]
                && key.Expression is LiteralExpressionSyntax { Token.ValueText: "Npgsql:CreatedConcurrently" or "SqlServer:Online" }
                && value.Expression.IsKind(SyntaxKind.TrueLiteralExpression))
            {
                return true;
            }

            current = chained;
        }

        return false;
    }

    /// <summary><c>defaultValueSql</c> is SQL the database evaluates; <c>defaultValue</c> is a literal EF writes out.</summary>
    private static (string? Expression, bool IsSql) DefaultOf(SeparatedSyntaxList<ArgumentSyntax> args)
    {
        if (HasNonNullArg(args, "defaultValueSql"))
        {
            return (GetStringArg(args, "defaultValueSql"), true);
        }

        return HasNonNullArg(args, "defaultValue") ? (FindArg(args, "defaultValue")!.Expression.ToString(), false) : (null, false);
    }

    /// <summary>
    /// An identity or serial column, e.g. <c>.Annotation("Npgsql:ValueGenerationStrategy",
    /// NpgsqlValueGenerationStrategy.IdentityByDefaultColumn)</c> or <c>.Annotation("SqlServer:Identity", "1, 1")</c>.
    /// </summary>
    private static bool HasIdentityAnnotation(InvocationExpressionSyntax call)
    {
        SyntaxNode current = call;
        while (current.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax chained } member)
        {
            if (GetSimpleMethodName(member.Name) == "Annotation"
                && chained.ArgumentList.Arguments is [var key, var value, ..]
                && key.Expression is LiteralExpressionSyntax { Token.ValueText: var name })
            {
                if (name == "SqlServer:Identity"
                    || (name is "Npgsql:ValueGenerationStrategy" or "MySql:ValueGenerationStrategy"
                        && Regex.IsMatch(value.Expression.ToString(), @"Identity|Serial")))
                {
                    return true;
                }
            }

            current = chained;
        }

        return false;
    }

    internal static int GetOneBasedLine(SyntaxNode node)
        => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
}
