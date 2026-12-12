using System.Text;
using System.Text.Json;
using MigrationDoctor.Models;

namespace MigrationDoctor.Services;

/// <summary>
/// Loads and creates optional .migrationdoctor.json configuration files.
/// </summary>
public static class ConfigLoader
{
    public const string DefaultFileName = ".migrationdoctor.json";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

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

        var json = File.ReadAllText(configPath);
        var dto = JsonSerializer.Deserialize<ConfigDto>(json, ReadOptions);
        if (dto is null)
        {
            return MigrationDoctorConfig.Empty;
        }

        return new MigrationDoctorConfig(
            IgnoreRules: dto.IgnoreRules ?? [],
            IgnorePaths: dto.IgnorePaths ?? []);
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

    private sealed class ConfigDto
    {
        public List<string>? IgnoreRules { get; set; }
        public List<string>? IgnorePaths { get; set; }
    }
}
