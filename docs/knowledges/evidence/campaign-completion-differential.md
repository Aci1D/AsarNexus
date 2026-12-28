# 证据：Forge 战役完赛状态机与原生转场差异（2026-11-26）

> **证据附录**：原始取证记录，按原文保留；其中的日期、基线提交和候选包均为当时的值。已沉淀的结论见 [`docs/knowledges/`](../INDEX.md) 各主题页，以主题页为准。

> **阶段定位**：纯逆向取证与差异审计（Pure Evidence Collection）。未修改任何生产源码与 `docs/knowledges/`，未启动 `Halo5Forge.exe` 或 `halo5server.exe`。
> 下文原生行为结论均为 `[IDB_VERIFIED]`，Revived 实现结论均为 `[CODE_VERIFIED]`，跨进程因果链标注 `[INFERRED]`。

---

## 0. 版本一致性门禁与环境核验

| 检查项 | 核验结果 | 证据来源 |
| :--- | :--- | :--- |
| `Halo5Forge.exe` PE 指纹 | `TimeDateStamp=0x5A9E5422`，`SizeOfImage=0x0751A000`，`ImageBase=0x00007FF763100000`，`AddressOfEntryPoint=0x02A37354`，`SHA256=d4cbaf4d675e3cf61a215944c8e75f60afb1313fa71632c2c607c2aa33f1ee61` | `[CODE_VERIFIED]` 盘面 PE 头、`ImageProfiles.h`、`NativeBinaryFingerprints.cs` |
| 旧报告基线对比 | [`2026-11-25-native-campaign-mission-advance-evidence.md`](campaign-mission-advance.md) 与 [`native-campaign-reference-behavior-model.md`](campaign-reference-behavior-model.md) 记录的 Forge RVA（`0x135F7C0`、`0x2560DC0`、`0x255FAD0`、`0x256A7D0`、`0xACF5C0` 等）在当前 PE 与 IDB 中逐字节吻合 | `[IDB_VERIFIED]` |

---

## Report A：Forge 原生 Campaign 完赛状态机

### A1. 状态字段全量读写者与复位边界矩阵

TLS `game_globals` 获取路径：`gs:[0x58][TlsIndex(0x5F1D56C)] + 0x15A0`（`0x135F610`/`0x1363900` 反编译见 `NtCurrentTeb()->ThreadLocalStoragePointer[TlsIndex] + 5536`）。以下全部偏移均以 `Halo5Forge.exe` 模块基址为基准（`+0x56748 = 354120`, `+0x56750 = 354128` 等）：

| 字段（相对 `game`） | 原生读取者（RVA & 语义） | 原生写入者（RVA & 写入条件/值） | 复位者（RVA & 边界） | 备注 / 线程 |
| :--- | :--- | :--- | :--- | :--- |
| `game+0x00` (`u8`) / `game+0x01` (`u8`) | `0x1360B10`（需 `[0]==0 && [1]!=0 && [+0x56748]!=0`）、`0x1360FA0` / `0x1362720`（需 `[0]!=0 || [1]!=0`）、`0x1361270` / `0x135F0A0` | 游戏初始化置位；`0x13601F0` (`game_globals_dispose_from_old_map`) 在 `0x1360386` 写 `*(game+1) = 0` | `0x13601F0` 仅清 `+1` 与 `+0x56748` | `+0` 区分“主模拟/主机有效”，`+1` 标识 `game_globals` 当前挂图激活 |
| `game+0x37240` (`u32`, `225856`) & `game+0x0C` (`simulation`) | `0x135F0A0`（`+0x37240 == 2`）、`0x1361270`（`+0x37240 != 0 && (+0x37240 != 2 || (+0==0 && +1==0))`）、`0x1360F20`（`+0x0C != 2`）、`0x1361050`（`(+0x0C - 2) <= 1`） | 模拟层连接状态机写入 | 世界销毁/重连时更新 | 客户端联机时 `simulation(+0x0C)==2` 且 `+0x37240==2` |
| `game+0x56748` (`u8`, `354120`) | `0x1363900` (`game_won` 前置)、`0x1360B10` | 地图世界就绪后置 `1` | **`0x13601F0`（`0x1360250`）清 `0`** | 在 `MainGameUnloadAndPrepareForNextGame (0xACDDD0)` 期间清零 |
| `game+0x56749` (`u8`, `354121`) | — | 辅标记 | **`0x135F6C0`**、`0x1360740` (`game_new_map`, `0x1360872`) 清 `0` | **`0x13601F0` 不清此位** |
| **`game+0x56750`** (`u8`, `354128`) **`endRequested`** | `0x1363900`（`==0` 允许 `game_won`）、`0x135F7C0`（`==0` 允许 `game_end`）、`0x135F610`（`!=0`）、`0x135F0F0` / `0x135F130` / `0x135F170`（均要求 `!=0`）、`0x13601F0`（ETW 记录） | **`0x135F7C0` (`game_end`)** 在 `0x135F837` 写 `1` | **`0x135F6C0`**、`0x1360740` (`game_new_map`, `0x136087B`) 清 `0` | 仅可写入一次（幂等锁）；**`0x13601F0` 不清此位** |
| **`game+0x56751`** (`u8`, `354129`) **`endProcessed`** | `0x135F610`（要求 `==0`）、`0x135F0F0` / `0x135F130` / `0x135F170`（均要求 `!=0`） | `0x135F7C0` 写 `0` -> 尾调 **`0x135F610`** 于 `0x135F66B`/`0x135F6A2` 写 `1`；`0x135EF50` / `0x135EF90` 调用后显式置 `1` | **`0x135F6C0`**、`0x1360740` (`0x1360884`) 清 `0` | **`0x13601F0` 不清此位** |
| **`game+0x56754`** (`u32`, `354132`) **`endReason`** | `CampaignLocalReport` 等外部观察（原生逻辑主要看布尔标记） | **`0x135F7C0(reason)`** 于 `0x135F84B` 写入 `a1`：`5` = 通关/`game_won` 或 Score Attack 重开；`0` = `ClientInGameHandler::Terminating` (`0x25624B0 -> 0x135EF50(0)`) 提前退出 | `0x1360740` (`game_new_map`, `0x136088D`) 清 `0`（**注意 `0x135F6C0` 不清 `+0x56754`**） | **`0x13601F0` 不清此位** |
| **`game+0x56758`** (`u8`, `354136`) **`game_won`** | 供脚本/统计/观察读取（DS `DsReport.cpp` 锁存此位） | 仅 **`0x1363900` (`game_won`)** 于 `0x1363A9D`/`0x1363AA6` 写 `1`（旧生命周期日志分支除外）。**Co-op Client 不运行 `0x1363900`，故客户端此位恒为 `0`** | **`0x135F6C0`**、`0x1360740` (`0x1360896`) 清 `0` | **`0x13601F0` 不清此位** |
| **`game+0x5675A`** (`u8`, `354138`) **`advanceRequested`** | `0x135F130`（`endRequested && endProcessed && advanceRequested` -> 被 `0x27C2C20` 视作推进等待中，不提前触发 EndGame） | `0x135F7C0` 写 `0`；**`0x135F760`** 写 `1`，由 `0x142D480`（`ManagedCampaignGameEngine::Update` 于 `HasNextSubmap != -1`）与 `0x131CDC0`（`HasNextSubmap != -1`）调用 | **`0x135F6C0`**、`0x1360740` (`0x136089F`) 清 `0` | 非末子图切图置位；**`0x13601F0` 不清此位** |
| **`game+0x5675B`** (`u8`, `354139`) **`terminalRequested`** | **`0x135F170` (`game_won_ready`)**：唯一判定式 `endRequested != 0 && endProcessed != 0 && terminalRequested != 0` | `0x135F7C0` 写 `0`；**`0x135F790`** 写 `1`，由 **`0x142D480`**（`HasNextSubmap(mission, map) == -1` 末子图完赛）与 **`0x131CDC0`**（`0xACFFA0` 重开时无条件置 `1`）调用 | **`0x135F6C0`**、`0x1360740` (`0x13608A8`) 清 `0` | 注意：提前退图调用 `0x135EF50(0)` **不置 `+0x5675B`**；**`0x13601F0` 不清此位** |

### A2. 关键谓词与 `game_won -> game_end(5) -> game_won_ready -> EndGame` 完整调用链

1. **核心状态谓词（均 `[IDB_VERIFIED]`）**：
   - `0x135F0F0`：`endRequested(+0x56750) != 0 && endProcessed(+0x56751) != 0`（客户端与通用结束判断；注意不要求 `+0x56758 won` 或 `+0x5675B terminalRequested`）。
   - `0x135F130`：`endRequested && endProcessed && advanceRequested(+0x5675A)`（子图切图等待中）。
   - **`0x135F170` (`game_won_ready`)**：`v0[354128] != 0 && v0[354129] != 0 && v0[354139] != 0`（即 `endRequested && endProcessed && terminalRequested`，**实际并不读取 `+0x56758 game_won`**）。
   - `0x1360F20`：`game == 0 || (game[0]==0 && game[1]==0) || game+0x0C != 2`（为真表示非 Co-op Client，即权威端/本地）。
   - `0x1361270`：存在激活 `game` 且 `game+0x37240 != 0 && (active || +0x37240 != 2)`；`0x135F0A0`：激活 `game` 且 `+0x37240 == 2`（模拟从机/客户端）。

2. **Host / Solo 自然完赛调用链**：
   - **Step 1（HaloScript `game_won` -> `0x1363900`）**：检查 `!0x5DEC90() && game != 0 && game+0x56748 != 0 && game[0]==0 && game[1]!=0 && game+0x56750==0`。在 `game_mode == 1` 且 `0x21E22D0() != 2` 时，若 `GetNextSubmap(mission, mapId) == -1`（**末子图**），通过 **`0x225EF90`**（仅当 `byte_7FF7681B48C4 != 0` 即 DS 才广播 **msg 49 / 20B**）与 `0x2266010` 记录通关成就/进度；写入 **`game+0x56758 = 1`**，尾调 **`0x135F7C0(5)` (`game_end(5)`)**。
   - **Step 2（`game_end(5)` @ `0x135F7C0`）**：
     - 幂等门控：`+0x56750 != 0` 直接返回（忽略重复结束）。
     - **Site 0 @ `0x135F802`**：若 `game_mode != 1` 或 `IsCampaignScoreAttack(0x131D6D0) && NextSubmap == -1 && !0xACFF90()`，调用 **`Game_RequestExitExperience (0x135EC30)`**。
     - 置 **`+0x56750 = 1`、`+0x56751 = 0`、`+0x56754 = 5`、`+0x5675A = 0`、`+0x5675B = 0`**。
     - **Site 1 @ `0x135F886`**：若 `game_mode == 1` 且关卡/任务索引有效且 **`!IsCampaignScoreAttack()`**，调用 `0xACE170(NextSubmap == -1)`（仅在 `0x21E2200()` 且 `byte_7FF7681B0250 & 2` 时触发 `0x881160()` 战役终局展示，不阻止正常结束）。
     - 尾调 **`0x135F610()`**。
   - **Step 3（`0x135F610` 消费请求）**：
     - 检查 `+0x56750 != 0 && +0x56751 == 0` -> 取 `ManagedGameEngine` 实例 `v3` (`0x1366830`)，调 `vt+0x128`（5 枚 `c_game_engine` 虚表均指向 `0x13E3AC0`，指令 `C2 00 00` / `ret 0` 不改 `RAX`，依赖 `RAX` 低字节非零！），置 **`+0x56751 = 1` (`endProcessed`)**，调 `vt+0xE8` (`0x13E07B0` `nullsub_462`)。
     - 若 `!0x1361270() && !0x135F0A0()`（仅单机/非网络），调 `0xA90820()`。
   - **Step 4（全局事件复制 Host -> Client）**：
     - 权威端 `0x13CA6F0` 检查 `0x1360B10() && 0x13610D0() && 0x1360F20()`（非 Client），调用 **`0x20E7590(0)`** 编入全局事件 `type=0`。
     - Co-op Client 在 `0x20E71D0` 解码 `case 0` 直接调用 **`0x135F7C0(5)`**：**绕过 `0x1363900`，故客户端 `endRequested=1, endReason=5, endProcessed=1`，但 `game+0x56758 (won)` 保持为 `0`！**
   - **Step 5（子图推进 vs 终局终端置位 @ `0x142D480`）**：
     - `ManagedCampaignGameEngine`（虚表 `0x35E7070` slot `+0x118` / `280`）每帧检查 `0x1361430()`；查询 `GetNextSubmap(mission, mapId)`（`0xAD78E0`）：
       - **非末子图（`!= -1`）**：调 `0x135F760()` 置 `advanceRequested=1`；若 `!0x1361270() && !0x135F0A0()` 调 `0xACFF60()` 写 `byte_7FF768F58ECE = 1` 直接触发子图加载（**不置 `terminalRequested`**）。
       - **末子图（`== -1`）**：调 **`0x135F790()` 置 `terminalRequested (+0x5675B) = 1`**！
   - **Step 6（生命周期收割 @ `0x27C2C20 lifecycleingamehelper`）**：
     - `HostInGameHandler::Update (0x256B430)` 与 `ClientInGameHandler::Update (0x2562780)` 均调用 `0x27C2C20`。
     - 在 `!0x1361270() && 0x135F0F0()` 分支：
       - 若为房主 (`0x1360FA0()`) 且 **`game_won_ready (0x135F170)` 为真**：置 **`*outEndGame = 1`**（调 `0x1357130(5)`）。
       - 若为房主且 `0x135F130()` (`advanceRequested`) 为真：保持当前状态继续切子图，不结束会话。
       - 若非房主（Co-op Client）且 `0x135F0F0()`（`endRequested && endProcessed`）为真：走 `LABEL_25` 直接置 **`*outEndGame = 1`**（无需等待本地 `terminalRequested`）。

3. **异常结束 / 重开写入者**：
   - `ClientInGameHandler::Terminating (0x25624B0)`：若 `0x135F0F0() == 0`（客户端尚未收到 `game_end(5)` 即退局/断线），调 `0x135EF50(0)` 写入 `endRequested=1, endReason=0, endProcessed=1`，`won=0, terminalRequested=0`。
   - `main_game_reset_map (0xACFFA0)`：在 `0xAD008C` 若 `IsCampaignScoreAttack() && !0x5DEC90()`，调用 **`0x131CDC0`**，置 `game_end(5)` + `terminalRequested=1`（+ `advanceRequested=1` 若有下一子图），并通过 `session->vt[312]`（Host）或 `vt[248]`（Client）通知重开。

### A3. 复位边界与新旧世界窗口期

| 时机 | 调用函数 (RVA) | `+0x56748` | `+0x56750/51` | `+0x56754` | `+0x56758` | `+0x5675A/5B` | 安全窗口结论 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| 退出世界 / 卸图 | `0xACDDD0 -> 0x13601F0` | **清 `0`** | **保留残留** | **保留残留** | **保留残留** | **保留残留** | `0x1360369` 仅读取并记录 `+0x56750`；卸图后新图未建前字段仍是上一局残留 |
| 显式复位子集 | `0x135F6C0` | 不改 | **清 `0`** | **不改** | **清 `0`** | **清 `0`** | 仅清理结束/推进布尔位 |
| 新图初始化 | `0xAD0410 -> 0x1360740` | 由开图逻辑置 `1` | **清 `0`** | **清 `0`** | **清 `0`** | **清 `0`** | 同时清 `+0x56749`、`+0x56760` (`skullMask`?)、`+0x5676C` |

**单人 / 合作边界差异**：两模式共用同一 `game_globals` 复位函数 (`0x13601F0` / `0x1360740`)；关键差别是合作客户端 **没有** 在 `game_end(5)` 前设置 `game+0x56758 = 1`，且客户端可能在收到 `Host` 会话拆毁时先于本地世界卸载进入 `ClientEndGame` 或于 `ClientEndGame` 期间才完成 `0xACDDD0`。

---

## Report B：Solo vs Co-op 生命周期、PGCR 与 4 模式场景矩阵

### B1. 生命周期核心转移与异步 Continuation（`[IDB_VERIFIED]`）

状态枚举（`0x6960760`）：`0: ClientSetup`, `1: ClientPreGame`, `2: ClientStarting`, `3: ClientInGame`, `4: ClientEndGame`, `5: ClientLeaving`, `11: HostSetup`, `12: HostWaitForAllocation`, `13: HostPreGame`, `14: HostInGame`, `15: HostEndGame`, `16: HostStarting`, `17: Teardown`。

#### 1. `HostInGameHandler` (`0x3860180`) -> `HostEndGame` (`0x3860730`)
- **`HostInGameHandler::Update (0x256B430)`**：
  - 若 `*(a1+80) & 1`：调 `0x27C3120 -> begin_load_map (0x27C2000)` 读图后清 bit 0。
  - 正常局内调 `0x27C2C20(..., &v8)`：当 `v8 != 0`（`game_won_ready` 为真）置 **`*(a1+80) |= 4`**（bit 2）。
  - **同任务非末子图切图**：当 `!0x27C2B70(session)`（已加载地图不匹配会话新图/子图）时，清 `*(a1+96) = -1` 并置 `*(a1+80) |= 1`（不置 bit 2，直接在 `HostInGame` 内换图）。
- **`HostInGameHandler::TransitionReq (0x256B1C0)`**：`!0xACF5B0() && (*(a1+80) & 4) != 0 && 0x26EB840(v4, 1)` -> 请求切至 **`15 (HostEndGame)`**。
- **`HostEndGame::Enter (0x2569CF0)`**：清 `+84/+85 = 0`、`+80 = -1`、`+86 = 0`；若当前已入局玩家 `> 0` 且处于 setup 态，置 `+86 = 1` 并等待会话重置异步完成。
- **`HostEndGame::Update (0x256A7D0)`**：
  - 先查 `0x25685D0()`（是否需要强制中止）；否则查会话模式 `v11 = session->vt[48]()` (`1 = Campaign`, `3 = Custom`, `5 = Forge`)。
  - **关键 Site 5 @ `0x256A9B2`**（仅 Campaign `v11 == 1`）：
    - 条件 `!game_won_ready(0x135F170) || IsCampaignScoreAttack(0x131D6D0)`：
      - **`false`（Normal 自然通关）**：调用 **`0x25683A0(a1, &1)`**（`GetNextCampaignMission(mission)` -> 末关 `-1` 调 `0x21E2BF0(2,0,1)`、置 `+85=1`、`+80=0`；非末关 `+84=1`、调用 `session->vt[312]` 传入 `&nextMission` 发往下一关）。
      - **`true`（Score Attack 自然完赛 或 中途异常终止）**：**节流打印 `"WaitingForMissionAdvance"`，原地阻塞等待客户端投票（Msg 47）或全员离场！**
- **`HostEndGame::TransitionReq (0x2568060)`**：`+86 != 0` 拒绝切出；无人 -> `byte_7FF7681B48CB ? 17 (Teardown) : 12 (HostWaitForAllocation)`；有人且 `+80 == -1` 需等待 `session->vt[152]` 返回非零（`"WaitingForMatchId"`）后切至 **`13 (HostPreGame)`**，否则 `+80 != -1` 切 `17 (Teardown)`。

#### 2. `ClientInGameHandler` -> `ClientEndGameHandler` (`0x38605A0`) -> `CampaignEndGameAction (0x255FAD0)`
- **`ClientInGameHandler::Update (0x2562780)`** 与 **`TransitionReq (0x2561A90)`**：收到 `game_won_ready`/`0x135F0F0` 或 `ClientInGameHandlerGameTerminated` 置 `+88 = 0` -> 切至 **`4 (ClientEndGame)`**；若 `DifferentGameId` 或 `PlayerSessionTypeNone` 置 `+89 = 1` -> 直接切 **`5 (ClientLeaving)`**。
- **`ClientInGameHandler::Terminating (0x25624B0)`**：若 `!0x135F0F0()`（尚未 `game_end`），补发 **`0x135EF50(0)`**；若 `game_id` 匹配则调 `0x2077040(0)`。
- **`ClientEndGameHandler::Enter (0x2560DC0)`**：
  1. 复位 `+91/+92/+88/+90/+96/+100 = 0`。
  2. **`0x2560E19`（LAN 夹紧点 #2）**：若 `*(life_cycle + 6032) == 2`（LAN 模式，`0x641A8E0 == 2`），**原生强制把 `v4 (entryActivity)` 改写为 `0`！**（Revived 在 `0x2560E21` Hook 恢复为 `3`）。
  3. **`0x2560EE2`（Site 2）**：`if (entryActivity != 3 || IsCampaignScoreAttack())`:
     - 若为真：若 `activity != 1`，置 `+89 = 0`，并在 `byte_7FF7679B4969 != 0 && !0xACFF90()` 下调用 **`0x1DDECA0()`**（按 `PlayerStatsServices::vt[112]` 状态将 `dword_7FF769515D98` 设为 `1..5`，Campaign Score Attack 下为 **`4 = PGCR`**）；随后调用 **`0x20765C0()`**。
     - 若为假（Normal Campaign，`entryActivity == 3 && !IsScoreAttack`）：**不打开 PGCR（`0x6415D98` 维持 `0`），也不调用 `0x20765C0()`。**
- **`ClientEndGameHandler::Update (0x2561330)`**：
  - `activity == 3 (Campaign)` -> **`0x25613EE`（Site 3）**：
    - `IsCampaignScoreAttack() == true`：置 `v5 = 1`，即 **`*(a1+88) = *(a1+89)`**。客户端停留在 `ClientEndGame (4)` 等待用户界面动作或房主切换。
    - `IsCampaignScoreAttack() == false`：若会话在线 (`0x225ED90`) 且 `0x21E22D0() == 1`，向 **`CampaignEndGameAction (0x255FAD0)`** 传入 `action = 2`（重玩/继续推进），否则直接置 `*(a1+88) = 1`（允许 `TransitionReq` 返回 `1 ClientPreGame` / `5 ClientLeaving`）。
- **`CampaignEndGameAction (0x255FAD0, vtable +0x28 OnEvent)`**：
  - 入口守卫：若 `+91` 或 `+92` 已置位，立即完成返回 `+92`（防止重复点击）。
  - **路径 1：会说话/有在线或局域网会话 (`0x225ED90(session) != 0`)**：
    - 仅当当前客户端为 **Host（本分支内调用 `0x225ED90` 与 `GetNextCampaignMission`，本地仅 Solo Host 会进此路或 Forge 当 Host）**：若 `*a3 == 1 (Next)` 取当前任务、若 `*a3 == 2 (Replay)` 取下一任务（注意！`0x255FB58..0x255FB65` 中 `*a3 == 1` 取 `current`、`*a3 == 2` 取 `GetNext` 与 Msg 47 的 `1->2 / 2->1` 对调逻辑，最终 `v34 == -1` 时调 `.then 0x25611B0` 置 `+90 = 1 -> 5 (ClientLeaving)`，`v34 != -1` 时调 `.then 0x2561270` 成功则置 `+92 = 1 -> 1 (ClientPreGame)`）。
  - **路径 2：非 Host / Co-op Client（无论会话在或已断开，都会进入 **`0x255FD43`（Site 4）**）**：
    - 判定 `IsCampaignScoreAttack() || 0x21483B0()`：
      - **`true`（PGCR 模式 / 或 Revived Site 4 `game == nullptr && postgameUi == 4` 兜底）**：
        - 若会话已死（`v36 == 0 || v36->vt[336]` 返回非零）：若 `*a3 != 3` 调 `0x1C768B0`，然后置 **`*(a1+90) = 1 -> ClientLeaving (5)`**！
        - 若会话仍活且 **`*a3 == 3 (Leave)`**：调 **`0x1DDE280()`** 清 PGCR UI (`0x6415D98 = 0`) -> **`RequestGotoLobbyActivity(5, 4)` (`0x214A530`)** -> 置 **`*(a1+90) = 1`** -> **`ClientLeaving (5)`**！
        - 若会话仍活且 **`*a3 == 1 (Next)` 或 `*a3 == 2 (Replay)`**：调 **`0x225F170(session, *a3==1 ? 2 : 1)`** 发送 **Msg 47** 投票给 Host/DS！**若底层 DS 会话已关闭 (`peer == -1`)，`0x225F170` 直接返回 `0`（失败），不关闭 PGCR、不置 `+90 = 1`、不切换生命周期！**
      - **`false`（Normal Campaign）**：`*a3 == 3` 走 `0x2142D60(..., 0)` 离场（`retval = 0`）；否则返回 `1`（推进至 `ClientPreGame` / 退出结束态）。

#### 3. 结算报告管线与 UI 消费（`0x135EC30` -> `0x22FD040` -> `0x1CC3B20` -> `0x1767650`）
1. `0x135EC30` (`Game_RequestExitExperience`)：若 `*(0x641A8E0) == 2` 原生将 `v3` 强置 `0`（Revived Hook `0x135ECD1` 恢复为 `3`）并从 `session+408->vt[160]` 取 `matchId`；对 `service (0x6981C80)` 调用 `vt[144]` 及 `vt[104]` 传入 `(v3, &matchId, ...)`，异步完成后进入 **`0x22FD040`**。
2. **`0x22FD040`**：持有锁 `service+1064`，在 `try/catch` 解析线上 Bond 报告，无论成功（`bl=1`, `report+120=1`）或捕获异常（`bl=0`, `report+120=0`）均向 `service + 512 + 24*activity` 写入 `ready=1`，并在 **`0x22FD65A`** 调用 `0x230E1C0`，随后在 **`0x22FD669` 将 `service + 772` 的当前 MatchId 清零！**
3. **`0x1CC3B20` (`ExitExperienceDataContext`)**：在 `0x1CC3D0B` 检查 `report + 120 == 0` 写入 `context + 125` (`contextError`)。因此离线空报告虽 `history.ready=1`，若未被本地合成报告及时覆盖，仍导致 `contextError = 1`。
4. **`0x1767650` (`CampaignVmUpdate`)**：经 `0x176BDC0(a1) == 3` 过滤，消费 `ExitExperienceDataContext + 32` 中的 `missionGuid (+88)`、`difficulty (+376)`、`duration (+344)`、`skulls (+384..+392)` 刷新 Score Attack PGCR UI。

---

### B2. 4 模式 × 4 终局场景行为对比矩阵（原生 Forge vs Revived Forge）

| 模式 | 场景 | Forge 原生未打补丁行为 (`[IDB_VERIFIED]`) | Revived 现行行为 (`[CODE_VERIFIED]` + `[INFERRED]`) | 关键差异与风险 |
| :--- | :--- | :--- | :--- | :--- |
| **1. Solo Normal** (`mode=1, sim=0, scoring=0`) | 非末子图切换 | `0x142D480` 置 `advanceRequested=1`，经 `0xACFF60 -> 0xACF5C0 -> 0xACFC70 -> 0x2289780(=0) -> 0xACF270` 原地切子图；不触发 `game_end(5)` | 原生保留，行为一致 | 无 |
| **1. Solo Normal** | 非终章末子图通关 | `0x1363900` 置 `won=1`，调 `game_end(5)`；Site 0=`false`，Site 1 触发 `0xACE170`；`0x142D480` 置 `terminalRequested=1`；Local 结束并进入下一关加载 | 原生保留（`UseCampaignAutoAdvance == false`），行为一致 | 无 |
| **1. Solo Normal** | 最终任务通关 / 提前退出 | `game_end(5)` / `game_end(0)` 退出关卡回主菜单/大厅 | 原生保留 | 无 |
| **2. Solo Score Attack** (`mode=1, sim=0, scoring=1`) | 非末子图切换 | 同 Normal（`HasNextSubmap != -1` 时 `0x135F802` 不进 ExitExperience，`0x142D480` 切子图） | `0xAD0487/0xAD04CA` 保持 `scoring=true`；仅 `Sites 0..3` 被 `UseCampaignAutoAdvance` 改写为 `false` | 若在 Solo Score Attack 成功完关（`won=1, reason=5`），因 `Sites 0..3` 为 `false`，跳过 PGCR 直接自动连关；`CampaignLocalReport` 未激活（因跳过 `0x6415D98=4`） |
| **2. Solo Score Attack** | 非终章末子图通关 / 终章 | `0x135F802` 调 `Game_RequestExitExperience`，`ClientEndGame` 开 `PGCR (4)` 并等待玩家点 Next/Replay/Leave | **`CampaignAutoAdvance` 在 `Sites 0..3` 强制返回 `false`** -> 伪装为 Normal Campaign 自动推进下一关，**取消 Solo PGCR** | 有意的产品策略偏移（Solo Score Attack 改为连关，仅在无 `won=1` 或早退时保持原生） |
| **3. Co-op Normal** (`mode=1, sim=2, scoring=0`) | 非末子图切换 | DS (`14 HostInGame`) 更新会话图 -> Client `0x27C2B70 == 0` 置 `*(+80)|=1` -> 客户端与 DS 各自在 `InGame` 内調 `0x27C3120 -> 0x27C2000` 加载下一子图（**不走 `4`/`15`**） | 原生保留，但注意 `DsReport` / `MatchRunner` 须容忍 `Lifecycle==14 && WorldState!=4` 加载窗口 | 若过图时间超过 `transitionLoadingTimeout` 会触发 `DS_TRANSITION_TIMEOUT`；另见 `0x27BC660`/`0xAD0410` 子图 `0->1` 跳过逻辑 |
| **3. Co-op Normal** | 非终章末子图通关 & 终章通关 | DS 置 `won=1 -> game_end(5)` 并广播 Global Event `0` -> Forge 收包执行 `game_end(5)`（`won` 仍为 `0`），Site 0/2/3 均 `false`，不开 PGCR；DS 进 `15 -> 13`（重配下一关）；Forge 进 `4 -> 1 (ClientPreGame)` 或 `5 (ClientLeaving)` | DS 进 `15` 时 **`MatchRunner` 立即标记 Draining 并关闭 DS**，Room 发 `clearGame: true`；Forge 若 `game` 尚在且 `0x2560E21` 留住 `activity=3`，跳过 PGCR；随后借 `CampaignCompletionObserver` 劫持 `event 3/7/8 -> 6` 回 `theater_lobby` | **并发竞态高危区**：若 `game` 先卸载再进 `0x2560DC0`，`0x2560E21` 退回 `activity=0`，导致误走 `0x2560EE2` 的 `activity != 3` 分支调用 `0x1DDECA0()` 与 `0x20765C0()`；且原版不杀 DS 可连关，Revived 每关拆服回厅 |
| **3. Co-op Normal** | 提前退出 / 断线 | `Terminating (0x25624B0)` 发 `game_end(0)`；`ClientInGame::Update` 置 `+89=1 -> 5 (ClientLeaving)` | 通过 `Site 0..5=false` 走正常退图，经 `IsPostMatchBarrierClearAsync` 校验后报 `InCoreLobby` | `action 36`/`action 37`/`action 34`/`op 12` 任一未清零会卡死回厅屏障 |
| **4. Co-op Score Attack** (`mode=1, sim=2, scoring=1`) | 非末子图切换 | 同 Co-op Normal（`NextSubmap != -1` 时不调 `0x135EC30`，不置 `terminalRequested`） | 同上 | 需区分 DS 首图 `0->1` 跳过 (`0xAD0487` / `0x27BCD0D`) 与正式过图 |
| **4. Co-op Score Attack** | 非终章末子图 / 终章通关 | DS 进 `15` 后于 `0x256A9B2` 停在 **`WaitingForMissionAdvance`** 等客户端投票；Forge 因 LAN 模式在 `0x135ECD1`/`0x2560E21` 将 `activity` 夹为 `0` 且无在线服务，**原生报错或无法打开 Campaign PGCR**，客户端发 Msg 47 给在役 DS 才可 Next/Replay | 1) Forge 借 `0x135ECD1` + `0x2560E21` 保留 `activity=3`，借 `CampaignLocalReport` 合成报告进 PGCR；2) **`MatchRunner` 于 DS 首报 `15` 立即杀 DS**；3) Forge `Site 3` 原生停留在 `ClientEndGame (4)` 等待用户操作；4) **`CoopClientCoordinator` 在 `0x6415D98 != 0` 期间挂起 `ClearGame` 上传**（最长 10 分钟） | **致命断裂点**：DS 已被杀死，若玩家在 PGCR 点 **Next (`1`)** 或 **Replay (`2`)**，`0x255FAD0` 调 `0x225F170` (Msg 47) 因断线返回 `0`，**UI 死锁无响应**；仅点 **Leave (`3`)** 且满足 `Site 4` 条件才能退回大厅；另见 `LocalReport` 对 `game` 与 `matchId` 的时序竞态 |
| **4. Co-op Score Attack** | 提前退出 / Abort | DS 因 `WaitingForMissionAdvance` 或无人切 `12/17`；Forge `endReason=0`，`ReportServiceReady` / `LocalReport` 不应当产出正常通关报告 | `CampaignLocalReportData::IsCoopCompleted` 严格要求 `endRequested && endReason==5`，故早退正确拒发本地 PGCR 报告 | 正确，但依赖 `0x6415D98` 未被 `activity=0` 错误弹窗 |

---

## Report D：`Loom`、正式切图、子图跳关与 `game_dispose`

| 阶段 / 机制 | 原生 Forge 函数与关键逻辑 (`[IDB_VERIFIED]`) | Solo vs Co-op / Normal vs Score Attack 差异 |
| :--- | :--- | :--- |
| **`main_game_change_update` (`0xACF5C0`)** | 轮询两个标志：1) `byte_7FF768F58ECE`（由 `0x142D480 -> 0xACFF60` 写 `1`）触发 **`0xACFC70() -> 0xACFB00() -> 0xAD0240() -> 0x2289780()`**；若 `0xACFC70()` 返 `0` 回主菜单 `0xAD0630()`；2) `word_7FF768F58ECF != 0` 调用 **`Loom (0x2A0A500)`**（模块管理 `qword_7FF7689FB848`，状态 `dword_7FF768AB7864`），待 `!0x981420()`（`==6` 就绪）且会话稳定 (`0x20791A0()`) 后调用 `0xACF330(&dword_7FF768F58EE8)` -> **`0xAD0410`** | **非末子图推进 (`0x2289780`)**：Solo 返 `0` 触发 `0x1362760 + 0xACF270` 切图；Co-op Client 返 `1` 仅作 no-op；Co-op Host 更新 `session->vt[176]` 并返 `1`，由双端 `InGameHandler` 借 `!0x27C2B70 -> *(+80)\|=1` 各自调 `0x27C3120 -> 0x27C2000 (begin_load_map)` 完成原局内切图 |
| **`Loom` 异步加载流 (`0x2A0A500` / `0x980E40..0x981420`)** | `0x2A0A500` 通过 `0x2A094B0`/`0x2A09EB0` 推进模块流式挂载与切换；加载画面枚举 global `dword_7FF768AB7864`（`6` 为就绪/空闲） | `main_game_change_update` 与 `begin_load_map` 均以 `Loom` 状态收敛后才进入 `0xAD0410`；V4 已证实此处与冷同步材质银行切换存在强耦合 |
| **开局子图跳过 (`0 -> 1`)** | `0xAD0410` 内含：`if (IsCampaignScoreAttack() && submap == 0) submap = ((uint32)(mission - 8) <= 1);`（任务 8 `w2_campsite`、任务 9 `plateau_start`）；同时 `0x27BC660` (`ClientPreGame`/`HostPreGame`, 含 xref `0x27BCD0D`) 若 `IsScoreAttack` 或 `v97[0]` 成立同样将 `submap 0` 重定向到过场后首图 | Score Attack 下开局默认跳过第 0 子图纯过场地图 (`0 -> 1`)；Revived **未** hook `0xAD0487`/`0xAD04CA`/`0x27BCD0D`，保留原版跳关规则（无论 Solo 还是 Co-op） |
| **旧世界卸载 (`0xACDDD0`)** | `MainGameUnloadAndPrepareForNextGame`：打日志后于 `0xACDE35` 若 `0x1360B10()` 依次停模拟与渲染并调 **`0x13601F0`**；于 `0xACDF3A` 清理并结束；**不复位 `+0x56750..+0x5675B`** | 只要发生退回大厅/主菜单或正式切局（经过 `0xACDDD0`），`game+0x56748`/`+1` 清零但结束标记留在原地直到下次 `0x1360740` (`game_new_map`) |

---
