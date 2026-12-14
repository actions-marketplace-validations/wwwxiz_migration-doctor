using MigrationDoctor.Models;
using Spectre.Console;

namespace MigrationDoctor.Reporters;

/// <summary>
/// Renders a colorized zero-downtime migration safety report using Spectre.Console.
/// </summary>
public static class TerminalReporter
{
    public static void Render(MigrationReport report, IAnsiConsole? console = null)
    {
        var output = console ?? AnsiConsole.Console;

        var noChangedMigrations = report.NothingScanned && !string.IsNullOrWhiteSpace(report.SinceGitRef);
        var statusBadge = report.ErrorCount > 0
            ? "[bold red]HIGH DOWNTIME RISK[/]"
            : report.WarningCount > 0
                ? "[bold yellow]REVIEW REQUIRED[/]"
                : noChangedMigrations
                    ? "[bold green]NO MIGRATION CHANGES[/]"
                    : report.NothingScanned
                        ? "[bold yellow]NO MIGRATIONS FOUND[/]"
                        : "[bold green]ZERO-DOWNTIME SAFE[/]";

        var frameworks = report.FrameworksDetected.Count > 0
            ? string.Join(", ", report.FrameworksDetected)
            : "None detected";

        var grid = new Grid();
        grid.AddColumn();
        grid.AddColumn();
        grid.AddRow("[bold]Target:[/]", Markup.Escape(report.RootDirectory));
        grid.AddRow("[bold]Status:[/]", statusBadge);
        grid.AddRow("[bold]Migrations Scanned:[/]", $"{report.FilesScanned} file(s) ({report.TotalOperations} DDL/DML operations)");
        grid.AddRow("[bold]Frameworks:[/]", Markup.Escape(frameworks));
        var databaseLines = DatabaseEngineNames.Describe(report);
        if (databaseLines.Count > 0)
        {
            grid.AddRow("[bold]Database:[/]", Markup.Escape(string.Join(Environment.NewLine, databaseLines)));
        }

        if (report.SuppressedCount > 0)
        {
            grid.AddRow("[bold]Suppressed:[/]", $"{report.SuppressedCount} finding(s) hidden by migration-doctor-ignore comments");
        }

        grid.AddRow(
            "[bold]Hazards:[/]",
            $"[red]{report.ErrorCount} error(s)[/], [yellow]{report.WarningCount} warning(s)[/], [blue]{report.InfoCount} info[/]");

        var panel = new Panel(grid)
            .Header("[bold cyan] MigrationDoctor Report [/]")
            .Border(BoxBorder.Rounded)
            .BorderColor(report.ErrorCount > 0
                ? Color.Red
                : report.WarningCount > 0 || (report.NothingScanned && !noChangedMigrations)
                    ? Color.Yellow
                    : Color.Green);

        output.Write(panel);
        output.WriteLine();

        if (noChangedMigrations)
        {
            output.MarkupLine($"[green]No migration files changed since {Markup.Escape(report.SinceGitRef!)}. Nothing to check.[/]");
            return;
        }

        if (report.NothingScanned)
        {
            output.MarkupLine("[bold yellow]No migration files were found, so nothing was checked.[/]");
            output.MarkupLine("[yellow]Check the target path, --filter, and ignorePaths in .migrationdoctor.json. Run `migration-doctor list-frameworks` to see what is detected.[/]");
            return;
        }

        if (report.Hazards.Count == 0)
        {
            output.MarkupLine("[bold green]No zero-downtime hazards found. Safe to deploy![/]");
            return;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("[bold]Code[/]")
            .AddColumn("[bold]Severity[/]")
            .AddColumn("[bold]Location[/]")
            .AddColumn("[bold]Hazard & Zero-Downtime Fix[/]");

        foreach (var hazard in report.Hazards)
        {
            var sevText = hazard.Severity switch
            {
                HazardSeverity.Error => "[bold red]ERROR[/]",
                HazardSeverity.Warning => "[bold yellow]WARN[/]",
                _ => "[bold blue]INFO[/]"
            };

            var loc = $"{Markup.Escape(hazard.FilePath)}:[cyan]{hazard.LineNumber}[/]";
            var details = $"[bold]{Markup.Escape(hazard.Title)}[/]\n{Markup.Escape(hazard.Message)}\n[grey]Fix: {Markup.Escape(hazard.ExpandContractFix)}[/]";

            table.AddRow($"[bold]{Markup.Escape(hazard.Code)}[/]", sevText, loc, details);
        }

        output.Write(table);
    }
}
