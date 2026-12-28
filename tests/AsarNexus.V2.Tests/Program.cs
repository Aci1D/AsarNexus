using AsarNexus.V2.Tests;
using AsarNexus.V2.Tests.Integration;
using AsarNexus.V2.Tests.Live;

if (args is ["--integration-step01", var probePath, var runDirectory])
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("--integration-step01 is only supported on Windows.");
        return 2;
    }
    return Step01Integration.Run(probePath, runDirectory);
}

if (args.Length > 0 && string.Equals(args[0], "--live-coop-v1", StringComparison.Ordinal))
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("--live-coop-v1 is only supported on Windows.");
        return 2;
    }
    return await LiveCoopV1Runner.RunAsync(args);
}

if (args.Length > 0 && string.Equals(args[0], "--live-boot-step05", StringComparison.Ordinal))
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("--live-boot-step05 is only supported on Windows.");
        return 2;
    }
    return await LiveStep05BootRunner.RunAsync(args);
}

string? filter = null;
for (var i = 0; i < args.Length; i++)
{
    if (!string.Equals(args[i], "--filter", StringComparison.Ordinal))
    {
        Console.Error.WriteLine(
            $"Unknown argument '{args[i]}'. Usage: AsarNexus.V2.Tests [--filter <substring>]");
        return 2;
    }

    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
    {
        Console.Error.WriteLine("--filter requires a non-empty substring.");
        return 2;
    }

    filter = args[++i];
}

var registry = new TestRegistry();
AsarNexus.V2.Tests.Agent.BundleSuite.Register(registry);
AsarNexus.V2.Tests.Agent.TransportSuite.Register(registry);
AsarNexus.V2.Tests.Agent.BootstrapSuite.Register(registry);
AsarNexus.V2.Tests.Agent.PerfOverlayAgentSuite.Register(registry);
AsarNexus.V2.Tests.Control.DuplexSuite.Register(registry);
AsarNexus.V2.Tests.Control.WaitOwnershipSuite.Register(registry);
AsarNexus.V2.Tests.Coop.BondWireSuite.Register(registry);
AsarNexus.V2.Tests.Coop.CampaignCatalogSuite.Register(registry);
AsarNexus.V2.Tests.Coop.CoopPeerProtocolSuite.Register(registry);
if (OperatingSystem.IsWindows())
    AsarNexus.V2.Tests.Coop.NetworkReliabilitySuite.Register(registry);
AsarNexus.V2.Tests.Coop.CoopTmsAndDsWireSuite.Register(registry);
AsarNexus.V2.Tests.Coop.TmsStoreSuite.Register(registry);
AsarNexus.V2.Tests.Coop.MatchRunnerSuite.Register(registry);
AsarNexus.V2.Tests.Coop.DsLifecycleConvergenceSuite.Register(registry);
AsarNexus.V2.Tests.Coop.LobbyProjectorSuite.Register(registry);
AsarNexus.V2.Tests.Coop.RoomAuthoritySuite.Register(registry);
AsarNexus.V2.Tests.Coop.CoopNativeFramesSuite.Register(registry);
AsarNexus.V2.Tests.Coop.CoopClientCoordinatorSuite.Register(registry);
AsarNexus.V2.Tests.Coop.ClientConvergenceSuite.Register(registry);
AsarNexus.V2.Tests.Coop.CoopSavePipelineSuite.Register(registry);
AsarNexus.V2.Tests.Coop.CoopEndgameSuite.Register(registry);
AsarNexus.V2.Tests.Converter.ConverterSuite.Register(registry);
AsarNexus.V2.Tests.Converter.WgsSavesSuite.Register(registry);
AsarNexus.V2.Tests.Converter.ConversionWorkerSuite.Register(registry);
AsarNexus.V2.Tests.Converter.TierAPerfSuite.Register(registry);
AsarNexus.V2.Tests.DsCache.DsCacheSuite.Register(registry);
AsarNexus.V2.Tests.DsCache.Step05ContractsSuite.Register(registry);
AsarNexus.V2.Tests.Networking.NetworkingSuite.Register(registry);
AsarNexus.V2.Tests.Supervisor.SupervisorSuite.Register(registry);
AsarNexus.V2.Tests.Coop.Wave60P0RegressionSuite.Register(registry);
AsarNexus.V2.Tests.Coop.Wave60LifecycleP0Suite.Register(registry);
AsarNexus.V2.Tests.Converter.Wave60ConverterDsCacheP0Suite.Register(registry);
AsarNexus.V2.Tests.Ui.M3MotionAndThemeSuite.Register(registry);
AsarNexus.V2.Tests.VirtualLan.VirtualLanSuite.RegisterOffscreenUi(registry);
AsarNexus.V2.Tests.Ui.LauncherUiViewModelSuite.Register(registry);
AsarNexus.V2.Tests.VirtualLan.VirtualLanSuite.Register(registry);

return await TestRunner.RunAsync(registry.Cases, filter);
