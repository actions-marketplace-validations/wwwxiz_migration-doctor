using System.Text.RegularExpressions;

namespace MigrationDoctor.Models;

/// <summary>
/// Classifies a SQL column default the way PostgreSQL 11+ decides whether <c>ADD COLUMN</c> must rewrite the table:
/// literals and non-volatile expressions are evaluated once and stored as metadata; volatile ones run per row.
/// </summary>
public static partial class DefaultExpressions
{
    private static readonly HashSet<string> VolatileFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "gen_random_uuid", "uuid_generate_v1", "uuid_generate_v1mc", "uuid_generate_v4", "uuidv4", "uuidv7",
        "random", "clock_timestamp", "nextval", "timeofday", "gen_random_bytes",
        "newid", "newsequentialid", "uuid", "uuid_short", "rand", "sys_guid"
    };

    private static readonly HashSet<string> NonVolatileFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "now", "transaction_timestamp", "statement_timestamp", "current_timestamp", "current_date", "localtimestamp",
        "getdate", "getutcdate", "sysdatetime", "sysutcdatetime", "sysdatetimeoffset", "utc_timestamp", "current_user"
    };

    /// <summary>Functions whose result depends only on their arguments.</summary>
    private static readonly HashSet<string> ImmutableFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "cast", "timezone", "lower", "upper", "concat", "coalesce", "array", "jsonb_build_object", "json_build_object",
        "jsonb_build_array", "json_build_array", "to_jsonb", "to_json", "make_interval", "convert",
        // type names with a length or precision, e.g. 'x'::character varying(20)
        "varchar", "char", "character", "varying", "numeric", "decimal", "timestamp", "timestamptz", "time", "interval",
        "bit", "nvarchar", "nchar", "datetime2", "datetimeoffset", "float", "binary", "varbinary"
    };

    [GeneratedRegex(@"\b(?:CURRENT_TIMESTAMP|CURRENT_DATE|CURRENT_TIME|LOCALTIMESTAMP|LOCALTIME|CURRENT_USER|SESSION_USER)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NonVolatileKeywordRegex();

    [GeneratedRegex(@"(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(")]
    private static partial Regex FunctionCallRegex();

    [GeneratedRegex(@"(?:[EeNnBbXx])?'(?:[^']|'')*'|""[^""]*""")]
    private static partial Regex QuotedRegex();

    public static DefaultKind Classify(string expression)
    {
        // Quoted text (string literals, quoted identifiers in casts) can't call anything.
        var code = QuotedRegex().Replace(expression, "''");

        var kind = DefaultKind.Constant;
        foreach (Match m in FunctionCallRegex().Matches(code))
        {
            var name = m.Groups["name"].Value;
            if (VolatileFunctions.Contains(name))
            {
                return DefaultKind.Volatile;
            }

            if (NonVolatileFunctions.Contains(name))
            {
                kind = kind == DefaultKind.Unknown ? kind : DefaultKind.NonVolatile;
            }
            else if (!ImmutableFunctions.Contains(name) && !IsTypeModifier(code, m))
            {
                kind = DefaultKind.Unknown;
            }
        }

        if (kind == DefaultKind.Constant && NonVolatileKeywordRegex().IsMatch(code))
        {
            kind = DefaultKind.NonVolatile;
        }

        return kind;
    }

    /// <summary>True for a type's length in a cast, e.g. <c>varchar(20)</c> in <c>'x'::varchar(20)</c> or <c>CAST(x AS numeric(10,2))</c>.</summary>
    private static bool IsTypeModifier(string code, Match call)
    {
        var before = code[..call.Index].TrimEnd();
        return before.EndsWith("::", StringComparison.Ordinal)
               || before.EndsWith(" AS", StringComparison.OrdinalIgnoreCase)
               || before.EndsWith(" VARYING", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^(?:character\s+varying|varchar|nvarchar|text|ntext|citext|string|unicode|unicodetext|varchar2)\s*(?:\(\s*(?:length\s*=\s*)?(?<len>\d+|max)?\s*\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex TextTypeRegex();

    /// <summary>
    /// True when changing <paramref name="oldType"/> to <paramref name="newType"/> is metadata-only on PostgreSQL:
    /// <c>varchar(n)</c> to a longer <c>varchar</c>, an unbounded <c>varchar</c> or <c>text</c>.
    /// Accepts SQL names and SQLAlchemy spellings (<c>sa.String(length=100)</c>).
    /// </summary>
    public static bool IsPostgresTextWidening(string? oldType, string? newType)
    {
        var oldText = ParseTextType(oldType);
        var newText = ParseTextType(newType);
        if (oldText is null || newText is null || oldText.Value.IsText)
        {
            return false;
        }

        if (newText.Value.IsText || newText.Value.Length is null)
        {
            return true;
        }

        return oldText.Value.Length is int o && newText.Value.Length is int n && n >= o;
    }

    private static (bool IsText, int? Length)? ParseTextType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return null;
        }

        // sa.String(length=100), postgresql.VARCHAR(100), sa.Text()
        var t = Regex.Replace(type.Trim(), @"^(?:[A-Za-z_][A-Za-z0-9_]*\.)+", "");
        var m = TextTypeRegex().Match(t);
        if (!m.Success)
        {
            return null;
        }

        var name = t.Split('(')[0].Trim().ToLowerInvariant();
        var isText = name is "text" or "citext" or "unicodetext" || (name is "ntext");
        var len = m.Groups["len"].Value;
        if (name is "nvarchar" or "ntext")
        {
            return null; // SQL Server types; widening rules differ
        }

        return (isText, int.TryParse(len, out var l) ? l : null);
    }
}
