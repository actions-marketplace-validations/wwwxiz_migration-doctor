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

        var status = report.ErrorCount > 0
            ? "❌ High Downtime Risk"
            : report.WarningCount > 0
                ? "⚠️ Review Required"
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
        sb.AppendLine($"| Hazards | ❌ {report.ErrorCount} error(s) · ⚠️ {report.WarningCount} warning(s) · ℹ️ {report.InfoCount} info |");
        sb.AppendLine();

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
