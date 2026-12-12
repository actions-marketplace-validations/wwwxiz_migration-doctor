using System.Text.RegularExpressions;
using MigrationDoctor.Models;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Parses Python migration files for **Alembic** (SQLAlchemy <c>from alembic import op</c>)
/// and **Django** (<c>class Migration(migrations.Migration)</c>).
/// </summary>
public sealed partial class PythonMigrationParser : IMigrationParser
{
    private const string PyStr = @"['""]([^'""]+)['""]";

    public string Language => "Python";
    public string Framework => "Alembic / Django";
    public IReadOnlyList<string> SupportedExtensions => [".py"];

    public bool CanParse(string filePath, string content)
    {
        var fileName = Path.GetFileName(filePath);
        if (!filePath.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("__init__.py", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("test_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var isAlembic = content.Contains("alembic", StringComparison.Ordinal)
                        && content.Contains("def upgrade(", StringComparison.Ordinal);

        var isDjango = content.Contains("migrations.Migration", StringComparison.Ordinal)
                       && content.Contains("operations", StringComparison.Ordinal);

        return isAlembic || isDjango;
    }

    public MigrationDocument? Parse(string rootDir, string filePath, string content)
    {
        var lines = content.Split('\n');
        var relativePath = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
        var migrationName = Path.GetFileNameWithoutExtension(filePath);
        var fileSuppressed = SuppressionParser.ExtractHeaderSuppressions(lines, Math.Min(lines.Length, 10));

        if (content.Contains("migrations.Migration", StringComparison.Ordinal))
        {
            return ParseDjangoMigration(filePath, relativePath, migrationName, content, lines, fileSuppressed);
        }

        return ParseAlembicMigration(filePath, relativePath, migrationName, content, lines, fileSuppressed);
    }

    private static MigrationDocument ParseAlembicMigration(
        string filePath,
        string relativePath,
        string migrationName,
        string content,
        string[] lines,
        HashSet<string> fileSuppressed)
    {
        var (upgradeBody, upgradeOffset, upgradeLine) = ExtractPythonDefBody(content, lines, "upgrade");
        var (downgradeBody, _, _) = ExtractPythonDefBody(content, lines, "downgrade");

        var operations = new List<MigrationOperation>();
        if (!string.IsNullOrWhiteSpace(upgradeBody))
        {
            foreach (var (callName, argsText, callOffset) in FindPrefixedCalls(upgradeBody, "op."))
            {
                var line = TypeScriptMigrationParser.GetLineFromOffset(content, upgradeOffset + callOffset);
                var suppressed = SuppressionParser.ExtractLineSuppressions(lines, line);
                var strArgs = ExtractTopLevelPositionalStrings(argsText);

                switch (callName)
                {
                    case "drop_column":
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.DropColumn,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(0),
                            Column: strArgs.ElementAtOrDefault(1),
                            SuppressedRules: suppressed));
                        break;

                    case "drop_table":
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.DropTable,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(0),
                            SuppressedRules: suppressed));
                        break;

                    case "add_column":
                    {
                        var colMatch = Regex.Match(argsText, $@"Column\s*\(\s*{PyStr}");
                        var colName = colMatch.Success ? colMatch.Groups[1].Value : strArgs.ElementAtOrDefault(1);
                        var isNotNull = Regex.IsMatch(argsText, @"\bnullable\s*=\s*False\b");
                        var hasDefault = Regex.IsMatch(argsText, @"\bserver_default\s*=(?!\s*None)");

                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.AddColumn,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(0),
                            Column: colName,
                            IsNullable: !isNotNull,
                            HasDefaultValue: hasDefault,
                            SuppressedRules: suppressed));
                        break;
                    }

                    case "alter_column":
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.AlterColumn,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(0),
                            Column: strArgs.ElementAtOrDefault(1),
                            IsNullable: Regex.IsMatch(argsText, @"\bnullable\s*=\s*False\b") ? false : null,
                            SuppressedRules: suppressed));
                        break;

                    case "rename_table":
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.RenameTable,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(0),
                            NewName: strArgs.ElementAtOrDefault(1),
                            SuppressedRules: suppressed));
                        break;

                    case "create_table":
                    {
                        var tableName = strArgs.ElementAtOrDefault(0);
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.CreateTable,
                            LineNumber: line,
                            Table: tableName,
                            SuppressedRules: suppressed));

                        foreach (Match fk in Regex.Matches(argsText, @"ForeignKeyConstraint\s*\(\s*\[(?<cols>[^\]]+)\]"))
                        {
                            var cols = ExtractQuotedStrings(fk.Groups["cols"].Value);
                            operations.Add(new MigrationOperation(
                                Kind: OperationKind.AddForeignKey,
                                LineNumber: line,
                                Table: tableName,
                                Columns: cols,
                                SuppressedRules: suppressed));
                        }

                        break;
                    }

                    case "create_foreign_key":
                    {
                        var bracketArrays = Regex.Matches(argsText, @"\[(?<arr>[^\]]+)\]")
                            .Select(m => ExtractQuotedStrings(m.Groups["arr"].Value))
                            .ToList();

                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.AddForeignKey,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(1),
                            ReferencedTable: strArgs.ElementAtOrDefault(2),
                            Columns: bracketArrays.FirstOrDefault() ?? [],
                            SuppressedRules: suppressed));
                        break;
                    }

                    case "create_index":
                    {
                        var colsMatch = Regex.Match(argsText, @"\[(?<arr>[^\]]+)\]");
                        var cols = colsMatch.Success ? ExtractQuotedStrings(colsMatch.Groups["arr"].Value) : [];
                        var isUnique = Regex.IsMatch(argsText, @"\bunique\s*=\s*True\b");
                        var isConcurrent = Regex.IsMatch(argsText, @"\bpostgresql_concurrently\s*=\s*True\b");

                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.CreateIndex,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(1),
                            Column: strArgs.ElementAtOrDefault(0),
                            Columns: cols,
                            IsUnique: isUnique,
                            IsConcurrent: isConcurrent,
                            SuppressedRules: suppressed));
                        break;
                    }

                    case "create_unique_constraint":
                    {
                        var colsMatch = Regex.Match(argsText, @"\[(?<arr>[^\]]+)\]");
                        var cols = colsMatch.Success ? ExtractQuotedStrings(colsMatch.Groups["arr"].Value) : [];
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.AddUniqueConstraint,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(1),
                            Column: strArgs.ElementAtOrDefault(0),
                            Columns: cols,
                            IsUnique: true,
                            ConstraintKind: "UniqueConstraint",
                            SuppressedRules: suppressed));
                        break;
                    }

                    case "drop_constraint":
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.DropConstraint,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(1),
                            Column: strArgs.ElementAtOrDefault(0),
                            ConstraintKind: "Constraint",
                            SuppressedRules: suppressed));
                        break;

                    case "execute":
                    {
                        var sql = ExtractFirstPythonSqlString(argsText);
                        SqlStatementExtractor.ExtractFromSqlSnippet(sql, line, suppressed, operations, preserveRawSqlOperation: false);
                        break;
                    }
                }
            }
        }

        var hasDownOps = !string.IsNullOrWhiteSpace(downgradeBody) && downgradeBody.Contains("op.", StringComparison.Ordinal);
        var downThrows = !string.IsNullOrWhiteSpace(downgradeBody)
                         && (downgradeBody.Contains("NotImplementedError", StringComparison.Ordinal)
                             || downgradeBody.Contains("RuntimeError", StringComparison.Ordinal));

        return new MigrationDocument(
            MigrationName: migrationName,
            Language: "Python",
            Framework: "Alembic",
            FilePath: filePath,
            RelativePath: relativePath,
            ClassLineNumber: upgradeLine,
            Operations: operations,
            HasDownOperations: hasDownOps,
            DownThrowsNotSupported: downThrows,
            FileLevelSuppressedRules: fileSuppressed,
            SupportsDownRollback: true);
    }

    private static MigrationDocument ParseDjangoMigration(
        string filePath,
        string relativePath,
        string migrationName,
        string content,
        string[] lines,
        HashSet<string> fileSuppressed)
    {
        var classMatch = Regex.Match(content, @"class\s+Migration\s*\(\s*migrations\.Migration\s*\)");
        var classLine = classMatch.Success ? TypeScriptMigrationParser.GetLineFromOffset(content, classMatch.Index) : 1;

        var operations = new List<MigrationOperation>();
        var hasIrreversibleRunSql = false;

        foreach (var (callName, argsText, callOffset) in FindPrefixedCalls(content, "migrations."))
        {
            var line = TypeScriptMigrationParser.GetLineFromOffset(content, callOffset);
            var suppressed = SuppressionParser.ExtractLineSuppressions(lines, line);

            switch (callName)
            {
                case "RemoveField":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DropColumn,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "model_name"),
                        Column: ExtractNamedPyString(argsText, "name"),
                        SuppressedRules: suppressed));
                    break;

                case "DeleteModel":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DropTable,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "name") ?? ExtractTopLevelPositionalStrings(argsText).FirstOrDefault(),
                        SuppressedRules: suppressed));
                    break;

                case "AddField":
                {
                    var table = ExtractNamedPyString(argsText, "model_name");
                    var col = ExtractNamedPyString(argsText, "name");
                    var isNullable = Regex.IsMatch(argsText, @"\bnull\s*=\s*True\b");
                    var hasDefault = Regex.IsMatch(argsText, @"\b(?:default|db_default)\s*=(?!\s*None)");

                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AddColumn,
                        LineNumber: line,
                        Table: table,
                        Column: col,
                        IsNullable: isNullable,
                        HasDefaultValue: hasDefault,
                        SuppressedRules: suppressed));

                    if (Regex.IsMatch(argsText, @"models\.ForeignKey\s*\(") && !Regex.IsMatch(argsText, @"\bdb_index\s*=\s*False\b"))
                    {
                        // Django automatically creates an index for ForeignKey unless db_index=False!
                        if (!string.IsNullOrWhiteSpace(col))
                        {
                            operations.Add(new MigrationOperation(
                                Kind: OperationKind.CreateIndex,
                                LineNumber: line,
                                Table: table,
                                Columns: [col],
                                SuppressedRules: suppressed));
                        }
                    }
                    else if (Regex.IsMatch(argsText, @"models\.ForeignKey\s*\(") && !string.IsNullOrWhiteSpace(col))
                    {
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.AddForeignKey,
                            LineNumber: line,
                            Table: table,
                            Columns: [col],
                            SuppressedRules: suppressed));
                    }

                    break;
                }

                case "AlterField":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AlterColumn,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "model_name"),
                        Column: ExtractNamedPyString(argsText, "name"),
                        SuppressedRules: suppressed));
                    break;

                case "RenameField":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.RenameColumn,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "model_name"),
                        Column: ExtractNamedPyString(argsText, "old_name"),
                        NewName: ExtractNamedPyString(argsText, "new_name"),
                        SuppressedRules: suppressed));
                    break;

                case "RenameModel":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.RenameTable,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "old_name"),
                        NewName: ExtractNamedPyString(argsText, "new_name"),
                        SuppressedRules: suppressed));
                    break;

                case "CreateModel":
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.CreateTable,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "name"),
                        SuppressedRules: suppressed));
                    break;

                case "AddIndex":
                case "AddIndexConcurrently":
                {
                    var colsMatch = Regex.Match(argsText, @"fields\s*=\s*\[(?<arr>[^\]]+)\]");
                    var cols = colsMatch.Success ? ExtractQuotedStrings(colsMatch.Groups["arr"].Value) : [];
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.CreateIndex,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "model_name"),
                        Columns: cols,
                        IsConcurrent: callName == "AddIndexConcurrently",
                        SuppressedRules: suppressed));
                    break;
                }

                case "RunSQL":
                {
                    var sql = ExtractFirstPythonSqlString(argsText);
                    SqlStatementExtractor.ExtractFromSqlSnippet(sql, line, suppressed, operations, preserveRawSqlOperation: false);
                    if (!argsText.Contains("reverse_sql", StringComparison.Ordinal))
                    {
                        hasIrreversibleRunSql = true;
                    }

                    break;
                }
            }
        }

        return new MigrationDocument(
            MigrationName: migrationName,
            Language: "Python",
            Framework: "Django",
            FilePath: filePath,
            RelativePath: relativePath,
            ClassLineNumber: classLine,
            Operations: operations,
            HasDownOperations: !hasIrreversibleRunSql,
            DownThrowsNotSupported: false,
            FileLevelSuppressedRules: fileSuppressed,
            SupportsDownRollback: hasIrreversibleRunSql);
    }

    private static (string Body, int BodyStartOffset, int DefLine) ExtractPythonDefBody(
        string content,
        string[] lines,
        string funcName)
    {
        var defMatch = Regex.Match(content, $@"(?m)^(?<indent>[ \t]*)def\s+{funcName}\s*\([^\)]*\)\s*(?:->[^:]+)?\s*:");
        if (!defMatch.Success)
        {
            return (string.Empty, 0, 1);
        }

        var defIndent = defMatch.Groups["indent"].Value.Length;
        var defLine = TypeScriptMigrationParser.GetLineFromOffset(content, defMatch.Index);
        var bodyStartIdx = content.IndexOf('\n', defMatch.Index + defMatch.Length);
        if (bodyStartIdx < 0)
        {
            return (string.Empty, 0, defLine);
        }

        bodyStartIdx++;
        var endLineIdx = lines.Length;
        for (var i = defLine; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            var currentIndent = rawLine.TakeWhile(c => c is ' ' or '\t').Count();
            if (currentIndent <= defIndent)
            {
                endLineIdx = i;
                break;
            }
        }

        // Compute character end offset from endLineIdx
        var charOffset = 0;
        for (var i = 0; i < endLineIdx && i < lines.Length; i++)
        {
            charOffset += lines[i].Length + 1;
        }

        var endOffset = Math.Min(content.Length, Math.Max(bodyStartIdx, charOffset));
        return (content[bodyStartIdx..endOffset], bodyStartIdx, defLine);
    }

    private static IEnumerable<(string CallName, string ArgsText, int Offset)> FindPrefixedCalls(string source, string prefix)
    {
        var pattern = new Regex(Regex.Escape(prefix) + @"(?<name>[A-Za-z0-9_]+)\s*\(");
        foreach (Match m in pattern.Matches(source))
        {
            var openParen = m.Index + m.Length - 1;
            var closeParen = FindMatchingParen(source, openParen);
            var args = closeParen > openParen + 1 ? source[(openParen + 1)..closeParen] : string.Empty;
            yield return (m.Groups["name"].Value, args, m.Index);
        }
    }

    private static int FindMatchingParen(string text, int openIndex)
    {
        var depth = 0;
        char quote = '\0';

        for (var i = openIndex; i < text.Length; i++)
        {
            var ch = text[i];
            if (quote != '\0')
            {
                if (ch == '\\')
                {
                    i++;
                    continue;
                }

                if (ch == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (ch is '\'' or '"')
            {
                quote = ch;
                continue;
            }

            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return text.Length;
    }

    private static List<string> ExtractTopLevelPositionalStrings(string argsText)
    {
        var list = new List<string>();
        var depth = 0;
        var start = 0;

        for (var i = 0; i <= argsText.Length; i++)
        {
            if (i == argsText.Length || (argsText[i] == ',' && depth == 0))
            {
                var segment = argsText[start..i].Trim();
                if (!segment.Contains('=') && Regex.Match(segment, $@"^{PyStr}$") is { Success: true } sm)
                {
                    list.Add(sm.Groups[1].Value);
                }

                start = i + 1;
                continue;
            }

            if (argsText[i] is '(' or '[' or '{')
            {
                depth++;
            }
            else if (argsText[i] is ')' or ']' or '}')
            {
                depth = Math.Max(0, depth - 1);
            }
        }

        return list;
    }

    private static string? ExtractNamedPyString(string argsText, string paramName)
    {
        var m = Regex.Match(argsText, $@"\b{paramName}\s*=\s*{PyStr}");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static List<string> ExtractQuotedStrings(string text)
        => Regex.Matches(text, PyStr).Select(m => m.Groups[1].Value).ToList();

    private static string? ExtractFirstPythonSqlString(string argsText)
    {
        var triple = Regex.Match(argsText, @"(?<q>""""""|''')(?<sql>[\s\S]*?)\k<q>");
        if (triple.Success)
        {
            return triple.Groups["sql"].Value;
        }

        var single = Regex.Match(argsText, PyStr);
        return single.Success ? single.Groups[1].Value : null;
    }
}
