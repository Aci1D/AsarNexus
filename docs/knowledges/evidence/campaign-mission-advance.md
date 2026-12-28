# 证据：合作战役完赛与 MissionAdvance 三端对照（2026-11-25）

> **证据附录**：原始取证记录，按原文保留；其中的日期、基线提交和候选包均为当时的值。已沉淀的结论见 [`docs/knowledges/`](../INDEX.md) 各主题页，以主题页为准。

2026-11-25 · `main` · 基线 `c33c8ec1ca0e341511419f93872eaa05d61a5962` · 供 Carbon High 裁决

本轮为只读取证，引用的实机记录来自 2026-11-24 修复前的双玩家事故。

下文 `DS` 对应 `halo5server.exe`，`Forge` 对应 `Halo5Forge.exe`，`X1` 对应 `game_Release.exe`。逆向坐标均为所属模块 RVA，对象偏移另标。`[IDB_VERIFIED]` 描述静态代码已证行为，`[CODE_VERIFIED]` 描述 Revived 基线代码，`[LIVE_VERIFIED]` 描述同轮原始记录，推论及待证项单列。取证使用 `artifacts/tmp/mission-advance-idb-e719d5071014/` 的五份 IDB 副本，关闭自动分析，文本摘录中的 `FUNCTION`、`DIS` 和 `XREF` 可按 RVA 复查。

## 1. 原版 X1、Forge、DS 三端完赛行为对照

| 环节 | X1 原生 | Forge 原生 | DS 原生 |
| :--- | :--- | :--- | :--- |
| 完赛入口 | `[IDB_VERIFIED]` `0x2159FF8` 为 `game_won` 锚点。`game_end 0x2159380` 分计分结算和后续转场，结算请求为 `0x2158F80`。 | `[IDB_VERIFIED]` `0x1363FE0` 为 `game_won` 锚点。客户端 `game_end 0x135F7C0` 在计分、当前任务无后续子图及其他原生条件通过时调用 `0x135EC30`。 | `[IDB_VERIFIED]` `0x12D4490` 置 `game+0x56758`，尾跳 `0x12CFD00(5)`。`0x2526460` 与 `0x25261B0` 将宿主从 `14` 排队转入 `15`。 |
| 计分结算 | `[IDB_VERIFIED]` `ClientEndGame` 的 `0x25ADC80`／`0x25AE3A0` 分派与等待 UI，`0x25AD5EC`、`0x25AD150` 分离用户动作与状态切换。 | `[IDB_VERIFIED]` `0x2560DC0` 经原生 activity、计分和 UI 条件分派到 `0x1DDECA0`，写 `0x6415D98=4`。`0x2561330`／`0x255F9E0` 检查出场锁存。 | `[IDB_VERIFIED]` `HostEndGame::Update 0x2525E10` 保留计分等待和显式任务请求入口。DS 记录不能证明客户端窗口呈现。 |
| 宿主推进 | `[IDB_VERIFIED]` `0x2592800` 查本地就绪 `0x21592A8` 和计分 `0x7FE7C4`。`0x2591138` 处理 Next／Repeat／MatchOver，`0x2337234` 构造 nonce。 | `[IDB_VERIFIED]` `HostEndGame::Update 0x256A7D0` 使用相同的分流结构。`0x25683A0` 处理任务更新和终章路径。`0x256A9B2` 位于宿主处理器。 | `[IDB_VERIFIED]` `0x2523980` 选择并请求下一任务。有效会话引用下，`0x2523640` 等新的非零 `matchId` 才排队回 `13`，终章走清理分支。 |

静态依据分别见 `x1-traces.txt`、`x1-client-pgcr.txt`、`x1-state-edges.txt`、`forge-anchors.txt`、`forge-session-looms.txt` 和 `ds-anchors.txt`、`ds-state-edges.txt`。表中的 X1 客户端结论来自 X1 IDB，界面实际呈现和在线服务行为仍待实机证据。

## 2. 原生函数与字段读写者证据表

| 对象／字段 | 写入者与触发 | 读取与作用 |
| :--- | :--- | :--- |
| DS `game+0x56758`／`+0x56750`／`+0x56754` | `[IDB_VERIFIED]` `0x12D4490` 写通关位后调用 `0x12CFD00(5)`，后者写结束请求和理由，重置处理就绪位。`0x12CFBF0`、`0x12D0D20` 清通关位。 | `0x12D1D40` 读通关位。宿主 `0x2526460` 还能因零 peer 置退出位，故 lifecycle 跃迁本身不能用作通关判据。 |
| DS lifecycle `0x6A6A948`／world | `[IDB_VERIFIED]` `0x2526460` 置旧处理器 `+80 & 4`，`0x25261B0` 通过同步门控后用 `0x212B4C0` 排队状态 `15`。`0x212B7F0` 的顺序是旧 Exit（虚表 `+56`）、写 lifecycle、新 Enter（虚表 `+48`）。 | `0x212B900` 执行排队状态。旧 `HostInGame::Exit 0x25263A0` 的条件中止路径经 `0x2099D60 → 0x20993C0 → 0x2151740` 先写 `world+32=1`，窗口内可得到 `(14,1)`。旧 Exit 在目标 `15` 时另调 `0x2148BD0`，最后经 `0x209AAE0` 置全局状态位。 |
| DS／Forge／X1 `game+0x56750/+0x56751/+0x5675B` | `[IDB_VERIFIED]` DS `0x12CFD00` 置请求、清处理位。`0x12B2B90` 依次经 `0x12CF3D0(5)` 置请求和 `+0x56751`，经 `0x12CFCE0` 置 `+0x5675B`。`0x13D9000` 也调用 `0x12CFCE0`。Forge `0x135F7C0` 置请求并清 `+0x56751/+0x5675B`，`0x135EF50`、`0x135EF90`、`0x135F610` 置 `+0x56751`。`0x131CDC0` 通过 `0x135EF50(5)` 后调 `0x135F790` 置 `+0x5675B`，`0x142D480` 在其末子图分支也调用该写者。X1 `0x21593F1` 置请求并清 `+0x56751`，`0x2159236` 可置 `+0x56751`，`0x2173E39`、`0x21D8EA6` 可置 `+0x5675B`。 | DS `0x12CF660`、Forge `0x135F170`、X1 `0x21592A8` 均要求三位非零。三端 `HostEndGame::Update` 还各自检查 Score Attack。Forge 另有 `0x27C2C20+0x8A` 读同一就绪谓词。 |
| DS 任务／子图 | `[IDB_VERIFIED]` `0x2523980` 读取当前任务，`1=Next` 调 `0x0F074B0`、`2=Repeat` 沿用当前任务。显式入口 `0x2505BD0 → 0x208DD30 → 0x2523980`。 | `0x0F06F70` 查同一任务内的下一子图，末图返回 `-1`。`0x0F074B0` 查下一可玩任务，跳过首地图为 `-1` 的过场槽。 |
| DS `HostEndGame` handler `+80/+84/+85/+86` | `[IDB_VERIFIED]` `0x25252B0` 初始化 `+80=-1`、其余清零，并可置 `+86` 等待 MatchOver。`0x2523980` 置请求在途 `+84`，无后续任务时改置 `+85=1/+80=0`。`0x2523090` 在成功时置 `+85`，两种结果均清 `+84`。`0x25231E0` 清 `+86`。 | `0x2523980` 在 `+84` 或 `+85` 非零时跳过请求，`0x2523640` 在 `+86` 非零时暂不退出，随后用 `+80` 区分换代与拆毁。 |
| DS `HostGameSession+5224/+5552/+5576/+5592`（十进制） | `[IDB_VERIFIED]` `0x2214B40` 拷贝更新后 `MatchSettings` 中的 `matchId` 到 `+5224` 槽，`0x22196A0` 建 `+5552` 任务更新并递增 nonce，`0x221B900` 递增序号 `+5576`，`0x2219BD0` 写已接受 ID 到 `+5592`。 | `0x2219250` 读取任务 nonce 或返 0。`0x2219CE0` 比较当前非零 `matchId` 和已接受 ID。`0x2523640` 的有效会话引用分支以该比较作为回 `13` 的门槛。 |
| Forge PGCR `0x6415D98` 与客户端 handler `+88/+89/+90` | `[IDB_VERIFIED]` `0x1DDECA0` 分派写 UI 状态 `4`，`0x1DDE280` 走关闭路径。`0x2561330` 在计分分支检查 `+89` 并更新 `+88`。X1 `0x25AD5EC` 在动作 `0` 置 `+89`，动作 `4` 置 `+90/+88`。 | Forge `0x255F9E0`／X1 `0x25AD150` 在 `+88` 置位后按 `+90` 选择 `ClientPreGame(1)` 或 `ClientLeaving(5)`。 |

详细锚点见 `ds-final-links.txt`、`ds-hostend-producer.txt`、`ds-closeout.txt`、`ds-anchors.txt`、`ds-audit-writers.txt`、`forge-audit-tail.txt`、`x1-audit-tail.txt`、`x1-audit-writers.txt` 及 DS 与 Forge 的 `*-audit-boundary.txt`。`[UNPROVEN]` V4 规格所记的采样间隔缺少证明其为通用时序的约束。

## 3. CampaignMissionUpdate 生产、运输、消费调用链

1. **协议结构** `[IDB_VERIFIED]` `[CODE_VERIFIED]`。DS 版 `NetProtocolCpp_release.dll` 的 `0x7A010`／`0x7A100` 提供任务 nonce 和更新对象元数据。`GameHostStateUpdate` Field `0` 为 `state`，`1` 为 `matchCompletedReason`，`8` 为 `matchId`，`11` 为可空 `campaignMissionUpdate`，`13` 为 `sequenceId`，`14` 为 `shutdownReason`。Field `11` 的子字段 `0` 为 Int32 `campaignMissionNonce`，`1` 为 bonded `clientData`。`clientData` 的业务类型为 `CampaignClientState`，Field `0..7` 依次为 `MissionId`、`GameVariantDefinition`、`GameVariantOptions`、`CampaignSlotId`、`ActiveZoneSet`、`LevelOffset`、`SaveGameVersion`、`CoreSaveLocalOverride`。字段号以 `ForgeMatchCodec.cs:110–116,154–164`、`ForgeCampaignCodec.cs:44–83`、`BondWireSuite.cs:319–346` 和 `npds-schema.txt` 对照。
2. **DS 构造与发送** `[IDB_VERIFIED]`。自动 Next 从 `0x2525E10` 进入 `0x2523980`，在有可用任务时从 `0x2523AC7` 经 `HostGameSession` 虚表 `0x3BFB8B0 + 0x138` 调 `0x22196A0`。后者要求 `host+5296=1`、`host+5440=5`，其中 `5` 是 Bond `InGame`。`host+5552` 从空初始化时，任务 nonce 从 0 递增为 1，后续调用继续递增。`0x2785B30` 读取当前 `MatchSettings.campaignUi.clientData`，以 `DeserializeBonded<CampaignClientState>` 解码，写目标任务及续玩相关状态，调用 `CreateBonded<CampaignClientState>` 写任务更新对象 `+8`。`0x221B900` 搬运含 nullable `+112` 的更新并写序号，`0x2200CE0` 调 DS NetProtocol `0x96CCA0` 序列化并发 PUT。证据见 `ds-hostend-producer.txt`、`ds-state-edges.txt`、`ds-readers.txt`、`ds-anchors.txt`。
3. **回执与 DS 消费** `[IDB_VERIFIED]`。`0x2215DB0` 消费成功／失败。成功经 `0x25249B0 → 0x2523090` 强制心跳并写任务请求完成位，失败记录错误并可再次请求。新 `MatchSettings` 的接收路径为 `0x2216390 → 0x221B030 → 0x2214B40`。有效会话引用下，`0x2523640 → 0x2219CE0` 检查新旧 ID，未通过时报 `WaitingForMatchId`。`0x2219BD0` 才推进已接受的 ID。`0x2219250` 是 DS 侧 nonce 读取器，本轮未证实平台的旧／新 nonce 比较。证据见 `ds-anchors.txt`、`ds-state-edges.txt`、`ds-closeout.txt`、`ds-final-links.txt`。
4. **平台业务处理** `[INFERRED]`。有原生会话引用的非终章路径需要一个能产生并交付新 `MatchSettings`／`matchId` 的对端。任务更新携带的 nonce 和 bonded campaign 数据为该业务提供输入。`[UNPROVEN]` 原版平台的去重、回执与发布的相对顺序、哪些更新嵌入 `GameSessionState`、是否保持原会话引用，均无平台实现或原版网络捕获可确认。
5. **Forge 已证消费边界** `[IDB_VERIFIED]`。`0x27E4890+0xE5` 经 IAT `0x32841D0` 解外层 `GameSessionState`。`0x27E4380` 门控外层 activation nonce，复制快照并处理 stage／会话引用。`0x27E1F10` 有 stage `7` 和 `MatchSettings` 的预备路径。`0x27BD980+0x82` 解 `MatchSettings+5200` 下的 `campaignUi.clientData` 并交给 `0x27BC660`。`0x2431640`、`0x2625BA0` 也调用 `DeserializeBonded<CampaignClientState>`。Forge 版 NetProtocol 有 `GameHostStateUpdate` 解码 `0xA41680` 和 `DeserializeBonded` `0xA4CC10`，`[UNPROVEN]` 当前所追客户端链是否解 `SessionDetails` 内的 Field `11` 或比较其 nonce。外层 activation nonce、任务 nonce、`MatchSettings.matchId` 分别对应会话接收、任务更新、DS 换代。证据见 `forge-consume-detail.txt`、`forge-closeout.txt`、`forge-platform-loom.txt`、`npforge-layout.txt`。

`[IDB_VERIFIED]` `WaitingForMissionAdvance` 在自动生成任务更新之前检查本地就绪和计分。已有有效引用的 DS 发送成功后，等待新 `matchId` 的分支为 `WaitingForMatchId`。已追到的两处等待门槛所读字段不同。

## 4. 普通战役、计分战役、终章及早退的状态转移对照

| 情形 | 进入与分流 | 退出条件及结果 |
| :--- | :--- | :--- |
| 普通非终章 | `[IDB_VERIFIED]` DS `14 → 15`。无 abort、Campaign、三个位就绪且计分谓词为假时自动 Next。正常客户端有 `ClientEndGame(4) → ClientPreGame(1)` 分支。 | DS 仍有成员且引用有效时，`+86=0`、`+80=-1` 且当前 `matchId` 非零并与已接受值不同时，`0x2523640` 通过 `0x212B4C0` 排队 `13`。入口继续按新会话设置预备。当前引用缺失的子分支直接选 `13`。 |
| 计分非终章 | `[IDB_VERIFIED]` 原生 host 的计分谓词可让自动 Next 停在 `15`。DS `0x2505BD0`、Forge `0x2079390`、X1 `0x251E66C` 有进入各自任务处理器的显式路径。客户端计分、末子图及原生 UI 门槛决定结算路径。 | 明确的 Next／Repeat 请求进入任务发送链。`[UNPROVEN]` 原版在线计分用户动作如何汇聚到 host 的显式请求，以及什么情况下产品界面允许继续或重开。 |
| PGCR 用户离开 | `[IDB_VERIFIED]` Forge 退出处理 `0x255FAD0` 有 `0x1DDE280` 清理路径。X1 `0x25AD5EC` 动作 `4` 可直接置离场锁存。 | Forge `0x255F9E0` 与 X1 `0x25AD150` 按 `+90` 选择 `1` 或 `5`。`[UNPROVEN]` 现有事故里实际派发了哪种动作，以及计分模式本身是否决定该锁存。 |
| 终章 | `[IDB_VERIFIED]` Next 实际求值且 `0x0F074B0` 返回 `-1` 时，DS `0x2523980` 通过 `0x2129080(..., 2, ...)` 发 MatchOver，写 `+85=1/+80=0`。X1 `0x2591138` 有对应的 MatchOver 执行。 | DS `0x2523640` 在 `+86=0`、仍有成员、原生会话引用有效、`+80 != -1` 时进 `17`。零成员和缺引用支路另有选择。仅到达战役最后一张地图不能推出已进入该分支。 |
| 早退、失败或异常断连 | `[IDB_VERIFIED]` DS `0x2526460` 零 peer 或原生结束条件均可置退出位。`0x2525E10` 写入 `0x2523BB0` 返回的非 `-1` abort 原因。非战役类型 `3/5` 的 Custom／Forge 分支也可写 `+80=0`，该分支计时阈值为 `0x1388`。 | DS 有成员及有效引用时非 `-1` 原因进 `17`。零成员时按 `0x5844E43` 选 `17` 或 `12`，后一分支重置 `+80=-1`。Forge `0x27D2CE0` 与 X1 `0x97328C` 有 LostGSGID 路径。Forge `ClientLeaving` 的卸图入口见 `0x255C1B0 → 0xAD0630`。 |

表列出 DS `0x2523640` 的退出分支及 `+86`、引用和新 ID 等等待条件。`[INFERRED]` 在 `15` 终止进程会截断剩余的本地更新与 `13` 预备路径。该项只判定代码可达性。静态证据见 `ds-anchors.txt`、`ds-state-edges.txt`、`ds-hostend-producer.txt`、`forge-platform-loom.txt`、`x1-state-edges.txt`。

## 6. 支持现有假设的证据

- `[IDB_VERIFIED]` 原生非终章有「任务请求 → PUT 回执 → 新 `MatchSettings.matchId` → `15 → 13`」链，终章有 MatchOver 和拆毁原因。`[CODE_VERIFIED]` 当前平台 shim 对 PUT 回成功且不消费业务体，当前宿主首见 `15` 即进入停止流程。平台业务消费和进程生命周期各自构成一个能力缺口。见 §2–5。
- `[IDB_VERIFIED]` Forge `LoomNextCampaignMission` 脚本注册 `0x9162A5 → 0xACCD20`，经 `0xACFB00` 查下一任务、`0x6E4CF0` 发后台预载。冷同步 `0x2A0BAD0` 的实参来自主菜单 module stack 入口 `0x2559250`（调用 `0x2559337`）或通用地图同步 `0xA777B0`（调用 `0xA778D4`）。入口先经 `0x2A07A60` 切加载模式，在模式查询返回 `2` 时比较加载目标。初次失配可触发 `0x2A0A500`，再次比对失败才进入 `Cancelling current load` 循环，循环推进 `0x6E4EA0` 与 `0x2A08F70`。`0x2A0BCC4 → 0x29EFDC0 → 0x29EFC40` 的预提升早于 Stage 7/8（`0x2A0BE63`／`0x2A0BE83`）。这些条件允许不同地图请求替换正在进行的加载。见 `forge-closeout.txt`、`forge-traces.txt`、`forge-final-links.txt`。
- `[INFERRED]` 现役结束流程若在下一任务准备期间使原生会话丢失，有走 `ClientLeaving`、卸图并进入主菜单冷同步的可能。`[UNPROVEN]` `ClearGame`、LostGSGID、停服和冷同步之间的事故级调用者，及正常原生推进是否经过同一取消分支。`0x27D2CE0` 和 `0x255C1B0 → 0xAD0630` 只锚定退图可达性。

### 同一事故的证据对齐

2026-11-24（台北时间），Forge PID `47420`，进程创建 FILETIME `134400026574032513`，诊断会话 `e4485630ccaf449cb8301b9732473445`。LocalDS PID `7616`，创建 FILETIME `134400027023439139`，运行目录 `ds-1-83f0d83ebddc4b45aa2`。DS 日志在 `%LOCALAPPDATA%/AsarNexus/ds-runs/<运行目录>/dsprobe.log`，Forge 文件在 `%LOCALAPPDATA%/AsarNexus/diagnostics/<诊断会话>/`。对局 `GSG=0xDA36D070`，`GameId=b1b33b61-b0f0-4139-b487-7f1a03e1e7fb`，地图 `w1_miningtown`，mission `3`。事故材料排除了 11-25 的 1P 样本与仓库 11-22 的 `artifacts/live-v1` 记录。

| 证据层 | 同轮原始记录与限制 |
| :--- | :--- |
| DS 进图、通关及原生消费 | `[LIVE_VERIFIED]` `dsprobe.log:7,29,108` 为地图和 DSR1 管道身份，`:110` 确认 `campaignnormal`、`arcade=0`，`:599–604` 为双玩家 DTMS 检查点上传，`:653` 于 tick `51846921` 锁存 won，`:665` 仍为 lifecycle `15`、Bond hostState `5`、成员 `2`（`mgrValid=1/mgrState=9`），`:666–667` 为协议关闭与断管。`[UNPROVEN]` 最后一次宿主决策缺终局 DSR1 原始帧或 `0x6A84A20` 双读。 |
| PUT 与心跳 | `[LIVE_VERIFIED]` `dsprobe.log:655–657` 拦截 seq `76` PUT 并记录 `state-result success=1`，`:659–664` 紧接成功心跳。返回栈 `0x2214FD9,0x2200D9E,0x221BBC7,0x22197B8,0x2523ACD,0x2526010` 落在任务更新发送链。`[INFERRED]` 请求走过已证的原生生产分支。`[UNPROVEN]` 本次实际 Field `11`、nonce 和平台应用情况缺 PUT 正文。 |
| Loom 和重载 | `[LIVE_VERIFIED]` `render-47420.jsonl:942` 的开局观测为 `expectedNext=4199692`、`preloadMap=4294967295`。`:5594` 至 `:5795` 记录对应的材料事件。V4 同期材料审计（原规格附件 `.system_generated/steps/198/output.txt` 的 `Cluster 1/2`）将 `22:10:17.687–18.106` 对到预载 `w1_unconfirmed_reports` 的取消材料簇，将 `22:10:21.369–23.211` 对到主菜单同步簇。其中 `0x2A05D19` 为既有审计标出的取消释放回调返回点。`[UNPROVEN]` 需要能把取消分支发起者与同代次命令对齐的上游栈。 |
| 首次异常 | `[LIVE_VERIFIED]` `Microsoft-Windows-AppModel-Runtime/Admin` Event `217`、记录 `68543`，LocalDS 容器于 `22:10:14.3607693` 销毁。`game-47420.jsonl:341,343` 首次异常对应 `22:10:23.543356`，相隔约 `9.18 s`。`exception-47420.dmp` ExceptionStream 为 TID `40104`、`0xC0000005`、`D3D12Core.dll+0x23BF54`，读 `0xCC`，`RDX=0`。`render-47420.jsonl:5799` 的 Early-Z PSO 五种着色器指针／长度均为 0，返回 `0x80070057`，Forge 调用点 `0x157D5F3`。`:5801` 的后续退出栈含 `0x158406A → 0x1582442 → … → 0x156ACF5`。`mainmenu`／`ClientPreGame`／`game_tick=38` 沿用同轮既有转储取证。 |
| Forge 终局与界面 | `[LIVE_VERIFIED]` `render-47420.jsonl:942–945` 是开局观测。该日志恰有 `4096` 条 `engine.event`，其中 `3956` 条是 `campaign.player-voice`，末条在 `:5099`、tick `51664437`，早于 `CampaignWon`。独立渲染材料记录随后仍可见。用户至今未正常看到合作 PGCR，归入画面与交互观察。`[UNPROVEN]` 事故终局的 `endRequested/endReason`、`advanceRequested/terminalRequested`、`pendingMission/pendingMap/expectedNext`、`reportAcknowledged/endComplete`、`postgameUi`、`campaign.report-window-state`、`campaign.local-report-published/consumed`、`campaign.score-attack-auto-advance` 及实际点位命中。 |
| 托管控制和 Action 28 邮箱 | `[UNPROVEN]` 缺同代次 Agent/HostSnapshot、StopMatch 开始与结束、Action 3/27 提交与 `Applied`、完整 Action 28 `seq/path/typeName/RoomRevision`。进程销毁和空 PSO 的时序可对齐，动作触发顺序仍缺记录。 |

## 7. 反驳现有假设的证据

- `[IDB_VERIFIED]` `15` 既有下一任务预备也有拆毁出口。`0x2523640` 用会话引用、`matchId`、成员数及原因分流。`[LIVE_VERIFIED]` 同轮 `15` 时仍见两名成员，零成员条件在该采样点不成立。见 §4、§6。
- `[IDB_VERIFIED]` Forge `0x256A9B2` 归属宿主 handler，覆盖只发生在本地就绪 gate 通过以后。X1 保留本地就绪和计分等待，`0x2591138 → 0x2337234` 有任务 nonce 生产路径。点位 5 的兼容必要性与平台缺口对它的影响仍待裁决。见 §1、§5。
- `[IDB_VERIFIED]` `clientData` 解码者存在，但已证 Forge 消费具体来自 `MatchSettings.campaignUi`。`[CODE_VERIFIED]` 金样和 `/gamehoststate` 成功回执只覆盖各自的编码和传输层。`[UNPROVEN]` 将两者合并为内层 Field `11` 已消费结论缺直接证据。见 §3、§5。
- `[LIVE_VERIFIED]` 事故属于 `campaignnormal`，可用于核对普通任务推进与回厅渲染。计分 PGCR 的自然呈现及离开仍需要计分样本。见 §4、§6。
- `[LIVE_VERIFIED]` 首次致命访问违例落在主菜单 Early-Z 渲染链。`[IDB_VERIFIED]` 知识库的 PGCR `0x1767650 → 0x135F930` 空指针路径属于另一条静态可达路径。这轮崩溃栈无法证明 PGCR 发生，也无法确定撤防是 PC 版事故的首因。见 §6 及 [玩法契约 §4–5](../gameplay/01-coop-gameplay-contracts.md)。

## 8. 缺失证据与最小追加取证需求

| 要判定的问题 | 最小证据 |
| :--- | :--- |
| 平台如何从任务更新推动原生换代 | `[UNPROVEN]` 一组同会话的原版非终章成功事务，包含 DS PUT 的 Field `11`、响应、随后返回的新 `MatchSettings`／`matchId`、Forge 收到的外层文档。保留实际先后及三种独立标识。 |
| Forge 是否直接读 Field `11`，点 5 是否需要 | `[UNPROVEN]` Forge `GameSessionState` 收到更新到实际任务切换的调用／字段读取，另需原生点 5 前的三位就绪值与计分谓词、显式任务请求来源。已有 NetProtocol 导出不足以判定。 |
| 本轮事故是谁先结束会话、谁取消 Loom | `[UNPROVEN]` 同代次四路流水。A 为 Agent/HostSnapshot 与 StopMatch，B 为 Forge 的 `op 12/41`、场景和首次取消调用者/目标图，C 为 Action 28 与 ClearGame/撤防关联，D 为末帧 DSR1／原生成员及 PUT 正文。按 PID、创建时间、`GSG/GameId`、房间和对局代次关联。 |
| PGCR 实际能否正常呈现与退出 | `[UNPROVEN]` 已存在的或经单独授权采集的计分自然完赛样本，须覆盖 `postgameUi`、窗口状态、报告发布和消费、用户动作及出场锁存。普通非终章、计分非终章和终章分别保存关键边界。已有开局截面及耗尽的通用事件配额不能覆盖终局。 |

审计核对 `FT-GL-02/05`、`FT-GS-07/08`、`FT-DS-05..09`、`FT-RD-01` 与 PB-5、PB-8。观察结果涉及主线程快照、回厅 `Applied`、停服时的资源所有权及冷同步引用语义，现有不变式保持原文。 [FT 矩阵](../diagnostics/ft-invariants-matrix.md) · [排障手册](../diagnostics/troubleshooting-playbooks.md)
