# 05｜`halo5server.exe`（LocalDS）引擎生命周期、协议翻译与成员表契约

> 定位：只记录 `halo5server.exe`（`97230`：`TimeDateStamp = 0x5A965B9D`、`SizeOfImage = 0x7DB4000`）及其伴生模块 `ServiceLink_release.dll`（`0x5A965898`, `0x234000`）与 `NetProtocolCpp_release.dll`（`0x5A96582A`, `0x1A2D000`）的原生生命周期、排图注入、`DsBootstrap`、`DsSimScriptGuard`、心跳与准入门、3 处 INT3 位流对齐、双管消费序（`DSR1`/`DSC1`/`DPC1`→`DPA1`）、`0x6A84A20` 成员表与 `DsVfs` 写隔离契约。

---

## 1. 专服生命周期状态机、暂停补偿与完赛跃迁

### 1.1 核心观测点与内存布局（`halo5server.exe`）
| RVA / 偏移 | 名称、类型与挂接方式 | 引擎真实语义 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`0x0BCA7C0`** | `MainLoop`（15 B detour，resume `0x0BCA7CF`） | 主循环每帧执行；采样选角槽并调 **`0x12AFE60`**（`SimPaused()`）。当 `paused != 0` 且 `lifecycle == 14 && worldState == 4` 时主动递增 `g_updateCount`，防止局内暂停触发卡死误判 | `[CODE_VERIFIED: native/ds_probe/DsReport.cpp:16-18,202-219,339-346]` |
| **`0x254C6F0`** | `HostPregameUpdate`（INT3 覆写 `41 56`，模拟 `push r14` 后 resume `0x254C6F2`） | Pregame 阶段每拍推进 `g_updateCount`（驱动 `DSR1.updateCount`） | `[CODE_VERIFIED: native/ds_probe/DsReport.cpp:14-15,187-200,338,355]` |
| **`0x6A6A948`** | `uint32 lifecycle` | 主生命周期：**`13`** = HostPregame、**`14`** = HostInGame、**`15`** = HostEndGame、**`16`** = 切图过渡、**`17`** = HostTeardown。<br>• `+208`: `uint8 transition`、`+212`: `uint32 next`<br>• `+24 + 13*8`（`+128`）: `pregame` 指针（`+96 processing`、`+97 processed`、`+98 retry`、`+104 error`、`+109 starting`、`+110 precache`、`+148 configured`、`+152 members`）<br>• `+0x1BF4`（经 **`0x208E060()`** 读取）: 合作存档下载/恢复状态槽（`-1` = 无挂起读档、`5..9` = 等待该槽读档完成） | `[IDB_VERIFIED: halo5server.exe 0x208E060 / 0x2153E80; CODE_VERIFIED: native/ds_probe/DsReport.cpp:26,135-154]` |
| **`0x6A6CFF8`** | `uintptr_t world` | 世界对象指针；**`*(uint32*)(world + 32) == worldState`**（**`4`** = 世界已加载运行、**`2`** = `c_simulation_world::update (0x2153E80 @ 0x2153EB0)` 因 `0x208E060() != -1` 等待合作存档下载解压完成、**`1`** = 卸载/收尾） | `[IDB_VERIFIED: halo5server.exe 0x2153E80; CODE_VERIFIED: native/ds_probe/DsReport.cpp:22,129,131]` |
| **`0x6A6A0A8`** | `uint64 tickEntries` | `game_tick` (`0x12D4630`) 入口累加的进程级计数。静态交叉引用仅见 `0x12D464F` 递增，另两处均为读取。`0x12D4BA0` 的 `frameRequested` 和 `frameExecuted` 是单次更新计数。前者在函数退出时清零，后者在每次更新入口清零。 | `[IDB_VERIFIED]` `[CODE_VERIFIED: native/ds_probe/DsReport.cpp]` |
| **`0x6106168 / 0x6106164 / 0x60F2E68`** | `loadedMap[260]` / `mapState` / `scnr` | 当前已载场景名（小写 `/` 归一化）；`(mapState & 0xFFFF) == 2` 为加载完成；`*(scnr + 628) == zones` | `[CODE_VERIFIED: native/ds_probe/DsReport.cpp:19-21,124-130,160-162]` |
| **`0x6A6CDF0 + 0x48`** | `uintptr_t hostObject (GSG)`（虚表 **`0x3BFB8B0`**） | 活跃 GameSession 对象：<br>• **`+0x38`**: `uint8 gameId[16]`（16 B 二进制会话 ID）<br>• **`+0x48`**: 消费后的授权成员 Roster 红黑树<br>• **`+0x78`（`+120`）**: 内嵌 `MatchSettings` 拷贝（`+0x1438` `sessionMode`、`+0x1450` `campaignHolder`、`+5064` `interval`、`+5072` `roster`、`+5104` `matchId*`、`+5176` `activity`、`+5184` `starter`、`+568+4168` `scenario[260]`、`+568+4432` `mapId`）<br>• **`+0x1468`**: 堆分配 16 B `MatchId` 指针槽<br>• **`+0x14B8`（`+5304`）**: 房主 XUID（由 **`0x208D760`** 经 `vt+272` 读取）<br>• **`+0x1540`**: `hostState`；**`+5496`（`+0x1578`）**: 存储的 16 B `MatchId` | `[IDB_VERIFIED: halo5server.exe 0x208D760; CODE_VERIFIED: native/ds_probe/DsProbe.h:1-62; DsReport.cpp:27,138-143,178; DsStart.cpp; DsPlatform.cpp:396-435]` |

### 1.2 生命周期跃迁与完赛精确判据
- **Pregame 就绪（颁发 Ticket）**：`GetExtendedUdpTable` 核验当前 PID 实际绑定 UDP `1343`（`udp1343 == true`）+ `loadedMap == scenario` + 非零 `gameId` + `hostObject != 0` + `lifecycle == 13` + `worldState == 4` + `processed == 1` + `updateCount != 0` 连续稳定推进 `[CODE_VERIFIED: native/ds_probe/DsReport.cpp:87-107,156-177; src/AsarNexus.Probe.Core/Host/MatchRunner.SessionLoop.cs]`。
- **切图过渡窗与暂停防误杀**。[CODE_VERIFIED] 同一 GSG/GameId 下，`16` 或 `14 && worldState != 4` 进入 30 秒加载窗，`15` 或 DSU1 任务推进请求进入 45 秒任务推进窗。稳态 `InGame && !SimulationPaused` 监控 `TickEntries`，暂停或预备态监控 `UpdateCount`。当前指标停滞达 5 秒抛 `DS_LIVENESS_STALLED`，计数倒退抛 `DS_PROGRESS_REGRESSED`。[报告判据](../../../src/AsarNexus.Probe.Core/Host/MatchRunner.SessionLoop.cs)
- **同任务子图与过场**。[IDB_VERIFIED] DS `0x2526460` 在 `0x281C670` 检出地图不同步时设置子图加载标志，随后调用 `0x281CC00`。这条路径在 `14` 内换图。零成员分支才另行置退局位，也可有其他原生退局原因。纯 `.bk2` 任务槽走下述任务表跳过路径。[原生参考模型 S06–S08、S12](../evidence/campaign-reference-behavior-model.md)
- **采样边界**。[CODE_VERIFIED] `DsReport` 以拍末快照提供 lifecycle 和 world，报告线程另读 `TickEntries`、暂停位及场景名。周期约一秒，暂停位变化本身不触发即时报告。未采到的中间状态不能从两份 Host/Agent 房态日志补出。连续过场是否在 `(14,4)` 且暂停位为 0 时停住 tick，或让 `(14, !=4)` 连续跨过加载预算，仍为 `[UNVERIFIED]`。
- **世界与生命周期写入顺序**。`0x212B7F0` 先调用旧状态 Exit，写 lifecycle 后调用新状态 Enter。满足仿真中止条件时，旧 `HostInGame::Exit 0x25263A0` 经 `0x2099D60 → 0x20993C0 → 0x2151740` 将 `world+32` 写为 `1`，因此跨线程拼读可见 `(14,1)`。`0x25261B0` 用 `0x212B4C0` 排队进入 `15`，其入队受原生同步门控。 `[IDB_VERIFIED]`
- **`HostEndGame(15)` 的两层等待**。`0x2525E10` 在无 abort 的 Campaign 分支检查 `0x12CF660`（`game+0x56750/+0x56751/+0x5675B` 均非零）和计分 `0x12B3470`。就绪且计分为假时自动 Next，另有 `0x2505BD0 → 0x208DD30` 的显式任务请求入口。`0x2523980` 找到下一任务后经 `0x22196A0 → 0x221B900` 发任务更新。成功回执经 `0x2523090` 置完成位并触发心跳。仍有玩家、会话引用有效且无拆毁原因时，`0x2523640 → 0x2219CE0` 要求当前 `MatchSettings.matchId` 非零并与已接受值不同，再排队 `13`。 `[IDB_VERIFIED]`
- **`HostEndGame(15)` 的拆毁分支**。Next 求得 `-1` 时 `0x2523980` 发 MatchOver、置 handler `+85=1` 和 `+80=0`。`0x2523640` 在 `+86=0`、仍有玩家、原生会话引用有效、`+80 != -1` 时排队 `17`。有玩家且引用已丢失时可回 `13`，零玩家时按 `0x5844E43` 选 `17` 或 `12`。 `[IDB_VERIFIED]` [完赛专项审计 §2–4](../evidence/campaign-mission-advance.md)
- **状态处理器 RVA 订正** `[IDB_VERIFIED]`：`HostTeardown::Enter` 是 `0x2554B00`（虚表 `0x3BC1460`），入口发送 `SetState(3)`；续玩失败的请求栈含 `0x2554BFB`（Enter+0xFB）。`0x2541110` 在 prepare 错误槽 `+104 != -1` 时排队 `17`。旧资料中的 `0x25252B0` 实为 `HostEndGame::Enter`（虚表 `0x3BC0D10`），`0x2527ED0` / `0x2528090`（虚表 `0x3BC11F8`）为 `ClientLeaving`，`HostStarting` 虚表为 `0x3BC1410`（`0x25539C0` / `0x2553B40` / `0x2553880`）。Loom 地址 `0x5E4CF0` 与 `0x6E4CF0` 在旧资料中混用，引用前须复核。[原生参考模型 §7](../evidence/campaign-reference-behavior-model.md)
- **`game_tick` 跳过条件** `[IDB_VERIFIED]`：`0x12D4BA0` 在请求 tick 数为 0，或谓词 `0x0BCA070` / `0x2099460` 任一为真时不调用 `game_tick`，此时 `TickEntries`（`0x6A6A0A8`）不增长。

- **完赛判据（现役 R1-D）**：断线致 `PeerCount==0` 时，`HostInGame::Update (0x2526460)` 同样推进生命周期。DS 主线程按 `(hostObject, MatchId)` 锁存 `game_won` 并随拍末一致性快照输出 `DSR1.flags & 0x0800`。已观察 `(14,4)` 后，`15` 进入有界 MissionAdvance 窗口，不是无条件 Draining；`17/12` 或真实终止请求进入收尾。同 GSG 的合法新非零 MatchId 可推进下一任务并重置该局锁存，不能沿用旧 MatchId 的通关位。[CODE_VERIFIED: DsReport.cpp; MatchRunner.SessionLoop.cs]
- **15 槽战役任务表与 `.bk2` 过场槽**：DS `0x0F046D0`（`qword_14641E888`，步长 `564 B`）与 Forge `0x0AD5430`（`0x5EB0C88`）共用同一 15 槽任务表；`0x0F06F70` 推进单任务内子地图（末图返 `-1`），`0x0F074B0` 跳过首地图 `-1` 的过场槽推进下一任务；`cin_030 / cin_060 / cin_110 / cin_120` 对应 `bink\%s\%s_%d.bk2` 视频回放（`ds+0x1BDB360` / `forge+0x1C09360`），非可玩 DS 战斗场景 `[IDB_VERIFIED: halo5server.exe 0x0F046D0 / 0x1BDB360]`。
- **宿主退出身份与心跳消费**。[IDB_VERIFIED] DS `0x2523640` 的会话存在门控使用 `vt+0x50 = 0x22192A0` 读取 `HostGameSession+0x38` 的 GameId。DS `0x221ACB0` 在收到不同的 heartbeat MatchId 且响应 roster 存储存在时，在同对象保存先前值至 `+5592`（十进制），写当前值至 `+5496`，并由 `0x221CEF0` 发出设置 GET。解码成功后 `0x2216390 → 0x221B030 → 0x2214B40` 写 `host+120` 的 MatchSettings，随后 `0x2219CE0` 按设置中的 ID 判定换代。 [原生参考模型 NC-003、014](../evidence/campaign-reference-behavior-model.md)
- **任务载荷与检查点**。[IDB_VERIFIED] `0x2785B30` 给 Next 和 Repeat 使用同一载荷规则，写目标 MissionId、显式 LevelOffset=0 和空 ActiveZoneSet，标记 CampaignSlotId / SaveGameVersion 缺省。输入槽值存在且为 1 或 6 时，改写 variant definition 为 `campaignarcade`。`0x12D1D60` 按战役生存谓词与计数触发检查点装载，独立于 HostEndGame 的任务更新。 [原生参考模型 NC-021、022](../evidence/campaign-reference-behavior-model.md)
- **Track D 原生任务推进证据门（`D-E1` / `D-E3` / `D-E4` 已闭合）** `[IDB_VERIFIED]`：
  - **`D-E1`（`GameHostStateUpdate` PUT 序列化、`0xFAAF50` 精确参数位与单向 `DSU1` 管道）**：`HostGameSession::IncrementCampaignMissionNonce (0x22196A0)` 在 `*(host+5296)==1 && *(host+5440)==5` 时递增 `MissionNonce`（`*(host+5552)`）、调 `0x2785B30` 构造下一关载荷并调 `SendGameHostStateUpdate (0x221B900, a3=1)` → `0x2200CE0`（调用 `BondHelpers<GameHostStateUpdate, CompactBinaryTraits>::SerializeBondMessage` 生成栈上 `bond::blob`，递增 `shared_ptr` 引用计数存入 `v17 + 16`）→ `0x2214F40`（`sub_140FAAF50(out, uri, *a1, *(a1+4), a1+16, typeName, *(a1+8))`）→ **`0xFAAF50`**（`DsLobby.cpp::requestHook`，第 5 参数 **`a5`** 为 `const bond::blob*`，其 `+16` 为 `const uint8_t*` 数据首址、`+24` 为 `uint32_t` 字节长度，调用栈在钩子返回前全程持有控制块引用；第 6 参数 **`a6`** 为 C 字符串 `"i343.NetProtocol.LobbyService.GameHostStateUpdate"`，交 `0xFAAEE0` 绑定正文与内容类型）。`requestHook` 在短锁与 SEH 保护下拷贝字节入有界环形槽后立即返 `RequestState = 0`（零管道阻塞，遵守 `FT-DS-01`），由独立后台线程经单向管道 `\\.\pipe\asarnexus-ds-state-{pid}-{creation}` 发送 48 B `DSU1`（`0x31555344`, v1）帧头 + 原始 Bond 正文。
  - **`D-E3`（同 GSG 切关 `MatchId` 消费、`sessionMode` 保持与 `game_won` 复位边界）**：`0x2219BD0` 读取 `*(host+5224)` 指向的 16 B MatchId，若全零则记录 `"Not updating match settings -- the match ID is null, and we're expected to tear down"` 并拒更，否则写入 `*(host+5592)` 并上报 `HostMatchId`；`0x221B030 -> 0x2214B40` 覆写 `gsg + 0x78` 的 `MatchSettings` 后须由钩子即时将 `*(uint32_t*)(gsg + 0x78 + 0x1438)` 恢复为 `1`（消除 100 ms 轮询窗）；跨关时 `0x2098C60`（当 `0x12CF530() != 0`）调用 **`0x12CFBF0`**，且新图初始化 **`0x12D0D20`**（`game.cpp:1326`）亦显式清零 TLS `game + 0x56750/0x56751/0x56754/0x56758(game_won)/0x5675A/0x5675B` 全组完赛位，`DsReport` 按 `(hostObject, matchId)` 隔离锁存并同步更新 `expectedMap`。
  - **`D-E4`（`HostEndGame (15)` 活锁观测边界）**：`HostEndGameHandler::Update (0x2525E10)` 在 Campaign（`v11 == 1`）等待 `0x12CF660(0) != 0 && 0x12B3470() == 0` 期间，每 1000 ms 用 `0xC1BA10()` 更新全局毫秒戳 **`0x7168F20`** 并发出 CELL `"WaitingForMissionAdvance"`；就绪后调用 `0x2523980` 求 `0xF074B0(currentMission)`，为 `-1` 时发 MatchOver（`state=2`）并置 `*(handler+85)=1, *(handler+80)=0`（`MoveToTeardown_endGameCampaignMission`），非 `-1` 时置 `*(handler+84)=1` 并调 `vt+312 (0x22196A0)`，成功后 `0x2523090` 发出 `"ForcingImmediateHeartbeat"`、置 `+85=1` 清 `+84=0`。普通合作战役（`campaignnormal`）同运行换代需与 `DSU1` 捕获、`DsPlatform` `MissionAdvance` 分支及客户端 `Action 34` 同步更新成套启用，禁止单独删除 `15` 收尾。

---

## 2. `DsStart` 排图、`DsBootstrap`、`DsSimScriptGuard` 与 `DsCrypto`

### 2.1 `DsStart` 启动、战役变体加载与同步选项注入链
| RVA | 挂接机制 | 原生调用链与内存契约 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`0xDEE760`** | 一次性 INT3（首命中即恢复原字节 `0x40`） | 主线程首入启动更新时依次调用 **`0xE8C4B0`**（`SetCampaignMode`）与 **`0xE8B9F0`**（`QueueScenario(scenarioName)`），再执行原函数 | `[CODE_VERIFIED: native/ds_probe/DsStart.cpp]` |
| **`0x2825620`** | 永久 INT3 + 11 B 跳板（resume `0x282562B`） | 当 `matchSettings + 0x1438 (sessionMode) == 1` 且 `+0x1450 (campaign) == 0` 时：先经 `0xF06BD0` 扫描 0..63 号 mission 匹配 `targetMapId`（表未就绪不消耗 `kConstructLimit = 16`）；用 `0x21F0E20` 构造 192 B `CampaignClientState`，合作对局从 early init 已固定的房主正文调用 `NetProtocolCpp_release.dll!DeserializeBondMessage<CampaignClientState>`，启动输入无效即在唤醒 DS 前失败。独立启动检查仍可构造内置 `campaign`，经 IAT **`0x36F0608`**（`CreateBonded`）→ `0x2155F50`（copy）→ `0xC1B4C0(32)` + `0x2841960`（holder ctor）写入 `matchSettings + 0x1450` | `[CODE_VERIFIED: native/ds_probe/DsStart.cpp]` |
| **`0x2824300`** | 永久 INT3 + 12 B 跳板（resume `0x282430C`） | `applyCampaign` 运行在 **`pplx` 后台线程**：入口前 `normalizeCampaignState` 核验 `0x21F15FB` 清理点字节后，强制释放 `state + 64` 处的 `GameVariantOptions`（`0x217B5D0` 析构 + `0x2B32614(ptr, 0x60)` 释放）迫使 `0x2825297` 避开在线 UGC 路径（`0x230D090`）而走离线 CMS `0x28237E0 -> 0x12DBE20 -> 0x214F520`；同时按 `state+0x48/+0x49`（`CampaignSlotId in 5..9`）与 `state+0xB8`（`CoreSaveLocalOverride`）登记 `thread_local` 读档作用域。**已彻底废除**旧版返回后连调 16 次异步 `0x139CC60` | `[IDB_VERIFIED: halo5server.exe 0x2824300; CODE_VERIFIED: native/ds_probe/DsStart.cpp]` |
| **`0x12DBE20`** | 永久 INT3 + 15 B 跳板（resume `0x12DBE2F`） | `LoadVariantByName(name, outType, outVariant)` 在 `0x28237E0` 内先于 `0x214F520` 同步执行：`"campaign"` 走 `0x1375B00(outVariant, 2)`，`"campaignnormal"` / `"campaignarcade"` 经 `0x135B640` 读取 `__cms__/campaign/<name>.bin`（后者置 `outVariant + 154780 & 1` Score Attack 并挂载 24 KB 计分 Lua 脚本），两者均置 `*outType = 1` 且 `outVariant[216368] == 3`。新局在加载后调用 `0x130A7D0` 与 `0x135B5F0` 同步应用房主的难度及骷髅选项。恢复选定合作槽时，以 `asarnexus_resume` 加载本局 CMS 中的档内完整变体并校验原生类型。 | `[IDB_VERIFIED: halo5server.exe 0x12DBE20 / 0x12D2E20; CODE_VERIFIED: native/ds_probe/DsStart.cpp]` |
| 后台 `sessionInput` 线程 | 每 100 ms 轮询新 `GSG` | 核验 `*gsg == exeBase + 0x3BFB8B0` 后，为每个新 `GSG` 的 `+0x1468` 写入独立 `HeapAlloc(16)` `MatchId`（会话卸载时引擎自行释放），并将 `*(uint32_t*)(gsg + 0x78 + 0x1438)` 置 `1` | `[CODE_VERIFIED: native/ds_probe/DsStart.cpp]` |

### 2.2 `CampaignClientState`（`0xC0` B）与 17 合法战役选项 Schema `[IDB_VERIFIED]`
- **结构体偏移（`0x21F0E20` 构造，`192 B`）**：`+0x00/+0x04` `MissionId` / `missing`、`+0x10..+0x30` `GameVariantDefinition`（`std::string` + `is_set`：`"campaignnormal"` 常规 / `"campaignarcade"` Score Attack / `"campaign"` 缺省）、`+0x40` `SavedGameVariantOptions*`、`+0x48/+0x49` `CampaignSlotId`（缺省 `0xFF`，合作读档 `5..9`）/ `missing`、`+0x58..+0x78` `ActiveZoneSet`（引擎恒发 `""`）、`+0x80/+0x84` `LevelOffset`、`+0x88/+0x8C` `SaveGameVersion`（零售 `19`）、`+0x98..+0xB8` `CoreSaveLocalOverride`。
- **任务更新载荷**。DS `0x22196A0` 在 `host+5296=1`、`host+5440=5`（Bond `InGame`）时建立或递增 `host+5552` 的任务 nonce。`0x2785B30` 解当前 `MatchSettings.campaignUi.clientData`，写目标任务后重新构造 `bonded<CampaignClientState>`。`GameHostStateUpdate` 的 Field `11` 携带任务 nonce 和该载荷，经 `0x221B900 → 0x2200CE0 → NetProtocolCpp_release.dll+0x96CCA0` 序列化。 `[IDB_VERIFIED]` [完赛专项审计 §3](../evidence/campaign-mission-advance.md)
- **17 个合法选项键（`1` 难度 + `16` 骷髅头，经 `0xC1F250 -> 0xC3B2A0` `string_id_new` 哈希）**：
  - `DifficultyLevel` = **`0x59461567`**（Bond field `1` Int32 `0..3` -> `variant + 82120`）；
  - 16 枚骷髅头按引擎 `GameSkull` 枚举位 `0..15`（`0x143C010` / `forge+0x147E220`，Bond field `4` Bool -> `variant + 154782`，全集掩码 **`0xFFFFu`**）：`0=Iron(0xAA52E902)`, `1=BlackEye(0xF439A3B8)`, `2=ToughLuck(0x1E5BFE8F)`, `3=Catch(0x8BDFFD7A)`, `4=Fog(0x7AD915FE)`, `5=Famine(0xBD8B8E6A)`, `6=Thunderstorm(0xCDB3CD41)`, `7=Tilt(0x4D6D65B2)`, `8=Mythic(0x69BC7C5C)`, `9=Blind(0x1CC95B94)`, `10=Superman(0xFE2AC615)`, `11=GruntBirthdayParty(0xA0CE877F)`, `12=IWHBYD(0xE21D92AE)`, `13=Red(0xEB5026FD)`, `14=Yellow(0x1E44B725)`, **`15=Blue(0xE8C3F103, 0x8000)`** `[IDB_VERIFIED: halo5server.exe 0x143C010; CODE_VERIFIED: native/ds_probe/DsSelectionObserver.cpp]`。

### 2.3 `DsBootstrap`、`DsSimScriptGuard` 与 `DsCrypto`
- **`DsBootstrap`（`native/ds_probe/DsBootstrap.cpp`，由 `ASARNEXUS_DS_LOCAL_BOOTSTRAP=1` 启用）**：通过 4 个永久 INT3 挂接本地专服 URI 提供器——**`0x20C7A20`**（SessionDetails）、**`0x20C61A0`**（Heartbeat）、**`0x20C6440`**（Info）、**`0x20C66E0`**（State），经 GUID 格式化器 `0x3294C80` 与 `Uri` 构造桩 `0x2B31F20..0x2B31FCE` 生成 `127.0.0.1:80 /h5localds/gamesessions/{id}/{suffix}`；其中 SessionDetails 使用专用 EXE Task 工厂 **`0x20DC5F0` / `0x20DF430` / `0xB1FFB0`**（严禁与 Heartbeat 的 `0x2513CB0` 混用），其余经 `ServiceLink + 0xD58F0` 或 `0x2513CB0` 构造 `[CODE_VERIFIED: native/ds_probe/DsBootstrap.cpp; DsProbe.cpp:118]`。
- **`DsSimScriptGuard`（`native/ds_probe/DsSimScriptGuard.h/.cpp`，`ASARNEXUS_DS_START || ASARNEXUS_DS_PROTOCOL` 时自动安装于 `DsProbe.cpp:130`）**：在调用点 **`0x21CCDDA`**（调用者 `0x21CCD90`，空指针检查 `0x21CCDE2`）拦截对 **`0x0EC7A30`**（`LookupFuncRva`）的调用；于 SEH 保护下校验 `*(mgr + 0xF0)` 中的两张脚本指针表（`+0x50/+0x58` 与 `+0x68/+0x70`，上限 `MaxSaneScriptCount = 0x1000000`）与 `0 <= scriptId < count0 + count1`，对越界/负值/不可读条目安全返回 `0`（由 `0x21CCDE2` 跳过），根治 LocalDS 约 105 秒后因场景/网络脚本 ID 越界引发的崩溃 `[CODE_VERIFIED: native/ds_probe/DsSimScriptGuard.h/.cpp; DsProbe.cpp:130]`。
- **`DsCrypto` 默认传输密钥对齐（20 s 自动拆除）**：挂接 8 个临时 INT3（`0x2818615..0x28186C1`、`0x24F1DD6`），仅对内建槽 `0`（`R15 == exeBase + 0x3C4F1A8 && (R13 & 0xFF) == 0`）把公开派生输入替换为 Forge 12719 的 **`0x20A932F3A0855914` / `"AUSAR"` / `"FORK"` / `2828345` / `12719`**；SHA-256、AES-GCM 与写入全程原生执行，20 s 后原子恢复全部字节 `[CODE_VERIFIED: native/ds_probe/DsCrypto.cpp:18-111]`。

---

## 3. `DsLobby` 心跳消费、专服 `pplx` 边界与成员准入门

### 3.1 ServiceLink 拦截与 `pplx` 不可混用铁律
- **两处请求入口**：**`0xFAAF50`**（`IOutboundRequest::Send`，20 B detour）与 **`0x21FF780`**（`SessionDetails` 独立 `GET` 入口，26 B detour；本地命中后必须经 **`0x220DEE0`** 将 `IInboundResponse` 任务转为 `GET` 专属任务类型，并调 `ServiceLink_release.dll!Uri::~Uri` 释放按值传入的 `Uri`）`[CODE_VERIFIED: DsLobby.cpp:20-23,249-271,464-484]`。
- **专服 `pplx` 与 `ServiceLink` 流工厂分工**：`halo5server.exe` 链接自有 `pplx`（`0xB5E1E0` `optsInit`、`0xF77610` `taskFromResponse` 按值接管响应引用、`0xB1FEB0` `optsFree`），响应体流对象构建于 `ServiceLink_release.dll`（`+0x16FC0` streamOpts、`+0x37B80` buffer、`+0x382E0` istream、`+0x15440` 写 `"application/x-bond-compact-binary"`、`holder+0x58 = 200`、`object+0x88 = length`，清理 `+0x14B40`/`+0x16E60`）——**两套 `pplx` 实例绝不可混用** `[CODE_VERIFIED: DsStreamBody.cpp::bindInboundTasks, answerInboundTask]`。
- **本地作用域与零阻塞铁律**：仅拦截 `/h5localds/gamesessions/{liveGameId}/`：`gamehostheartbeat` 与 `gamehostsessiondetails` 经 `copyPlatformBody()` **在共享锁内复制 `DsPlatform` 当前修订的响应（严禁在 ServiceLink 线程做命名管道阻塞 I/O）**；`gamehoststate`/`gamehostinfo` 回 `RequestState = 0`；缺失冻结体或未授权路径本地回 `RequestState = 2` 绝不外发公网；观测钩子 `0x2215DB0` 记录 `GameHostState` 消费结果 `[CODE_VERIFIED: DsLobby.cpp::requestHook; DsPlatform.cpp::copyPlatformBody]`。

- **启动首拍与平台绑定顺序** `[CODE_VERIFIED]`。`MatchRunner` 观察 DSR1 的非零 `GSG/GameId` 后发布 DPC1。已收到并保持连接的修订 1 可在首个协议控制命令前，由当前原生 `GSG/GameId` 的 `/gamehostheartbeat` 在复制正文时先行绑定。换会话清除消费位，迟到的同会话 DPC1 保留新会话已完成的回读。`SessionDetails` 读取已绑定会话的正文，缺失正文仍返回 `RequestState=2`。原生 `0x2216950` 在正文获取或 Bond 解码失败时走异常路径。成功心跳经 `0x221ACB0` 可触发 `0x221CEF0` 拉取设置。`[IDB_VERIFIED]` 

#### 3.1.1 `IInboundResponse` 读槽、`basic_rawptr_buffer<uint8_t>` 47 槽布局与堆所有权边界
- **`IInboundResponse`（`ServiceLink + 0x166F30`，构造见 `+0x69450`）核心消费槽**：`vt[+0x00]`（`+0x6A9B0` `Success`：`*(DWORD*)(obj+0x18)==0`）、`vt[+0x18]`（`+0x6AA80` `IsContentReady`）、`vt[+0x20]`（`+0x6AB00 -> +0x7D440` `ContentReady`，等待 `holder + 0x40` `_m_data_available`）、`vt[+0x48]`（`+0x6AE40` `ContentType` 读 `obj+0xB8`）、`vt[+0x58]/vt[+0x70]`（`+0x6A680` `ContentLength` 读 `obj+0x88`）、`vt[+0x60]/vt[+0x78]`（`+0x6A690 -> +0x7C020` `Body()` 取 `*(obj+0x20)+0x58` `basic_istream`）、`vt[+0x68]/vt[+0x80]`（`+0x6A6B0` `ReadBody` 创建写模式 `rawptr_buffer(..., a5=2)` 调 `+0xB19C0 ReadToEnd`）`[IDB_VERIFIED: ServiceLink_release.dll +0x69450/+0x6A680..+0x6AE40/+0x9E8D0/+0x166F30]`。
- **Heartbeat / SessionDetails 真实流调用链（精确到槽号）**：`ServiceDispatcherBond`（`0x2200280 -> 0x2203EE0`，覆盖 `0x2216700` `heartbeat-b` 与 `0x22157C0` `SessionDetails`）核对 `vt[+0x00]`、`vt[+0x48]`（精确匹配 `"application/x-bond-compact-binary"` 33 B）、`vt[+0x58]`/`+0x70` 与 `vt[+0x60]`/`+0x78`（该调用链不调 `vt[+0x18]`/`vt[+0x20]` `ContentReady`）；随后 `0xB58530 -> 0xB5EA10 (basic_istream + 0xA0) -> ServiceLink + 0x14D10 (streambuf + 0xA0) -> rawptr_buffer slot 20 (+0xA0, +0x597E0)` 调 `slot 1 (+0x08 can_read)`，且当读取字节数非 0 时调用 **`slot 40 (+0x140, +0x38A30 getn)`** → `slot 8 (+0x40, +0x38E80 in_avail)` `[IDB_VERIFIED: halo5server.exe 0x2200280/0x22157C0/0x2216700/0xB58530/0xB5EA10 & ServiceLink_release.dll +0x14D10/+0x597E0/+0x38A30/+0x38E80]`。
- **`basic_rawptr_buffer<uint8_t>`（`ServiceLink + 0x164140`）精确物理布局**：`+0x37B80` 经 `i343::Memory::AllocUntracked(0xA0)` 构造 **`0xA0` B** 单继承对象（无次虚表，`+0x5E030` 与赋值仅写入 `vptr = +0x164140`；`-8` 字节 `+0x164138` 为字符串数据 `"long"` 而非 RTTI COL）；虚表精确占 **`47` 槽（`slot 0..46`，`+0x000..+0x170`，共 `0x178` = `376` B）**，紧邻其后的 `+0x1642B8` 已属下一对象（`std::_Func_impl` 虚表，首槽 `+0x55630`）。关键槽：`[0] +0x397D0`（deleting dtor `-> +0x38EE0`, `operator delete(0xA0)`）、`[1] +0x5A490`（`can_read`）、`[2] +0x5A4F0`（`can_write`）、`[8] +0x38E80`、`[20] +0x597E0`（`getn` async 包装）、`[26] +0x5DD30`（调 `[2] +0x10` 与 `[42] +0x150 = +0x38D20` `_getc`）、`[40] +0x38A30`（`getn`）、`[42] +0x38D20`、`[46] +0x5E000`（`_close_write`）`[IDB_VERIFIED: ServiceLink_release.dll +0x37B80/+0x38A30/+0x38D20/+0x397D0/+0x597E0/+0x5DD30/+0x5E030/+0x164140..+0x1642B8]`。
- **`_Ref_count<basic_rawptr_buffer<uint8_t>>`（`+0x42C80` / `+0x164108`）**：`+0x37B80` 经 `AllocUntracked(0x18)` 建立原生控制块（`+0x00` 虚表，`+0x08` 强弱引用计数 `(1,1)`，`+0x10` 指向 `impl`）并在 `impl+0x08/+0x10` 登记 `enable_shared_from_this` 弱引用。控制块经原生 `operator delete` 释放。虚表的 4 槽分别为 `+0x42E90 _Destroy`、`+0x09D20 _Delete_this`、`+0x0A060` deleting dtor、`+0x17DF0 _Get_deleter`。`[IDB_VERIFIED: ServiceLink_release.dll +0x37B80/+0x42C80/+0x42E90/+0x09D20/+0x0A060/+0x17DF0/+0x164108]`
- [CODE_VERIFIED] `DsStreamBody.cpp` 核验 `_Ref_count` 全部 4 槽和 `rawptr_buffer` 首、中、末五个槽。登记时比对两张原表及 `ctrl+0x10 == impl`，保留原生 47 槽流虚表，复制控制块 4 槽并仅替换 `_Destroy`。析构时先从 vault 摘除、再调用原生 `_Destroy`、最后释放正文。`StorageAndDs.cpp` 以合成映像验证指纹并在 CFG 下实调原生形状替身的 slot 40 和控制块 slot 0，验证拒绝错配、释放时序与同址重入。

- [CODE_VERIFIED] Lobby 和 TMS 共用 `DsStreamBody.cpp` 的状态与正文任务构造。构造正文发生在平台锁外，统一填写状态、长度与内容类型并调用 `+0x2AF80(holder+0x40, length)`。

### 3.2 心跳消费链与 XUID 准入门
- **已证实的消费与读回链**：
  1. `NetProtocolCpp_release.dll` 导出 `DeserializeBondMessage<GameHostHeartbeatResponse>` 与 `<MatchSettings>` 捕获解码结果，经 `platformParsed()` 核验原始字节与解析后的红黑树 `Roster`（`+0 head`、`+8 count`、`+0x18 match[16]`，节点 `+0x19 isNil`、`+0x20 key == xuid`、`+0x28 value { xuid, party[16], team, noTeam, mmr, noMmr, keyId }`）`[CODE_VERIFIED: DsLobby.cpp:364-406; DsPlatform.cpp:180-235,380-395]`；
  2. 心跳续接点 **`0x2216950`**（`heartbeat-parse`，同级观测点 `0x2216520` / `0x2216700`）→ **`0x221ACB0`**（`rosterConsumer`，将授权 XUID 名单写入 `gsg + 0x48` 红黑树并触发 `platformRosterConsumed` 读回核验）`[CODE_VERIFIED: DsLobby.cpp:408-451; DsPlatform.cpp:396-406]`；
  3. **`0x221B030`**（`settingsConsumer`，将 `MatchSettings` 写入 `gsg + 120` 并触发 `platformSettingsConsumed` 读回核验）`[CODE_VERIFIED: DsLobby.cpp:419-422,443-446; DsPlatform.cpp:407-437]`；
  4. **成员准入门 `0x221A140`** `[IDB_VERIFIED]`。收包入口 `0x2506EF0 → 0x2818F50` 校验版本，`0x281907A` 通过宿主虚表 `+0x160` 传入解码请求 `+56` 的 XUID。`0x221A140` 在 `0x2219960` 的会话谓词为真时查 `gsg+0x48` 名单及 `gsg+5992` 限制表。未满足资格可暂入 rogue join queue，超时返回原因 `20`。谓词为假时该虚调用返回通过，后续网络会话检查仍执行。`[CODE_VERIFIED]` 现役探针保留此门。`[UNVERIFIED]` 启用 `ASARNEXUS_DS_PROTOCOL_ANY_UNICAST=1` 时，真实非授权玩家的负例待实机。

### 3.3 原有成员复入时的网络会话门

- `[IDB_VERIFIED]` `0x21393E0` 按 join attempt 值去重，将请求放入最多 32 项的队列。`0x24CFA30 → 0x24CF780 → 0x213E550` 消费并建 Peer。消费侧检查独立的 `session+2657048` 网络状态 `4..7`、dedicated 标记和 `session+2660912`，准入另读 `session+2660904/+2660908` 的拒绝原因与容量。DS 生命周期 `14` 属于另一状态域。
- `[IDB_VERIFIED]` `0x213E550` 经 `0x21A46C0 → 0x24CA060` 查来源地址（含端口），经 `0x21A2BA0` 查请求里的 Peer 键。命中项不一致或旧 Peer 仍存在时拒绝本次加入，原生原因 `6`。`0x213BDE0` 另查已有 PlayerIdentifier 的 Peer 所有者，冲突返回 `12`。`0x21A2ED0` 按空槽建立 Peer，`0x21A42D0 → 0x21A3370` 创建 Player 记录。`[UNVERIFIED]` 同一 XUID 的新进程在原战役中的实际接纳、旧 Peer 清理时间与角色连续性待实机。

---

## 4. `DsProtocol` 三处永久 INT3 位流对齐点与 4-IP 过滤边界

| INT3 RVA | 原指令前导字节 | 寄存器 / 调用者与位流翻译逻辑 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`0x2818F8D`** | `8B 84 24 A8 00 00 00` (7 B) | **版本号对齐**：`Rbp` 指向对端 24 B 地址，`Rdi` 指向对端版本包（`+0==10, +4==12719, +8==12719, +12==0`）；命中允许对端且栈本地版本 `[Rsp+0xA8]==97230 && [Rsp+0x30]==97230 && [Rsp+0x34]==0` 时，仅将 `[Rsp+0xA8]` 与 `[Rsp+0x30]` 改写为 `12719`，置 `Rax=[Rsp+0xA8]`、`Rip+=7`（其余全部原生检查照常运行） | `[CODE_VERIFIED: native/ds_probe/DsProtocol.cpp:12,72-84]` |
| **`0x250362F`** | `44 8B 43 38` (4 B) | **收包位流对齐**：按 `[Rsp+0x28]` 精确匹配 4 个已审计调用者 RVA 提取源地址——`0x2504073` / `0x2504FE4` 取 `[Rsp+0x38]+4`、`0x262D872` 取 `[Rsp+0x40]+24`、`0x25080FC` 取 `[Rsp+0x38]`；命中后从 `Rbx` 位流（`+0x2C` bitCount、`+0x30` acc、`+0x38` used，慢路径 `0x3292980`）消耗 1 bit（若为 `1` 再消耗 8 bit），置 `R8=[Rbx+0x38]`、`Rip+=4` | `[CODE_VERIFIED: native/ds_probe/DsProtocol.cpp:13,85-98]` |
| **`0x25038D2`** | `E8 59 49 CA FF` (5 B) | **发包位流对齐**：按 `[Rsp+0x28]` 精确匹配 2 个调用者提取目的地址——`0x2507D3E` 取 `Rbx-28`、`0x2630027` 取 `R14+24`；命中后向 `Rbx` 写入 1 个 `0` bit（满 64 bit 走慢路径 `0x3293B70`），随后调用原生时钟 `0x21A8230` 写 `Rax`、`Rip+=5` | `[CODE_VERIFIED: native/ds_probe/DsProtocol.cpp:14,99-112]` |

### 4.1 `matchActivePeer` 源地址格式与 4-IP 过滤边界
- **前置门控**：`installed == 1 && snap.enabled && snap.peerCount ∈ [1..4] && liveGsg == snap.hostObject && liveGameId == snap.gameId && lifecycle ∈ [12..17]` `[CODE_VERIFIED: native/ds_probe/DsProtocolTicket.h::TicketMatchesSession]`。
- **24 B 地址格式**：固定为 IPv4-mapped IPv6——`bytes[0..11] == {0..0, 0xFF, 0xFF}`、`bytes[12..15]` 为 IPv4 4 字节、`bytes[18] == 16 && bytes[19] == 0` `[CODE_VERIFIED: native/ds_probe/DsProtocol.cpp:45-58]`。
- **拆毁期保持位流对齐**：`15/12/17/WM_CLOSE` 期间仍有经 AES-GCM 验证的通道数据（`0x2630027`）和 channel-close（`0x2507D3E`）。过早撤防导致缺少 12719 的 1-bit 对齐位，Forge 接收端长度计算可发生下溢。先确认专服进程退出，再撤除 DSC1 和管道。 `[IDB_VERIFIED: V4 修复规格 §1、§3 Step 1]`
- **4-IP 过滤边界与单播放行开关**：默认要求 `bytes[12..15]` 精确匹配 `DSC1 v2` 中的 `peerIpv4s[0..3]`（`<= 4` 个唯一合法单播 IPv4）；若启动时设置了环境变量 **`ASARNEXUS_DS_PROTOCOL_ANY_UNICAST=1`**，在 `sessionMatches` 通过后（仍保持 `DSC1/DPC1 v4` 既有 ABI：`reserved == 0` 且 `peerCount ∈ [1..4]`），`matchActivePeer` 放开为任意合法单播 IPv4（`ip[0] != 0 && ip[0] < 224`），避免 CGNAT / NAT 回流 / 异机 FRP 导致控制面 TCP IP 与 UDP 源 IP 不一致时静默跳过翻译 `[CODE_VERIFIED: native/ds_probe/DsProtocol.cpp:37-65,122-140; DsPlatform.cpp:96]`。

---

## 5. 多管道消费序（`DSR1`/`DSC1`/`DPC1`→`DPA1`/`DTMS`/`DSU1`）、`0x6A84A20` 成员表与 `DsVfs`

### 5.1 专服命名管道严格消费序
```text
Pipe 1 (双工报告/控制): \\.\pipe\asarnexus-ds-{pid}-{creation}
  (1) Probe -> Host: DSR1 (0x31525344, v1, 508 B) —— 每 1000 ms 或 GSG/Lifecycle/WorldState/protocolFlags/DSC1/CampaignWon 变更(20 ms 轮询)发送
      flags: bit0=periodic, bit1=transition, bit8(0x100)=protocolInstalled, bit9(0x200)=protocolActive, bit10(0x400)=simPaused, bit11(0x800)=campaignWon
  (2) Host -> Probe: DSC1 (0x31435344, v1 64 B 仅 127.0.0.1 / v2 80 B 最多 4 IPv4 + 严格递增 sequence)
      ControlFrameReader::poll (500 ms 分片超时) -> protocolControl() 校验 pid/creation/liveSession -> 下帧 DSR1 置 bit9
      【断管保护】读/写失败立即调用 protocolDisconnect() 清空活跃翻译快照

Pipe 2 (平台数据/回执): \\.\pipe\asarnexus-ds-platform-{pid}-{creation}
  (3) Host -> Probe: DPC1 (0x31435044, v3 64 B / v4 96 B 含 32 B HeaderV4Tail 校验已落位 DSC1)
      紧随 356 B Expectation + Heartbeat (<=32,768 B) + MatchSettings (<=32,768 B)
      首次配置前包头等待最长 60 s。配置后新包头零字节空闲继续等待，半帧或断管撤防。
      可识别的 v3/v4 前置错误返回对应宽度的 ERROR_INVALID_DATA。未知头关闭连接。
      • rev 首次发布: 冻结初始 Expectation / MatchSettings，提取 MatchSettings Field 20->0 CampaignClientState wire
      • rev 递增运行期更新（双分支）:
        - RosterShrink（同 MatchId）: 仅允许缩小为当前已应用名单子集，MatchSettings/Starter/MapId/Scenario 逐字节不变
        - MissionAdvance（新非零 MatchId != oldMatchId）: 须同 GSG/GameId/Party/Starter/Activity(1)、名单为当前名单非空保序子集（允许相等）且已观测同 GSG 的 /gamehoststate 请求；原子切换 Expectation/Heartbeat/MatchSettings/CampaignWire/Variant，重置消费位并更新 expectedMap
  (4) Probe -> Host: DPA1 (0x31415044, v3 64 B / v4 96 B 含 protocolMatchedFlags bit0=1)
      flags bit0..4: 1=published, 2=hbParsed, 4=stParsed, 8=rosterApplied(gsg+0x48), 16=settingsAndRosterVerified(需 0..3 全置)

Pipe 3 (合作存档分块传输): \\.\pipe\asarnexus-ds-tms-{pid}-{creation} (4 并发服务端实例, DTMS/DTMR)

Pipe 4 (单向原生状态事件流): \\.\pipe\asarnexus-ds-state-{pid}-{creation}
  (5) Probe -> Host: DSU1 (0x31555344, v1, 48 B Header + <=4,096 B GameHostStateUpdate Bond body)
      requestHook(0xFAAF50) 在短锁内从 a5 (bond::blob +16/+24) 拷贝入 8 槽环形队列后零阻塞返 0；独立工人顺序写出至 DsPipeBridge -> MatchRunner.SessionMailbox
```
`[CODE_VERIFIED: native/include/AbiContracts.h:1022-1231; native/ds_probe/DsReport.cpp:259-330; DsControlPipeReader.h:11-136; DsPlatform.cpp:1-380; src/AsarNexus.Probe.Core/Host/DsPipeBridge.cs]`

- **MatchSettings 的 ModuleStack 复制范围**。[IDB_VERIFIED] 97230 的 `0x221B030 → 0x2214B40 → 0x2214DC0` 将 ModuleStack 从 MatchSettings `+568` 拷入 GSG 内的同形对象。前 4472 字节中复制 `0,4436)` 及 `[4440,4472)`，`+0x1154..+0x1157` 四字节被跳过。旧探针日志 `module=0` 表示对这 4472 字节的整段比较失败。
- [LIVE_VERIFIED] 97230 本机 `Win32Standalone` 的 `w1_miningtown` 双人 `CoopMatch` 中，原版探针通过 `platform-settings-readback` 并取得开局票据。独立只读采样确认本机一次成功回调的 `0,4472)` 完全相同，跳过的四字节在解析来源和 GSG 存储中均为零。该样本的开局 Bond 数据与远程同关卡失败样本仅有 `MatchId` 差异。
- [LIVE_VERIFIED] 远程 97230 `Win32Standalone` 的 `w3_halsey` 双人 `CoopMatch` 中，`[4436,4440)` 来源为 `01 02 00 00`，GSG 存储为 `00 00 00 00`。仅 `+0x1154` 与 `+0x1155` 不同，实际复制的两个区间逐字节相等，发起人、地图 ID 和场景也一致。原判定仍报 `module=0` 和 `parsedFlags=14`，设置消费位 `0x10` 未置。旧远程 `w1_miningtown` 的具体偏移仍为 [UNVERIFIED]。
- [CODE_VERIFIED] `platformParsed` 逐字节关联当前 DPC1 的 Bond 正文。原生 `settingsConsumer` 返回后，`platformSettingsConsumed` 仅用 GSG 内的名单、两个 MatchId、心跳间隔、活动类型、发起人、MapId 和场景确认应用。已移除 ModuleStack 整段内存比较和源对象参数。DPA1 `0x10` 仍须有本代次的名单回读。

### 5.2 只读原生成员表（`0x6A84A20` · 20,308 B）双读布局
- **双读防撕裂契约**：外部只读（`PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ`）连续两次 `ReadProcessMemory` 完整比对一致（最多 3 次、间隔 50 ms）；UWP 受保护目录无法直接读磁盘 PE 时，通过 `GetPackageFullName` + 内存前 4096 B PE 头核验 `0x5A965B9D` / `0x7DB4000` `[CODE_VERIFIED: src/AsarNexus.Probe.Core/Host/DsProcessHost.Native.cs]`。
- **成员表字段偏移（`moduleBase + 0x6A84A20`，`20,308 B`）** `[CODE_VERIFIED: src/AsarNexus.Probe.Core/Host/DsProcessHost.Native.cs]`：
  - `+8`: `uint32 Revision`、`+68`: `uint32 PeerMask`、`+80`: `Peers[32]`（stride `224 B`，`+0 State`）；
  - `+7240`: `uint32 PlayerCount`（须 `<= 32` 且 `== PopCount(PlayerMask)`）、`+7244`: `uint32 PlayerMask`；
  - `+7248`: `Players[32]`（stride **`408 B`**）：`+4` `Identifier (8 B)`、`+12` `int32 PeerIndex`、`+16` `int32 InputIndex`（与 `PeerIndex == -1` 必须同为或同不为 `-1`）、`+20` `uint32 Sequence (< 0x100000)`、**`+56` `uint64 Xuid`**；
  - `+20304`: `uint32 NextSequence (< 0x100000)`。
- **准入容量偏移（`LocalDsAdmission`，历史研究记录）**：`sessionAddress = membershipAddress - 96`（`*(uint64*)membership == sessionAddress`），`state (4 B)` 在 `sessionAddress + 2657048`，`facts (16 B)` 在 `sessionAddress + 2660904`（`+12 capacity`、`+9` bool）`[IDB_VERIFIED / V1_ARCHIVED]`（注：现役 `DsProcessHost.Native.cs` 仅读取 `0x6A84A20` 20,308 B 成员表，不读取上述准入偏移）。

### 5.3 `DsVfs` 四层写隔离优先级
- 修补 `halo5server.exe` 及 `packageRoot` 内全部伴生 DLL 的 22 个 Win32 文件/目录 IAT（含虚拟合并枚举 `FindFirst/Next/Close`）与 CRT `stdio` IAT `[CODE_VERIFIED: native/ds_probe/DsVfs.cpp:157-349; DsVfsHooks.cpp]`；
- 分层优先级：**`Denied (4)`** > **`Mutable (1)`**（一切写意图与运行期产物重定向至此）> **`Overlay (2)`** > **`X1Mount (3)`** > **`PassThrough (0)`**（只读运行库/包目录，零写穿透）`[CODE_VERIFIED: native/ds_probe/DsVfs.h:12-28]`。

---

## 6. LocalDS 引擎禁止违反清单（`FT-DS-*`）

| 编号 | 禁止行为（绝对红线） | 违背后果 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`FT-DS-01`** | 在 `ServiceLink` 请求线程（`requestHook` / `getRequestHook`）内做命名管道阻塞 I/O，或无冻结体时放行 `/h5localds/gamesessions/` 外发公网 | 阻塞专服 ServiceLink 线程池或外泄虚拟会话导致心跳超时与进图失败 | `[CODE_VERIFIED: DsLobby.cpp:206-247; DsProbe.h:42; DsPlatform.cpp:350-380]` |
| **`FT-DS-02`** | 混用 `halo5server.exe` 与 `ServiceLink_release.dll` 的 `pplx` 任务工厂，或 `getRequestHook` 漏经 `0x220DEE0` 转换 / 漏调 `Uri::~Uri` | 任务 ABI 不匹配引发堆损坏或立即崩服（构造失败将直接 `TerminateProcess`） | `[CODE_VERIFIED: DsLobby.cpp:30-37,120-125,253-268]` |
| **`FT-DS-03`** | 未经 `bytesMatch` 校验原前导字节即向 `DsStart` / `DsCrypto` / `DsProtocol` / `DsReport` / `DsBootstrap` 写入 `0xCC` INT3 | 目标构建偏差导致非法指令或栈帧破坏崩溃 | `[CODE_VERIFIED: DsStart.cpp:340-360; DsCrypto.cpp:101-102; DsProtocol.cpp:122-127; DsReport.cpp:343-348]` |
| **`FT-DS-04`** | 建局前须准备房主战役正文。禁止在建世界后异步改选项，禁止以大厅默认值重建已选检查点的变体。 | 释放 `state+64` 保持离线加载。新局在 `0x12DBE20` 同步应用选项；续玩从同一份 TMS 快照加载完整变体，以满足 `0x12D2E20` 的基础选项等值约束。 | `[IDB_VERIFIED: halo5server.exe 0x12DBE20 / 0x12D2E20; CODE_VERIFIED: native/ds_probe/DsStart.cpp]` |
| **`FT-DS-05`** | 同 MatchId 的 RosterShrink 改动 MatchSettings/Starter/MapId/Scenario，或任一更新引入当前名单之外的 XUID；MissionAdvance 不满足同 GSG、合法新非零 MatchId、授权任务请求及非空保序子集条件 | 违反 `validRuntimeUpdateExpectation` 不变式，被 `DsPlatform` 拒收返回 `ERROR_REVISION_MISMATCH` | `[CODE_VERIFIED: DsPlatformValidation.h::validRuntimeUpdateExpectation; StorageAndDs.cpp::testPlatform]` |
| **`FT-DS-06`** | 暂停时以 `TickEntries` 判卡死，从工人线程拼接已经有主线程快照的世界和生命周期，或依赖相邻帧判终章完成 | 暂停误杀、`(14,1)` 撕裂或终章直接进入 `17` 时漏报。以拍末快照及同会话通关锁存判定 `Draining` | `[CODE_VERIFIED: DsReport.cpp; src/AsarNexus.Probe.Core/Host/MatchRunner.SessionLoop.cs]` |
| **`FT-DS-07`** | NAT/FRP 场景依赖默认 IP 过滤，颠倒 DSC1 / DPC1 确认，或在已确认会话的 `12..17` 中提前关闭 12719 兼容翻译 | 握手无法匹配，或拆毁期对齐位缺失导致 Forge 无法消费通道包 | `[CODE_VERIFIED: DsProtocolTicket.h; DsProtocol.cpp; DsPlatform.cpp]` |
| **`FT-DS-08`** | 写入只读 `PassThrough` / `Overlay` / `X1Mount`，单次读取成员表，或常规停服尚未确认退出即拆管道和释放 Lease | 源资源污染、成员表撕裂，或 `WM_CLOSE` 期间丢失翻译和对局资源所有权 | `[CODE_VERIFIED: DsVfs.h; DsVfs.cpp; src/AsarNexus.Probe.Core/Host/DsProcessHost.Native.cs; src/AsarNexus.Probe.Core/Host/MatchRunner.cs]` |
| **`FT-DS-09`** | 对 `ServiceLink + 0x164140`（`basic_rawptr_buffer<uint8_t>`，47 槽/`0x178` B）做截断虚表克隆（如 `32` 槽），或以自造 deleter 控制块替换 `ServiceLink + 0x42C80` 构造的 `0x18` B `_Ref_count`（`+0x164108`） | 截断克隆使 `heartbeat-b`/`SessionDetails`/`ReadToEnd` 调用 `slot 20 (+0xA0) -> slot 40 (+0x140 getn)` 时越界读取 `.bss` 相邻堆指针（实测 `AsarNexus.DsProbe.dll + 0xF2C80` 落入 `vault.blocks_._Vec._Myend`）并以 `0xC0000005` 堆地址 `RIP` 闪退；替换控制块会破坏 `i343::Memory::AllocUntracked(0x18)` / `operator delete` 与 `enable_shared_from_this` 契约 | `[IDB_VERIFIED: ServiceLink_release.dll +0x37B80/+0x42C80/+0x597E0/+0x38A30/+0x164108/+0x164140..+0x1642B8; LIVE_VERIFIED: 修复前 ds-1..4; CODE_VERIFIED: DsStreamBody.cpp, StorageAndDs.cpp]` |

## 7. DTMS I/O 与退出证据边界（2026-11-30）

`[CODE_VERIFIED]` U-3 的 [DsTmsStorageProtocol](../../../native/ds_probe/DsTmsStorageProtocol.cpp) 使用重叠 I/O。连接重试、请求写入、回复头与正文共用 15 秒预算。超时使用 `CancelIoEx` 并等待该次 I/O 排空，随后映射现有 HTTP 503。`[UNVERIFIED]` 各调用场景的 Hook 线程归属、异步 Task ABI 和历史卡图成因仍待取证。

`[CODE_VERIFIED]` 现役三承载由同一 MatchRunner ActiveSession/AcquisitionTask 取得，DS进程真实退出后才允许释放仍被使用的运行租约、管道和源文件pin；停止请求已发或上层Stop曾尝试过，不等于物理退出。启动验收复用运行算法但隔离其TMS证据目录，不能把验收全量hash步骤自动加到每次生产开局。
