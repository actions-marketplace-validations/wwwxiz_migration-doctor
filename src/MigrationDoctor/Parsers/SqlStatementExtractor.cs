using System.Text;
using System.Text.RegularExpressions;
using MigrationDoctor.Models;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Line-accurate SQL DDL/DML statement extractor shared by standalone <c>.sql</c> migration files
/// (Prisma, Drizzle, Goose, golang-migrate, DbUp) and embedded raw SQL calls across C#, TS, Python, and Go.
/// </summary>
internal static partial class SqlStatementExtractor
{
    private const string Ident = @"(?:""[^""]+""|\[[^\]]+\]|`[^`]+`|[A-Za-z0-9_\.]+)";

    [GeneratedRegex($@"^\s*DROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?<table>{Ident})", RegexOptions.IgnoreCase)]
    private static partial Regex DropTableRegex();

    [GeneratedRegex($@"^\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>{Ident})\s+DROP\s+COLUMN\s+(?:IF\s+EXISTS\s+)?(?<col>{Ident})", RegexOptions.IgnoreCase)]
    private static partial Regex AlterDropColumnRegex();

    [GeneratedRegex($@"^\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>{Ident})\s+ADD\s+(?:COLUMN\s+)?(?:IF\s+NOT\s+EXISTS\s+)?(?<col>{Ident})\s+(?<rest>[\s\S]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex AlterAddColumnRegex();

    [GeneratedRegex($@"^\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>{Ident})\s+(?:ALTER\s+COLUMN|MODIFY\s+COLUMN|MODIFY)\s+(?<col>{Ident})\s+(?<rest>[\s\S]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex AlterColumnRegex();

    [GeneratedRegex($@"^\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>{Ident})\s+RENAME\s+COLUMN\s+(?<old>{Ident})\s+TO\s+(?<new>{Ident})", RegexOptions.IgnoreCase)]
    private static partial Regex RenameColumnRegex();

    [GeneratedRegex($@"^\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>{Ident})\s+RENAME\s+TO\s+(?<new>{Ident})", RegexOptions.IgnoreCase)]
    private static partial Regex RenameTableRegex();

    [GeneratedRegex($@"^\s*CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?<table>{Ident})\s*\((?<body>[\s\S]*)\)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateTableRegex();

    [GeneratedRegex($@"^\s*CREATE\s+(?<unique>UNIQUE\s+)?(?:NONCLUSTERED\s+|CLUSTERED\s+)?INDEX\s+(?<conc>CONCURRENTLY\s+)?(?:IF\s+NOT\s+EXISTS\s+)?(?<name>{Ident})\s+ON\s+(?:ONLY\s+)?(?<table>{Ident})(?:\s+USING\s+[A-Za-z0-9_]+)?\s*\((?<cols>[^\)]+)\)(?<tail>[\s\S]*)$", RegexOptions.IgnoreCase)]
    private static partial Regex CreateIndexRegex();

    [GeneratedRegex($@"^\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>{Ident})\s+ADD\s+(?:CONSTRAINT\s+{Ident}\s+)?FOREIGN\s+KEY\s*\((?<cols>[^\)]+)\)\s*REFERENCES\s+(?<ref>{Ident})", RegexOptions.IgnoreCase)]
    private static partial Regex AlterAddFkRegex();

    [GeneratedRegex($@"FOREIGN\s+KEY\s*\((?<cols>[^\)]+)\)\s*REFERENCES\s+(?<ref>{Ident})", RegexOptions.IgnoreCase)]
    private static partial Regex InlineTableFkRegex();

    [GeneratedRegex($@"^\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>{Ident})\s+ADD\s+(?:CONSTRAINT\s+(?<name>{Ident})\s+)?UNIQUE\s*\((?<cols>[^\)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex AlterAddUniqueRegex();

    [GeneratedRegex($@"^\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>{Ident})\s+DROP\s+(?:CONSTRAINT\s+(?:IF\s+EXISTS\s+)?(?<name>{Ident})|PRIMARY\s+KEY)", RegexOptions.IgnoreCase)]
    private static partial Regex AlterDropConstraintRegex();

    [GeneratedRegex($@"^\s*(?:UPDATE\s+(?<table>{Ident})|INSERT\s+INTO\s+(?<table>{Ident})|DELETE\s+FROM\s+(?<table>{Ident}))", RegexOptions.IgnoreCase)]
    private static partial Regex DmlStatementRegex();

    [GeneratedRegex(@"^\s*TRUNCATE\s+(?:TABLE\s+)?", RegexOptions.IgnoreCase)]
    private static partial Regex TruncateRegex();

    [GeneratedRegex($@"^(?<head>\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{Ident})\s+(?<actions>[\s\S]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex AlterTableHeadRegex();

    public static void ExtractFromSqlDocument(
        string[] fullFileLines,
        int startOneBasedLine,
        int endOneBasedLineInclusive,
        List<MigrationOperation> operations)
    {
        foreach (var (statement, stmtLine) in SplitStatements(fullFileLines, startOneBasedLine, endOneBasedLineInclusive))
        {
            var suppressed = SuppressionParser.ExtractLineSuppressions(fullFileLines, stmtLine);
            ParseSingleStatement(statement, stmtLine, suppressed, operations, embeddedInCode: false);
        }
    }

    public static void ExtractFromSqlSnippet(
        string? sqlText,
        int baseOneBasedLine,
        HashSet<string> suppressed,
        List<MigrationOperation> operations,
        bool preserveRawSqlOperation)
    {
        if (string.IsNullOrWhiteSpace(sqlText))
        {
            return;
        }

        if (preserveRawSqlOperation)
        {
            operations.Add(new MigrationOperation(
                Kind: OperationKind.RawSql,
                LineNumber: baseOneBasedLine,
                RawSql: sqlText,
                SuppressedRules: suppressed));
        }

        var snippetLines = sqlText.Split('\n');
        foreach (var (statement, relLine) in SplitStatements(snippetLines, 1, snippetLines.Length))
        {
            var actualLine = baseOneBasedLine + (relLine - 1);
            ParseSingleStatement(statement, actualLine, suppressed, operations, embeddedInCode: preserveRawSqlOperation);
        }
    }

    private static void ParseSingleStatement(
        string sql,
        int lineNumber,
        HashSet<string> suppressed,
        List<MigrationOperation> operations,
        bool embeddedInCode)
    {
        // `ALTER TABLE t DROP COLUMN a, ADD COLUMN b ...` (Prisma, Drizzle, MySQL) carries several actions in one
        // statement. Analyze each clause as its own `ALTER TABLE t <clause>` so none is silently skipped.
        if (!embeddedInCode && TrySplitAlterTableClauses(sql, out var clauses))
        {
            var clauseOps = new List<MigrationOperation>();
            foreach (var (clause, lineOffset) in clauses)
            {
                ParseSingleStatement(clause, lineNumber + lineOffset, suppressed, clauseOps, embeddedInCode);
            }

            // `ALGORITHM=INSTANT` / `LOCK=NONE` are clauses of their own but apply to the whole statement.
            var hint = OnlineHintOf(sql);
            operations.AddRange(MergeAlterColumnClauses(clauseOps)
                .Select(op => hint != OnlineDdl.None && op.Kind is OperationKind.AddColumn or OperationKind.AlterColumn
                    ? op with { OnlineDdl = hint }
                    : op));
            return;
        }

        // Always extract CreateIndex & DataBackfill even when embedded in code so MD009, MD011, MD012 work on .Sql(...)!
        var idxMatch = CreateIndexRegex().Match(sql);
        if (idxMatch.Success)
        {
            var isUnique = !string.IsNullOrWhiteSpace(idxMatch.Groups["unique"].Value);
            var hasConcurrently = !string.IsNullOrWhiteSpace(idxMatch.Groups["conc"].Value);
            var hasOnlineOn = Regex.IsMatch(idxMatch.Groups["tail"].Value, @"ONLINE\s*=\s*ON", RegexOptions.IgnoreCase);

            operations.Add(new MigrationOperation(
                Kind: OperationKind.CreateIndex,
                LineNumber: lineNumber,
                Table: CleanIdentifier(idxMatch.Groups["table"].Value),
                Column: CleanIdentifier(idxMatch.Groups["name"].Value),
                Columns: ParseColumnList(idxMatch.Groups["cols"].Value),
                IsUnique: isUnique,
                IsConcurrent: hasConcurrently || hasOnlineOn,
                SuppressedRules: suppressed));
            return;
        }

        var dmlMatch = DmlStatementRegex().Match(sql);
        if (dmlMatch.Success)
        {
            var table = CleanIdentifier(dmlMatch.Groups["table"].Value);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.DataBackfill,
                LineNumber: lineNumber,
                Table: table,
                SuppressedRules: suppressed));

            if (!embeddedInCode && !Regex.IsMatch(sql, @"\bWHERE\b", RegexOptions.IgnoreCase)
                && (sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                    || sql.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)))
            {
                operations.Add(new MigrationOperation(
                    Kind: OperationKind.RawSql,
                    LineNumber: lineNumber,
                    RawSql: sql,
                    SuppressedRules: suppressed));
            }

            return;
        }

        if (embeddedInCode)
        {
            // Destructive DDL inside embedded .Sql("...") is already handled by MD006 on the RawSql operation.
            return;
        }

        if (TruncateRegex().IsMatch(sql))
        {
            operations.Add(new MigrationOperation(
                Kind: OperationKind.RawSql,
                LineNumber: lineNumber,
                RawSql: sql,
                SuppressedRules: suppressed));
            return;
        }

        var dropTableMatch = DropTableRegex().Match(sql);
        if (dropTableMatch.Success)
        {
            operations.Add(new MigrationOperation(
                Kind: OperationKind.DropTable,
                LineNumber: lineNumber,
                Table: CleanIdentifier(dropTableMatch.Groups["table"].Value),
                SuppressedRules: suppressed));
            return;
        }

        var dropColMatch = AlterDropColumnRegex().Match(sql);
        if (dropColMatch.Success)
        {
            operations.Add(new MigrationOperation(
                Kind: OperationKind.DropColumn,
                LineNumber: lineNumber,
                Table: CleanIdentifier(dropColMatch.Groups["table"].Value),
                Column: CleanIdentifier(dropColMatch.Groups["col"].Value),
                SuppressedRules: suppressed));
            return;
        }

        var fkMatch = AlterAddFkRegex().Match(sql);
        if (fkMatch.Success)
        {
            operations.Add(new MigrationOperation(
                Kind: OperationKind.AddForeignKey,
                LineNumber: lineNumber,
                Table: CleanIdentifier(fkMatch.Groups["table"].Value),
                ReferencedTable: CleanIdentifier(fkMatch.Groups["ref"].Value),
                Columns: ParseColumnList(fkMatch.Groups["cols"].Value),
                SuppressedRules: suppressed));
            return;
        }

        var uniqueMatch = AlterAddUniqueRegex().Match(sql);
        if (uniqueMatch.Success)
        {
            operations.Add(new MigrationOperation(
                Kind: OperationKind.AddUniqueConstraint,
                LineNumber: lineNumber,
                Table: CleanIdentifier(uniqueMatch.Groups["table"].Value),
                Column: CleanIdentifier(uniqueMatch.Groups["name"].Value),
                Columns: ParseColumnList(uniqueMatch.Groups["cols"].Value),
                IsUnique: true,
                ConstraintKind: "UniqueConstraint",
                SuppressedRules: suppressed));
            return;
        }

        var dropConstraintMatch = AlterDropConstraintRegex().Match(sql);
        if (dropConstraintMatch.Success)
        {
            var isPk = Regex.IsMatch(sql, @"DROP\s+PRIMARY\s+KEY", RegexOptions.IgnoreCase);
            var constraintName = CleanIdentifier(dropConstraintMatch.Groups["name"].Value);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.DropConstraint,
                LineNumber: lineNumber,
                Table: CleanIdentifier(dropConstraintMatch.Groups["table"].Value),
                Column: constraintName,
                ConstraintKind: isPk ? ConstraintKinds.PrimaryKey : ConstraintKinds.FromName(constraintName),
                SuppressedRules: suppressed));
            return;
        }

        var renameColMatch = RenameColumnRegex().Match(sql);
        if (renameColMatch.Success)
        {
            operations.Add(new MigrationOperation(
                Kind: OperationKind.RenameColumn,
                LineNumber: lineNumber,
                Table: CleanIdentifier(renameColMatch.Groups["table"].Value),
                Column: CleanIdentifier(renameColMatch.Groups["old"].Value),
                NewName: CleanIdentifier(renameColMatch.Groups["new"].Value),
                SuppressedRules: suppressed));
            return;
        }

        var renameTableMatch = RenameTableRegex().Match(sql);
        if (renameTableMatch.Success)
        {
            operations.Add(new MigrationOperation(
                Kind: OperationKind.RenameTable,
                LineNumber: lineNumber,
                Table: CleanIdentifier(renameTableMatch.Groups["table"].Value),
                NewName: CleanIdentifier(renameTableMatch.Groups["new"].Value),
                SuppressedRules: suppressed));
            return;
        }

        // Note: check ADD CONSTRAINT before ADD [COLUMN] so `ALTER TABLE x ADD CONSTRAINT ...` doesn't match AddColumn!
        if (!Regex.IsMatch(sql, @"^\s*ALTER\s+TABLE\s+[\s\S]+?\bADD\s+CONSTRAINT\b", RegexOptions.IgnoreCase))
        {
            var addColMatch = AlterAddColumnRegex().Match(sql);
            if (addColMatch.Success)
            {
                var rest = addColMatch.Groups["rest"].Value;
                var isNotNull = Regex.IsMatch(rest, @"\bNOT\s+NULL\b", RegexOptions.IgnoreCase);
                var hasDefault = Regex.IsMatch(rest, @"\bDEFAULT\b|\bGENERATED\s+ALWAYS\b", RegexOptions.IgnoreCase);

                operations.Add(new MigrationOperation(
                    Kind: OperationKind.AddColumn,
                    LineNumber: lineNumber,
                    Table: CleanIdentifier(addColMatch.Groups["table"].Value),
                    Column: CleanIdentifier(addColMatch.Groups["col"].Value),
                    IsNullable: !isNotNull,
                    HasDefaultValue: hasDefault,
                    SuppressedRules: suppressed,
                    DefaultExpression: ExtractDefaultExpression(rest),
                    DefaultIsSql: true,
                    IsGenerated: GeneratedColumnRegex().IsMatch(rest),
                    OnlineDdl: OnlineHintOf(sql)));
                return;
            }
        }

        var alterColMatch = AlterColumnRegex().Match(sql);
        if (alterColMatch.Success)
        {
            var rest = alterColMatch.Groups["rest"].Value;
            bool? isNullable = Regex.IsMatch(rest, @"\bSET\s+NOT\s+NULL\b|\bNOT\s+NULL\b", RegexOptions.IgnoreCase)
                ? false
                : Regex.IsMatch(rest, @"\bDROP\s+NOT\s+NULL\b", RegexOptions.IgnoreCase)
                    ? true
                    : null;

            operations.Add(new MigrationOperation(
                Kind: OperationKind.AlterColumn,
                LineNumber: lineNumber,
                Table: CleanIdentifier(alterColMatch.Groups["table"].Value),
                Column: CleanIdentifier(alterColMatch.Groups["col"].Value),
                IsNullable: isNullable,
                SuppressedRules: suppressed,
                OnlineDdl: OnlineHintOf(sql)));
            return;
        }

        var createTableMatch = CreateTableRegex().Match(sql);
        if (createTableMatch.Success)
        {
            var tableName = CleanIdentifier(createTableMatch.Groups["table"].Value);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.CreateTable,
                LineNumber: lineNumber,
                Table: tableName,
                SuppressedRules: suppressed));

            var body = createTableMatch.Groups["body"].Value;
            foreach (Match inlineFk in InlineTableFkRegex().Matches(body))
            {
                operations.Add(new MigrationOperation(
                    Kind: OperationKind.AddForeignKey,
                    LineNumber: lineNumber,
                    Table: tableName,
                    ReferencedTable: CleanIdentifier(inlineFk.Groups["ref"].Value),
                    Columns: ParseColumnList(inlineFk.Groups["cols"].Value),
                    SuppressedRules: suppressed));
            }
        }
    }

    private static IEnumerable<(string Statement, int StartOneBasedLine)> SplitStatements(
        string[] lines,
        int startOneBasedLine,
        int endOneBasedLineInclusive)
    {
        var sb = new StringBuilder();
        var stmtStartLine = -1;
        var inBlockComment = false;
        var maxIdx = Math.Min(lines.Length, endOneBasedLineInclusive);

        for (var i = Math.Max(0, startOneBasedLine - 1); i < maxIdx; i++)
        {
            var line = lines[i];
            var oneBased = i + 1;

            var cleanedLine = StripLineComments(line, ref inBlockComment);
            if (string.IsNullOrWhiteSpace(cleanedLine))
            {
                // Keep one '\n' per source line inside a statement so clause line numbers can be recovered.
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                continue;
            }

            // SQL Server GO batch separator
            if (cleanedLine.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                if (sb.Length > 0 && !string.IsNullOrWhiteSpace(sb.ToString()))
                {
                    yield return (sb.ToString().Trim(), stmtStartLine);
                    sb.Clear();
                    stmtStartLine = -1;
                }

                continue;
            }

            var parts = SplitOutsideQuotes(cleanedLine, ';');
            for (var p = 0; p < parts.Count; p++)
            {
                var part = parts[p];
                if (!string.IsNullOrWhiteSpace(part))
                {
                    if (stmtStartLine < 0)
                    {
                        stmtStartLine = oneBased;
                    }

                    // Statements that end on this line are yielded below; one that continues gets the line break.
                    sb.Append(part).Append('\n');
                }

                // A semicolon occurred after parts[p] for all p < parts.Count - 1
                if (p < parts.Count - 1 && sb.Length > 0 && !string.IsNullOrWhiteSpace(sb.ToString()))
                {
                    yield return (sb.ToString().Trim(), stmtStartLine);
                    sb.Clear();
                    stmtStartLine = -1;
                }
            }
        }

        if (sb.Length > 0 && !string.IsNullOrWhiteSpace(sb.ToString()))
        {
            yield return (sb.ToString().Trim(), stmtStartLine < 0 ? startOneBasedLine : stmtStartLine);
        }
    }

    /// <summary>
    /// Splits a multi-action <c>ALTER TABLE</c> on top-level commas (ignoring commas inside parentheses,
    /// such as <c>NUMERIC(10,2)</c> or key column lists, and inside quotes) into one statement per action.
    /// Each clause comes with its line offset from the statement's first line.
    /// Returns false for single-action statements.
    /// </summary>
    internal static bool TrySplitAlterTableClauses(string sql, out List<(string Clause, int LineOffset)> clauses)
    {
        clauses = [];
        var match = AlterTableHeadRegex().Match(sql);
        if (!match.Success)
        {
            return false;
        }

        var head = Regex.Replace(match.Groups["head"].Value.Trim(), @"\s+", " ");
        var actions = match.Groups["actions"].Value;
        var actionsStart = match.Groups["actions"].Index;
        var parts = new List<(string Text, int Start)>();
        var sb = new StringBuilder();
        var partStart = 0;
        var depth = 0;
        char? quote = null;

        for (var i = 0; i < actions.Length; i++)
        {
            var ch = actions[i];
            if (quote is not null)
            {
                if (ch == quote || (quote == '[' && ch == ']'))
                {
                    quote = null;
                }

                sb.Append(ch);
                continue;
            }

            switch (ch)
            {
                case '\'' or '"' or '`' or '[':
                    quote = ch;
                    sb.Append(ch);
                    break;
                case '(':
                    depth++;
                    sb.Append(ch);
                    break;
                case ')':
                    depth = Math.Max(0, depth - 1);
                    sb.Append(ch);
                    break;
                case ',' when depth == 0:
                    parts.Add((sb.ToString(), partStart));
                    sb.Clear();
                    partStart = i + 1;
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        parts.Add((sb.ToString(), partStart));
        var nonEmpty = parts.Where(p => !string.IsNullOrWhiteSpace(p.Text)).ToList();
        if (nonEmpty.Count < 2)
        {
            return false;
        }

        foreach (var (text, start) in nonEmpty)
        {
            var leading = text.Length - text.TrimStart().Length;
            var clauseStartInSql = actionsStart + start + leading;
            var lineOffset = sql.AsSpan(0, clauseStartInSql).Count('\n');
            clauses.Add(($"{head} {text.Trim()}", lineOffset));
        }

        return true;
    }

    /// <summary>
    /// Prisma and Drizzle emit several <c>ALTER COLUMN</c> clauses for the same column in one statement
    /// (<c>SET DEFAULT 0, SET DATA TYPE ...</c>). Report the column once, at its first clause, and keep a
    /// NOT NULL tightening from any of its clauses.
    /// </summary>
    [GeneratedRegex(@"\bGENERATED\s+(?:ALWAYS|BY\s+DEFAULT)\s+AS\s+IDENTITY\b|\bGENERATED\s+ALWAYS\s+AS\s*\([\s\S]*\)\s*STORED\b|^\s*(?:SMALL|BIG)?SERIAL\b|^\s*SERIAL[248]\b", RegexOptions.IgnoreCase)]
    private static partial Regex GeneratedColumnRegex();

    [GeneratedRegex(@"\bALGORITHM\s*=?\s*(?<alg>INSTANT|INPLACE|COPY|DEFAULT)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AlgorithmRegex();

    [GeneratedRegex(@"\bLOCK\s*=?\s*(?<lock>NONE|SHARED|EXCLUSIVE|DEFAULT)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LockRegex();

    [GeneratedRegex(@"\bONLINE\s*=\s*ON\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlServerOnlineRegex();

    /// <summary>The online/offline hint written on an <c>ALTER TABLE</c> statement.</summary>
    internal static OnlineDdl OnlineHintOf(string sql)
    {
        if (!Regex.IsMatch(sql, @"^\s*ALTER\s+TABLE\b", RegexOptions.IgnoreCase))
        {
            return OnlineDdl.None;
        }

        var code = Regex.Replace(sql, @"'(?:[^']|'')*'", "''");
        var alg = AlgorithmRegex().Match(code) is { Success: true } a ? a.Groups["alg"].Value.ToUpperInvariant() : null;
        var lck = LockRegex().Match(code) is { Success: true } l ? l.Groups["lock"].Value.ToUpperInvariant() : null;

        if (alg == "COPY" || lck is "SHARED" or "EXCLUSIVE")
        {
            return OnlineDdl.MySqlOffline;
        }

        if (alg == "INSTANT" || (alg == "INPLACE" && lck == "NONE"))
        {
            return OnlineDdl.MySqlOnline;
        }

        return SqlServerOnlineRegex().IsMatch(code) ? OnlineDdl.SqlServerOnline : OnlineDdl.None;
    }

    /// <summary>
    /// The expression after <c>DEFAULT</c> in a column definition, up to the next constraint keyword or a
    /// top-level comma, e.g. <c>now()</c> in <c>timestamptz NOT NULL DEFAULT now() CHECK (...)</c>.
    /// </summary>
    internal static string? ExtractDefaultExpression(string columnDefinition)
    {
        var code = columnDefinition;
        var start = Regex.Match(code, @"\bDEFAULT\b\s*", RegexOptions.IgnoreCase);
        if (!start.Success)
        {
            return null;
        }

        var depth = 0;
        var inQuote = false;
        var i = start.Index + start.Length;
        var from = i;
        for (; i < code.Length; i++)
        {
            var c = code[i];
            if (c == '\'')
            {
                inQuote = !inQuote;
                continue;
            }

            if (inQuote)
            {
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
            }
            else if (depth == 0 && (c == ',' || c == ';'))
            {
                break;
            }
            else if (depth == 0 && char.IsWhiteSpace(c)
                     && Regex.IsMatch(code[i..], @"^\s+(?:NOT\s+NULL|NULL|CONSTRAINT|CHECK|REFERENCES|PRIMARY|UNIQUE|COLLATE|GENERATED|ON\s+UPDATE|COMMENT|AFTER|FIRST|ALGORITHM|LOCK|WITH)\b", RegexOptions.IgnoreCase))
            {
                break;
            }
        }

        var expr = code[from..i].Trim();
        return expr.Length == 0 ? null : expr;
    }

    private static IEnumerable<MigrationOperation> MergeAlterColumnClauses(List<MigrationOperation> clauseOps)
    {
        var firstAlterByColumn = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<MigrationOperation>();

        foreach (var op in clauseOps)
        {
            if (op.Kind != OperationKind.AlterColumn)
            {
                merged.Add(op);
                continue;
            }

            var key = $"{op.Table}.{op.Column}";
            if (firstAlterByColumn.TryGetValue(key, out var idx))
            {
                if (op.IsNullable == false)
                {
                    merged[idx] = merged[idx] with { IsNullable = false };
                }

                continue;
            }

            firstAlterByColumn[key] = merged.Count;
            merged.Add(op);
        }

        return merged;
    }

    private static string StripLineComments(string line, ref bool inBlockComment)
    {
        var sb = new StringBuilder();
        var inSingleQuote = false;

        for (var i = 0; i < line.Length; i++)
        {
            if (inBlockComment)
            {
                if (i + 1 < line.Length && line[i] == '*' && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (line[i] == '\'' && !inBlockComment)
            {
                inSingleQuote = !inSingleQuote;
                sb.Append(line[i]);
                continue;
            }

            if (!inSingleQuote && i + 1 < line.Length && line[i] == '/' && line[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (!inSingleQuote && i + 1 < line.Length && line[i] == '-' && line[i + 1] == '-')
            {
                break;
            }

            sb.Append(line[i]);
        }

        return sb.ToString();
    }

    private static List<string> SplitOutsideQuotes(string text, char delimiter)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        var inQuote = false;

        foreach (var ch in text)
        {
            if (ch == '\'')
            {
                inQuote = !inQuote;
                sb.Append(ch);
            }
            else if (ch == delimiter && !inQuote)
            {
                list.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(ch);
            }
        }

        list.Add(sb.ToString());
        return list;
    }

    internal static string? CleanIdentifier(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        // Keep last segment if schema-qualified (e.g. dbo.Users or "public"."Users" -> Users)
        var parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var last = parts[^1].Trim('"', '[', ']', '`', ' ');
        return string.IsNullOrWhiteSpace(last) ? null : last;
    }

    internal static IReadOnlyList<string> ParseColumnList(string rawCols)
    {
        return rawCols
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c =>
            {
                // Strip ASC / DESC modifiers inside index column lists
                var token = c.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)[0];
                return CleanIdentifier(token);
            })
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!)
            .ToList();
    }
}
