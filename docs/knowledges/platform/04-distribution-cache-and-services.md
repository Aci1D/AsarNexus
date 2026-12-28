# 04｜发行包、缓存身份与来源署名

## 1. 发行包与版本 `[CODE_VERIFIED]`

- 包结构：根目录 `AsarNexus.exe` + `av_libglesv2.dll` / `libHarfBuzzSharp.dll` / `libSkiaSharp.dll`；`bin/` 放 `NexusProbe.exe`、`AsarNexus.ConversionWorker.exe`、`AsarNexus.DsProbe.dll`；`bin/native/` 放 `InjectorHost.exe`、`ForgeProbe.dll`、`Diagnostics.dll`、`ShaderTools.dll`；`bin/easytier/` 放 EasyTier 与许可说明。运行时查找路径：Launcher 找 `bin/NexusProbe.exe` 与 `bin/AsarNexus.ConversionWorker.exe`；`DsProcessHost` 从 `bin/` 载入 DsProbe、从 `bin/native/` 找 InjectorHost；`ForgeAgentActor`/`ProbeStager` 与 ConversionWorker 从 `bin/native/` 找其余原生模块。
- 启动器清单为 `requireAdministrator`（`src/AsarNexus.Launcher/app.manifest`）。
- 版本只由 `AsarNexus.Launcher.csproj` 的 `<Version>` / `<InformationalVersion>` 决定；`PreviewBuildUtc`（`yyyyMMddTHHmmssZ`）作为程序集元数据写入，关于页显示为 `版本 · 构建ID`，`--self-check-aot` 校验其格式。早期预览版的 7 天有效期已移除。
- 版本沿革：`Revived-1.0 Preview`（`06a8734`）→ `1.0-preview-3`（`a9531fe`）→ `1.0`（`100b4a2`，标记 CODE_FREEZE，但之后仍有功能提交）→ `1.0-preview-4`（`f18b531`）→ `1.0-release`（`1bd27fc`，2026-12-07）→ **`1.1-release`**（版本号自 `4cf0e95` 起，当前最新发行版）。

## 2. PC 转换缓存身份与失效边界 `[CODE_VERIFIED]`

- 材质着色器克隆的确定性哈希盐：`asarnexus/xbox-material-shader/{Group}/{TagId}/{AssetId}/{attempt}`（`MaterialShaderIdentities.cs`）。曾使用上游 `halo5onpc-plus/...` 盐，切换时通过下列版本号一次性失效旧 PC 缓存，不做迁移：

| 位置 | 当前值 | 旧缓存表现 |
| :--- | :--- | :--- |
| `EffectivePlanBuilder.Rules` | `campaign-effective-layers-4` | 有效计划、资产批次、着色器清单、模块复用与 `CompletedCampaignCache` 全部重建 |
| `SourceGenerationProof.Version` | `asar-source-generation-3`（只接受当前版本） | 旧证明被 `SnapshotRepository` / `SourceSnapshotValidator` 拒绝 |
| `SnapshotRepository.Rules` 与 `CampaignBundleIndex` 规则检查 | `asar-conversion-2` | `CACHE_FORMAT_UNSUPPORTED` |
| `CampaignBundleIndex.BundleFormat` | `4` | `CACHE_INDEX_INVALID` |

- 不受材质身份影响、不得连带失效：LocalDS 产物（`DsCache` 只转换 37 个 `scnr`，不引用 `mats`/`MaterialShaderIdentities`）与单机 WGS 0..4 / 合作 TMS 5..9 存档。

## 3. 来源与署名 `[CODE_VERIFIED]`

- 保持原样的官方引擎契约：`/h5pc/lobbies/...`、`/h5pc/gamesession/...`、`/h5pc/handles/...` 等 Forge 官方服务路由。
- 保持原样的本仓内部标识：`/h5localds/...`、`H5MN`/`H5UI`/`H5MV`/`H5CP`/`H5DS`、`h5solo-campaign.pck` / `h5solo-menu.module` / `h5solo-dialogue.bin`、`asar-*`。
- 已替换的上游标识：屏幕模式共享结构魔数 `H5SM` → `ASMD`，脚本属性 `System.H5ScreenMode` → 等长 12 字符 `AsarDispMode`（原位覆盖 `IsFullscreen\0`，偏移不变）；上游 `H5PR` 格式的 `PipelineRecipes` 已整体删除；`InflateAccel` 的照搬哈希守卫改为本仓序言校验。
- 必须保留的署名：关于页对 `danielmccluskey/halo5onpc` 的致谢、`vendor/miniz`（MIT）、`native/shader_tools/dxilhash`（LLVM/NCSA）、EasyTier（LGPL-3.0）及 NuGet 依赖许可。

## 4. 内置虚拟局域网（EasyTier）`[CODE_VERIFIED]`

- 随包分发官方未修改的 EasyTier Core **v2.6.4** win-x64（`easytier-core.exe`、`easytier-cli.exe`、`Packet.dll`），三者 SHA-256 固定在 `VirtualLanModels.cs`；仅作为外部进程调用。
- 配置（`EasyTierConfigBuilder.cs`、`VirtualLanModels.cs`）：`no_tun = true`，不创建虚拟网卡；房主虚拟 IP `10.126.126.1`，`relay_network_whitelist = ""`；客机通过 `[[port_forward]]` 把本机 `127.0.0.1:23431`（TCP，UDP 默认 `23432`）转发到房主端口。房主的房间网络配置在虚拟局域网期间临时改写为隧道入口，不得写回用户手动保存的网络草稿。
- `DefaultRelayPeers` 为空：2026-12-06 实测公共 `public.easytier.*` 中继域名 NXDOMAIN `[LIVE_VERIFIED]`，需用户自填中继。至少一个非本机对端隧道活动才算连通，否则 `VLAN_RELAY_UNREACHABLE`；本机端口占用报 `VLAN_LOCAL_PORT_IN_USE`。
- EasyTier 标准输出必须按 UTF-8 解码（中文中继主机名在 GBK/CP936 下会破坏 JSON）。Launcher 用 Win32 Job Object（`KILL_ON_JOB_CLOSE`）托管 `easytier-core`，启动器退出即结束子进程，因此虚拟局域网运行期间禁用“后台继续运行”。

## 5. 合作 TLS `[CODE_VERIFIED]`

- `PeerSessionClient` 与 `TlsPeerServer` 使用 `SslProtocols.None` 交给 Schannel 协商，握手后强制要求 TLS 1.3 或 1.2，再做 256 位 SHA-256 证书指纹钉扎。Windows 10（无 TLS 1.3 服务端支持）因此可回落到 1.2；Win10 双机实测通过 `[LIVE_VERIFIED]`。
