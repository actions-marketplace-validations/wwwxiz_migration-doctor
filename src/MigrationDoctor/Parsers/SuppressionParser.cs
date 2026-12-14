using System.Text.RegularExpressions;

namespace MigrationDoctor.Parsers;

/// <summary>
/// Shared helper for parsing <c>migration-doctor-ignore: MD001, MD003</c> inline suppression comments
/// across C#/TS/Go (<c>//</c>), SQL (<c>--</c>), and Python (<c>#</c>) migration files.
/// </summary>
internal static partial class SuppressionParser
{
    /// <summary>
    /// Added beside a code (e.g. <c>!MD001</c>) when its comment gives no reason, so that
    /// <c>requireSuppressionReason</c> can refuse it.
    /// </summary>
    public const string NoReasonPrefix = "!";

    /// <summary>
    /// Added as <c>MD001@until=2027-03-01</c> when the comment gives an expiry date, so the engine can stop
    /// honouring it from that date. The raw text is kept, so an invalid date can be reported as written.
    /// </summary>
    public const string UntilMarker = "@until=";

    [GeneratedRegex(@"^until=(?<date>\S*)$", RegexOptions.IgnoreCase)]
    private static partial Regex UntilRegex();

    /// <summary>The <c>until=</c> value given for <paramref name="code"/>, or null when it has none.</summary>
    public static string? UntilOf(IReadOnlySet<string> set, string code)
    {
        var prefix = code + UntilMarker;
        return set.FirstOrDefault(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..];
    }

    [GeneratedRegex(@"migration-doctor-ignore\s*:(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex IgnoreCommentRegex();

    [GeneratedRegex(@"^(MD\d{3}|\*)$", RegexOptions.IgnoreCase)]
    private static partial Regex RuleCodeRegex();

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

        // `MD001, MD003 -- reason`: rule codes first, and the first other word starts the reason.
        var rest = match.Groups["rest"].Value;
        var codes = new List<string>();
        var pos = 0;
        while (pos < rest.Length)
        {
            while (pos < rest.Length && (char.IsWhiteSpace(rest[pos]) || rest[pos] == ','))
            {
                pos++;
            }

            var end = pos;
            while (end < rest.Length && !char.IsWhiteSpace(rest[end]) && rest[end] != ',')
            {
                end++;
            }

            if (end == pos || !RuleCodeRegex().IsMatch(rest[pos..end]))
            {
                break;
            }

            codes.Add(rest[pos..end].ToUpperInvariant());
            pos = end;
        }

        // Optional `until=YYYY-MM-DD` right after the codes.
        string? until = null;
        var afterCodes = rest[pos..].TrimStart();
        var token = afterCodes.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (codes.Count > 0 && UntilRegex().Match(token) is { Success: true } untilMatch)
        {
            until = untilMatch.Groups["date"].Value;
            pos = rest.Length - afterCodes.Length + token.Length;
        }

        var reason = rest[pos..].Trim().TrimStart('-', '\u2014', '\u2013', ':', '#', '/', ' ').TrimEnd('*', '/', ' ', '-', '>');
        var hasReason = reason.Count(char.IsLetter) >= 3;
        foreach (var code in codes)
        {
            target.Add(code);
            if (until is not null)
            {
                target.Add(code + UntilMarker + until);
            }

            if (!hasReason)
            {
                target.Add(NoReasonPrefix + code);
            }
        }
    }
}
