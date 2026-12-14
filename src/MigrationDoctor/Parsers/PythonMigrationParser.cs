using System.Text.RegularExpressions;
using MigrationDoctor.Models;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Parses Python migration files for **Alembic** (SQLAlchemy <c>from alembic import op</c>)
/// and **Django** (<c>class Migration(migrations.Migration)</c>).
/// </summary>
public sealed partial class PythonMigrationParser : IMigrationParser
{
    // Keywords that change a column's definition; existing_* keywords only describe it.
    [GeneratedRegex(@"\b(?:type_|nullable|server_default)\s*=")]
    private static partial Regex AlterColumnChangeRegex();

    private const string PyStr = @"['""]([^'""]+)['""]";

    // `name=value` (but not `a == b`) at the start of an argument marks a keyword argument.
    [GeneratedRegex(@"^[A-Za-z_]\w*\s*=(?!=)")]
    private static partial Regex KeywordArgRegex();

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

        // Merge revisions often say only "used by Alembic." and have an empty upgrade(), so down_revision counts too.
        var isAlembic = (content.Contains("alembic", StringComparison.OrdinalIgnoreCase)
                         || Regex.IsMatch(content, @"(?m)^down_revision\b"))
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
            foreach (var (callName, argsText, callOffset, strArgs) in EnumerateAlembicCalls(upgradeBody))
            {
                var line = TypeScriptMigrationParser.GetLineFromOffset(content, upgradeOffset + callOffset);
                var suppressed = SuppressionParser.ExtractLineSuppressions(lines, line);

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
                        var (defaultExpr, defaultIsSql) = AlembicServerDefault(argsText);

                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.AddColumn,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(0),
                            Column: colName,
                            IsNullable: !isNotNull,
                            HasDefaultValue: hasDefault,
                            SuppressedRules: suppressed,
                            DefaultExpression: defaultExpr,
                            DefaultIsSql: defaultIsSql,
                            IsGenerated: Regex.IsMatch(argsText, @"\b(?:sa\.)?(?:Identity|Computed)\s*\(")));
                        break;
                    }

                    case "alter_column":
                    {
                        // `new_column_name=` renames the column; any other keyword changes its definition.
                        var newName = ExtractNamedPyString(argsText, "new_column_name");
                        if (newName is not null)
                        {
                            operations.Add(new MigrationOperation(
                                Kind: OperationKind.RenameColumn,
                                LineNumber: line,
                                Table: strArgs.ElementAtOrDefault(0),
                                Column: strArgs.ElementAtOrDefault(1),
                                NewName: newName,
                                SuppressedRules: suppressed));
                        }

                        if (newName is null || AlterColumnChangeRegex().IsMatch(argsText))
                        {
                            operations.Add(new MigrationOperation(
                                Kind: OperationKind.AlterColumn,
                                LineNumber: line,
                                Table: strArgs.ElementAtOrDefault(0),
                                Column: strArgs.ElementAtOrDefault(1),
                                IsNullable: Regex.IsMatch(argsText, @"\bnullable\s*=\s*False\b") ? false : null,
                                SuppressedRules: suppressed,
                                ColumnType: KeywordValue(argsText, "type_"),
                                OldColumnType: KeywordValue(argsText, "existing_type"),
                                OldIsNullable: KeywordValue(argsText, "existing_nullable") switch { "True" => true, "False" => false, _ => null }));
                        }

                        break;
                    }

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
                    {
                        var constraintName = strArgs.ElementAtOrDefault(0);
                        var typeArg = Regex.Match(argsText, $@"\btype_\s*=\s*{PyStr}");
                        var kind = typeArg.Success
                            ? typeArg.Groups[1].Value.ToLowerInvariant() switch
                            {
                                "foreignkey" => ConstraintKinds.ForeignKey,
                                "primary" => ConstraintKinds.PrimaryKey,
                                "unique" => ConstraintKinds.UniqueConstraint,
                                "check" => ConstraintKinds.Check,
                                _ => ConstraintKinds.FromName(constraintName)
                            }
                            : ConstraintKinds.FromName(constraintName);

                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.DropConstraint,
                            LineNumber: line,
                            Table: strArgs.ElementAtOrDefault(1),
                            Column: constraintName,
                            ConstraintKind: kind,
                            SuppressedRules: suppressed));
                        break;
                    }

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
            SupportsDownRollback: true)
        {
            RevisionId = AlembicAssignmentRegex("revision").Match(content) is { Success: true } rev
                ? ExtractQuotedStrings(rev.Groups["v"].Value).FirstOrDefault()
                : null,
            Parents = AlembicAssignmentRegex("down_revision").Match(content) is { Success: true } down
                ? ExtractQuotedStrings(down.Groups["v"].Value)
                : [],
            HasBranchLabels = AlembicAssignmentRegex("branch_labels").Match(content) is { Success: true } labels
                              && labels.Groups["v"].Value.Trim() is var value && value != "None" && value.Length > 0
                              && value is not ("()" or "[]")
        };
    }

    /// <summary>
    /// A module-level Alembic assignment such as <c>down_revision = "a1"</c>, <c>down_revision: Union[str, None] = None</c>
    /// or a merge's <c>down_revision = ("a1", "b2")</c>, possibly spanning lines.
    /// </summary>
    private static Regex AlembicAssignmentRegex(string name)
        => new($@"(?m)^{name}\s*(?::[^=\n]+)?=\s*(?<v>\([^)]*\)|\[[^\]]*\]|[^\n#]+)");

    /// <summary>The <c>(app, name)</c> tuples of a Django <c>dependencies = [...]</c> or <c>replaces = [...]</c> list, as <c>app/name</c>.</summary>
    private static List<string> DjangoMigrationTuples(string content, string listName)
    {
        var start = Regex.Match(content, $@"(?m)^\s*{listName}\s*=\s*\[");
        if (!start.Success)
        {
            return [];
        }

        var depth = 0;
        var end = start.Index + start.Length - 1;
        for (; end < content.Length; end++)
        {
            if (content[end] == '[') depth++;
            else if (content[end] == ']' && --depth == 0) break;
        }

        var list = content[(start.Index + start.Length)..Math.Min(end, content.Length)];
        // Tuples may span lines and end with a trailing comma: ("app",\n "0002_name",\n).
        return Regex.Matches(list, @"\(\s*['""](?<app>[^'""]+)['""]\s*,\s*['""](?<name>[^'""]+)['""]\s*,?\s*\)")
            .Select(m => $"{m.Groups["app"].Value}/{m.Groups["name"].Value}")
            .ToList();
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
        var isNonAtomic = Regex.IsMatch(content, @"^\s*atomic\s*=\s*False\b", RegexOptions.Multiline);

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
                    // A ManyToManyField creates a separate join table, not a column on this model's table.
                    if (IsManyToManyField(argsText))
                    {
                        break;
                    }

                    var table = ExtractNamedPyString(argsText, "model_name");
                    var col = ExtractNamedPyString(argsText, "name");
                    var isNullable = Regex.IsMatch(argsText, @"\bnull\s*=\s*True\b");
                    var hasDefault = Regex.IsMatch(argsText, @"\b(?:default|db_default)\s*=(?!\s*None)");
                    var (defaultExpr, defaultIsSql) = DjangoDefault(argsText);

                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AddColumn,
                        LineNumber: line,
                        Table: table,
                        Column: col,
                        IsNullable: isNullable,
                        HasDefaultValue: hasDefault,
                        SuppressedRules: suppressed,
                        DefaultExpression: defaultExpr,
                        DefaultIsSql: defaultIsSql,
                        IsGenerated: Regex.IsMatch(argsText, @"models\.(?:Small|Big)?AutoField\s*\(|models\.GeneratedField\s*\([\s\S]*db_persist\s*=\s*True")));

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
                    // A ManyToManyField has no column; altering it never rewrites the model's table.
                    if (IsManyToManyField(argsText))
                    {
                        break;
                    }

                    // AlterField restates the whole field, so a change to `choices`, `help_text`, `verbose_name`
                    // or `validators` (no SQL at all) looks the same as a real type change.
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AlterColumn,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "model_name"),
                        Column: ExtractNamedPyString(argsText, "name"),
                        SuppressedRules: suppressed,
                        RequiresPriorState: true));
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

                case "AddConstraint" when argsText.Contains("UniqueConstraint(", StringComparison.Ordinal):
                {
                    var colsMatch = Regex.Match(argsText, @"fields\s*=\s*[\[\(](?<arr>[^\]\)]+)[\]\)]");
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.AddUniqueConstraint,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "model_name"),
                        Columns: colsMatch.Success ? ExtractQuotedStrings(colsMatch.Groups["arr"].Value) : [],
                        IsUnique: true,
                        ConstraintKind: ConstraintKinds.UniqueConstraint,
                        SuppressedRules: suppressed));
                    break;
                }

                case "RemoveConstraint":
                {
                    // The constraint's definition lives in an earlier migration, so its kind is inferred from its name.
                    var name = ExtractNamedPyString(argsText, "name");
                    operations.Add(new MigrationOperation(
                        Kind: OperationKind.DropConstraint,
                        LineNumber: line,
                        Table: ExtractNamedPyString(argsText, "model_name"),
                        Column: name,
                        ConstraintKind: ConstraintKinds.FromName(name),
                        SuppressedRules: suppressed));
                    break;
                }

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

                case "RunPython":
                    // A RunPython step usually backfills data. In an atomic migration (Django's default on
                    // PostgreSQL) it shares one transaction with the schema operations and their locks.
                    if (!isNonAtomic)
                    {
                        operations.Add(new MigrationOperation(
                            Kind: OperationKind.DataBackfill,
                            LineNumber: line,
                            SuppressedRules: suppressed));
                    }

                    break;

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
            SupportsDownRollback: hasIrreversibleRunSql)
        {
            // Dependencies and replaces stay as app/name: which app label is this app's own is settled across the
            // whole migrations folder (see MigrationGraph), since it can differ from the folder name.
            RevisionId = migrationName,
            Parents = DjangoMigrationTuples(content, "dependencies"),
            Replaces = DjangoMigrationTuples(content, "replaces")
        };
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

    [GeneratedRegex($@"with\s+op\.batch_alter_table\s*\(\s*(?:{PyStr})?[^:]*?\)\s+as\s+(?<alias>[A-Za-z_]\w*)\s*:")]
    private static partial Regex BatchAlterTableRegex();

    // Where the table name sits among positional arguments of the regular `op.*` call. Batch-mode calls
    // (`batch_op.*`) leave it out, because the table comes from the enclosing `op.batch_alter_table(...)`.
    private static int? TableArgIndex(string callName) => callName switch
    {
        "drop_column" or "add_column" or "alter_column" => 0,
        "create_index" or "drop_index" or "create_unique_constraint" or "drop_constraint" or "create_foreign_key" => 1,
        _ => null
    };

    /// <summary>
    /// Yields Alembic operations in source order: direct <c>op.*</c> calls, and calls made on the alias of a
    /// <c>with op.batch_alter_table("t") as batch_op:</c> block with the block's table inserted as an argument.
    /// </summary>
    private static IEnumerable<(string CallName, string ArgsText, int Offset, List<string?> StrArgs)> EnumerateAlembicCalls(string body)
    {
        var calls = FindPrefixedCalls(body, "op.")
            .Where(c => c.CallName != "batch_alter_table")
            .Select(c => (c.CallName, c.ArgsText, c.Offset, ExtractTopLevelPositionalStrings(c.ArgsText)))
            .ToList();

        var batchBlocks = BatchAlterTableRegex().Matches(body)
            .Select(m => (m.Index, Alias: m.Groups["alias"].Value, Table: m.Groups[1].Success ? m.Groups[1].Value : null))
            .ToList();

        foreach (var alias in batchBlocks.Select(b => b.Alias).Distinct())
        {
            foreach (var (callName, argsText, offset) in FindPrefixedCalls(body, alias + "."))
            {
                var tableIndex = TableArgIndex(callName);
                if (tableIndex is null)
                {
                    continue;
                }

                // The call belongs to the closest preceding block that uses this alias.
                var block = batchBlocks.LastOrDefault(b => b.Alias == alias && b.Index < offset);
                if (block.Alias is null)
                {
                    continue;
                }

                var strArgs = ExtractTopLevelPositionalStrings(argsText);
                while (strArgs.Count < tableIndex.Value)
                {
                    strArgs.Add(null);
                }

                strArgs.Insert(tableIndex.Value, block.Table);
                calls.Add((callName, argsText, offset, strArgs));
            }
        }

        return calls.OrderBy(c => c.Item3);
    }

    private static IEnumerable<(string CallName, string ArgsText, int Offset)> FindPrefixedCalls(string source, string prefix)
    {
        // The prefix must start a name: `op.` must not match inside `batch_op.`.
        var pattern = new Regex(@"(?<![A-Za-z0-9_])" + Regex.Escape(prefix) + @"(?<name>[A-Za-z0-9_]+)\s*\(");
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

    /// <summary>
    /// Returns the top-level positional arguments in order, keeping their positions: a string literal (or
    /// Alembic's <c>op.f("name")</c> naming wrapper) yields its value, and any other argument (<c>None</c>,
    /// <c>sa.Column(...)</c>, a variable) yields <c>null</c>. Keyword arguments are skipped.
    /// </summary>
    internal static List<string?> ExtractTopLevelPositionalStrings(string argsText)
    {
        var list = new List<string?>();
        var depth = 0;
        var start = 0;
        char? quote = null;

        for (var i = 0; i <= argsText.Length; i++)
        {
            if (i < argsText.Length && quote is not null)
            {
                if (argsText[i] == '\\')
                {
                    i++;
                }
                else if (argsText[i] == quote)
                {
                    quote = null;
                }

                continue;
            }

            if (i == argsText.Length || (argsText[i] == ',' && depth == 0))
            {
                var segment = argsText[start..i].Trim();
                start = i + 1;

                if (segment.Length == 0 || KeywordArgRegex().IsMatch(segment))
                {
                    continue;
                }

                var sm = Regex.Match(segment, $@"^(?:op\.f\s*\(\s*)?{PyStr}\s*\)?$");
                list.Add(sm.Success ? sm.Groups[1].Value : null);
                continue;
            }

            if (argsText[i] is '"' or '\'')
            {
                quote = argsText[i];
            }
            else if (argsText[i] is '(' or '[' or '{')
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

    private static bool IsManyToManyField(string argsText)
        => Regex.IsMatch(argsText, @"\bfield\s*=\s*(?:models\.)?ManyToManyField\s*\(");

    /// <summary>The source text of a keyword argument's value, e.g. <c>sa.String(length=100)</c> for <c>type_</c>.</summary>
    private static string? KeywordValue(string argsText, string name)
    {
        var m = Regex.Match(argsText, $@"(?<![\w.]){name}\s*=(?!=)\s*");
        if (!m.Success)
        {
            return null;
        }

        var depth = 0;
        char? quote = null;
        var i = m.Index + m.Length;
        for (; i < argsText.Length; i++)
        {
            var c = argsText[i];
            if (quote is not null)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = null;
                }

                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                break;
            }
        }

        var value = argsText[(m.Index + m.Length)..i].Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>
    /// Alembic <c>server_default</c>: a plain string is rendered as a quoted literal; <c>sa.text(...)</c>,
    /// <c>sa.literal_column(...)</c> and <c>sa.func.x()</c> are SQL the database evaluates.
    /// </summary>
    private static (string? Expression, bool IsSql) AlembicServerDefault(string argsText)
    {
        var value = KeywordValue(argsText, "server_default");
        if (value is null or "None")
        {
            return (null, false);
        }

        var text = Regex.Match(value, $@"^(?:\w+\.)*(?:text|literal_column)\s*\(\s*{PyStr}");
        if (text.Success)
        {
            return (text.Groups[1].Value, true);
        }

        var func = Regex.Match(value, @"^(?:\w+\.)*func\.(?<name>\w+)\s*\(");
        return func.Success ? ($"{func.Groups["name"].Value}()", true) : (value, false);
    }

    /// <summary>
    /// Django <c>default=</c> is computed once in Python and written as a literal; <c>db_default=</c> is evaluated by
    /// the database (Django 5.0+), so <c>Now()</c> and <c>RandomUUID()</c> map to their SQL.
    /// </summary>
    private static (string? Expression, bool IsSql) DjangoDefault(string argsText)
    {
        var dbDefault = KeywordValue(argsText, "db_default");
        if (dbDefault is not null and not "None")
        {
            var name = Regex.Match(dbDefault, @"^(?:[\w.]+\.)?(?<name>\w+)\s*\(").Groups["name"].Value;
            // Only Django's database functions run in the database; Decimal(0), {} or datetime(...) are Python values.
            return name switch
            {
                "Now" => ("now()", true),
                "RandomUUID" => ("gen_random_uuid()", true),
                "Random" => ("random()", true),
                "Func" or "RawSQL" => ($"{name}()", true),
                _ => (dbDefault, false)
            };
        }

        var value = KeywordValue(argsText, "default");
        return value is null or "None" ? (null, false) : (value, false);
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
