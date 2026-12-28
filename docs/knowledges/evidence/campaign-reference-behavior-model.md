# 证据：Halo 5 原生合作战役参考行为模型（2026-11-26）

> **证据附录**：原始取证记录，按原文保留；其中的日期、基线提交和候选包均为当时的值。已沉淀的结论见 [`docs/knowledges/`](../INDEX.md) 各主题页，以主题页为准。

> 2026-11-26 · Phase 01 · 供 Carbon High 独立审查 · 参考基线 `c33c8ec1ca0e341511419f93872eaa05d61a5962`

本报告面向 Phase 01 独立取证审查，基于 Xbox One（`game_Release.exe`）、PC Forge（`Halo5Forge.exe`）与 LocalDS（`halo5server.exe`）三端二进制静态逆向与既有审计 [MissionAdvance 专项审计](campaign-mission-advance.md)（下文简称 MA）建立 Halo 5 原生合作战役行为参考模型。本轮不涉及 Revived 新状态机设计、平台实现方案、生产代码修改或实机核验。

---

## 0. 取证基线、证据分级与符号约定

### 0.1 三端二进制基线

| 简称 | 原生模块 | IDB image base | 输入 SHA-256 |
| :--- | :--- | :--- | :--- |
| `X1` | `game_Release.exe` | `0x140000000` | `9faf8f8a9eeb2371e094059ed19754fbf58562ce5e71525ed88884434f36d7d2` |
| `Forge` | `Halo5Forge.exe` (12719) | `0x7FF763100000` | `d4cbaf4d675e3cf61a215944c8e75f60afb1313fa71632c2c607c2aa33f1ee61` |
| `DS` | `halo5server.exe` (97230) | `0x140000000` | `a45424d600e1fc5a9ff83638ac1f15c940170b8ff5caf4e5f94b353be0904703` |

### 0.2 证据等级与地址约定

- `[IDB_VERIFIED]`：由本轮或 MA 同源 IDB 反编译、汇编控制流、虚表读取或交叉引用直接证明的静态事实。
- `[CODE_VERIFIED]`：由 `AsarNexus-Revived` 当前基线源码直接证实的线格式、容器偏移或本地兼容契约。
- `[LIVE_VERIFIED]`：由既有受控日志/转储证实的运行期观测结果，仅作边界参照，不推导原版零售行为。
- `[INFERRED]`：由多项已证静态/线协议事实作最小逻辑推导的结论，不越出直接前提。
- `[UNPROVEN]`：当前静态二进制或本仓资料无法闭合的行为、时序、UI 视觉表现或服务端内部事务。
- **地址约定**：文内所有 `模块 RVA` 均已由所属 IDB 基址相减换算；反编译代码块保留工具输出的原始注释地址（`/*0x...*/`）以便与三端 `image base` 直接核对；结构体偏移 `+0x...` 表示十六进制字节偏移，`+十进制` 表示十进制字节偏移。核心反编译片段已全部随文保留，无需再重开临时 IDB 副本。

---

## 1. 原版玩家可见行为矩阵（任务 A：`S01`–`S12`）

**审阅约束**：下表严格区分**原版产品可见层（玩家界面/过场与实际交互权限）**和**静态代码可达行为（三端逻辑与协议路径）**。凡缺少原版零售联机实机样本或网络抓包者，一律在产品层标 `[UNPROVEN]`，绝不凭 CUI 字符串、状态码或单一客户端日志反推玩家必见的画面或默认体验。

| 场景 | 1. 原版玩家应见界面/过场（产品层） | 2. 是否需要用户输入 | 3. 原生状态（DS Host / Client / HostEndGame） | 4. 任务更新与其他平台请求 | 5. 进入下一阶段的必要条件 | 6. 最终落点（任务/重玩/回厅/读档/退出） | 证据编号 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **S01 普通合作战役非终章自然通关** | `[UNPROVEN]` 过场播放时机、加载黑幕/进度画面、是否回厅及是否闪过结算页均缺原版实机录屏。 | 静态自动分支**不需要**用户输入（`ScoreAttack() == 0` 跳过 PGCR 派发与宿主等待）。 | DS：`14 HostInGame` → `15 HostEndGame`；`game+0x56758=1`、`+0x56750=1`；`HostEndGame` 自动调 Next（`+84=1 -> +85=1`）；Client：`3 ClientInGame` → `4 ClientEndGame`（专服客机在 `activity=3 && !ScoreAttack` 置 `+88=1, +90=0`）。 | Host `HostGameSession::vt+312` 发送 `GameHostStateUpdate` PUT（含 Field `11` `CampaignMissionUpdate` + `sequenceId`），回执后强制 `GameHostHeartbeat` PUT，新 `MatchId` 触发 `SessionDetails` (`MatchSettings`) GET。 | 无 abort（`+80==-1`）、`game_won_ready` 三位（`+0x56750/+51/+5B`）全 `!=0`、`!ScoreAttack()`、`0x0F074B0` 返回下一可玩 `MissionId != -1`；续局需成员 `>0`、`GameId != 0` 时收到非零且异于 `+5592` 的新 `MatchSettings.matchId`。 | 静态可达进入 `DS 13 (HostPreGame)` 及客户端 `4 → 1 (ClientPreGame)` 预备下一任务（若 `vt+80` 返零 GUID 则直接排队 `13`）；产品实际是否回厅或重选角 `[UNPROVEN]`。 | NC-001..006, NC-013, NC-014, NC-019 |
| **S02 Score Attack 非终章自然通关** | `[UNPROVEN]` 哪些席位看到 PGCR、是否带焦点及可操作按钮布局均缺原版实机；静态 `ClientEndGame::Enter` 仅对 `ScoreAttack() != 0` 且末子图等门控通过者触发结算请求与 UI 状态 `4`。 | 进入 PGCR 后静态**等待用户输入**或会话结束事件解锁；`+89` 清 0 且 `v4=1` 使 `+88=+89`。 | DS：`14 → 15`；`HostEndGame::Update` 因 `ScoreAttack() != 0` 停留在 `WAITING_FOR_MISSION_ADVANCE`（不自动 Next）；Client：`3 → 4`，`+89=0, +88=0`，UI 路由状态置 `4`（若事件 ID 有效则派发窗口）。 | 通关首个结束请求调用 `RequestExitExperience`（取 ExitExperience 报告上下文）；客户端与宿主等待用户在 PGCR 触发动作，自动任务更新被抑制。 | 报告请求需 `activity != -1 && != 1`、非零 `MatchId`；UI 派发需 `!suppress`、全局 UI 开关真及 `configuredEventId != -1`；离开 `4` 需 `+88=1`（由 Action `0/3/4` 或异常/断连驱动）。 | 在 `4` 中滞留等待；转往 `S03`（Next）、`S04`（Repeat）、`S05`（Leave/Quit）或因断连/`+90=1` 走 `4 → 5 (ClientLeaving)`。 | NC-002, NC-004, NC-006, NC-009, NC-010 |
| **S03 Score Attack 结算后继续** | `[UNPROVEN]` 按钮可见权限（是否仅队长可点）、所有玩家切换时机及过场画面。静态 CUI 注册 `"NextMetadataCampaignMission"`。 | **需要**用户触发 `NextMetadataCampaignMission`（Action `2`；前提是资格谓词通过）。 | Client（非宿主）发送 NetMsg `47`（payload `1`），**本身不置 `+88`**；宿主 `ClientEndGame`（若直调）`+91=1 -> +92=1`；DS Host 接收入口调用 `HostEndGame::EndCampaignMission(1)`（`+84=1 -> +85=1`）。 | 非宿主 Client 发可靠网络消息 `47`（4 B int=`1`）给 Host；Host `HostEndGame` 按 `0x0F074B0` 求下一可玩任务并发送 `GameHostStateUpdate` PUT（Field `11` + `sequenceId`）与后续心跳/设置 GET。 | `X1 0xA136E4 / Forge 0x252483B0` 资格谓词为真、客户端在会话状态 `4..7` 且 `host+5296==1 && host+5440==5`；非终章时须收到新 `MatchId` 才能解锁 `15 → 13`。 | 有下一可玩任务：`DS 15 → 13` 预备新任务；若 Next 求得 `-1`（当前已为终章）：发 `MatchOver (SetState 2)`、`+80=0` 并视成员/GUID 走 `15 → 17`。 | NC-003, NC-005, NC-011, NC-012, NC-013, NC-014 |
| **S04 Score Attack 结算后重玩** | `[UNPROVEN]` 重玩确认框、起始地图表现及是否重建选人 UI。静态 CUI 注册 `"RepeatMetadataCampaignMission"`。 | **需要**用户触发 `RepeatMetadataCampaignMission`（Action `1`）。 | 同 `S03`，但 Client 经 NetMsg `47` 将 Action `1` 映射为 wire `2`；DS Host `EndCampaignMission(2)` 沿用当前 `*(game+221232)` 置 `+84=1 -> +85=1`。 | 非宿主 Client 发 NetMsg `47`（wire=`2`）；DS Host 发 `GameHostStateUpdate` PUT，由 `0x2785B30` 重打包 `CampaignClientState`（`targetMission = currentMission`、`LevelOffset = 0`、`zone=""`、`slot=1/6` 置 `"campaignarcade"`）。 | 同 `S03` 资格、连接状态与新 `MatchId` 比较（`m != 0 && m != host[+5592]`）。 | 满足新 `MatchId` 与非零成员后进入 `DS 13 (HostPreGame)` 重新装载同一 `MissionId`；静态强制从 `LevelOffset=0` 重开而非读旧检查点。 | NC-003, NC-005, NC-011, NC-012, NC-021 |
| **S05 Score Attack 结算后离场** | `[UNPROVEN]` Leave 与 Quit 各自关闭的原生界面及最终返回菜单表现。静态注册 `"LeaveExitExperience"`（0）与 `"QuitToMenu"`（3）。 | **需要**用户触发 Leave/Quit（或连接异常/会话死亡触发超时与离场分支）。 | Leave（`0`）：`ClientEndGame +89=1` → Update 置 `+88=1`；Quit（`3` on non-host）：调用 `0x10EB500/0x1DDE280` 关窗并触发 Action `0`（`+89=1`）、通知 `(5,4)`、置 `+90=1`；Host 收到 Msg `47` `3` 调 `EndCampaignMission(3)` 写 `SetState(2), +85=1, +80=0`。Action `4` 直接置 `+88=1, +90=1`。 | Client Action `0` 与 `3`（在活动非 host 客户端）不发 Msg `47`；若 Msg `47` 携带 `3` 至 Host，Host 发 `HostGameSession::SetState(2)`；Client Leaving 可触及 `GameSession Stop` / 退文档。 | `+88=1` 且（`+90==0` 走 `4 → 1` 或 `+90==1` 走 `4 → 5`）；客户端若在 `ClientLeaving(5)` 且 `!suppress` 可调用卸图 `0xAD0630`。 | `+90=0` 返回 `1 ClientPreGame`（若仍留房间）；`+90=1` 进 `5 ClientLeaving` 退图；全员离场导致 DS 零成员时 DS 走 `17/12`。 | NC-005, NC-007, NC-010, NC-011, NC-012, NC-016 |
| **S06 同一任务内的子地图切换** | `[UNPROVEN]` 无缝串流或过场播放、队友加载遮罩。静态在 Forge/X1/DS 各自存在原生子图前进检查。 | **不需要**（游戏脚本/触发器完成当前子图）。 | Forge：`0x142D480` 查下一子图 `!= -1` 时置 `advanceRequested (+0x5675A)=1`（**不置** `terminalRequested +0x5675B`），故**不满足** `0x135F170/0x12CF660` 终局三件套；DS `HostInGame::Update (0x2526460)` 检测地图未同步（`!0x281C670`）置 `*(a1+96)=-1; *(a1+80)|=1` 在 **原地保持 `14`** 重载场景（不进 `15`）。 | **不触发** `HostEndGame(15)`、**不调用** `IncrementCampaignMissionNonce`、**不生成** 新 `MatchId`（除非脚本/外部触发中止）；X1 可在同任务有效且非末尾子图时调用 Loom 预载 `0x812D54`。 | `GetNextSubmapInMission(missionId, mapId) != -1`（跳过目录中 `-3` 占位）；DS 保持 `14` 且世界标识变更匹配 `0x281C670==0`。 | 原地在同一任务与同一 `DS 14` 进程/世界实例中切换至下一个子 `MapId`；**不经** `HostEndGame(15)`。 | NC-001, NC-004, NC-019, NC-026 |
| **S07 跨任务及跨 `.bk2` 过场槽推进** | `[UNPROVEN]` 原版联机期间 `.bk2` 视频在各席位何处/何时播（还是跳过）、是否插播加载图及选人顺序。 | 普通模式下不需输入；Score Attack 下须在 PGCR 选 Next（同 `S03`）。 | 过场结束触发完赛并进 `DS 14 → 15` 与 `Client 3 → 4`；DS `0x0F074B0`、Forge `0xAD7C40`、X1 `0xA353D4` 线性递增任务索引并**跳过首地图 `== -1` 的 `.bk2` 过场槽**（`cin_030/060/110/120`）。 | 同 `S01/S03`：Host 发 `GameHostStateUpdate` PUT（携带目标可玩 `MissionId`），等新 `MatchId` 后进 `13`；前序或末图可在 X1 `0x2159380` / Forge `0x135F7C0` 触发 `LoomNextCampaignMission` 后台预载。 | 下一个非 `-1` 首图任务存在；DS 端换代门槛满足；视频文件 `bink\%s\%s_%d.bk2` 与 DS 地图目录互不阻塞。 | DS 直接指向下一个**可玩任务首地图**（跳过纯视频槽）；产品层播片与选人穿插顺序 `[UNPROVEN]`。 | NC-003, NC-005, NC-019, NC-020 |
| **S08 最终任务自然通关** | `[UNPROVEN]` 尾声动画、制作人员名单与战利品/PGCR/回大厅落点顺序。 | 普通模式全自动；Score Attack 可在 PGCR 触发 `Next/Repeat/Quit`（注意若此时选 `Next` 也得 `-1`）。 | `game_won` 写 `+0x56758=1` 进 `14 → 15`；普通模式自动 `EndCampaignMission(1)` 调 `0x0F074B0(finalMission) == -1`（或收到 `3`），进 `LABEL_8`：调用 **`HostGameSession::SetState(2)` (`MatchOver`)**、写 `+85=1, +80=0`；`15` 转移因 `+80 != -1` 走 `15 → 17 (HostTeardown)`。 | 发送 NetMsg `49`（本地/P2P 完赛通知）；Host 发 `GameHostStateUpdate` PUT 宣告 `state=2 (MatchOver)`（**不调用** `IncrementCampaignMissionNonce`、**不请求** Field `11` 任务更新）。 | 非零成员与非零 `GameId` 下 `+86==0 && +80 != -1`；若玩家在 `ScoreAttack` 尚未操作，`HostEndGame` 暂留 `WaitingForMissionAdvance` 直到显式 `Next(1)/Quit(3)`。 | 宿主进入 `17 HostTeardown` → 若 `DS 0x5844E49!=0` 转 `12 HostWaitForAllocation`，否则请求进程退出（`0xBCA2E0` / `GsdkProxy::Shutdown`）；客户端视会话关闭或用户动作走 `4 → 1` 或 `4 → 5`。 | NC-002, NC-003, NC-005, NC-025 |
| **S09 战斗中主动退出** | `[UNPROVEN]` 原版联机暂停菜单确认框内容、是否自动保存并退出以及退回主大厅还是主菜单。 | **需要**退出方玩家触发离开/退出（`LeaveLobby` / `RequestLeave` / 停服）。 | Client：`RequestLeave` 队列至 `5 ClientLeaving` 或设 `ClientInGame+89=1 -> 5`（reason=`3`, payload=`{1,0,0}`），并可通过 `0x255C1B0 -> 0xAD0630` 卸图；DS：若退出玩家使 `PeerCount == 0` 或 `ShouldAbortGame != -1`，`HostInGame` 置 `+80|=4 -> 15`，**全程 `game+0x56758 == 0`**。 | 客户端发离开/停订（`GameSession Stop` / `LeaveGameSessionDocument` / `LeaveLobby`）；DS 仅在成员减至 `0` 或会话异常/中止时发状态更新（`MatchEnded`/Teardown），**绝不发送** `CampaignMissionUpdate`。 | 客户端 `transitionBlock == 0 && (inGame[+89]!=0 || RequestLeave)`；DS 若剩有效成员则继续保留 `14`。 | 单方离场仅退出该客户端（见 `S11`）；全员离开或唯一房主停机时 DS 走 `14 → 15 → 17/12` 且通关位为 `0`，**不推进下一关**。 | NC-001, NC-004, NC-007, NC-008, NC-016, NC-018, NC-025 |
| **S10 玩家死亡、团灭及检查点重载** | `[UNPROVEN]` 单人倒地救援 UI、等待复活倒计时、全灭黑屏与提示文字。 | **不需要**（静态自动监测队伍生存并倒计时重载；脚本另提供显式 `game_revert`）。 | DS `0x12D1D60` 持续在 `14 HostInGame` 运行（`worldState=4`）：校验 `mode==1 && running` 且未禁用重载，依 `0x12F9CB0` 或 `0x12F9C20` 生存谓词调用 `0x12D1F30` 更新 `lost (+0x56749)` 与倒计时 `+0x5674C`；归零输出 `CheckpointLoadInitiated` 调 `0xBCC120/0xBCC240`；Client 保持 `3 ClientInGame` 接收世界重同步。 | **不退出** `HostInGame(14)`、**不触发** `HostEndGame(15)`、**不发送** `CampaignMissionUpdate` 或 `MatchOver`、**不更新** `MatchId` / `GSG`。 | 游戏 TLS 有效、`game+8==1`、`!0xED8AF0()`、全部存活/复活谓词判定失守致 `+0x56749==1` 且 `+0x5674C` 倒数至 `0`。 | 在同一局 `DS 14` 与同一 `GSG/MatchId` 内恢复上一个检查点继续当前任务（`LevelOffset` 随还原状态，**`Won=0`**）。 | NC-004, NC-022 |
| **S11 单一玩家掉线或离场** | `[UNPROVEN]` 队友掉线提示 toast、AI 是否接管或席位清空动画、掉线方重连提示。 | 不需要其余玩家输入；掉线方可能看到断线提示。 | 剩余成员 `PeerCount > 0`：DS 仍在 `14 HostInGame` 运行；DS `0x221ACB0` 更新 `GSG + 0x48` 成员树；注意 `-server -lan`（`0x5844E49==1`）下 `0x221A470` 打印 `"NOT BOOTING ... splitscreen/lan player"` 跳过原生心跳缩容强踢。掉线方客户端在心跳/订阅/连接丢失或 `LostGSGID` 时经 `ClientInGame+89=1` 或 `ClientEndGame+90=1` 转 `5 ClientLeaving`。 | DS 心跳响应更新 `Roster`（`host+72`）；掉线端触发 `LostGSGID` / `GameGrainDead` / `Stop` / `LeaveGameSessionDocument` 清理；**不触发** `CampaignMissionUpdate` 与全队 `EndGame`。 | 场上剩余授权成员 `>= 1` 且连接/仿真未整体中止；掉线方连接超时或会话 stage=`6`。 | 其余玩家继续留在 `DS 14` 游玩；掉线玩家本地退图/离开。是否支持中途热重连回原局 `[UNPROVEN]`。 | NC-003, NC-008, NC-014, NC-016, NC-018 |
| **S12 全体玩家离场及宿主异常终止** | `[UNPROVEN]` 断线对话框、退回大厅还是主菜单画面及等待时间。 | **不需要**。 | 若 DS 仍存活且 `PeerCount==0`：`HostInGame (0x2526460)` 置 `v11=1` → `+80|=4` → `14 → 15`；`HostEndGame::Transition (0x2523640)` 零成员优先分岐：`0x5844E43!=0` (`DS`) 转 `17 HostTeardown`，否则重置 `+80=-1` 转 `12 HostWaitForAllocation`（Campaign 下另清世界 `0x13533C0(0)`）。若宿主进程异常终止，全部进程内 `GSG`/World 立即随地址空间销毁；存活客户端走会话超时/连接丢失 / `"unknownLobbyError"` → `5 ClientLeaving`。 | DS 存活拆毁路径进 `17` 后在 `Enter (0x2554B00)` 发 `SetState(3 ServerShutdown)`；`Update (0x2554E20)` 在零成员（或超时踢人后）调 `GsdkProxy::DoInitiateShutdown/Shutdown` 或设 `0x583E418|=0x10`（`0xBCA2E0`）。 | DS 零玩家（`0x2139DD0==0`）且 `+86==0`；Teardown 须 `+80!=0 && +88!=0 && elapsed(+92)>500`；异常崩毁无需条件即销毁本地对象。 | DS 返回 `12 HostWaitForAllocation`（若 `0x5844E49!=0`）或彻底退出进程；存活客户端各自进 `5 ClientLeaving` 退图清理。 | NC-001, NC-003, NC-008, NC-016, NC-018, NC-025 |

---

## 2. X1 / Forge / DS 三端状态转移模型（任务 B）

### 2.1 状态域与跨端枚举区分

> 注意：Engine 内部多个生命周期、处理器和平台层复用相似整数或相似字节偏移，但**枚举域、所有者与语义完全独立**。下表严禁混读：

| 状态域 | 所属模块与精确位置 | 枚举值 / 偏移语义 | 证据 |
| :--- | :--- | :--- | :--- |
| **Host 生命周期 (`lifecycle`)** | DS `0x6A6A948`（名称表 `0x4ED37D0` 经 `0x208DCD0` 查） | `12`=`HostWaitForAllocation`, `13`=`HostPreGame`, `14`=`HostInGame`, `15`=`HostEndGame`, `16`=`HostStarting`, `17`=`HostTeardown` | NC-001, NC-025 |
| **Client 生命周期** | Forge `0x6418E98` / X1 `0x5BDF7A8` | `1`=`ClientPreGame`, `2`=`ClientStarting`, `3`=`ClientInGame`, `4`=`ClientEndGame`, `5`=`ClientLeaving` | NC-006..008 |
| **`HostEndGame` 处理器局部字段** | 虚表 DS `0x3BC0D10` / Forge `0x3860730` / X1 `0x3251980` | `+80` (`DWORD` teardownReason，初始 `-1`), `+84` (`u8` missionReqInFlight), `+85` (`u8` missionReqProcessed), `+86` (`u8` waitingMatchOver) | NC-002, NC-003, NC-005 |
| **`ClientEndGame` 处理器局部字段** | 虚表 Forge `0x38605A0` / X1 `0x32518E0` | `+72` (`int` entryActivity), `+88` (`u8` endComplete), `+89` (`u8` reportAcked/done), `+90` (`u8` leaveSession), `+91` (`u8` actionInFlight), `+92` (`u8` actionDone), `+96` (`int` retries), `+100` (`u8` sawAuxState4) | NC-006, NC-007 |
| **`ClientInGame` 处理器局部字段** | 虚表 Forge `0x38606E0` / X1 `0x3251C00` | `+88` (`u8` stayingInGame，Enter 置 `1`，结束置 `0`), `+89` (`u8` error/leave，Enter 置 `0`) —— 与 `ClientEndGame` 同偏移不同对象！ | NC-008 |
| **Campaign 游戏世界与结束位** | `world+32`；Game TLS `+0x56749..+0x5675B` | `world+32`: `1`=收尾卸载、`2`=存档恢复等待、`4`=运行中；TLS: `+0x56749` lost、`+0x5674C` revertCount、`+0x56750` endRequested、`+0x56751` endProcessed、`+0x56754` endReason、`+0x56758` game_won、`+0x5675A` advanceRequested、`+0x5675B` terminalRequested | NC-004, NC-022 |
| **PGCR / ExitExperience UI 路由** | Forge `0x6415D98` / X1 `0x4A39C58` | `0`=None, `1..5` 各对应不同模式出口体验，其中 **`4` = Campaign 结算 UI 路由**；另独立于消息 `47` (`1/2/3`) 与 CUI Action (`0..3`) | NC-009..012 |
| **平台会话阶段 (`Stage` vs `HostState`)** | 外层 `GameSessionState` Field `1` (`session+620`)；DS Bond `GameHostState` (`host+5440`) | 外层 `Stage`: `3`=InGame, `4`=PostGame, `6`=Dead, `7`=PreGame；DS `GameHostState`: `0`=Initializing, `2`=MatchOver, `3`=ServerShutdown, `4`=PreGame, `5`=InGame；活动类型域：Host 域 Campaign=`1`, Custom=`3`, Forge=`5`；Client `entryMenuActivity` 域 Custom=`0`, Campaign=`3`, Arena/Warzone=`2/4` | NC-002, NC-013, NC-017 |

---

### 2.2 六大独立状态机完整转移表

#### 状态机 1：DS Host 生命周期（`halo5server.exe`，含三端共同核心边）

| 初始 → 目标 | 完整必要条件 | 触发事件 | 原生读取者与写入者 | 模块及 RVA | 外部平台依赖 | 证据等级 |
| :--- | :--- | :--- | :--- | :--- | :--- | :---: |
| `12 HostWaitForAllocation` → `13 HostPreGame` | handler `+80 == 6` | 分配完成，进入预备 | 读：`0x254EB00` 读 `[a1+80]`；重置计时 `0x2129DD0`；写：排队 `0x212B4C0` | DS `0x254EB00` (`+0x14EB49`) | 平台/本地分配状态写入 `[a1+80]` | `[IDB_VERIFIED]` |
| `12` → `17 HostTeardown` | handler `+80 == 8` | 分配失败或终止 | 读：`0x254EB00` 读 `[a1+80]`；写：`Src=1` 经 `0x212B4C0(...,17,reason=4,&1)` | DS `0x254EB00` (`+0x14EBE6`) | 同上 | `[IDB_VERIFIED]` |
| `13 HostPreGame` → `16 HostStarting` | `+[109]==0 && +[110]!=0` 且 `0x28268D0(mgr, &flag)==1 && flag==0 && +[104]==-1` | Update 完成设置/预缓存/开局条件，启动游戏 | 写：`0x254C6F0` 设 `+110`（`0x2823A60`）或由 `0x2541E30` 触发 `SetState(4)`；读：`0x2541110`；调 `0x212A9B0(mgr,2)`、`0x2626550(sim,0)`、`0x212B4C0(...,16,...)` | DS `0x254C6F0`, `0x2541110`, `0x2541E30` | `MatchSettings` / `CampaignClientState` / 成员准备就绪 | `[IDB_VERIFIED]` |
| `13 HostPreGame` → `17 HostTeardown` | `+[109]!=0` 或 `0x28268D0` 置 `flag!=0` 或 `0x2542DC0` 返回非 `-1`（`v6=2` 超时 300s/hopper 或 shutdown）写 `+104 != -1` | 预备超时、配置失败或平台关服通知 | 写：`0x254C6F0` 写 `+104` / `0x2541110` 写 `+104=1`；读：`0x2541110` 调 `0x212B4C0(...,17,4,&[a1+104])` | DS `0x2542DC0`, `0x254C6F0`, `0x2541110` | GSDK/平台关服、hopper 配置、成员数 | `[IDB_VERIFIED]` |
| `16 HostStarting` → `14 HostInGame` | `+81 == 0 && +80 != 0 && 0x26266D0(sim, 1) != 0` | 成员都在、部署计时完成、`0x2829930==0`、写 `+80=1` | Enter `0x25539C0` 清 `+80/+81=0`、设 Joinability=2；Update `0x2553B40` 检查 `peerCount!=0` 后写 `+80=1`；Transition `0x2553880` 排队 `14` | DS `0x25539C0`, `0x2553B40`, `0x2553880` | 成员连接同步（`0x2829890/930`, `0x214F080`） | `[IDB_VERIFIED]` |
| `16 HostStarting` → `17 HostTeardown` | `+81 != 0`（优先级高于 `+80`） | Enter 部署定时器启动失败，或 Update 检测到 `peerCount == 0` | `0x25539C0` 失败写 `+81=1`；`0x2553B40` 零成员写 `+81=1`；`0x2553880` 排队 `17` | DS `0x25539C0`, `0x2553B40`, `0x2553880` | 无（成员断开即触发） | `[IDB_VERIFIED]` |
| `14 HostInGame` → `14`（S06 子图重载） | `(a1+80)&1==0`、`v11==0`（未触发端局）、`0x12D11D0()==1`、`*(worldPtr+16)==*(a1+96)`、`!0x281C670(mgr)` | 同任务下一子图变更导致世界标识失配 | `0x2526460` 重置 `*(a1+96)=-1; *(a1+80)|=1`；下一拍走 `0x281CC00` (`begin_load_map`) | DS `0x2526460` (`+0x26562..6C`) | **无**（原地切图，不发任何平台请求） | `[IDB_VERIFIED]` |
| `14 HostInGame` → `15 HostEndGame` | `!0xDEDFB0() && (a1+80 & 4)!=0 && 0x2626550(sim, 1)!=0` | 正常通关/abort/仿真结束/致命错/`PeerCount==0` 均经 `0x281C720` 或 `0x2526460` 写 `+80|=4` | 写：`0x2526460`；读/排队：`0x25261B0` 调 `0x212B4C0(...,15,...)`；Exit `0x25263A0` 若中止世界先行置 `world+32=1` | DS `0x2526460`, `0x25261B0`, `0x25263A0` | 无直接门槛（下游 `15` 才与平台交互） | `[IDB_VERIFIED]` |
| `15 HostEndGame` → `13` / `12` / `17` | 见状态机 3 与 **2.3 专节 7 路全表** | 任务更新/MatchOver/abort/零成员 | 读/写：`0x25252B0`, `0x2525E10`, `0x2523640`, `0x2523980`, `0x2523090`, `0x25231E0` | DS 同左；Forge `0x256A7D0/83A0/8060`；X1 `0x2592800/1138/0E84` | 依赖 `GameHostStateUpdate`、`MatchSettings.matchId`、`vt+80 GameId` | `[IDB_VERIFIED]` |
| `17 HostTeardown` → `12` / 进程退出 | `+80!=0 && +88!=0 && elapsed(+92)>500ms` | Enter 发 `SetState(3 ServerShutdown)`；Update 在零成员或网络超时踢出全部 peer 后置 `+80=1` 并调 `GsdkProxy::DoInitiateShutdown/Shutdown`（若 `0x5844E43!=0`） | 写：`0x2554B00` 清锁存、`0x2554E20` 设 `+80=1`（`+88/+92` 异步收尾写者 `[UNPROVEN]`）；Transition `0x25547A0` 若 `byte_5844E49!=0` 排队 `12`，否则调 `0xBCA2E0` 置 `0x583E418|=0x10` | DS `0x2554B00`, `0x2554E20`, `0x25547A0`, `0xBCA2E0` | `SetState(3)` (`ServerShutdown`)；GSDK Shutdown | `[IDB_VERIFIED]` |

#### 状态机 2：客户端 Client 生命周期（`game_Release.exe` / `Halo5Forge.exe`）

| 初始 → 目标 | 完整必要条件 | 触发事件 | 原生读取者与写入者 | 模块及 RVA | 外部平台依赖 | 证据等级 |
| :--- | :--- | :--- | :--- | :--- | :--- | :---: |
| `1 ClientPreGame` → `2 ClientStarting` / `5` | 会话预备就绪且收到连接或开始信号 / 显式离开 | 会话加入、开始游戏或取消加入 | 生命周期经理 X1 `0xA1CEC4` / Forge `0x21E4E20`；显式离开队列：`Forge 0x21E4D40` | X1 `0xA1CEC4`; Forge `0x21E4D40`, `0x21E4E20`, `0x27E4380 -> 0x27E1F10` | 依赖 `GameSessionState` stage=`7` / 订阅 / 加入文档 | `[IDB_VERIFIED]` |
| `3 ClientInGame` → `4 ClientEndGame` | `!transitionBlock && (inGame[+88]==0 || inGame[+89]!=0)` 且 **`inGame[+89] == 0`** | 游戏仿真终止输出真且无断线/致命错 | Enter 置 `+88=1, +89=0`；Update 读结束与就绪（`X1 0x723554 / Forge 0x27C2C20 -> 0x135F170`）清 `+88`；Transition 排队 `4` | X1 `0x812020`, `0x6D8658`, `0x9EA958`; Forge `0x2562220`, `0x2562780`, `0x2561A90` | 无直接退出堵塞（会话断开会走 `+89`） | `[IDB_VERIFIED]` |
| `3 ClientInGame` → `5 ClientLeaving` | `!transitionBlock && (inGame[+88]==0 \|\| inGame[+89]!=0)` 且 **`inGame[+89] != 0`**（或显式 `RequestLeave`） | 仿真中止/致命错、会话断开、登出或主动离场 | Update 置 `+89=1`；Transition `0x2561A90 / 0x9EA958` 排队 `5, reason=3, {1,0,0}`；或 `0x21E4D40` 直排 `5` | X1 `0x6D8658`, `0x9EA958`; Forge `0x2562780`, `0x2561A90`, `0x21E4D40` | 会话丢失 (`LostGSGID`) / 玩家主动离队 | `[IDB_VERIFIED]` |
| `4 ClientEndGame` → `1 ClientPreGame` | `clientEndGame[+88] != 0 && clientEndGame[+90] == 0` | 普通合作客户端：`ScoreAttack()==0 && !host` 立即置 `+88=1`；ScoreAttack：`Action 0` (`+89=1`) 后由 `Update` 置 `+88=1` | 写：Update `0x25AE3A0 / 0x2561330` 置 `+88`；Action `0x25AD5EC / 0x2560120` 写 `+89`；Transition `0x25AD150 / 0x255F9E0` 排 `1, reason=0, null` | X1 `0x25ADC80`, `0x25AE3A0`, `0x25AD5EC`, `0x25AD150`; Forge `0x2560DC0`, `0x2561330`, `0x2560120`, `0x255F9E0` | 非宿主 ScoreAttack 后继续下一任务需 DS → `13` 推送并同步会期 | `[IDB_VERIFIED]` |
| `4 ClientEndGame` → `5 ClientLeaving` | `clientEndGame[+88] != 0 && clientEndGame[+90] != 0` | Action `3 (Quit)` 调 `0x10EB500/0x1DDE280` 间接触发 `Action(0)` (`+89=1 -> +88=1`) 且设 `+90=1`；Action `4` 直设 `+88=+90=1`；或 `activity ∈ {0,1,2,4}` 在模式/会话死亡/超时后置 `+90=1` | 同上，Transition 排 `5, reason=3, {1,1,1}`；`ClientLeaving` 路径 Forge `0x255C1B0 -> 0xAD0630` 执行卸图 | X1 `0x25AD1D0`, `0x25AD5EC`, `0x25AD150`, `0x10EB500`; Forge `0x255FAD0`, `0x2560120`, `0x255F9E0`, `0x255C1B0`, `0x1DDE280` | 会话死亡 (`vt+344 / vt+336`) 或玩家离开 (`5`) 后退图/退会 | `[IDB_VERIFIED]` |

#### 状态机 3：宿主 `HostEndGame` 处理器（内部字段状态机 `+80/+84/+85/+86`）

| 初始阶段 → 目标阶段 | 完整必要条件 | 触发事件 | 读取者与写入者 | 模块及 RVA | 平台依赖 | 证据等级 |
| :--- | :--- | :--- | :--- | :--- | :--- | :---: |
| 未初始化 → `Enter` 初态 | `lifecycle -> 15` | `HostInGame` 退入 `HostEndGame` | `0x25252B0` 写 `+84=0, +85=0, +80=-1, +86=0`，设 Joinability=3；非 Campaign 且 `GameId!=0` 时置 `+86=1` 并建 `60000ms` 延迟任务发 `SetState(2)` | DS `0x25252B0`; Forge `0x2569CF0`; X1 `0x2591BCC` | 非 Campaign 需 `SetState(2)`；Campaign `mode==1` 进入不置 `+86` | `[IDB_VERIFIED]` |
| `+86 == 1` → `+86 == 0` | 非 Campaign `MatchOver` 异步链完成 | 60s 间歇计时完成，发送 `SetState(2)` 回调 | `0x25231E0` 在成功且无 abort 时调 `session->vt+360()`（强制心跳），两路均清 `+86=0` | DS `0x25231E0` | `HostGameSession::SetState(2)` | `[IDB_VERIFIED]` |
| Campaign 等候 → 任务更新在途 (`+84=1`) | `abort==-1 && mode==1 && +84==0 && +85==0`；自动 Next 另需 `0x12CF660()!=0 && !0x12B3470()`；显式请求来自 Msg `47` (`1|2`)；目标 `MissionId != -1` | 自动推进或显式 Next/Repeat 查得有效任务 | `0x2525E10`（自动 Next=1）/ `0x2505BD0 -> 0x208DD30`（显式）→ `0x2523980` 置 `+84=1`、调 `session->vt+312` | DS `0x2525E10`, `0x2523980`, `0x22196A0`; Forge `0x256A7D0`, `0x25683A0` | `GameHostStateUpdate` PUT（Field `11`） | `[IDB_VERIFIED]` |
| `+84=1` → 已处理 (`+85=1`) 或重试 (`+85=0`) | `GameHostStateUpdate` PUT 完成 | ServiceLink PUT 返回 `a2!=0`（成功）或 `a2==0`（失败） | `0x2523090`：两路均清 `+84=0`；`a2!=0` 时日志 `"ForcingImmediateHeartbeat"`、调 `session->vt+360()` 并置 `+85=1`；`a2==0` 时记 `"failed to increment campaign mission nonce!"` 允许重试 | DS `0x2523090` | 平台回执驱动 `+85` 锁存与立即心跳 | `[IDB_VERIFIED]` |
| 等候/动作 → 终章或显式 `MatchOver` (`+80=0, +85=1`) | `+84==0 && +85==0` 且（`Next` 得 `-1` 或收到动作 `3`） | 最终任务完赛或用户要求彻底结束 | `0x2523980` 调 `SetState(2)`、写 `+85=1`、`+80=0`，日志 `"MoveToTeardown_endGameCampaignMission"` | DS `0x2523980` (`+0x239F3..A94`) | `HostGameSession::SetState(2)` | `[IDB_VERIFIED]` |
| 任意 → `Abort` 拆毁 (`+80=reason`) | `0x2523BB0` 中 `session->vt+120() != 0`；或 Custom/Forge (`mode 3|5`) 计时 `>0x1388 (5000ms)` | 会话中止/网络错误或 Custom/Forge 超时 | `0x2523BB0` 读 `vt+144` 原因写 `+80`；`0x2525E10` `>5s` 写 `+80=0`；`0x2523640` 见 `+80!=-1` 转 `17` | DS `0x2523BB0`, `0x2525E10`, `0x2523640` | 会话中止回调原因 | `[IDB_VERIFIED]` |

#### 状态机 4：Campaign 游戏世界生命周期（`world+32` 与 Game TLS 完赛/检查点状态）

| 初始 → 目标 | 完整必要条件 | 触发事件 | 读取者与写入者 | 模块及 RVA | 外部平台依赖 | 证据等级 |
| :--- | :--- | :--- | :--- | :--- | :--- | :---: |
| `world=2` (等待) → `world=4` (运行) | `0x208E060() == -1`（无挂起合作存档下载恢复） | 存档下载与 `0x12D2E20` 选项校对完成并恢复世界 | `0x2153E80 (@ 0x2153EB0)` 读 `0x208E060()`；`0xE2EB10` 恢复并将待载槽置 `-1` | DS `0x2153E80`, `0x208E060`, `0x12D2E20`, `0xE2EB10` | 读档期依赖 TMS 存档文件 `GET` 成功 | `[IDB_VERIFIED]` |
| `world=4` → 检查点重载（保持 `4` / `14`） | `game+8==1 && running && !0xED8AF0()`；全灭谓词 `0x12F9CB0/9C20` 触发 `lost(+0x56749)=1` 且 `+0x5674C` 减至 `0` | 团队全部阵亡（或 `game_revert` 脚本 `0x1129999 -> 0xBCC3E0`） | DS `0x12D1D60` → `0x12D1F30` 写 `+0x56749/+0x5674C`，零计时输出 `"CheckpointLoadInitiated"` 调 `0xBCC120/0xBCC240` | DS `0x12D1D60`, `0x12D1F30`, `0xBCC120/240` | 无（使用本地/已载内存快照回档） | `[IDB_VERIFIED]` |
| 运行 → 同任务子图切换（`+0x5675A=1`） | 脚本调用结束流程且当前任务存在下一子图（`nextSubmap != -1`） | 单关内过场/分图跃迁 | Forge `0x142D480` 见 `0xAD78E0 != -1` 调 `0x135F760` 写 `+0x5675A=1`（DS 对应 `0x12CFCC0`，X1 `0x21D8E86`） | Forge `0x142D480`, `0x135F760`; DS `0x12CFCC0`; X1 `0x21D8E86` | 无（不写 `terminalRequested`，不触发 `game_won_ready`） | `[IDB_VERIFIED]` |
| 运行 → 战役终图通关（`+0x56758=1`） | `0x12D11D0()!=0 && tls[354128]==0 && game+8==1 && oldLifecycle!=2` | HaloScript 调用 `game_won` | 写 `+0x56758=1` 后尾跳 `game_end(5)`（置 `+0x56750=1, +0x56751=0, reason=5`，清 `+0x5675A/+0x5675B=0`）；末子图时发 NetMsg `49` 并记录本地完成 | DS `0x12D4490 -> 0x12CFD00`; Forge `0x1363FE0 -> 0x135F7C0`; X1 `0x2159FF8 -> 0x2159380` | 无（本地游戏状态机） | `[IDB_VERIFIED]` |
| `world=4` → `world=1`（收尾）& 标志复位 | `0x25263A0` (`HostInGame::Exit`) 在匹配 `world` 且仿真中止条件下；新图载入调 `game_initialize_for_new_map` | 退出 `HostInGame` 或卸载/初始化新地图 | `0x25263A0` → `0x2099D60 → 0x20993C0 → 0x2151740` 写 `world+32=1`；DS `0x12CFBF0`（`0x2098D8A` 调）与 `0x12D0D20` 清 `+0x56758` 与结束位 | DS `0x25263A0`, `0x12CFBF0`, `0x12D0D20`; Forge `0x135F6C0`, `0x1360740` | 无 | `[IDB_VERIFIED]` |

#### 状态机 5：PGCR / `ExitExperience` 生命周期（报告取回 + UI 路由 `0x6415D98` / `0x4A39C58` + 用户动作）

| 初始 → 目标 | 完整必要条件 | 触发事件 | 原生读取者与写入者 | 模块及 RVA | 平台依赖 | 证据等级 |
| :--- | :--- | :--- | :--- | :--- | :--- | :---: |
| 空闲 → 异步取 ExitExperience 报告 | `endRequested==0` 且（`game+8!=1` 或 `ScoreAttack() && nextSubmap==-1 && !suppress`），下游 `activity != -1 && != 1 && MatchId != 0` | `game_end(5)` 首入触发 | `RequestExitExperience`（X1 `0x2158F80`, Forge `0x135EC30`）置请求并挂 `0x2160C6C` / `0x135A410`；结果更新 `X1 0xFEB930` 按 `case 3` 配 `0x1A0` 数据源 | X1 `0x2159380`, `0x2158F80`, `0xFEB930`; Forge `0x135F7C0`, `0x135EC30` | HTTP/ServiceLink 拉取 ExitExperience 报表 | `[IDB_VERIFIED]` |
| UI `0` → `4` (`campaign_carnage` PGCR 派发) | `ClientEndGame::Enter` 下 `(activity!=3 \|\| ScoreAttack()) && activity!=1 && globalUiEnabled && !suppress`，且 `provider->vt+112()==4` | 进入 `ClientEndGame(4)` 且渐隐淡出后派发窗口 | 写：`Forge 0x1DDECA0 (@0x1DDEDE5)` / `X1 0x10EBE10 (@0x10EBF55)` 将 UI 状态置 `4`；仅当 `configuredEventId != -1` (`dword_6415D68` / `dword_4A39C28`) 才派发窗口事件 | X1 `0x25ADC80`, `0x10EBE10`; Forge `0x2560DC0`, `0x1DDECA0` | `provider->vt+112()` 依赖当前活动及数据就绪 | `[IDB_VERIFIED]` |
| UI `4` 保持（Score Attack 等候） | `ClientEndGame::Update` 下 `activity==3 && ScoreAttack()`，且尚未触发离开/重开/退厅解锁 | 等待用户按 PGCR 控件（宿主亦因 `ScoreAttack()` 停在 `WaitingForMissionAdvance`） | `0x25AE3A0 / 0x2561330` 置 `v4=1`，每拍同步 **`+88 = +89`**（`+89` 初始为 `0`） | X1 `0x25AE3A0`; Forge `0x2561330` | 无（等待本地 UI 输入或宿主/会话改变） | `[IDB_VERIFIED]` |
| UI `4` → 发起 Repeat/Next（`1/2`） | UI 资格谓词真（`X1 0xA136E4 / Forge 0x252483B0`）；非宿主客户端在会话 `4..7` 且网络通 | 点击 Repeat (`1`) 或 Next (`2`) | 客户端 `0x25AD1D0 / 0x255FAD0` 互换 `1<->2` 后发送 **NetMsg `47`**；Host 执行 `EndCampaignMission(1\|2)` 发任务更新 PUT；注意**客户端仅发 Msg `47` 并不自清 `UI=4` 或置 `+88`** | X1 `0x1254500/490`, `0x25AD1D0`, `0x251E66C`; Forge `0x1F559E0/970`, `0x255FAD0`, `0x2519BE0` | 依赖宿主收 Msg `47` → 任务 PUT → 平台 `GameSessionState` 更新推新会期 | `[IDB_VERIFIED]` |
| UI `4` → `0` 关闭并离场/回预备 | Action `0` (`LeaveExitExperience`) 置 `+89=1`；或 Action `3` (`QuitToMenu` on non-host) 调 `0x10EB500/0x1DDE280` 关窗并置 `UI=0`、调 `vt+72(0)` 设 `+89=1` 及设 `+90=1` | 用户点击 Leave 或 Quit，或 `0x1DDE280` 退出清理 | `0x10EB500 / 0x1DDE280` 清 UI 状态到 `0` 并调 `ClientEndGame::Action(0)` 置 `+89=1`；`Update` 解锁 `+88=1`，`Transition` 转 `1` 或 `5` | X1 `0x10EB500`, `0x25AD5EC`, `0x25AD150`; Forge `0x1DDE280`, `0x2560120`, `0x255F9E0` | Quit 时发退出通知；若会话死亡则在 Update 超时后直弹出错弹窗或转 `5` | `[IDB_VERIFIED]` |

#### 状态机 6：`GameSession` 平台状态与订阅生命周期（Forge Connect/Session + DS HostGameSession）

| 初始 → 目标 | 完整必要条件 | 触发事件 | 原生读取者与写入者 | 模块及 RVA | 外部平台依赖 | 证据等级 |
| :--- | :--- | :--- | :--- | :--- | :--- | :---: |
| 未连接 → 建立 `Listen` 订阅 | Lobby `Starting` 下发非零 `GameId` | `0x25ED1C0` 存 GUID 至 `+572`，`0x25E6110 -> 0x25EC650` 自增 `owner+36` (`epoch`) 并调 Dispatcher `vt+0x60 (method=2)` | Forge `0x25ED1C0`, `0x25EC650`; 本地转发器 `vt+0x60` | Forge `0x25ED1C0`, `0x25EC650`, `0x25EC3A0` | `Lobby_GameConnection` 订阅管道 | `[IDB_VERIFIED]` |
| 订阅快照 → `stage=7` (`PreGame`) 预备 | 类型精确 `"GameSessionState"`、Bond 解码成功、`+1050==0`、`(+1224==0 \|\| +1224==doc[+168])` | 收到订阅推送快照（或 `0x27E1F10` 轮询触发） | `0x27E4890 -> 0x27E4380` 写 `+1056`、`+620=stage`、`+624=ref`；`0x27E1F10` 验 `stage==7 && +569==0 && +640!=0 && +1200!=0 && activity∈{3,5} && vt+536==3` 调 `vt+304` | Forge `0x27E4890`, `0x27E4380`, `0x27E1F10` | 依赖平台送达含有效 `SessionReference` 与 `MatchSettings` 的 `GameSessionState` | `[IDB_VERIFIED]` |
| `stage=3 (InGame)` → `stage=4 (PostGame)` | 前一阶段 `+620 == 3` 且来包 `doc.stage == 4` | 对局进入 PostGame 平台阶段 | `0x27E4380` 调 `0x6835D0`、置 **`session[+1236] = 1`**（postgame 锁存）、发 `MatchOverMovingToTransition`；更新 `+620=4` | Forge `0x27E4380` (`+0x1446E..5EE`) | 平台下发 `GameSessionState(stage=4)` | `[IDB_VERIFIED]` |
| 任意 → `stage=6 (Dead)` / 退订关闭 | `doc.stage == 6` 或 `closeHolder` (`0x25EFEB0`) 或 `LostGSGID` (`0x27D2CE0`) 或 `Stop` (`0x25ED660`) | 游戏 Grain 消亡、平台关闭订阅或大厅不再指向此 `GameId` | `0x27E4380` 见 `stage==6` 发 `"GameGrainDead"`、调 `vt+40` 及 `0x1C06F00(1)`；`0x25ED660` 满足 `+32==0 && +33!=0` 调 `vt+104 (Stop)` | Forge `0x27E4380`, `0x25EFEB0`, `0x25ED660`, `0x27D2CE0` | 平台关闭连接或大厅移除 GrainId | `[IDB_VERIFIED]` |
| DS `HostGameSession`: `InGame(5)` → `MatchOver(2)` / 新轮 `MatchId` | 非终章：收到有效 `CampaignMissionUpdate` 回执及不同 `MatchId` (`0x221ACB0 -> 0x221CEF0 -> 0x221B030`)；终章/MatchOver：`SetState(2)`；Teardown：`SetState(3)` | 宿主任务换代、终章结束或拆毁 | `0x22196A0` (验 `host+5296==1 && host+5440==5`), `0x221ACB0`, `0x2214B40`, `0x2219CE0`, `0x2129080` | DS `0x22196A0`, `0x221ACB0`, `0x2216390`, `0x2219CE0`, `0x2129080` | `GameHostStateUpdate`, `GameHostHeartbeatResponse`, `SessionDetails` (`MatchSettings`) | `[IDB_VERIFIED]` |

---

### 2.3 Task B 重点专项核实结论

1. **`HostEndGame (15)` 的全部退出与滞留分支（DS `0x2523640` / Forge `0x2568060` / X1 `0x2590E84` 按代码执行优先级，[IDB_VERIFIED]）**：
   - 分支 ① **`+86 != 0`**：保持 `15`（等待进入时构造的 `MatchOver` `60000ms` 异步任务回调 `0x25231E0` 清 `+86`）。
   - 分支 ② **`+86 == 0 && 成员数 == 0 && 全局位 != 0`（DS `0x5844E43` / Forge `0x50B48CB` / X1 `0x61B9F44`）**：若 `IsCampaign()` 调 `0x13533C0(0)`，日志 `"MoveToTeardown_endGameTransitionZeroPlayer"`，排队 **`17 HostTeardown`**。
   - 分支 ③ **`+86 == 0 && 成员数 == 0 && 全局位 == 0`**：重置 `+80 = -1`，若 `IsCampaign()` 调 `0x13533C0(0)`，排队 **`12 HostWaitForAllocation`**（客户端/listen-host 本地回退路径）。
   - 分支 ④ **`+86 == 0 && 成员数 > 0 && session->vt+80() 返回全零 GameId`**：跳过 `+80` 拆毁原因与 `vt+152()` MatchId 门槛，直接排队 **`13 HostPreGame`**。
   - 分支 ⑤ **`+86 == 0 && 成员数 > 0 && vt+80() 非零 && +80 != -1`**：带 4 字节原因码（终章/显式 MatchOver 置 `0`，或 abort 原因）日志 `"MoveToTeardown_engameTransitionNeedTeardown"`，排队 **`17 HostTeardown`**。
   - 分支 ⑥ **`+86 == 0 && 成员数 > 0 && vt+80() 非零 && +80 == -1 && session->vt+152() == 0`**：滞留 `15`，每秒记一次 `"WaitingForMatchId"`（DS `vt+152 = 0x2219CE0`，比较当前设置中的非零 `*(host+5224)` 与 `+5592`）。
   - 分支 ⑦ **`+86 == 0 && 成员数 > 0 && vt+80() 非零 && +80 == -1 && session->vt+152() == 1`**：排队 **`13 HostPreGame`**（进入新任务/重开预备，且不销毁当前 `GSG`）。
2. **客户端 `4 → 1` 与 `4 → 5` 的真实分流条件（[IDB_VERIFIED]）**：
   - 唯一由 `ClientEndGame::Transition`（X1 `0x25AD150` / Forge `0x255F9E0`）直接裁决：必须先有 **`+88 != 0`**；再看 **`+90`**：`+90 == 0` 排 **`1 (ClientPreGame)`**（reason=`0`, src=`null`），`+90 != 0` 排 **`5 (ClientLeaving)`**（reason=`3`, src=`{1,1,1}`）。
   - 正常合作客机下 `ClientEndGame::Update` 对 `activity == 3 && !ScoreAttack()` 直置 `+88=1`（`+90` 保持 `0`），直接 **`4 → 1`**；
   - ScoreAttack 玩家若点 `"QuitToMenu"`（Action `3`），虽然 `CampaignEndGameAction` 仅置 `+90=1`，但它同路调用 **`0x10EB500` / `0x1DDE280`**，后者先清 PGCR UI 状态到 `0`，再回调 **`ClientEndGame::vt+72(0)` 置 `+89=1`**，令下一帧 Update 自动写 `+88=+89=1`，从而精准汇入 **`4 → 5`**。
3. **关键字段重置边界对比（[IDB_VERIFIED]）**：
   - `game_won (+0x56758)`：全 DS 仅 `0x12D4490` 写 `1`（且仅在 `tls[354128]==0` 首次 `game_won` 时写入，与子图是否为末图无关；进一步核对 DS `0x12D4490` 与 X1 `0x2159FF8` 可知：两者仅在 `sub_140F06F70 / sub_140811838 == -1` 时发 NetMsg `49` 并记录存档完成，而 **`+354136 (+0x56758) = 1` 在非末子图同样会被 `game_won` 设置**并进入 `game_end(5)`；该标志仅在 `0x12CFBF0 game_dispose` 与 `0x12D0D20 game_initialize_for_new_map` 中清 `0`）；
   - `endRequested (+0x56750)` / `endProcessed (+0x56751)` / `terminalRequested (+0x5675B)` / `advanceRequested (+0x5675A)`：每次进入 `game_end(5)` 首入将 `requested=1, processed=0, advanceRequested=0, terminalRequested=0`；`processed/terminal` 由世界收尾流程写 `1`（供 `0x12CF660/0x135F170/0x21592A8` 检测），`advanceRequested` 仅由子图切换点（`Forge 0x142D480 -> 0x135F760` / `DS 0x12CFCC0` / `X1 0x21D8E86`）写 `1` 而不参与完赛三件套；全字段在 `game_dispose` / `new_map` 重置为 `0`。
   - `HostEndGame +80/+84/+85/+86`：在 `Enter`（`0x25252B0`）统一清零 `+84/+85/+86` 并置 `+80=-1`；`ClientEndGame +88/+89/+90/+91/+92/+96/+100`：在 `Enter`（`0x25ADC80/0x2560DC0`）清零（`+89` 仅在 `activity!=1 && (activity!=3 || ScoreAttack())` 时清 `0`）。
4. **任务内子图切换（`S06`）vs 任务完成（`S01/S02/S08`）的本质差异（[IDB_VERIFIED]）**：
   - `S06` 在 DS `HostInGame::Update (0x2526460)` 内通过世界标识不一致直接清 `*(a1+96)=-1; *(a1+80)|=1` 并经 `0x281CC00` 原地切图，**不离开 `14`**、不经过 `15 HostEndGame`、不发 NetMsg `49`、不调用 `IncrementCampaignMissionNonce`、不更换 `MatchId`；在 Forge/X1 客户端亦走 `advanceRequested` 而非 `terminalRequested`，`ScoreAttack && nextSubmap == -1` 亦拦住 `S06` 误弹 PGCR。
5. **非终章、终章、早退与零成员路径的本质区别（[IDB_VERIFIED]）**：
   - 非终章正常完赛：DS `game_won=1` → `15` → `EndCampaignMission(1|2)` 得到有效下关 ID → 发 `GameHostStateUpdate(Field 11)` → `+85=1` + 心跳 → 等新 `MatchId` → `13 HostPreGame`；
   - 终章正常完赛：DS `game_won=1` → `15` → `EndCampaignMission` 求得 `-1` → 发 `SetState(2) MatchOver`、`+80=0` → 有成员时走 `15 → 17`；
   - 早退 / abort：DS `game_won=0`，由 `HostInGame` 或 `ShouldAbortGame` 带原因走 `15 → 17`（若有剩余成员在场且未 abort，单人早退仅退出该客机而不离开 DS `14`）；
   - 零成员：DS `14` 见 `PeerCount==0` 强制 `+80|=4 -> 15`，并在 `15` 优先忽略 `GameId`/`MatchId` 直接按 `0x5844E43` 转 `17 HostTeardown` 或 `12`（Campaign 下并清世界状态）。

---

### 2.4 状态机核心证据卡（`NC-001`..`NC-008`、`NC-025`、`NC-026`）

#### NC-001 `[IDB_VERIFIED]` 宿主 `HostInGame`、`HostPreGame` 与世界写序

- **事实陈述**：DS `HostInGame::Update` 负责常规结束、零成员兜底、子图原地重载与致命错撤会；`HostInGame::Transition` 经 `0x212B4C0` 排队 `15`；`HostPreGame::Transition` 决定进 `16 HostStarting` 或因错误/超时退回 `17`。
- **模块与 RVA**：DS `0x2526460` (`HostInGame::Update`)、`0x25261B0` (`HostInGame::Transition`)、`0x25263A0` (`HostInGame::Exit`)、`0x254C6F0` (`HostPreGame::Update`)、`0x2541110` (`HostPreGame::Transition`)、`0x2541E30` (`HostPreGame` 自动/MatchId 核对)。
- **关键反编译摘录（DS `0x2526460`, `0x25261B0`, `0x2541110`）**：

```c
// DS HostInGame::Update @ 0x2526460 (VA 0x142526460)
sub_14281C720(v3, *(a1 + 96), a1 + 84, &v11); /*0x14252650b*/
if ( *(_DWORD *)(sub_14213D970(v3) + 64) == 0 ) /*0x14252651c*/ // PeerCount == 0
{
  v11 = 1; /*0x14252651e*/
  if ( sub_1412D1770() ) sub_1413533C0(0); /*0x14252652a*/
}
if ( v11 != 0 )
  *(_BYTE *)(a1 + 80) |= 4u; /*0x14252653a*/
else if ( sub_1412D11D0() && *(_QWORD *)(sub_1412D2D90() + 16) == *(_QWORD *)(a1 + 96) && !sub_14281C670(v3) ) /*0x142526562*/
{
  *(_QWORD *)(a1 + 96) = -1; /*0x142526564*/   // S06 子图原地切换，保持 lifecycle 14
  *(_BYTE *)(a1 + 80) |= 1u; /*0x14252656c*/
}

// DS HostInGame::Transition @ 0x25261B0 (VA 0x1425261B0)
if ( sub_140DEDFB0() != 0 ) return 0; /*0x1425261d8*/
if ( (*(_BYTE *)(a1 + 80) & 4) == 0 ) return 0; /*0x1425261de*/
v4 = sub_14213D9F0(v3);
if ( sub_142626550(v4, 1) == 0 ) return 0; /*0x1425261f4*/
sub_14212B4C0(v2, 15, sub_1421498C0(v3), 0, nullptr); /*0x142526214*/

// DS HostPreGame::Transition @ 0x2541110 (VA 0x142541110)
if ( *(_BYTE *)(a1 + 109) != 0 ) { *(_DWORD *)(a1 + 104) = 1; v2 = 1; } /*0x142541142*/
else if ( *(_BYTE *)(a1 + 110) != 0 ) /*0x142541153*/
{
  v7 = sub_1428268D0(v3, &v21); /*0x142541161*/
  if ( v21 != 0 ) *(_DWORD *)(a1 + 104) = 1; /*0x14254116c*/
  else if ( v7 == 1 ) { sub_14212B4C0(v5, 16, v9, 0, nullptr); } /*0x1425411b2*/
}
if ( *(_DWORD *)(a1 + 104) != -1 )
  sub_14212B4C0(v5, 17, v19, 4, (void *)(a1 + 104)); /*0x142541305*/
```

- **字段读写者**：`+80 bit2` 由 `0x2526460` 写、`0x25261B0` 读；`world+32` 在旧 Exit `0x25263A0` 若世界中止可先行被 `0x2099D60 -> 0x20993C0 -> 0x2151740` 写 `1`（导致跨线程可能观测 `(14, 1)`）。来源 MA §2、§4 与本轮反编译。

#### NC-002 `[IDB_VERIFIED]` `HostEndGame` 进入、等待与自动推进分支

- **事实陈述**：进入 `HostEndGame` 时重置处理器锁存并将 Joinability 设 `3`；Campaign (`activity==1`) 跳过 60s 非战役 `MatchOver` 等待，随后 `Update` 先查 abort，再查游戏三位就绪与 `!ScoreAttack()` 以决定自推 `Next` 还是滞留 `WaitingForMissionAdvance`。
- **模块与 RVA**：DS `0x25252B0` (`Enter`)、`0x2525E10` (`Update`)、`0x2523BB0` (`ShouldAbortGame`)、`0x25231E0` (非战役 MatchOver 回调)；Forge `0x2569CF0` / `0x256A7D0`；X1 `0x2591BCC` / `0x2592800`。
- **关键反编译摘录（DS `0x25252B0`、`0x2525E10`）**：

```c
// DS HostEndGame::Enter @ 0x25252B0 (VA 0x1425252B0)
*(_WORD *)(a1 + 84) = 0; /*0x1425252f0*/   // +84=0, +85=0
*(_DWORD *)(a1 + 80) = -1; /*0x1425252f9*/
*(_BYTE *)(a1 + 86) = 0; /*0x1425252fc*/
sub_14212A9B0(*(_QWORD *)(a1 + 48), 3); /*0x142525307*/
if ( *v4 != 0 || v4[1] != 0 ) // session->vt+80 GameId != 0
{
  v8 = (vt+48() == 1); // v8 == IsCampaignMode
  if ( !v8 ) {
    *(_BYTE *)(a1 + 86) = 1; /*0x1425253b3*/
    sub_142521C20(sub_14326F320(60000), ...); /*0x14252541c*/ // +86 阻塞到 60s 回调 0x25231E0
  }
}

// DS HostEndGame::Update @ 0x2525E10 (VA 0x142525E10)
v4 = sub_142523BB0(a1); /*0x142525e3d*/
if ( v4 == -1 ) {
  v11 = session->vt+48(); /*0x142525eee*/
  if ( v11 == 1 ) { // Campaign
    if ( !sub_1412CF660(0) || sub_1412B3470() ) { /*0x142525ff9*/
      // 每 1000ms 日志 "WaitingForMissionAdvance"
    } else {
      v22 = 1; sub_142523980(a1, &v22, v16); /*0x14252600b*/ // 自动 Next=1
    }
  } else if ( v11 == 3 || v11 == 5 ) {
    if ( sub_1421A8260(*(a1 + 12)) > 0x1388 ) *(_DWORD *)(a1 + 80) = 0; /*0x142525fdd*/
  }
} else {
  *(_DWORD *)(a1 + 80) = v4; /*0x142525ec9*/ // log "MoveToTeardown_endGameAbort"
}
```

- **适用限制**：DS 端不存在本地 CUI，Score Attack 显式推进须经网络/显式入口进入 `0x2505BD0 -> 0x208DD30 -> 0x2523980`。

#### NC-003 `[IDB_VERIFIED]` `HostEndGame::Transition` 7 路全分支与 `vt+80`/`vt+152` 实底

- **事实陈述**：`HostEndGame::Transition` 严格依次检验 `+86`、成员数、零成员全局配置位、`session->vt+80`（读取 `HostGameSession+56` 16B `GameId`）、`+80` 拆毁原因、与 `session->vt+152`（比较当前非零 `MatchId` 与 `+5592` 已接受基准值）。
- **模块与 RVA**：DS `0x2523640`（`vt[5]` of `0x3BC0D10`）、`0x22192A0` (`vt+80`)、`0x2219CE0` (`vt+152`)；Forge `0x2568060` (`0x3860738`)；X1 `0x2590E84` (`0x3251988`)。
- **关键反编译摘录（DS `0x2523640` & `0x22192A0` & `0x2219CE0`）**：

```c
// DS HostEndGame::Transition @ 0x2523640 (VA 0x142523640)
if ( *(_BYTE *)(a1 + 86) != 0 ) return 0; /*0x142523676*/
if ( sub_142139DD0(v3) == 0 ) /*0x142523694*/ // 零成员
{
  v7 = byte_145844E43 ? 17 : 12; /*0x14252369c..6ed*/ // "MoveToTeardown_endGameTransitionZeroPlayer"
  if ( !byte_145844E43 ) *(_DWORD *)(a1 + 80) = -1; /*0x1425236f5*/
  if ( sub_1412D1770() ) sub_1413533C0(0); /*0x142523708*/
}
else
{
  v10 = session->vt+80(&v34); // DS 0x22192A0 复制 *(host+56) GameId16
  v14 = (*v10 == 0 && v10[1] == 0); /*0x142523734..51*/
  if ( !v14 )
  {
    if ( *(_DWORD *)(a1 + 80) != -1 ) { v7 = 17; goto LABEL_32; } /*0x142523799*/ // MoveToTeardown_engameTransitionNeedTeardown
    v19 = session->vt+152(); /*0x14252380d*/ // DS 0x2219CE0
    if ( v19 == 0 ) { /* 每 1000ms 日志 "WaitingForMatchId" */ return 0; } /*0x1425238e5*/
  }
  v7 = 13; /*0x142523846*/
}

// DS HostGameSession::IsNewMatchId @ 0x2219CE0 (VA 0x142219CE0)
v1 = *(__int128 **)(a1 + 5224); /*0x142219cf3*/
v2 = (v1 != nullptr) ? *v1 : xmmword_144141E40; // zeroGuid
return v2 != 0 && *(_OWORD *)(a1 + 5592) != v2; /*0x142219d3e*/
```

- **注意事项**：`vt+80` 读本地 `HostGameSession+56` 的 16B `GameId`，不是 Xbox `MultiplayerSessionReference`；零成员优先于有效 `GameId` 判定。

#### NC-004 `[IDB_VERIFIED]` Campaign 游戏世界完赛与结束标志及重置边界

- **事实陈述**：`game_won` 为全引擎唯一将 `game+0x56758` 置 `1` 的函数；`game_end(5)` 将 `requested(+0x56750)=1`、`processed(+0x56751)=0`、`reason(+0x56754)=5` 并清 `advance/terminal=0`。`game_won_ready` (`DS 0x12CF660` / `Forge 0x135F170` / `X1 0x21592A8`) 仅要求 `requested && processed && terminal`，不读 `game_won` 与 `advanceRequested`。
- **模块与 RVA**：DS `0x12D4490` (`game_won`)、`0x12CFD00` (`game_end`)、`0x12CF660` (`game_won_ready`)、`0x12CFBF0` (`dispose`)、`0x12D0D20` (`new_map`)；Forge `0x1363FE0`、`0x135F7C0`、`0x135F170`、`0x142D480`、`0x135F760/790`；X1 `0x2159FF8`、`0x2159380`、`0x21592A8`。
- **关键反编译摘录（DS `0x12D4490`, `0x12CFD00`, `0x12CF660`）**：

```c
// DS game_won @ 0x12D4490 (VA 0x1412D4490)
if ( sub_140BC2650(...) == 0 && sub_1412D11D0() ) {
  result = TlsGetValue(dword_146618120); /*0x1412d44b4*/
  if ( result[354128] == 0 ) { // endRequested == 0
    if ( Value[2] == 1 ) { // Campaign
      if ( sub_1421287F0(sub_14208D620()) == 2 ) return log("game_won is not supported in the old lifecycle...");
      if ( sub_140F06F70(Value[55310], Value[55311]) == -1 ) // 末子图才发 NetMsg 49
        sub_14213A320(v10, 1, Value[55310], DifficultyLevel, v18, v17); /*0x1412d45a4*/
    }
    *((_BYTE *)TlsGetValue(dword_146618120) + 354136) = 1; /*0x1412d45c9*/ // game+0x56758 = 1
    return sub_1412CFD00(5); /*0x1412d45d9*/
  }
}

// DS game_end @ 0x12CFD00 (VA 0x1412CFD00) & game_won_ready @ 0x12CF660
// 0x12CFD82..CD: [354128]=1, [354129]=0, [88533*4=354132]=a1, [354138]=0, [354139]=0
// 0x12CF6A5: return [354128]!=0 && [354129]!=0 && [354139]!=0;
```

- **边界与局限**：三端均在 `endRequested==0` 首入保护下锁存；DS 与 Forge 的清零点涵盖释放与新地图初始化，X1 另见同款首入重置。

#### NC-005 `[IDB_VERIFIED]` `HostEndGame::EndCampaignMission` 任务请求与终章 `MatchOver`

- **事实陈述**：三端 `EndCampaignMission` 首先核对 `+85 || +84`，若 `*a2==1` 查下一可玩任务、`*a2==2` 取当前任务；若结果 `-1` 或收到动作 `3` 则调用 `SetState(2)` 并发 `+85=1/+80=0`；有效任务置 `+84=1` 并调 `session->vt+312`。
- **模块与 RVA**：DS `0x2523980`、`0x2523090`；Forge `0x25683A0`、`0x25669F0`；X1 `0x2591138`、`0x259028C`。
- **关键反编译摘录（DS `0x2523980` & `0x2523090`）**：

```c
// DS HostEndGame::EndCampaignMission @ 0x2523980 (VA 0x142523980)
if ( *(_BYTE *)(a1 + 85) != 0 || *(_BYTE *)(a1 + 84) != 0 ) return result; /*0x1425239af*/
v27 = -1;
if ( *a2 == 1 )      v7 = sub_140F074B0(*(v6 + 221232)); /*0x1425239de*/ // Next
else if ( *a2 == 2 ) v7 = *(_DWORD *)(v6 + 221232); /*0x1425239d0*/       // Repeat
if ( (*a2 != 1 && *a2 != 2) || v7 == -1 ) {
  sub_142129080(*(_QWORD *)(a1 + 48), v18, 2u, 0, 1); /*0x1425239f3*/     // SetState(2) MatchOver
  *(_BYTE *)(a1 + 85) = 1; *(_DWORD *)(a1 + 80) = 0; /*0x142523a41..8d*/
  return result;
}
*(_BYTE *)(a1 + 84) = 1; /*0x142523a99*/
v14 = session->vt+312(v22, &v27); /*0x142523ac7*/ // DS 0x22196A0
sub_142521CE0(v14, v20, &a1); /*0x142523ae6*/

// Continuation @ 0x2523090 (VA 0x142523090)
if ( a2 != 0 ) {
  // 日志 "ForcingImmediateHeartbeat"
  session->vt+360(); /*0x14252314f*/
  *(_BYTE *)(*a1 + 85) = 1; /*0x14252318d*/
} else {
  // 日志 "failed to increment campaign mission nonce!"
}
*(_BYTE *)(*a1 + 84) = 0; /*0x1425231bd*/
```

- **注意事项**：本函本身不读 `vt+152()`；若新 `MatchSettings` 已先到达而 `+84/+85` 状态尚在流转，最终走向按 `Transition` 实时状态裁决。

#### NC-006 `[IDB_VERIFIED]` 客户端 `ClientEndGame::Enter` 与逐拍 `Update`

- **事实陈述**：`ClientEndGame::Enter` 初始化 `+88/+90/+91/+92/+96/+100=0`；仅在 `(activity!=3 || ScoreAttack()) && activity!=1` 清 `+89=0` 并执行屏幕淡出和 UI 派发；`Update` 按 `entryActivity` 分 6 路裁定 `+88` 与 `+90`。
- **模块与 RVA**：X1 `0x25ADC80` (`Enter`)、`0x25AE3A0` (`Update`)；Forge `0x2560DC0` (`Enter`)、`0x2561330` (`Update`)。
- **关键反编译摘录（X1 `0x25ADC80` & `0x25AE3A0`）**：

```c
// X1 ClientEndGame::Enter @ 0x25ADC80 (VA 0x1425ADC80)
*(_WORD *)(a1 + 91) = 0; *(_BYTE *)(a1 + 88) = 0; *(_BYTE *)(a1 + 90) = 0;
*(_DWORD *)(a1 + 96) = 0; *(_BYTE *)(a1 + 100) = 0;
v4 = (dword_145BE1228 == 2) ? 0 : *(_DWORD *)(a2 + 72);
*(_DWORD *)(a1 + 72) = v4; /*0x1425adcc0*/
if ( *(_DWORD *)(a1 + 72) != 3 || sub_1407FE7C4() ) { /*0x1425add44*/
  if ( *(_DWORD *)(a1 + 72) != 1 ) {
    *(_BYTE *)(a1 + 89) = 0; /*0x1425add4c*/
    if ( byte_143D13465 && !(_BYTE)word_144EDAC8C ) {
      sub_14084ABAC(..., 0); /*0x1425add71*/
      sub_1410EBE10(); /*0x1425add76*/
    }
  }
  sub_14226E9A0(); /*0x1425add7b*/
}

// X1 ClientEndGame::Update @ 0x25AE3A0 (VA 0x1425AE3A0) 核心分流
// case 0: v3 = (dword_145BE1228 != 2); v4 = 1; v5 = 1; (v3 且 elapsed>15000ms -> +89=1)
// case 1: v5 = 1; *(a1 + 88) = 1;
// case 2/4: if (v2 sessionDead) { v3=1; v6=dword_1449DA890; } else { poll 0x6D99B0 ∈ {-1,1,2} or (+100 && v8==3) -> +88 }
// case 3 (Campaign):
if ( sub_1407FE7C4() ) { v4 = 1; } /*0x1425ae53b*/ // ScoreAttack -> *(a1+88) = *(a1+89)
else if ( sub_1406D97CC(v13) && v14 == 1 ) { v30=2; sub_1425AD1D0(a1, v28, &v30); } /*0x1425ae494*/
else { *(_BYTE *)(a1 + 88) = 1; } /*0x1425ae52c*/
// LABEL_46:
if ( v4 ) *(_BYTE *)(a1 + 88) = *(_BYTE *)(a1 + 89);
if ( v5 && *(_BYTE *)(a1 + 88) ) *(_BYTE *)(a1 + 90) = 1;
if ( (*(_BYTE *)(a1 + 88) || *(_BYTE *)(a1 + 90)) && v6 != -1 ) sub_140F5A950(&v6, 0); /* "unknownLobbyError" */
```

- **注意事项**：`dword_1449DA890` / Forge `dword_7FF7694D5C54` (`0x63D5C54`) 为 **`"unknownLobbyError"`** 错误对话框，仅在 `v2`（会话空/失效）成立时设置，不是 PGCR。

#### NC-007 `[IDB_VERIFIED]` `ClientEndGame::Transition` (`4 → 1 / 5`) 与动作 `0..4`

- **事实陈述**：客户端离开 state `4` 严格由 `+88`（门控）和 `+90`（目标分流）二元控制。
- **模块与 RVA**：X1 `0x25AD150` (`Transition`)、`0x25AD5EC` (`Action vt+72`)；Forge `0x255F9E0`、`0x2560120`、`0x255C1B0 -> 0xAD0630`。
- **关键反编译摘录（X1 `0x25AD150` & `0x25AD5EC`；Forge 1:1 见 `0x255F9E0` & `0x2560120`）**：

```c
// X1 ClientEndGame::Transition @ 0x25AD150 (VA 0x1425AD150)
if ( *(_BYTE *)(a1 + 88) != 0 ) {
  v3 = 1; v5 = 0; v8 = 257; v9 = 1; // Src = {1,1,1}
  if ( *(_BYTE *)(a1 + 90) != 0 ) { v3 = 5; v5 = 3; Src = &v8; }
  sub_140A1CEC4(*(_QWORD *)(a1 + 48), v3, sub_140A1CFB4(*(v4 + 168)), v5, Src);
  return 1;
}

// X1 ClientEndGame::Action (vt+72) @ 0x25AD5EC (VA 0x1425AD5EC)
if ( a2 == 0 ) { a1[89] = 1; }
else if ( a2 > 0 && a2 <= 3 ) { sub_1425AD1D0(a1, v8, &v10); ... }
else if ( a2 == 4 ) { a1[90] = 1; a1[88] = 1; sub_1425AD6D0(a1); }
```

- **注意事项**：`Action 4` 为直接同时写 `+90=1, +88=1` 的强离场入口，其精确上游 UI 调用者待查。

#### NC-008 `[IDB_VERIFIED]` `ClientInGame (3)` 正常终止、错误离开与显式 Leave

- **事实陈述**：`ClientInGame` 使用独立的 `+88/+89`（Enter 清 `+89=0, +88=1`），Transition 由 `!transitionBlock`、`(inGame+88==0 || inGame+89!=0)` 触发，依 `inGame+89` 选择 `5 (ClientLeaving)` 或 `4 (ClientEndGame)`。
- **模块与 RVA**：X1 `0x812020`, `0x6D8658`, `0x9EA958` (`vt 0x3251C08`)；Forge `0x2562220`, `0x2562780`, `0x2561A90` (`vt 0x38606E8`)、`0x21E4D40`。
- **关键条件摘要**：Campaign 就绪谓词在状态 3 终止链路经 X1 `0x723554 -> 0x21592A8` / Forge `0x27C2C20 -> 0x135F170` 参与终止判断；`Forge 0x21E4D40` / `DS 0x212B3E0` 提供显式离开请求直接转 `ClientLeaving(5)`。

#### NC-025 `[IDB_VERIFIED]` DS 相邻宿主状态（`12 HostWaitForAllocation`, `16 HostStarting`, `17 HostTeardown`）

- **事实陈述**：补齐 DS `HostStarting (16 -> 14/17)` 与 `HostTeardown (17 -> 12/进程退出)` 的全部原生守卫与控制流，消除上一版对 `16 -> 14` 的人工留白。
- **模块与 RVA**：DS `0x254EB00` (`12`), `0x25539C0/B40/880` (`16`), `0x2554B00/E20/7A0` (`17`), `0xBCA2E0` (`Exit`)。
- **关键反编译摘录（DS `0x2553B40`, `0x2553880`, `0x25547A0`, `0x2554E20`）**：

```c
// DS HostStarting::Update @ 0x2553B40 & Transition @ 0x2553880
if ( *(_DWORD *)(sub_14213D970(v2) + 64) == 0 ) { // PeerCount == 0
  // log "There are no players connected during host-start-game, requesting teardown!"
  *(_BYTE *)(a1 + 81) = 1; /*0x142553c0a*/
} else {
  sub_142829890(mgr, a1 + 84, a1 + 88);
  if ( sub_142829930(mgr) == 0 && (sub_14214F080() == 0 || sub_142148840() != 0) ) {
    // 含 Campaign/活动同步 0x2149050, 0x2149B20, 0x2829980, 0x26243A0 -> log "HostActuallyStartingGame"
    *(_BYTE *)(a1 + 80) = 1; /*0x142553d2f*/
  }
}
// Transition 0x2553880:
if ( *(_BYTE *)(a1 + 81) ) { v9 = 17; goto queue; } /*0x142553926*/ // MoveToTeardown_startingGameCheckTransition
if ( *(_BYTE *)(a1 + 80) && sub_1426266D0(sub_14213D9F0(v6), 1) ) { v9 = 14; goto queue; } /*0x142553949*/

// DS HostTeardown::Transition @ 0x25547A0 & Update @ 0x2554E20
if ( !*(_BYTE *)(a1 + 80) ) {
  if ( sub_142139DD0(v2) == 0 ) {
    if ( byte_145844E43 ) { GsdkProxy::DoInitiateShutdown(); GsdkProxy::Shutdown(); }
    *(_BYTE *)(v1 + 80) = 1; return;
  }
  if ( sub_1421A8260(*(v1 + 84)) > 1000 * HIDWORD(xmmword_146A7F700) ) {
    // 遍历 0..31 成员槽调用 0x213DF30(v2, slot, 6) 逐个踢出, 再调 GsdkProxy Shutdown -> *(v1+80)=1
  }
}
// Transition 0x25547A0:
if ( *(_BYTE *)(a1 + 80) && *(_BYTE *)(a1 + 88) && sub_1421A8260(*(a1 + 92)) > 0x1F4 ) {
  if ( byte_145844E49 ) sub_14212B4C0(*(a1 + 48), 12, ...); else sub_140BCA2E0();
}
```

#### NC-026 `[IDB_VERIFIED]` 任务内子图切换（`S06`）与终局完成之原生地位隔离

- **事实陈述**：同任务内子图切换（`nextSubmap != -1`）在三端分别屏蔽终局报告/PGCR（客户端）与 `14 -> 15`（DS 原地 `*(a1+96)=-1; *(a1+80)|=1`）；即使 DS 脚本调用 `game_won` 后置 `won=1`，只要 `sub_140F06F70 != -1` 亦不发 NetMsg `49`，Forge 客户端亦只写 `advanceRequested` (`+0x5675A`) 而绕过 `terminalRequested` (`+0x5675B`)。
- **模块与 RVA**：DS `0x2526460` (`+0x26562`)、`0x12D4490` (`+0x12D453C`)；Forge `0x135F7C0` (`+0x135F828`)、`0x142D480`；X1 `0x2159380` (`+0x21593E6`)。

---

## 3. PGCR 与用户输入模型（任务 C）

> **核心原则**：PGCR 报告请求（HTTP/ServiceLink）、报表数据构造（`DataContextUpdate`）、UI 状态路由与窗口派发（`0x6415D98`/`0x4A39C58`）、PGCR 持锁等待（`+88/+89/+90`）、以及宿主 `HostEndGame` 任务推进（Msg `47` / `EndCampaignMission`）是**5 个彼此解耦、各有门控的原生阶段**，绝非原子操作。

### 3.1 PGCR 请求与开窗完整条件矩阵

| 阶段 | 原生入口 | 必要通过门槛 | Score Attack 与末子图角色 | 证据 |
| :--- | :--- | :--- | :--- | :---: |
| **1. 发起 ExitExperience 报告请求** | X1 `0x2159380 -> 0x2158F80`; Forge `0x135F7C0 -> 0x135EC30` | `endRequested==0` 且（`gameMode!=1` **或** `ScoreAttack()!=0 && GetNextSubmap==-1 && !suppress`）；下游须 `entryActivity != -1 && != 1` 且 `MatchId != 0`（`NetMode==2` 局域网把 `activity` 压为 `0` 并在 `session+0xA678+0x198 -> vt+160` 重读 `MatchId`） | Normal Coop (`!ScoreAttack()`) 在 `gameMode==1` 下直接短路跳过请求；Score Attack 还必须满足当前处于任务**末尾子图** | NC-009 |
| **2. DataContext 异步消费** | X1 `0xFEB930` (`case 3`) | 收到报告上下文；`case 3` 分配 **`0x1A0`** 字节 Campaign 上下文 (`0x23B9F44`)，执行 `0xFDF9D0`（按分排座）、`0xFE0F30 + 0xFE0D00 + 0xFEC530 -> vt+200`（注意 `0x10F6870` 仅对 `case 2/4` 触发，`case 3` 跳过） | 报表初始化失败置 `byte ptr [a1] = 1` 并记 `"ExitExperience_FailedCMSRetrieval"`；是否阻止已开窗口上用户按键 `[UNPROVEN]` | NC-010 |
| **3. UI 状态写入与窗口事件派发** | X1 `0x25ADC80 -> 0x10EBE10`; Forge `0x2560DC0 -> 0x1DDECA0` | `(activity != 3 \|\| ScoreAttack()) && activity != 1 && globalUiEnabled && !suppress`；调 `provider->vt+112()` 返 **`4`** 后写 `0x6415D98=4` / `0x4A39C58=4`；再要求 `configuredEventId != -1` 才调 `0x1DDCF30 / 0x10EA3B0` 派发画面 | Normal Coop (`activity==3 && !ScoreAttack`) 完全跳过 `0x10EBE10/0x1DDECA0` 与淡出；`0x6415D98=4` **不能反证** `configuredEventId != -1` 必成立 | NC-009, NC-010 |
| **4. 结算等待 vs 宿主推进解除** | Client `Update (0x25AE3A0/0x2561330)` & CUI/Msg 47 | Client `activity==3 && ScoreAttack`: `+88 = +89`（进场已清 `0`）；仅 Action `0`、Action `3`（经 `0x10EB500/0x1DDE280 -> Action(0)`）、Action `4`（直接 `+88=+90=1`）或掉线解锁 `+88=1`。Host `HostEndGame::Update` 在 `ScoreAttack` 下滞留 `WaitingForMissionAdvance`，仅由 Msg `47 (1/2/3)` 或显式入口进入 `EndCampaignMission` 解锁 | **关键**：非宿主 ScoreAttack 玩家点 `Repeat(1)/Next(2)` 只发 Msg `47`，不会自行置 `+88=1` 关闭 PGCR；宿主 `EndCampaignMission` 发任务 PUT 后等待新 `MatchId` 推进 `15 -> 13` 驱动平台切换阶段 | NC-006, NC-011, NC-012 |

### 3.2 原生窗口事件与宿主任务请求关系图

```text
  游戏结束事件 game_won -> game_end(5)
     ├─[Normal Coop (!ScoreAttack)]──────────────────────────────────────────┐
     │   (跳过 RequestExitExperience 与 UI=4 派发)                            │
     │   DS HostEndGame: 自动 EndCampaignMission(1=Next)                     │
     │   ClientEndGame(dedi client): 直置 +88=1 (+90=0) -> 4 -> 1 PreGame    │
     │                                                                       │
     └─[Score Attack && 末子图 (nextSubmap==-1) && !suppress]                │
         ├─ RequestExitExperience (0x2158F80 / 0x135EC30)                    │
         │      └─> X1 0xFEB930 (case 3: 0x1A0 报告上下文)                     │
         └─ ClientEndGame::Enter (+89=0)                                     │
                └─> UI Router (X1 0x10EBE10 / Forge 0x1DDECA0)               │
                       └─ [vt+112()==4] -> postgameUi=4                      │
                              └─ [eventId!=-1] -> 派发 PGCR 窗口 (实机可见性 UNPROVEN)
                                     │
         ┌─── 用户在 PGCR 触发 CUI 元数据动作 (X1 0x1250530 / Forge 0x1F51990) ──┐
         │                                                                   │
         ├─ LeaveExitExperience ──> vt+72(0) ──> +89=1 ──> Update置+88=1 (+90=0) -> 4->1
         ├─ QuitToMenu          ──> vt+72(3) ─┬─[非宿主/有会话] 调 0x10EB500/1DDE280 (UI=0, vt+72(0)->+89=1) + notify(5,4) + 置+90=1 -> 4->5
         │                                    └─[宿主/Msg47=3] EndCampaignMission(3) -> SetState(2) MatchOver, +80=0 -> 15->17
         ├─ RepeatMetadata...   ──> vt+72(1) ─┬─[非宿主] swap 1->2 ─┐
         └─ NextMetadata...     ──> vt+72(2) ─┼─[非宿主] swap 2->1 ─┴─> NetMsg 47 (4B) -> Host Rx (0x251E66C / 0x2519BE0 / 0x2505BD0)
                                              │                                    └─> HostEndGame::EndCampaignMission(1=Next | 2=Repeat | 3=MatchOver)
                                              └─[Listen宿主直呼] Current(1)/Next(2) -> session->vt+248 | MatchOver -> vt+136(7) -> +92=1
```

---

### 3.3 PGCR 核心证据卡（`NC-009`..`NC-012`）

#### NC-009 `[IDB_VERIFIED]` 退出体验请求与 UI 分派门控

- **事实陈述**：Campaign 模式下 `RequestExitExperience` 与 `ClientEndGame::Enter` 的 UI 派发都受 `ScoreAttack()` 与（请求侧另需）末子图/无抑制位双重约束；LAN (`mode==2`) 会把 `entryActivity` 覆写为 `0` 并改由会话接口重读 `MatchId`。
- **模块与 RVA**：X1 `0x2159380`、`0x2158F80`、`0x25ADC80`、`0x10EBE10`；Forge `0x135F7C0`、`0x135EC30`、`0x2560DC0`、`0x1DDECA0` (`@0x1DDEDE5`)。
- **关键反编译摘录（Forge `0x135F7C0`, `0x135EC30`, `0x1DDECA0`）**：

```c
// Forge game_end @ 0x135F7C0 (VA 0x7FF76445F7C0)
if ( v4[2] != 1
  || sub_7FF76441D6D0(5536) != 0
  && sub_7FF763BD78E0(v4[55310], v4[55311]) == -1
  && sub_7FF763BCFF90() == 0 )
{
  sub_7FF76445EC30(); /*0x7ff76445f82f*/ // RequestExitExperience
}

// Forge RequestExitExperience @ 0x135EC30 (VA 0x7FF76445EC30)
if ( *(sub_7FF7652E2240(v4) + 6032) == 2 ) { // net_mode == 2 (LAN)
  v3 = 0; // entryActivity 覆写为 0 (Custom)
  v7 = (*(*(*(v6 + 408)) + 160LL))(v6 + 408); // 重读 MatchId
  if ( v7 ) v27 = *v7;
}
if ( v27 != 0 && v3 != 1 ) { /* 调用 vt+144, vt+104, 0x135A410 取报告 */ }

// Forge DispatchExitExperienceUI @ 0x1DDECA0 (VA 0x7FF764EDECA0)
result = (*(*v0 + 112LL))(v0); // provider kind
// result == 4 (Campaign):
if ( dword_7FF769515D98 != 4 ) {
  // 若旧值 < 8 且退出表项 != -1 先发退出事件
  result = (unsigned int)dword_7FF769515D68;
  dword_7FF769515D98 = 4; /*0x7ff764edede5*/
  if ( dword_7FF769515D68 != -1 )
    return sub_7FF764EDCF30(&unk_7FF769515D50, v2, 4, &v4);
}
```

#### NC-010 `[IDB_VERIFIED]` `ExitExperienceDataContext` 更新与 UI 关闭复位

- **事实陈述**：X1 `0xFEB930` 按活动类型分派不同大小与消费链的报表数据上下文，Campaign (`case 3`) 独立分配 `0x1A0` 结构且不走 `0x10F6870` 后置提交；关闭入口 `X1 0x10EB500` / `Forge 0x1DDE280` 将全局 UI 状态清 `0` 并向当前 EndGame 处理器派发 `vt+72(0)`。
- **模块与 RVA**：X1 `0xFEB930`、`0x10EB500`；Forge `0x1DDE280`、`0x1767650 -> 0x135F930` (`game_globals` 空指针风险见 MA / 玩法 KB §4)。
- **关键反编译摘录（X1 `0xFEB930` & Forge `0x1DDE280`）**：

```c
// X1 ExitExperienceDataContextUpdate @ 0xFEB930 (VA 0x140FEB930)
if ( a3 == 3 ) { v13 = AllocUntracked(0x1A0, 1); v12 = sub_1423B9F44(v13); } /*0x140feba31..43*/
// switch(a3):
case 3u: sub_140FDF9D0(a1 + 88, v16, 1); break; /*0x140febbc1*/
// LABEL_62 (when !*a1):
case 3: sub_140FE0F30(a1); sub_140FE0D00(a1); break; /*0x140febced*/
sub_140FEC530(a1, 0); /*0x140febd23*/
(*(vt + 200))(v32, &v55, v33, 1, v54); /*0x140febd4f*/
if ( ((v30 - 2) & 0xFFFFFFFD) == 0 ) sub_1410F6870(sub_1410F6630(), 1); // 仅 case 2/4 执行！

// Forge ExitExperienceClose @ 0x1DDE280 (VA 0x7FF764EDE280)
dword_7FF769515D98 = 0; /*0x7ff764ede2ce*/
// 若 sub_7FF7636E9B60() 清 7FF769515AA8 -> 2
v2 = sub_7FF765178EA0(); v3 = sub_7FF7652E48E0(v2);
return (*(__int64 (__fastcall **)(__int64, _QWORD))(*(_QWORD *)v3 + 72LL))(v3, 0); // 调 Action(0) -> 置 +89=1!
```

#### NC-011 `[IDB_VERIFIED]` 原生 CUI 元数据动作注册表（X1 / Forge 对照）

- **事实陈述**：X1 与 Forge 在其 UI 元数据注册函数（`X1 0x1250530` / `Forge 0x1F51990`）将完全相同的 4 个 CUI 命令字符串绑定到 `ClientEndGame::vt+72` 的动作编号 `0..3`，且仅 `Repeat` 与 `Next` 受资格谓词保护。
- **模块与 RVA**：X1 `0x1251911..9F5` → `0x12543B0/500/490/4D0` (`0xA136E4` 资格)；Forge `0x1F52DA9..E8D` → `0x1F55890/9E0/970/9B0` (`0x21483B0` 资格)。
- **关键汇编与反编译摘录（X1 `0x12518F0`..`0x12519FF` & `0x1254490`）**：

```asm
; X1 sub_141250530 @ 0x1412518fa..1412519ff
lea rcx, sub_1412543B0 ; "LeaveExitExperience"         -> vt+72(0)
lea rcx, sub_141254500 ; "RepeatMetadataCampaignMission"-> if (0xA136E4()) vt+72(1)
lea rcx, sub_141254490 ; "NextMetadataCampaignMission"  -> if (0xA136E4()) vt+72(2)
lea rcx, sub_1412544D0 ; "QuitToMenu"                  -> vt+72(3)
```

| UI 字符串 | X1 注册/回调 | Forge 注册/回调 | `vt+72` 参数 | NetMsg `47` 线值 |
| :--- | :--- | :--- | :---: | :---: |
| `"LeaveExitExperience"` | `0x1251911 -> 0x12543B0` | `0x1F52DA9 -> 0x1F55890` | `0` | 不发送（直接置 `+89=1`） |
| `"RepeatMetadataCampaignMission"` | `0x125195D -> 0x1254500` | `0x1F52DF5 -> 0x1F559E0` | `1` | `2` (`Repeat`) |
| `"NextMetadataCampaignMission"` | `0x12519A9 -> 0x1254490` | `0x1F52E41 -> 0x1F55970` | `2` | `1` (`Next`) |
| `"QuitToMenu"` | `0x12519F5 -> 0x12544D0` | `0x1F52E8D -> 0x1F559B0` | `3` | 非宿主有会话时走 `0x10EB500` + `+90=1`；若宿主直接触发走 `MatchOver` |
| *（非注册直接入口）* | `0x25AD5EC` (`case 4`) | `0x2560120` (`case 4`) | `4` | 不发送（置 `+88=1, +90=1`） |

#### NC-012 `[IDB_VERIFIED]` `CampaignEndGameAction` 与 NetMsg `47` 收发全链

- **事实陈述**：UI 动作枚举和宿主任务请求域存在严格的 **`1 <-> 2` 反转映射**；Listen-Host 本地分支在 `vt+72(1..3)` 上使用 `session->vt+248`（有效任务）或 `vt+136(7)`（无任务/Quit），而远端客户机转发 4 字节 NetMsg `47` 至 Host，Host 收包（X1 `0x251E66C` / Forge `0x2519BE0` / DS `0x2505BD0`）直调 `HostEndGame::EndCampaignMission`。
- **模块与 RVA**：X1 `0x25AD1D0`、`0x251E66C`、`0x22A245C`、`0x2270F88`；Forge `0x255FAD0`、`0x2519BE0`、`0x225F170`、`0x2079390`；DS `0x2505BD0`、`0x208DD30`、`0x2523980`。
- **关键反编译摘录（X1 `0x25AD1D0` & `0x251E66C`；Forge `0x255FAD0` & `0x2519BE0`）**：

```c
// X1 CampaignEndGameAction @ 0x25AD1D0 (VA 0x1425AD1D0)
if ( sub_1406D97CC(v7) != 0 ) { // listen-host 本地支路
  if ( a1[92] != 0 || a1[91] != 0 ) return early;
  if ( *a3 == 1 ) v11 = *(v10 + 221240); // Repeat!
  else if ( *a3 == 2 ) v11 = sub_140A353D4(*(v10 + 221240)); // Next!
  if ( (*a3 != 1 && *a3 != 2) || v11 == -1 ) {
    a1[91] = 1; (*v12)->vt+136(7); // MatchOver
  } else {
    a1[91] = 1; (*v16)->vt+248(&v36);
  }
} else if ( sub_1407FE7C4() || sub_140A136E4() ) { // dedicated/client 远端支路
  if ( session == 0 || vt+344() != 0 ) {
    if ( *a3 != 3 ) { v36 = dword_1449DA890; sub_140F5A950(&v36, 0); } /* "unknownLobbyError" */
    a1[90] = 1;
  } else if ( *a3 == 3 ) {
    sub_1410EB500(); sub_1409A50C8(5, 4, 0, 1); a1[90] = 1; /*0x1425ad42c..47*/
  } else {
    v27 = (*a3 == 1) ? 2 : (*a3 == 2 ? 1 : (*a3 == 3 ? 3 : 0)); /*0x1425ad47b..99*/
    if ( *(v7 + 2657048) - 4 <= 3 && !sub_1406D97CC(v7) )
      v6 = sub_1422A245C(v28, 0, 47, 4, &v27); /*0x1425ad4d4*/
  }
}

// X1 NetMsg 47 Host Rx @ 0x251E66C & Forge @ 0x2519BE0
if ( *a3 != 0 && session_is_host && host_enabled ) {
  if ( peerCount > 1 && *a3 != 3 ) relay_msg_47(47, 4, &v8); /*0x14251e6e3*/
  HostEndGame::EndCampaignMission(h, &v8); /*0x14251e6fa*/
} else {
  sub_142270F88(*a3); // client==4 时映回 1<->2 并调 vt+72!
}
```

---

## 4. 原生对象身份及生命周期矩阵（任务 D）

### 4.1 13 项对象创建、更新、消费、销毁与比较门槛

| 对象 | 创建者 | 更新者 | 消费者 | 销毁 / 清理者 | 比较门槛 | 证据 |
| :--- | :--- | :--- | :--- | :--- | :--- | :---: |
| **1. Party GUID / Fireteam** | Forge Lobby 加入/建队（`0x25C5910 vt+0x78`）写入 `CoreLobby+0x1D4` | `CoreLobby` 切队与 `LobbyState` | `/h5pc/lobbies/{GUID}` 请求与订阅路径、`HostRoster` | `LeaveLobby` / `ServiceLink::Stop` / 切队退订原党 | URI GUID 字符串精确匹配与原党退订 | NC-024 |
| **2. LobbyActivationNonce** | `JoinLobbyResponse` Field 1 下发写入 `CoreLobby+0x1E4` | 后续 `LobbySessionParameters` 推送 | 原生大厅订阅/本地租约逻辑（Revived 守卫 `SameStableGrantIdentity`） | 新小队重建或退党清 `CoreLobby` | 同小队内与当前持有 nonce 比较；[UNPROVEN] 原版服务端何时递增 | NC-024 |
| **3. GameSessionGrainId** | 大厅快照 `LobbySessionParameters` 下发 | 平台新游戏分配/Grain 替换 | Forge 大厅交接发起 Connect、`LostGSGID` (`0x27D2CE0`) | 会话结束 / 离厅 / 平台清 `GameSessionGrainId` | 非空 GUID、与当前活跃 `GameId` 是否一致（否则 `LostGSGID`） | NC-018, NC-024 |
| **4. GSG 对象及 GameId** | DS `HostGameSession` (`vt 0x3BFB8B0`) 写 `+0x38`；Forge `0x25ED1C0` 写 `+572` | 原地保留或重置 | DS `0x22192A0 (vt+80)`、`HostEndGame`、Forge `0x25EC3A0`（`+24/+0x20`）、`DsReport` | 进程终止（物理对象）；Stop (`0x25ED660`)、close (`0x25EFEB0`)、`GameGrainDead` | Forge：`weakOwner` 提升成功 **且** 16B `owner+572 == holder+24`；DS：两个 QWORD 至少一个非零 | NC-003, NC-015, NC-016 |
| **5. MatchId** | 新局初始分配 / `0x221ACB0`、`0x2214B40` | 心跳消费写 `host+5496`；Settings GET 写 `*(host+5224)`；接受者 `0x2219BD0` 写 `host+5592` | DS `0x2219CE0` (`HostEndGame::Transition vt+152`)；`ExitExperience` | 会话重置或新 MatchId 覆盖 `+5592`/`+5496` | **`0x2219CE0`**：当前设置的 `*(host+5224) != zeroGuid && != host[+5592]`（与 `GSG/GameId` **独立**） | NC-003, NC-013, NC-014 |
| **6. GameSessionActivationNonce** | 平台发布（Forge 外层 `GameSessionState` Field `13` `+168` / DS `HeartbeatResponse` Field `7`） | 同快照/心跳可更新至 DS `host+112` / Forge `+1224` | Forge **`0x27E4380`** 入口闸门 | 会话重建/覆盖 | Forge：`*(session+1224) == 0 \|\| == incoming[+168]`（不等则调 `vt+80` 与可选 `vt+104` 拒收） | NC-014, NC-017 |
| **7. CampaignMissionNonce** | DS `0x22196A0` 在 `host+5552` 按需延迟构造（初值 `0`） | DS `0x22196A0` 原地 `++*host[+5552]`（X1 `0x2337234`） | DS `GameHostStateUpdate` Field `11.0`；读访问器 `0x2219250`；[UNPROVEN] 平台侧比较器 | 会话对象销毁或清除（重置/销毁条件在平台侧 `[UNPROVEN]`） | 仅见发送端自增、DS `0x2219250` 读或返 `0`；Forge 是否消费 Field `11` `[UNPROVEN]` | NC-013 |
| **8. GameHostStateUpdate.sequenceId** | DS `0x22198D0` 将 `*(uint16*)(host+5576)` 清 `0` | 每次 `0x221B900` 发送取旧值写 Field `13` 后 `+1` | 发送 PUT 请求校验与服务端排序 | 随 `HostGameSession` 重建清 `0` | 16 位无符号递增计数（回绕行为 `[UNPROVEN]`） | NC-013 |
| **9. MultiplayerSessionReference** | 平台 `GameSessionState` Field `5` (`doc+48`) | Forge `0x27E4380` 调 `0x27E0E90` 拷至 `session+624` | `XboxLiveServicesWrapper` `Join/Leave/GetCorrelationId`、`0x27E1F10` 检查 `+640 != 0` | `LeaveGameSessionDocument` / `doc+48==0` 空指针路径 | SCID / template / sessionName 3 串组，`+640` 非空指针与 `+620/+568` 门控 | NC-017, NC-018 |
| **10. DS Process 与 World** | 宿主启动 `halo5server.exe`；`world` 由地图加载初始化写 `0x6A6CFF8` | `0x2153E80`、`0x25263A0` (`world+32`: `1/2/4`)；`0x281CC00` 原地切图 | `HostInGame`、`HostStarting`、`DsReport` | `world+32=1`（旧 Exit/卸图）；Process 随 `0xBCA2E0`/`GsdkProxy::Shutdown`/崩溃销毁 | `*(worldPtr+16)` 世界标识比对（`S06` 原地重载判据） | NC-001, NC-022, NC-025 |
| **11. MissionId / MapId / LevelOffset** | 开局 `CampaignClientState` / 本地或云存档 / `0xF046D0` 任务表 | `0x2785B30` 改目标 `MissionId` + **`LevelOffset=0`**；`S06` 仅改 `MapId`；`S01/03/07` 改 `MissionId+MapId` | `0xAD78E0/C40/680`（Forge）、`0xF06F70/74B0`（DS）、`0x27BC660`（循环 `LevelOffset` 次推进子图） | 随会话重置或新配置覆盖 | 任务表 `MissionId ∈ [0..14]`（或 `-1` 终章/无效）、`MapId` 下一个子图 `!= -1`、`LevelOffset` 整数偏移 | NC-019, NC-021 |
| **12. MatchSettings 与 CampaignClientState** | 初始会话 `SessionDetails` (`MatchSettings` + bonded `clientData`) | DS `0x2785B30` 重打包 `clientData`；`0x221B030 -> 0x2214B40` 覆盖 `host+120`；Forge `0x27BD980 -> 0x27BC660` | DS `HostPreGame`/`ApplyCampaign`；Forge `lifecyclepregamehelper` | 覆盖释放旧指针（`0x2214B40` 调 `FreeUntracked`） | `CampaignClientState` `MissionId` 非 `-1`（除非有 string id）；`settings+5200->+8` 非空 | NC-013, NC-014, NC-017, NC-021 |
| **13. CampaignSlotId 与 SaveGameVersion** | `CampaignClientState +0x48/+0x88`（零售读档 `version=19`、`slot ∈ 5..9`）与存档头 | `0x2785B30` 在任务更新明确置 **`slot.missing=1, version.missing=1`**（且读 `slot ∈ {1,6}` 置 `"campaignarcade"`）；`0xE29F60` 写新检查点 `sv=19` | DS `0x2824300 -> 0xBC8BF0 -> 0x12D2E20`；Forge `0x27BC660` (`+296 >= 2`, `19`) | 下个任务更新清空存在位；TMS 槽持久归属 `[UNPROVEN]` | Forge `*(saveBuf + 296) >= 2`、版本 `19`；DS 选项比较 `0x12D2E20` | NC-021, NC-022 |

### 4.2 13 项对象在 `S01`–`S12` 场景下的生命周期变化矩阵

> 符号约定：**同** = 保持不变、**改** = 原地更新、**新** = 重新创建、**销** = 销毁、**条** = 条件性变化（受前置条件控制）、**?** = 尚未证实（`[UNPROVEN]`）。斜线左右分别表示同一格子内的子对象（如 `GSG/GameId`、`Process/World`、`MissionId/MapId`）或相邻子阶段。

| 对象 | S01 | S02 | S03 | S04 | S05 | S06 | S07 | S08 | S09 | S10 | S11 | S12 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| 1. Party GUID / Fireteam | ? | ? | ? | ? | 条 | ? | ? | ? | 条 | ? | 条 | ? |
| 2. LobbyActivationNonce | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? |
| 3. GameSessionGrainId | ? | ? | ? | ? | 条 | ? | ? | 条 | 条 | ? | 条 | 条 |
| 4. GSG / GameId | 条 | ? | 条 | 条 | 条 | 同 | 条 | 条 | 条 | 同 | 条 | 条/销 |
| 5. MatchId | 条 | 同 | 条 | 条 | 条 | 同 | 条 | 同 | 同 | 同 | 同 | ? |
| 6. GameSessionActivationNonce | ? | ? | ? | ? | ? | 同 | ? | ? | ? | 同 | ? | ? |
| 7. CampaignMissionNonce | 条/改 | 同 | 条/改 | 条/改 | ? | 同 | 条/改 | 同 | 同 | 同 | 同 | 条/销 |
| 8. StateUpdate.sequenceId | 条/改 | 条/改 | 条/改 | 条/改 | 条/改 | 同 | 条/改 | 条/改 | 条/改 | 同 | 条 | 条/销 |
| 9. MultiplayerSessionReference | ? | ? | ? | ? | 条 | 同 | ? | 条 | 条 | 同 | 条 | 条 |
| 10. DS Process / World | 条/条 | 同/条 | 条/条 | 条/条 | 条/条 | 同/改 | 条/条 | 条/销 | 条/条 | 同/改 | 同/同 | 条/销 |
| 11. MissionId / MapId / LevelOffset | 改/改/改 | 同 | 改/改/改 | 同/改/改 | 同 | 同/改/? | 改/改/改 | 同 | 同 | 同/同/条 | 同 | ? |
| 12. MatchSettings / CampaignClientState | 条/新 | 同 | 条/新 | 条/新 | ? | 同 | 条/新 | 同 | 同 | 同 | 改/同 | 条/销 |
| 13. CampaignSlotId / SaveGameVersion | 条/改 | ? | 条/改 | 条/改 | ? | ? | 条/改 | ? | ? | 条 | ? | ? |

### 4.3 Task D 5 项关键身份裁决

1. **哪些身份用于匹配原生回调和会话订阅？** `[IDB_VERIFIED]`
   - 大厅与游戏会话回调完全隔离：Forge 游戏连接 `messageHolder` / `closeHolder` 经 `0x25EC650` 与 `0x25EC3A0` 分别绑定 **16B `GameId`（`owner+572` == `holder+24`）** 与 **32 位 `holderEpoch`（`++owner+36`）**；外层快照消费 `0x27E4380` 使用 **`GameSessionActivationNonce` (`+1224` vs `doc+168`)** 门控是否受理同会话更新；大厅侧则使用 `Party GUID` (`CoreLobby+0x1D4`) 与 `LobbyActivationNonce` (`CoreLobby+0x1E4`)。
2. **哪些身份用于对局或任务换代？** `[IDB_VERIFIED]`
   - **任务换代**：`CampaignMissionNonce` (`host+5552`, `++`) 作为 `GameHostStateUpdate` Field `11.0` 上报平台；
   - **对局 / 轮次换代**：**`MatchId`**（`host+5496`, `*(host+5224)`, `host+5592`）是 `DS HostEndGame::Transition (0x2523640 -> 0x2219CE0)` 允许由 `15` 回到 `13 (HostPreGame)` 的**唯一可观察 ID 门槛**。
3. **哪些对象仅在物理进程生命周期内有效？** `[IDB_VERIFIED]`
   - `GSG` 对象指针（虚表 `0x3BFB8B0`）、`HostGameSession` 堆结构（`+5552` nullable、`+5224` pointer）、Forge `CoreLobby`/`CoreGameSession`、`weakOwner/weakControl` 指针、`world` 指针、`sequenceId (+5576)` 仅在所在物理进程地址空间有效；`Party GUID`、`GameSessionGrainId/GameId`、`MatchId`、`MultiplayerSessionReference` 与 TMS 存档是跨进程平台契约标识。
4. **新旧 `MatchId` 是否可能属于相同 `GSG`？** `[IDB_VERIFIED]` **`是`**。
   - **直接静态证明**：`DS 0x221ACB0` 在同一 `HostGameSession (GSG)` 实例上接收异于 `+5496` 的新 `MatchId`，写 `+5592 = +5496; +5496 = response.matchId` 并发 `SessionDetails` GET；`0x221B030 -> 0x2214B40` 将新 `MatchSettings` 原地覆写进同一 `host+120`；随后 `0x2219CE0` 比较同一对象上的 `*(host+5224)` 与 `+5592`，驱动同一 `GSG` 从 `15` 回到 `13`。
5. **原生转场是否要求重新建立游戏会话或平台订阅？** `[IDB_VERIFIED]` / `[UNPROVEN]`
   - **静态能力已证无需新建 `GSG` 或必然退订**：DS 同一 `HostGameSession` 可原地消费新 `MatchSettings`/`MatchId`；Forge `0x27E4380` 亦可对同一订阅接收后续 `GameSessionState` 更新（并在 `stage==7` 时走 `0x27E1F10 -> vt+304` 重预备）；原版在线服务在真实运行期是否于 `Next/Repeat` 时仍选择另开 Grain/重新 `Listen`/`JoinGameSessionDocument`，因无微软服务端及原版网络捕获 `[UNPROVEN]`。

---

## 5. 平台请求、等待、消费契约（任务 E）

### 5.1 七项核心平台操作 7 维完整契约表

> 说明：引擎下层 URI Key 经 `UriConfiguration` 解析；本地兼容路由（Revived `[CODE_VERIFIED]`）见 [ServiceLink 路由契约 §4](../engine/02-servicelink-dispatcher.md) 与 [DS 路由 §3](../engine/05-localds-engine-wire.md)。原版线上实际解析出的域名/完整路径与服务内部并发规则 `[UNPROVEN]`。

| 操作 | 1. 原生发送者 | 2. URI Key / Method / 消息类型 | 3. 必须提交/携带的字段 | 4. 原生回执消费逻辑 | 5. 后续等待条件 | 6. 后续状态/文档消费逻辑 | 7. 消费成功的真实原生判据 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **`GameHostStateUpdate`** | DS `0x221B900 -> 0x20C66E0 / 0x2200CE0` (X1 任务请求链见 `0x2337234`) | `Lobby_GameHostState` · PUT (`method=2`) · Bond `GameHostStateUpdate` | `GameId != 0`；Field `0` `state` (`GameHostState`)、`8` `matchId`、`13` `sequenceId`；按场景附 Field `1` (`matchCompletedReason`)、`11` (`campaignMissionUpdate`)、`14` (`shutdownReason`)、成员表等 | `0x2215DB0` 捕获 PUT 成功/失败（见 MA §3）；任务路径由 `0x25249B0 -> 0x2523090` 回调 | 发送期 `HostEndGame+84=1` 等 PUT 回执；成功且 `a2!=0` 后触发 `vt+360` 并等待新心跳与设置 `MatchId` | `0x2523090` 若 `a2!=0` 置 `HostEndGame+85=1` 并调 `ForceImmediateHeartbeat`；失败打日志允许重提 | 运输级：HTTP `200` + `+85=1`；业务级：必须等来新 `MatchSettings.matchId` 方能 `15->13` |
| **`CampaignMissionUpdate`** | DS `0x22196A0` (via `GSG vt+312`); X1 `0x2337234` | 挂载为 `GameHostStateUpdate` Field `11`（可空类型，`0x2785B30` 构造） | **需先满足 `host+5296==1 && host+5440==5` (`InGame`)**；Field `0` = Int32 `campaignMissionNonce`（递增）、Field `1` = `bonded<CampaignClientState>` | 跟随所属 `GameHostStateUpdate` PUT 回执（`0x2215DB0 -> 0x2523090`） | 见上：`+84=1` 等 PUT 回执，回执后等心跳带回新 `MatchId` 与设置 | [UNPROVEN] Forge NetProtocol 虽有 `GameHostStateUpdate` 解码器 (`0xA41680`)，但未见 Forge 直接消费下发 `Field 11` 或比对任务 nonce | 对 DS：`+85=1` + 随后新 `MatchId != +5592`；无证据表明客户端直读 Field `11` |
| **`CampaignClientState`** | DS `0x2785B30` 写并回包给 `MatchSettings.campaignUi.clientData` / `MissionUpdate.clientData` | Bond `CampaignClientState` (`bonded<>` inside `0x2785B30` / `MatchSettings` Field `20`) | Field `0` `MissionId` (`+0x00, +0x04=0`)、Field `1` `GameVariantDefinition`、Field `2` `GameVariantOptions`、Field `4` `ActiveZoneSet` (`""` set)、Field `5` `LevelOffset` (`0`)；`+0x49`/`+0x8C` 置 missing=`1` | 无独立 HTTP 回执；Forge 消费者 `0x27BD980` 校验 `settings+5200->+8` 解码失败即报 `SaveGame/StartFailure` | 等 `GameSessionState(stage=7)` 且依赖引用/设置齐全时进入 `0x27BC660` | Forge `0x27BC660` 写入游戏选项、`sub_7FF763BD78E0` 按 `LevelOffset` 推进子图、`ScoreAttack` 特例、`sub_7FF765389A60` 配场景 | `sub_7FF765389A60` 与 variant 设置全数成功、调 `0x27B9030(a1, 0, ...)` |
| **`GameHostHeartbeat` / `Response`** | DS `0x221BC80 -> 0x20C61A0 / 0x2200A20` | `Lobby_GameHostHeartbeat` · PUT (`2`) · `GameHostHeartbeat` -> `GameHostHeartbeatResponse` | 非零 `GameId` 且原子锁 `*(host+52)` 未在途 | `0x2216950` 解码 `HeartbeatResponse`，失败抛 `ServiceLinkException`；成功进 `0x221ACB0` | 若 `oldHeartbeatMatch==0 \|\| resp.matchId!=0` 写入 roster(`+72`)、recovering(`+88`)、MatchId(`+96`)、nonce(`+112`) | `resp.matchId != host+5496 && resp+8 != 0` 时更新 `+5592/+5496` 并触发 `0x221CEF0` (`SessionDetails` GET) | `0x221ACB0` 写出新 `+5496` 且非空成员树，并发出 `SessionDetails` GET |
| **`MatchSettings` (`SessionDetails`)** | DS `0x221CEF0 -> 0x20C7A20` (GET=`0`); 平台随 `GameSessionState` Field `10` 下推 Forge | `Lobby_GameHostSessionDetails` · GET (`0`) -> `MatchSettings` | GET 请求带当前有效 `GameId`；响应关键字段：Field `6` moduleStack、`7` heartbeat interval、`8` roster、`14` `MatchId`、`18` activity、`19` starter、`20` `campaignUi` | DS `0x2216390` 解包（异常则 `0x221F1210` 恢复默认设置并发 `ErrorInUpdateGameHostSettings`）；成功入 `0x221B030 -> 0x2214B40` | `HostEndGame::Transition` 若滞留 `WaitingForMatchId`，等 `*(host+5224)` 更新为非零且异于 `+5592` | DS `0x2214B40` 深拷至 `host+120`；Forge `0x27E1F10 -> 0x27BD980 -> 0x27BC660` 消费其 `campaignUi` | DS `0x2219CE0()==1` 进 `13`；Forge `0x27BC660` 无错误完成预备 |
| **`GameSessionState`** | 微软游戏会话服务经长连接推送（本地由 `GameTransport` 经 `messageHolder` 投递） | Bond `GameSessionState` (类型串精确 16B `"GameSessionState"`) | Field `1` `stage`、`5` `SessionReference`、`8` `SessionDetails`、`10` `MatchSettings`、`12` `grainGuid`、`13` `activationNonce` | Forge `0x27E4890` 验类型名后调 `DeserializeBondMessage<GameSessionState>`，交 `0x27E4380` | `+1050==0` 且 `(+1224==0 \|\| +1224==doc[+168])` | 拷入 `+1056`，写 `stage (+620)`；`3->4` 锁存 `+1236=1`；`6` 走 `GameGrainDead`；余则拷引用 `+624` 进 `0x27E1F10` | `stage`、引用、设置安装完毕且在 `stage==7` 时推进 `vt+304` 预备 |
| **`GameSession` 订阅 (`Listen`/`Stop`/Doc)** | Forge `0x25ED1C0` (`0x25E6110 -> 0x25EC650` Listen), `0x25ED660` (Stop) | `Lobby_GameConnection` (GET/Listen=`2`/Stop=`2`); Wrapper `Join/LeaveGameSessionDocument` | 36B 连字符 `GameId`、`owner+36 epoch`、`msgHolder` 绑定 16B `GameId`、文档 `(scid, template, sessionName)` 逆序 tuple | `0x25EFF30 -> 0x25EC3A0` 提升弱引用且比对 `owner+572 == holder+24` 后异步入队；`0x25EFEB0` 处理 Close | 等候 `GameSessionState` 推送；`0x27E1F10` 前先可由 `vt+296` 触发 `JoinGameSessionDocument` | `0x25ED660`（`+32==0 && +33!=0`）发 `Stop` 退订；文档完成走本地/Xbox 布尔回调 | `GameId` 双 QWORD 与 `epoch` 均匹配并入队 `0x27E4890` |

---

### 5.2 三个核心标识与原生消费者能力判决

1. **`CampaignMissionNonce` vs 外层 `GameSessionActivationNonce` vs 新 `MatchId` 的真实分工 `[IDB_VERIFIED]`**：
   - **`CampaignMissionNonce`**（`DS host+5552`, `Int32`）：由 DS 在提交 **`CampaignMissionUpdate`** 时从 `0` 递增，标志“宿主提交了一次新的战役任务/重开更新请求”；
   - **外层 `GameSessionActivationNonce`**（`GameSessionState` Field `13` / `doc+168` / `HeartbeatResponse` Field `7`）：在 Forge **`0x27E4380`** 充当会话快照的**准入/防旧门控**（`+1224==0 || +1224==doc[+168]`）；
   - **新 `MatchId`**（`16B GUID`）：在 DS **`0x221ACB0`** 经心跳拉取新 `MatchSettings`，并在 **`0x2219CE0`**（`*(host+5224) != 0 && != host+5592`）充当 DS 从 **`15` 回退/跃迁至 `13 HostPreGame`** 开始下一轮的**真实换代判据**。
2. **正常任务推进是否存在平台可观察契约？原生消费者是否已具备处理能力？ `[IDB_VERIFIED]`**
   - **契约确实存在**：当 DS 拥有有效 `GameId`（`vt+80 != 0`）且成员数 `> 0` 时，DS 发出 `GameHostStateUpdate` (Field `11`) 并获得成功回执置 `+85=1` **仍不足以**离开状态 `15`——`0x2523640` 还会阻塞在 **`WaitingForMatchId` (`0x2219CE0 == false`)**，直到平台反馈新（非零且异于旧 `+5592`）的 `MatchSettings.matchId` 经 `0x221ACB0 -> 0x221CEF0 -> 0x2216390 -> 0x221B030 -> 0x2214B40` 落盘，随后 `HostPreGame::Transition` 才用新设置重开 `13 -> 16 -> 14`。
   - **原生消费者已完全具备处理能力**：
     - DS 侧 `0x221ACB0 -> 0x221CEF0 -> 0x221B030 -> 0x2214B40 -> 0x2219CE0` 链路完整就绪；
     - Forge 侧 **`0x27E4890 -> 0x27E4380 -> 0x27E1F10 -> 0x27BD980 -> 0x27BC660`** 已完整具备解码 `GameSessionState (stage=7)` 及内嵌 `MatchSettings.campaignUi.clientData (CampaignClientState)` 并切换本地任务/地图的能力；
     - **唯一未闭合点**：未见 Forge 主动直接解码来自服务端 `GameHostStateUpdate` 的独立 Field `11`，正常客户端切换应是由平台将更新同步写进 `GameSessionState.MatchSettings` 后下推客户端（服务内部事务 `[UNPROVEN]`）。

---

### 5.3 平台消费核心证据卡（`NC-013`..`NC-018`）

#### NC-013 `[IDB_VERIFIED]` 任务 PUT 构造、`CampaignMissionNonce` 与 `sequenceId`

- **模块与 RVA**：DS `0x22196A0`、`0x221B900`、`0x22198D0`、`0x2200CE0` (`NetProtocol +0x96CCA0`)；X1 `0x2337234`。
- **关键反编译摘录（DS `0x22196A0`, `0x221B900`）**：

```c
// DS HostGameSession::IncrementCampaignMissionNonce @ 0x22196A0 (VA 0x1422196A0)
if ( *(_DWORD *)(a1 + 5296) == 1 && *(_DWORD *)(a1 + 5440) == 5 ) { /*0x1422196ed*/ // Bond InGame(5)
  if ( *(_QWORD *)(a1 + 5552) == 0 ) { /* init nullable at +5544/+5552 */ }
  ++**(_DWORD **)(a1 + 5552); /*0x142219746*/ // CampaignMissionNonce += 1
  sub_142785B30(a1 + 120, a3, *(_QWORD *)(a1 + 5552) + 8LL); /*0x14221975a*/
  sub_14221B900(a1, a2, 1); /*0x1422197b3*/
}

// DS HostGameSession::SendGameHostStateUpdate @ 0x221B900 (VA 0x14221B900)
v6 = *(__m128i *)(a1 + 56);
if ( v6 == 0 ) return error; /*0x14221b970*/
v50 = *(_WORD *)(a1 + 5576); /*0x14221baea*/
*(_WORD *)(a1 + 5576) = v50 + 1; /*0x14221baf4*/ // sequenceId post-increment
v22 = sub_1420C66E0(sub_1420C2330(), v33, &v30); /*0x14221bb98*/ // Lobby_GameHostState URI
sub_142200CE0(&v31, v22, 0, -1, v47, &qword_145841AE0); /*0x14221bbc2*/
```

#### NC-014 `[IDB_VERIFIED]` DS 心跳响应与 `SessionDetails (MatchSettings)` 同对象换代

- **模块与 RVA**：DS `0x221BC80`、`0x2216950`、`0x221ACB0`、`0x221CEF0`、`0x2216390`、`0x221B030`、`0x2214B40`。
- **关键反编译摘录（DS `0x221ACB0` & `0x2216390`）**：

```c
// DS HeartbeatResponse consumer @ 0x221ACB0 (VA 0x14221ACB0)
if ( (*(_DWORD *)(a1 + 5496) == 0 && *(_WORD *)(a1 + 5500) == 0 && *(_WORD *)(a1 + 5502) == 0 && *(_QWORD *)(a1 + 5504) == 0)
  || *((_DWORD *)a2 + 6) != 0 || *((_WORD *)a2 + 14) != 0 || *((_WORD *)a2 + 15) != 0 || a2[4] != nullptr )
{
  // 复制 roster -> a1+72, serviceRecovering -> +88, matchId -> +96, nonce -> +112
  if ( (*((_DWORD *)a2 + 6) != *(_DWORD *)(a1 + 5496) || ... || a2[4] != *(__int64 **)(a1 + 5504))
    && a2[1] != nullptr ) // 新 MatchId 且存在响应成员表
  {
    // 保存前值到 +5592, 写新值到 +5496 -> 调 0x221CEF0 GET Lobby_GameHostSessionDetails
  }
}

// DS SessionDetails GET consumer @ 0x2216390 -> 0x221B030 -> 0x2214B40
v4 = sub_1422252A0(a2, v25); sub_142214B40(v24, v4); // 异常时用 0x21F1210 清默认并报 ErrorInUpdateGameHostSettings
// 成功则经 0x221B030 -> 0x2214B40 写入 *host+120 (更新 *(host+5224) MatchId 槽及 *(+5200) campaignUi)
```

#### NC-015 `[IDB_VERIFIED]` Forge Connect 订阅、`epoch` 与 `holder` 身份绑定

- **模块与 RVA**：Forge `0x25ED1C0`、`0x25E6110`、`0x25EC650`、`0x25EFF30`、`0x25EC3A0`（持有人布局及本地强制校验见 [会话交接 KB §2](../engine/04-gamesession-lan-handoff.md)）。
- **核心逻辑**：`0x25ED1C0` 将目标 `GameId` 存入 `object+572`；`0x25EC650` 自增 `owner+36` 得 `epoch`，向 `messageHolder` 捕获 `{weakOwner, expectedGameId}`、向 `closeHolder` 捕获 `{weakOwner, epoch}`，调用 `Dispatcher vt+0x60`（`method=2`）。`0x25EC3A0` 提升弱指针后比对 `owner+572 == holder+24`（`+0x20` on 64B wrapper）方才投递异步事件。

#### NC-016 `[IDB_VERIFIED]` 退订 `Stop`、关闭回调与 `GameGrainDead`

- **模块与 RVA**：Forge `0x25ED660` (`Stop`)、`0x25EFEB0 -> 0x25EBF50` (`closeHolder`)、`0x27E4380` (`stage == 6`)。
- **核心逻辑**：`0x25ED660` 在 `+32==0 && +33!=0` 且 URI 字符串非空时调 `Dispatcher vt+104 (method=2)`；`0x25EBF50` 弱提升后调 `vt+40` 收尾离开；`0x27E4380` 收到 `stage==6` 日志 `"GameGrainDead"` 并调 `vt+40` 与 `0x1C06F00(1)`。

#### NC-017 `[IDB_VERIFIED]` Forge `GameSessionState` 与 `MatchSettings.campaignUi` 消费全链

- **模块与 RVA**：Forge `0x27E4890`、`0x27E4380`、`0x27E1F10`、`0x27BD980`、`0x27BC660`。
- **关键反编译摘录（Forge `0x27E4890`, `0x27E4380`, `0x27E1F10`, `0x27BD980`）**：

```c
// Forge 0x27E4890 (VA 0x7FF7658E4890)
if ( memcmp(type, "GameSessionState", ...) == 0 && v6 == 16 ) {
  if ( DeserializeBondMessage<GameSessionState>(&v18, v23) )
    sub_7FF7658E4380(a1, v23); /*0x7ff7658e4987*/
}

// Forge 0x27E4380 (VA 0x7FF7658E4380)
if ( *(_BYTE *)(a1 + 1050) == 0 ) {
  v4 = *(_DWORD *)(a1 + 1224);
  if ( v4 == 0 || v4 == *(_DWORD *)(a2 + 168) ) { /*0x7ff7658e43f6*/ // GameSessionActivationNonce check
    sub_7FF7656D84D0(a1 + 1056, a2);
    if ( *(_DWORD *)(a1 + 620) == 3 && *(_DWORD *)(a2 + 32) == 4 ) {
      *(_BYTE *)(a1 + 1236) = 1; /*0x7ff7658e4480*/ // Postgame latch -> "MatchOverMovingToTransition"
    }
    *(_DWORD *)(a1 + 620) = *(_DWORD *)(a2 + 32);
    if ( *(_DWORD *)(a2 + 32) == 6 ) { /* "GameGrainDead" -> vt+40, 0x1C06F00(1) */ }
    else if ( *(_QWORD *)(a2 + 48) != 0 ) { // SessionReference present
      sub_7FF7658E0E90(a1 + 624, *(_QWORD *)(a2 + 48));
      if ( *(_BYTE *)(a1 + 568) == 0 && *(_QWORD *)(a1 + 640) != 0 ) (*vt+296)(a1);
      sub_7FF7658E1F10(a1); /*0x7ff7658e47d9*/
    }
    (*vt+312)(a1);
  } else {
    (*vt+80)(a1); if ( *(_BYTE *)(a1 + 1051) ) (*vt+104)(a1);
  }
}

// Forge 0x27E1F10 (VA 0x7FF7658E1F10)
if ( *(_DWORD *)(a1 + 620) == 7 && *(_BYTE *)(a1 + 569) == 0 && *(_QWORD *)(a1 + 640) != 0 ) {
  v4 = *(_QWORD *)(a1 + 1200); // MatchSettings*
  if ( v4 != 0 && (*(_DWORD *)(v4 + 5176) == 3 || *(_DWORD *)(v4 + 5176) == 5) )
    if ( session->vt+536() == 3 ) (*vt+304)(a1); /*0x7ff7658e205c*/
}

// Forge 0x27BD980 (VA 0x7FF7658BD980)
if ( a3 != 0 && (v6 = *(_QWORD *)(a3 + 5200)) != 0 && *(_QWORD *)(v6 + 8) != 0 ) {
  DeserializeBonded<CampaignClientState>(v7, v18); /*0x7ff7658bda02*/
  sub_7FF7658BC660(a1, a2, v18); /*0x7ff7658bda2b*/
} else {
  // 日志 "Cannot process campaign match settings -- critical values are absent!"
}
```

#### NC-018 `[IDB_VERIFIED]` 会话丢失、文档加入/离开与专用服务器 UDP 加入

- **模块与 RVA**：Forge `0x27D2CE0` / X1 `0x97328C` (`LostGSGID` / `JoinedOtherGame`)；Forge `0x27E3CC0`、`0x3284678/670/648` (`XboxLiveServicesWrapper` IAT)、`0x256D4C0 -> 0x27E3280 -> 0x256D601` (UDP Join)。详情与本地三元组拦截见 [游戏会话交接 KB §1、§3](../engine/04-gamesession-lan-handoff.md)。

---

## 6. 地图、任务与存档转场模型（任务 F）

### 6.1 Task F 六项核心资源与继承边界结论

1. **子图与下一任务的原生加载参数来源**：`[IDB_VERIFIED]`
   - **子图优先，再下一任务**：Forge `0xACFB00` 与 X1 `0x1F9C4BC` 共用逻辑 `nextMap = GetNextSubmap(mission, map)`；仅当返回 `-1` 时才调 `GetNextMission(mission)`（DS 为 `0x0F074B0`，`++index < 15` 并跳过首图 `-1` 的过场槽）并取新任务首地图 `GetFirstMap(nextMission)`。最终地图载入信息通过 `0xAD6040` / `0x811640` 读取。
2. **Loom 预载与正式任务启动的关系**：`[IDB_VERIFIED]`
   - `X1 0x2159380` 与 `Forge 0x135F7C0` 在满足 `(gameMode==1 && mission/campaign/map != -1 && !ScoreAttack() && !suppressionCheck)` 时可触发 Loom 后台预载（Forge 脚本 `LoomNextCampaignMission 0xACCD20 -> 0xACFB00 / 0x5E4CF0`，X1 `0x1F9C194 -> 0x1F9C4BC / 0x812D54`）；预载仅设后台请求标志，**不是**正式场景启动；正式换图由 `Forge 0xACFC70 -> 0xAD0240` 或服务端下发新 `MatchSettings` 驱动 `0x27BC660 -> 0x2289A60`。
3. **正常任务推进、重玩、回厅及主动退出的加载目标区别**：`[IDB_VERIFIED]`
   - 推进（Next）：目标为子图或下一可玩任务首图；重玩（Repeat）：`MissionId = currentMission`，DS `0x2785B30` 置 `LevelOffset = 0`（从头加载该任务）；主动退出/离场：`ClientLeaving(5)` 下 `Forge 0x255C1B0 -> 0xAD0630` 执行卸图加载主菜单 (`mainmenu` / `module stack 0x2559250 -> 0x2A0BAD0`)；**注意**若 Loom 正预载下一关而被主菜单或异图请求打断，`0x2A0BAD0` 在模式 2 失配可进入 `0x2A0A500` / 取消加载分支（MA §6，历史 D3D12 根因另文裁决，此处不作展开）。
4. **当前任务完成后的存档、进度与选关参数继承方式**：`[IDB_VERIFIED]`
   - **本轮未见**普通任务完成自动把主线推到下一任务的持久化写档强制链。`game_won` 在末子图调本地进度记录 `X1 0x22F81D8`（及 NetMsg `49`），DS `0x2785B30` 发出的任务更新仅保留**已解码的 `GameVariantOptions` 与 `CoreSaveLocalOverride`**，同时明确重置进度偏移与存档位。
5. **`CampaignSlotId`、`LevelOffset`、`ActiveZoneSet`、`SaveGameVersion` 在原生转场中的变化**：`[IDB_VERIFIED]`
   - **任务更新出站（DS `0x2785B30`）**：`TargetMission` 写入（`missing=0`）、**`LevelOffset = 0` (`missing=0`)**、**`ActiveZoneSet = ""` (`set=1`)**、**`CampaignSlotId.missing = 1`**、**`SaveGameVersion.missing = 1`**；若输入槽存在且为 `1` 或 `6`，改写变体串为 `"campaignarcade"`。
   - **进局/续玩入站（Forge `0x27BC660`）**：当 `CampaignSlotId != 0xFF` 时读 `ActiveZoneSet`（否则空串）；无 `saveBuffer` 则从第 `0` 关开始并按 **`LevelOffset` 次调 `0xAD78E0`** 步进至指定子图（`ScoreAttack` 对任务 `8/9` 另置 `"w2_campsite"` / `"plateau_start"`）；有 `saveBuffer` 时要求 **`*(saveBuffer + 296) >= 2`**、解码头（版本 `<7` 旧路或 `0xA6D930`）并将默认/传入 `SaveGameVersion`（若 `0` 则兜底 `19`）与 options 传给加载。
6. **任务推进是否需要客户端重选角色或重建网络连接**：`[UNPROVEN]`
   - DS 可在**同一物理进程与同一 `GSG/GameId`** 上通过 `15 -> 13 -> 16 -> 14` 完成下一任务启动；客户端选人UI触发点 `0x1326F21` 读取 `mgrState`、`resuming` 与 `player+0x544A`；UDP 会话重连与 Next/Repeat 下是否每关重建 `character_select` 在代码层面受状态与设置支配，原版在线真实默认序列 `[UNPROVEN]`。

---

### 6.2 资源转场与存档核心证据卡（`NC-019`..`NC-023`）

#### NC-019 `[IDB_VERIFIED]` Loom 预载与下关地图求值器

- **模块与 RVA**：Forge `0xACCD20` (`LoomNextCampaignMission`)、`0xACFB00` (求值器)、`0x5E4CF0` (`Loom` 后台设位，非 `0x6E4CF0`)、`0xACFC70 -> 0xAD0240` (正式切图)；X1 `0x1BAA1EA -> 0x1F9C194 -> 0x1F9C4BC / 0x812D54`。
- **关键反编译摘录（Forge `0xACFB00` & X1 `0x1F9C4BC`）**：

```c
// Forge 0xACFB00 (VA 0x7FF763BCFB00); X1 0x1F9C4BC (VA 0x141F9C4BC) 完全对称
v10 = sub_7FF763BD78E0(v8, v9); /*0x7ff763bcfb70*/ // GetNextSubmapInMission
*a2 = v10;
if ( v10 == -1 ) {
  v11 = sub_7FF763BD7C40(v7[55308]); /*0x7ff763bcfb82*/ // GetNextMission
  *a1 = v11; if ( v11 == -1 ) return 0;
  *a2 = sub_7FF763BD7680(v11); /*0x7ff763bcfb99*/       // GetFirstMapOfMission
} else {
  *a1 = v7[55308];
}
if ( *a2 == -1 ) return 1; /*0x7ff763bcfba8*/
return sub_7FF763BD6040(v13, *a2) ? (sub_7FF764201680(a3, v14), 1) : 0;
```

#### NC-020 `[IDB_VERIFIED]` 15 槽任务目录、`.bk2` 视频槽与主菜单冷同步

- **模块与 RVA**：DS `0xF046D0` (`qword_14641E888`, 步长 `564 B`) / `0xF074B0` / `0x1BDB360`；Forge `0xAD5430` / `0x1C09360` / `0xA777B0 -> 0x2A0BAD0` / `0x2559250 -> 0x2A0BAD0` / `0x255C1B0 -> 0xAD0630`。
- **关键机制**：`0xF074B0` 循环搜索任务索引 `1..14`，仅返回 `firstMap != -1` 的可玩任务；`.bk2` (`bink\%s\%s_%d.bk2`) 由独立视频机制解析（`cin_030/060/110/120` 映射详见 [目录源码](../../../src/AsarNexus.Contracts/Coop/CampaignCatalog.cs) `[CODE_VERIFIED]`）。

#### NC-021 `[IDB_VERIFIED]` DS `0x2785B30`：`CampaignMissionUpdate` 载荷字段全重置清单

- **模块与 RVA**：DS `0x2785B30` (`VA 0x142785B30`)。
- **关键反编译摘录（DS `0x2785B30`）**：

```c
// DS 0x2785B30 (VA 0x142785B30) 对栈上 192B CampaignClientState (v29..v41) 的真实写入
sub_1421F0E20(&v29); /*0x142785b76*/
DeserializeBonded<CampaignClientState>(*(a1 + 5200) + 8, &v29); /*0x142785b98*/
v29 = *a2;     // +0x00 MissionId = targetMission
v30 = 0;       // +0x04 MissionId.missing = 0
if ( v35 == 0 && (v34 == 6 || v34 == 1) ) { // CampaignSlotId.missing==0 && slot ∈ {1,6}
  sub_140C18C10(v25, off_144EEEBB8, Size); // off_144EEEBB8 -> "campaignarcade"
  v33 = 1;     // +0x30 GameVariantDefinition is_set = 1
}
v39 = 0;       // +0x80 LevelOffset = 0
v40 = 0;       // +0x84 LevelOffset.missing = 0
v35 = 1;       // +0x49 CampaignSlotId.missing = 1 (清空槽位)
sub_140C18C10(v27, "", 0); v38 = 1; // +0x58 ActiveZoneSet = "", +0x78 is_set = 1
v41 = 1;       // +0x8C SaveGameVersion.missing = 1 (清空版本)
CreateBonded<CampaignClientState>(&v29); /*0x142785d50*/
```

- **保留字段**：`+0x40 GameVariantOptions` 与 `+0x98 CoreSaveLocalOverride` 在反编译路径上保留解码值，未被上述清理改写。

#### NC-022 `[IDB_VERIFIED]` 自动检查点重载、合作续玩与存档写链

- **模块与 RVA**：DS `0x12D1D60` (`CheckpointLoadInitiated`)、`0x12D1F30`、`0xBCC120/0xBCC240`、`0x1129999 -> 0xBCC3E0` (`game_revert`)、`0x2824300 -> 0x2824230 -> 0xBC8BF0`、`0x12D2E20`、`0xE2EB10`、`0x208E060`、`0xE2E750 -> 0xE29F60 -> 0xF7E660` (`#84 SaveGame`)；Forge `0x27BC660`。
- **关键反编译摘录（DS `0x12D1D60` & Forge `0x27BC660`）**：

```c
// DS CheckpointAutoReload @ 0x12D1D60 (VA 0x1412D1D60)
if ( TlsOk && CampaignMode && sub_1412D16C0() && !sub_140ED8AF0() ) {
  v2 = (sub_1412D17D0() && (*(Value + 354144) & 1)) ? sub_1412F9CB0() : sub_1412F9C20();
  sub_1412D1F30(v2); /*0x1412d1e55*/ // 更新 lost (+0x56749) 并递减计数器 [88531] (+0x5674C)
  if ( Value[88531] == 0 ) {
    // 日志 "CheckpointLoadInitiated" -> 调 0xBCC120() 或 0xBCC240()
  }
}

// Forge ProcessCampaignClientState @ 0x27BC660 (VA 0x7FF7658BC660)
for ( ; v24 > 0; --v24 ) { v34 = sub_7FF763BD78E0(v25, v27); } // 按 LevelOffset 递进子图
if ( v34 != -1 ) v27 = v34;
if ( v88 ) { // resuming save buffer
  v39 = sub_7FF763B72630(); // null -> "the campaign save buffer was nullptr! Giving up!"
  if ( *(_DWORD *)(v39 + 296) < 2u ) // "The campaign header save version is unsupported! Giving up!"
  if ( *(_DWORD *)(v39 + 4) >= 7u && !sub_7FF763B6D930(v39, v219) ) // "Failed to decode the game state header options"
}
v56 = (v95 == 0) ? 19 : v95; // SaveGameVersion 缺省按 19
sub_7FF765389A60(1, v96, v27, v218, Source, v56); /*0x7ff7658bd313*/
```

#### NC-023 `[UNPROVEN]` 选人状态与网络连接在连续任务中的继承边界

- Forge `0x1326F21` 在联网下只读 `mgrState (3..7)`、`resuming (+0x65)` 与 `player+0x544A`（见 [选人与存储 KB §1.1](../engine/06-selection-ui-dual-storage.md)）；`Next/Repeat` 后是否重弹选人、是否强制重开连接、`SaveGame` 写盘是否必然发生在退出之前均 `[UNPROVEN]`。

#### NC-024 `[CODE_VERIFIED]` `CoreLobby` / `Party GUID` / `LobbyActivationNonce` 边界

- 所属模块 `Halo5Forge.exe`：`CoreLobby` (`0x390E020`) 持有 `+0x1D4 lobbyGuid`、`+0x1E4 nonce`（自 `JoinLobbyResponse`）、`+0x26E connected`、`+0x4C9 isLan`，切队经 `vt+0x78` (`0x25C5910`) 携带 32 位 Handle 与 XUID 发出；大厅订阅与游戏连接订阅（`GameConnectionHolders`）物理隔离（[CoreLobby KB §1–2](../engine/03-corelobby-fireteam.md)、[ServiceLink KB §3–4](../engine/02-servicelink-dispatcher.md)）。原版平台在 `S01`–`S12` 对 `Party GUID` 与 `LobbyActivationNonce` 的销毁或更新策略 `[UNPROVEN]`。

---

## 7. 与历史知识库及前期报告存在冲突的结论

> 按任务要求，发现的所有冲突均**在此独立列明原始证据与适用边界，不直接篡改现行 KB 文件或安全边界**。

| 历史陈述与出处 | 本轮原始证据与准确事实 | 影响与纠偏边界 | 相关证据 |
| :--- | :--- | :--- | :--- |
| **1. Forge `LoomNextCampaignMission` 后台入口 RVA**<br>（`MA §6` 与 `docs/knowledges/gameplay/01-coop-gameplay-contracts.md:161` 将其写作 `0x6E4CF0`） | `[IDB_VERIFIED]` `Halo5Forge.exe` 原函数 VA 为 `0x7FF7636E4CF0`，减去基址 `0x7FF763100000` 的真实 RVA 为 **`0x5E4CF0`**（调用点 `0xACCD8F` 指向 `0x5E4CF0`；`0x6E4CF0` 在同一 IDB 属无关函数）。 | 所有后续 Hook 或日志核对必须使用 **`0x5E4CF0`**，不可使用 `0x6E4CF0`。 | NC-019 |
| **2. 「有效会话引用」的歧义混读**<br>（`MA §4` 与 `05-localds-engine-wire.md §1.2`） | `[IDB_VERIFIED]` DS `HostEndGame::Transition (0x2523640)` 通过 `session->vt+80` (`0x22192A0`) 读取 **`HostGameSession+0x38` 的 16B `GameId`**；而 Xbox `MultiplayerSessionReference` 是 Forge `0x27E4380` 从 `GameSessionState +48` 拷贝至 `session+624` 的 `SCID/template/name` 三元组。 | 不可将 `DS vt+80 != 0` 等同于「存在 Xbox 会话文档引用」。 | NC-003, NC-017 |
| **3. `postgameUi == 4` 等同于玩家可见 PGCR 的简写**<br>（`01-coop-gameplay-contracts.md §4`） | `[IDB_VERIFIED]` Forge `0x1DDECA0 (@0x1DDEDE5)`（与 X1 `0x10EBE10`）写 `0x6415D98 = 4` 后，**仍要求 `dword_6415D68 != -1`**（事件 ID 有效）才会调用 `0x1DDCF30` 派发窗口；且窗口控件绑定与最终像素可见仍依赖 Noesis/数据。 | `op 12 postgameUi==4` 仅代表引擎到达 UI 路由状态 `4`，不能等价为「屏幕已画出可交互 PGCR」。 | NC-009, NC-010 |
| **4. 误将 `dword_1449DA890` / `dword_7FF7694D5C54` 视作 PGCR UI 或将其与断联分支混用** | `[IDB_VERIFIED]` 交叉引用与字符串表核实，`X1 0x49DA890` / `Forge 0x63D5C54` 为 **`"unknownLobbyError"`** 错误弹窗 ID；`ClientEndGame::Update` (`0x25AE3A0`/`0x2561330`) 与 `CampaignEndGameAction` 仅在 `session == 0 \|\| vt+344 != 0`（会话失效）时调用 `0xF5A950`/`0x1C768B0` 弹出该框。 | 该常量绝非 PGCR 屏幕；实机看到 `"unknownLobbyError"` 代表会话异常或空会话触发了断联兜底。 | NC-006, NC-012 |
| **5. 历史遗留 DS RVA 错配（`0x25252B0` / `0x2527ED0`）** | `[IDB_VERIFIED]` DS 构造器 `0x208C190` 与虚表解析证明：`0x25252B0` 是 **`HostEndGame::Enter`**（`0x3BC0D10`），并非 `HostTeardown::Enter`（后者是 **`0x2554B00`**, `0x3BC1460`）；`0x2527ED0/0x2528090` (`0x3BC11F8`) 属于 **`ClientLeaving`** (`clientleavinghandler.cpp`)，而 **`HostStarting`** (`0x3BC1410`) 为 `0x25539C0/B40/880`。 | 任何基于 DS 虚表的观测/断路定位必须以 `0x208C190` 注册结果与真实函数名称为准。 | NC-002, NC-025 |
| **6. Revived「普通战役稳回厅 / 首见 `15` 停服」 vs 原生续局分支**<br>（`01-coop-gameplay-contracts.md §4-5`、`05-localds-engine-wire.md §1.2`） | `[IDB_VERIFIED]` 三端原生存在 `15 -> 13` 同一 `GSG` 连续换代路径（满足成员 `>0`、有效 `GameId`、`+80=-1` 且新 `MatchId != +5592`）；Revived 将非终章普通战役设计为首见 `15` `Draining` 停服回 `theater_lobby` 属于**本仓既有产品/兼容契约 (`[CODE_VERIFIED]`)**，并非原版引擎对有效会话的唯一可达出口。 | 架构审查时需分清「原生静态可达续局条件」与「Revived 回厅体验设计」。 | NC-003, NC-014 |
| **7. `SaveGameVersion = 19` vs `0x2785B30` 置 `missing=1`**<br>（`05-localds` §2、`06-selection-ui` §3.2） | `[IDB_VERIFIED]` 零售检查点保存与恢复确实核对版本 `19`；但在 DS `HostEndGame` 的 `0x2785B30`（生成 `CampaignMissionUpdate`）中，引擎会显式清除 `CampaignSlotId.missing=1` 与 `SaveGameVersion.missing=1` 并设 `LevelOffset=0`。 | 两者分属「中断检查点续玩」与「Next/Repeat 全新推关」两条独立载荷生产链，并无矛盾但不可混淆适用场景。 | NC-021, NC-022 |
| **8. UI 动作域 vs NetMsg `47` 反转映射，以及 `QuitToMenu` 如何解除 `+88` 阻塞** | `[IDB_VERIFIED]` CUI 注册 `Leave=0, Repeat=1, Next=2, Quit=3`；而 `CampaignEndGameAction` 对远端 NetMsg `47` 将 `1<->2` 对调（`Repeat->2`, `Next->1`），且仅当 `Quit (3)` 走 `0x10EB500 / 0x1DDE280` 关窗触发 `Action(0)->+89=1` 时才会连同 `+90=1` 放行 `4 -> 5`。 | 审查 PGCR 与 Msg `47` 协议实现时严禁混用 UI `1/2` 与网络 `1/2`。 | NC-007, NC-010..012 |

---

## 8. 尚未证实的行为与证据缺口（`[UNPROVEN]`）

1. **原版零售在线产品表现（`S01`–`S12` 全场景）** `[UNPROVEN]`：
   - 缺乏原版 Xbox One / PC 联机实机录屏与按键轨迹，无法断言 `S01`–`S12` 中过场 `.bk2` 在不同席位如何插播、PGCR 在零售计分模式下具体哪几位玩家能看见与点击哪个按钮、按钮可用权限是否限于房主，以及战斗中退局是否弹提示或写新检查点。
2. **微软平台服务端内部事务与发布顺序** `[UNPROVEN]`：
   - 无法证实微软 Halo 5 服务端在收到 `GameHostStateUpdate` (Field `11`) 后如何去重 `CampaignMissionNonce`、如何分配新 `MatchId`、在什么时序下写入 `GameSessionState.MatchSettings`、是否保持原 `GameSessionGrainId`/`MultiplayerSessionReference`、以及多人 PGCR 各自点击 `Next/Repeat/Quit` 时服务端或房主如何仲裁冲突。
3. **客户端直接消费 `Field 11` 与 `0xA41680` 上游连接** `[UNPROVEN]`：
   - Forge 版 NetProtocol 导出含 `GameHostStateUpdate` 解码函数（`0xA41680`），但本轮静态跟踪未见 `CoreGameSession` 直接消费 `GameHostStateUpdate` Field `11` 或比对 `CampaignMissionNonce`，已证实的客户端战役切换全量入口是 **`GameSessionState -> MatchSettings.campaignUi`**（`0x27BD980 -> 0x27BC660`）。
4. **部分异步写者与极端收尾细节** `[UNPROVEN]`：
   - `HostTeardown` 的 `+88` / `+92` 异步收尾写者、实际进程彻底退出的精确阻塞点、`ClientEndGame Action 4` 的上游触发源、以及 X1 全镜像所有 `game_dispose`/`new_map` 复位调用者尚未穷尽枚举；`GameHostHeartbeat` 与 `ExitExperience` 请求在线上的完整动态 URI 主机与必填字段亦缺原版抓包。
5. **连续多局下的选人、存档提交与 UDP 重用组合** `[UNPROVEN]`：
   - 虽然静态代码表明 DS 同 `GSG` 支持 `15 -> 13 -> 16 -> 14` 且 Forge 有同订阅二次 `stage=7` 预备通路，但原版在线推进一关后究竟复用了同一 UDP 连接/选人结果还是重建会话与重弹 `character_select`、以及 `Auto/Challenge.gs` 等合作存档槽在过关与退局时的准确提交顺序，均仍需合法实机验证补齐。

---

## 附：现行知识库 `FT-*` 安全边界映射核销声明

本参考模型仅提供原生行为取证，**不解除任何既有工程不变式**；涉及 [`ft-invariants-matrix.md`](../diagnostics/ft-invariants-matrix.md) 的对应关系：`NC-009/010` 关联 `FT-ID-03/06`，`NC-015..018` 关联 `FT-CL-03/04`、`FT-SL-02/03`、`FT-GS-01..08`，`NC-001..005/013/014` 关联 `FT-DS-05..08`，`NC-021..023` 关联 `FT-DS-04`、`FT-ST-01..06`。
