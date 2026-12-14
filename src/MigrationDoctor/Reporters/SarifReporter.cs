using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using MigrationDoctor.Models;

namespace MigrationDoctor.Reporters;

/// <summary>
/// Serializes a <see cref="MigrationReport"/> as OASIS SARIF 2.1.0 JSON
/// with exact 1-based line numbers (<c>region.startLine</c>) so GitHub Code Scanning
/// annotates the exact migration statement directly on Pull Request diffs.
/// </summary>
public static class SarifReporter
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Format(MigrationReport report)
    {
        var toolVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

        var rules = report.Hazards
            .GroupBy(h => h.Code, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SarifRule(
                Id: g.Key,
                Name: g.Key,
                ShortDescription: new SarifMessage(GetRuleShortDescription(g.Key)),
                HelpUri: "https://github.com/wwwxiz/migration-doctor#built-in-zero-downtime-rules"))
            .ToList();

        var results = report.Hazards.Select(hazard =>
        {
            var level = hazard.Severity switch
            {
                HazardSeverity.Error => "error",
                HazardSeverity.Warning => "warning",
                _ => "note"
            };

            var messageText = $"{hazard.Title}: {hazard.Message} Fix: {hazard.ExpandContractFix}";
            var region = hazard.LineNumber > 0 ? new SarifRegion(hazard.LineNumber) : null;

            return new SarifResult(
                RuleId: hazard.Code,
                Level: level,
                Message: new SarifMessage(messageText),
                Locations:
                [
                    new SarifLocation(
                        new SarifPhysicalLocation(
                            new SarifArtifactLocation(hazard.FilePath.Replace('\\', '/')),
                            region))
                ]);
        }).ToList();

        var log = new SarifLog(
            Schema: "https://json.schemastore.org/sarif-2.1.0.json",
            Version: "2.1.0",
            Runs:
            [
                new SarifRun(
                    Tool: new SarifTool(
                        new SarifDriver(
                            Name: "MigrationDoctor",
                            Version: toolVersion,
                            InformationUri: "https://github.com/wwwxiz/migration-doctor",
                            Rules: rules)),
                    Results: results)
            ]);

        return JsonSerializer.Serialize(log, SerializerOptions);
    }

    private static string GetRuleShortDescription(string code) => code.ToUpperInvariant() switch
    {
        "MD001" => "Destructive column drop breaks rolling deployments",
        "MD002" => "Destructive table drop destroys data and breaks live queries",
        "MD003" => "Non-nullable column added without default, or a column addition that rewrites the table",
        "MD004" => "In-place column or table rename breaks rolling deployments",
        "MD005" => "Potentially locking AlterColumn operation",
        "MD006" => "Dangerous or unfiltered raw SQL in migration",
        "MD007" => "Foreign key added without supporting index",
        "MD008" => "Irreversible migration (empty or throwing Down method)",
        "MD009" => "Non-concurrent index creation on existing table",
        "MD010" => "Destructive primary key or unique constraint drop",
        "MD011" => "Unique constraint or unique index added on existing table",
        "MD012" => "Mixed schema DDL and data backfill DML in same migration",
        "MD013" => "Migration ordering conflict: multiple heads, duplicate or out-of-order version",
        _ => "MigrationDoctor zero-downtime rule"
    };

    private sealed record SarifLog(
        [property: JsonPropertyName("$schema")] string Schema,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("runs")] IReadOnlyList<SarifRun> Runs);

    private sealed record SarifRun(
        [property: JsonPropertyName("tool")] SarifTool Tool,
        [property: JsonPropertyName("results")] IReadOnlyList<SarifResult> Results);

    private sealed record SarifTool(
        [property: JsonPropertyName("driver")] SarifDriver Driver);

    private sealed record SarifDriver(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("informationUri")] string InformationUri,
        [property: JsonPropertyName("rules")] IReadOnlyList<SarifRule> Rules);

    private sealed record SarifRule(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("shortDescription")] SarifMessage ShortDescription,
        [property: JsonPropertyName("helpUri")] string HelpUri);

    private sealed record SarifResult(
        [property: JsonPropertyName("ruleId")] string RuleId,
        [property: JsonPropertyName("level")] string Level,
        [property: JsonPropertyName("message")] SarifMessage Message,
        [property: JsonPropertyName("locations")] IReadOnlyList<SarifLocation> Locations);

    private sealed record SarifMessage(
        [property: JsonPropertyName("text")] string Text);

    private sealed record SarifLocation(
        [property: JsonPropertyName("physicalLocation")] SarifPhysicalLocation PhysicalLocation);

    private sealed record SarifPhysicalLocation(
        [property: JsonPropertyName("artifactLocation")] SarifArtifactLocation ArtifactLocation,
        [property: JsonPropertyName("region")] SarifRegion? Region);

    private sealed record SarifArtifactLocation(
        [property: JsonPropertyName("uri")] string Uri);

    private sealed record SarifRegion(
        [property: JsonPropertyName("startLine")] int StartLine);
}
