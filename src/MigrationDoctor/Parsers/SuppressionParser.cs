using System.Text.RegularExpressions;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Shared helper for parsing <c>migration-doctor-ignore: MD001, MD003</c> inline suppression comments
/// across C#/TS/Go (<c>//</c>), SQL (<c>--</c>), and Python (<c>#</c>) migration files.
/// </summary>
internal static partial class SuppressionParser
{
    [GeneratedRegex(@"migration-doctor-ignore\s*:\s*([A-Za-z0-9_,\s\*]+)", RegexOptions.IgnoreCase)]
    private static partial Regex IgnoreCommentRegex();

    public static HashSet<string> ExtractHeaderSuppressions(string[] lines, int upToOneBasedLine)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var limit = Math.Min(lines.Length, Math.Max(upToOneBasedLine, 1));
        for (var i = 0; i < limit; i++)
        {
            ParseInto(lines[i], set);
        }

        return set;
    }

    public static HashSet<string> ExtractLineSuppressions(string[] lines, int oneBasedLine)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var idx = oneBasedLine - 1;

        if (idx >= 0 && idx < lines.Length)
        {
            ParseInto(lines[idx], set);
        }

        if (idx - 1 >= 0 && idx - 1 < lines.Length)
        {
            ParseInto(lines[idx - 1], set);
        }

        return set;
    }

    public static void ParseInto(string lineText, HashSet<string> target)
    {
        var match = IgnoreCommentRegex().Match(lineText);
        if (!match.Success)
        {
            return;
        }

        var tokens = match.Groups[1].Value
            .Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var token in tokens)
        {
            if (token.StartsWith('-') || token.StartsWith('#') || token.StartsWith('/'))
            {
                break;
            }

            target.Add(token);
        }
    }
}
