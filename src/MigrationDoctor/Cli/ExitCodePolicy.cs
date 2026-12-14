using MigrationDoctor.Models;

namespace MigrationDoctor.Cli;

/// <summary>
/// Maps a finished <see cref="MigrationReport"/> to the process exit code of the <c>check</c> command.
/// </summary>
public static class ExitCodePolicy
{
    public static int For(MigrationReport report, bool strict)
    {
        if (report.ErrorCount > 0)
        {
            return 1;
        }

        if (strict && report.WarningCount > 0)
        {
            return 1;
        }

        // Finding nothing at all without --since-ref usually means a wrong path or filter.
        // In strict mode, don't let that pass as a green check.
        if (strict && report.NothingScanned && string.IsNullOrWhiteSpace(report.SinceGitRef))
        {
            return 1;
        }

        return 0;
    }
}
