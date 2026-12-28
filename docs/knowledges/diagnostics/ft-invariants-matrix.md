# 引擎硬约束 vs 自设锁裁决与 `FT-*` 回归测试映射（`ft-invariants-matrix.md`）

> 定位：区分“不可违背的引擎物理硬要求”与“已彻底废弃的历史自设锁”，并将已登记的 `FT-*` 禁区映射到 `AsarNexus-Revived` 现役原生（`native/tests/*.cpp`）与托管（`tests/AsarNexus.V2.Tests/**`）回归测试。

---

## 1. 十大核心争议点裁决矩阵

| # | 争议点 | 契约裁决 | 依据 `engine/00..06` 的引擎真相与本仓核验状态 |
| :-: | :--- | :---: | :--- |
| **1** | `CoopLocalSubscription` 按 `nonce` 变更调 `closeHolder` | **`SELF_IMPOSED_LOCK_REMOVE`** | `closeHolder (0x25CE9E0)` 会诱发 Forge 误判断线跳离小队；本仓 `SameStableGrantIdentity`（`CoopLocalSubscription.cpp:375-380`）仅认 `(xuid, identityRevision, SameGrantParty)` `[CODE_VERIFIED]`。 |
| **2** | `LobbyTransport::TryListen` 扫 `retired_` 抛异常拒重连 | **`SELF_IMPOSED_LOCK_REMOVE`** | 引擎仅要求同一路由无双活跃 `active_` 回调；本仓 `CoopLocalLobbyTransport.cpp:253-260,295` 仅对 `active_` 去重 `[CODE_VERIFIED]`。 |
| **3** | `HookListen("/gameSession/...")` 未命中时回退微软公网 | **`SELF_IMPOSED_LOCK_REMOVE`**（+ `FT-GS-01`） | 本仓按 `activeOwnsGameSession \|\| HasActiveCoopLobbyGrant(GetTickCount64())` + 20s 宽限窗拦截，绝不回退 `originals[1]` `[CODE_VERIFIED: native/forge_probe/coop/CoopLobbyHooks.cpp:315-333]`。 |
| **4** | `CoopLanJoin` 强验 IPv4 与残留 `isLan != 0` 永久拒止 | **`SELF_IMPOSED_LOCK_REMOVE`**（`isLan==0` 为引擎前提） | `CoreLobby vt+0x78` 不消费 IPv4；本仓支持全零 `address`、经 `CoopCoreLobbyLan.h:14-18` 自动清理残留 `isLan`，并经 `CoopLanJoinQueue.h:46-65` 非阻塞化移除 `INFINITE` 等待 `[CODE_VERIFIED]`。 |
| **5** | `CoopBridge` `Action 2/3` IPC 非阻塞队列与完成确认 | **`ENGINE_HARD_REQUIREMENT`** | `0x6418E98` / `CoreLobby` 仅主更新线程可写（`FT-GL-01`）；本仓保持非阻塞队列 + `Action 4` 取消 + `events[64]` 确认 `Applied` + `ClearCoreLobbyLan` 返回 `ERROR_NOT_READY` 驱动 `pendingRelease_` 持续撤防 `[CODE_VERIFIED: CoopCoreLobbyLan.h:6-11; CoopBridgeQueue.h:51-54]`。 |
| **6** | `DsProtocol` 4-IP 白名单过滤 vs 会话级单播翻译 | **`SELF_IMPOSED_LOCK_REMOVE`** | 保持既有 `DSC1/DPA1` ABI（`reserved==0`，零新 `modeFlags`）+ `ASARNEXUS_DS_PROTOCOL_ANY_UNICAST=1`；DS `0x24CA060` 18B IP+Port 隔离多端 `[IDB_VERIFIED]` `[CODE_VERIFIED: native/ds_probe/DsProtocol.cpp]`。 |
| **7** | 切入目标 `Party B` 未 `Bind` 前抢灌单人假快照 | **`SELF_IMPOSED_LOCK_REMOVE`**（违 `FT-CL-02`） | 本仓严禁向未绑定的 `SharedPartyGuid` 上传待命快照，并实施 `(RoomId, RoomGeneration)` 作用域 `RoomRevision` 单调门控 `[CODE_VERIFIED: src/AsarNexus.Probe.Core/Agent/CoopClientCoordinator.Assembly.cs]`。 |
| **8** | 一次性邀请、重连换 `Nonce` 与私网多 IP 混装 | **`SELF_IMPOSED_LOCK_REMOVE`** | 本仓全房周期锁定恒定 `(RoomGeneration, Xuid) -> Nonce`、默认可重入邀请 + 一键刷新/拉黑、纯显式双端点 `CoopNetworkOptions` `[CODE_VERIFIED: src/AsarNexus.Probe.Core/Host/SeatLedger.cs]`。 |
| **9** | 单人合作选人 `ASARNEXUS_DS_CHARSEL_ALLOW_SOLO=1`（仅 1P） | **`ENGINE_HARD_REQUIREMENT`** | 单人合作需 DS `0x12BAF1B`/`0x12BA9AF` + `0x39200A0+0xC0` 旁路；**2P–4P 已于 `c695d0e` 门控关闭**防止 500ms 等待门抢跑（[`02-four-player-architecture.md`](../gameplay/02-four-player-architecture.md) `4P-P1-1`）。 |
| **10** | `LeaveLobby` 保座 vs 主动退队切离 `SharedPartyGuid` | **`ENGINE_HARD_REQUIREMENT`**（`FT-CL-08/09`） | `LobbyProjector` 收到引擎 `LeaveLobby` 保座不踢；主动退房不得让旧 CoreLobby 留在原房且上传单人假快照。`SwitchNativePartyAsync` 到 fresh Standby 是当前实现策略，新 Party Connected 不是引擎硬要求；必须逐项证明旧取得/授权/运输已退休 `[CODE_VERIFIED: CoopClientCoordinator.NativeOps.cs; CoopBridge.cpp]`。 |

---

## 2. `FT-*` 禁区 → 本仓实际回归测试映射

### 2.1 全局并发（`FT-GL-01..05`）与身份冷启（`FT-ID-01..06`）
| 编号 | 禁区简述 | 本仓实际测试落点 |
| :--- | :--- | :--- |
| **`FT-GL-01`** | IPC 线程禁直调 `CoreLobby`/`UserFacade`/虚表安装 | `native/tests/CoopGrants.cpp`、`native/tests/LobbyTransport.cpp` |
| **`FT-GL-02`** | 持自建 `SRWLOCK` 禁调原生回调/释放/`CoreLobby`。LocalDS 平台响应锁内复制当前字节，锁外构造独占堆缓冲和 ServiceLink 流 | `native/tests/LobbyTransport.cpp`、`native/tests/HandoffObserver.cpp`、`native/tests/StorageAndDs.cpp::testPlatformConnection` |
| **`FT-GL-03`** | 未排空禁卸 Hook DLL；禁跨 CRT 释放（须 `PinModuleFor`） | `native/tests/PeAndPatchSafety.cpp`、`native/tests/StorageAndDs.cpp` |
| **`FT-GL-04`** | 禁将 UWP PLM 挂起（`ERROR_PROCESS_IS_PROTECTED` = **`1293 / 700`**）误判崩溃 | `native/tests/PeAndPatchSafety.cpp`、`tests/AsarNexus.V2.Tests/Agent/TransportSuite.cs` |
| **`FT-GL-05`** | 生产 PE 禁放行 `Machine==0`/`Magic==0`，写前必 `bytesMatch` | `native/tests/PeAndPatchSafety.cpp`、`tests/AsarNexus.V2.Tests/Agent/BundleSuite.cs`、`tests/AsarNexus.V2.Tests/Agent/TransportSuite.cs` |
| **`FT-ID-01`** | 禁跳过 `UserFacade` 槽 0 核验（防 `0x1E0F3`） | `native/tests/CoopGrants.cpp`、`tests/AsarNexus.V2.Tests/Coop/CoopNativeFramesSuite.cs` |
| **`FT-ID-02`** | 禁跨 UI 线程直调 `CoreWindow::Activate` 或缓存代理 | `native/tests/ProbePipeAndCampaign.cpp`、`tests/AsarNexus.V2.Tests/Agent/BootstrapSuite.cs` |
| **`FT-ID-03`** | 未切 `off && screen==nullptr && 0x6415D98==0` 禁写 XAML 根 | `native/tests/ProbePipeAndCampaign.cpp`、`tests/AsarNexus.V2.Tests/Agent/BootstrapSuite.cs`、`tests/AsarNexus.V2.Tests/Agent/BundleSuite.cs` |
| **`FT-ID-04`** | 禁伪造登录事件或合成 XUID 绕过 `CheckIsOnline()` | `tests/AsarNexus.V2.Tests/Agent/BootstrapSuite.cs`、`tests/AsarNexus.V2.Tests/Control/DuplexSuite.cs` |
| **`FT-ID-05`** | 未释 `CoopUpdateService (mode=1)` 禁装 `CampaignBridge` | `native/tests/PeAndPatchSafety.cpp`、`native/tests/CoopGrants.cpp` |
| **`FT-ID-06`** | TMS remount 使用原生菜单就绪约束（phase >= 4、无 PGCR、screen+272 == 2、screen+480 非空、验签后的 `0x2147EC0()` 空闲） | `native/tests/ProbePipeAndCampaign.cpp` |

- [CODE_VERIFIED] 冷启存储修复核销 `FT-GL-01/02`、`FT-ID-02/04/05`。Action 0 先于战役桥采样原生 Wrapper 和存储映射，采样在锁外执行，保留真实玩家身份核验和既有桥接顺序。`Agent.CancelDrainsRegistrationAndConfirmsRollback` 的离线管道夹具先返回空样本，再在 WinRT 诊断仍空闲时返回完整原生就绪字段。

- [CODE_VERIFIED] Forge 探针模块家族按完整规范路径判定复用。发现同家族的旧版本或另一安装路径时，在远端装载之前返回 `FORGE_PROBE_RESTART_REQUIRED`。确定性测试覆盖同版、跨版、旧无后缀 DLL 和不相关模块。
- [CODE_VERIFIED] U-4 核销 `FT-GL-04`、`FT-ID-02/06`。Agent 从经过进程创建时间核验的身份推导 `ForgeState`，后台环境检查不占业务操作槽或写缓存。主菜单与后续菜单证据等待共享一次挂起恢复预算，停滞时复用已有窗口唤醒请求。回归见 `BootstrapSuite.RuntimeStateAndReadOnlyQueryDuringLaunch`、`BootstrapSuite.MenuBootstrapResumesSuspendedForge` 和 `BundleSuite.BundleMaterializationAndFastPath`。
- [CODE_VERIFIED] 单人启动核销 `FT-ID-03/04/06`。冷启动从标题页调用原生「继续」，到主菜单便交给玩家选择游戏模式，资源按原生边界挂载。`BootstrapSuite.CancelDrainsRegistrationAndConfirmsRollback` 检查单人发出一次标题补丁，恢复原 XAML 后才注册资源；热复用测试从正在进行的单人对局完成引导复用。
- [CODE_VERIFIED] `FT-ID-03/04/06` 菜单提交复核。`off`、无屏幕和同拥有者是菜单根写入的现有条件。写入与重挂事件完成后发布阶段 4。Report 原样确认无需当前界面，改写分支沿用主菜单、PGCR 和安全换根检查。`BootstrapSuite.MenuBootstrapResumesSuspendedForge` 覆盖在战役大厅完成已开始的挂载及 report 确认。

- [CODE_VERIFIED] 托管诊断回归 `Ui.Diagnostics_OriginalOutputSurvivesRotationAndRefresh` 核对控制台正文、错误详情、旧服务 JSONL、轮替、半行与清空视图。此项读取既有证据，原生线程与锁边界仍按 `FT-GL-01/02` 核验。[排障入口](troubleshooting-playbooks.md#pb-13诊断页查找控制台原文与服务证据)

- [CODE_VERIFIED] Launcher 设置以成功替换目标文件更新已写版本。`Supervisor.SettingsStoreRetriesPendingWritesOnDispose` 覆盖目标锁定下的延迟保存、关窗 Flush、即时保存和取消后退出。`Ui.Diagnostics_WorkerStderrTailDrainsPastLongLine` 覆盖 Worker stderr 长行与 Windows 换行共同达到容量边界后仍继续排空。两项均在 Launcher 托管外围执行，原生 `FT-*` 无对应条目。

- [CODE_VERIFIED] `FT-GL-02/03` 并发审计：`MarkFreeTypeRasterGuardCommitted` 查询模块加载器，AI 对话状态使用互斥量。安装线程挂起同进程线程后等待其中一个线程持有的锁，可形成环路。控制面另有共用取消应答、单读者邮箱与终态管道写入三种独立等待关系。`FT-ST-03..06` 的席位 FIFO 只约束同席工作顺序，同步磁盘访问无需占用房间邮箱。

### 2.2 `ServiceLink` 边界（`FT-SL-01..08`）与火力小队（`FT-CL-01..10`）

- [CODE_VERIFIED] LobbyFix-01 核销 `FT-GL-01/02/03/05`、`FT-ID-01` 和 `FT-SL-01/02/03/07/08`。在 Forge 主更新线程验证 ServiceLink、Forge 和 Xbox Wrapper 的 PE 与目标槽地址，一并安装或反向撤销两处来源 IAT 与 ServiceLink 三槽。来源锁内只更新或复制来源状态，锁外读取 Wrapper GUID 或调用原函数。回归 `LobbyTransport.cpp` 覆盖三种作用域的同 GUID 待定路由、附着前已有派对和外部 SetPartyGuid。
- [CODE_VERIFIED] LobbyFix-01 核销 `FT-ID-04/06`、`FT-CL-01/02/06/07/08/09/10` 与 `FT-LB-01`。同房同进程的暂离保留共享 Party 与席位，先应用 Action 28 同包快照，再转待命。迟到 LeaveLobby 无权创建 LocalStandby。恢复使用现有原生切队、接收最新修订并由 Host 确认席位原生就绪。Field 39 跟随 DS 清单，开局依然依赖 Host 的队长和参赛席就绪。回归见 `ClientConvergenceSuite.TC3`、`CoopClientCoordinatorSuite.PersistentSquadRestoresThreeDeparturesAndOfflineRoundTrip` 和 `RoomAuthoritySuite.DedicatedUnattendedTopologyAndGraceExpiration`。
- [CODE_VERIFIED] `R02-O1` 在 `FT-GL-01/02`、`FT-ID-01/04/06`、`FT-CL-01/02/06/08/09` 与 `FT-LB-01` 的托管入口共用 `ControlActor.StartOperation`。Launch 与 Join 的首次 Attach 都先占用该槽；Join 成功要经过同房间代次、同 PID+Creation、同一原生切队动作以及 Host 就绪确认。取消时，已提交的 Action 36 继续等待原生结果。操作槽在确认回到待命并撤销本次绑定，或取得进程已退出的证据后释放。回归见 `ClientConvergenceSuite.R02O1_*` 及 `TC2`。
- [CODE_VERIFIED] `R02-L2`（`FT-ID-04/06`、`FT-CL-08/09`、`FT-LB-01`）以动作 ID、合作与房间代次、PID 和 Creation 核对清理结果。Action 35 发出后若尚未提交 Action 36，以同一源租约和句柄撤销。已提交的 Action 36 保留源租约并追踪真实结果。进程存活且未确认新本地 Party 时继续阻止下一次入队。回归见 `ClientConvergenceSuite.R02L2_CancelsUnconsumedHandleAndSettlesSubmittedSwitch` 和 `TC1`，后者覆盖 15 秒取消源实际触发、44 秒完成及管道中断后的进程退出。
- [CODE_VERIFIED] `R02-L1`（`FT-CL-06`、`FT-LB-01`）在原生主线程成功观测到非 CoreLobby 后退休旧 LocalStandby。RoomBound 通过 Action 27 查询和精确 lease 撤销，等待同 GUID 重入的原生连接完成。U-3B 后，LocalStandby 同键替换只需满足进程级 lease 顺序。回归见 `CoopGrants.cpp` 和 `ClientConvergenceSuite`。
- [CODE_VERIFIED] U-3B 核销 `FT-GL-01/02`、`FT-ID-04/06`、`FT-CL-01/02/06/08–10`、`FT-LB-01` 与 `FT-ST-03/05`。活跃 RoomBound 保留同租约作用域的快照修订约束。瞬态失败保留同房同进程绑定，恢复继续使用 Host 权威快照和 Action 26 就绪证据。建队初帧、已连接待命和游戏内 Campaign 入口由 `ClientConvergenceSuite.U3B_*` 覆盖。
- [LIVE_VERIFIED] `R02-FULL-01` 宿主机上确认同一 Forge PID+Creation 的退房、重新建房和第二次 Host 就绪。退房后连续 45 秒未收到 `LocalLobbyCleared`，首尾快照保持同一就绪本地 Party。Attach 阶段取消后已观察到真实清理完成。
- [LIVE_VERIFIED] 同候选的用户游戏内退厅路线再次触发 Ready → Cleared。队长的原生 `LeaveLobby` 已到 Host，房间和远端席位保留，队长在同一 PID+Creation 的 `StagedWaiting` 得到三次新本地 Party，约 5–6 秒后各自清除。此路线缺失 clear 时的 `Action 26` 原始样本，首个原因仍未确定。
- [CODE_VERIFIED] 关停在原生退队未确认期间保留独占清理槽。核实同一 PID+Creation 的 Forge 退出后，可重新准备关停清理，替换等待该进程的旧失败计划。若退出事件先于失败回包，旧回包触发同样的重新准备，仍等待实际资源排空。回归见 `ClientConvergenceSuite.TC1` 和 `DuplexSuite.VerifiedProcessExitRefreshesInFlightShutdownCleanup`。
- [CODE_VERIFIED] `FT-ID-04/06`、`FT-CL-08/09`、`FT-LB-01` 的关停复核保留原动作、源房间及目标待命 Party。只有同一 Forge 进程的 Action 26 已确认目标 Party（或已知本地待命 Party）已连接、Action 27 仅有同一身份的 LocalStandby 授权或活跃授权已过期时，才可用迟到的终态释放清理槽。关停复用原退房和单原生执行器。回归 `ClientConvergenceSuite.ShutdownRechecksOriginalLeaveWithoutReplayingNativeSwitch` 覆盖观测暂时失败时保留清理槽、复核成功后关停，且 Action 36 只提交一次。
| 编号 | 禁区简述 | 本仓实际测试落点 |
| :--- | :--- | :--- |
| **`FT-SL-01..08`** | 白名单透传、权威失败禁外泄公网、禁 `noexcept`、同模块 `pplx`、`Hopper 24B TimeInfo`、保留 Query、原子 `TaskPair`、回调禁阻塞 IPC | `native/tests/LobbyTransport.cpp`、`tests/AsarNexus.V2.Tests/Coop/BondWireSuite.cs` |
| **`FT-CL-01`** | Action 36 禁把 `command.lobbyGuid` 传成目标 `Party B` | `native/tests/CoopGrants.cpp`、`tests/AsarNexus.V2.Tests/Coop/CoopNativeFramesSuite.cs` |
| **`FT-CL-02`** | 切入 `Party B` 未 `Bind` 前禁上传本地单人假快照 | `tests/AsarNexus.V2.Tests/Coop/CoopClientCoordinatorSuite.cs` |
| **`FT-CL-03..05`** | 同 Party 换 `nonce` 禁断订阅、`retired_` 禁拒重连、切队前必清残留 `isLan` | `native/tests/LobbyTransport.cpp`、`native/tests/CoopGrants.cpp` |
| **`FT-CL-06`** | 禁旧 `RoomRevision` 覆写同身份、同小队的活跃 `RoomBound` 授权。等修订续租正文须相同 | `native/tests/CoopGrants.cpp`、`native/tests/LobbyTransport.cpp`、`tests/AsarNexus.V2.Tests/Coop/CoopClientCoordinatorSuite.cs` |
| **`FT-CL-07..09`** | `JoinLobby` 前禁投 `ArenaHoppers`、`LeaveLobby` 保座、主动退队必切离 `Party B` | `tests/AsarNexus.V2.Tests/Coop/LobbyProjectorSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/RoomAuthoritySuite.cs`、`tests/AsarNexus.V2.Tests/Coop/CoopClientCoordinatorSuite.cs` |
| **`FT-CL-10`** | `OfflineLobby` / `sessionReady==0` / `dedicatedGate!=0` 禁调 `vt+0x78` | `native/tests/CoopGrants.cpp`、`native/tests/HandoffObserver.cpp` |

#### 托管网络可靠性

| 不变量 | 约束 | 回归 |
| --- | --- | --- |
| 半开控制连接 | [CODE_VERIFIED] 校验房间阶段和席位占用后，依序校验重绑密钥、本机来源的环回限制、XUID 与黑名单、开局冻结名单。通过后才转移连接并以 `SEAT_SUPERSEDED` 关闭旧连接。迟到通知同时核对连接 ID 和连接实例 ID。 | `Coop.NetworkReliability.W1` |
| 入队与重连预算 | [CODE_VERIFIED] 入队中断复用取消和撤防，保留席位及已移交的 Forge。下一次加入仍需原生入队证据。DNS 与拨号共用连接预算，重连的 TLS、RPC 及邮箱投递受同一剩余宽限约束。核销 `FT-CL-01/02/06/08/09`、`FT-LB-01`。 | `Coop.NetworkReliability.W2–W3` |
| 对局席位与端口 | [CODE_VERIFIED] 对局的非主动断线宽限为 Host 120s、Client 105s，大厅为 60s、50s。保留冻结名单以及主动离开、踢出和 Forge 退出的即时处理。进入专服前仍先停 UDP 探针并交接端口。核销 `FT-DS-05..08`、`FT-GS-06..08`。 | `Coop.NetworkReliability.W4`、`RoomAuthoritySuite.TR3_FrozenStartupRebindBlocksDropIn` |
| 大厅 UDP | [CODE_VERIFIED] 每轮等待 5s，至多发送两包，探测窗至多 1.2s。Host 按 25s 已验签回执判断就绪。上报失败保留旧确认态，下一轮继续，RTT 按 15ms 差值或 30s 节流。上报使用自己的 5s 预算，准备异常也会投递完成事件，由当前代次和连接结算。保活重启前须有活动 Peer。 | `Coop.NetworkReliability.W5–W6`、`Wave60P0RegressionSuite.DedicatedUnattendedLeaderPromotionAnd26sReconnectUdpRecovery` |
| Relay 与控制面诊断 | [CODE_VERIFIED] Relay 双向任务均存活时才报告运行，分开统计错误源和收发错误。瞬态接收错误计数后继续收包，终止类错误退出相应转发任务。复用已就绪 Forge 加入小队前检查合作 Loopback 权限。读写超时、队列满及 Socket 断因保留原码，Writer 退出结算挂起 RPC。 | `Coop.NetworkReliability.W7–W8` |
| Relay 回包与缓冲区 | [CODE_VERIFIED] 远端回包按 IPv4 地址匹配，允许同 IP 的不同源端口。出站目标仍为配置的 IP 和端口，本地仍限环回并按 IP 与端口跟踪客户端。两个 Socket 请求 4 MiB 接收和 1 MiB 发送缓冲，单报文缓冲为 65535 B。启动日志记录实际缓冲值和设置或读取失败的 Winsock 错误。 | `Coop.NetworkReliability.W7` |
| 换关续租与重绑健康校验 | [CODE_VERIFIED] `InDedicatedMatch` 阶段非房主队员跳过 `IsOp12FrontendSafeForCoop` 门控持续续租 Action 27（防 60s 租约到期触发 `closeHolder 0x25CE9E0`），`InRoomLobby` 仍保留 `4P-P1-2` 门控；单原生循环先执行 Action 34 任务换代/续租再执行 Action 27；`ArmingHandoff` 阶段保留或延迟吸收更高 `MissionGeneration`；同 `MatchGeneration` 重绑快速 ACK 必验活动 Forge、`ClientUdpRelay.IsRunning` 及 `GameId`（`ArmingHandoff` 失效可撤防重装，`InDedicatedMatch` 失效拒发 `Ok:true` 且不中断队友）。核销 `FT-CL-01`、`FT-GS-01`、`FT-LB-01`。 | `Coop.NetworkReliability.W9–W10`、`Coop.FourPlayer`、`Coop.Endgame` |

### 2.3 游戏会话（`FT-GS-01..08`）、`LocalDS`（`FT-DS-01..09`）与选人存储（`FT-ST-01..06`）
| 编号 | 禁区简述 | 本仓实际测试落点 |
| :--- | :--- | :--- |
| **`FT-GS-01`** | 无合作租约且未预置 Action 34 禁推 `GameSessionGrainId` | `tests/AsarNexus.V2.Tests/Coop/CoopClientCoordinatorSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/RoomAuthoritySuite.cs` |
| **`FT-GS-02..06`** | `/gameSession/` 禁回退公网、主线程 Holder、`epoch` 校验、逆序 `tuple` + `vt[4]`、Revoke 保历史环 | `native/tests/LobbyTransport.cpp`、`native/tests/HandoffObserver.cpp`、`native/tests/CoopGrants.cpp` |
| **`FT-GS-07..08`** | 自然完赛的 Action 3 有界等待离开 ClientInGame，Action 2/3 必核 `events[64]` 确认 `Applied`、空大厅 `pendingRelease_` 持续重试、禁传域名/非 1343/持锁调原生 | `native/tests/CoopGrants.cpp`、`tests/AsarNexus.V2.Tests/Coop/CoopClientCoordinatorSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/CoopEndgameSuite.cs` |
| **`FT-DS-01..03`** | 专服 ServiceLink 禁阻塞/无体放行、同模块 `pplx`、写 `0xCC` 前必 `bytesMatch`。平台零字节空闲保活，半帧撤防，可识别 DPC1 错误按版本返回等宽 DPA1。已加载的修订 1 允许经当前原生身份核对的首拍心跳先行绑定，首次协议控制受理即关闭此启动入口 | `native/tests/StorageAndDs.cpp::testPlatformConnection`、`native/tests/PeAndPatchSafety.cpp` |
| **`FT-DS-04`** | [CODE_VERIFIED] 首次消费房主的战役正文。释放 `state+64` 后，新局同步应用难度与 16 骷髅；选槽续玩从同一修订提取完整变体并返回相应 DTMS 正文 (`0x12D2E20`) | `native/tests/StorageAndDs.cpp`、`tests/AsarNexus.V2.Tests/Coop/CampaignCatalogSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/MatchRunnerSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/CoopSavePipelineSuite.cs` |
| **`FT-DS-05..08`** | 运行期按房间邮箱顺序执行缩容（`RosterShrink`）或经同 GSG `/gamehoststate` 请求授权的任务换代（`MissionAdvance`，允许相等或缩小当前名单、换发非零新 `MatchId`），禁止恢复已永久移除席位。暂停不判卡死、主线程拍末采样并按 `(GSG, MatchId)` 隔离锁存 `CampaignWon(0x0800)`、`17/12` 及 `DSU1` `MatchOver/ServerShutdown` 单调进入 Draining（普通战役 `15` 归入有界换关窗口）、`DSC1/DPA1 v4` 且 `12..17` 保持对齐、进程先停再拆管道、**LocalDS 确认退出前严禁释放 `ActiveSession`/`DsRuntimeLease`/`1343/udp` 或伪报 `CleanupCompleted`**、只读 VFS 与 `0x6A84A20` 双读校验 | `native/tests/StorageAndDs.cpp`、`tests/AsarNexus.V2.Tests/Coop/MatchRunnerSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/CoopTmsAndDsWireSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/CoopEndgameSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/FourPlayerHardeningTests.cs` |
| **`FT-DS-06/07` 终止诊断** | [CODE_VERIFIED] 同一局的 MatchRunner 终止原因、原始消息和决策帧随清理发起、未确认停服、重试成功传递，清理错误单独记录。两个连续暂停和加载窗口分别进入正向覆盖，并验证计数倒退、停滞、加载超时和会话身份变化。 | `MatchRunnerSuite.RepeatedCampaignTransitionsKeepWatchdogsArmed`、`FourPlayerHardeningTests.UnconfirmedDsStopBlocksClearGameAndCloseRoomUntilConfirmedExit` |
| **`FT-DS-09`** | [CODE_VERIFIED] `DsStreamBody.cpp` 校验双虚表指纹，保留 `ServiceLink + 0x164140` 的原生 47 槽与原生控制块，挂接 `+0x164108` 的 4 槽 `_Ref_count` 克隆表。仅替换 `_Destroy`，按摘除登记、原生析构、释放正文的顺序收尾。统一构造器为成功响应置位 `holder+0x40`。 | `native/tests/StorageAndDs.cpp::testServiceLinkStreamTables`、`testOwnedStreamRefCount`（CFG 下执行 slot 40 / `_Destroy`，覆盖错配拒绝、同址重入与旧块释放） |
| **`FT-ST-01..02`** | 联网选人只读不写 `+0x34/+0x55`、X1 绘制次序（`0x15CF20B/255`）仅战役门控、64 位 `drawSelection` ABI、单宿主 `0x5DA21966`、语音观测按选人槽独立去重、`0x1C8847A`+`0x1C90648` 双层键盘门控、`0x36A4710` 栈拷贝左右→上下重映射、`0x16EB669` 临时拷贝 1P 解锁，原生调用抛出时只执行一次。1P 专服 `ALLOW_SOLO=1`（2P–4P 关） | `native/tests/ProbePipeAndCampaign.cpp`、`native/tests/StorageAndDs.cpp`、`tests/AsarNexus.V2.Tests/Coop/MatchRunnerSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/FourPlayerHardeningTests.cs` |
| **`FT-ST-03..06`** | WGS(`0..4`) vs TMS `LocalOnly` (`5..9`) 隔离、**`TmsStore` 三件套（正文+`.meta.json`+`.display.txt`）按槽原子提交与幂等恢复（`slot-recovery-*`）**、`ForgeSaveGameMetadataAbi +0x28` Windows `FILETIME`、全槽 `5..9` `VerifiedResume` 与退局多槽同步、主线程 `0x1C58920` + 35ms `0x1DDDD50(6)`、[CODE_VERIFIED] `FT-ST-05` 与 Lobby 共用 `answerInboundBodyTask`，在 4 槽 `_Ref_count` 析构前摘除所有权，并统一调用 `ServiceLink + 0x2AF80(holder+0x40)`。空 GET 与存储 I/O 失败返回 500，DTMS 工人继续接收。Forge 槽按写入序号确认，同 SHA 刷新失败可重试，WGS 以最后成功落盘的 journal 为准，Forge 本地读取句柄在异常下关闭。保留 `>4MiB` 分块续传 | `native/tests/StorageAndDs.cpp`、`tests/AsarNexus.V2.Tests/Coop/TmsStoreSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/CoopSavePipelineSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/LobbyProjectorSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/Wave60LifecycleP0Suite.cs`、`tests/AsarNexus.V2.Tests/Converter/WgsSavesSuite.cs` |

- [CODE_VERIFIED] 合作大厅手动换关核销 `FT-LB-01`、`FT-ST-03..06` 和 `FT-DS-04`。`LobbyProjectorSuite.MissionReselectionClearsStaleSlotOnlyForLobbyUpdate` 覆盖两种房间拓扑中的选关快照、重复提交、错误开局拒绝及原存档续玩。只在 `UpdateCampaignUi` 剥除失配的旧续玩字段，`StartCampaign` 继续严格校验存档。
- [CODE_VERIFIED] `FT-DS-05..08` 的设置消费确认关联当前代次的 Bond 正文并核对 GSG 业务字段。`native/tests/StorageAndDs.cpp::testPlatformConnection` 通过真实 DPC1/DPA1 管道验证复制空隙差异可确认，错误地图、场景或 MatchId 仍缺失 `0x10`。
- [CODE_VERIFIED] Stability-Clarity-01 U-3 核销 `FT-DS-08` 与 `FT-ST-03..06`。房间收尾的重复请求再次调用幂等停服，进程未确认退出时保留运行租约和专服管道。DTMS 的一次交换共享 15 秒 I/O 预算，超时取消并排空后映射 503。客户端 TLS 分离控制帧和存档分块，控制配额保留分块进度，Pong 无法入队时终结连接及待回请求。回归见 `RoomAuthoritySuite.InterleavedMatchCleanupTeardownAndFailureSurfacing`、`MatchRunnerSuite.StopTimeoutRetainsLeaseBlocksSecondMatchPropagatesToRoomAndRecoversOnRetry`、`StorageAndDs.cpp::testDtmsPipeDeadline` 和 `CoopPeerProtocolSuite.PeerClient*`。
- [CODE_VERIFIED] U-4 核销 `FT-GS-07/08`、`FT-DS-05/08` 与 `FT-ST-03..06`。当前局 Forge 解绑立即撤下席位的对局投影并保留原名单重连资格。开局者或全部在线参战进程失去绑定时调用现有停服链路。TMS 在同槽原子提交锁内核验分块传输的基础修订。WGS 与按键文件继续受进程互斥保护。回归见 `RoomAuthoritySuite.TR3_FrozenStartupRebindBlocksDropIn`、`TmsStoreSuite.NewerCommitRejectsStagedBase` 和 `LauncherUiViewModelSuite.ForgeRuntimeSeparatesOfflineAndLiveOptions`。
- [CODE_VERIFIED] Forge 步行改键核销 `FT-ST-03..06` 与 `FT-GL-03`。确认绑定到同一 WGS 位置和配置修订。冲突预览与过期确认不产生新事务。提交包围原有三文件写入并回读，保留 Vehicle、手柄设置、Reload 与战役存档。运行时代码在正常重新装载后更新。回归见 `WgsSavesSuite.ForgeGameplayControlsConflictConfirmationAndDefaults` 和按键事务崩溃回滚用例。

- [CODE_VERIFIED] UI-Review-01 W1 保持 `FT-DS-10`、`FT-ST-03..06` 的既有资源/存档准入及写盘边界。Launcher 的目录存在性不等于资源 Ready；错误映射保留实际 RawCode/Detail，未知 CACHE_ 不推断资源损坏；WGS 扫描告警、损坏原因及恢复关窗警告在现有模态中可见，未改变操作所有权。回归见 `Ui.ContractCopySemantics_EnvironmentErrorMapperAndPerfOverlay`、`Ui.LiveIssuesFiveFixRegressions`、`Ui.P0Concurrency_WgsCloseGuard_StalePush_KeybindFailClosed_KickSnapshot_AndWorkerRunning`、`Ui.OffscreenSkiaLayout_780x570And720x540_BilingualV1Cohesion`。
- [CODE_VERIFIED] X1 核销 `FT-DS-08` 和 `FT-DS-10`。UWP 启动由 LocalDS 的实际 I/O 判定源目录可读性，原 VFS 路由、写隔离和自有目录授权保持有效。`TestDsVfsIat` 覆盖原 Win32 错误与路径，`DsLifecycleConvergenceSuite.TL5`、`TL7` 覆盖外置 ACL 不变与启动错误回传。
- [CODE_VERIFIED] Global-Stability-Closure-01 核销 `FT-GL-01/02/03/05`、`FT-ID-04/06`、`FT-CL-08/09`、`FT-LB-01`、`FT-DS-05..08/10` 和 `FT-ST-03..06`。停服先进入有限的获取排空及退出确认。核心读取失败时跳过 DSR1 本拍。DTMS 托管管道对每笔交换限时 15 秒。同 SHA 的 TMS 元数据复用同槽提交与原生刷新。回调锁只从发布前初始化移除，已发布路径仍按原约束排空。[LocalDS 启动与租约](../engine/07-localds-runtime-sources-and-boot.md)
- [CODE_VERIFIED] PC 重建沿用资源占用与原子发布边界。已有发布快照须明确确认；活跃快照不可替换，未发布任务重试只复用已校验完整产物。回归 `TierAPerf.PcReplacementRequiresConsentAndUnusedCache`、`TierAPerf.PcModuleExactRemovalReuseCorruptionAndMenuUpdate`、`Ui.PcReplacementConsentAndRetry`。
- [CODE_VERIFIED] 转换器首开使用自身的选择查询资源，沿用 `FT-DS-10` 的服务器资源准入边界。战役快速校验从现有快照只读派生，正式准备将派生索引写入同快照的格式子目录。回归 `Ui.ConverterActivationVerifiesItsOwnResources`、`Agent.BundleMaterializationAndFastPath` 覆盖范围隔离、旧索引保留和真正不兼容的索引失败。
- [CODE_VERIFIED] UI-Review-01 W2/W3：合作成员详情只投影 `CoopSeatView` 已有字段，未测量的 TCP/UDP RTT 显示 `—`，不得以 `0 ms` 代替；控制连接断开时不显示过期 RTT，且为唯一的成员故障态（UDP 未连通、缺资源为需要注意）。未改变席位来源、踢出确认或功能区命令。回归见 `Ui.CoopSeatDetails_UnmeasuredRttNeverZero_AndHealthSeverity`。
- [CODE_VERIFIED] 信息胶囊保持 308×156 DIP，详情最多两行。短详情原样显示，超长详情按字体和可用宽度保留首尾，悬停提示保留全文。离屏回归 `Ui.OffscreenSkiaLayout_780x570And720x540_BilingualV1Cohesion` 核对渲染文本及与进度条、取消按钮的边界。

[CODE_VERIFIED] 大厅连局与存档的反死锁不变量

| 编号 | 约束与确定性回归 |
| --- | --- |
| INV-DL-1 / INV-DL-2 | 未绑定席位保持 Staged。迟到的解绑和异步身份核验按 PID、创建时间和身份修订隔离。`RoomAuthoritySuite.CrashDetachBeforeMatchCleanupNeverOverwritesToInMatchAndReopenedLeaderStartsImmediatelyWithOnlineMembers`、`TR2_AsyncLocalVerifierCannotReplaceNewerProcess`。 |
| INV-DL-3 | 同一 Actor 回合接收队长有效开局并冻结在线且已入队的参赛席。候场席没有游戏会话，赛中仅原名单可重连。同上队长重开回归及 `TR3_FrozenStartupRebindBlocksDropIn` 核销 FT-DS-05、FT-GS-01。 |
| INV-DL-4 | 同进程先完成旧局撤防，再走新局 Relay、Action 34、Action 2 生效和 HandoffAck。`CoopClientCoordinatorSuite.ConsecutiveStartCampaignWhilePostMatchReturnBarrierActiveDrainsPriorDisarmAndArmsCleanly` 核销 FT-GS-06..08、FT-LB-01。单原生循环与小队作用域按 FT-CL-01..10 核验。 |
| INV-DL-5 | 新 Forge 重新配置并枚举合作槽。磁盘 SHA 匹配后对当前进程 ForceRecheck。`CoopSavePipelineSuite.CrossProcessForgeRestartForcesBridgeRecheckAndCachedManifestForceRecheckWithoutChunkRedownload` 覆盖冷启和大厅重挂载。 |

- [CODE_VERIFIED] Wave A 后续核销 `FT-DS-05`、`FT-GS-01/06..08`、`FT-CL-08`、`FT-LB-01`、`FT-ST-03..06`。回归分别覆盖协议 Join 早于实际入队、Actor 先接管交接、断线期间 Forge 退出、旧存档完成事件与新槽修订重叠。

### 2.4 渲染着色器库与完赛调度（`FT-RD-01..05` / `FT-AA-01` / `FT-LB-01`）

- `[CODE_VERIFIED]` AdaptiveStep-01 核销 `FT-GL-01/02/03/05` 和 `FT-RD-02/03/04`。原生更新线程独占采样策略和时钟写入，呈现及贴花线程用有界无锁读取。七处调用纳入既有挂起事务，复用 ForgeProbe 模块钉住、写前复核及逆序回滚。渲染银行、纹理流送、GPU 退休及 4K UI 门控沿用现役路径。`native/tests/DisplayPolicy.cpp::testAdaptiveStepPolicy` 覆盖窗口、档位和退避，`testPiecewiseClock` 覆盖线程归属、锚点、回退及淘汰，`testAdaptivePatchTransaction` 覆盖开关、逐字节拒装和回滚。原有 `TestUi4kAssetGate`、银行发布及纹理上传用例共同覆盖渲染边界。[原生帧序和签名](../engine/10-forge-display-and-timing.md#分段时间调用点) · [排障入口](troubleshooting-playbooks.md)

- `[CODE_VERIFIED]` HighRes-Fxaa-Fix-01 核销 `FT-GL-02/03/05` 与 `FT-RD-02/03`。三处宽度阈值在现有桥接事务中签名校验、等宽写入与回滚。一次性冷启归一化经既有 Frame 3 入口和有效 TLS，进入银行发布锁前调用原生 AA 设置器。`DisplayPolicy.cpp::TestHighResFxaaThreshold` 覆盖 189 个签名字节分别失配、三处范围重叠、精确提交和字节恢复、宽度与 AA 模式判定及 pending 的提交与撤销。[后处理 FXAA](../engine/10-forge-display-and-timing.md#后处理-fxaacs-211-vs-ps-212与高分辨率阈值边界)
- `[CODE_VERIFIED]` RenderSimplification-01 核销 `FT-RD-01..05` 与 `FT-GL-01/02/03/05`。沿用冷提升、银行发布、非等待上传、围栏退休和 4K UI 门控。桶 1 每个有效预测补全声明，`testMaterialPinDeclaration` 验证首拍全量、同数量换键、去重、坏向量及异常后重建。 `testMaterialPinFilter` 覆盖标签、对象变体、模型依赖与候选防护边界，`testMaterialPinPatchValidation` 覆盖挂点签名与回滚。保留 `TestHighResFxaaThreshold`。[纹理流送](../engine/08-forge-texture-streaming.md#2-composer定义钉住与实例钉住)
- `[CODE_VERIFIED]` Independent-Build-01 核销 `FT-GL-01/02/03/05`、`FT-ID-02` 与 `FT-RD-01..03`。显示补丁按原生字节安装，窗口跟随器只确认外层窗口恢复世代，由 Forge 发布全屏请求。GPU 队列锁外释放 COM 引用，回滚先恢复代码，工作线程的有界等待在兄弟线程恢复后。标准 PSO 库移除配方虚表挂点，保留着色器银行发布、原生非等待纹理上传和 DRED 显式开启。回归见 `DisplayPolicy.cpp`、`GpuRetirement.cpp`、`ForgeDataGuards.cpp` 和既有 `testAsyncTextureUploadPatch`。[显示与过场](../engine/10-forge-display-and-timing.md) · [GPU 退休](../engine/11-forge-gpu-retirement.md) · [原生数据护栏](../engine/12-forge-module-inflate-and-sound-tags.md)
- `[CODE_VERIFIED]` Forge 挂起恢复交换链防死锁修复核销 `FT-GL-01..05`、`FT-ID-02` 与 `FT-RD-02/03`：`GpuDeferredRelease` 在 `0x157A5D0` 入口经无锁只读 `QueryInterface(ID3D12Resource) + GetDesc().Flags` 识别 `D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET`，命中时跳过额外 `AddRef()` 与 4 帧 `HoldOwned`，直接交由原生在 `0x1530E30 → 0x15D9460(a3=1)` 同步 GPU 排空后即时释放旧交换链后缓冲区；普通流式贴图保持 4 帧 + Fence 退休；零原生生命周期接管（未改 `0x5E8D40`/`0x1530E30`/`0x1530DC0`/`SurfaceResumeGuard`）。回归见 `native/tests/GpuRetirement.cpp::testRenderTargetBypassesDeferralAndTextureRetiresOnFence`。

- [CODE_VERIFIED] `MaterialPinStreaming` 在 `0x949C29` 先运行原生实例遍历。在 `0x5A3C718` 共享锁内只读快照至多 512 个 `(tagHandle, variantIndex)`，解锁后核验 `TagPool` 与已发布快表。`testMaterialPinSnapshotBound` 覆盖锁取得与遍历上限。
- [CODE_VERIFIED] Stability-Clarity-01 U-2 核销 `FT-LB-01`、`FT-CL-08` 与 `FT-GS-01/07`。本机房主先退 Agent，再停 Host。普通停服通知走正常退房。回厅上报核对进程身份和房间小队，宿主在收到开局时冻结当前参赛资格。回归见 `Ui.CoopDualEndpointSync_ExplicitSubmitAndStagingStateMachine`、`ClientConvergenceSuite.TH2` 和 `RoomAuthoritySuite.TR3`。
- [LOG_VERIFIED] `R02-CLOSING-01`（`PID 6964 / 40240`）与 `R02-CLOSING-02`（`PID 23832`，合作进入 `w1_miningtown` 时 `0x2A0C1DC` 扫入将被 `0x2A201B0` 丢弃的未提升 `alternate`，致 `publicationPending=1` 永久停帧）连续两轮触发进关锁帧。按两轮停损铁律，换关渲染整套回归 `c33c8ec`（与 `1207df2` 同构）已验证无卡死的 `BankPostDispatch` + 17 行 `DecideFramePermit` 链路（`stagedView` 放宽至 `index < 1088`）。
- [CODE_VERIFIED] `FT-DS-10` 使用单一文件锁保护平铺提交。确认覆盖范围为本次生成路径及有效旧清单识别路径；本次输出同名文件可覆盖，其他未知文件保留。受控提交异常回滚移动；多文件平铺不具备掉电原子性，强停后无效根须拒绝并按明确确认完整重建。回归见 `DsCacheSuite.FlatReplacementPreservesUnmanagedEntries` 和 `CommitBoundaryPreAndPostSwap`。
- [CODE_VERIFIED] LocalDS 恢复核销 `FT-DS-08/10` 与 `FT-GL-05`。Release 1.0 VFS、协议和退出前租约释放顺序保留。Standalone 两种体积共用 602 项核心身份。仅外部 Win32 的 Low 令牌使用同用户、当前局的 Low 写入对象。现有 DsCacheSuite 启动路由及原生 TestDsVfsIat 覆盖沿用。
- [CODE_VERIFIED] Overlay 就绪、建房及租约使用解析到的 X1 内容根。检查 285 项 X1 文件的存在、大小、重解析点和物理包含关系。回归见 `Step05Contracts.R02U1_OverlayReadinessRequiresBoundX1Files`。
- [CODE_VERIFIED] 无活动合作会话的 Agent 即使附着单人 Forge，普通退出仍走 `Shutdown`。启动器在 `Stopped` 确认前保持可重试，原生桥的撤防和进程所有权仍按 `FT-LB-01`。回归见 `Ui.LiveIssuesFiveFixRegressions`。
| 编号 | 禁区简述 | 本仓实际测试落点 |
| :--- | :--- | :--- |
| **`FT-RD-01`** | `[CODE_VERIFIED]` 冷同步提升后须补回常驻材质与 `mtsb` 依赖。Stage 7 持 `0x61B0340` 校验当前主表银行与候选 `mats` 身份，仅为 `alternate == 0` 的有效冷提升补入，释放锁后调用 `0x15C7A60`。保持 `reload(0)`，禁止提升后调用 `0x15C7630` 及跳过空 PSO 绑定 | `native/tests/ProbePipeAndCampaign.cpp::testColdLoadPrePromotedShaderBanks` |
| **`FT-RD-02`** | 保持 `c33c8ec` 已验证 `BankPostDispatch` + `DecideFramePermit` 换关渲染链路：Stage 8 回调无阻帧入队 `posts.enqueue(argument)`，无调用者地址过滤的 `swapIn (0x29EFC40)` 首拍与 `releaseCallback`（位于 `0x2A201B0 / 0x29EF490` 之后）调用 `runDeferred` 持 Frame 3 与静态 TLS（`index < 1088`）执行 `capturePublication -> reload(argument)`；严禁新增 `MinimalRenderGate` 自锁或 `0x2A0C1DC` 换表前钩子、严禁超时强制放行。`0x61E6A94` 为 4×`int16` 打包视口矩形 | `native/tests/ProbePipeAndCampaign.cpp::testBankPostAndFramePermit` |
| **`FT-RD-03`** | [CODE_VERIFIED] `PrepareAsyncTextureUpload` 默认启用（`0x6D9592 -> 0x1560B40`）。仅在 `ASARNEXUS_ENABLE_DRED` 精确等于 `1` 时自动强制启用 DRED，保留 `AsarEnableDeviceRemovedExtendedData` 与全部 15 项导出。仅在 `FAILED(hr)` 时读取并调用可用的 `gCaptureGpu`，同时保留原始 HRESULT 与 last error。桶 1 帧声明须保留全部已核验候选，禁止跨预测轮转或按自建预算截断。严禁新增 `0x1577E00`/`0x15C47C0`/`0x155E9F0` 或热路径诊断环投机干预 | `native/tests/ProbePipeAndCampaign.cpp::testAsyncTextureUploadPatch`、`native/tests/PeAndPatchSafety.cpp::testDredOptIn`、`testCommittedResourceObservation` 与 `TestPeAndPatchSafety` 内的 15 项 Diagnostics 导出断言。 |
| **`FT-RD-04`** | `[IDB_VERIFIED]` `[CODE_VERIFIED]` 高分辨率保留原生 WPF Mode 3。Mode 2 有 FastHUD 空参数故障，Mode 0 会跨 pass 重画。核验 `0x1CAE830` 的完整签名与原有可写保护后，在挂起事务窗内将 `0x63EFB35` 锁定为 `1`，回滚恢复原值。该数据槽独立于 `NativePatchSet`，严禁对其申请 `PAGE_EXECUTE_READWRITE`。兄弟线程恢复后读取和记录四个原生槽位。 | `native/tests/DisplayPolicy.cpp::TestUi4kAssetGate`。[原生门控与锁存](../engine/10-forge-display-and-timing.md#4k-ui-资产与-wpf-模式锁存) |
| **`FT-RD-05`** | `[IDB_VERIFIED]` `[CODE_VERIFIED]` 扩展帧率质量预算用 `16.667f`，阴影与动态光使用整数 60 Hz 步进。挂点经 `NativePatchSet` 逐字节校验、提交与逆序回滚。RenderSimplification-01 由原生三槽选择器核对 Fence，并由原生消费待查询位。实时过场沿用原生 Metronome Mode，扩展档的过场行保持 60 Hz，AdaptiveStep 只覆盖游玩行，保留原生强制 30 Hz。原生队列限流、Present 和纹理降档判断沿用既有路径。 | `native/tests/DisplayPolicy.cpp` 中的 `testRenderThrottleBudget`、`testRenderThrottleObservation`、`testRenderFeedbackCadence`、`testCinematicMetronomeDispatch`、`testCinematicAudioAndAnimationAt60Hz`、逐字节确认 BSP 消费点保留原指令的 `testRenderFeedbackPatchTransaction`。[原生显示证据](../engine/10-forge-display-and-timing.md#高帧率渲染降级bsp-遮挡与光照反馈) |
| **`FT-RD-06`** | `[IDB_VERIFIED]` `[CODE_VERIFIED]` 全屏 Bink 输出逐帧按实际视口与源视频尺寸等比内接、居中。只经全屏尾跳给原生绘制函数传入矩形，沿用原有纹理采样、音轨与播放时序。384×384 离屏纹理与实时过场黑边各走原路径。 | `native/tests/DisplayPolicy.cpp::testBinkOutputRectangle`。[原生显示证据](../engine/10-forge-display-and-timing.md#bink-文件播片的输出矩形) |
| **`FT-AA-01`** | **Repairs-01 Track A**：Solo Normal `ClientEndGameHandler::Update (0x2561330)` 在静态单例 `handler (0x641AA80)` 的 `+88/+91/+92` 任一非零期间严禁每帧重入 `0x2561443`/`0x2561461` 向固定 256 槽 Queue 23 注入已完成任务续体（防 `0xC033343D "Failed to schedule task"`），且不维护第二套派发状态；同时严禁吞 `0x6643BA` 或伪写 `handler+88 = 1` | `native/tests/ProbePipeAndCampaign.cpp::TestProbePipeAndCampaign`（`A-T1..A-T6`） |
| **`FT-LB-01`** | **Repairs-01 Track E / U-3B**。Action 27 的 lease 在同进程递增。活跃 RoomBound 按 `(xuid, identityRevision, partyGuid)` 校验修订，拒绝 `> uint32.MaxValue` 静默夹断。`LocalStandby (0x100)` 与 `RoomBound (0x0)` 物理隔离，严禁在无房间时伪造 `StartCampaign` / `GameSessionGrainId`。严禁 `ClearGame` 绕过 `RoomRevision` 栅栏，严禁以 `InitializeLobby` 代替实机 `Action 26 (Provider==CoreLobby && Connected && ReadError==0)` 提升 `InCoreLobby`，严禁 `ForgeAgentActor` 关闭清理阶段重启本机持久桥循环 | `native/tests/CoopGrants.cpp`、`native/tests/LobbyTransport.cpp`、`tests/AsarNexus.V2.Tests/Coop/{CoopNativeFramesSuite,LobbyProjectorSuite,RoomAuthoritySuite,FourPlayerHardeningTests,CoopClientCoordinatorSuite}.cs` |
| **`FT-DS-10`** | **`LocalDs-Runtime-Repair`**：`DsCache` 强制物理复制零硬链，以 `runtime.lock` 排他保护 `.staging/<runId>/` 校验及平铺提交。物理包含关系核验使用 `FILE_READ_ATTRIBUTES` + `FileShare.ReadWrite \| FileShare.Delete`，规范化的本机长路径在 Win32 打开时使用扩展前缀。`DsProbe` 禁 `DllMain` 自启，仅认 `AsarLocalDsInitializeEarly` 严格返回值。`InjectorHost` 仅认规范完整路径远端装载，UWP `debugger-callback` 仅在 `PES_SUSPENDED` 时调用 `Resume`，失败时回收已确认的 `(pid, creation)`。合作与转换器草稿物理隔离，`MatchRunner.RunBootAcceptanceAsync` 共享唯一 `ActiveSession`。UWP Overlay 在租约内、验收快照前按 Manifest 补齐自有资源 ACE，不传播至未登记的旧子项、不写共享硬链，X1 保持只读。 | `native/tests/{PeAndPatchSafety,StorageAndDs}.cpp`、`tests/AsarNexus.V2.Tests/DsCache/DsCacheSuite.cs`、`tests/AsarNexus.V2.Tests/Coop/{MatchRunnerSuite,RoomAuthoritySuite}.cs`、`tests/AsarNexus.V2.Tests/Ui/LauncherUiViewModelSuite.cs`、`DsLifecycleConvergenceSuite.TB3_BootImmutabilityReportsCoverageDeletesAddsRootAclAndHonestStoreUnknowns` |
