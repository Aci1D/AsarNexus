using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsarNexus.Contracts.Control;
using AsarNexus.Contracts.Coop;
using AsarNexus.Contracts.Environment;
using AsarNexus.Contracts.Networking;
using AsarNexus.Launcher.Client;
using AsarNexus.Launcher.Localization;
using AsarNexus.Launcher.ViewModels;
using AsarNexus.Launcher.Views;
using AsarNexus.Launcher.VirtualLan;
using AsarNexus.Probe.Core.Agent;
using AsarNexus.Probe.Core.Host;
using AsarNexus.Probe.Core.Networking;
using AsarNexus.Probe.Core.Platform;
using AsarNexus.V2.Tests.Ui;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Embedding;
using Avalonia.Controls.Embedding.Offscreen;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.VisualTree;

namespace AsarNexus.V2.Tests.VirtualLan;

internal static class VirtualLanSuite
{
    public static void Register(TestRegistry registry)
    {
        registry.Add("VirtualLan", "JoinCode_RoundTripValidationAndCoopInvitePreservation",
            JoinCode_RoundTripValidationAndCoopInvitePreservation);
        registry.Add("VirtualLan", "JoinCode_BoundsAndMalformedBrotli",
            JoinCode_BoundsAndMalformedBrotli);
        registry.Add("VirtualLan", "ConfigBuilder_NoTunWhitelistAndSecretRedaction",
            ConfigBuilder_NoTunWhitelistAndSecretRedaction);
        registry.Add("VirtualLan", "CliParser_AndRuntimeHashVerification",
            CliParser_AndRuntimeHashVerification);
        registry.Add("VirtualLan", "CoopViewModel_HostStartPreservesManualDraftAndMatchesRoomNetwork",
            CoopViewModel_HostStartPreservesManualDraftAndMatchesRoomNetworkAsync);
        registry.Add("VirtualLan", "CoopViewModel_GuestJoinCodeConnectsVlanAndInvokesExistingJoinStaging",
            CoopViewModel_GuestJoinCodeConnectsVlanAndInvokesExistingJoinStagingAsync);
        registry.Add("VirtualLan", "ShellViewModel_CloseDialogDisablesKeepBackgroundWhileVlanActive",
            ShellViewModel_CloseDialogDisablesKeepBackgroundWhileVlanActiveAsync);
        registry.Add("VirtualLan", "LiveCore_MultiGuestCoopRoomTcpTlsAndUdpProbeAndGameRelay",
            LiveCore_MultiGuestCoopRoomTcpTlsAndUdpProbeAndGameRelayAsync);
    }

    public static void RegisterOffscreenUi(TestRegistry registry)
    {
        registry.Add("VirtualLan", "OffscreenCoopCard_RendersCleanlyInZhCnAndEnUs",
            OffscreenCoopCard_RendersCleanlyInZhCnAndEnUs);
    }

    private static VirtualLanException ExpectVlanError(Action action, string context)
    {
        try
        {
            action();
        }
        catch (VirtualLanException ex)
        {
            return ex;
        }
        throw new InvalidOperationException($"{context} did not throw VirtualLanException.");
    }

    private static void JoinCode_RoundTripValidationAndCoopInvitePreservation()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var fp = SHA256.HashData("sample certificate"u8);
        const string name = "asar-6c80ac4a7c655b14";
        const string secret = "7be807552ad7e8d7e0d684f5ec835b5f";
        string[] peers = ["tcp://public.easytier.top:11010", "https://etnode.zkitefly.eu.org/node2"];
        var network = new CoopNetworkOptions("0.0.0.0", 1343, "127.0.0.1:23431", "127.0.0.1:23431");
        var inviteUri = CoopInviteWire.CreateInviteUri(
            network, Guid.Parse("85f064b1-b4b1-4203-8997-bc6e6b861a13"), 1,
            "e94246b125ec275ac1fb0a55ac20a4f2", fp, now.AddHours(2), now);

        var code = VirtualLanJoinCode.Encode(
            networkName: name,
            networkSecret: secret,
            hostVirtualIp: "10.126.126.1",
            hostTcpPort: 1343,
            hostUdpPort: 1343,
            localTcpPort: 23431,
            localUdpPort: 23431,
            relayPeers: peers,
            coopInviteUri: inviteUri,
            now: now);

        TestAssert.True(code.StartsWith("asarnexus-lan://v2/", StringComparison.Ordinal), "New join codes use v2");

        var parsed = VirtualLanJoinCode.Parse(code, now);
        TestAssert.Equal(name, parsed.NetworkName, "NetworkName roundtrip");
        TestAssert.Equal(secret, parsed.NetworkSecret, "NetworkSecret roundtrip");
        TestAssert.Equal("10.126.126.1", parsed.HostVirtualIp, "HostVirtualIp roundtrip");
        TestAssert.Equal(1343, parsed.HostTcpPort, "HostTcpPort roundtrip");
        TestAssert.Equal(1343, parsed.HostUdpPort, "HostUdpPort roundtrip");
        TestAssert.Equal(23431, parsed.LocalTcpPort, "LocalTcpPort roundtrip");
        TestAssert.Equal(23431, parsed.LocalUdpPort, "LocalUdpPort roundtrip");
        TestAssert.Equal(2, parsed.RelayPeers.Count, "RelayPeers count");
        TestAssert.Equal(inviteUri, parsed.CoopInviteUri,
            "Embedded CoopInviteWire URI must be preserved untouched.");
        TestAssert.Equal("127.0.0.1:23431", parsed.ParsedInvite.AdvertisedTcpEndpoint, "Parsed invite TCP endpoint");

        var legacyJson = $$"""{"v":1,"net":"{{name}}","sec":"{{secret}}","hip":"10.126.126.1","htp":1343,"hup":1343,"ltp":23431,"lup":23431,"peers":["{{peers[0]}}","{{peers[1]}}"],"inv":"{{inviteUri}}"}""";
        var legacyCode = "asarnexus-lan://v1/" + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(legacyJson));
        var compressionOnly = PackV2(Encoding.UTF8.GetBytes(legacyJson.Replace("\"v\":1", "\"v\":2", StringComparison.Ordinal)));
        var legacy = VirtualLanJoinCode.Parse(legacyCode, now);
        TestAssert.Equal(parsed.ParsedInvite, legacy.ParsedInvite, "Existing v1 links preserve the same co-op invite");
        TestAssert.Equal(secret, legacy.NetworkSecret, "Existing v1 links preserve LAN credentials");
        Console.WriteLine($"Virtual LAN link lengths (ASCII bytes) v1={legacyCode.Length} compressed-only={compressionOnly.Length} v2={code.Length}");
        TestAssert.True(code.Length < compressionOnly.Length && compressionOnly.Length < legacyCode.Length,
            "Brotli and removing the inner encoding each reduce the same sample");

        // Reject port 1343 collision on guest local forward port.
        var portConflict = ExpectVlanError(() =>
            VirtualLanJoinCode.Encode(
                "asar-0123456789ab", "0123456789abcdef0123456789abcdef",
                "10.126.126.1", 1343, 1343, 1343, 23431,
                ["tcp://public.easytier.top:11010"], inviteUri, now),
            "Port 1343 conflict");
        TestAssert.Equal("VLAN_CODE_PORT_INVALID", portConflict.Code, "Port conflict error code");

        // Reject public/non-private host virtual IP.
        var badIp = ExpectVlanError(() =>
            VirtualLanJoinCode.Encode(
                "asar-0123456789ab", "0123456789abcdef0123456789abcdef",
                "8.8.8.8", 1343, 1343, 23431, 23431,
                ["tcp://public.easytier.top:11010"], inviteUri, now),
            "Non-private host virtual IP");
        TestAssert.Equal("VLAN_CODE_INVALID", badIp.Code, "Non-private IP error code");

        // Reject expired embedded co-op invite.
        var expired = ExpectVlanError(() => VirtualLanJoinCode.Parse(code, now.AddHours(3)), "Expired embedded invite");
        TestAssert.Equal("INVITE_EXPIRY_INVALID", expired.Code, "Expired invite preserves CoopInviteWire error code");

        // Reject tampered join code.
        var badFormat = ExpectVlanError(() => VirtualLanJoinCode.Parse("asarnexus-lan://v1/not-valid!!!", now), "Tampered code");
        TestAssert.Equal("VLAN_CODE_INVALID", badFormat.Code, "Tampered join code error");
    }

    private static void JoinCode_BoundsAndMalformedBrotli()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var network = new CoopNetworkOptions("0.0.0.0", 1343, "127.0.0.1:23431", "127.0.0.1:23431");
        var invite = CoopInviteWire.CreateInviteUri(network, Guid.NewGuid(), 1, new string('a', 32), new byte[32], now.AddHours(1), now);
        var code = VirtualLanJoinCode.Encode("asar-test0123456", "0123456789abcdef", "10.126.126.1", 1343, 1343,
            23431, 23431, ["tcp://relay.example.com:11010"], invite, now);
        var compressed = Base64Url.DecodeFromChars(code.AsSpan(VirtualLanJoinCode.Prefix.Length));
        var expanded = new byte[VirtualLanJoinCode.MaxJsonBytes + 1];
        TestAssert.True(BrotliDecoder.TryDecompress(compressed, expanded, out var written), "v2 payload uses Brotli");
        using var document = JsonDocument.Parse(expanded.AsMemory(0, written));
        TestAssert.Equal(JsonValueKind.Object, document.RootElement.GetProperty("inv").ValueKind, "v2 embeds the invite object");
        var duplicateField = document.RootElement.GetRawText().Replace("\"gen\":1", "\"gen\":1,\"gen\":1", StringComparison.Ordinal);
        TestAssert.Equal("INVITE_PAYLOAD_INVALID",
            ExpectVlanError(() => VirtualLanJoinCode.Parse(PackV2(Encoding.UTF8.GetBytes(duplicateField)), now),
                "Duplicate inner invite field").Code, "CoopInviteWire validates the reconstructed URI");

        expanded.AsSpan(written).Fill((byte)' ');
        TestAssert.Equal(invite, VirtualLanJoinCode.Parse(PackV2(expanded.AsSpan(0, VirtualLanJoinCode.MaxJsonBytes)), now).CoopInviteUri,
            "The exact decompression limit is accepted");
        TestAssert.Equal("VLAN_CODE_TOO_LONG", ExpectVlanError(() => VirtualLanJoinCode.Parse(PackV2(expanded), now),
            "Oversized expansion").Code, "Reject compressed payloads exceeding the decompression limit");

        foreach (var prefix in new[] { "asarnexus-lan://v1/", "asarnexus-lan://v2/" })
        {
            TestAssert.Equal("VLAN_CODE_TOO_LONG", ExpectVlanError(() => VirtualLanJoinCode.Parse(
                prefix + new string('a', VirtualLanJoinCode.MaxCodeBytes - prefix.Length + 1), now),
                "Oversized link").Code, "Both versions enforce the link length limit");
            TestAssert.Equal($"prefix {prefix}[REDACTED]",
                VirtualLanJoinCode.RedactSecrets("prefix " + prefix + "encoded-secret", networkName: "asarnexus-lan"),
                "Redaction detects the link before replacing a network name that overlaps its scheme");
        }

        foreach (byte[] invalid in new[] { compressed[..^1], [.. compressed, 0] })
        {
            TestAssert.Equal("VLAN_CODE_INVALID", ExpectVlanError(() => VirtualLanJoinCode.Parse(
                VirtualLanJoinCode.Prefix + Base64Url.EncodeToString(invalid), now),
                "Incomplete Brotli stream or trailing bytes").Code, "Only one complete Brotli stream is accepted");
        }
    }

    private static string PackV2(ReadOnlySpan<byte> json)
    {
        var compressed = new byte[BrotliEncoder.GetMaxCompressedLength(json.Length)];
        TestAssert.True(BrotliEncoder.TryCompress(json, compressed, out var written, quality: 11, window: 22),
            "Fixture compression succeeds");
        return VirtualLanJoinCode.Prefix + Base64Url.EncodeToString(compressed.AsSpan(0, written));
    }

    private static void ConfigBuilder_NoTunWhitelistAndSecretRedaction()
    {
        var hostToml = EasyTierConfigBuilder.BuildHostToml(
            instanceName: "asarnexus-host-test",
            hostname: "Host \"Inject\"\nBad",
            networkName: "asar-net12345",
            networkSecret: "secret-token-0123456789abcdef",
            hostVirtualIp: "10.126.126.1",
            hostTcpPort: 1344,
            hostUdpPort: 1343,
            relayPeers: ["tcp://relay.example.com:11010"]);

        TestAssert.True(hostToml.Contains("no_tun = true", StringComparison.Ordinal), "Host TOML enables no_tun");
        TestAssert.True(hostToml.Contains("tcp_whitelist = [\"1344\"]", StringComparison.Ordinal), "Host TOML sets tcp_whitelist");
        TestAssert.True(hostToml.Contains("udp_whitelist = [\"1343\"]", StringComparison.Ordinal), "Host TOML sets udp_whitelist");
        TestAssert.True(hostToml.Contains("relay_network_whitelist = \"\"", StringComparison.Ordinal), "Host TOML disables third-party relay");
        TestAssert.True(!hostToml.Contains("bind_device = false", StringComparison.Ordinal), "Remote relay should keep default bind_device");
        TestAssert.True(hostToml.Contains("hostname = \"HostInjectBad\"", StringComparison.Ordinal),
            "Hostname must be sanitized against TOML injection.");

        var loopbackToml = EasyTierConfigBuilder.BuildHostToml(
            instanceName: "asarnexus-host-loopback",
            hostname: "HostLoop",
            networkName: "asar-net12345",
            networkSecret: "secret-token-0123456789abcdef",
            hostVirtualIp: "10.126.126.1",
            hostTcpPort: 1343,
            hostUdpPort: 1343,
            relayPeers: ["tcp://127.0.0.1:11010"]);
        TestAssert.True(loopbackToml.Contains("bind_device = false", StringComparison.Ordinal),
            "Loopback relay URI must automatically disable bind_device.");

        var guestToml = EasyTierConfigBuilder.BuildGuestToml(
            instanceName: "asarnexus-guest-test",
            hostname: "Guest01",
            networkName: "asar-net12345",
            networkSecret: "secret-token-0123456789abcdef",
            hostVirtualIp: "10.126.126.1",
            hostTcpPort: 1344,
            hostUdpPort: 1343,
            localTcpPort: 23431,
            localUdpPort: 23432,
            relayPeers: ["tcp://relay.example.com:11010"]);

        TestAssert.True(guestToml.Contains("dhcp = true", StringComparison.Ordinal), "Guest TOML enables dhcp");
        TestAssert.True(guestToml.Contains("proto = \"tcp\"", StringComparison.Ordinal), "Guest TOML includes tcp forward");
        TestAssert.True(guestToml.Contains("bind_addr = \"127.0.0.1:23431\"", StringComparison.Ordinal), "Guest TOML tcp bind_addr");
        TestAssert.True(guestToml.Contains("dst_addr = \"10.126.126.1:1344\"", StringComparison.Ordinal), "Guest TOML tcp dst_addr");
        TestAssert.True(guestToml.Contains("proto = \"udp\"", StringComparison.Ordinal), "Guest TOML includes udp forward");
        TestAssert.True(guestToml.Contains("bind_addr = \"127.0.0.1:23432\"", StringComparison.Ordinal), "Guest TOML udp bind_addr");
        TestAssert.True(guestToml.Contains("dst_addr = \"10.126.126.1:1343\"", StringComparison.Ordinal), "Guest TOML udp dst_addr");

        var (valid, invalid) = EasyTierConfigBuilder.ParsePeerList("relay.example.com:11010\nudp://1.2.3.4:11010\nbad\"quote\nftp://bad.host:21");
        TestAssert.Equal(2, valid.Count, "Valid relay count");
        TestAssert.Equal("tcp://relay.example.com:11010", valid[0], "Implicit tcp:// normalization");
        TestAssert.Equal("udp://1.2.3.4:11010", valid[1], "Explicit udp:// normalization");
        TestAssert.Equal(2, invalid.Count, "Invalid relay count");

        var redacted = VirtualLanJoinCode.RedactSecrets(
            "config network_name=asar-net12345 secret=secret-token-0123456789abcdef code=asarnexus-lan://v1/abcdef",
            "secret-token-0123456789abcdef",
            "asar-net12345");
        TestAssert.True(!redacted.Contains("secret-token-0123456789abcdef", StringComparison.Ordinal), "Redacted secret");
        TestAssert.True(!redacted.Contains("asar-net12345", StringComparison.Ordinal), "Redacted network name");
        TestAssert.True(!redacted.Contains("abcdef", StringComparison.Ordinal), "Redacted join code payload");

        var settings = LauncherSettings.CreateDefault() with
        {
            VirtualLanDraft = new VirtualLanDraft("tcp://my-relay.example.com:11010"),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, LauncherSettingsJsonContext.Default.LauncherSettings);
        var roundtrip = JsonSerializer.Deserialize(bytes, LauncherSettingsJsonContext.Default.LauncherSettings);
        TestAssert.True(roundtrip is not null, "Settings deserialized");
        TestAssert.Equal("tcp://my-relay.example.com:11010", roundtrip!.VirtualLanDraft.CustomRelayNodes, "VirtualLanDraft persisted");
    }

    private static void CliParser_AndRuntimeHashVerification()
    {
        const string sampleJson = """
        [
          {
            "cidr": "10.126.126.1/24",
            "ipv4": "10.126.126.1",
            "hostname": "asar-host",
            "cost": "Local",
            "lat_ms": "-",
            "tunnel_proto": "-",
            "nat_type": "Unknown"
          },
          {
            "cidr": "10.126.126.2/24",
            "ipv4": "10.126.126.2",
            "hostname": "asar-guest1",
            "cost": "p2p",
            "lat_ms": "14.5",
            "tunnel_proto": "udp",
            "nat_type": "Restricted"
          },
          {
            "cidr": "10.126.126.3/24",
            "ipv4": "10.126.126.3",
            "hostname": "asar-guest2",
            "cost": "relay",
            "lat_ms": "48.0",
            "tunnel_proto": "tcp",
            "nat_type": "Symmetric"
          },
          {
            "cidr": "",
            "ipv4": "",
            "hostname": "PublicServer_ChinoKou-阿里云",
            "cost": "p2p",
            "lat_ms": "18.0",
            "tunnel_proto": "wss",
            "nat_type": "Unknown"
          }
        ]
        """;

        TestAssert.True(EasyTierCliParser.TryParsePeerList(sampleJson, out var peers), "Valid UTF-8 peer JSON parses");
        TestAssert.Equal(4, peers.Count, "Parsed 4 peers");
        TestAssert.True(peers[0].IsLocal && peers[0].Ipv4 == "10.126.126.1" && !peers[0].HasActiveTunnel, "Peer 0 is Local host");
        TestAssert.True(!peers[1].IsLocal && peers[1].IsDirect && peers[1].HasActiveTunnel && peers[1].LatencyMs == 14.5, "Peer 1 is P2P direct");
        TestAssert.True(!peers[2].IsLocal && !peers[2].IsDirect && peers[2].HasActiveTunnel && peers[2].LatencyMs == 48.0, "Peer 2 is relayed");
        TestAssert.True(!peers[3].IsLocal && string.IsNullOrEmpty(peers[3].Ipv4) && peers[3].HasActiveTunnel && peers[3].Hostname == "PublicServer_ChinoKou-阿里云", "Peer 3 is connected UTF-8 shared relay");
        TestAssert.True(!EasyTierCliParser.TryParsePeerList("{not-an-array", out _), "Malformed JSON returns false");

        var tempDir = Path.Combine(Path.GetTempPath(), "asarnexus-vlan-hash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var missing = EasyTierRuntimeManager.InspectDirectory(tempDir, verifyHashes: true);
            TestAssert.True(!missing.IsReady, "Empty dir is not ready");
            TestAssert.Equal("VLAN_RUNTIME_MISSING", missing.DiagnosticCode, "Missing diagnostic code");

            File.WriteAllText(Path.Combine(tempDir, VirtualLanRuntimeDescriptor.CoreFileName), "tampered-core");
            File.WriteAllText(Path.Combine(tempDir, VirtualLanRuntimeDescriptor.CliFileName), "tampered-cli");
            var missingPacket = EasyTierRuntimeManager.InspectDirectory(tempDir, verifyHashes: true);
            TestAssert.True(!missingPacket.IsReady, "Missing Packet.dll must fail inspection");
            TestAssert.Equal("VLAN_RUNTIME_MISSING", missingPacket.DiagnosticCode, "Missing Packet.dll diagnostic code");

            File.WriteAllText(Path.Combine(tempDir, VirtualLanRuntimeDescriptor.PacketDllFileName), "tampered-packet");
            var tampered = EasyTierRuntimeManager.InspectDirectory(tempDir, verifyHashes: true);
            TestAssert.True(!tampered.IsReady, "Tampered binaries must fail verification");
            TestAssert.Equal("VLAN_RUNTIME_HASH_MISMATCH", tampered.DiagnosticCode, "Hash mismatch diagnostic code");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task CoopViewModel_HostStartPreservesManualDraftAndMatchesRoomNetworkAsync()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var fp = new byte[32];
        fp[0] = 0x42;
        var net = new CoopNetworkOptions("0.0.0.0", 1344, "127.0.0.1:23431", "127.0.0.1:23432");
        var invite1 = CoopInviteWire.CreateInviteUri(net, Guid.NewGuid(), 1, new string('1', 32), fp, now.AddHours(1), now);
        var invite2 = CoopInviteWire.CreateInviteUri(net, Guid.NewGuid(), 1, new string('2', 32), fp, now.AddHours(1), now);

        using var settings = new InMemorySettingsStore();
        settings.Update(s => s with
        {
            CoopNetworkDraft = new CoopNetworkDraft(
                HostMode: CoopHostMode.DedicatedUnattended,
                PlayerDisplayName: "ManualHost",
                ListenAddress: "192.168.1.50",
                ListenPort: 1344,
                AdvertisedTcpEndpoint: "frp.example.com:13431",
                AdvertisedUdpEndpoint: "frp.example.com:13432",
                UdpMatchesTcp: false),
        });

        var loc = new Loc { Language = AppLanguage.ZhCn };
        var fakeVlan = new FakeVirtualLanService(now);
        var fakeClipboard = new FakeClipboard();
        var fakeSup = new FakeCoopSupervisor();
        using var functionArea = new FunctionAreaViewModel(loc);
        using var snackbar = new SnackbarViewModel(loc);
        var dialog = new DialogHostViewModel(loc);
        using var serverVm = new ServerRuntimeViewModel(fakeSup, settings, functionArea, snackbar, loc);
        using var coop = new CoopViewModel(
            supervisor: fakeSup,
            settingsStore: settings,
            dialogService: dialog,
            clipboard: fakeClipboard,
            functionArea: functionArea,
            snackbar: snackbar,
            navigate: static _ => { },
            server: serverVm,
            localization: loc,
            clock: () => now,
            localIpProvider: static () => [],
            virtualLan: fakeVlan);

        TestAssert.True(coop.IsVlanStopped, "Initial VLAN state is stopped");

        // Starting without any configured relay node must fail explicitly and open relay expander.
        await coop.StartHostVlanCommand.ExecuteAsync(null);
        TestAssert.True(coop.IsVlanStopped, "Unconfigured relay must not start VLAN");
        TestAssert.True(coop.HasVlanError, "Unconfigured relay shows inline error");
        TestAssert.True(coop.IsVlanRelayExpanderOpen, "Unconfigured relay expands relay settings");
        TestAssert.Equal(0, fakeVlan.StartHostCalls, "No start call when relay missing");

        coop.VlanCustomRelayNodes = "tcp://relay.example.com:11010";
        TestAssert.True(coop.HasVlanCustomRelayNodes, "HasVlanCustomRelayNodes true when populated");
        coop.ClearVlanCustomRelayNodesCommand.Execute(null);
        TestAssert.Equal(string.Empty, coop.VlanCustomRelayNodes, "ClearVlanCustomRelayNodes clears relay input");
        TestAssert.True(!coop.HasVlanCustomRelayNodes, "HasVlanCustomRelayNodes false after clear");
        TestAssert.Equal(string.Empty, settings.Current.VirtualLanDraft.CustomRelayNodes, "Clearing relays persists empty draft");

        coop.VlanCustomRelayNodes = "tcp://relay.example.com:11010";
        await coop.StartHostVlanCommand.ExecuteAsync(null);
        TestAssert.True(coop.IsVlanHostActive, "VLAN host becomes active");
        TestAssert.Equal("0.0.0.0", coop.ListenAddress, "Temporary listen normalized to 0.0.0.0");
        TestAssert.Equal("1344", coop.ListenPortText, "Host TCP listen port preserved in tunnel");
        TestAssert.Equal("127.0.0.1:23431", coop.AdvertisedTcpEndpoint, "Auto-filled TCP endpoint");
        TestAssert.Equal("127.0.0.1:23432", coop.AdvertisedUdpEndpoint, "Auto-filled split UDP endpoint when TCP != 1343");
        TestAssert.True(!coop.UdpMatchesTcp, "Split UDP mode when HostTcpPort != 1343");
        TestAssert.True(coop.ShowVlanHostWaitingRoom, "Waiting for room creation before join code");
        TestAssert.True(!coop.CopyVlanJoinCodeCommand.CanExecute(null), "CopyJoinCode disabled before room opens");

        // Persisted manual co-op draft must remain untouched even if display name changes while VLAN is active.
        coop.PlayerDisplayName = "UpdatedName";
        var persistedWhileActive = settings.Current.CoopNetworkDraft;
        TestAssert.Equal("frp.example.com:13431", persistedWhileActive.AdvertisedTcpEndpoint, "Persisted TCP draft must not be polluted by VLAN");
        TestAssert.Equal("frp.example.com:13432", persistedWhileActive.AdvertisedUdpEndpoint, "Persisted UDP draft must not be polluted by VLAN");
        TestAssert.Equal("192.168.1.50", persistedWhileActive.ListenAddress, "Persisted ListenAddress must not be polluted");
        TestAssert.Equal(1344, persistedWhileActive.ListenPort, "Persisted ListenPort preserved");
        TestAssert.Equal("UpdatedName", persistedWhileActive.PlayerDisplayName, "Non-network draft change still saved");

        // Creating room while VLAN host is active must use exact tunnel ports/endpoints.
        await coop.CreateRoomCommand.ExecuteAsync(null);
        TestAssert.Equal(1, fakeSup.StartHostRequests.Count, "CreateRoom invoked StartHost");
        var startedNet = fakeSup.StartHostRequests[0].Network;
        TestAssert.Equal("0.0.0.0", startedNet.ListenAddress, "Room network ListenAddress matches VLAN host");
        TestAssert.Equal(1344, startedNet.ListenPort, "Room network ListenPort matches VLAN host whitelist");
        TestAssert.Equal("127.0.0.1:23431", startedNet.AdvertisedTcpEndpoint, "Room network TCP endpoint matches VLAN forward");
        TestAssert.Equal("127.0.0.1:23432", startedNet.AdvertisedUdpEndpoint, "Room network UDP endpoint matches VLAN forward");

        var room1 = new CoopRoomView(
            RoomId: Guid.NewGuid(),
            RoomGeneration: 1,
            RoomRevision: 1,
            Phase: CoopRoomPhase.OpenLobby,
            AdvertisedTcpEndpoint: "127.0.0.1:23431",
            AdvertisedUdpEndpoint: "127.0.0.1:23432",
            ActiveInviteUri: invite1,
            LeaderLobbyReady: false,
            LeaderLobbyBlockReason: null,
            Seats: []);
        coop.ApplyWorkspace(new WorkspaceSnapshot(
            ChannelLinkState.Connected, null,
            ChannelLinkState.Connected, new HostSnapshot("h", 1, 1, 1, 100, "OpenLobby", false, net, invite1, 1, 0, null, DateTimeOffset.UtcNow, room1),
            false, null, null));

        TestAssert.True(coop.ShowVlanHostCodeReady, "Join code ready after room opens");
        TestAssert.True(coop.CopyVlanJoinCodeCommand.CanExecute(null), "CopyJoinCode enabled");
        await coop.CopyVlanJoinCodeCommand.ExecuteAsync(null);
        var copied1 = VirtualLanJoinCode.Parse(fakeClipboard.LastText, now);
        TestAssert.Equal(invite1, copied1.CoopInviteUri, "Join code carries invite1");

        var room2 = room1 with { ActiveInviteUri = invite2, RoomRevision = 2 };
        coop.ApplyWorkspace(new WorkspaceSnapshot(
            ChannelLinkState.Connected, null,
            ChannelLinkState.Connected, new HostSnapshot("h", 1, 2, 2, 100, "OpenLobby", false, net, invite2, 1, 0, null, DateTimeOffset.UtcNow, room2),
            false, null, null));

        await coop.CopyVlanJoinCodeCommand.ExecuteAsync(null);
        var copied2 = VirtualLanJoinCode.Parse(fakeClipboard.LastText, now);
        TestAssert.Equal(invite2, copied2.CoopInviteUri, "Rotated invite reflected in join code");
        TestAssert.Equal(1, fakeVlan.StartHostCalls, "Virtual LAN did not restart on invite rotation");

        await coop.CloseRoomCommand.ExecuteAsync(null);
        TestAssert.Equal(1, fakeVlan.StopCalls, "Closing room stops active Virtual LAN");
        TestAssert.True(coop.IsVlanStopped, "Virtual LAN returns to stopped");

        // Original manual co-op configuration must be restored in the UI after stopping Virtual LAN.
        TestAssert.Equal("192.168.1.50", coop.ListenAddress, "Restored manual ListenAddress");
        TestAssert.Equal("1344", coop.ListenPortText, "Restored manual ListenPort");
        TestAssert.Equal("frp.example.com:13431", coop.AdvertisedTcpEndpoint, "Restored manual TCP endpoint");
        TestAssert.Equal("frp.example.com:13432", coop.AdvertisedUdpEndpoint, "Restored manual UDP endpoint");
        TestAssert.True(!coop.UdpMatchesTcp, "Restored manual UdpMatchesTcp");
    }

    private static async Task CoopViewModel_GuestJoinCodeConnectsVlanAndInvokesExistingJoinStagingAsync()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var fp = new byte[32];
        fp[0] = 0x77;
        var net = new CoopNetworkOptions("0.0.0.0", 1343, "127.0.0.1:23431", "127.0.0.1:23431");
        var invite = CoopInviteWire.CreateInviteUri(net, Guid.NewGuid(), 1, new string('b', 32), fp, now.AddHours(1), now);
        var joinCode = VirtualLanJoinCode.Encode(
            "asar-guestflow01", "0123456789abcdef0123456789abcdef",
            "10.126.126.1", 1343, 1343, 23431, 23431,
            ["tcp://public.easytier.top:11010"], invite, now);

        using var settings = new InMemorySettingsStore();
        var loc = new Loc { Language = AppLanguage.EnUs };
        var fakeVlan = new FakeVirtualLanService(now);
        var fakeSup = new FakeCoopSupervisor();
        using var functionArea = new FunctionAreaViewModel(loc);
        using var snackbar = new SnackbarViewModel(loc);
        var dialog = new DialogHostViewModel(loc);
        using var serverVm = new ServerRuntimeViewModel(fakeSup, settings, functionArea, snackbar, loc);
        using var coop = new CoopViewModel(
            supervisor: fakeSup,
            settingsStore: settings,
            dialogService: dialog,
            clipboard: new FakeClipboard(),
            functionArea: functionArea,
            snackbar: snackbar,
            navigate: static _ => { },
            server: serverVm,
            localization: loc,
            clock: () => now,
            localIpProvider: static () => [],
            virtualLan: fakeVlan);

        coop.VlanJoinCodeInput = "not-a-valid-code";
        await coop.JoinVlanCommand.ExecuteAsync(null);
        TestAssert.True(coop.HasVlanError, "Invalid code shows inline error");
        TestAssert.Equal(0, fakeVlan.JoinCalls, "Invalid code does not start Virtual LAN");
        TestAssert.Equal(0, fakeSup.JoinRoomRequests.Count, "Invalid code does not invoke JoinCoopRoom");

        coop.VlanJoinCodeInput = joinCode;
        await coop.JoinVlanCommand.ExecuteAsync(null);
        TestAssert.Equal(1, fakeVlan.JoinCalls, "Valid code starts Virtual LAN");
        TestAssert.True(coop.IsVlanGuestActive, "Guest Virtual LAN becomes active");
        TestAssert.Equal(invite, coop.JoinInviteUri, "JoinInviteUri populated with untouched invite");
        TestAssert.Equal(1, fakeSup.JoinRoomRequests.Count, "Existing JoinCoopRoom invoked automatically");
        TestAssert.Equal(invite, fakeSup.JoinRoomRequests[0].InviteUri, "JoinCoopRoom received exact invite URI");
        TestAssert.Equal(loc.Format("Coop.Vlan.Status.GuestDirectRtt", 12), coop.VlanStatusText, "Direct P2P shows measured RTT");

        // Relayed status must omit inflated OSPF placeholder latency and show clean relay status only.
        fakeVlan.SimulateGuestRelayWithInflatedLatency(543.0);
        TestAssert.Equal(loc["Coop.Vlan.Status.GuestRelay"], coop.VlanStatusText, "Relayed guest omits OSPF latency estimate");

        // Stopping Virtual LAN while joined to a room must leave the room first so the UI does not stay in the lobby.
        var guestRoom = new CoopRoomView(
            RoomId: Guid.NewGuid(),
            RoomGeneration: 1,
            RoomRevision: 1,
            Phase: CoopRoomPhase.OpenLobby,
            AdvertisedTcpEndpoint: "127.0.0.1:23431",
            AdvertisedUdpEndpoint: "127.0.0.1:23431",
            ActiveInviteUri: null,
            LeaderLobbyReady: false,
            LeaderLobbyBlockReason: null,
            Seats: []);
        coop.ApplyWorkspace(new WorkspaceSnapshot(
            ChannelLinkState.Connected,
            new AgentSnapshot("a", 1, 1, 100, "StagedWaiting", false, 0, 0, 0, null, null, null, DateTimeOffset.UtcNow, JoinedRoom: guestRoom, LocalSeatSlot: 1),
            ChannelLinkState.Connected, null,
            false, null, null));
        TestAssert.True(coop.IsInActiveRoom && coop.IsLocalAgentJoined, "Guest is inside active room");
        await coop.StopVlanCommand.ExecuteAsync(null);
        TestAssert.Equal(1, fakeSup.LeaveRoomCalls, "StopVlan in active guest room must invoke LeaveCoopRoom");
        TestAssert.True(coop.IsVlanStopped, "Virtual LAN stopped after leaving room");

        // Clear workspace back to detached before testing join failure rollback.
        coop.ApplyWorkspace(new WorkspaceSnapshot(
            ChannelLinkState.Connected, null,
            ChannelLinkState.Connected, null,
            false, null, null));

        // When JoinCoopRoom fails (e.g., TLS_HANDSHAKE_TIMEOUT), Virtual LAN must automatically stop
        // and revert the card back to disconnected setup state without leaving temporary invite text behind.
        coop.JoinInviteUri = string.Empty;
        fakeSup.NextJoinError = new ControlError("TLS_HANDSHAKE_TIMEOUT", "TLS 1.3 handshake with 127.0.0.1:23431 timed out.");
        coop.VlanJoinCodeInput = joinCode;
        await coop.JoinVlanCommand.ExecuteAsync(null);
        TestAssert.Equal(2, fakeVlan.JoinCalls, "Second attempt started Virtual LAN");
        TestAssert.True(coop.IsVlanStopped, "Failed room join must stop Virtual LAN");
        TestAssert.True(coop.ShowVlanSetupControls, "Top Virtual LAN card must revert to disconnected setup state");
        TestAssert.Equal(string.Empty, coop.JoinInviteUri, "Temporary invite URI must be reverted on join failure");
        TestAssert.Equal(joinCode, coop.VlanJoinCodeInput, "Failed join code stays in input for inspection/clear");
    }

    private static async Task ShellViewModel_CloseDialogDisablesKeepBackgroundWhileVlanActiveAsync()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var net = new CoopNetworkOptions("0.0.0.0", 1343, "127.0.0.1:23431", "127.0.0.1:23431");
        var room = new CoopRoomView(
            RoomId: Guid.NewGuid(),
            RoomGeneration: 1,
            RoomRevision: 1,
            Phase: CoopRoomPhase.OpenLobby,
            AdvertisedTcpEndpoint: "127.0.0.1:23431",
            AdvertisedUdpEndpoint: "127.0.0.1:23431",
            ActiveInviteUri: null,
            LeaderLobbyReady: false,
            LeaderLobbyBlockReason: null,
            Seats: []);

        var loc = new Loc { Language = AppLanguage.ZhCn };
        var fakeVlan = new FakeVirtualLanService(now);
        var fakeSup = new FakeCoopSupervisor
        {
            Snapshot = new WorkspaceSnapshot(
                ChannelLinkState.Connected, null,
                ChannelLinkState.Connected, new HostSnapshot("h", 1, 1, 1, 100, "OpenLobby", false, net, null, 1, 0, null, now, room),
                false, null, null),
        };
        using var settings = new InMemorySettingsStore();
        using var shell = new ShellViewModel(
            supervisor: fakeSup,
            settingsStore: settings,
            localization: loc,
            virtualLan: fakeVlan);
        shell.ApplyWorkspace(fakeSup.Snapshot);

        // 1. With Virtual LAN active, close dialog must hide "Keep Running in Background".
        _ = await fakeVlan.StartHostAsync(new VirtualLanHostStartRequest(RelayPeers: ["tcp://relay.example.com:11010"]));
        var closeTask1 = shell.HandleWindowCloseRequestAsync();
        TestAssert.True(shell.DialogHost.IsOpen, "Close dialog opens");
        TestAssert.True(shell.DialogHost.IsCloseThreeWay, "Uses close dialog layout");
        TestAssert.True(!shell.DialogHost.HasSecondaryButton, "Keep Running in Background must be hidden while Virtual LAN is active");
        TestAssert.Equal(loc["Dialog.CloseWindow.VlanRoomMessage"], shell.DialogHost.Message, "Close dialog explains Virtual LAN stop requirement");
        shell.DialogHost.ChooseCancel();
        TestAssert.True(!await closeTask1, "Cancel keeps window open");

        // 2. Without Virtual LAN, normal 3-way close dialog retains "Keep Running in Background".
        await fakeVlan.StopAsync();
        var closeTask2 = shell.HandleWindowCloseRequestAsync();
        TestAssert.True(shell.DialogHost.IsOpen, "Close dialog opens without VLAN");
        TestAssert.True(shell.DialogHost.HasSecondaryButton, "Keep Running in Background remains available for manual co-op");
        shell.DialogHost.ChooseCancel();
        TestAssert.True(!await closeTask2, "Cancel keeps window open");

        // 3. Confirming StopAndExit while Virtual LAN is active stops both supervisor and Virtual LAN.
        _ = await fakeVlan.StartHostAsync(new VirtualLanHostStartRequest(RelayPeers: ["tcp://relay.example.com:11010"]));
        var stopsBefore = fakeVlan.StopCalls;
        var closeTask3 = shell.HandleWindowCloseRequestAsync();
        await shell.DialogHost.ChoosePrimaryAsync();
        TestAssert.True(await closeTask3, "StopAndExit approves window close");
        TestAssert.Equal(stopsBefore + 1, fakeVlan.StopCalls, "StopAndExit stops active Virtual LAN");
        TestAssert.True(shell.IsCloseApproved, "Shell marks close approved");
    }

    private static async Task LiveCore_MultiGuestCoopRoomTcpTlsAndUdpProbeAndGameRelayAsync()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var runtime = new EasyTierRuntimeManager();
        var status = runtime.Inspect(verifyHashes: true);
        if (!status.IsReady)
        {
            Console.WriteLine($"  [SKIP-LIVE-VLAN] Verified EasyTier {VirtualLanRuntimeDescriptor.Version} binaries not present (set {VirtualLanRuntimeDescriptor.BinaryDirectoryEnvVar} to run real-process test).");
            return;
        }

        var testRoot = Path.Combine(Path.GetTempPath(), "asarnexus-vlan-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);

        var hostTcpPort = AllocateFreeTcpPort();
        var hostUdpPort = AllocateFreeUdpPort();
        var relayPort = AllocateFreeTcpPort();
        var deadRelayPort = AllocateFreeTcpPort();
        var guest1TunnelPort = AllocateFreeTcpAndUdpPort();
        var guest2TunnelPort = AllocateFreeTcpAndUdpPort();
        var guest1RelayLocalPort = AllocateFreeUdpPort();

        var hostRunDir = Path.Combine(testRoot, "host-run");
        var guest1RunDir = Path.Combine(testRoot, "guest1-run");
        var guest2RunDir = Path.Combine(testRoot, "guest2-run");

        await using var hostVlan = new VirtualLanService(runtime, hostRunDir);
        await using var guest1Vlan = new VirtualLanService(runtime, guest1RunDir);
        await using var guest2Vlan = new VirtualLanService(runtime, guest2RunDir);
        await using var roomActor = new RoomAuthorityActor(new RoomAuthorityOptions(
            OverrideTcpListenPort: hostTcpPort,
            OverrideUdpProbePort: hostUdpPort,
            TmsRootDirectory: Path.Combine(testRoot, "tms"),
            DsManifestValidator: static _ => new DsRuntimeInspection(
                true, @"C:\fixture", @"C:\fixture\ds-overlay-manifest.json", DsRuntimeKind.Overlay, "g0")));

        Process? relayProc = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            // 0. Negative relay-availability check: local core starts, but unreachable relay MUST fail with VLAN_RELAY_UNREACHABLE.
            VirtualLanException? unreachableEx = null;
            try
            {
                _ = await hostVlan.StartHostAsync(new VirtualLanHostStartRequest(
                    HostTcpPort: hostTcpPort,
                    HostUdpPort: hostUdpPort,
                    GuestLocalTcpPort: guest1TunnelPort,
                    GuestLocalUdpPort: guest1TunnelPort,
                    RelayPeers: [$"tcp://127.0.0.1:{deadRelayPort}"],
                    Hostname: "e2e-dead-relay"), cts.Token);
            }
            catch (VirtualLanException ex)
            {
                unreachableEx = ex;
            }
            TestAssert.True(unreachableEx is not null, "Unreachable relay must not be reported as connected.");
            TestAssert.Equal("VLAN_RELAY_UNREACHABLE", unreachableEx!.Code, "Unreachable relay error code");
            TestAssert.Equal(0, Directory.GetFiles(hostRunDir, "*.toml").Length, "Failed start must clean up temp TOML.");

            // Start a real neutral shared EasyTier relay server on loopback (separate network_name, relays foreign networks).
            var relayTomlPath = Path.Combine(testRoot, "relay.toml");
            var relayRpcPort = AllocateFreeTcpPort();
            File.WriteAllText(relayTomlPath,
                $"instance_name = \"e2e-shared-relay\"\n" +
                $"hostname = \"PublicServer_ChinoKou-阿里云\"\n" +
                $"dhcp = false\n" +
                $"listeners = [\"tcp://127.0.0.1:{relayPort}\"]\n" +
                $"[network_identity]\n" +
                $"network_name = \"asar-e2e-relay-only\"\n" +
                $"network_secret = \"asar-e2e-relay-only\"\n" +
                $"[flags]\n" +
                $"no_tun = true\n" +
                $"bind_device = false\n",
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var relayPsi = new ProcessStartInfo
            {
                FileName = status.CorePath!,
                WorkingDirectory = Path.GetDirectoryName(status.CorePath!)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            relayPsi.ArgumentList.Add("-r");
            relayPsi.ArgumentList.Add($"127.0.0.1:{relayRpcPort}");
            relayPsi.ArgumentList.Add("--console-log-level");
            relayPsi.ArgumentList.Add("warn");
            relayPsi.ArgumentList.Add("-c");
            relayPsi.ArgumentList.Add(relayTomlPath);
            relayProc = Process.Start(relayPsi) ?? throw new InvalidOperationException("Failed to start local EasyTier relay.");
            relayProc.BeginOutputReadLine();
            relayProc.BeginErrorReadLine();
            await WaitForTcpPortListeningAsync(relayPort, TimeSpan.FromSeconds(10), cts.Token);

            // 1. Start Host Virtual LAN through the real relay using the standard public API (no test-only flags).
            var hostEndpoint = await hostVlan.StartHostAsync(new VirtualLanHostStartRequest(
                HostTcpPort: hostTcpPort,
                HostUdpPort: hostUdpPort,
                GuestLocalTcpPort: guest1TunnelPort,
                GuestLocalUdpPort: guest1TunnelPort,
                RelayPeers: [$"tcp://127.0.0.1:{relayPort}"],
                Hostname: "e2e-host"), cts.Token);

            // 2. Start UNMODIFIED RoomAuthorityActor advertising the Virtual LAN tunnel endpoint.
            var roomOptions = new CoopRoomOptions(
                Network: new CoopNetworkOptions(
                    ListenAddress: "127.0.0.1",
                    ListenPort: hostTcpPort,
                    AdvertisedTcpEndpoint: hostEndpoint.AdvertisedTcpEndpoint,
                    AdvertisedUdpEndpoint: hostEndpoint.AdvertisedUdpEndpoint),
                DsRuntimeRoot: @"C:\fixture\ds-overlay-manifest.json",
                LocalLeaderHosted: false,
                ReusableInvite: true);

            var startReply = await roomActor.RequestAsync(
                Guid.NewGuid(),
                new ControlRequest("start-host", ControlCommands.StartHost, RoomOptions: roomOptions)).WaitAsync(cts.Token);
            TestAssert.True(startReply.Ok && startReply.Host?.ActiveInviteUri is not null,
                $"Unmodified RoomAuthorityActor failed to start: {startReply.Error?.Code} {startReply.Error?.Message}");
            var activeInviteUri = startReply.Host!.ActiveInviteUri!;
            var parsedInvite = CoopInviteWire.ParseInviteUri(activeInviteUri, DateTimeOffset.UtcNow);

            // 3. Guest 1 joins via Join Code over real EasyTier No-TUN using standard public JoinAsync.
            var guest1Code = hostVlan.BuildHostJoinCode(activeInviteUri);
            var guest1Joined = await guest1Vlan.JoinAsync(guest1Code, cts.Token);
            TestAssert.Equal(activeInviteUri, guest1Joined.CoopInviteUri, "Guest 1 extracted untouched invite URI");

            // 4. Guest 1 connects with UNMODIFIED PeerSessionClient (TLS 1.3 + SHA-256 pinning) + UNMODIFIED UdpProbeClient.
            await using (var peer1 = await PeerSessionClient.ConnectAsync(
                rawEndpoint: parsedInvite.AdvertisedTcpEndpoint,
                expectedFingerprintHex: parsedInvite.Fingerprint,
                roomGeneration: parsedInvite.Generation,
                onPushFrame: static (_, _) => ValueTask.CompletedTask,
                onDisconnected: static (_, _) => { },
                cancellationToken: cts.Token))
            {
                var stage1 = await peer1.RedeemInviteAsync(
                    new RedeemInviteRequest(
                        parsedInvite.RoomId.ToString("D", CultureInfo.InvariantCulture),
                        parsedInvite.Generation,
                        parsedInvite.InviteToken,
                        "GuestOne",
                        LocalBundleReady: true),
                    cts.Token);
                TestAssert.Equal(0, stage1.Slot, "Guest 1 assigned Seat 0 in Dedicated mode");
                TestAssert.Equal(hostEndpoint.AdvertisedUdpEndpoint, stage1.UdpTicket.TargetEndpoint, "Guest 1 UDP ticket endpoint");

                await using var probe1 = new UdpProbeClient(stage1.UdpTicket, (byte)stage1.Slot);
                var burst1 = await probe1.BurstProbeAsync(cts.Token);
                TestAssert.True(burst1.Succeeded, "Guest 1 UDP connectivity probe over EasyTier No-TUN must succeed.");

                // 5. Guest 2 joins simultaneously over the same EasyTier virtual network.
                var guest1Payload = VirtualLanJoinCode.Parse(guest1Code, DateTimeOffset.UtcNow);
                var guest2Code = VirtualLanJoinCode.Encode(
                    guest1Payload.NetworkName,
                    guest1Payload.NetworkSecret,
                    guest1Payload.HostVirtualIp,
                    guest1Payload.HostTcpPort,
                    guest1Payload.HostUdpPort,
                    guest2TunnelPort,
                    guest2TunnelPort,
                    guest1Payload.RelayPeers,
                    activeInviteUri,
                    DateTimeOffset.UtcNow);
                _ = await guest2Vlan.JoinAsync(guest2Code, cts.Token);

                await using var peer2 = await PeerSessionClient.ConnectAsync(
                    rawEndpoint: $"127.0.0.1:{guest2TunnelPort}",
                    expectedFingerprintHex: parsedInvite.Fingerprint,
                    roomGeneration: parsedInvite.Generation,
                    onPushFrame: static (_, _) => ValueTask.CompletedTask,
                    onDisconnected: static (_, _) => { },
                    cancellationToken: cts.Token);
                var stage2 = await peer2.RedeemInviteAsync(
                    new RedeemInviteRequest(
                        parsedInvite.RoomId.ToString("D", CultureInfo.InvariantCulture),
                        parsedInvite.Generation,
                        parsedInvite.InviteToken,
                        "GuestTwo",
                        LocalBundleReady: true),
                    cts.Token);
                TestAssert.Equal(1, stage2.Slot, "Guest 2 assigned Seat 1 concurrently");

                var ticket2 = stage2.UdpTicket with { TargetEndpoint = $"127.0.0.1:{guest2TunnelPort}" };
                await using var probe2 = new UdpProbeClient(ticket2, (byte)stage2.Slot);
                var burst2 = await probe2.BurstProbeAsync(cts.Token);
                TestAssert.True(burst2.Succeeded, "Guest 2 concurrent UDP connectivity probe over EasyTier No-TUN must succeed.");
            }

            // 6. Stop RoomAuthorityActor to free hostUdpPort, run mock LocalDS UDP echo on hostUdpPort,
            //    and verify UNMODIFIED ClientUdpRelay forwards 1200B game datagrams bidirectionally over EasyTier.
            _ = await roomActor.RequestAsync(Guid.NewGuid(), new ControlRequest("stop-host", ControlCommands.StopHost)).WaitAsync(cts.Token);

            using (var mockDs = new UdpClient(new IPEndPoint(IPAddress.Loopback, hostUdpPort)))
            await using (var relay = new ClientUdpRelay(new IPEndPoint(IPAddress.Loopback, guest1TunnelPort), guest1RelayLocalPort))
            {
                mockDs.Client.ReceiveTimeout = 3000;
                relay.Start();

                using var fakeForge = new UdpClient();
                fakeForge.Client.ReceiveTimeout = 3000;
                var gamePacket = RandomNumberGenerator.GetBytes(1200);
                _ = await fakeForge.SendAsync(gamePacket, new IPEndPoint(IPAddress.Loopback, guest1RelayLocalPort), cts.Token);

                var dsRecv = await mockDs.ReceiveAsync(cts.Token);
                TestAssert.True(dsRecv.Buffer.AsSpan().SequenceEqual(gamePacket),
                    "Mock LocalDS must receive exact 1200-byte game datagram forwarded through ClientUdpRelay + EasyTier.");
                _ = await mockDs.SendAsync(dsRecv.Buffer, dsRecv.RemoteEndPoint, cts.Token);

                var forgeReply = await fakeForge.ReceiveAsync(cts.Token);
                TestAssert.True(forgeReply.Buffer.AsSpan().SequenceEqual(gamePacket),
                    "Guest Forge must receive exact 1200-byte game reply back through EasyTier + ClientUdpRelay.");
                TestAssert.Equal(1L, relay.ForwardedToRemote, "ClientUdpRelay ForwardedToRemote");
                TestAssert.Equal(1L, relay.ForwardedToLocal, "ClientUdpRelay ForwardedToLocal");
                TestAssert.Equal(0L, relay.DroppedSourceMismatch, "ClientUdpRelay DroppedSourceMismatch");
            }

            // 7. Stop all EasyTier instances and verify temp TOML configs are wiped cleanly.
            await guest2Vlan.StopAsync(cts.Token);
            await guest1Vlan.StopAsync(cts.Token);
            await hostVlan.StopAsync(cts.Token);

            TestAssert.Equal(0, Directory.GetFiles(hostRunDir, "*.toml").Length, "Host temp TOML must be deleted on stop.");
            TestAssert.Equal(0, Directory.GetFiles(guest1RunDir, "*.toml").Length, "Guest 1 temp TOML must be deleted on stop.");
            TestAssert.Equal(0, Directory.GetFiles(guest2RunDir, "*.toml").Length, "Guest 2 temp TOML must be deleted on stop.");
        }
        finally
        {
            if (relayProc is not null)
            {
                try { if (!relayProc.HasExited) relayProc.Kill(entireProcessTree: true); } catch { }
                relayProc.Dispose();
            }
            try { Directory.Delete(testRoot, recursive: true); } catch { }
        }
    }

    private static async Task WaitForTcpPortListeningAsync(int port, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(150, ct);
            }
        }
        throw new TimeoutException($"Timed out waiting for local relay TCP port {port}.");
    }

    private static void OffscreenCoopCard_RendersCleanlyInZhCnAndEnUs()
    {
        var prevSyncCtx = SynchronizationContext.Current;
        var prevLang = Loc.Instance.Language;
        var screenshotDir = Environment.GetEnvironmentVariable("ASARNEXUS_VLAN_SCREENSHOT_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDir))
            Directory.CreateDirectory(screenshotDir);

        try
        {
            M3MotionAndThemeSuite.EnsureOffscreenAvaloniaInitialized();
            var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
            var fp = new byte[32];
            fp[0] = 0x55;
            var net = new CoopNetworkOptions("0.0.0.0", 1343, "127.0.0.1:23431", "127.0.0.1:23431");
            var invite = CoopInviteWire.CreateInviteUri(net, Guid.NewGuid(), 1, new string('c', 32), fp, now.AddHours(2), now);

            RenderScenario(AppLanguage.ZhCn, hostActiveRoom: false, "coop-vlan-setup-zh.png");
            RenderScenario(AppLanguage.ZhCn, hostActiveRoom: true, "coop-vlan-active-host-zh.png");
            RenderScenario(AppLanguage.EnUs, hostActiveRoom: false, "coop-vlan-setup-en.png");

            void RenderScenario(AppLanguage lang, bool hostActiveRoom, string fileName)
            {
                Loc.Instance.Language = lang;
                using var settings = new InMemorySettingsStore();
                var fakeVlan = new FakeVirtualLanService(now);
                var fakeSup = new FakeCoopSupervisor();
                using var functionArea = new FunctionAreaViewModel(Loc.Instance);
                using var snackbar = new SnackbarViewModel(Loc.Instance);
                var dialog = new DialogHostViewModel(Loc.Instance);
                using var serverVm = new ServerRuntimeViewModel(fakeSup, settings, functionArea, snackbar, Loc.Instance);
                using var coopVm = new CoopViewModel(
                    supervisor: fakeSup,
                    settingsStore: settings,
                    dialogService: dialog,
                    clipboard: new FakeClipboard(),
                    functionArea: functionArea,
                    snackbar: snackbar,
                    navigate: static _ => { },
                    server: serverVm,
                    localization: Loc.Instance,
                    clock: () => now,
                    localIpProvider: static () => ["192.168.1.10"],
                    virtualLan: fakeVlan);

                if (hostActiveRoom)
                {
                    coopVm.VlanCustomRelayNodes = "tcp://relay.example.com:11010";
                    coopVm.StartHostVlanCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                    var room = new CoopRoomView(
                        RoomId: Guid.NewGuid(),
                        RoomGeneration: 1,
                        RoomRevision: 1,
                        Phase: CoopRoomPhase.OpenLobby,
                        AdvertisedTcpEndpoint: "127.0.0.1:23431",
                        AdvertisedUdpEndpoint: "127.0.0.1:23431",
                        ActiveInviteUri: invite,
                        LeaderLobbyReady: false,
                        LeaderLobbyBlockReason: null,
                        Seats:
                        [
                            new CoopSeatView(0, true, "Spartan-117", null, PeerOriginKind.LocalControlStaged, CoopSeatLifecycle.Staged, true, 1, true, 1, true),
                        ]);
                    coopVm.ApplyWorkspace(new WorkspaceSnapshot(
                        ChannelLinkState.Connected, null,
                        ChannelLinkState.Connected, new HostSnapshot("h", 1, 1, 1, 100, "OpenLobby", false, net, invite, 1, 0, null, now, room),
                        false, null, null));
                }

                var view = new CoopView { DataContext = coopVm };
                var surface = new Border
                {
                    Background = new SolidColorBrush(Color.Parse("#111413")),
                    Child = view,
                };
                using var impl = new VlanOffscreenTopLevelImpl();
                using var root = new EmbeddableControlRoot(impl)
                {
                    Template = new FuncControlTemplate<EmbeddableControlRoot>(static (parent, _) =>
                        new ContentPresenter { [~ContentPresenter.ContentProperty] = parent[~ContentControl.ContentProperty] }),
                    Content = surface,
                };
                root.Prepare();
                impl.ClientSize = new Size(920, 760);
                root.Width = 920;
                root.Height = 760;
                root.ApplyTemplate();
                root.Measure(new Size(920, 760));
                root.Arrange(new Rect(0, 0, 920, 760));
                root.UpdateLayout();

                var titleText = Loc.Instance["Coop.Vlan.Title"];
                var foundTitle = root.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.IsEffectivelyVisible && t.Text == titleText);
                TestAssert.True(foundTitle is not null && foundTitle.Bounds.Width > 20,
                    $"Virtual LAN card title '{titleText}' must render visibly ({fileName}).");

                var expectedActionText = hostActiveRoom
                    ? Loc.Instance["Coop.Vlan.Action.CopyCode"]
                    : Loc.Instance["Coop.Vlan.Action.Create"];
                var foundAction = root.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.IsEffectivelyVisible && t.Text == expectedActionText);
                TestAssert.True(foundAction is not null && foundAction.Bounds.Width > 20,
                    $"Virtual LAN card action '{expectedActionText}' must render visibly ({fileName}).");

                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    using var rtb = new RenderTargetBitmap(new PixelSize(920, 760), new Vector(96, 96));
                    rtb.Render(root);
                    rtb.Save(Path.Combine(screenshotDir, fileName), new PngBitmapEncoderOptions());
                }
            }
        }
        finally
        {
            Loc.Instance.Language = prevLang;
            SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
        }
    }

    private sealed class VlanOffscreenTopLevelImpl : OffscreenTopLevelImplBase
    {
        public override IMouseDevice MouseDevice => null!;
        public override IPlatformRenderSurface[] Surfaces => [];
    }

    private static int AllocateFreeTcpPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private static int AllocateFreeUdpPort()
    {
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.LocalEndPoint!).Port;
    }

    private static int AllocateFreeTcpAndUdpPort()
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var port = AllocateFreeTcpPort();
            if (port is < 1024 or 1343)
                continue;
            try
            {
                using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                udp.ExclusiveAddressUse = true;
                udp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                return port;
            }
            catch (SocketException) { }
        }

        throw new InvalidOperationException("Failed to allocate a free shared TCP/UDP loopback port.");
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public string? LastText { get; private set; }
        public Task SetTextAsync(string text, CancellationToken ct = default) { LastText = text; return Task.CompletedTask; }
        public Task<string?> GetTextAsync(CancellationToken ct = default) => Task.FromResult(LastText);
    }

    private sealed class FakeVirtualLanService(DateTimeOffset now) : IVirtualLanService
    {
        private VirtualLanSnapshot current = VirtualLanSnapshot.CreateInitial(runtimeInstalled: true);
        public int StartHostCalls { get; private set; }
        public int JoinCalls { get; private set; }
        public int StopCalls { get; private set; }

        public VirtualLanSnapshot Snapshot => current;
        public event Action? Changed;

        public Task<VirtualLanHostEndpoint> StartHostAsync(VirtualLanHostStartRequest request, CancellationToken ct = default)
        {
            StartHostCalls++;
            var tcp = request.GuestLocalTcpPort ?? VirtualLanDefaults.DefaultGuestTunnelTcpPort;
            var udp = request.GuestLocalUdpPort ?? (request.HostTcpPort == request.HostUdpPort ? tcp : VirtualLanDefaults.DefaultGuestTunnelUdpPort);
            current = current with
            {
                State = VirtualLanState.Connected,
                Role = VirtualLanRole.Host,
                HostTcpPort = request.HostTcpPort,
                HostUdpPort = request.HostUdpPort,
                ForwardedTcpEndpoint = $"127.0.0.1:{tcp}",
                ForwardedUdpEndpoint = $"127.0.0.1:{udp}",
                HostReachable = true,
            };
            Changed?.Invoke();
            return Task.FromResult(new VirtualLanHostEndpoint(
                $"127.0.0.1:{tcp}", $"127.0.0.1:{udp}", tcp == udp,
                request.HostTcpPort, request.HostUdpPort, tcp, udp));
        }

        public string BuildHostJoinCode(string coopInviteUri) =>
            VirtualLanJoinCode.Encode(
                "asar-fakehost001", "0123456789abcdef0123456789abcdef",
                VirtualLanDefaults.HostVirtualIp, current.HostTcpPort, current.HostUdpPort,
                VirtualLanDefaults.DefaultGuestTunnelTcpPort,
                current.HostTcpPort == current.HostUdpPort ? VirtualLanDefaults.DefaultGuestTunnelTcpPort : VirtualLanDefaults.DefaultGuestTunnelUdpPort,
                ["tcp://relay.example.com:11010"], coopInviteUri, now);

        public Task<VirtualLanJoinResult> JoinAsync(string joinCode, CancellationToken ct = default)
        {
            JoinCalls++;
            var parsed = VirtualLanJoinCode.Parse(joinCode, now);
            current = current with
            {
                State = VirtualLanState.Connected,
                Role = VirtualLanRole.Guest,
                HostTcpPort = parsed.HostTcpPort,
                HostUdpPort = parsed.HostUdpPort,
                ForwardedTcpEndpoint = $"127.0.0.1:{parsed.LocalTcpPort}",
                ForwardedUdpEndpoint = $"127.0.0.1:{parsed.LocalUdpPort}",
                HostReachable = true,
                IsDirectP2p = true,
                HostLatencyMs = 12.0,
            };
            Changed?.Invoke();
            return Task.FromResult(new VirtualLanJoinResult(
                parsed.CoopInviteUri, $"127.0.0.1:{parsed.LocalTcpPort}", $"127.0.0.1:{parsed.LocalUdpPort}", true, 12.0));
        }

        public void SimulateGuestRelayWithInflatedLatency(double inflatedRttMs)
        {
            current = current with { IsDirectP2p = false, HostLatencyMs = inflatedRttMs };
            Changed?.Invoke();
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            StopCalls++;
            current = VirtualLanSnapshot.CreateInitial(runtimeInstalled: true);
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCoopSupervisor : IBackendSupervisor
    {
        public List<CoopRoomOptions> StartHostRequests { get; } = [];
        public List<CoopJoinRequest> JoinRoomRequests { get; } = [];
        public int LeaveRoomCalls { get; private set; }
        public int StopHostCalls { get; private set; }
        public ControlError? NextJoinError { get; set; }
        public WorkspaceSnapshot Snapshot { get; set; } = new(
            ChannelLinkState.Connected, null, ChannelLinkState.Connected, null, false, null, null);
        public event Action? Changed { add { } remove { } }
        public event Action<ControlPush>? PushReceived { add { } remove { } }

        public Task AttachExistingAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<ControlReply> RequestAsync(DaemonRole role, ControlRequest request, bool launchIfMissing = true, CancellationToken ct = default)
        {
            if (request.Command == ControlCommands.StartHost && request.RoomOptions is { } roomOptions)
                StartHostRequests.Add(roomOptions);
            if (request.Command == ControlCommands.StopHost)
                StopHostCalls++;
            if (request.Command == ControlCommands.LeaveCoopRoom)
                LeaveRoomCalls++;
            if (request.Command == ControlCommands.JoinCoopRoom && request.CoopJoin is { } join)
            {
                JoinRoomRequests.Add(join);
                if (NextJoinError is { } err)
                    return Task.FromResult(new ControlReply(request.RequestId, false, CommandOutcomeKind.Failed, Error: err));
            }
            return Task.FromResult(new ControlReply(request.RequestId, true, CommandOutcomeKind.Applied));
        }
        public Task<ControlReply> CancelAsync(DaemonRole role, string targetRequestId, CancellationToken ct = default) =>
            Task.FromResult(new ControlReply("cancel", true, CommandOutcomeKind.Applied));
        public Task<ControlError?> StopServicesAsync(CancellationToken ct = default) => Task.FromResult<ControlError?>(null);
        public void RouteInvite(string inviteUri) { }
        public void ClearPendingInvite() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
