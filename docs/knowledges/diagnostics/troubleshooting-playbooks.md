# 原生证据驱动排障手册（`troubleshooting-playbooks.md`）

> 用途：把每类典型故障固定为**“现象 → 4 路必采证据 → KB 真相锚点 → 可证伪检查 → 允许修复边界”**。新增排障结论后必须沉淀到此页，严禁重复踩坑。

---

## PB-1｜Forge 合作大厅进不去 / 回退单人战役 / 大厅按钮点击无反应

- [CODE_VERIFIED] 冷启动停在 `CheckingConnectedStorage` 时，核对战役桥安装前的 `op 27` 是否已有 `wrapperUser` 样本。空对象先查采样入口。有样本时逐项核对原生登录、存储映射和错误字段。若 Host 仍为 `LEADER_FORGE_NOT_BOUND`，本次启动尚未进入专服阶段。[冷启采样](../engine/01-identity-profile-startup.md#23-winrt-gamesaveprovider-与冷启-op-27-最小不可删契约)

- **4 路必采证据**：
  1. 通道 A（`%LOCALAPPDATA%\AsarNexus\diagnostics\nexusprobe-{agent,host}.jsonl`）：核对 `COOP_NATIVE_LOBBY_NOT_CONNECTED` / `LocalServiceReady` / `LeaderLobbyReady` 与 `host.mailbox` 流水；
  2. 通道 B（`op 12` + `Action 26`）：确认 `mainMenu`、`menuPhase (==4)`、`reportPhase (==3)`、`ProviderKind == CoreLobby(1)`（未掉入 `OfflineLobby(2)`）、`LobbyGuid == SharedPartyGuid`、`Connected == true`；
  3. 通道 C（`Action 28` 邮箱流水）：核对是否收到 `JoinLobbyRequest` → `InitializeLobby` → `LobbyMenuActivityFocus(3)` → `UpdateCampaignUi` → `StartCampaign`，及每条记录是否 `Rejected` 或误落 `Benign`；
  4. 通道 B（`game-*.jsonl` / `render-*.jsonl`）：查 `campaign.local-entry-route*`、`campaign.coop-return-deferred`、`0x27CFD50 (WaitOnLeavePartyTimerExpiry)`、`0x207FC10 (BlockingOverlayTimedOut)`。
- **已证实根因与根治（Repairs-01 Run 1/2 实机复盘，`[LIVE_VERIFIED]` + `[IDB_VERIFIED]`）**：
  - **A. 无房 `LocalStandby` 点合作菜单无反应**：`LocalLobbyState` 原下发 `IsThunderheadCampaignAllowed = false` 被 `0x213EFA0 case 3` 以 `"thunderheadAtCapacity"` 硬拒；已改为 `true`（DS 发射仍被 `LOCAL_ROOM_REQUIRED` 拒止），且在进入 `OfflineLobby` 或 `LeaveLobby` 轮换时撤销旧 `LocalStandby` 授权以支持新 `Party_Local` 重绑。
  - **B. 有房切队 `SharedPartyGuid` 卡死在 `BlockingOverlayTimedOut`**：`SwitchNativePartyAsync` 在 `Connected == false` 即返回，随后 `StartPartySwitchOnActor` 在 `nativeLoopWorker` 暂停期仅作单次 `Action 26` 检查便抛 `COOP_NATIVE_LOBBY_NOT_CONNECTED` 回退 `StagedWaiting`，留下 Forge 滞留无服务的 `SharedPartyGuid`；已在 `StartPartySwitchOnActor` 补齐 15s 有界切队收敛循环（边抽 `Action 28` 交 Host、边立刻上载含 `Players + ArenaHoppers + IsThunderheadCampaignAllowed=true` 的新 `Action 27` 直到 `Connected == true`），失败时主动切回新本地 Party 绝不滞留。
  - **C. 单人离局回主菜单卡加载界面（`L10001..L10002`）**：`OfflineLobbySession` 离局早发 `0x1DDDD50(7)` 时 `receiver == 0`，旧 `ResolveCampaignCoopDispatch` 在 `postGameCoopReturnActive == false` 也返 `DeferCoopReturn` 吞掉转场致主菜单永不挂载；已改为仅 `postGameCoopReturnActive == true` 时延迟，`false` 且 `soloCarrierReady == false` 原样 `PassThrough`。
  - **D. 关闭 Forge 后 7m13s 无窗幽灵进程阻断再次启动**：`CollectorWorker.cpp` 全程持有 `IPackageDebugSettings::EnableDebugging` 且 `RemoteModuleLoader.cpp` 恢复挂起后未释放，导致 UWP PLM 拒止关闭后回收；已删除 `CollectorWorker` 长驻 `EnableDebugging`，改为 `RemoteModuleLoader` 瞬态 RAII 释放并在 `ActivateForge` 激活前幂等 `DisableDebugging`。
- **KB 锚点**：[`03-corelobby-fireteam.md`](../engine/03-corelobby-fireteam.md)、[`02-four-player-architecture.md`](../gameplay/02-four-player-architecture.md)（`4P-P1-2` 客机 `menuPhase < 4` 门控已落地 `CoopClientCoordinator.NativeLoop.cs`）。
- **允许修复边界**：仅通过 `Action 27` 快照与 `LobbyProjector` 原生命令应答驱动状态，严禁直写 Forge 内存字段；修复任何漏处理命令后必须补 `LobbyProjectorSuite` / `CoopClientCoordinatorSuite` 单测。
- [CODE_VERIFIED] 合作大厅能入队但切关时，按同一 Party 对齐 `UpdateCampaignUi`、返回的 Action 27 大厅快照和 `StartCampaign`。手选新关携带已验证的旧槽且无本地档覆盖时，大厅应接受新关并清槽。带着该旧槽正式开局仍应拒绝。若回传快照已清槽而开局仍带旧槽，先核对 Forge 入站投影和开局正文。

---

## PB-2｜斯巴达选人界面 30s 全黑屏 / 闪烁 / 键盘方向键与回车确认无效

- **4 路必采证据**：
  1. 通道 D（`dsprobe.log`）：核对 `ds-selection-observe` 是否出现 `mgrValid=1 mgrState=3 active=1 slots=[1:0,-,-,-] soloOverride=1`（2P–4P 必须为 `soloOverride=0`！）；
  2. 通道 B（`op 12` + `op 41`）：核对 `selectionAssets=true`、`op 41` 的 `configured=true, coopSelectionUi=true, fault=0`；
  3. 通道 B（`game-*.jsonl`）：核对 `campaign.character-selection` → `campaign.character-selection-screen (hostTagId=1570904422 /* 0x5DA21966 ausar_visor_menus */, nodeHash=2496306977, loadPhase=2, luaStatus=2, contentReady=true)` → `campaign.character-selection-draw` → `campaign.character-selection-input (action, button, accepted)` → `campaign.character-selection-submit`；
  4. 区分三类已证实根因（均已落地）：
     - **A. 30s 全黑屏与截断闪烁（`4a20d3a` + `d4e3d63`）**：PC Forge `0x15CF050` 颠倒 X1 `0x718E80` 次序，把 `cinematic_render_fade (0x07290D0)` 放到了 `0x15CF255`（WPF `(4..5, 1)` 之后）盖黑 RT `5`。核验 `0x15CF20B` 先画 fade + `0x152A3D0` 恢复全屏视口、`0x15CF255` 战役态跳过、`drawSelection` 64 位 `uintptr_t renderContext` 签名、`0x132561B` 1P 隐藏抑制与单宿主 `0x5DA21966`；
     - **B. 键盘回车被吞与左右方向键失配**：`character_select.wpf_screen` 无鼠标点击处理器；`KeyboardUiTranslator (0x1C87EB0)` 在 `0x1C8847A -> 0x1DDBD50` 早退拦截键盘事件，且 `c_ui_input_manager::push_event (0x1C904E0)` 在 **`0x1C90648 -> 0x06E5D80`** 于联网无手柄时丢弃 `buttonId 0..3/8..11`（直接吞掉 `Enter=0` / `Esc=1`）；同时 `InitialFocus` 仅响应纵向 `UP/DOWN`。核验 `selectionKeyboardUiGate` 与 `selectionNetworkedButtonBlockGate` 在选人期均返 `0/false`，且 `inputSelection (0x36A4710)` 栈拷贝 `RemapSelectionHorizontalInput` 已将左 `(2, 18)` / 右 `(4, 19)` 映射为上 `(1, 20)` / 下 `(3, 21)`；
     - **C. 1P 光标被 Lua 锁死在主角位**：零售版 `character_select.luac` `OnUpdateCharacterItemState` 对 `numActivePlayers == 1` 置 `onePlayerNeedsToChoose = true` 锁死 `InitialFocusEnabled = false`。核验 `loadSelectionLuaBuffer (0x16EB669 -> 0x07D7180)` 已在临时拷贝上应用 `PatchCharacterSelectSinglePlayerFreeChoice`（`luaStatus == 2` 且无 `campaign.character-selection-lua-error`）。
- **KB 锚点**：[`06-selection-ui-dual-storage.md`](../engine/06-selection-ui-dual-storage.md) §1 & `FT-ST-01/02`、[`01-coop-gameplay-contracts.md`](../gameplay/01-coop-gameplay-contracts.md) §1。
- **允许修复边界**：遵守 `FT-ST-01`（严禁改写 DS 权威 `mgr+0x34/+0x55`、严禁把 `0x15CF20B/0x15CF255` 放开至非战役态、严禁破坏 2–4 人主角补位锁定）；验收必须以肉眼画面可见不闪烁 + 键盘方向键/回车与手柄选出非 0 号位为准。

---

## PB-3｜进局黑屏/连不上 DS / 局内突然掉线退回 `LocalStandby`

- **4 路必采证据**：
  1. 通道 A：`ControlError.Code`（区分 `COOP_BRIDGE_ARM_REJECTED`、`HANDOFF_ACK_TIMEOUT`、`PEER_DISCONNECTED`、`DS_TRANSITION_TIMEOUT`）；
  2. 通道 B：`Action 34` 租约、`Action 2` 主线程完成事件（`enabled==1, error==0`）、`Action 37`（`udpJoinStarted==1`）；
  3. 通道 D（`dsprobe.log` + `0x6A84A20`）：核对 `DPA1 v4 flags=0x1F`、`protocol control enabled=1`、`load campaign variant applied-sync`、`lifecycle 13->16->14` 与 `0x6A84A20 players>=1`；
  4. **高危已知根因（已修复/持续防回归）**：若发生在检查点期间且客机 `PEER_DISCONNECTED` 退回 `LocalStandby`，必查 `TlsPeerServer` 控制通道与批量通道是否分离（参见 [`02-four-player-architecture.md`](../gameplay/02-four-player-architecture.md) `4P-P0-1`）；若 LocalDS 约 105s 异常崩溃，核验 `dsprobe.log` 中 `sim-script guard installed`（`DsSimScriptGuard`）。
- [CODE_VERIFIED] 对局约 60 秒后若 `/gamehostheartbeat` 拒答，先区分 Pipe 2 零字节空闲、已收到部分帧和真实断管。分析 DPA1 拒绝时按请求版本读满 64 B 或 96 B。缩容看房间顺序与 DPA1 修订，确认宽限席位仍在名单，永久移除席位未被迟到响应恢复。
- [CODE_VERIFIED] U-3 客机存档上传期间出现 `PEER_DISCONNECTED` 时，核对断连原因为 `PEER_CONTROL_QUEUE_FULL`、`PEER_WRITE_TIMEOUT` 还是对端断开。控制帧在当前 TLS 帧送完后优先发送，控制队列满时 Pong 会触发断连并结算未完成请求。
- [CODE_VERIFIED] 在 Host JSONL 搜索 `[HostPeer]`，取同席位的 `phase`、`conn`、`reason` 与 `graceSec`。在 Agent JSONL 按时间对齐 `[CoopReconnect]` 的 `Started` 和 `Rebound` 或 `Failed`，检查 `initialReason`、尝试次数与耗时。`REMOTE_CLOSED` 表示正常读到流结束，`SocketError:*` 保留 Winsock 原因。`[CoopUdp]` 的 `UDP_SERVER_RECEIPT_MISSING` 表示这次上报缺少新鲜的已验签回执，复核下一轮是否重报成功。
- [CODE_VERIFIED] 若 UDP 先失效，查 `[UdpRelay] SocketBuffers` 启动日志，对照两端实际接收和发送缓冲值及设置或读取失败的 Winsock 错误。查首条及每 256 次 `DroppedSourceMismatch`，按方向核对环回范围或配置的远端 IPv4 地址。远端同 IP 的不同源端口是允许的。仅有 `ReceiveErrors=1` 的瞬态接收日志时，Relay 继续收包。出现 `Pump ... exited unexpectedly` 时核对方向、端点及 `SocketError:*`，并按同一时间窗核对 Action 28 邮箱流水、Forge `op 12`、DSR1 和 `0x6A84A20` 双读。历史偶发断联仍需同刻四路证据。
- **KB 锚点**：[`04-gamesession-lan-handoff.md`](../engine/04-gamesession-lan-handoff.md) `FT-GS-01..08`、[`05-localds-engine-wire.md`](../engine/05-localds-engine-wire.md) `FT-DS-01..09`。

---

## PB-4｜DS 检查点已落盘（`> 4 MiB`），但回厅不亮 Resume / 日期错乱 / 读档后 LocalDS 卡 `(14,2)` 超时退服 / `0x12D2E20` 拒载

- **4 路必采证据**：
  1. 通道 D（`dsprobe.log` + `DSR1`）：确认 `DTMS PUT` 分块最终返 `200` 且 `TmsStore` 已写入目标槽 `5..9` 数据文件 + `.display.txt`（含 `"cm"`, `"cl"`, `"di"`, `"sv":19`, `"zi":""`）；点 Resume 后查 `load campaign variant applied-sync ... resuming=1 slot=<5..9>`、`DTMS GET` 返 `200` 及 `DSR1` 是否从 `(Lifecycle=14, WorldState=2)` 推进至 `(14, 4)`；
  2. 通道 A（`TmsClientSync` / `RoomAuthorityActor.Tms` / `LobbyProjector` 日志）：确认队长在 `clearGame: true` 前全部变更槽 `5..9`（`PendingExpectedShaBySlot` / `latestCommittedLeaderSlots`）已拉满且 SHA-256 通过，且冷房绑定已预种 `verifiedResumesBySlot`（含 `LevelOffset cl`）；
  3. 通道 B（`op 49 Action 6` `TmsClientEventReply`）：核对 `mode == 2 (LocalOnly)`、`iatInstalledMask == 0xF`、`metadataCalls`、`recheckCalls`（主线程 `0x1C58920`）与 `remountCalls`（35ms 迟到 `0x1DDDD50(6)`）；
  4. **已证实根因与修复**：
     - **A. 回厅不亮 Resume**：全量走 `LocalOnly (2)` + 退局多槽预拉 + 主线程 `0x1C58920(profile, 1)` + 迟到 35ms `0x1DDDD50(6)` 重挂载（零 WPF 按钮 Hook）；
     - **B. 存档日期错乱（显示 1601/1970，`3a212b0`）**：`ForgeSaveGameMetadataAbi`（`128 B`）`+0x28 timestampFileTime` 要求 Windows **`FILETIME`**（100ns ticks since 1601-01-01 UTC），`TmsLocalStore.cpp:258-271` 改由 `GetFileAttributesExW`（+ `UnixSecondsToFileTime` 兜底）填充；
     - **C. 非槽 5 存档无法续玩（`3a212b0`）**：`LobbyProjector` 与 `RoomAuthorityActor.Tms` 已升级为全合作槽 **`5..9`** 追踪与退局多槽同步；
     - **D. 点 Resume 拒载（`0x12D2E20` 选项不匹配）**：[CODE_VERIFIED] 核对所选修订、首快照的完整变体、实际 CMS 加载结果及 `LevelOffset (cl)`。
     - **E. 点 Resume 后 LocalDS 卡死 `(14, 2)` 30s 超时退服**：`ServiceLink + 0x9E8D0 (CreateErrorResponse)` 不置位 `holder + 0x40 (_m_data_available)`，导致 `0xF7C990 -> vt[+0x20] (+0x6AB00 -> +0x7D440 content_ready)` 永久挂起、`0xE2C6E0 (SaveDownloadComplete)` 不触发、`0x208E060()` 卡在 `5 != -1` 使 `0x2153E80` 将 `worldState` 冻结在 `2` 直至 `DefaultTransitionLoadingTimeout (30s)` 强停。已由 共用 `answerInboundBodyTask` 调用 `ServiceLink + 0x2AF80(holder + 0x40, length)` 精确根治。
     - **F. 合作槽提交中途文件共享锁冲突（`TMS_SLOT_RECOVERY_PENDING`）**：`TmsStore` 按槽生成 `.staging/slot-recovery-<xuid>-<scid>-<slot>.json` 与 `.bak` 备份，任一步失败即逆序回滚；若回滚自身仍被外部锁阻断，保留备份并拒止混合脏读，待外部句柄释放后下次读写自动幂等恢复。
     - **G. [CODE_VERIFIED] 上传中断或刷新未受理**。按槽核对 Action 6 观察的 `saveCalls`、主机提交修订和确认掩码。相同 SHA 已上传时只补发确认。相同清单已落盘时只重试 Action 4，比较 `recheckCalls` 与场景观测确认主线程消费。
     - **H. [CODE_VERIFIED] DTMS 返回 500**。区分 GET 200 空载荷或原生构造失败，以及托管文件共享/权限拒绝。检查失败请求未发出提交通知，恢复存储访问后重新请求。
     - **I. [CODE_VERIFIED] DTMS 返回 503（U-3）**。区分连接失败与已连接后请求写入、回复头或正文停滞。单次交换共用 15 秒预算，超时取消并排空挂起 I/O。停服重试时按 PID 和 Creation 核对退出，再查运行租约、专服管道和端口的释放。
- **续玩在存档 GET 前循环 `13 → 17 → 12`** `[LIVE_VERIFIED]`。按 GSG/GameId 对齐首拍 `/gamehostheartbeat`、`platform-startup-rebind` 和 `platform-settings-readback`。同关同槽对照表明，首拍先被拒的会话反复回收。绑定先到的一轮取得心跳正文，随后完成原生名单和设置回读并读档。再点开始得到的 `launch-blocked` 应先回溯同房前一条 `Applied`。
- **复核首拍修复** `[CODE_VERIFIED]`。修订 1 已加载且新会话先发心跳时，检查同一 `GSG/GameId` 的 `platform-startup-rebind ... source=heartbeat`、`action=body` 和后续设置回读。继续查 `tms-get status=200`、Forge 收到交接和实机进入关卡。原生夹具通过实际 DPC1 管道扣住新会话绑定，覆盖迟到确认及协议受理后的身份拒绝。
- [CODE_VERIFIED] 新局在 `dsprobe.log` 核对 `start campaign seeded` 的选项及槽，首次 DPC1 必须与启动时的战役正文一致。选槽续玩核对 `load campaign variant checkpoint slot=… loaded=1`、DTMS GET 修订，以及运行目录 `mutable/__cms__/campaign/asarnexus_resume.bin` 的散列。`DS_RESUME_REVISION_UNAVAILABLE` 表示选中的精确修订无法取得，`DS_RESUME_VARIANT_INVALID` 表示该档的变体容器校验失败。两者均在启动专服前返回。
- **GET 200 后 `HostInGame` 马上撤场**。[LIVE_VERIFIED] 同档两次实机均已消费首拍、名单与设置，并从 `(14,4)` 在不足一秒内撤场。[IDB_VERIFIED] 回溯写档局实际发布的变体，与续玩局的 `load campaign variant applied-sync`、档内 `GameVariantContainer` 逐项比较。修订 86 的难度与骷髅相同，原生必比的基础选项不同。按同一会话核对 `0xE30210` 返回值、首次排队 `17` 的调用者及 DSU1 Field 14；`0x212BAB0` 可因读档失败直接排队 `17`。稍后的 Forge 退局命令与回厅重试另行计时。
- **KB 锚点**：[`06-selection-ui-dual-storage.md`](../engine/06-selection-ui-dual-storage.md) §3 & `FT-ST-03..06`、[`01-coop-gameplay-contracts.md`](../gameplay/01-coop-gameplay-contracts.md) §3。

---

[CODE_VERIFIED] 同房重开后续玩按钮为空时，按时间对齐两个进程的 PID、创建时间和 op 49 回执。核对宿主清单的 XUID、槽号、修订和 SHA，再核对本地正文与显示元数据。新进程应先收到 Action 3 重扫，入厅后命中相同正文仍应收到 Action 4。记录该次 Action 4 的 remount 位、当时的菜单以及之后按钮的实际状态。磁盘 SHA 相同只能证明正文一致。[合作存档契约](../gameplay/01-coop-gameplay-contracts.md)

- [CODE_VERIFIED] TLS 中断后，按槽比对宿主清单修订、客户端已提交 SHA、对当前传输的 Action 4 结果及重连后的重新派发。旧连接的完成只证明旧批次处理进度。重连的进程退出按 PID 与创建时间对账后再看席位状态。

## PB-5｜退局误切往下一关（DS `0x2526460` 零玩家 `14->15`）、PGCR 异常或第 2 局切队拒止

- **4 路必采证据**：
  1. 通道 D（`dsprobe.log` + `DSR1`）：核对退出前是否出现 `report campaign won latched` 及 `DSR1.flags & 0x0800 (kDsReportFlagCampaignWon)`（`TlsGetValue(*(0x6618120))+0x56758 == 1`，唯一写者 `DS 0x12D4490 game_won`）；
  2. 通道 A（`MatchRunner` / `LobbyProjector` 日志）：核对早退是否经 `LeaveGameRequest (Action 28)` / `LeaveGameWithFireteam` 即刻触发 `PLAYER_LEFT_MATCH` 停服，或因 `CampaignWon == false` 走 `MATCH_ENDED_UNCOMPLETED`；
  3. 通道 B（`op 12` + `game-*.jsonl`）：先确认战役变体，再跟踪 `postgameUi (0x6415D98)`、`coopMatchReturnLatched`、`campaign.score-attack-auto-advance`、`campaign.local-report*`、`node == theater_lobby (403847147)`。计分路径的窗口分派还受原生 UI 门槛约束。`campaign.score-attack-auto-advance` 的证据范围为策略覆盖次数。 `[IDB_VERIFIED]` `[CODE_VERIFIED]`
  4. 通道 C（`Action 28`）：核对 LeaveGameRequest 及最终清局相关 Bond 消费的 seq、结果与 RoomRevision。通道 B 另确认进入第 2 局前 `lan==0 && dedicatedGate==0 && routeInit==0 && activeLeaseId==0`。
- **任务推进诊断**。同一 `GSG/GameId` 下分别核对 `WaitingForMissionAdvance` 的本地就绪与计分谓词，以及 `WaitingForMatchId` 的新旧 ID。`state-result success=1` 是 DS 接收的运输回执。 `[IDB_VERIFIED]` [完赛专项审计 §2–3](../evidence/campaign-mission-advance.md)
- **普通战役的换关窗口**。[CODE_VERIFIED] 先核对 DSU1 的进程和会话身份、旧 MatchId 与 Field 11 nonce，再查新 revision 的 DPA1 消费位和两端 Action 34。DSR1 报告 `15 → 13 → 16 → (14,4)` 时核对新场景。`CampaignWon` 按 `(GSG, MatchId)` 归属。45 秒未进新关时，检查 `DS_MISSION_ADVANCE_TIMEOUT` 和物理停服确认。终局以 DSU1 MatchOver/ServerShutdown 或 DSR1 的 `17/12` 收尾。
- **连续过场后突然回厅**。[CODE_VERIFIED] 在 `nexusprobe-host.jsonl` 按房间与对局代次取首条 `host.match-termination`（`stage=requested`）。核对其 `reason`、原始消息和最后一条 DSR1 的采样序号、生命周期、world、暂停位、计数、会话身份及场景。DSU1 终止会标出 MatchOver 或 ServerShutdown。若为 `PLAYER_LEFT_MATCH`，用同窗口的 `host.mailbox.requestsMatchCancel` 和 RoomRevision 判断对应 Leave 请求是否具备停服条件。随后检查 `stop-unconfirmed`、`completed` 的独立 `cleanupCode`，再比对 Agent 回厅、`op 12/41` 与原生日志。回厅时间含停服和赛后清理，不能用于倒推监控计时起点。
- **KB 锚点**：[`01-coop-gameplay-contracts.md`](../gameplay/01-coop-gameplay-contracts.md) §4–§5、[`06-selection-ui-dual-storage.md`](../engine/06-selection-ui-dual-storage.md) §2、[`02-four-player-architecture.md`](../gameplay/02-four-player-architecture.md) `4P-P1-6`。

---

## PB-6｜转换产物权限拒访、DS 运行库锁冲突或非交互桌面 Forge `WM_CLOSE` 超时

- [CODE_VERIFIED] PC Solo Step 05 冷启动会自动继续到 Forge 主菜单。若停留在标题页，核对 `op 12` 的 `titleScreen/titlePhase`、`op 13/14` 应答及 `op 15` 恢复，再看注册表、菜单图、report 和选择资源的就绪状态。
- [CODE_VERIFIED] 冷启动若报 `CAMPAIGN_BOOTSTRAP_MENU_TIMEOUT`，用 `op 12` 的 `menuPhase` 和 `menuObservationPending` 对齐资产取得、`off` 后换根及重挂提交。`menuPhase=4` 确认提交完成，随后查 `reportPhase` 和 display 回执，当前 `theater_lobby` 节点可与这些完成信号并存。

- [CODE_VERIFIED] PC 已发布资源重新转换须确认替换；`CACHE_REPLACE_REQUIRED` 表示缺少确认，`CACHE_IN_USE` 表示已有活跃使用记录。未发布任务可重试，只复用已校验的完整产物，不读取历史进度游标。旧资源清理仍在成功发布后执行。
- **转换取消与文件恢复（U-4）** [CODE_VERIFIED]。按 PID+Creation 核对本次自启 Forge、退出确认与释放结果。受借用的进程和共享 Probe 继续由原所有者管理。Worker 即使收到取消也保留 `SAVE_RECOVERY_REQUIRED`。合作存档若收到 `TMS_STALE_BASE_REVISION`，比对该槽最终提交修订和分块开始时的基础修订。

- **4 路必采证据**：
  1. **AppContainer ACL 拒访（`CACHE_GAME_ACCESS_DENIED`）**：检查 `campaign/`、`base/`、`runtime/inputs/` 子项是否缺失 Forge AppContainer SID（`S-1-15-2-...`）Read ACE。根因：旧版把 `.tmp` 暂存在 `archive/` 再跨目录 `File.Move` 导致不继承目标目录 ACE；**`3d26c7f` 已从根源修复**（`ContentStore` 与 `AudioPreparation` 改为目标父目录内暂存，实测 754 目录 + 773 文件 `missingSid=0`），且 `AppContainerSecurity` 启动期自动自愈缺失子项 ACE。
     - LocalDS UWP Overlay：同卷移动可能保留缺少 ACE 的子项；在现有租约内先授权再记录验收快照。若原生启动和退出通过而唯一失败为 `ACL_CHANGED:Payload`，优先检查准备时序；X1 权限不足仍只读报错。回归见 `DsLifecycleConvergenceSuite.TB3`。
  2. **`DS_RUNTIME_IN_USE` / `DS_STOP_TIMEOUT` vs `DS_RUNTIME_LOCK_CONFLICT`**：`DsManifestStore` 写入期持 `<manifestDir>\runtime.lock` 排他锁（`FileShare.None`）；`DsRuntimeLease` 专服运行期持共享读锁（`FileShare.Read`）。当自有 `halo5server.exe` 在 `WM_CLOSE` 与强停后仍未退出时，`DsProcessHost` 与 `MatchRunner` 报 `DS_STOP_TIMEOUT`、保持 `ActiveSession` 与 `runtime.lock` 占用且不提前发 `clearGame` 或重绑 `1343/udp`；待目标进程退出后由房间看门狗或 `StopHost` 重试完成单次释放。
  3. **非交互/沙箱桌面下 UWP Forge `WM_CLOSE` 返回 `windows=0`**：在无交互桌面的自动化测试会话中，`FindWindowExW` 可能无法枚举 UWP `ApplicationFrameWindow`（`windows=0`），触发 30s 超时后强停属已知 Windows 沙箱桌面窗口可见性现象（与缓存正确性无关；真实交互桌面正常响应关闭）。
  4. **[CODE_VERIFIED] WGS `SAVE_RECOVERY_REQUIRED`**。核对 `journal.json` 最后落盘阶段与安全备份 ID。共享锁解除后从同一记录重试 Recover。只有已发布终止阶段的事务可清理。

- **Forge 按键设置 [CODE_VERIFIED]**。先查 Worker `ControlsRead` / `ControlsApply` 的错误码及存档选择。`SAVE_CHANGED` 时重新读取实体配置并重新确认。`CONTROLS_NOT_FOUND` 时先在 Forge 内保存键位。按键事务由现有 `transaction.json` 恢复，核对索引、描述符及 payload。离线回读只证明保存，冷启动原生输入映射和实际战役输入为消费证据。[存储与原生按键契约](../engine/06-selection-ui-dual-storage.md#forge-键盘配置)
  5. **[CODE_VERIFIED] 启动器停止或连接未确认**。转换工人未确认退出返回 `SHUTDOWN_UNCONFIRMED`。同角色 NexusProbe 退出码为 3 且管道不可握手时返回 `DAEMON_ALREADY_RUNNING`，以错误中标明的角色定位原会话残留实例。
- **KB 锚点**：[`01-platform-architecture.md`](../platform/01-platform-architecture.md) §E。

---

## PB-7｜LocalDS 开局约 16–17 秒首拍 `/gamehostheartbeat`（`action=body`）`0xC0000005` 堆地址 `RIP` 闪退

- **4 路必采证据**：
  1. **通道 D（`dsprobe.log` + Windows Event Log ID `1000`/`1026`）**：确认 `dsprobe.log` 严格停在首条 `/gamehostheartbeat`（`action=body`）后的 `reply-handler heartbeat-b`（`0x2216700`，约 `+15.4s..+15.7s`），未出现 `heartbeat-parse`（`0x2216950`）或 `gamehostsessiondetails`；Event Log 记录 `Exception code: 0xc0000005`、`Faulting module name: unknown`、`Fault offset` 为非模块区进程堆指针（例如低位 `0x...80` / `0x...00` 的 DEP/NX 跳堆地址）。
  2. **通道 A/B（控制面与 `BootstrapLog.txt` / `game-*.jsonl` / `render-*.jsonl`）**：排除冷启早退——确认 `DSC1`、`DPC1`、`DPA1 v4 (flags=0x01)` 与前期状态已正常落位，崩溃前无早于 `heartbeat-b` 的控制面/渲染/端口绑定错误。
  3. **二进制 `.bss` 越界实证（`AsarNexus.DsProbe.dll` / `DsStreamBody.obj`）**：`ServiceLink + 0x164140`（`basic_rawptr_buffer<uint8_t>`）实际有 **47 槽（`0..46`，`0x178` B）**；`heartbeat-b` 与 `SessionDetails`/`ReadToEnd` 均调用 `slot 20 (+0xA0, +0x597E0)` → **`slot 40 (+0x140, +0x38A30 getn)`**。当代理虚表被截断为 `32` 槽（`ownedVtable[32]`，`0x100` B，位于 `AsarNexus.DsProbe.dll + 0xF2B40`）时，`+0x140`（`+0xF2C80`）越界落入 `.bss` 相邻 `globalOwnedBodyVault()::vault` 哈希桶向量尾指针 **`blocks_._Vec._Myend`**，直接 `call qword ptr [rax+140h]` 跳转至堆内存执行触发 `0xC0000005`。
  4. **可证伪检查** `[CODE_VERIFIED]`：新版 `DsProbe` 校验两张原生表，保留 47 槽 `rawptr_buffer`，仅挂接 4 槽 `_Ref_count` 的 `_Destroy`。检查 Lobby/TMS 的公共构造器是否对成功正文调用 `+0x2AF80(holder + 0x40, length)`。`StorageAndDs.cpp` 以 CFG 下的 slot 40 和 `_Destroy` 实调覆盖释放时序及同址重入；进图与续玩仍以实机证据为准。
- **KB 锚点**：[`05-localds-engine-wire.md`](../engine/05-localds-engine-wire.md) §3.1.1 & `FT-DS-09`、[`06-selection-ui-dual-storage.md`](../engine/06-selection-ui-dual-storage.md) §3.2 & `FT-ST-05`。

---

## PB-8｜完关退回主菜单、后台 Loom 切图卡顿 / Early-Z 空 PSO 崩溃与渲染门禁排查

- **4 路必采证据**：
  1. 通道 A 记录 Host/Agent 对局代次、终局原因和拆管时刻；
  2. 通道 B 对齐 `op 12` 的 `lifecycleState`、`inCampaignWorld`、`coopPgcr`、`screenReady` 与 `render-*.jsonl` 中的 `render.bank-lifecycle` / `render.pipeline-rejected` / `op 9` `renderLifecycle`；
  3. 通道 C 检查 Action 28 序号、应用结果与 RoomRevision；
  4. 通道 D 核对 `DSR1` 通关位、最后专服心跳、退出及位流对齐保活。
- **Repair-02 收口取证**。冷预提升在 Stage 8 同步重载，常规 Loom 到正式提交前仅有延期位。常规路径等待加速根表发布才核验；取消线程只为尚未兑现的周期补调一次 `reload(1)`。按 `R04-T1..T4` 核对后台放帧、兑现、冷加载、取消与无 pending 故障闭锁。`[CODE_VERIFIED]` 实际画面与性能按 C-1 判定。
  - **观察值的含义**：`publicationPending=0` 仅证明采样时软件 pending 值；未采到 swap/retire 或 post-leave 不证明原生事件未发生。`matched=false` 表示 blendshape descriptor substitution 未替换请求，不表示 material/bank 匹配失败。相同崩溃 RVA、空 PSO 和 `pipeline-rejected` 只能定位故障线索，仍须关联同一 bank→material→PSO→首次错误消费者。
  - **同步工作与性能归因** `[CODE_VERIFIED][LOG_VERIFIED]`。收口候选的材质检测用带区间校验的进程内读取，阶段内复用着色器库快照，日志按批落盘。历史 PID 39012 的 605 条 material 记录落在 1547 ms 的调用区间内。C-1 将 `post-enter/post-leave` 与计时器画面及首个可操控时标对齐，分别核对锁等待、原生重载、根验证和诊断开销。
  - **既有其它异常的证据限度**：历史记录分别定位 `0x15DE0C8`（PID5392）的 D3D12 描述符空块析构和 `0xA44653`（PID44208）的 Wwise `voice_variation` 列表损坏，并记录崩溃前 lifecycle 已静默、无空 PSO。这些事实支持分别调查直接消费者；仅凭时间距离或日志为零，不能绝对排除更早资源写入/生命周期错误。上游因果未闭部分保持 `[UNVERIFIED]`。
- **KB 锚点**：[`01-coop-gameplay-contracts.md`](../gameplay/01-coop-gameplay-contracts.md) §5.3、`FT-RD-01` / `FT-RD-02`。
- **收口候选观察 [CODE_VERIFIED]**：后台 Stage 8 可见 `post-queued`，此段 `publicationPending=0`。在 `0x2A0C1DC` 前记录 `post-enter/post-leave`，结合替换根采样、`0x6C0B500` 与首个材质消费者核对。故障码用于归因，根始终不一致时保留原生证据。
- **《未证实》2K 设备移除与流送减量排查（`FT-RD-03`）** `[IDB_VERIFIED]` `[LIVE_VERIFIED]`：区分原生 5.00 GiB 流送池和 DXGI 的 local/non-local 预算。 `0x15C47C0` 的年龄及紧急驱逐路径与 `0x1577E00` 持久 SRV 状态构成驻留风险。PID 12704 的 `pins=5, added=0` 是定义输入观测，缺少同资源的高档请求及 Evict/SRV 命令关联。UR-2 的异步上传、DRED 默认关闭及失败路径观测用 PID 2096 通过原崩点复核。 `0xAB11AB` 是设备移除后的次生失败点。[两端证据与预算复核](../engine/08-forge-texture-streaming.md#4-2k-驻留边界)
  - `[CODE_VERIFIED]` 核对候选的 `op 9` 时，原生 JSON 的已安装值为 `1`。保持默认环境时无需强制启用 DRED。排障需要启用时，在 Forge 设备创建前将进程环境变量设为精确值 `1`，用 `render.dred-enable` 核对启动期是否应用。资源创建失败可独立经 `AsarObserveGpuCall` 记录这次调用的 HRESULT。
  - `[CODE_VERIFIED]` `addedLast` 是该次预测成功追加且未出现在原生预测向量中的标签键数。RenderSimplification-01 从首个有效预测起完整追加。比较新旧候选时，同 PID 按序列对齐 pin 采样、首次 DRED 和资源创建失败，并关联实际位图与分配身份；上传次数、显存页与驱逐须各自取证。[流送与驻留边界](../engine/08-forge-texture-streaming.md)
- **过场盔甲反复清晰与模糊（`texDowngradeHits` 飙升）** `[IDB_VERIFIED]` `[LIVE_VERIFIED]` `[CODE_VERIFIED]`：同一进程按序号对齐 `render.material-pin-streaming` 和 `render.gpu-deferred-stats`。PID 24224 的旧候选在《未证实》结尾过场固定 `pins=11, addedLast=29`，早期采样的降档命中率为 63%–73%，全过场约 47%。桶 1 每轮重建，旧轮转会反复撤回定义键。候选复验记录画面、`addedLast` 及 `added` 增量，按相同时间窗比较 `texDowngradeHits`、`texDowngradeCalls` 和 `released` 增量。扣除原生已列键后，每个有效预测应覆盖全量已核验候选。若仍跳变，按实际位图身份和请求完成情况核对原生预算裁切。[桶 1 声明](../engine/08-forge-texture-streaming.md#2-composer定义钉住与实例钉住)
- **过场角色或近景贴图模糊（`pins > 0` 且 `added == 0`）** `[IDB_VERIFIED]` `[LIVE_VERIFIED]` `[CODE_VERIFIED]`：PID 2096 的 `0x5A3C720` 有 11 个定义键。Forge 缺少 X1 的定义资源登记，现役探针只消耗 `mat `。 `0xA48EF0` 读的是两端都独立拥有的实例树。隐藏跳过和距离分档两端均存在。检查 `frame+0x18`、目标位图的请求/完成和桶 1 用量，再按 zone/beam 与相机位置核对普通场景。全表低档比例与预算余量仅作背景。[原生差分](../engine/08-forge-texture-streaming.md) · [现场取证](../evidence/cutscene-material-blur-live-snapshot.md)

---

## PB-9｜Solo Normal 完赛约 2 秒后 `0xC033343D`（`"Failed to schedule task"`）闪退

- **4 路必采证据**：
  1. 崩溃转储：异常码 `0xC033343D`、`0xAE5487`（`"Failed to schedule task"`）且调用栈自 `ClientEndGameHandler::Update (0x2561330)` 经 `0x2561466 -> 0x6643BA -> 0x64AB80 -> 0xAE2120` 到达；
  2. 线程态确认：Queue 23（`L"Default"`，256 槽上限）工人正忙于后台 Loom 解压（如 `cin_060-rtx-*.module` `InflateAccel`），主线程在 `*(handler+91) (actionInFlight) == 1` 时仍每帧重入 `0x2561443`/`0x2561461`；
  3. `game-*.jsonl` 核对 `campaign.score-attack-auto-advance`（核查 `soloEndgameDispatched` 与 `soloEndgameDuplicateSuppressed`，确认在途重复派发被精确跳过，且未压制首帧真实任务或重试路径）。
- **已落地根治边界**：`CampaignAutoAdvance.cpp` 在 `0x2561443`/`0x2561461` 通过 `ShouldDispatchSoloEndgameAction` 仅使用纯原生状态（`+88 == 0 && +91 == 0 && +92 == 0`）放行派发，否则返回空任务对象 `{0, 0}` 并跳过 `.then()` 续体调度（`FT-AA-01`），严禁吞 `0x6643BA` 或伪写 `handler+88=1`。
- **KB 锚点**：[`01-coop-gameplay-contracts.md`](../gameplay/01-coop-gameplay-contracts.md) §5.4、`FT-AA-01`。

---

## PB-10｜未建房独立启 Forge 无法服务本机大厅 / 入房或退房后队列与修订状态失同步

- **运行态、失焦恢复与对局进程退出（U-4）** [CODE_VERIFIED]。对齐 `ForgeState`、PID+Creation、`ForgeProcessObserved` 和 Agent 的引导阶段。收到 `CAMPAIGN_BOOTSTRAP_*_TIMEOUT` 时核对错误中的最后一拍 `op 12` 及 `1293 / 700` 挂起证据。对局中按原代次核对 `ForgeExited`、Host 席位 `Staged`、`FORGE_EXITED` 停服，以及 `OpenLobby` 的清场快照。保持原生、运输和画面证据各自可追溯。

- **房主关房与连续开局（U-2）** [CODE_VERIFIED]。关房先关联 Agent 退房和 Host 停止的请求及终态，再核对房间投影。正常停止通知不产生 `COOP_KICKED`。连续开局按对局代次核对队长回厅证据、Host 冻结名单和 `PrepareHandoff` 接收方。未回厅队员保有席位，可补报旧债，且当前局名单在开局已冻结。
- **游戏内退队或单人大厅往返（LobbyFix-01）** [CODE_VERIFIED]。对齐同一 `coopSessionGen / PID / Creation` 的首次身份绑定、原生 `LeaveLobby` 与同包 `RoomRevision`。暂离时核对 Host 仍持有席位、旧 RoomBound 租约已撤销、迟到本地 LeaveLobby 没有生成新租约。用 Action 26 和 op 12 确认离线或不安全前端期间未执行 Action 36。安全前端恢复后核对过渡 LocalStandby GUID、Action 35 源与目标、Action 28 原始命令和 Host 的 `InCoreLobby`、`LeaderLobbyReady`。队长暂离时队员可入厅，发车仍应返回 `launch-blocked`。
- **启动与入队竞争（R02-O1）** [CODE_VERIFIED]。按相同 `OperationRequestId` 核对 `OperationAccepted`、进度及终态，并将 Attach 尝试按 PID+Creation 归组。同连接重复 Join 可以复用受理。冲突返回 `OPERATION_IN_PROGRESS`，取消在工作排空前返回 `CLEANUP_IN_PROGRESS`。如动作已到 Action 36，保留该次 native attempt、Action 26 lobby 与 Action 27 lease 证据，再核对 Host 绑定的同一进程元组。清理无法确认时保留操作槽并报告 `CleanupFailed`。离线回归使用可控管道和原生回包替身，真实 E-O1 需另跑。
- **退房与重入（R02-L2/L1）** [CODE_VERIFIED]。将有请求 ID 的用户操作事件与无请求 ID 的自治退房事件分别关联。Action 35 已发出且尚未提交 Action 36 时，检查同源租约与句柄的撤销结果。Action 36 已提交后，15 秒请求期限或管道断开仍需按同一动作 ID、房间代次、进程身份核对 Action 26 的目标连接或同一进程退出。Action 27 Query 的帧 `Offset` 为当前活跃授权的 scope 标志（LocalStandby 为 `0x100`），定宽查询体仍保持原布局。非 CoreLobby 样本触发原生主线程退休旧 LocalStandby，复核后续 Action 27 及 Host Action 28。
- **Forge 已退出而关停仍显示等待** [LIVE_VERIFIED][CODE_VERIFIED]。按 PID+Creation 对齐 `ForgeExited`、关停请求 ID 和后续 `CleanupStarted` / `CleanupCompleted`。失败计划须在进程退出确认后重新准备，保留独占槽至资源排空。游戏内合作菜单重入时，按原生序号对齐 `action26.transition` 与 `action26.clearing-local`，随后核对 `action27.query` / `action28.local` 的同进程记录。`truncated` 和 `diagnostics.dropped` 标记现场证据缺口。
- **Forge 仍存活且关停重试重复失败** [LIVE_VERIFIED][CODE_VERIFIED]。`R02-CLOSING-02` 中，`HOST_SHUTDOWN` 触发的自治退房先返回 `Unconfirmed`，随后的两次 Agent 关停都报告等待同一个 Forge 退出。该候选的 `CreateShutdownCleanup` 只凭保留的退房动作判失败，未读 Action 26/27。复核时对齐原动作、房间代次、PID+Creation、Action 26 的已连接待命 Party，以及 Action 27 的活跃授权身份与 scope。授权过期时仍须确认原待命 Party 与身份，原生证据缺失则保持清理槽。核对 Action 36 没有重复提交。此分支与 WER 1002 之间的直接因果仍为 [UNVERIFIED]。

- **4 路必采证据**：
  1. 通道 A：`AgentSnapshot.LocalServiceReady`、`ForgeProcessBound`、席位生命周期、`LeaderLobbyReady`、`LeaderLobbyBlockReason` 与 `ControlError.Code`（核对 `MATCH_IN_PROGRESS_NO_DROP_IN` / `LOCAL_ROOM_REQUIRED` / `REVISION_OVERFLOW`）；
  2. 通道 B：`Action 26`（`ProviderKind == CoreLobby(1)`、`Connected == true`、`ReadError == 0`、`Generation`）、`Action 27` 作用域标志（`0x100 = LocalStandby` vs `0x0 = RoomBound`）与单进程持久桥循环生命周期；
  3. 通道 C：`Action 28` 在 `Party_Local` 与 `SharedPartyGuid` 间的精确分流（`LocalLobbyState` 仅服务本机，拒止 `StartCampaign` 返 `LOCAL_ROOM_REQUIRED`）；
  4. 通道 D：进入开局验收时，对齐 `dsprobe.log`、`DSR1` 与 `0x6A84A20` 双读，核实 LocalDS 的准入名单和生命周期。
- **大厅汇入（Repairs-01 Track E / U-3B）** [CODE_VERIFIED]。每台设备独立启动 Forge。显式 `JoinLeaderSquad` 或已入座时的游戏内合作战役输入可驱动同房汇入。碰到 Action 27 1306 时先比对 lease 与活跃 RoomBound 的逻辑修订、正文和 GUID。遇到大厅失配时按同一 PID+Creation 对齐 `ForgeProcessBound`、Action 26 建队标志和 Action 28 来路，再核对 TMS 初始化、绑定、权威快照、Host 回执顺序。Host 收到队长的合法开局时冻结当前在线、身份与资源就绪且已入队的成员，候场席继续留在房间。
- **KB 锚点**：[`03-corelobby-fireteam.md`](../engine/03-corelobby-fireteam.md)、[`ft-invariants-matrix.md`](ft-invariants-matrix.md) `FT-LB-01`。

---

## PB-11｜LocalDS `/2` 构建共享冲突、`UwpVfs` `0x8002802B` 恢复失败与启动验收定位

- **4 路必采证据**：
  1. **构建阶段 `Win32=32`（`ERROR_SHARING_VIOLATION`）**：排查 `OpenNoFollowHandle` 是否误用 `FileShare.Read` 阻塞并行 `materialize-files` 线程；根治边界：`FILE_READ_ATTRIBUTES (0x80)` + `FileShare.ReadWrite \| FileShare.Delete` + `FILE_FLAG_OPEN_REPARSE_POINT`（`StreamingVolumeAndLeaseHelpers.cs`）。
  2. **Overlay X1 `DS_RUNTIME_X1_FILE_MISSING`**：核对 `OverlayX1SourceRoot` 是否直接指向包含 `deploy/any/` 的内容根目录（如 X1 解包源的 `<root>/Mount` 子目录）。
  3. **`LOCALDS_ACTIVATE_FAILED` (`stage="resume"`, `resumeHresult=2147647531` / `0x8002802B`)**：核对 `startup-<pid>.json` 的 `attachPath` 与 `GetPackageExecutionState`；`debugger-callback` 已恢复主线程时包已呈 `PES_RUNNING`，必须仅在 `PES_SUSPENDED` 时调用 `IPackageDebugSettings::Resume`，且失败时按 `(pid, creation)` 回收已生成子进程（`PackageActivator.cpp` & `DsProcessHost.cs`）。
  4. **通道 D (`dsr1.jsonl` + `acceptance.json`)**：核对 `ActualTransport`、`ProgramExecutablePath`、单调 `Sequence`、`ValidMask=0x3ffff` 及 `Immutability.{Verified, ImmutabilityVerificationIncomplete, UnreadableStoreEntries, ChangedEntries}`，严禁跳过不污染或残余进程检查。
- **KB 锚点**：[`07-localds-runtime-sources-and-boot.md`](../engine/07-localds-runtime-sources-and-boot.md)、[`ft-invariants-matrix.md`](ft-invariants-matrix.md) `FT-DS-10`。
- **Standalone 资源与程序来源 [CODE_VERIFIED]**。资源失败先核对 602 个核心条目及 15 份场景回执。按本次 `launch-plan.json` 核对程序来源。`Win32Standalone` 的程序根是 payload，另外两种承载在 `dsprobe-launch.cfg` 中将两个只读根指向 payload。显式目录缺少文件时核对 `DS_PROGRAM_SOURCE_MISSING`，使用商店路径时核对 `LOCALDS_PACKAGE_UNAVAILABLE` 与当前用户的包注册。勾选复制时遇访问拒绝，核对配置的解包目录是否可读。发布和回滚都失败时，错误含备份位置，保留该暂存目录以便检查。
- **外部 Win32 低完整性 [CODE_VERIFIED]**。外部映像成功启动但日志和 DSR1 均为空时，核对 EXE 的 Mandatory Label、已确认 PID 的 TokenIntegrityLevel 和 `dsprobe.log` 创建结果。Low 令牌使用当前局的可写子目录、日志及同用户管道的 Low 标签。核对这些运行对象本身的权限与标签。
- **Overlay 源路径 [CODE_VERIFIED]**：记录配置路径及 `resolvedX1Root`，确认选中包的 `Mount/deploy/any` 和 285 条文件记录。目录可用但少文件时按 `DS_RUNTIME_X1_FILE_MISSING` 查对应 route，大小异常按 `DS_RUNTIME_X1_SIZE_CHANGED` 核对源版本。构建替换验证同时检查固定路径、共享租约互斥和未知哨兵。
- **暂存长路径 [CODE_VERIFIED]**：真实打包 Worker 在一个 260 字符的暂存模块路径上，由 Win32 物理校验返回 `PATH_NOT_FOUND`。该校验在托管文件移动之后执行。核对物理文件和 Win32 调用参数，规范化后的本机长路径应在 Win32 调用处加扩展路径前缀，清单路径保持原有格式。

---

- **前端错误表述 [CODE_VERIFIED]**：Launcher W1 区分磁盘不足、目录非空/非受管/重叠、重解析点、TLS 指纹不匹配及本机 UDP 端口占用；不要将 CACHE_ 前缀或“目录存在”当作损坏/完整性结论。以原始错误码和实际验证对象核对处理方法。WGS 模态显示扫描告警、损坏原因及原始错误码；恢复期间禁止关窗/切换邀请的既有安全门保持。
- **合作成员延迟显示 `—` [CODE_VERIFIED]**：表示 RTT 尚未测得，不是 0 ms，也不代表连接异常；控制连接断开时显示“已断开”并带故障标签（ErrorContainer）。成员状态标签只在异常时出现：UDP 未连通、缺少战役资源为 Tertiary 提示，处理顺序仍按“重测网络 → 检查 UDP 转发/防火墙 → 诊断日志”。

- **信息胶囊详情 [CODE_VERIFIED]**。若两行省略后看不到已知的原文末尾，查看展开状态的字形运行、悬停提示和进度行边界。Avalonia 12.1.6 的原生多行省略只折叠末条可见行。核对详情是否先按实际字体和可用宽度保留原文两端。

## PB-12｜LocalDS 已到 HostPreGame，开局票据等待 DPA1 设置消费位

- [CODE_VERIFIED] X1 挂载源走 LocalDS 进程内的 VFS。启动失败时，在原错误码下核对 `X1 access failed` 的实际绝对路径、操作名和 Win32 编号。同一条证据保存在本次 `dsprobe.log`。权限由 Windows 在实际访问时判定，源目录维持只读。

- 通道 A 核对同代次 `ControlError`、DPA1 `0x10` 和协议确认。通道 D 对齐 DSR1 `0x3ffff`、两个正文解析、同 GSG 的 `platform-roster-readback` 和 `platform-settings-readback`。通道 B/C 用于确认 Forge 参与者是否推进及房间邮箱是否已经交接。
- 旧探针若报 `module=0`，查 DLL SHA-256 与 ModuleStack 差异。远程 `w3_halsey` 已证实只差原生未复制的四字节区间，当前代码已拆除整段比较。新探针若仍报 `equal=0`，按 `starterEqual`、`mapEqual`、`scenarioEqual`、名单和 MatchId 逐项排查。`testPlatformConnection` 同时覆盖该误判与错误值拒绝。 · [FT 矩阵](ft-invariants-matrix.md)

## 控制命令或关停长期未返回

- [CODE_VERIFIED] 通道 A 按请求 ID 对齐取消入队、共享应答、操作终态与管道写出。若已发布 `ShutdownApplied`，检查最终回复是否仍等待客户端读取。若席位存档或取消回调占用邮箱线程，其他席位的查询、取消和清理都会排队。
- [CODE_VERIFIED] 原生安装卡住时，分别查看安装线程等待的锁及其持有者是否处于挂起集合。区分补丁写入、恢复线程和诊断查询。通道 B/C/D 缺失时保留实机因果未定。
- [CODE_VERIFIED] 遇到 `ACTOR_INTERNAL_ERROR`，按请求 ID 对齐结算异常与最终失败回复。遇到 `DS_STOP_TIMEOUT`，对齐停止请求、获取任务和退出证据，检查原租约与 1343/UDP 的归属。DTMS 交换到期会释放当前管道实例，可用后续连接区分单笔超时与服务退出。

## PB-13｜诊断页查找控制台原文与服务证据

- [CODE_VERIFIED] 诊断页读取当前用户诊断目录下的 `launcher.jsonl`、`nexusprobe-agent.jsonl`、`nexusprobe-host.jsonl`、`conversion-worker.jsonl` 和各自的 `.previous`。页面保留最近 1,000 条完整记录。查更早的记录时用「打开文件夹」。清空视图保留文件，启动器重启后重新读取保留窗口。
- [CODE_VERIFIED] 用来源和 `stderr` 标签查控制台正文与堆栈，用 `agent.snapshot`、`host.snapshot` 和 `errCode` 对齐通道 A，用 `host.mailbox` 对齐通道 C。遇到 `diagnostics.dropped` 时按该行的 `lines` 识别采集缺口。通道 B/D 的原生消费仍须分别查 Forge 和 LocalDS 运行日志。
- [CODE_VERIFIED] NexusProbe 自行落盘，启动器重新附着后可以查阅该进程的日志。转换器文件记录启动器收到的 Job-pipe Worker 控制台输出和终态错误。

## PB-14｜高帧率贴花、窗口模式与原生资源加载

- `op 9` 的 Display 状态须与画面合看。固定档的 `clockHits`、`periodErrors` 验证节拍安装。贴花按普通命中和轨迹端点分别对齐创建时钟、视图时钟与渐隐。无边框转 FullScreen 时检查 `ASMD` 当前世代的外层窗口恢复确认，再观察原生全屏位。[显示与过场](../engine/10-forge-display-and-timing.md) · [贴花时序](../engine/09-forge-decal-timing.md)
- `[CODE_VERIFIED]` AdaptiveStep-01 的显示回执以 `adaptiveEnabled` 确认冷启动开关生效，以 `adaptiveRate` 和 `adaptiveChanges` 对齐调档。对照 `periodErrors` 和步进前的原生 tick/步长，区分周期选择与实际消费。`adaptiveSegments`、`adaptiveEvictions`、`adaptiveResets` 用于定位换图和历史段变化。实机贴花仍需对齐同一命中的出生顶点 W 与 `cb8[25].x`。[分段帧序](../engine/10-forge-display-and-timing.md#模拟与呈现) · [贴花时序](../engine/09-forge-decal-timing.md#两个时间值的生产者)
- 2K 渲染错误先保留候选身份和第一条失败事件，再对齐命令队列 Fence、`gpuDeferredRelease` 的 `pending/overflow/unsafe`、纹理更换和 PSO 缓存使用。四帧保活只覆盖底层 COM 引用，联合采集 CPU context 与 GPU 提交代次。[GPU 退休](../engine/11-forge-gpu-retirement.md) · [纹理上传](../engine/08-forge-texture-streaming.md)
- `[LIVE_VERIFIED]` 跳过局内 DRS 采样后，2K、1800p 与 4K 过场仍复现 `0x887A0006` 与 `nvlddmkm Event 13`。同探针的 5K 跑过两关，切回 2K 后立即复现。`[IDB_VERIFIED]` 原生 AA 模式 2 使用 `CS 211` 固定容量缓冲，模式 3 使用 `PS 212` 的 variant 2。`[CODE_VERIFIED]` HighRes-Fxaa-Fix-01 将三处宽度阈值降至 1920，冷启归一化由有效 TLS 的帧入口一次性处理。按 L1–L3 核对候选哈希、冷启已存分辨率、两关原崩点、热切分、关闭 AA 及挂起恢复。若仍失败，关联同帧的原生 AA 模式、着色器路径与首个 GPU 错误。[后处理 FXAA](../engine/10-forge-display-and-timing.md#后处理-fxaacs-211-vs-ps-212与高分辨率阈值边界)
- 模块加载异常检查 `inflateAccel` 的 `decoded/left` 与失败模块；跨组音频看 `soundTagGuard.refused/unreadable`、标签及根虚表。缓存规则失配以 `CACHE_FORMAT_UNSUPPORTED` 或 `CACHE_INDEX_INVALID` 定位版本，再用当前 Worker 重建 PC 缓存。[解压与音频护栏](../engine/12-forge-module-inflate-and-sound-tags.md)

## PB-15｜Forge 挂起恢复后画面停住或退出

- 对齐 Launcher 与 Forge 的 PID、创建时间、外层 `ApplicationFrameWindow` 和子 `CoreWindow`。同时记录可见、最小化、前台状态与用户动作。UWP 外层窗口可由 `ApplicationFrameHost` 持有，Forge 的 `MainWindowHandle=0` 单独不足以判定无窗。
- 对齐 Agent 的最后阶段、原生 `application.suspending/resuming`、交换链 HRESULT 及 `render.resume-surface-guarded/ready`。若挂起后尚未出现恢复动作就退出，先查 Windows Application Hang 及原生挂起握手。累计跳过计数表明帧入口保护仍未放行。拿到转储时，按模块基址核对直接故障 RVA、访问类型及地址。[窗口生命周期](../engine/01-identity-profile-startup.md#31-uwp-corewindow-激活op-23与-plm-挂起边界)
- [LIVE_VERIFIED] `SoloReady` 后已经观察到 DXGI 的 CoreWindow 组合关联 `E_ACCESSDENIED` 与 `0x15DE0C8` 同线程先后出现。`[IDB_VERIFIED]` `[LOG_VERIFIED]` 根因定位为 `0x1530E30 → 0x155C280/0x155CAF0 → 0x15D9460(a3=1)` 在同步 GPU 围栏等待后经 `0x157A5D0` 释放旧交换链后缓冲区时，`GpuDeferredRelease` 对 `ALLOW_RENDER_TARGET` 资源执行了额外 `AddRef()` 与 4 帧延迟释放，挂起停帧致后缓冲区引用无法归零、占死 DirectComposition 组合层；建链失败后未绑定有效 RTV 描述符块，再于下次清理触发次生栈 `0x5E9FD1 → 0x5E8D6D → 0x1530E30 (+0x5D) → 0x15C5DDA → 0x157A640 (+0x4C) → 0x15DE0C8`（`render-17204.jsonl`）。`[CODE_VERIFIED]` 已在 `GpuDeferredRelease::ShouldDeferGpuResourceRelease` 豁免 `D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET` 走原生即时释放（回归见 `GpuRetirement.cpp::testRenderTargetBypassesDeferralAndTextureRetiresOnFence`）；严禁接管原生 `0x5E8D40`/`0x1530E30`/`0x1530DC0` 或恢复常驻 `EnableDebugging`（PB-1 D）。[原生重建行为](../engine/10-forge-display-and-timing.md#uwp-恢复时的交换链重建) · [GPU 退休边界](../engine/11-forge-gpu-retirement.md)

## PB-16｜转换器目录可用但显示资源未生成或未校验

- [FILE_VERIFIED] 2026-12-03 的现场同一 playable 快照已有格式 4、6 项输入的派生索引，当前 Agent 对实际目录只读查询返回 19 条战役路线和 Overlay 就绪。[CODE_VERIFIED] 旧命名的派生文件仅按快照 ID，跨启动器版本可落到同一路径。先核对量产快照与派生索引各自的版本。必要时从现有 playable 快照派生当前索引。
- [CODE_VERIFIED] 转换器的目录提示来自文件系统，资源状态来自 Agent 或 Worker。服务器就绪应匹配转换器选中的根、类型、程序来源和 X1 根。保存的合作服务器选项与转换器选项可能对应同一物理内容却仍为不同请求。
- [CODE_VERIFIED] 派生索引和输入现在一起放在快照 ID 下的格式子目录。快速校验只读，当前格式缺索引时在内存中从 playable 快照派生。转换器进入页面时按自己的选择查询。已有战役资源的校验失败会显示具体原因。

## PB-17｜2K、1800p、4K 区集切换或 5K → 2K 热切时 WPF 崩溃

`[IDB_VERIFIED]` `[LIVE_VERIFIED]` 《未证实》桥头 `zone_set #4`、《风暴前夕》及 5K → 2K 是核对点。CPU `0x15C4433` 与 GPU Op 9 `SM Warp MMU Fault` 都应对齐 Mode 3 待提交列表与旧 4K UI 资产卸载的先后顺序。[资产门控](../engine/10-forge-display-and-timing.md#4k-ui-资产与-wpf-模式锁存) · [GPU 退休机制](../engine/11-forge-gpu-retirement.md#mode-3-待提交-wpf-命令与-4k-ui-资产卸载)

1. **控制面**。记录探针 SHA-256、Forge PID+Creation、分辨率、场景与操作时间。对齐 `AgentSnapshot`、`ControlError.Code` 和 `op 9` 的 `active` / `installation.stage`。失败时保留 `prepare-ui-4k-asset-gate` 的 Win32 错误或回滚事件。
2. **Forge 原生消费**。在 `render-<pid>.jsonl` 或 `op 9` 的 `events` 查 `render.ui-4k-asset-gate`。成功读对应 `before=0` 或 `1`、`after=1,force=0,wpfReq=3,wpfCur=3`（默认配置）。`force` 保留原值。用 `op 12` 与 `game-<pid>.jsonl` 将关卡和区集转场对齐。缺行或 `readback=unavailable` 记作证据缺口，安装事件只证明采样时的值。
3. **GPU 与驱动**。把首条 `render.gpu-failure`、DRED Op/页错误及 `nvlddmkm` Event 13/153 对齐到同一进程时间窗。检查 `render.gpu-deferred-stats` 的 `pending/overflow/unsafe`。`overflow=0/unsafe=0` 与 DRED `recentlyFreed=0` 仍可与未提交列表的失效并存。
4. **CPU 与画面**。保留异常转储的模块基址、访问类型和目标地址，同时记录主菜单与 HUD 的表现。Mode 2 的 `0x1621360` 读 `0x8F0` 来自 FastHUD 空参数。Mode 0 的泛白与紫边来自跨 pass 叠画，暂停隐藏 HUD 后可以消退。正式验收保持 Mode 3。联机现场按原有通道对齐。

## PB-18｜高帧率阴影、建筑与材质跳变

1. 在同一关卡及路线对照 60 → 180 → 60 FPS，固定原生全屏、分辨率、VSync、FOV 和流送配置。分别标记人物或地面清晰度跳变、阴影闪烁、建筑或地表黑闪。记录探针哈希、进程身份和每次切档的时间。
2. `[CODE_VERIFIED]` 查 `render-<pid>.jsonl` 的 `render.gpu-deferred-stats.displayFeedback` 或 `op 9` 的 `display.renderFeedback`。选项 4 对应 180 FPS。以 `throttleSamples` 增量确认统计已开始，再查看 `throttleBudgetMs`、`cpuThrottleMin`、`gpuThrottleMin` 和 `gpuQueueDepthMax`。预算读数为最近一次扩展档注入，极值为进程累计。原生独立降级分支仍可使倍率下降。
3. 对照有无 `0xABE1F0` 挂点的独立产物。旧版可用 `bspOcclusionStaleSkips` 区间增量确定触发次数，恢复原生的候选查探针哈希及对应场景画面。旧版计数也需要与具体画面时刻对齐。
4. `[CODE_VERIFIED]` 材质需求变更时，候选第一条有效预测应声明全部已核验且原生未列入的键。比较同路线、同帧档的 `render.material-pin-streaming` 与 `texDowngradeCalls/Hits` 区间增量。`[UNVERIFIED]` 具体材质的降档归因需关联资源键及当拍需求。

5. 实时过场的 60 Hz 候选在同一包内核对进出时的 `MetronomeMode`、`PeriodTable` 和实际 `game_time+4/+8`。用 `frame/qpc` 或 Present 时间线确认呈现。AdaptiveStep 开启时另核对 `op 9 display.adaptiveRate` 和 `periodErrors`。同步录制画面与声音检查动画时长、口型和字幕。

[高帧率原生证据与保护边界](../engine/10-forge-display-and-timing.md#高帧率渲染降级bsp-遮挡与光照反馈)

## PB-19｜Launcher 退出后设置回退或 Worker 末尾错误缺失

- [CODE_VERIFIED] 设置写入以同目录临时文件替换目标文件后推进已写版本。用临时设置目录，以允许读取、拒绝删除的句柄占用目标 JSON。在退出 Flush 期间保留占用，随后释放句柄并完成 Dispose。核对占用期间旧 JSON 完整、退出后重新加载得到最新设置。目标持续不可写时，退出保存仍可能失败。
- [CODE_VERIFIED] Worker stderr 同时进入诊断日志与启动器的有界错误正文。用接近 32,768 字符的长行加 Windows CRLF，再写一条末尾错误，核对读取到 EOF 且后续错误仍在正文中。诊断页查看 `conversion-worker.jsonl` 原文及对应 Job ID。

## PB-20｜高分辨率下 Bink 播片缩在屏幕中央

1. 对同一 `.bk2` 截取 1080p、1440p、4K 及超宽屏画面。记录 Forge PID 和创建时间、探针版本、影片路径及实际渲染分辨率。窗口尺寸和 Launcher 预设只用来对齐操作。
2. `[IDB_VERIFIED]` 核对全屏 `0xAD9940`、Bink 源宽高、同一绘制拍的 `context+0x31988/+0x3198C` 和 `0xAD8BD0` 的归一化矩形。`0x80000` 的旧路径按源像素大小居中。历史 `movie.router-installed` 与 `op 9` 的播放计数用于确认文件路由与播放进展。
3. `[CODE_VERIFIED]` 同画幅视口应被填满。画幅不同时，一轴填满，另一轴居中，完整保留源帧。切换分辨率后用新的视口复核。实时渲染过场取 `CinematicLetterbox` 的证据，离屏视频纹理取 384×384 调用点的证据。[原生输出路径](../engine/10-forge-display-and-timing.md#bink-文件播片的输出矩形)

## PB-21｜渲染突然跌到个位数 FPS

1. 取 `render.gpu-deferred-stats` 的 `frame` 和 `qpc` 差值，使用同机 QPC 频率计算短窗与 90 帧窗。对齐 `render.bank-lifecycle`、`render.material-bank`、`campaign.transition-state` 和实际画面时间。缺失的日志样本按缺口记录。
2. `[CODE_VERIFIED]` `gpuWaits` 统计退休队列出现已标记未完成条目的区间，`gpuWaitMs` 是最长区间。它们与 `pending`、`released` 支持同窗关联。定位调用线程阻塞需用线程等待栈、Fence 或队列的时间线。原生帧末回收、PSO 序列化与材质银行采集对应不同的栈和线程。[GPU 退休](../engine/11-forge-gpu-retirement.md)
