using System.Text.Json;
using System.Text.Json.Serialization;
using MigrationDoctor.Models;

namespace MigrationDoctor.Reporters;

/// <summary>
/// Serializes a <see cref="MigrationReport"/> to indented JSON.
/// </summary>
public static class JsonReporter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static string Format(MigrationReport report)
        => JsonSerializer.Serialize(report, Options);
}
