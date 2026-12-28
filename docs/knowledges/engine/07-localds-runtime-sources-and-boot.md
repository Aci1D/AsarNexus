# 07｜LocalDS 资源来源、PE依赖与现役启动实现证据

> 本页记录只读 PE/XML/源码事实、Windows API 合同及已执行 `w2_campsite` 单关专服实机证据；原始来源以 `SOURCE_A` 指代。
> [指纹与ABI](00-binary-fingerprints-and-abi.md)｜[LocalDS引擎与线协议](05-localds-engine-wire.md)｜[禁区矩阵](../diagnostics/ft-invariants-matrix.md)。

## 1. SOURCE_A 的程序映像事实

`[PE_VERIFIED]` 本轮以只读方式直接解析SOURCE_A根内1个EXE、8个DLL的PE头、静态导入、延迟导入和CLR目录。9个映像均为AMD64。该计数是实际目录内容，不等于现有指纹总表中的7枚跨Forge/DS模块数量。

| 映像 | 文件字节数 | SHA-256 | PE头关键值 |
| --- | ---: | --- | --- |
| `halo5server.exe` | 98,407,424 | `A45424D600E1FC5A9FF83638AC1F15C940170B8FF5CAF4E5F94B353BE0904703` | Timestamp `0x5A965B9D`；SizeOfImage `0x07DB4000`；EntryRVA `0x02B330F8`；DllCharacteristics `0x8160`；Subsystem `2` |
| `ServiceLink_release.dll` | 2,264,064 | `A5A6D0B04DDD101E1155DE7FCAFA2FA6278BCB318F446A2E312065B99837C3DC` | Timestamp `0x5A965898`；SizeOfImage `0x00234000` |
| `NetProtocolCpp_release.dll` | 26,604,544 | `DE835FF056461C223E2091825DF2602BF7E4C94FD61D57C85C2C67184F0B9B3A` | Timestamp `0x5A96582A`；SizeOfImage `0x01A2D000` |
| `LanServerWrapperLib_release.dll` | 414,720 | `F4EBBF5E39FC0E1D979F4A61EE319992C949BD49B724BAA67CFB60AFE76E3693` | Timestamp `0x5A965599`；SizeOfImage `0x0006D000` |
| `CommonEventLoggingLibrary_release.dll` | 383,488 | `33439C9BFA128005DBEE70F12B2AAC167D8011E9F1C81D4151BB79E222B8220A` | Timestamp `0x56D0F1E9`；SizeOfImage `0x00063000` |
| `GsdkProxy_release.dll` | 1,217,024 | `4BFD9461EFCAA41ECA44D1F749D1F976B3251FF21F45603BDC62A5E924D393CA` | Timestamp `0x5A9655A1`；SizeOfImage `0x00132000` |
| `Microsoft.Xbox.Gsdk.Networking.dll` | 16,384 | `D111E322522C8A5B76E421E81F60FEB6CBC12B0FED064B179E78A2B21ADC985A` | Timestamp `0x54358447`；SizeOfImage `0x0000A000` |
| `Microsoft.Xbox.Networking.dll` | 784,896 | `0DDEA7CB6B54653C2CF58A8C41A44C0E9D2646465A70B9D0FC1A027DA65F1367` | Timestamp `0x54014F06`；SizeOfImage `0x000C4000` |
| `XboxLiveServicesWrapperLib_release.dll` | 54,272 | `FE539B548E91C3EA69EE39234BFDEC40832D0A3C98F105085D3503714BE42016` | Timestamp `0x5A965824`；SizeOfImage `0x00014000` |

`[PE_VERIFIED]` EXE的DllCharacteristics值没有 `IMAGE_DLLCHARACTERISTICS_APPCONTAINER` 位。`[UNVERIFIED]` 该位缺失并不证明本映像的业务路径不需要包身份或包依赖图。

### 1.1 导入与CLR元数据

| 读取对象 | 直接读取事实 | 事实边界 |
| --- | --- | --- |
| EXE静态导入 | `[PE_VERIFIED]` 包含 `GetCurrentPackageId`、`RoInitialize`、`RoGetActivationFactory`；依赖MSVCP140、CONCRT140、VCRUNTIME140以及D3D11/DXGI/D3DCOMPILER_47/DINPUT8和本目录引擎DLL | 导入表不证明每个调用点在所有场景可达，也不证明无包调用失败一定致命 |
| EXE延迟导入 | `[PE_VERIFIED]` 两个模块为 `GsdkProxy_Release.dll`、`bink2w64.dll` | `[UNVERIFIED]` 本轮未证明延迟函数永不执行；SOURCE_A根列表没有bink2w64.dll，不推出整台机器不存在该文件 |
| ServiceLink / LanServerWrapper / XboxLiveServicesWrapper | `[PE_VERIFIED]` 均有 `vccorlib140.DLL` 依赖 | 只检查EXE一级导入不能得到完整静态模块闭包 |
| LanServerWrapper | `[PE_VERIFIED]` 导入 `mscoree.dll!_CorDllMain`；CLI Header RVA `0x1DAA8`；CLR flags `0x10`；元数据版本 `v4.0.30319` | `[UNVERIFIED]` 本轮未执行其CLR或LAN服务激活；磁盘存在mscoree不等于实际初始化完成 |
| Microsoft.Xbox.Networking | `[PE_VERIFIED]` 导入 `GetPackageFullName`、`RoGetActivationFactory` 与其他WinRT函数 | `[UNVERIFIED]` 相关分支在本产品目标场景中的实际可达性未由本轮确认 |
| Microsoft.Xbox.Gsdk.Networking | `[PE_VERIFIED]` 导入 `vccorlib110.DLL`、`MSVCR110.dll` | `[UNVERIFIED]` 不能单凭该DLL存在就把VC++2012判为所有运行组合必需，也不能直接排除该依赖 |

`[PE_VERIFIED]` SOURCE_A的AppxManifest声明：包名 `Microsoft.Halo5LocalDS`、版本 `1.1483.49020.2`、x64；程序EntryPoint为 `Windows.FullTrustApplication`，包含 `runFullTrust`；依赖 `Microsoft.VCLibs.140.00.UWPDesktop`，最低版本 `14.0.24217.0`；Windows.Desktop最低版本为 `10.0.14393.351`。这些是原始XML内容，不是本轮取得的无包运行结果。

## 2. 重构后的托管启动、清理与构建基线

| 源码锚点 | 源码核验事实 |
| --- | --- |
| [运行清单](../../../src/AsarNexus.Contracts/Coop/DsRuntimeManifests.cs) · [构建器](../../../src/AsarNexus.DsCache/DsRuntimeBuilder.cs) | [CODE_VERIFIED] Standalone `/2` 核心身份取自 602 项战役资源与 15 份场景回执。历史完整清单和现有精简清单原位读取。勾选复制时，Release 1.0 的物理复制事务写入服务器 Base 和 Globals，附加项登记为物理文件清单。 |
| [StreamingVolumeAndLeaseHelpers.cs](../../../src/AsarNexus.DsCache/StreamingVolumeAndLeaseHelpers.cs)，`OpenNoFollowHandle`，134–149 | `[CODE_VERIFIED]` `[LIVE_VERIFIED]` `OpenNoFollowHandle` 使用 `FILE_READ_ATTRIBUTES (0x80)` + `FileShare.ReadWrite \| FileShare.Delete` + `FILE_FLAG_OPEN_REPARSE_POINT` 核验无重解析点与物理 Containment（`NumberOfLinks == 1`），消除并行 `materialize-files` 阶段对目录 `generations\...\payload` 的 `Win32=32` 共享冲突。 |
| [DsRuntimeReader.cs](../../../src/AsarNexus.Probe.Core/Platform/DsRuntimeReader.cs) · [DsRuntimeLease.cs](../../../src/AsarNexus.Probe.Core/Host/DsRuntimeLease.cs) | [CODE_VERIFIED] Standalone 优先采用 payload 内的程序，其次使用配置的外部专服目录，目录留空时使用已注册商店包。Overlay 按既有设置选择程序来源。开局在共享 `runtime.lock` 内复读。Win32 沿用程序映像与 DLL 校验，UWP 按注册身份和包版本校验。 |
| [DsProcessHost.cs](../../../src/AsarNexus.Probe.Core/Host/DsProcessHost.cs) | [CODE_VERIFIED] 内置服务器使用 `Win32Standalone`，程序路径和工作目录均在 payload。外部服务器使用 `UwpVfs` 或 `Win32Vfs`，Standalone 的两个只读资源根均指向 payload，Overlay 的 X1 根引用外部 X1。Win32 沿用锁外早启和单点 `ResumeThread`，UWP 沿用带 PID、创建时间与包身份的接管。 |
| [MatchRunner.cs](../../../src/AsarNexus.Probe.Core/Host/MatchRunner.cs) & [MatchRunner.BootAcceptance.cs](../../../src/AsarNexus.Probe.Core/Host/MatchRunner.BootAcceptance.cs) | `[CODE_VERIFIED]` 生产对局和测试启动复用同一物理会话及停服路径。验收在确认进程退出后、释放租约前复核已哈希文件、覆盖根目录文件集合和根 DACL。报告单列未哈希项与未检查的权限范围。 |

[CODE_VERIFIED] UWP 对自有 payload 资源按清单授权。Overlay 的外部 X1 源保持只读，实际访问错误由专服日志回传。

[CODE_VERIFIED] `DsVfsRouting.cpp` 与 Release 1.0 的只读目录路由一致。15 份 Standalone 场景回执记录 38 个模块和两项地图小资源的路径、长度及 SHA-256。完整与精简样本共用 602 项核心资源。

## 3. `DsProbe` 锁外显式早启

| 源码锚点 | 源码核验事实 |
| --- | --- |
| [DsProbe.cpp](../../../native/ds_probe/DsProbe.cpp) | `[CODE_VERIFIED]` 已彻底删除 `DllMain -> start()` 与环境变量自启分支（`DllMain` 仅调 `DisableThreadLibraryCalls`）；唯一入口 `AsarLocalDsInitializeEarly` 使用 `SRWLOCK` 状态机同步校验 EXE 身份、解析白名单 `schema_version=2` 配置、安装 VFS 并汇总全部必要 probe（`DsPlatform`/`DsStart`/`DsReport`/`DsTmsStorage`/`DsLobby`）返回值，任一失败返回非零且阻止主线程恢复。 |
| [DsVfs.cpp](../../../native/ds_probe/DsVfs.cpp) | `[CODE_VERIFIED]` `resolveConfigRoot` 加持 `FILE_FLAG_OPEN_REPARSE_POINT` 防重解析逃逸，`parseConfigText` 白名单拒止未知/重复/`\r`/非法 env 键，强制分离 `mutable_root` 与只读 `package_root`/`overlay_root`/`x1_root`。 |

## 4. `InjectorHost` 统一远端装载与 UWP 恢复守卫

| 源码锚点 | 源码核验事实 |
| --- | --- |
| [RemoteModuleLoader.cpp](../../../native/injector/RemoteModuleLoader.cpp) | `[CODE_VERIFIED]` Win32（`--init-localds-win32` + suspended `RtlExitUserThread` Ldr 预热）与 UWP（`initUwpDsProcess`）共用严格远端装载原语：仅认完整规范路径（零 basename / 本地地址 fallback）、64 位远端基址 + RVA、线程超时绝不释放仍在用的远端参数缓冲。 |
| [PackageActivator.cpp](../../../native/injector/PackageActivator.cpp)，390–460 | `[CODE_VERIFIED]` `[LIVE_VERIFIED]` 移除旧 `resumeSuspendedThreads` 扫线程与 `findRemoteModuleBase`；强制校验 `package_full_name` 与 `install_root`。`debugger-callback` 注入并恢复目标主线程后包状态可能已转 `PES_RUNNING`，`stage="resume"` 必须先查 `GetPackageExecutionState` 仅在 `PES_SUSPENDED` 时调用 `Resume`（否则实机返回 `0x8002802B` 致激活误判失败），历史正常启动的上述修正成立。当前 `terminateVerifiedLocalDs` 在原句柄上复核非零创建时间与包身份后执行回收。 |

## 5. 本机已证 `w2_campsite` 启动与不污染证据

- `[LIVE_VERIFIED]` `w2_campsite`（**仅本地专服单关、`Halo5Forge.exe` 全程未启动**）：
  - **`V03 Win32Standalone`**（内置 `halo5server.exe`）：`RunId=ds-boot-8285f6fd31b3484d`，`PID=25484`，`Frames=14`，`FinalMask=0x3ffff`（`lc=13 ws=4 udp1343=True`），`ForcedKill=False ExitCode=0`，`Immutability.Verified=True`（1437 文件 `Changed=0`），`Residuals=0`。
  - **`V02 Win32OverlayVfs`**（解包 `SOURCE_A`）：`RunId=ds-boot-9094978c35164234`，`PID=25800`，`Frames=15`，`FinalMask=0x3ffff`，`ForcedKill=False ExitCode=0`，`Immutability.Verified=True`（626 文件 `Changed=0`），`Residuals=0`。
  - **`V01 UwpVfs`**（商店包 `Microsoft.Halo5LocalDS_1.1483.49020.2_x64__8wekyb3d8bbwe`）：`RunId=ds-boot-8e23267cec014c54`，`PID=45912`，`Frames=14`，`FinalMask=0x3ffff`，`ForcedKill=False ExitCode=0`，`Checked=617 Changed=0`，因商店 WindowsApps 受 EFS 保护如实标 `ImmutabilityVerificationIncomplete=True`（`UnreadableStore=820`）。
  - **`V21 Win32Standalone ×3`**：3 轮（`PID=46128` / `656` / `45796`）全 `PASS`，`ForcedKill=False ExitCode=0`，1437 文件 `Changed=0`，`Residuals=0`。
- `[CODE_VERIFIED]` 历史验收中的 820 是 Store 枚举计数。现役 `Passed` 要求观测的映像身份匹配、自然退出码为零、原生启动成功且已检查范围内无变化。完整性报告另列未知范围。
- `[UNVERIFIED]` 全 15 关遍历矩阵、无商店 DLL 环境（`EV-W`）、`DPC1/DSC1` 真实玩家平台授权、真实客户端远端 `UDP 1343` 游戏流量及 Forge 合署联机尚无实测证据。

## 6. Release 1.0 的 VFS 配置契约

- `[CODE_VERIFIED]` `1bd27fc` 的 Win32Standalone 以 payload 作为 EXE 目录、工作目录与 `package_root`，省略 `overlay_root` 和 `x1_root`，沿用可写日志和存档的独立沙盒。
- `[CODE_VERIFIED]` 同一原生 VFS 配置允许两个只读根指向同一目录。原生路径解析根据 `deploy/ds/`、`__cms__/` 与 `deploy/any/levels/campaign*` 选择根，缺少覆盖文件则由程序根提供。历史配置解析仅接受这两个根字段和已有启动字段。
- [LIVE_VERIFIED] 外部 Win32 实机对照中，原解包 EXE 继承 Low 标签（NW）。Host 为 High，启动后的 LocalDS 为 Low（SID S-1-16-4096）。LocalDS 读配置成功，创建 dsprobe.log 返回 STATUS_ACCESS_DENIED，DSR1 为 0 帧。相同程序在普通标签目录完成 Overlay 与 Standalone 的 w3_halsey 启动，各 12 帧 DSR1，均自然退出。
- [CODE_VERIFIED] Windows MIC 的隔离范围与账号 DACL 独立。离线对照中，继承 Low 标签的临时目录允许实测 Low 令牌落盘。同一令牌连接默认当前用户管道失败，仅调整该管道对象的 Low 标签后连接和写入成功。[Windows MIC](https://learn.microsoft.com/en-us/windows/win32/secauthz/mandatory-integrity-control)

### 6.1 VFS 分层读取与载荷规模

- `[CODE_VERIFIED]` 原生 VFS 按路径分层读取：可写沙箱优先；`deploy/ds/**` 与 `__cms__/**` 从 `overlay_root` 读，`deploy/any/levels/campaign*` 从 `x1_root` 读；其余路径从程序目录按原路径读取。原生配置允许两个只读根相同；启动配置上限 1 MiB。
- `[FILE_VERIFIED]` 完整 Standalone 缓存在 VFS 优先范围内含 **403** 个官方文件副本（Base 384、Globals 19）。除非把只读候选限制为清单中已核验的路径，否则这些副本会压过所选程序根中的同名文件。
- `[FILE_VERIFIED]` 完整载荷 22.8904 GiB，精简载荷 14.5812 GiB（少 8.3091 GiB）；820 个官方文件共 8,921,879,679 B（Base 782、Globals 38）。Overlay 与 Standalone 的 602 项核心记录完全相同。
