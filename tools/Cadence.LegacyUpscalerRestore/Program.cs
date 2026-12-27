using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cadence.LegacyUpscalerRestore;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help", StringComparer.OrdinalIgnoreCase) || args.Contains("-h", StringComparer.OrdinalIgnoreCase))
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }

        string? gameDirectory = null;
        bool apply = false;
        bool dryRun = false;
        bool confirmRemove = false;
        bool keepBackups = false;
        bool yes = false;
        bool jsonOutput = false;

        foreach (string arg in args)
        {
            switch (arg.ToLowerInvariant())
            {
                case "--apply":
                    apply = true;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--confirm-remove":
                    confirmRemove = true;
                    break;
                case "--keep-backups":
                    keepBackups = true;
                    break;
                case "--yes":
                    yes = true;
                    break;
                case "--json":
                    jsonOutput = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        Console.Error.WriteLine($"Unknown option: {arg}");
                        PrintUsage();
                        return 2;
                    }

                    if (gameDirectory is not null)
                    {
                        Console.Error.WriteLine($"Unexpected extra positional argument: {arg}");
                        PrintUsage();
                        return 2;
                    }

                    gameDirectory = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            Console.Error.WriteLine("Missing required <game-directory> argument.");
            PrintUsage();
            return 2;
        }

        if (apply && dryRun)
        {
            Console.Error.WriteLine("Cannot specify both --dry-run and --apply.");
            return 2;
        }

        var restorer = new LegacyUpscalerRestorer();

        if (!apply)
        {
            LegacyRestoreReport dryReport = restorer.InspectDryRun(gameDirectory);
            WriteReport(dryReport, jsonOutput);
            return ExitCodeForStatus(dryReport.Status);
        }

        LegacyRestoreReport plan = restorer.InspectDryRun(gameDirectory);
        if (plan.Status != LegacyRestoreOverallStatus.DryRunReady)
        {
            WriteReport(plan, jsonOutput);
            return ExitCodeForStatus(plan.Status);
        }

        int plannedRestores = plan.Files.Count(f => f.PlannedAction == LegacyRestoreAction.RestoreFromBackup);
        int plannedRemovals = plan.Files.Count(f => f.PlannedAction == LegacyRestoreAction.RemoveDeployedFile);

        if (!yes)
        {
            PrintHumanReport(plan);
            Console.WriteLine();
            Console.Write($"Apply planned changes ({plannedRestores} restore(s), {plannedRemovals} eligible removal(s))? [y/N]: ");
            string? answer = Console.ReadLine();
            if (!IsYes(answer))
            {
                Console.WriteLine("Aborted. No files were modified.");
                return 0;
            }
        }

        bool allowRemoval = confirmRemove;
        if (!allowRemoval && plannedRemovals > 0 && !yes)
        {
            Console.WriteLine();
            Console.WriteLine($"Files eligible for removal (HadOriginal=false, verified DeployedSha256):");
            foreach (LegacyRestoreFileResult file in plan.Files.Where(f => f.PlannedAction == LegacyRestoreAction.RemoveDeployedFile))
            {
                Console.WriteLine($"  - {file.RelativePath}");
            }
            Console.Write($"Permanently remove these {plannedRemovals} file(s)? [y/N]: ");
            allowRemoval = IsYes(Console.ReadLine());
        }

        LegacyRestoreReport result = restorer.ExecuteRestore(gameDirectory, allowFileRemoval: allowRemoval, keepBackups: keepBackups);
        WriteReport(result, jsonOutput);
        return ExitCodeForStatus(result.Status);
    }

    private static bool IsYes(string? input) =>
        input is not null &&
        (input.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ||
         input.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static int ExitCodeForStatus(LegacyRestoreOverallStatus status) => status switch
    {
        LegacyRestoreOverallStatus.DryRunReady => 0,
        LegacyRestoreOverallStatus.CompletedCleanly => 0,
        LegacyRestoreOverallStatus.NoManifestFound => 0,
        LegacyRestoreOverallStatus.PartiallyRestored => 1,
        LegacyRestoreOverallStatus.MalformedManifest => 3,
        LegacyRestoreOverallStatus.UnsafeManifestPath => 4,
        _ => 1
    };

    private static void WriteReport(LegacyRestoreReport report, bool jsonOutput)
    {
        if (jsonOutput)
        {
            Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
            return;
        }

        PrintHumanReport(report);
    }

    private static void PrintHumanReport(LegacyRestoreReport report)
    {
        Console.WriteLine("Cadence Legacy Upscaler Restore Utility (Standalone)");
        Console.WriteLine("Note: Cadence no longer manages third-party upscalers. This tool only inspects/restores legacy .consolemode-upscaler-manifest.json records.");
        Console.WriteLine();
        Console.WriteLine($"Game directory : {report.GameDirectory}");
        Console.WriteLine($"Manifest path  : {report.ManifestPath}");
        Console.WriteLine($"Mode           : {(report.IsDryRun ? "Dry-run (read-only)" : "Apply")}");
        Console.WriteLine($"Status         : {report.Status}");

        if (report.Files.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Entries:");
            foreach (LegacyRestoreFileResult file in report.Files)
            {
                Console.WriteLine($"  [{file.Outcome,-15}] ({file.PlannedAction,-18}) {file.RelativePath}");
                Console.WriteLine($"      {file.Reason}");
            }
        }

        if (report.Warnings.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Notes / Warnings:");
            foreach (string warning in report.Warnings)
            {
                Console.WriteLine($"  - {warning}");
            }
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage:
              Cadence.LegacyUpscalerRestore <game-directory> [--dry-run] [--apply] [--confirm-remove] [--keep-backups] [--yes] [--json]

            Options:
              --dry-run         Inspect and report planned actions without modifying files (default).
              --apply           Execute verified restores from .cmpro.orig backups.
              --confirm-remove  Allow removing verified HadOriginal=false deployed files.
              --keep-backups    Keep .cmpro.orig backup files even after a clean restore.
              --yes             Skip interactive confirmation prompts (still requires --confirm-remove for deletions).
              --json            Output the report as JSON.
            """);
    }
}
