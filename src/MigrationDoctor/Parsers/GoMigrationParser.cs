using System.Text.RegularExpressions;
using MigrationDoctor.Models;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Parses Go code-based migration files using **Goose**
/// (<c>goose.AddMigration</c>, <c>goose.AddMigrationContext</c>, <c>goose.AddMigrationNoTx</c>).
/// </summary>
public sealed partial class GoMigrationParser : IMigrationParser
{
    public string Language => "Go";
    public string Framework => "Goose Code";
    public IReadOnlyList<string> SupportedExtensions => [".go"];

    [GeneratedRegex(@"goose\.AddMigration(?:Context|NoTx|NoTxContext)?\s*\(\s*(?<up>[A-Za-z0-9_]+)\s*,\s*(?<down>[A-Za-z0-9_]+)\s*\)")]
    private static partial Regex GooseRegisterRegex();

    [GeneratedRegex(@"\.(?:Exec|ExecContext)\s*\((?:[^""`]*,\s*)?(?:""(?<dq>(?:\\.|[^""\\])*)""|`(?<rq>[^`]*)`)")]
    private static partial Regex GoExecSqlRegex();

    public bool CanParse(string filePath, string content)
    {
        if (!filePath.EndsWith(".go", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return content.Contains("goose.AddMigration", StringComparison.Ordinal);
    }

    public MigrationDocument? Parse(string rootDir, string filePath, string content)
    {
        var regMatch = GooseRegisterRegex().Match(content);
        if (!regMatch.Success)
        {
            return null;
        }

        var upFuncName = regMatch.Groups["up"].Value;
        var downFuncName = regMatch.Groups["down"].Value;
        var lines = content.Split('\n');
        var regLine = TypeScriptMigrationParser.GetLineFromOffset(content, regMatch.Index);
        var fileSuppressed = SuppressionParser.ExtractHeaderSuppressions(lines, Math.Min(lines.Length, Math.Max(regLine, 10)));

        var (upBody, upOffset, upLine) = ExtractGoFuncBody(content, upFuncName);
        var (downBody, _, _) = downFuncName == "nil"
            ? (string.Empty, 0, 1)
            : ExtractGoFuncBody(content, downFuncName);

        var operations = new List<MigrationOperation>();
        if (!string.IsNullOrWhiteSpace(upBody))
        {
            foreach (Match m in GoExecSqlRegex().Matches(upBody))
            {
                var line = TypeScriptMigrationParser.GetLineFromOffset(content, upOffset + m.Index);
                var suppressed = SuppressionParser.ExtractLineSuppressions(lines, line);
                var sql = m.Groups["rq"].Success
                    ? m.Groups["rq"].Value
                    : Regex.Unescape(m.Groups["dq"].Value);

                SqlStatementExtractor.ExtractFromSqlSnippet(sql, line, suppressed, operations, preserveRawSqlOperation: false);
            }
        }

        var hasDownOps = downFuncName != "nil"
                         && !string.IsNullOrWhiteSpace(downBody)
                         && GoExecSqlRegex().IsMatch(downBody);

        var relativePath = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
        var migrationName = Path.GetFileNameWithoutExtension(filePath);

        return new MigrationDocument(
            MigrationName: migrationName,
            Language: Language,
            Framework: Framework,
            FilePath: filePath,
            RelativePath: relativePath,
            ClassLineNumber: upLine,
            Operations: operations,
            HasDownOperations: hasDownOps,
            DownThrowsNotSupported: false,
            FileLevelSuppressedRules: fileSuppressed,
            SupportsDownRollback: true);
    }

    private static (string Body, int BodyOffset, int FuncLine) ExtractGoFuncBody(string content, string funcName)
    {
        var m = Regex.Match(content, $@"func\s+{Regex.Escape(funcName)}\s*\(");
        if (!m.Success)
        {
            return (string.Empty, 0, 1);
        }

        var funcLine = TypeScriptMigrationParser.GetLineFromOffset(content, m.Index);
        var openBrace = content.IndexOf('{', m.Index + m.Length);
        if (openBrace < 0)
        {
            return (string.Empty, 0, funcLine);
        }

        var closeBrace = TypeScriptMigrationParser.FindMatchingBrace(content, openBrace);
        var start = openBrace + 1;
        return closeBrace > start
            ? (content[start..closeBrace], start, funcLine)
            : (string.Empty, start, funcLine);
    }
}
