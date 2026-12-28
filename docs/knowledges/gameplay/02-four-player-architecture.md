# 02｜四人级（2P–4P）合作战役架构承载力评估与 IDA 逆向实证

> 镜像基线：`halo5forge.exe`（`12719`，`0x7FF763100000`）、`halo5server.exe`（`97230`，`0x140000000`）、零售对照 `game_Release.exe`（`0x140000000`）

---

## 1. 核心架构结论

本平台在**原生协议翻译（`12719 <-> 97230`）、LocalDS `(IPv4, Port)` 通道区分、`CoreLobby` 4P 客机自动跟厅、`CoreGameSession` 与 DS `0x6A84A20` 32 槽动态成员映射**上，经 IDA 核实**底层完全具备承载 4 人合作战役的物理能力**；审计识别的 **2 项 P0（`4P-P0-1..2`）与 5 项代码级 P1（`4P-P1-1..4, 6`）均已于 `c695d0e` 全部落地并通过 7 项 `FourPlayerHardeningTests` 离线回归**，现已就绪待 2P–4P 实机联调。

---

## 2. 经 IDA 核实的 4P 原生引擎核心事实 (`[IDB_VERIFIED]`)

| 领域 | 模块与 RVA | 核实结论 |
| :--- | :--- | :--- |
| **同 NAT 多端 UDP 通道隔离** | `halo5server.exe+0x24CA060`、`0x2503190` | 通道匹配比对完整 18B（16B IP + `+16` 2B Port），64 槽防重放比对完整 24B `TransportAddr24`；同公网 NAT 下不同源端口的 2–4P 不冲突。仅需实机确认 `frpc` 单 UDP proxy 是否把多客机复用到同一本机源端口。 |
| **客机自动跟随进入 `theater_lobby`** | `halo5forge.exe+0x25CE350 -> 0x25B4FF0 -> 0x25C2B80 -> 0x27D54D0 -> 0x27D3770 -> 0x1DDD710(3) -> 0x1DDDD50(7)` | Host 广播 `CurrentActivity=3` + `IsThunderheadCampaignAllowed=true` + `SessionGameStartStatus=2` 后，2P–4P 客机自动发射 `eventIndex=7`（`goto_campaign_coop`），经 `CampaignCompletionObserver` 重映射为 `6` 自动切入 `theater_lobby`。 |
| **4 端 `Action 34` 与 DS `0x6A84A20` 分配** | Forge `0x25EFF30 → 0x27E4380`；DS `0x2818F50 → vt+0x160 (0x221A140) → 0x21393E0`；消费 `0x24CF780 → 0x213E550 → 0x21A42D0` | 客户端消费 `Action 34` 无队长特殊分支，4 端一致走 LAN 端点。DS 经宿主资格谓词及名单检查后排队，消费时按 Peer、InputIndex 与 PlayerIdentifier 检查冲突并分配记录，Sequence 随新建记录递增。参见 [LocalDS 准入与成员表](../engine/05-localds-engine-wire.md)。 |
| **4P 选人等待门时长** | `halo5server.exe+0x12BCF40`、`0x12BD5D0` | DS 原生支持 4P 抢位与主角必选；但 `0x12BCF40` 等待门仅 **500 ms**，故 2P–4P 严禁开启 `ASARNEXUS_DS_CHARSEL_ALLOW_SOLO=1`，否则早加载玩家 `> 500 ms` 即瞬态触发 `m_numActivePlayers==1` 绕过主角约束。 |
| **检查点写入对象与唯一触发链** | `halo5server.exe+0x12D4630 -> 0x12D58A0/0x12D54B0`、`0xBCC900 -> 0xBCC5A0 -> 0xE29F60 -> 0xF7E660 -> 0xF7EA00`；槽表 `0x4D06570` | `[IDB_VERIFIED]` `ServerPutTitleStorageFile (0xF7E660)` 全镜像仅 `0xE29F60`（唯一上游 `0xE2DAF0`）两处调用，仅由局内检查点（`game_save`）或 BSP/区域切换置 `0x583E419` bit `0x400` 触发。请求 `+8` 目标 XUID 非零时单写该 XUID；自动检查点恒传 `0`，经 `0x214B100 -> 0x213D970` 读取 `s_network_session_membership (session+96)`（`+7240` 人数、`+7244` 32 位活跃掩码、`+7248 + 408*i + 56` XUID），对当刻掩码内每个非零 XUID 复用同一正文缓冲、长度、槽路径（`{0,5}->Auto/Campaign.gs`、`{1,6}->Auto/Challenge.gs`、`{2..4,7..9}->Save/Campaign/Slot0..2.gs`）与显示元数据逐一提交。 |
| **合作模式无“保存并退出”** | `halo5server.exe+0x1129C01`；`halo5forge.exe+0x915AD3, 0x1DB48F0, 0x1F55700, 0xA6B180`；`game_Release.exe+0x1BA9A0E, 0x10D08A0, 0x1B01C00, 0x1254260, 0x1B8C910` | `[IDB_VERIFIED]` 三端 `HS game_save_and_quit` 均显式注册空指针（`xor r9d, r9d`）；暂停菜单构造器（Forge `0x1DB48F0/0x1DB42C0`、X1 `0x10D08A0/0x1B01C00`）仅在 `!is_coop`（Forge `0x1361160()==0`、X1 `0x84B95C()==0`）发射 `save_and_quit`，多人合作隐藏该项并改发 `leave_game`；`EndGameViaPauseMenu`（Forge `0x1F55700`、X1 `0x1254260`）在合作态直调 `LeaveGame(1)`（Forge `0x2148A90`、X1 `0x22C0FA0`）零存盘；客户端 `TitleStorageManager_SaveBuffer` 仅由主循环（`0x5E5530`）与调试/手动 `SaveGame` 网络消息 `0x30`（`0x1F55A40 -> 0xA6EAC0 -> 0x2519AD0`，槽 `7..9`）可达。 |
| **成员离场清理与停服异步上传边界** | `halo5server.exe+0x21A6D30, 0x21A6790, 0x21A4BE0`；`0xBD18A0 -> 0xBD1630 -> 0xBCA2E0 -> 0xBCA6B0` | `[IDB_VERIFIED]` `remove_player`/`remove_peer`/增量成员更新在同一调用栈同步清除 `+7244` 掩码位并 `memset` 零化 `0x198` B 成员槽（含 `+56` XUID）；`WM_CLOSE` 经 `PostQuitMessage` 置 `0x583E418 |= 0x10` 使主循环立即退出，`0xBCB500/0xBCEC60` 不等待 `ServiceLink`/`pplx` 在途 `0xF7EA00` 分块 PUT。 |
| **4P 续玩读档归属规则** | `halo5server.exe+0xE2C9D0 -> 0x208D760 -> 0x22195E0` | 读档仅读取 `*(gsg + 5304)`（`MatchSettings.userWhoHitStart` 队长 XUID）的单份 `Auto/Campaign.gs`；**3P/4P 客机本地无存档不阻断随队长续玩**。 |
| **LocalDS `-server -lan` 踢人门禁** | `halo5server.exe+0xBD0560`、`0x221A470` | `-lan` 置位 `byte_145844E49 == 1`，导致心跳名单缩容时打印 `"NOT BOOTING ... splitscreen/lan player"` 跳过原生 `boot_peer`。 |

---

### 双人检查点的存储与交付证据（2026-12-02 复核）

- [LIVE_VERIFIED] 双人实机留档 `ds-1-83f0d83ebddc4b45aa2/dsprobe.log` 第 121 行回读两名成员。第 599–604 行有两个不同 XUID 各自写入 Server SCID 的 `Auto/Campaign.gs`，每份 5,438,291 字节，末块均为 `final=1 rpcOk=1 status=200`，各自的修订为 20、29。日志可按[原实机报告](../evidence/campaign-mission-advance.md)定位。
- [CODE_VERIFIED] Host 按 `(Xuid, Scid, SlotPath)` 合并局中通知，回厅时向在线匹配席位发送，重绑后可按 XUID 重列已提交清单；客户端拉取正文并核验 SHA-256 后提交至合作槽，重开 Forge 走 `INV-DL-5`。同时已定位 4 处托管层缺口（见 [MatchRunner](../../../src/AsarNexus.Probe.Core/Host/MatchRunner.cs)、[DsPipeBridge](../../../src/AsarNexus.Probe.Core/Host/DsPipeBridge.cs)、[RoomAuthorityActor.Tms](../../../src/AsarNexus.Probe.Core/Host/RoomAuthorityActor.Tms.cs)、[CoopClientCoordinator.Assembly](../../../src/AsarNexus.Probe.Core/Agent/CoopClientCoordinator.Assembly.cs) 与 [TmsClientSync](../../../src/AsarNexus.Probe.Core/Agent/TmsClientSync.cs)）：① `StopSessionCoreAsync` 发 `WM_CLOSE` 前未有界排空 `DsPipeBridge` 在途 DTMS `OpPutChunk` 事务；② `SendCommittedManifestToSeat` 忽略 `TlsServer.TrySendPayload` 失败返回值且 `HandleRebindSeat` 以 `ForgeProcessBound` 门控重列，退局 wait 仅预刷队长；③ `NotifyForgeDetached` / `DrainPendingTmsManifestsOnActor` 在退出 Forge 回到 `StagedWaiting` 时阻塞拉取落盘；④ 客户端写 `{forge.LocalState}\AsarNexus\tms` 而 Host 读 `%LOCALAPPDATA%\AsarNexus\tms`，导致原队员首建房触发 `CAMPAIGN_RESUME_SLOT_NOT_VERIFIED` 且跨房重列易被旧档反向覆盖。
- [UNVERIFIED] 上述 4 处缺口修正后的双人/多人全员磁盘落盘回执、退局关 Forge 后补领，以及原房主离线后原队员独立开房从同一检查点恢复可操作游戏，尚未联机实测。

## 3. 4P 加固项落位与跟踪账本（P0 / P1 / P2）

| 编号 | 级别 | 问题摘要 | 当前状态（`c695d0e` 已落地） |
| :---: | :---: | :--- | :--- |
| **4P-P0-1** | **P0** | 4P 检查点触发 3 路并发 32 KiB TMS 拉取填满 `TlsPeerServer` 64 帧 `outbound`，引发心跳/状态推流 `TryEnqueue -> Abort()` 强杀局内客机连接；叠加全局单串行 `tmsWorkTask` 队头超时 | **已落地 (`c695d0e`)**：`TlsPeerServer` 控制/批量物理双队列 + `SeatTmsScheduler.cs` 按席位并发调度 + 局中检查点合并延迟至回厅同步（`FourPlayerHardeningTests` 覆盖） |
| **4P-P0-2** | **P0** | 局中断线重连客户端未持久化 `RebindSecret`/零调用 `RebindSeatAsync`，Host `HandleRebindSeat` 不补发 `PrepareHandoffPayload`，且 `ApplyMemberRemovalSideEffects` 遗漏 `HandingOff` 相位 | **已落地 (`c695d0e`)**：客户端持久化 `RebindSecret` 并自动 `RebindSeatAsync`；Host `HandleRebindSeat` 重发 `PrepareHandoff`；`RoomAuthorityActor.MatchLifecycle.cs` 补齐 `HandingOff`/`PreparingMatch` 掉队缩容并严拒非 `StartupRoster` 迟到者（`FourPlayerHardeningTests` 覆盖） |
| **4P-P1-1** | **P1** | `DsProcessHost.BuildProbeEnvironment` 对 2P–4P 无条件开启 `ASARNEXUS_DS_CHARSEL_ALLOW_SOLO=1`（受 500ms 门触发抢跑） | **已落地 (`c695d0e`)**：`DsProcessHost.cs` 严格门控为仅当 `StartupRoster.Count == 1` 时注入 `ASARNEXUS_DS_CHARSEL_ALLOW_SOLO=1` |
| **4P-P1-2** | **P1** | 客机 `menuPhase < 4` 时提前收到 `CurrentActivity=3`，原生 `CampaignEntryRoute.h:82` 返回 `PassThrough` 丢弃 `eventIndex=7` | **已落地 (`c695d0e`，C# 侧门控)**：`native/forge_probe/campaign/CampaignEntryRoute.h:82` 仍保持 `menuPhase < 4` 透传，修复落在 **`CoopClientCoordinator.NativeLoop.cs:128-163,313-323`**（客机暂缓切队与 `CurrentActivity=Campaign` 投递直至观测到 `menuPhase >= 4`） |
| **4P-P1-3** | **P1** | `AssemblingInForge` 阶段成员断线/离房/踢人/看门狗后未复查 `AreAllOnlineSeatsInCoreLobby()` 导致卡相位 | **已落地 (`c695d0e`)**：`RoomAuthorityActor` 抽取统一 `TryAdvanceAssemblingToLobby` 在成员变更与看门狗路径自动推进 |
| **4P-P1-4** | **P1** | `PreparingMatch` 期间成员进 `DisconnectedGrace` / `RebindSeat` 造成 DS roster 残留或全房 `HANDOFF_ACK_TIMEOUT` | **已落地 (`c695d0e`)**：`RoomAuthorityActor.MatchLifecycle.cs` 补齐 `PreparingMatch` 缩容/回滚与重连补发 `PrepareHandoff` |
| **4P-P1-5** | **P1** | LocalDS `-server -lan` 下 `0x221A470` 跳过心跳缩容强踢（仅靠客机断连） | 已登记原生已知约束；按需评估 `0x213BB10` 权威强踢 |
| **4P-P1-6** | **P1** | 4P 局中有人离场后 `CampaignLocalReport.cpp` 未过滤空槽导致全队 PGCR 战报拒收 | **已落地 (`c695d0e`)**：`native/forge_probe/campaign/CampaignLocalReport.cpp:135-147` 已补齐空槽/离场玩家过滤 |
| **4P-P2-1/2** | **P2** | `frpc` 单 UDP proxy 多客机本机源端口映射、4 真人并发 Revive/HUD/载具/团灭、4 不同性别斯巴达语音、`player+0xE0` 远端 XUID、3P/4P 无存档续玩 UI | `[UNPROVEN_NEEDS_LIVE]`（留待 2P–4P 实机证伪） |
