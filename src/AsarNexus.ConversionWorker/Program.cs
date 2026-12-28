using System.Globalization;
using System.Runtime.Versioning;
using AsarNexus.Contracts.Control;

namespace AsarNexus.ConversionWorker;

[SupportedOSPlatform("windows")]
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage(Console.Error);
            return 2;
        }

        if (args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(Console.Out);
            return 0;
        }

        if (args[0] == "--self-check-aot")
            return WorkerCli.RunSelfCheckAot(args);

        using var processCts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            try { processCts.Cancel(); }
            catch (ObjectDisposedException) { }
        };
        Console.CancelKeyPress += onCancel;

        try
        {
            if (IsDirectCommand(args[0]))
                return WorkerCli.RunCommandAsync(args, processCts.Token).GetAwaiter().GetResult();

            if (TryParseDaemonArgs(args, out var jobPipe, out var context, out var testDelayMs))
                return WorkerPipeHost.RunAsync(jobPipe, context, testDelayMs, processCts.Token).GetAwaiter().GetResult();

            throw new CliArgumentException($"Unrecognized command or options starting with '{args[0]}'.");
        }
        catch (CliArgumentException ex)
        {
            Console.Error.WriteLine($"ARGUMENT_ERROR: {ex.Message}");
            PrintUsage(Console.Error);
            return 2;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("[OPERATION_CANCELLED] Worker process cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"WORKER_FATAL: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static bool IsDirectCommand(string token) => token is
        WorkerCommands.ConvertPc or
        WorkerCommands.BuildDsOverlay or
        WorkerCommands.BuildDsStandalone or
        WorkerCommands.VerifyCache or
        WorkerCommands.WgsSaves;

    private static bool TryParseDaemonArgs(
        string[] args,
        out string jobPipe,
        out WorkerExecutionContext context,
        out int testDelayMs)
    {
        jobPipe = string.Empty;
        string? agentPipe = null;
        string? injectorDir = null;
        string? probeExe = null;
        var menuOnly = false;
        testDelayMs = 0;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--job-pipe":
                    jobPipe = WorkerCli.RequireValue(args, ref i, "--job-pipe");
                    break;
                case "--agent-pipe":
                    agentPipe = WorkerCli.RequireValue(args, ref i, "--agent-pipe");
                    break;
                case "--injector-dir":
                    injectorDir = WorkerCli.RequireValue(args, ref i, "--injector-dir");
                    break;
                case "--probe-exe":
                    probeExe = WorkerCli.RequireValue(args, ref i, "--probe-exe");
                    break;
                case "--menu-only":
                    menuOnly = true;
                    break;
                case "--test-delay-ms":
                    var rawDelay = WorkerCli.RequireValue(args, ref i, "--test-delay-ms");
                    if (!int.TryParse(rawDelay, NumberStyles.Integer, CultureInfo.InvariantCulture, out testDelayMs) ||
                        testDelayMs < 0 || testDelayMs > 600_000)
                    {
                        throw new CliArgumentException($"Invalid --test-delay-ms value: '{rawDelay}'.");
                    }
                    break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                        throw new CliArgumentException($"Unknown daemon option: '{args[i]}'.");
                    context = new WorkerExecutionContext();
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(jobPipe))
            throw new CliArgumentException("Daemon mode requires --job-pipe <pipeName>.");

        context = new WorkerExecutionContext(agentPipe, injectorDir, probeExe, menuOnly);
        return true;
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("AsarNexus.ConversionWorker (NativeAOT)");
        writer.WriteLine("Usage:");
        writer.WriteLine("  AsarNexus.ConversionWorker --self-check-aot [--injector-dir <dir>]");
        writer.WriteLine("  AsarNexus.ConversionWorker --job-pipe <pipe> [--agent-pipe <pipe>] [--injector-dir <dir>] [--probe-exe <exe>]");
        writer.WriteLine("  AsarNexus.ConversionWorker convert-pc --source <x1Root> --output <pcOutDir> [--agent-pipe <pipe>] [--probe-exe <exe>] [--injector-dir <dir>] [--replace | --menu-only] [--json]");
        writer.WriteLine("  AsarNexus.ConversionWorker build-ds-overlay --source <x1Root> --output <dsOverlayOut> [--replace] [--json]");
        writer.WriteLine("  AsarNexus.ConversionWorker build-ds-standalone --source <x1Root> --output <dsStandaloneOut> [--ds-base <unpackedDsRoot>] [--replace] [--json]");
        writer.WriteLine("  AsarNexus.ConversionWorker verify-cache --kind pc|ds-overlay|ds-standalone --path <targetDir> [--full] [--json]");
        writer.WriteLine("  AsarNexus.ConversionWorker wgs-saves --action list|backup|restore|delete|recover|controls-apply|controls-repair --backup-dir <dir> [--save-path <path>] [--save-id <id>] [--backup-id <id>] [--label <label>] [--recovery-id <id>] [--squad <key>] [--scan <key>] [--help-key <key>] [--json]");
    }
}
