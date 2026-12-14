using System.Text;
using MigrationDoctor.Models;

namespace MigrationDoctor.Reporters;

/// <summary>
/// Formats a <see cref="MigrationReport"/> as GitHub-flavored Markdown
/// for $GITHUB_STEP_SUMMARY and Pull Request comments.
/// </summary>
public static class MarkdownReporter
{
    public static string Format(MigrationReport report)
    {
        var sb = new StringBuilder();

        var noChangedMigrations = report.NothingScanned && !string.IsNullOrWhiteSpace(report.SinceGitRef);
        var status = report.ErrorCount > 0
            ? "❌ High Downtime Risk"
            : report.WarningCount > 0
                ? "⚠️ Review Required"
                : noChangedMigrations
                    ? "✅ No Migration Changes"
                    : report.NothingScanned
                        ? "⚠️ No Migrations Found"
                        : "✅ Zero-Downtime Safe";

        var frameworks = report.FrameworksDetected.Count > 0
            ? string.Join(", ", report.FrameworksDetected)
            : "None detected";

        sb.AppendLine("# 🛡️ MigrationDoctor Report");
        sb.AppendLine();
        sb.AppendLine($"**Status:** {status}");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value |");
        sb.AppendLine("| --- | --- |");
        sb.AppendLine($"| Migrations Scanned | `{report.FilesScanned}` (`{report.TotalOperations}` operations) |");
        sb.AppendLine($"| Frameworks | `{frameworks}` |");
        var databaseLines = DatabaseEngineNames.Describe(report);
        if (databaseLines.Count > 0)
        {
            sb.AppendLine($"| Database | {string.Join("<br>", databaseLines.Select(l => l.Replace("|", "\\|")))} |");
        }

        if (report.SuppressedCount > 0)
        {
            sb.AppendLine($"| Suppressed | {report.SuppressedCount} finding(s) hidden by `migration-doctor-ignore` comments |");
        }

        sb.AppendLine($"| Hazards | ❌ {report.ErrorCount} error(s) · ⚠️ {report.WarningCount} warning(s) · ℹ️ {report.InfoCount} info |");
        sb.AppendLine();

        if (noChangedMigrations)
        {
            sb.AppendLine($"> ✅ No migration files changed since `{report.SinceGitRef}`. Nothing to check.");
            return sb.ToString();
        }

        if (report.NothingScanned)
        {
            sb.AppendLine("> ⚠️ **No migration files were found, so nothing was checked.** Check the target path, `filter`, and `ignorePaths` in `.migrationdoctor.json`.");
            return sb.ToString();
        }

        if (report.Hazards.Count == 0)
        {
            sb.AppendLine("> ✅ No zero-downtime migration hazards found. Safe to deploy!");
            return sb.ToString();
        }

        sb.AppendLine("## Detected Hazards");
        sb.AppendLine();
        sb.AppendLine("| Code | Severity | Location | Hazard | Safe Expand-Contract Fix |");
        sb.AppendLine("| --- | --- | --- | --- | --- |");

        foreach (var h in report.Hazards)
        {
            var sev = h.Severity switch
            {
                HazardSeverity.Error => "❌ Error",
                HazardSeverity.Warning => "⚠️ Warning",
                _ => "ℹ️ Info"
            };

            var loc = $"`{h.FilePath}:{h.LineNumber}`";
            var hazardText = EscapeCell($"**{h.Title}** — {h.Message}");
            var fixText = EscapeCell(h.ExpandContractFix);
            sb.AppendLine($"| `{h.Code}` | {sev} | {loc} | {hazardText} | {fixText} |");
        }

        return sb.ToString();
    }

    private static string EscapeCell(string text)
        => text.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");
}
