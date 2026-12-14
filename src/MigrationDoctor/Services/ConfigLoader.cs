using System.Text;
using System.Text.Json;
using MigrationDoctor.Models;
using MigrationDoctor.Rules;

namespace MigrationDoctor.Services;

/// <summary>
/// Loads and creates optional .migrationdoctor.json configuration files.
/// </summary>
public static class ConfigLoader
{
    public const string DefaultFileName = ".migrationdoctor.json";

    public static MigrationDoctorConfig Load(string targetPath, string? explicitConfigPath = null)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var rootDir = File.Exists(fullTarget)
            ? Path.GetDirectoryName(fullTarget) ?? fullTarget
            : fullTarget;

        string? configPath;
        if (!string.IsNullOrWhiteSpace(explicitConfigPath))
        {
            configPath = Path.GetFullPath(explicitConfigPath);
            if (!File.Exists(configPath))
            {
                throw new FileNotFoundException($"Configuration file not found: {configPath}", configPath);
            }
        }
        else
        {
            var defaultPath = Path.Combine(rootDir, DefaultFileName);
            configPath = File.Exists(defaultPath) ? defaultPath : null;
        }

        if (configPath is null)
        {
            return MigrationDoctorConfig.Empty;
        }

        return Parse(File.ReadAllText(configPath), configPath);
    }

    private static readonly string[] KnownKeys = ["ignoreRules", "ignorePaths", "rules", "database", "requireSuppressionReason", "$schema"];

    /// <summary>
    /// Parses and validates config JSON. Unknown keys, unknown rule codes and wrong value types are errors,
    /// so a typo can't silently switch a setting off.
    /// </summary>
    public static MigrationDoctorConfig Parse(string json, string configPath)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } l ? $" at line {l + 1}" : "";
            throw new ConfigException(configPath, $"invalid JSON{where}: {ex.Message.Split(" Path:")[0]}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ConfigException(configPath, "the file must contain a JSON object, e.g. { \"ignoreRules\": [] }.");
            }

            List<string> ignoreRules = [], ignorePaths = [];
            var database = DatabaseEngine.Auto;
            var requireReason = false;
            var ruleLevels = new Dictionary<string, RuleLevel>(StringComparer.OrdinalIgnoreCase);
            var knownCodes = MigrationRuleEngine.CreateDefaultRules().Select(r => r.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var key = KnownKeys.FirstOrDefault(k => k.Equals(prop.Name, StringComparison.OrdinalIgnoreCase));
                switch (key)
                {
                    case "ignoreRules":
                        ignoreRules = ReadStrings(prop, configPath);
                        foreach (var code in ignoreRules.Where(c => !knownCodes.Contains(c)))
                        {
                            throw new ConfigException(configPath,
                                $"unknown rule '{code}' in \"ignoreRules\". Known rules: {string.Join(", ", knownCodes.Order())}.");
                        }

                        break;
                    case "ignorePaths":
                        ignorePaths = ReadStrings(prop, configPath);
                        break;
                    case "rules":
                        ruleLevels = ReadRuleLevels(prop, configPath, knownCodes);
                        break;
                    case "database":
                        if (prop.Value.ValueKind != JsonValueKind.String || !DatabaseEngineNames.TryParse(prop.Value.GetString(), out database))
                        {
                            throw new ConfigException(configPath,
                                $"\"database\" must be one of: {DatabaseEngineNames.Expected} (got {prop.Value.GetRawText()}).");
                        }

                        break;
                    case "requireSuppressionReason":
                        if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            throw new ConfigException(configPath, $"\"requireSuppressionReason\" must be true or false (got {prop.Value.GetRawText()}).");
                        }

                        requireReason = prop.Value.GetBoolean();
                        break;
                    case "$schema":
                        break;
                    default:
                        var suggestion = KnownKeys.Where(k => k != "$schema")
                            .OrderBy(k => EditDistance(k.ToLowerInvariant(), prop.Name.ToLowerInvariant()))
                            .First();
                        var hint = EditDistance(suggestion.ToLowerInvariant(), prop.Name.ToLowerInvariant()) <= 3
                            ? $" Did you mean \"{suggestion}\"?"
                            : "";
                        throw new ConfigException(configPath,
                            $"unknown setting \"{prop.Name}\".{hint} Known settings: {string.Join(", ", KnownKeys.Where(k => k != "$schema"))}.");
                }
            }

            foreach (var code in ignoreRules)
            {
                if (ruleLevels.TryGetValue(code, out var level) && level != RuleLevel.Off)
                {
                    throw new ConfigException(configPath,
                        $"{code.ToUpperInvariant()} is in \"ignoreRules\" and also set to \"{level.ToString().ToLowerInvariant()}\" in \"rules\"; keep one.");
                }
            }

            return new MigrationDoctorConfig(ignoreRules, ignorePaths, database, requireReason, ruleLevels);
        }
    }

    private static Dictionary<string, RuleLevel> ReadRuleLevels(JsonProperty prop, string configPath, HashSet<string> knownCodes)
    {
        const string levels = "off, info, warning, error";
        if (prop.Value.ValueKind != JsonValueKind.Object)
        {
            throw new ConfigException(configPath, $"\"rules\" must be an object of rule code to level, e.g. {{ \"MD008\": \"warning\" }} (levels: {levels}).");
        }

        var result = new Dictionary<string, RuleLevel>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in prop.Value.EnumerateObject())
        {
            if (!knownCodes.Contains(rule.Name))
            {
                throw new ConfigException(configPath,
                    $"unknown rule '{rule.Name}' in \"rules\". Known rules: {string.Join(", ", knownCodes.Order())}.");
            }

            var text = rule.Value.ValueKind == JsonValueKind.String ? rule.Value.GetString()!.Trim().ToLowerInvariant() : null;
            RuleLevel? level = text switch
            {
                "off" => RuleLevel.Off,
                "info" => RuleLevel.Info,
                "warning" => RuleLevel.Warning,
                "error" => RuleLevel.Error,
                _ => null
            };
            result[rule.Name.ToUpperInvariant()] = level
                ?? throw new ConfigException(configPath,
                    $"\"rules\": {rule.Name} must be one of: {levels} (got {rule.Value.GetRawText()}).");
        }

        return result;
    }

    private static List<string> ReadStrings(JsonProperty prop, string configPath)
    {
        if (prop.Value.ValueKind != JsonValueKind.Array || prop.Value.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
        {
            throw new ConfigException(configPath, $"\"{prop.Name}\" must be a list of strings, e.g. [\"MD009\"].");
        }

        return prop.Value.EnumerateArray().Select(e => e.GetString()!).ToList();
    }

    private static int EditDistance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        for (var j = 1; j <= b.Length; j++)
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    public static bool WriteStarterConfig(string directory, out string filePath)
    {
        var fullDir = Path.GetFullPath(directory);
        if (!Directory.Exists(fullDir))
        {
            throw new DirectoryNotFoundException($"Target directory does not exist: {fullDir}");
        }

        filePath = Path.Combine(fullDir, DefaultFileName);
        if (File.Exists(filePath))
        {
            return false;
        }

        const string starterJson = """
            {
              "ignoreRules": [],
              "ignorePaths": [
                "samples"
              ]
            }
            """;

        File.WriteAllText(filePath, starterJson + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return true;
    }

}

/// <summary>A <c>.migrationdoctor.json</c> problem, reported with the file's path.</summary>
public sealed class ConfigException(string configPath, string problem)
    : Exception($"{configPath}: {problem}")
{
    public string ConfigPath { get; } = configPath;
}
