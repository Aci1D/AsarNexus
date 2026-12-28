# 01｜平台架构、状态所有权、转换器/存储契约与边界

> 合作大厅重构决议：[`03-coop-overhaul-adr.md`](03-coop-overhaul-adr.md)｜发行、缓存身份与外部服务：[`04-distribution-cache-and-services.md`](04-distribution-cache-and-services.md)

---

## A. 相对旧版（V1）的取舍

旧系统（V1）存在三套 Contracts、WPF + 三前端 Client、短命 `Runtime` 与常驻 `Probe` 双跳、6 层合作房间协调器（9 把嵌套锁）、`DsCache` 构建算法与运行态耦合，以及火力小队大厅与联机网络层的系统性分裂。本仓从**单写者状态所有权、进程职责与显式数据契约**直接建立新平台：

- **只继承逆向事实、二进制 ABI 与纯转换算法（A 类硬契约）**：经实机证实的 Bond Compact v2 `Span<byte>` 编解码、Halo 5 Forge/LocalDS 内存布局与 Hook、`AbiContracts.h` 中的跨进程二进制结构体（当前 59 个、282 条 `static_assert`）、PC 68GB 与 LocalDS 37 SCNR 转换算法、WGS 离线（0–4）与 TMS 合作（5–9）双轨规则。
- **彻底重写合作控制面并建立“启动器预备大厅 + 原生 `CoreLobby` 单一设置流”（B 类平台契约）**：依据 [`03-coop-overhaul-adr.md`](03-coop-overhaul-adr.md)，废弃 V1 多层协调器及 `PublicAuto` 自动探测体系；采用**手动显式双端点 `CoopNetworkOptions` + 启动器预备大厅（`TCP` 与本机 `1343/udp` 真实双向连通体检、玩家信息列表可见、全员就绪后统一进入 Forge，绝不引入第二套启动器战役设置层）+ 房主游戏内原生选关开局 + 恒定 `Nonce` + 作用域单调 `RoomRevision` + 非阻塞原生完成确认的四步零泄漏交接**。

---

## B. 确定的 7 个托管工程与 3-EXE 100% NativeAOT 拓扑

```text
src/
  AsarNexus.Contracts         # 纯 DTO / 8B 双工控制帧 / Bond Wire / CoopNetworkOptions & Invite / SourceGen JSON（零 I/O）
  AsarNexus.Probe.Core        # ForgeAgentActor / RoomAuthorityActor / MatchRunner：纯 net10.0，零 WinRT/零 System.Xml
  AsarNexus.NexusProbe        # .NET 10 NativeAOT (PublishAot=true)，--role agent / host
  AsarNexus.Converter         # PC 68GB 转换 + winsqlite3.dll 零反射 AOT 封装 + Tier A 并行/单遍写盘 + WGS 离线存档
  AsarNexus.DsCache           # LocalDS 双形态运行库构建：Overlay + Standalone（37 SCNR + 零 .sha256）
  AsarNexus.ConversionWorker  # .NET 10 NativeAOT (PublishAot=true)，短命隔离转换进程（--job-pipe + CLI）
  AsarNexus.Launcher          # Avalonia 12 NativeAOT (PublishAot=true)，唯一 BackendSupervisor + Material 3 5 页单向 MVVM
```

工程依赖图：

```text
                    Contracts
                    /   |   \
              Probe.Core|  Launcher
                  |     |  (只引用 Contracts)
              NexusProbe|
                        +------ Converter --+
                        +------ DsCache ----+--> ConversionWorker (NativeAOT)
```

> **核心收口**：借助 Windows 系统内置 `winsqlite3.dll`（`[LibraryImport]`），`ConversionWorker` 与 `Launcher`、`NexusProbe` 全部 100% 开启 `PublishAot=true`，彻底取消 CoreCLR JIT 例外与 C++ `AsarNexus.Bootstrap` 转发壳。

---

## C. 统一原生树（`native/CMakeLists.txt` · 5 个生产 PE）

废除 `AsarNexus.Bootstrap`，将 `TestHost.exe` 移出发行目录，原生层收敛为 2 个核心子域、5 个生产二进制：
1. **客户端探针与注入基座（`native/forge_probe/` + `injector/` + `diagnostics/` + `shader_tools/`）**：产出 `AsarNexus.InjectorHost.exe`、`AsarNexus.ForgeProbe.dll`、`AsarNexus.Diagnostics.dll`（完整保留 15 个导出函数及 `DredObservation.h`）、`AsarNexus.ShaderTools.dll`（4 枚 `__stdcall` DXBC 哈希与 D3D11 反射校验导出）；按深度源码核查结果删除 `op 47/48`、`op 39#5/#6/#32/#33`、`op 49#1/#2/#5`、`UnconfirmedNativeSkip`、关闭态渲染追踪器与 `PresentObservation` DXGI 钩子（保留 `CoopHandoffObserver`、`CampaignRequestIdentity.h` 与 `GpuResourceObservation.h`），瘦身 `op 27`（`StorageReadinessProbe.cpp`），落地 `CoopLanJoinQueue.h` 非阻塞化、`CoopBridgeQueue.h`/`CoopCoreLobbyLan.h` 空大厅持续撤防、`Subscription` 去 `nonce` 自杀、`LobbyTransport` `active_`-only 去重、4 槽 `pendingJoins`、`GameTransport` 20s Pending 窗及 `3a212b0` 选人键盘/WPF Mode 0 与 `FILETIME` 修正。
2. **专服探针（`native/ds_probe/`）**：产出 `AsarNexus.DsProbe.dll`；保持独立三物理管道（`ds` / `ds-platform` / `ds-tms`）、`DsSimScriptGuard`（`0x21CCDDA -> 0x0EC7A30`）、`DsBootstrap`、四层 `DsVfs` 写隔离（零 `runtime-polluted.json` 毒丸）、`> 4 MiB` 循环分块持久化，并沿用既有 `DSC1 / DPA1` ABI 与 `ASARNEXUS_DS_PROTOCOL_ANY_UNICAST=1` 会话级单播协议翻译。

---

## D. 运行时进程、单写者状态所有权与代次边界

所有状态演进均运行在有界 `Channel<TEvent>` 单写者 Actor 内，耗时 I/O（进程注入、切队观察、专服启停、TLS 握手、TMS 分块）一律在 Actor 外部作为可取消异步作业执行；回投事件必须携带 `(InstanceId, SessionEpoch, OperationId)` 校验代次，且明确区分 `CancelAccepted` 与 `CleanupCompleted`：

| 核心 / 进程 | 唯一拥有的可写状态 | 交互与推送方式 | 严禁拥有 |
| :--- | :--- | :--- | :--- |
| **`AsarNexus.Launcher`** | UI 主题/语言设置、输入草稿（`Draft`）、唯一 `BackendSupervisor`（快照缓存） | 8B 全双工控制管道（`Request/Reply/Push/Cancel` + 按 `(InstanceId, Revision)` 单调接纳） | 原生 `op` 帧、P/Invoke、第二套连接布尔状态机、快照反向写回草稿 |
| **`ForgeAgentActor`** (`--role agent`) | Forge 进程身份与会话代次、持久 Probe 连接、`<3ms` 缓存索引、单人引导、声明式合作目标态、客户端 TMS 同步、转换期受控 Forge 采集与自动回收 | 控制面正交命令 + 合作意图命令 + 只读 `AgentSnapshot` 推送 | DS 资源构建、房主权威席位、`System.Xml` / `WinRT` |
| **`RoomAuthorityActor`** (`--role host`) | 房间全生命周期（`Staging -> AssemblingInForge -> InForgeLobby -> PreparingMatch -> HandingOff -> InGame`）、预备期本机 `1343/udp` 探针、`SeatLedger`（4 席预占与实名 `XUID` 绑定/恒定 `Nonce`/可重入邀请/黑名单）、显式 `CoopNetworkOptions`、本机 IPC 引导密钥与远程 TLS 1.3 会话 | 控制面房主命令 + Peer TLS RPC + `1343/udp` 签名回显 + 预备玩家列表与作用域单调 `RoomRevision` 广播 | 公网 STUN/UPnP 探测、第二套启动器战役设置层、直接操作 LocalDS 句柄或凭 `127.0.0.1` 盲信本机身份 |
| **`MatchRunner`** (`--role host` 子模块) | `Overlay`/`Standalone` 双形态 LocalDS 进程、OS 级 `runtime.lock` 共享读锁、独立三管道、`DSR1` 状态机（带 `MatchGeneration`）、单人选角等待、跨 `cin_*` 推关与 `TmsStore` | 接收 `RoomAuthorityActor` 冻结指令，以带代次不可变事件回投 Actor | 自行发明房间成员权威或修改运行库源目录 |
| **`ConversionWorker`** (短命 AOT) | 单次 PC 68GB 或 DS `Overlay`/`Standalone` 构建任务、3 SQLite DB 断点状态与离线 WGS 备份事务 | 8B `--job-pipe` 双工协议或直接 CLI；借道 `ForgeAgent` 采集并自动释放临时 Forge；流式回推进度；清理完成后即退出 | 常驻守护、引用 `Probe.Core` 或直接管理运行中游戏/房间 |

---

## E. 转换器、双形态运行库与 Worker 契约 `[CODE_VERIFIED]`

### E.1 8B 全双工控制帧与 `ConversionWorker` / `ForgeAgent` 协议契约
- **`DuplexControlProtocol`（`src/AsarNexus.Contracts/Control/DuplexControlProtocol.cs`）**：固定 **8 字节帧头**：`Magic = 0x584E`（小端 `ushort`，2B）、`Version = 1`（1B）、`ControlFrameKind`（1B：`1=Request`, `2=Reply`, `3=Push`, `4=Cancel`）、`PayloadLength`（小端 `int32`，4B，硬上限 **`MaxPayloadBytes = 512 KiB`**）；`ConversionWorker` 的 `--job-pipe` 与 `NexusProbe` 控制管道复用同一帧格式。
- **`WorkerMessages` 5 项作业动词（`WorkerMessages.cs`）**：`convert-pc`、`build-ds-overlay`、`build-ds-standalone`、`verify-cache`、`wgs-saves`（另支持 `--self-check-aot` 5 柱原生自检）。
- **`ForgeAgentActor.Conversion` 受控采集与自动释放（`ControlMessages.cs` / `ForgeAgentActor.Conversion.cs`）**：
  - `capture-forge-conversion-inputs`：采集成品 Forge 进程内 Schema 树（`0x6CB56D8` + 9 处旧版安全护栏）、`op 32` 5 步注册表查询、磁盘 AKPK 音频表，并记录 `ActivatedByCapture`（仅当 `!WasAlreadyRunning`）；
  - 批量 `read-forge-slice`：`DestinationPath` 硬门控仅允许流式导出受保护包内 **`globals*.module`** 切片；
  - `release-conversion-forge`（`3d26c7f`）：Stage 3 采集完成后立即按 PID + CreationTime 对临时激活的 Forge 执行受控退出（非用户原开进程），实测 Stage 3 结束后 ~6s 内释放 `Halo5Forge.exe` + `NexusProbe.exe` + `InjectorHost.exe`，消除 50+ 分钟后台空转。

### E.2 `winsqlite3.dll` 三库存储、内嵌资源与 11 组具名检查点 Key
- **3 个权威 SQLite 数据库（严禁第 4 库，`WinSqliteDatabase.cs`）**：全部位于 `archive/converter/generated/`，经 `[LibraryImport("winsqlite3.dll")]` 直连系统内置 SQLite（零 `e_sqlite3.dll` / 零 JIT）：
  1. `catalog.sqlite`（`application_id = 0x48354958` `"H5IX"`）
  2. `forge.sqlite`（`application_id = 0x48354647` `"H5FG"`）
  3. `analysis.sqlite`（`application_id = 0x4835504C` `"H5PL"`）
  - **0 字节非空哨兵铁律（`WinSqliteDatabase.cs:330,354`）**：对空字符串与 0 字节 BLOB 绑定 `fixed (byte* sentinel = "\0"u8)` 非空指针，避免 `sqlite3_bind_blob/text(nullptr, 0)` 在 SQLite 中退化为 SQL `NULL`。
- **内嵌资源清单**：
  - `AsarNexus.Converter.csproj` **8 枚**内嵌资源：`audio-source-gaps.json.gz`、`layout-profiles.json.gz`、`Bundles.json.gz`、`display-ui-recipe.json.gz`、`material-layouts.json`、`audio-banks.json.gz`、`texture-addresses.bin.gz`、`scorch-gradient.module.gz`；
  - `AsarNexus.DsCache.csproj` **3 枚**内嵌资源：`Profiles/campaign-v23.json`、`Profiles/campaign-small-assets.zip`、`Profiles/official-ds-base-97230.json`。
- **11 组具名 PascalCase 检查点 Key（`ConverterJsonContext.cs:16-95`，源生成零反射且与金样 SHA-256 零漂移）**：`CatalogFingerprintKey`、`ForgeCatalogIdKey`、`NativeModuleCacheKey`、`InputBatchKey`、`ConvertedAssetBatchKey`、`ChiefAnimationAssetKey`、`ModuleAssemblyKey`、`AudioPreparationKey`、`MenuArtworkKey`、`MenuUpdateContextKey`、`ScorchGradientKey`（保留 `[JsonPropertyName("original")]` 精确小写属性）。

### E.3 `DsCache` 双形态、跨卷 `X1RelativeRoot` 与 OS 级 `runtime.lock` 互斥
- **零 `.sha256` 侧车与 `runtime.lock` 读写互斥**：`DsManifestStore` 不写 `.sha256` 侧车文件，构建/写入期对 `<manifestDir>\runtime.lock` 持有 OS 排他锁 `FileShare.None`（冲突抛 **`DS_RUNTIME_IN_USE`**）；专服运行期 `DsRuntimeLease.cs:127` 持有共享读锁 `FileShare.Read`（冲突抛 **`DS_RUNTIME_LOCK_CONFLICT`**），允许并发只读启动、阻断运行期覆写。
- **统一有限构建器、唯一缓存契约与唯一 SCNR 算法（`DsRuntimeBuilder.cs` / `RuntimeBuildDirectory.cs` / `DsManifestStore.cs` / `DsRuntimeReader.cs` / `SingletonLightingTransformer.cs`）`[CODE_VERIFIED]` `[LIVE_VERIFIED]`**：Overlay（`asarnexus-ds-overlay/2`）与纯物理独立复制 Standalone（`asarnexus-ds-runtime/2`，零硬链接、`nlinks == 1`）共享唯一 5-action 有限执行过程、唯一现行 tail-root projection SCNR 转换路径（固定产物身份 `DsProfileDigests.ApprovedAlgorithmProfile = h5-v23-campaign-singleton-v2`，零 `AlgorithmRegistry` / V1 分派）与单点原子根提交（提交前完成候选全量校验、再 `WriteAtomicBytes` 切根清单、提交后仅删本 job 与被替代清单明确列举的已知文件及空目录，任何提交后清理枚举或最终进度回调异常仅记为 `Warnings` 而不回滚已提交代次）；跨卷 Overlay 安全持久化相对路径；**零历史缓存兼容与识别**：读取与构建只执行现行 DTO 反序列化与严格契约校验，任何非当前/缺字段/损坏清单统一报 `DS_RUNTIME_MANIFEST_INVALID`，不识别历史代别、不自动替换或删除非现役根文件、不提供迁移或断点续传入口。

### E.4 Tier A 无损并行架构与 NTFS AppContainer ACL 契约（`3d26c7f` / CC-02 更新）

- [CODE_VERIFIED] LocalDS UWP Overlay：同卷 `File.Move` 发布可能保留缺少 LocalDS ACE 的 DACL（本机 NTFS 实验复现）；根目录授权不能证明子项可读。实机曾因授权晚于验收快照而报 `ACL_CHANGED:Payload`。
- [CODE_VERIFIED] 仅 UWP Overlay 在共享租约取得后、验收快照前按现有 Manifest 补齐 ACE；目录授权不向未登记的现存子项传播，文件写 ACL 前同句柄检查单硬链，已覆盖项不写入。X1 仍只读核验。
- **100% 字节等价并行加速**：Stage 8 采用 LPT 降序并行 `ModuleAssembly`（未发布任务重试只由 `ModuleReuseStore` 凭现行每模块 receipt + 全量 SHA-256 复用；确认重建跳过复用 `[CODE_VERIFIED]`）+ 多资产批并行 `ModuleBlockCompression` + 3 路径单遍 `ModuleWriter`（`<=128 MiB` 内存直写、大模块凭可选 `AssetBlockCounts` 零搬迁预留 `tablesSize` 直写、缺失提示无缝降级 `.payload.tmp` 顺序拷贝；消除 `Flush(true)` 风暴）+ `ConvertedAssets` 每次生成批次（已删除资产水位游标与批次检查点） + 并行 `SourceCatalog`/`ConvertedAssets`/`AudioPreparation`/`SourceSnapshotValidator.Verify`；`KeepRebuildData` 默认 `false`（完结自动清理 `archive/converter` 回收 ~12.03 GiB，可 `--keep-rebuild-data` 保留）。
- [CODE_VERIFIED] PC 普通转换不再隐式更新菜单；已有 `playable.json` 时在 `preparation.lock` 内要求 `AllowReplace`（CLI `--replace`），拒绝活跃快照。确认重建重新采集与生成，发布后沿用原有保留与清理机制；未发布任务仍按完整产物校验重试，旧游标及旧 module receipt 不再读取。显式 `--menu-only` 保留。原子根提交不等于所有同路径文件的整树事务。
- **NTFS 父目录暂存与 `AppContainerSecurity` 子项 ACE 自愈**：`ContentStore` 与 `AudioPreparation` 将临时文件暂存至**目标最终父目录**内再 `File.Move`，确保同卷重命名完整继承目录树上的 Forge AppContainer Read ACE（冷构后零修复即 `0` 缺失 ACE）；启动期 `AppContainerSecurity` 仍保留对缺失子项 Read ACE 的自愈兜底。

---

## F. 协议、网络与数据边界硬约束

1. **统一手动双端点网络模型**：`ListenAddress / ListenPort` 与 `AdvertisedTcpEndpoint`、`AdvertisedUdpEndpoint` 显式分离保存；邀请链接仅含 TCP 控制端点与 **64 字符 SHA-256 指纹**，UDP 游戏端点经认证后的 `PrepareHandoff` 下发。
2. **存储双轨隔离与诚实底线**：WGS 离线单人存档（槽 `0–4`，仅在 Forge 未运行时经 `Win32ForgeProcessGate` 事务操作）与 TMS 合作存档（槽 `5–9`）语义严格分离；只用真实登录 XUID，绝不伪造 Xbox Live 会话。
