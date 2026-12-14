using System.Text.RegularExpressions;
using MigrationDoctor.Models;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Parses TypeScript &amp; JavaScript migration files for TypeORM (<c>MigrationInterface</c> / <c>QueryRunner</c>)
/// and Knex (<c>export async function up(knex)</c> / <c>exports.up</c>).
/// </summary>
public sealed partial class TypeScriptMigrationParser : IMigrationParser
{
    private const string QStr = @"['""`]([^'""`]+)['""`]";

    public string Language => "TypeScript";
    public string Framework => "TypeORM / Knex";
    public IReadOnlyList<string> SupportedExtensions => [".ts", ".js", ".mjs", ".cjs"];

    [GeneratedRegex(@"class\s+(?<name>[A-Za-z0-9_]+)\s+implements\s+MigrationInterface")]
    private static partial Regex TypeOrmClassRegex();

    [GeneratedRegex(@"(?:public\s+)?async\s+up\s*\(|function\s+up\s*\(|exports\.up\s*=")]
    private static partial Regex UpFunctionRegex();

    [GeneratedRegex(@"(?:public\s+)?async\s+down\s*\(|function\s+down\s*\(|exports\.down\s*=")]
    private static partial Regex DownFunctionRegex();

    // TypeORM QueryRunner patterns
    [GeneratedRegex($@"queryRunner\.dropColumn\s*\(\s*{QStr}\s*,\s*{QStr}")]
    private static partial Regex TypeOrmDropColumnRegex();

    [GeneratedRegex($@"queryRunner\.dropTable\s*\(\s*{QStr}")]
    private static partial Regex TypeOrmDropTableRegex();

    [GeneratedRegex($@"queryRunner\.renameColumn\s*\(\s*{QStr}\s*,\s*{QStr}\s*,\s*{QStr}")]
    private static partial Regex TypeOrmRenameColumnRegex();

    [GeneratedRegex($@"queryRunner\.renameTable\s*\(\s*{QStr}\s*,\s*{QStr}")]
    private static partial Regex TypeOrmRenameTableRegex();

    [GeneratedRegex($@"queryRunner\.addColumn\s*\(\s*{QStr}\s*,\s*new\s+TableColumn\s*\(\s*\{{(?<body>[\s\S]*?)\}}\s*\)")]
    private static partial Regex TypeOrmAddColumnRegex();

    [GeneratedRegex($@"queryRunner\.changeColumn\s*\(\s*{QStr}\s*,\s*{QStr}")]
    private static partial Regex TypeOrmChangeColumnRegex();

    [GeneratedRegex($@"queryRunner\.createTable\s*\(\s*new\s+Table\s*\(\s*\{{[\s\S]*?name\s*:\s*{QStr}")]
    private static partial Regex TypeOrmCreateTableRegex();

    [GeneratedRegex($@"queryRunner\.createForeignKey\s*\(\s*{QStr}\s*,\s*new\s+TableForeignKey\s*\(\s*\{{(?<body>[\s\S]*?)\}}\s*\)")]
    private static partial Regex TypeOrmCreateFkRegex();

    [GeneratedRegex($@"queryRunner\.createIndex\s*\(\s*{QStr}\s*,\s*new\s+TableIndex\s*\(\s*\{{(?<body>[\s\S]*?)\}}\s*\)")]
    private static partial Regex TypeOrmCreateIndexRegex();

    [GeneratedRegex($@"queryRunner\.(?<kind>dropPrimaryKey|dropUniqueConstraint)\s*\(\s*{QStr}")]
    private static partial Regex TypeOrmDropConstraintRegex();

    [GeneratedRegex(@"queryRunner\.query\s*\(\s*(?<q>['""`])(?<sql>[\s\S]*?)\k<q>")]
    private static partial Regex TypeOrmQueryRegex();

    // Knex patterns
    [GeneratedRegex($@"knex\.schema\.(?:dropTable|dropTableIfExists)\s*\(\s*{QStr}")]
    private static partial Regex KnexDropTableRegex();

    [GeneratedRegex($@"knex\.schema\.renameTable\s*\(\s*{QStr}\s*,\s*{QStr}")]
    private static partial Regex KnexRenameTableRegex();

    [GeneratedRegex($@"knex\.schema\.(?<mode>createTable|alterTable|table)\s*\(\s*{QStr}\s*,\s*(?:async\s*)?(?:\([^\)]*\)|[A-Za-z0-9_]+)\s*=>\s*\{{(?<body>[\s\S]*?)\}}\s*\)")]
    private static partial Regex KnexTableBlockRegex();

    [GeneratedRegex(@"knex\.raw\s*\(\s*(?<q>['""`])(?<sql>[\s\S]*?)\k<q>")]
    private static partial Regex KnexRawRegex();

    public bool CanParse(string filePath, string content)
    {
        var ext = Path.GetExtension(filePath);
        if (!SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (filePath.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".spec.ts", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".test.js", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".spec.js", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return (content.Contains("MigrationInterface", StringComparison.Ordinal) || content.Contains("queryRunner.", StringComparison.Ordinal))
               || ((content.Contains("knex.schema", StringComparison.Ordinal) || content.Contains("knex.raw", StringComparison.Ordinal))
                   && UpFunctionRegex().IsMatch(content));
    }

    public MigrationDocument? Parse(string rootDir, string filePath, string content)
    {
        var lines = content.Split('\n');
        var isTypeOrm = content.Contains("MigrationInterface", StringComparison.Ordinal)
                        || content.Contains("queryRunner.", StringComparison.Ordinal);
        var framework = isTypeOrm ? "TypeORM" : "Knex";

        var classMatch = TypeOrmClassRegex().Match(content);
        var migrationName = classMatch.Success
            ? classMatch.Groups["name"].Value
            : Path.GetFileNameWithoutExtension(filePath);
        var classLine = classMatch.Success ? GetLineFromOffset(content, classMatch.Index) : 1;

        var fileSuppressed = SuppressionParser.ExtractHeaderSuppressions(lines, Math.Min(lines.Length, Math.Max(classLine, 5)));

        // Slice up() and down() regions so Down operations aren't flagged as Up hazards.
        var (upSource, upStartOffset, downSource) = ExtractUpAndDownBodies(content);
        var operations = new List<MigrationOperation>();

        if (!string.IsNullOrWhiteSpace(upSource))
        {
            if (isTypeOrm)
            {
                ParseTypeOrmOperations(content, upSource, upStartOffset, lines, operations);
            }
            else
            {
                ParseKnexOperations(content, upSource, upStartOffset, lines, operations);
            }
        }

        var hasDownOps = !string.IsNullOrWhiteSpace(downSource)
                         && (downSource.Contains("queryRunner.", StringComparison.Ordinal)
                             || downSource.Contains("knex.", StringComparison.Ordinal));

        var downThrows = !string.IsNullOrWhiteSpace(downSource)
                         && downSource.Contains("throw new Error", StringComparison.Ordinal);

        var relativePath = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');

        return new MigrationDocument(
            MigrationName: migrationName,
            Language: filePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ? "TypeScript" : "JavaScript",
            Framework: framework,
            FilePath: filePath,
            RelativePath: relativePath,
            ClassLineNumber: classLine,
            Operations: operations,
            HasDownOperations: hasDownOps,
            DownThrowsNotSupported: downThrows,
            FileLevelSuppressedRules: fileSuppressed);
    }

    private static void ParseTypeOrmOperations(
        string fullContent,
        string upSource,
        int upOffset,
        string[] lines,
        List<MigrationOperation> operations)
    {
        foreach (Match m in TypeOrmDropColumnRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.DropColumn,
                LineNumber: line,
                Table: m.Groups[1].Value,
                Column: m.Groups[2].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in TypeOrmDropTableRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.DropTable,
                LineNumber: line,
                Table: m.Groups[1].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in TypeOrmRenameColumnRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.RenameColumn,
                LineNumber: line,
                Table: m.Groups[1].Value,
                Column: m.Groups[2].Value,
                NewName: m.Groups[3].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in TypeOrmRenameTableRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.RenameTable,
                LineNumber: line,
                Table: m.Groups[1].Value,
                NewName: m.Groups[2].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in TypeOrmAddColumnRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            var body = m.Groups["body"].Value;
            var colName = ExtractPropString(body, "name");
            var isNullable = Regex.IsMatch(body, @"isNullable\s*:\s*true");
            var hasDefault = Regex.IsMatch(body, @"\bdefault\s*:");
            var (defaultExpr, defaultIsSql) = TypeOrmDefault(body);

            operations.Add(new MigrationOperation(
                Kind: OperationKind.AddColumn,
                LineNumber: line,
                Table: m.Groups[1].Value,
                Column: colName,
                IsNullable: isNullable,
                HasDefaultValue: hasDefault,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line),
                DefaultExpression: defaultExpr,
                DefaultIsSql: defaultIsSql,
                IsGenerated: Regex.IsMatch(body, @"\bisGenerated\s*:\s*true|\bgeneratedType\s*:\s*['""]STORED['""]")));
        }

        foreach (Match m in TypeOrmChangeColumnRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.AlterColumn,
                LineNumber: line,
                Table: m.Groups[1].Value,
                Column: m.Groups[2].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in TypeOrmCreateTableRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.CreateTable,
                LineNumber: line,
                Table: m.Groups[1].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in TypeOrmCreateFkRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            var body = m.Groups["body"].Value;
            var cols = ExtractPropStringArray(body, "columnNames");
            var refTable = ExtractPropString(body, "referencedTableName");

            operations.Add(new MigrationOperation(
                Kind: OperationKind.AddForeignKey,
                LineNumber: line,
                Table: m.Groups[1].Value,
                ReferencedTable: refTable,
                Columns: cols,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in TypeOrmCreateIndexRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            var body = m.Groups["body"].Value;
            var cols = ExtractPropStringArray(body, "columnNames");
            var isUnique = Regex.IsMatch(body, @"isUnique\s*:\s*true");

            operations.Add(new MigrationOperation(
                Kind: OperationKind.CreateIndex,
                LineNumber: line,
                Table: m.Groups[1].Value,
                Columns: cols,
                IsUnique: isUnique,
                // TableIndex has no concurrent option: an index that must not block writes is written as
                // raw `CREATE INDEX CONCURRENTLY` in queryRunner.query, with the migration's transaction off.
                IsConcurrent: false,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in TypeOrmDropConstraintRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            var kind = m.Groups["kind"].Value.Contains("Primary", StringComparison.OrdinalIgnoreCase)
                ? "PrimaryKey"
                : "UniqueConstraint";

            operations.Add(new MigrationOperation(
                Kind: OperationKind.DropConstraint,
                LineNumber: line,
                Table: m.Groups[1].Value,
                ConstraintKind: kind,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in TypeOrmQueryRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            var suppressed = SuppressionParser.ExtractLineSuppressions(lines, line);
            SqlStatementExtractor.ExtractFromSqlSnippet(
                m.Groups["sql"].Value,
                line,
                suppressed,
                operations,
                preserveRawSqlOperation: false);
        }
    }

    private static void ParseKnexOperations(
        string fullContent,
        string upSource,
        int upOffset,
        string[] lines,
        List<MigrationOperation> operations)
    {
        foreach (Match m in KnexDropTableRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.DropTable,
                LineNumber: line,
                Table: m.Groups[1].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in KnexRenameTableRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.RenameTable,
                LineNumber: line,
                Table: m.Groups[1].Value,
                NewName: m.Groups[2].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match m in KnexTableBlockRegex().Matches(upSource))
        {
            var blockLine = GetLineFromOffset(fullContent, upOffset + m.Index);
            var mode = m.Groups["mode"].Value;
            var tableName = m.Groups[1].Value;
            var body = m.Groups["body"].Value;
            var bodyOffset = upOffset + m.Groups["body"].Index;

            if (mode.Equals("createTable", StringComparison.Ordinal))
            {
                operations.Add(new MigrationOperation(
                    Kind: OperationKind.CreateTable,
                    LineNumber: blockLine,
                    Table: tableName,
                    SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, blockLine)));
            }

            ParseKnexBuilderBody(fullContent, body, bodyOffset, tableName, isAlterTable: !mode.Equals("createTable", StringComparison.Ordinal), lines, operations);
        }

        foreach (Match m in KnexRawRegex().Matches(upSource))
        {
            var line = GetLineFromOffset(fullContent, upOffset + m.Index);
            var suppressed = SuppressionParser.ExtractLineSuppressions(lines, line);
            SqlStatementExtractor.ExtractFromSqlSnippet(
                m.Groups["sql"].Value,
                line,
                suppressed,
                operations,
                preserveRawSqlOperation: false);
        }
    }

    private static void ParseKnexBuilderBody(
        string fullContent,
        string body,
        int bodyOffset,
        string tableName,
        bool isAlterTable,
        string[] lines,
        List<MigrationOperation> operations)
    {
        foreach (Match dc in Regex.Matches(body, $@"\.dropColumn\s*\(\s*{QStr}"))
        {
            var line = GetLineFromOffset(fullContent, bodyOffset + dc.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.DropColumn,
                LineNumber: line,
                Table: tableName,
                Column: dc.Groups[1].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match rc in Regex.Matches(body, $@"\.renameColumn\s*\(\s*{QStr}\s*,\s*{QStr}"))
        {
            var line = GetLineFromOffset(fullContent, bodyOffset + rc.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.RenameColumn,
                LineNumber: line,
                Table: tableName,
                Column: rc.Groups[1].Value,
                NewName: rc.Groups[2].Value,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match fk in Regex.Matches(body, $@"\.foreign\s*\(\s*{QStr}\s*\)"))
        {
            var line = GetLineFromOffset(fullContent, bodyOffset + fk.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.AddForeignKey,
                LineNumber: line,
                Table: tableName,
                Columns: [fk.Groups[1].Value],
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match idx in Regex.Matches(body, $@"\.index\s*\(\s*(?:\[\s*)?{QStr}"))
        {
            var line = GetLineFromOffset(fullContent, bodyOffset + idx.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.CreateIndex,
                LineNumber: line,
                Table: tableName,
                Columns: [idx.Groups[1].Value],
                // The schema builder has no concurrent option; a non-blocking build is knex.raw('CREATE INDEX CONCURRENTLY ...').
                IsConcurrent: false,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match uq in Regex.Matches(body, $@"\.unique\s*\(\s*(?:\[\s*)?{QStr}(?<more>(?:\s*,\s*{QStr})*)"))
        {
            var line = GetLineFromOffset(fullContent, bodyOffset + uq.Index);
            var cols = new List<string> { uq.Groups[1].Value };
            cols.AddRange(Regex.Matches(uq.Groups["more"].Value, QStr).Select(c => c.Groups[1].Value));
            operations.Add(new MigrationOperation(
                Kind: OperationKind.AddUniqueConstraint,
                LineNumber: line,
                Table: tableName,
                Columns: cols,
                IsUnique: true,
                ConstraintKind: ConstraintKinds.UniqueConstraint,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        foreach (Match dp in Regex.Matches(body, @"\.(?<kind>dropPrimary|dropUnique)\s*\("))
        {
            var line = GetLineFromOffset(fullContent, bodyOffset + dp.Index);
            operations.Add(new MigrationOperation(
                Kind: OperationKind.DropConstraint,
                LineNumber: line,
                Table: tableName,
                ConstraintKind: dp.Groups["kind"].Value == "dropPrimary" ? ConstraintKinds.PrimaryKey : ConstraintKinds.UniqueConstraint,
                SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line)));
        }

        if (isAlterTable)
        {
            // Column definitions inside alterTable: e.g. table.string('region').notNullable();
            foreach (Match colDef in Regex.Matches(body, $@"\.(?:string|integer|bigInteger|boolean|decimal|timestamp|uuid|text|jsonb)\s*\(\s*{QStr}[^\r\n;]*"))
            {
                var stmt = colDef.Value;
                var line = GetLineFromOffset(fullContent, bodyOffset + colDef.Index);
                var isAlter = stmt.Contains(".alter(", StringComparison.Ordinal);
                var isNotNull = stmt.Contains(".notNullable(", StringComparison.Ordinal);
                var hasDefault = stmt.Contains(".defaultTo(", StringComparison.Ordinal);
                var (defaultExpr, defaultIsSql) = KnexDefault(stmt);

                operations.Add(new MigrationOperation(
                    Kind: isAlter ? OperationKind.AlterColumn : OperationKind.AddColumn,
                    LineNumber: line,
                    Table: tableName,
                    Column: colDef.Groups[1].Value,
                    IsNullable: !isNotNull,
                    HasDefaultValue: hasDefault,
                    SuppressedRules: SuppressionParser.ExtractLineSuppressions(lines, line),
                    DefaultExpression: defaultExpr,
                    DefaultIsSql: defaultIsSql));
            }
        }
    }

    /// <summary>
    /// TypeORM writes a <c>TableColumn</c> default into the DDL as given, so a string is SQL
    /// (<c>"now()"</c>, <c>"'pending'"</c>); numbers and booleans are literals.
    /// </summary>
    private static (string? Expression, bool IsSql) TypeOrmDefault(string body)
    {
        var m = Regex.Match(body, @"\bdefault\s*:\s*(?:\(\s*\)\s*=>\s*)?(?:(?<q>[`'""])(?<sql>(?:(?!\k<q>).)*)\k<q>|(?<lit>[^,}\r\n]+))");
        if (!m.Success)
        {
            return (null, false);
        }

        return m.Groups["sql"].Success ? (m.Groups["sql"].Value, true) : (m.Groups["lit"].Value.Trim(), false);
    }

    /// <summary>
    /// Knex <c>.defaultTo(x)</c>: <c>knex.fn.now()</c>, <c>knex.fn.uuid()</c> and <c>knex.raw('...')</c> are evaluated by the
    /// database; anything else is a literal.
    /// </summary>
    private static (string? Expression, bool IsSql) KnexDefault(string stmt)
    {
        var m = Regex.Match(stmt, @"\.defaultTo\(\s*(?<arg>[^\r\n]*)");
        if (!m.Success)
        {
            return (null, false);
        }

        var arg = m.Groups["arg"].Value;
        var raw = Regex.Match(arg, @"^\w+\.raw\(\s*(?<q>[`'""])(?<sql>(?:(?!\k<q>).)*)\k<q>");
        if (raw.Success)
        {
            return (raw.Groups["sql"].Value, true);
        }

        var fn = Regex.Match(arg, @"^\w+\.fn\.(?<name>now|uuid|uuidToBin)\s*\(");
        if (fn.Success)
        {
            return (fn.Groups["name"].Value == "now" ? "now()" : "gen_random_uuid()", true);
        }

        var depth = 0;
        var end = 0;
        for (; end < arg.Length; end++)
        {
            if (arg[end] == '(')
            {
                depth++;
            }
            else if (arg[end] == ')' && depth-- == 0)
            {
                break;
            }
        }

        return (arg[..end].Trim(), false);
    }

    private static (string UpBody, int UpStartOffset, string DownBody) ExtractUpAndDownBodies(string content)
    {
        var upMatch = UpFunctionRegex().Match(content);
        var downMatch = DownFunctionRegex().Match(content);

        var upBody = string.Empty;
        var upStart = 0;
        if (upMatch.Success)
        {
            var openBrace = content.IndexOf('{', upMatch.Index + upMatch.Length);
            if (openBrace >= 0)
            {
                var closeBrace = FindMatchingBrace(content, openBrace);
                upStart = openBrace + 1;
                upBody = closeBrace > upStart ? content[upStart..closeBrace] : string.Empty;
            }
        }

        var downBody = string.Empty;
        if (downMatch.Success)
        {
            var openBrace = content.IndexOf('{', downMatch.Index + downMatch.Length);
            if (openBrace >= 0)
            {
                var closeBrace = FindMatchingBrace(content, openBrace);
                var downStart = openBrace + 1;
                downBody = closeBrace > downStart ? content[downStart..closeBrace] : string.Empty;
            }
        }

        return (upBody, upStart, downBody);
    }

    internal static int FindMatchingBrace(string text, int openIndex)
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

            // Comments (JS/TS and Go) can hold apostrophes and braces ("doesn't", "{ ... }") that aren't code.
            if (ch == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                var eol = text.IndexOf('\n', i);
                i = eol < 0 ? text.Length : eol;
                continue;
            }

            if (ch == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 1;
                continue;
            }

            if (ch is '\'' or '"' or '`')
            {
                quote = ch;
                continue;
            }

            if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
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

    internal static int GetLineFromOffset(string content, int offset)
    {
        var line = 1;
        var max = Math.Min(offset, content.Length);
        for (var i = 0; i < max; i++)
        {
            if (content[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private static string? ExtractPropString(string objBody, string propName)
    {
        var m = Regex.Match(objBody, $@"\b{propName}\s*:\s*{QStr}");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static IReadOnlyList<string> ExtractPropStringArray(string objBody, string propName)
    {
        var m = Regex.Match(objBody, $@"\b{propName}\s*:\s*\[(?<arr>[^\]]*)\]");
        if (!m.Success)
        {
            return [];
        }

        return Regex.Matches(m.Groups["arr"].Value, QStr)
            .Select(x => x.Groups[1].Value)
            .ToList();
    }
}
