# 01｜合作战役玩法全链路逆向与实现契约（选人 / 选项 / TMS 存档 / X1 对齐 PGCR / 终局与连局）

> 分析镜像：`halo5forge.exe`（`12719`，`imagebase = 0x7FF763100000`）、`halo5server.exe`（`97230`，`imagebase = 0x140000000`）、`game_Release.exe`（X1，`imagebase = 0x140000000`）、`ServiceLink_release.dll`（`imagebase = 0x180000000`）、`XboxLiveServicesWrapperLib_release_uwp.dll`（`imagebase = 0x180000000`）
> 证据标注：`[IDB_VERIFIED]`（IDA 反编译/交叉引用核实）、`[CODE_VERIFIED]`（本仓源码核实）、`[LOG_VERIFIED]`（实机日志核实）、`[LIVE_VERIFIED]`（实机现象核实）。

---

## 0. 核心结论总览与跨域耦合不变量

与 [`03-coop-overhaul-adr.md`](../platform/03-coop-overhaul-adr.md) 聚焦的“加房/连专服/退队”控制面并行，合作战役局内五大玩法链路已通过 X1/Forge/DS 三镜像一阶逆向闭环并落地：

1. **选人界面与键盘全链路交互（§1）**：`12719` 与 `97230` 的选人消息（`0x1A/1B/1C/31/32`）和模拟组件位级一致 `[IDB_VERIFIED]`。30s 纯黑屏与截断闪烁已通过 `0x15CF20B`/`0x15CF255` 还原 X1 `0x718E80` 合成次序 + `drawSelection` 64 位 `uintptr_t renderContext` 签名 + `0x132561B` 1P 隐藏抑制 + 单宿主 `ausar_visor_menus (0x5DA21966)` 根治；键盘方向键与回车确认已通过**双层联网门控放行**（`0x1C8847A -> 0x1DDBD50` + `0x1C90648 -> 0x06E5D80` 解除 `buttonId 0..3/8..11` 丢弃，放行 `Enter=0` / `Escape=1`）、**`0x36A4710` `SelectionUiInputEvent` 24 B 栈拷贝左右→上下重映射**以及 **`0x16EB669` `character_select.luac` 临时拷贝 `R5 != 0` 字节码门控**（解除 1P `OnUpdateCharacterItemState` 误锁 `InitialFocusEnabled = false`，同时 100% 保留 2–4 人主角补位锁定）完整闭环。
2. **难度 / 16 骷髅头 / Score Attack（§2）**：引擎注册 **16** 个骷髅头（`0..15`，含 `Blue = 0xE8C3F103` 位 `0x8000`）；Score Attack 由 `GameVariantDefinition = "campaignarcade"`（`__cms__/campaign/campaignarcade.bin`）驱动；`DsStart.cpp` 废除异步 `0x139CC60` 循环，改为 `0x12DBE20` 同步原位写入。选槽续玩通过本局 CMS 装载档内完整变体。
3. **合作 TMS 纯本地存档与专服续玩恢复（§3）**：`Halo5Forge.exe` 全部 4 个 TMS IAT 槽均仅有 1 xref、0% 非战役调用、0% 与 WGS 重叠 `[IDB_VERIFIED]`。合作槽 `5..9` 锁定 `LocalOnly (2)`；元数据 `+0x28 timestampFileTime` 填 Windows `FILETIME`；刷新走无锁两阶段主线程 `0x1C58920(profile, 1)` + 35ms `0x1DDDD50(6)`，remount 验证 `FT-ID-06` 重挂载；`VerifiedResume` 与退局队长预拉覆盖全槽 `5..9` 且全链路持久化 `LevelOffset (cl)`；专服续玩侧修复 **`answerInboundBodyTask` 调用 `ServiceLink + 0x2AF80(holder + 0x40, length)` 置位 `http_msg_base::_m_data_available`**（解除 `0xF7C990 -> content_ready (+0x7D440)` 永久挂起与 `worldState == 2` 30s 超时强停）。
4. **合作 PGCR 结算页与任务推进（§4）**。原生结算分派受 Score Attack（`campaignarcade`）及 UI 条件门控。Revived 保留两处 LAN `activity == 3` 和结算窗口期间的 `ClearGame Action 27` 持有策略。现役点位 `5` 在 Forge 宿主 `HostEndGame` 中覆盖计分谓词，具体效果见 §4.1。 `[IDB_VERIFIED]` `[CODE_VERIFIED]`
5. **真实通关判定与零自动换关（§5）**：`DS HostInGame::Update (0x2526460)` 在 `PeerCount == 0` 退局时同样触发 `(14,4)->(15,1)`（`won == 0`）。`ff9d702` 在 `DsReport.cpp` 主线程锁存真实 `game_won`（`TlsGetValue(*(0x6618120))+0x56758 == 1`，唯一写者 `DS 0x12D4490`）输出 `kDsReportFlagCampaignWon (0x0800)`；`LeaveGameRequest (Action 28)` 与 `LeaveGameWithFireteam` 在局中由房主或 1P 合作房发起时立即取消对局；**彻底移除 `AdvanceSelectionAfterMatchCompleted`**（无论退局或通关，大厅均不篡改房主当前选关）。

### 跨领域共享对象与 `FT-*` 守则对齐矩阵
| 共享边界 / 守则 | 跨域交互约束 | 对应实现约束 |
| :--- | :--- | :--- |
| **`CampaignClientState` (`0xC0` B)** | `MissionId(+0x00)`、`GameVariantDefinition(+0x10)`、`GameVariantOptions*(+0x40)`、`CampaignSlotId(+0x48)`、`ActiveZoneSet(+0x58)`、`LevelOffset(+0x80)`、`SaveGameVersion(+0x88)`、`CoreSaveLocalOverride(+0x98)` | 释放 `state+64`（`FT-DS-04`）；允许 `ActiveZoneSet == ""`；保留 `LevelOffset (cl)`；`DsStart` `0x12DBE20` 对新局同步应用房主选项，选槽续玩读取档内完整变体 |
| **`0x6415D98` (`postgameUi`) 与 `ClearGame`** | `ExitExperienceDataContextCampaign::Update (0x1767650 -> 0x135F930)` 无 `game_globals` 空检查；`CampaignCompletionObserver` 负责回 `theater_lobby` | 仅当 `0x6415D98 == 0` 后放行 `goto_campaign_solo (6)`（`FT-ID-03`）；`CoopClientCoordinator` 在 `op 12 postgameUi != 0` 期间挂起 `ClearGame Action 27` |
| **`FT-ST-01`（客户端选人只读边界）** | 联网模式下 `ForgeProbe` 严禁写 `PlayerSelectionManager+0x34/+0x55` 或拦截 `0x1326F80` | 客户端仅只读 `mgr+0x34/+0x65` 与 `player+0x544A != 4` + 渲染顺序修复 + 1P 隐藏抑制；1P 选非主角旁路严格落在 DS 侧 `0x39200A0+0xC0` |
| **`FT-GL-01`（主线程独占状态边界）** | `c_player_profile` 与 `0x1DDDD50` 仅 Forge 主更新线程可调 | `TmsMainThreadRefreshState` 仅在主线程 `ServiceTmsClientMainThread` 调 `0x1C58920(profile, 1)` 与 35ms 延迟 `0x1DDDD50(6)`，工作线程只设原子位 |
| **`FT-ST-03 / FT-ST-04`（双轨存储隔离）** | 严禁 Hook 单机 WGS IAT（`0x32846B0..C0/708/8D8`）；4 个 TMS IAT 槽 0% 非战役调用 | 合作槽 `5..9` 锁定 `LocalOnly (2)` 走 `TmsLocalStore`；彻底删除 `CloudSupported`/`TmsCloudUpload`/`op 49 Actions 1/2/5` |

---

## 1. 领域一：合作斯巴达选人（UI 呈现、1–4 人提交与模型语音）

### 1.1 已验证端到端调用链（`DS <-> Wire <-> Forge`） `[IDB_VERIFIED]` `[CODE_VERIFIED]`
- **核心单例与结构体布局（Forge 与 DS 布局 1:1 对齐）**：
  - Forge：`halo5forge.exe+0x1324C80` -> `0x5FA7540`（vtable `0x35BFEA0`）；DS：`halo5server.exe+0x12BC410` -> `0x6617480`（vtable `0x39200A0`）。
  - 虚表槽 `0..34`（`+0x00..+0x110`）完全一致，槽 35 分叉（`EnterState` 在 DS 为 `+0x118` `0x12BE9A0`，Forge 为 `+0x120` `0x1327270`）。
  - `PlayerSelectionManager` 关键字段：`+0x34` `m_currentState`（`3=InitialSelectionTime`, `4=JIPSelectionTime`, `5=MainCharacterReplacementTime`, `6..7=AutoAssignWait`, `8=OkayToSpawn`, `9=Stable`）、`+0x48` `m_numActivePlayers`、`+0x4C` `k_Selected(==2)`、`+0x50` `k_Locked|k_Spawned(3..4)`、`+0x54/+0x55` 主角占用、`+0x65` 读档恢复中 `resuming`。
  - `Player Datum`（步长 `0x5948`，Forge TLS `0x5F1D56C -> tls+0x1560`，DS `0x661AC08`）：`+0x10` XUID、`+0x146` `player_is_female`、`+0x220` voice/model、`+0x544A` 选角阶段（`0..4`，`4=Spawned`）、`+0x544B` 槽位（`0..3`）。
- **下发、可见渲染与提交裁决**：
  1. DS `0x12BAE00` 广播 Msg `0x1C`（state-update）与 `0x1B`（server-approve）及 `player-character-selection-component`；Forge `0x251A2B0` 路由至 `0x13235C0` / `0x1323680`。
  2. 客户端 `0x1326F21`（`postUpdateSelection -> 0x1325590`）只读 `mgr+0x34 (3..7)`、`!resuming` 与本地玩家 `player+0x544A != 4`，通过 `CampaignShowCharacterSelection` 仅向单宿主 **`ausar_visor_menus`（`0x5DA21966`）** 派发 `0x94CA9F21`（`0x0038341B` WPF + `0x0038341C` Lua）；同时 `0x132561B`（`syncCoopSelectionVisibility -> 0x1DDF970`）在可见期抑制 1P 原生 hide 抖动。
  3. 渲染合成阶段，`0x15CF20B` & `0x15CF255` 在战役态（`0x1360FA0() != 0`）将 `cinematic_render_fade`（`0x07290D0`）提前至 RT `5` WPF `(4..5, 1)` 之前并恢复全屏视口（`0x152A3D0(qword_61E6A94, qword_61E6A94)`），与 X1 `0x718E80` 1:1 对齐。
  4. 键盘（A/B/上/下）或手柄触发 Lua `0x1F86110 -> 0x1326070` 发 Msg `0x1A` 至 DS `0x12BD5D0` 裁决（`character_select.wpf_screen` 无鼠标点击处理器）；状态 `7..9` 锁定并按 `140 * slot` 选取 biped/语音。

### 1.2 失败根因账本（全部已修复）
| 编号 | 现象/缺陷 | 确切根因 | 证据与落点 |
| :--- | :--- | :--- | :--- |
| **SEL-1** | 合作完全无选人 UI | Forge `0x1325590` 在 `mgr+0x48 <= 1` 强制隐藏且缺少 `H5MN` / `0x1326F21` 挂载 | `[IDB_VERIFIED]` `CampaignCharacterSelection.cpp` |
| **SEL-2** | 1P 合作只能选 0 号位主角 | DS `0x12BD5D0` 对 `active==1 && reqSlot!=0` 打回 `phase=1` | `[IDB_VERIFIED]` `DsSelectionObserver.cpp` (`vt+0xC0`) |
| **SEL-3** | 2–4P 中途加入（JIP）误给已出生队友重弹窗 | 未检查本地玩家 `player+0x544A == 4` | `[IDB_VERIFIED]` `CampaignCharacterSelection.cpp:229-243` |
| **SEL-4** | **30s 选人全程纯黑屏后才进开场过场** | 合作客户端 `0x13256BB`/`0x13A0415` 意图性调用 `fade_out(0,0,0,0)` 置 `composer_globals+0x2C390={1,0,0,0}` 遮蔽未出生 3D 世界，而 **Forge `0x15CF050` 颠倒了 X1 `0x718E80` 绘制次序**，在 `0x15CF255` 于 WPF `(4..5, 1)` 之后绘不透明黑幕盖住 RT `5` | `[IDB_VERIFIED]` `[LIVE_VERIFIED]` `4a20d3a` (`0x15CF20B` & `0x15CF255`) |
| **SEL-5** | 1P 隐藏抖动与双宿主挂载隐患 | `0x132561B -> 0x1DDF970` 在 1P 每帧发 hide；`ausar_start_menu (0x357F0FEC)` 与 X1 单宿主 `visor_menus` 不符 | `[IDB_VERIFIED]` `4a20d3a` (`0x132561B` + `CampaignSelectionShowHostMatches`) |
| **SEL-6** | **键盘回车确认被吞、左右方向键失配与 1P 光标锁死主角** | `0x1C904E0` 在 `0x1C90648 -> 0x06E5D80` 于联网无手柄时丢弃 `buttonId 0..3`（吞掉 `Enter=0` / `Esc=1`）；`InitialFocus` 仅收纵向 `UP/DOWN`；零售 `character_select.luac` `OnUpdateCharacterItemState` 对 `numActivePlayers == 1` 置 `onePlayerNeedsToChoose = true` 锁死 `InitialFocusEnabled = false` | `[IDB_VERIFIED]` `[CODE_VERIFIED]` `CampaignCharacterSelection.cpp` (`0x1C90648` + `0x36A4710` + `0x16EB669`) |

### 1.3 现役实现规格
1. **`native/ds_probe/DsSelectionObserver.cpp`**：仅当 `StartupRoster.Count == 1` 时由 `DsProcessHost` 注入 `ASARNEXUS_DS_CHARSEL_ALLOW_SOLO=1`，旁路 `0x12BAF1B`/`0x12BA9AF` 并包装 `0x39200A0+0xC0`（仅 `mgr+0x48 == 1` 暂置 `mgr+0x55 = 1`）。2P–4P 严禁开启。
2. **`native/forge_probe/campaign/CampaignCharacterSelection.cpp` + `CampaignSelectionPolicy.h` + `CampaignLocalEntryRouter.cpp`**：`0x15CF20B`/`0x15CF255` 战役门控恢复 X1 绘制次序；`drawSelection` 64 位 `uintptr_t renderContext` 签名消除截断闪烁；`0x132561B` 抑制可见期 1P hide；`postUpdateSelection` 只读 `player+0x544A != 4`；`CampaignShowCharacterSelection` 仅派发至 `ausar_visor_menus (0x5DA21966)`；`0x1C8847A -> 0x1DDBD50` 与 `0x1C90648 -> 0x06E5D80` 双门控放行选人期键盘方向键与回车/Esc；`0x36A4710` 栈拷贝 `RemapSelectionHorizontalInput` 将左/右键重映射为上/下；`0x16EB669 -> 0x07D7180` 在临时缓冲拷贝上经 `PatchCharacterSelectSinglePlayerFreeChoice` 解除 1P 主角锁死。

---

### 1.4 仿真玩家复入与战役选角边界

- `[IDB_VERIFIED]` LocalDS `0x25E37F0 → 0x12F3C40 → 0x12F3910` 在索引与标识匹配后执行离开分支并置玩家 `+8 & 2`。同索引、同标识且该位已置时，`0x25E3280 → 0x12F4DA0` 进入已有玩家的恢复分支。Forge `0x2528D80/0x2528820` 也有相应消费者。DS `0x2109850` 和 Forge `0x20EFC90` 有 unit 绑定到玩家的校验。
- `[UNVERIFIED]` 冷启 Forge 的同 XUID 复入是否产生原 PlayerIdentifier 与索引、战役是否完成 AI 接管与原 unit 的回交，仍需实机追踪。选角管理器的 JIP 阶段、玩家出生标记与实体创建分别观测。

## 2. 领域二：合作战役选项（难度、16 骷髅头、计分与插入点）

### 2.1 `CampaignClientState` 与 17 项合法选项 Schema `[IDB_VERIFIED]`
- `CampaignClientState`（`ds+0x21F0E20`，`0xC0 = 192 B`）：`+0x00` `MissionId`、`+0x10` `GameVariantDefinition`（`"campaignnormal"` / `"campaignarcade"` / `"campaign"`）、`+0x40` `SavedGameVariantOptions*`、`+0x48` `CampaignSlotId`（`0xFF` 新开、`5..9` 合作读档）、`+0x58` `ActiveZoneSet`（引擎原生恒发 `""`）、`+0x80` `LevelOffset (cl)`、`+0x88` `SaveGameVersion (19)`、`+0x98` `CoreSaveLocalOverride`。
- **17 个合法键（`1` 难度 + `16` 骷髅头，全集掩码 `0xFFFFu`）**：`DifficultyLevel (0x59461567, 0..3 -> variant+82120)` + `0..14` 常规骷髅头 + **`15=Blue (0xE8C3F103, 位 0x8000 -> variant+154782)`**。
- **Score Attack 是变体名而非选项键**：`"campaignarcade"` 经 `ds+0x135B640` 加载 `__cms__/campaign/campaignarcade.bin`，置位 `variant+154780 & 1` 并挂 24 KB 计分 Lua 脚本同步至客户端 `game_globals+48`。
- [IDB_VERIFIED] Forge 的选关回调 `0x17C1220 → 0x214B690 → 0x2430570` 只写现有 `CampaignClientState` 的 `MissionId` 和存在位（`+0x00/+0x04`），随后将整份状态序列化进 `UpdateCampaignUi`。因此一次有效的手动换关可以随包带出旧 `CampaignSlotId`、`LevelOffset` 和 `SaveGameVersion`。`StartCampaign` 由另一入口 `0x214C6C0` 独立打包。

### 2.2 现役实现规格（已落地 `4a20d3a`）
1. **`native/ds_probe/DsSelectionObserver.*` & `DsStart.cpp`**：支持全 16 骷髅头枚举位（含 `Blue`）与 `optCount <= 17`；`normalizeCampaignState` 释放 `state+64` 走离线 CMS（`FT-DS-04`），彻底废除旧版异步 `0x139CC60` 循环；**`loadVariantHook (0x12DBE20)` 在 `*outType == 1 && outVariant[216368] == 3` 时，对新局同步调用 `0x130A7D0` + `0x135B5F0` 写入 `platformFrozenCampaignVariant`**。选槽续玩直接读取对应检查点中的游戏变体。
2. **`AsarNexus.Contracts` (`CampaignCatalog`) & `AsarNexus.Probe.Core` (`LobbyProjector`)**：`ExpectedOptionCount = 17`、`AllKnownSkullsMask = 0xFFFFu`、接受 `"" / "campaign" / "campaignnormal" / "campaignarcade"`，允许 `ActiveZoneSet == ""`。

---

## 3. 领域三：合作 TMS 纯本地存档、元数据刷新与 DS 断点读档

### 3.1 完整双端存储与刷新真相 `[IDB_VERIFIED]` `[CODE_VERIFIED]`
- **客户端 4 槽 IAT 唯一调用者证明**：`0x32846C8` (`SaveBuffer` @ `0xA6BB36`)、`0x32846D0` (`LoadBuffer` @ `0xA6E21B`)、`0x32846E8` (`DeleteContainerByName` @ `0xA6E7A1`)、`0x32846F0` (`GetTitleStorageSaveGameMetadata` @ `0xA6EE03`) 在整个 `Halo5Forge.exe` 中**各仅 1 处 xref、0% 非战役调用、0% 与单机 WGS 重叠**；历史实机已证实 Xbox Live 拒收 `5.18 MiB` 合作存档（`err=29 ERROR_WRITE_FAULT`），故 `4a20d3a` 彻底移除 `TmsCloudUpload.*`、`CloudSupported`、`ProbeTmsQuotaReadOnly` 与 `op 49 Actions 1/2/5`。
- **DS 存档写与读（`halo5server.exe`）**：
  - `PUT`（`0xE29F60 -> 0xF7EA00`）：输出 `{"cl":<int>,"cm":<int>,"di":<int>,"is":"<uint>","sv":19,"zi":""}`，`DsTmsStorage` 以 `<= 4 MiB` 分块（上限 `16 MiB`）写入 Host `TmsStore`，末块 `200` 触发 `#84 SaveGame`。
  - `GET`（`0x2824300 -> 0xBCB870 -> 0xE2C9D0 -> 0x208D760 (CoreGameSession vt+272 房主 XUID) -> 0x20C9F40 -> 0xF7B500`）：**`answerInboundBodyTask` 除填充 `200 application/binary` 堆克隆流外，必须调用 `ServiceLink + 0x2AF80(holder + 0x40, length)` 置位 `http_msg_base::_m_data_available`**，使 `0xF7C990 -> vt[+0x20] (+0x6AB00 -> +0x7D440 content_ready)` 立即完成并驱动 `0xE2C6E0 -> 0xBC97E0 -> 0xE30210 -> 0x12D2E20 (CompareGameOptionsForSaveLoad) -> 0xE2EB10` 解压 `22.61 MiB` 活世界（置 `0x208E060() == -1`，解除 `0x2153E80` 对 `worldState` 的 `2 -> 4` 阻塞）。**Forge 客户端读档时从不调 `hookLoadBuffer`**，只发送 `StartCampaign` 加入 DS。
- **Forge 槽 5 刷新与 `CampaignResumeButton` 亮起机制**：
  - `wrapper+0xAC900` (`ForceRecheckTMS`) 不刷新缓存；`Profile_Update (0x1C70280)` 把 `profile+10 |= 0x10` 锁死在停服的 Waypoint Inventory 检查之后（`0x1C5C4F0` 脏位写入已删除）；`CampaignSavedGameInfo::ctor (0x17B7C90)` 仅在 `theater_lobby` 挂载时查一次 `0x1C5A9D0(profile, 5)` 且 `0x1C5CB80` 无 UI 事件广播。
  - `0x1C58920(profile, 1)` 同步调用 `hookGetMetadata`（读本地 `.display.txt`，0 ms 网络）后由 ConcRT 线程池运行 `0x1C5CB80`（强制要求 `"cm"`, `"cl"`, `"di"`），约 **0.1–1 ms** 写入 `profile + 96*5 + 976`（`+1456`）。

- [IDB_VERIFIED] Forge 可在主菜单用 `0x1C58920(playerProfile, 1)` 预枚举合作槽 5–9。已挂载的 `theater_lobby` 还需要刷新界面，见下节的主线程重挂载流程。
- [CODE_VERIFIED] 客户端对每个新的传输、PID 和创建时间组合发送带重扫位的 op 49 Action 3。宿主清单缓存在 Actor 上，进入大厅或专服对局后排空。同 SHA 且元数据齐全时复用磁盘正文，对新进程执行 Action 4，并按当时的菜单状态决定是否重挂载。

### 3.2 现役实现规格（已落地 `4a20d3a` + `3a212b0`）
1. **原生客户端（`TmsClientBridge.h/.cpp`, `TmsClientHooks.h/.cpp`, `TmsLocalStore.cpp`, `AbiContracts.h`）**：
   - `op 49` 精简为 `Action 3`（`ConfigureBridge`, `552 B`, 仅 `LocalOnly (2)`）、`Action 4`（`ForceRecheck`, `16 B`, `flags & 1` = 若在 `theater_lobby` 则重挂载）、`Action 6`（`ObserveEvents`, `16 B`），统一返回 `64 B` `TmsClientEventReply`（含 `recheckCalls`/`remountCalls`）。[CODE_VERIFIED] Action 6 先读 `(dirtySlotMask, saveCalls)`，主机提交成功或确认相同 SHA 已提交后，按该次观察序号确认具体槽位。更晚的 Forge 落盘保持脏位。
   - `ForgeSaveGameMetadataAbi`（`128 B`，`TmsClientHooks.h:25-32`）`+0x28 timestampFileTime` 严格填充 Windows **`FILETIME`**（`TmsLocalStore.cpp:258-271` 经 `GetFileAttributesExW` + `UnixSecondsToFileTime` 兜底，`3a212b0`）。
   - 无锁两阶段主线程刷新 `TmsMainThreadRefreshState`：Stage 1 在 `ServiceTmsClientMainThread` 校验前导后调 `0x1C718F0(0) -> !0x1C6C770(ctrl+8) -> 0x1C72E80 -> 0x1C58920(profile, 1)`；Stage 2 在延迟 **`35 ms`**（`kRemountDelayMs = 35ull`）后若仍处 `theater_lobby`，校验 `0x1DDDD50` 后主线程调 **`0x1DDDD50(6)`** 重挂载 `theater_lobby`（**零 WPF 按钮 Hook**）。
2. **原生专服（`DsStart.cpp` & `DsTmsStorage.cpp`）**：`DsStart.cpp` 在 `loadVariantHook (0x12DBE20)` 恢复选定合作槽时读取本局 CMS 中的存档变体，由 `0x12D2E20` 比较；`answerInboundBodyTask` 调用 `ServiceLink + 0x2AF80(holder + 0x40, length)` 置位 `_m_data_available`，根治读档时 `content_ready` 死锁与 `worldState == 2` 超时退服。
3. **托管层（`RoomAuthorityActor.MatchLifecycle.cs`, `RoomAuthorityActor.Tms.cs`, `TmsClientSync.cs`, `TmsStore.cs`, `LobbyProjector.cs/.Handlers.cs`）**：
   - **全合作槽 `5..9` 追踪与退局多槽预拉（`3a212b0`）**：`LobbyProjector` 以 `verifiedResumesBySlot`（`5..9`）取代单槽 5 字段，`RoomAuthorityActor.Tms` 以 `PendingExpectedShaBySlot` 与 `latestCommittedLeaderSlots` 在退局 `clearGame: true` 前等待队长全部变更合作槽拉满并执行 `op 49 Action 4 (remount=false)`；冷房建房/绑定队长时从 `TmsStore.ListManifests(leaderXuid)` 预种全部有效槽 `5..9`；
   - **`LevelOffset (cl)`** 全链路持久化至 `CoopTmsSaveFields` / `CoopTmsResumeIntent` / `BuildResumeAlignedBytes`（修复带 `.bk2` 序章的 `M1/M2/M6/M7` 关卡 `cl == 1` 续玩偏移）。

---

## 4. 领域四：X1 对齐的合作结算页 PGCR（`ExitExperience` 与安全持有窗口）

### 4.1 原生 PGCR 链与 X1 精确行为 `[IDB_VERIFIED]` `[CODE_VERIFIED]`

- [IDB_VERIFIED] X1／Forge 元数据回调分别注册 LeaveExitExperience=0、Repeat=1、Next=2、QuitToMenu=3。X1 `0x25AD5EC` 与 Forge `0x2560120` 的动作 0 置 handler `+89`，动作 4 置 `+88/+90`；远端消息 47 的任务请求域用 Next=1、Repeat=2。Forge `0x1DDEDE5` 写 `postgameUi=4` 后仍须有效事件 ID 才派发窗口，画面待实机核实。[UNVERIFIED] 原版零售版各席位按钮、显示以及实际发送结果。 [原生参考模型 NC-009–012](../evidence/campaign-reference-behavior-model.md)
1. **X1 原版规则（`game_Release.exe` + `halo5server.exe` + `halo5forge.exe` 一致）**：
   - 合作战役 PGCR（`matchstats_campaign_ingame_screen.wpf_screen` `0xF79A5480`、`0x6415D98 == 4` `campaign_carnage`，全部核心标签已含于 Forge + `H5UI`）**仅在开启 Score Attack（`campaignarcade`，`ScoreAttack() 0x131D6D0 == true`）时打开**；普通战役（`campaignnormal`，`ScoreAttack() == false`，`c_game_statborg` `score` 原生恒为 `0`）不弹出 PGCR。
   - DS 的完赛通知可进入 Forge `game_end(5)`（`0x135F7C0`）。计分、当前任务无后续子图且其他原生门槛成立时调用 `Game_RequestExitExperience (0x135EC30)`。`ClientEndGame::Enter (0x2560DC0)` 的计分和 UI 分派经 `0x1DDECA0` 写 `0x6415D98=4`。`0x255FAD0 → 0x1DDE280` 有窗口退出清理路径。 `[IDB_VERIFIED]`
2. **Forge 的 PGCR 与宿主推进策略**。
   - **LAN `activity == 3` 保活（`0x135ECD1` & `0x2560E21`）**：`*(0x641A8E0) == 2`（LAN）原生会把 `activity` 压成 `0 (Custom)` 跳过 `0x6415D98 = 4`；两处钩子仅在合作战役态保留 `activity == 3`（且保留 `session+0xA678+0x198 -> vt+0xA0` 读取 `matchId`）。
   - **点位 `5` 的原生归属与作用**。`0x256A9B2` 位于 `HostEndGame::Update 0x256A7D0`（虚表组 `0x3860730/0x3860750`，名称返回 `0x256A110`）。`0x135F170` 先检查 `game+0x56750/+0x56751/+0x5675B`，就绪时才求值计分谓词。已有 hook 在符合条件的合作计分态改变第二个谓词，使宿主可进入 `0x25683A0` 的任务请求分支。X1 `0x2592800` 同样保留本地就绪和计分等待。 `[IDB_VERIFIED]` `[CODE_VERIFIED]` [完赛专项审计 §1–5](../evidence/campaign-mission-advance.md)
   - **防 `game_globals` 空指针崩溃**：`ExitExperienceDataContextCampaign::Update`（`0x1767650 -> 0x135F930`）解引用 `*(tls + 5536)`（`game_globals`）无空检查；若房主过早发 `clearGame: true` 且客户端立刻上传 `Action 27` 触发地图卸载会直接崩溃。

### 4.2 现役实现规格
1. **`CampaignAutoAdvance.h/.cpp`**。单机 `UseCampaignAutoAdvance` 条件命中时点位 `0..3` 返 `false`。合作点位 `0..4` 通常透传，点位 `4` 在状态读取失败、计分为假、合作活跃或锁存且 `postgameUi==4` 时返 `true` 以进入清理。点位 `5`（`0x256A9B2`）在符合守卫条件的 `campaignarcade` 下返 `false`。`0x135ECD1` 和 `0x2560E21` 在 LAN 合作战役保留 `activity=3`。 `[CODE_VERIFIED]`
2. **`CampaignLocalReportData.h` + `CampaignLocalReport.cpp`**：`IsCoopCompleted` 收紧为 `s.simulation == 2 && s.scoring && s.endRequested && s.endReason == 5`（仅因客户端 `0x1363900` 在 `net_mode == 2` 中止致 `won == 0` 而放宽 `won`，不放宽 `scoring`），本地从复制实体 `c_game_statborg (0x1369210)` 填充 `ServiceRecord (0x6981C80)` 槽 3 并跳过离场空槽（`4P-P1-6`）。
3. **`CampaignCompletionObserver.cpp` + `CoopClientCoordinator.NativeLoop.cs`**：`0x6415D98 != 0` 时挂起 `ManagedCoopReturnTracker` 与菜单重映射。终局 `ClearGame` 需要有效的 `op 12`，并等待 PGCR 关闭、客户端离开 `ClientInGame`。配置的持有时限到达时保留恢复路径。退图完成另由回厅屏障验证。 `[CODE_VERIFIED: CoopClientCoordinator.NativeOps.cs、NativeLoop.cs、Handoff.cs]`
4. **单人 / Score Attack 抑制点位 `0..3`** `[CODE_VERIFIED]`：`0x135F802`（`game_end` 上报调用）、`0x135F886`（`game_end` 跳转后分支）、`0x2560EE2`（`ClientEndGame` Enter → `0x1DDECA0`）、`0x25613EE`（`ClientEndGame` Update 的 PGCR 持有）；各自的 16 字节期望签名在 `native/forge_probe/campaign/CampaignAutoAdvance.cpp`。
5. **完成钩子 `0x22FD65A` 的约束** `[IDB_VERIFIED]`（补丁在 `CampaignLocalReport.cpp`）：该点在原生服务锁（`service+1064`）持有期间、`0x22FD669` 清除 `service+772` 之前执行；钩子内不得调用 `publish()`，否则会重入该锁并调用主线程 getter。`Game_RequestExitExperience`（`0x135EC30`）早于 `game_end`（`0x135F7C0`）写入 `endRequested`/`endReason`，依赖这两个标志的校验不能挪到该调用点。`0x63D5C54` 处的 `unknownLobbyError` 字符串不是 PGCR 窗口。

### 4.3 Forge 客户端生命周期与主线程采样

| `0x6418E98`（Forge 12719） | 客户端状态 |
| :--- | :--- |
| 0 | ClientSetup |
| 1 | ClientPreGame |
| 2 | ClientStarting |
| 3 | ClientInGame |
| 4 | ClientEndGame |
| 5 | ClientLeaving |

- `15 (HostEndGame)` 属于宿主。Forge 的 `*(tls+0x15A0)` 在进程内持续存在。卸图清除 `game[1]` 和 `game[0x56748]`，战役模式 `*(uint32_t*)(game+8)` 为 1，重载 `mainmenu` 后为 4。由游戏主线程发布采样，管道线程消费快照。 `[IDB_VERIFIED: V4 修复规格 §1、§3 Step 1]`
- `ClientEndGame` 处理器 `+88` 锁存后，Forge `0x255F9E0` 和 X1 `0x25AD150` 根据 `+90` 选择 `ClientPreGame(1)` 或 `ClientLeaving(5)`。X1 `0x25AD5EC` 的动作 `4` 可置 `+90/+88`。Forge `0x27D2CE0` 有 LostGSGID 搭接，`ClientLeaving` 的 `0x255C1B0 → 0xAD0630` 路径可卸图；ClearGame 的事故级触发顺序仍待同代次流水。 `[IDB_VERIFIED]` [完赛专项审计 §4、§6](../evidence/campaign-mission-advance.md)
- Forge `0x27E4890` 解码外层 `GameSessionState`，`0x27E4380` 检查 activation nonce 和 stage，`0x27E1F10` 有 stage `7` 的预备路径。`0x27BD980` 解 `MatchSettings.campaignUi.clientData` 并将 `CampaignClientState` 交给 `0x27BC660`。 `[IDB_VERIFIED]` 外层文档中 `SessionDetails` 的 Field `11` 是否被 Forge 业务直接读取仍待确认。 `[UNVERIFIED]` [完赛专项审计 §3](../evidence/campaign-mission-advance.md)

---

## 5. 领域五：真实通关判定、防退局误切关与连续多局

### 5.1 退局误推进根因与唯一通关真值（`[IDB_VERIFIED]` + `[CODE_VERIFIED]`）
- **历史退局误切关根因**：
  1. 1P 合作局中通过暂停菜单退出触发 `Action 28 LeaveGameRequest`，旧版 `LobbyProjector.HandleLeaveGameRequest` 未设置 `CancelMatchRequested`；
  2. 客户端 UDP 断连使 `PeerCount == 0` 后，**`DS HostInGame::Update (0x2526460)` 调 `GameEnd(reason = 0)` 并把同一 `GSG/GameId` 从 `(Lifecycle=14, WorldState=4)` 推进到 `(15, 1)`**（随后 `MoveToTeardown 0x2523640` 走 `15 -> 12/17`），期间 `won == 0, endRequested == 0, endReason == 0`；
  3. 旧版 `MatchRunner` 仅凭 `(14,4)->(15,1)` 便误判 `completed: true`，触发 `AdvanceSelectionAfterMatchCompleted` 把房主选关推进到下一关。
- **DS 唯一通关真值证明（`halo5server.exe` 全 `.text` 穷举 `+0x56758` 仅 4 条指令）**：
  - `0x12CFBF0` (`game_dispose`) 与 `0x12D0D20` (`game_initialize_for_new_map`) 写 `0`；
  - `0x12D1D40` (`game_won_get`) 读 `*(uint8_t*)(TlsGetValue(*(0x6618120)) + 0x56758)`；
  - **`0x12D4490`（HaloScript `game_won`，对齐 `X1 0x2159FF8` / `Forge 0x1363FE0`）是全引擎唯一写 `1` 的函数**（仅在战役终图通关时广播 `0x31`、置 `game+0x56758 = 1` 并调 `game_end(5)`）。一切退局（`reason=0`）、中止（`reason=2`）、重开（`reason=1`）或团灭读档（`0xE2EAE0`）的 `+0x56758` 均恒为 `0`。

### 5.2 现役实现规格

- [IDB_VERIFIED] 原生 Forge 的地图预载入口为 `0xACCD20 → 0xACFB00 / 0x5E4CF0`，正式跳图用 `0xACFC70 → 0xAD0240`。两条路径共用地图求值器，优先下一个子图，再查下一任务的首图。 [原生参考模型 NC-019](../evidence/campaign-reference-behavior-model.md)
1. **LocalDS 主线程通关锁存（`native/ds_probe/DsReport.cpp` + `AbiContracts.h` + `DsReportWire.cs`）**：
   - 安装期通过 `bytesMatch` 校验 `0x12D1D40`（`game_won_get` 23 B 指令）；在既有主循环钩子 `mainLoopHook (0x0BCA7C0)` 中，按 `hostObject` 追踪并锁存 `lifecycle == 14 && worldState == 4 && mode == 1 && *(uint8_t*)(TlsGetValue(*(0x6618120)) + 0x56758) == 1`；
   - 在 `DSR1`（`508 B` 布局零改动）`flags` 中输出位 **`0x0800` (`kDsReportFlagCampaignWon`)**，并在状态变化时立即上推。
2. **宿主严格门控与移除自动切关（`MatchRunner.SessionLoop.cs`, `LobbyProjector.cs/.Handlers.cs`, `RoomAuthorityActor.MatchLifecycle.cs`）**：
   - `MatchRunner` 对已观察到 `(14,4)` 的同一 `GSG/GameId` 锁存 `CampaignWon`，首见生命周期 `15/17/12` 即进入 `Draining`，据锁存位区分 `MATCH_COMPLETED` 与 `MATCH_ENDED_UNCOMPLETED`；
   - `LobbyProjector.HandleLeaveGameRequest`（`Action 28`）与 `HandleLeaveGameWithFireteam` 在 `PreparingMatch | HandingOff | InGame` 期间，若发起者为房主或房间仅剩 1 名占座玩家（`OccupiedCount <= 1`），立即返回 `CancelMatchRequested: true`（`PLAYER_LEFT_MATCH`）即时停服，不再等待 0 玩家超时；
   - **彻底删除 `AdvanceSelectionAfterMatchCompleted`**：无论退局还是通关，Host 均保留房主原生选关与已验证存档状态，由房主在 `theater_lobby` 自行决定下一关或续玩；跨 `cin_*` 过场槽映射仍保留于 `CampaignCatalog`（`cin_030/060/110/120` 对应 `.bk2` 视频，非 DS 可玩地图）。
3. [CODE_VERIFIED] 开局由队长的合法 `StartCampaign` 驱动。Host 在 `OpenLobby` 核验 DS 资源、进程、TCP、本地资源及远端 UDP 后，冻结队长和已入队的在线成员。退出进程的席位归 `Staged`，迟到的停服或旧 PID 解绑保持新状态。冻结后仍按名单限制局中重连。
4. [CODE_VERIFIED] Forge 存活时，客户端继续按 PGCR 状态延迟大厅 Ready 投影。同一进程收到下一局交接时，先等上一局 Action 3 生效、Action 34 撤销与 Relay 释放，再武装新局并向 Host 确认。赛末离线的存活进程重连时补收一次 `ClearGame`。

---

### 5.3 冷同步重载主菜单的着色器依赖、原生加载代次与 Stage 8 直调契约

- 2026-11-24 的 V4 记录中，LocalDS 完成终局心跳后正常退出。9.2 秒后 Forge 已进入 `mainmenu`，Early-Z 材质槽 101 的 PSO 创建收到空字节码并返回 `0x80070057`，随后绑定空 PSO，在 `D3D12Core+0x23BF54` 触发访问违例。 `[LIVE_VERIFIED: V4 修复规格 §1 的崩溃记录]`
- 当预载下一关的 Loom 被取消，`0x2A0BAD0` 在 Stage 7/8 前经 `0x29EFDC0 -> 0x29EFC40` 提前提升 4 个 `mtsb` 替换行并清零 `row+8`。`0x15C7250 -> 0x1105640` 因此跳过 264 个跨图常驻 `mats`，基于场景材质的依赖收集也漏掉无场景引用的库。 `[IDB_VERIFIED: V4 修复规格 §1、§3 Step 1]`
- Forge 脚本 `LoomNextCampaignMission`（`0xACCD20`）经 `0xACFB00 → 0x5E4CF0` 查下一任务并发后台预载（注：旧版文档误记的 `0x6E4CF0` 为无关的 CommonEventLoggingLibrary 事件日志函数，非地图加载链路）。主菜单 module stack 入口 `0x2559250` 和通用地图同步 `0xA777B0` 均可调用 `0x2A0BAD0`，后者可在目标复核失配时进入取消循环。 `[IDB_VERIFIED]` 11 月 24 日事故的取消发起者缺同代次流水。 `[UNVERIFIED]` [完赛专项审计 §6](../evidence/campaign-mission-advance.md)
- 在提前提升前保留替换行身份，Stage 7 补齐流式依赖和常驻材质。复制材质队列时持 `0x61B0340`，释放后调用使用引擎分配器的 `0x15C7A60` 入队。保留 Loom 取消的 `reload(0)` 引用释放语义。`0x15C7630` 依赖旧库槽位，禁止在提升后用于常驻材质。 `[IDB_VERIFIED: V4 修复规格 §0、§3 Step 2]`
- **`B-EPOCH` 原生回调表调用者与加载代次边界 `[IDB_VERIFIED]`**：
  - 原生取消计数器为 `dword_6CB5830`。回调表三个槽位的全部调用者经全库交叉引用核实如下：`prepare`（`0x6CB5848 -> 0x15C8270`）仅 **1** 处调用（Stage 7 `0x2A04DD0 @ 0x2A04E71`，且仅当 `dword_6CB5830 == 0`）；`reload`（`0x6CB5850 -> 0x15C7C10(bool cancelled)`）仅 **1** 处调用（Stage 8 `0x2A06220 @ 0x2A064E2`，传参 `cancelled = (dword_6CB5830 != 0)`）；`release`（`0x6CB5858 -> 0x15C7760(bool unloadOld)`）仅 **2** 处调用：① 取消工作函数 `0x2A05A80 @ 0x2A05D16`（返回址 `0x2A05D19`，当 `--dword_6CB5830 == 0` 时传 `unloadOld = 1` 清理 `0x61B0380` 退休队列），② 正式切图提交 `0x2A0BAD0 @ 0x2A0C271`（主线程于 `stage = 0` 与 `0x29EF490()` 之后传 `unloadOld = 0`）。
  - **逐行入口 `[IDB_VERIFIED]`**。`0x29EFC40` 经 `0x110A200` 把替换行复制到基表并释放替换行。直接调用点为 `0x29EFC2C`（显式单行处理）和 `0x29EFE87/0x29EFEAC`（`0x29EFDC0` 卸载及冷预提升循环）。后者以基行 `flags < 0` 和有效替换条件识别冷预提升，以地址区分普通单行处理。`0xA777B0` 在 `0xA778D4` 调用地图提交，`0xA77B02` 的单行处理在它返回之后。`0x29EF9E0` 另有内联卸载路径并调用 `0x110A200`。观察到零次 `0x29EFC40` 单行调用只能说明该钩子未见正式替换。完整运行时的 bank/key 顺序及进展仍待 C-1 实测。
  - **Stage 8 后取消的清理契约 `[IDB_VERIFIED]`**。Forge 样本 SHA-256 `d4cbaf4d675e3cf61a215944c8e75f60afb1313fa71632c2c607c2aa33f1ee61`。取消工作 `0x2A05A80` 在最后一个取消者处等待 `Loom cancellation`，临时置当前线程 `TLS[0x13A6]=1`，以 `cl=1` 从 `0x2A05D16` 调用 release 槽，随后恢复 TLS、执行 `0x29EFDC0` 并排下一轮。`0x15C7760(1)` 遍历并退休 `0x61B0380`，不访问依赖树 `0x61B0330`。该树的全样本静态交叉引用落在初始化、prepare、reload 和析构，析构会释放树哨兵。取消卸载流程并未替代这棵树的逐轮清理。
  - **`reload(1)` 的实际副作用 `[IDB_VERIFIED]`**。`0x15C7C4C` 在分支前获取材质列表锁 `0x61B0340`，`0x15C7C56` 跳过 `0x15C7250`、`0x15C7810` 和向 `0x61B0380` 移动向量的路径。共用尾段 `0x15C7DC5` 将活跃材质列表逻辑末端 `0x61B0320` 重置为起点 `0x61B0318`，`0x15C7DE0..0x15C7E25` 释放 `0x61B0330` 的节点并清空树，再于 `0x15C7E31` 释放列表锁。该分支不重绑活跃 `mats` 或改写其着色器字节。若 Stage 8 的 `reload(0)` 被延迟到提交，且取消前尚未兑现，则需在原生取消工作持 `0x6CB5860`、已等待取消完成并设好 `TLS[0x13A6]` 时，只执行一次这个自持列表锁的 `reload(1)`。该区间只适用于取消清理，不执行 `reload(0)` 或额外等待 Frame 3。不得调用只用于模块析构的树清理函数或手工编辑列表。
  - **正式发布表 `[IDB_VERIFIED]`**。`0x2A0BAD0` 先等 `Final Map Load Commit`，然后 `0x2A0C1F4 -> 0x29EF490` 清零并重填加速根表 `0x6C0B550`，最后发布 `0x6C0B500`。`0x29EF490` 本身没有逐行调用 `0x29EFC40`。`0x2A0C271` 上的 `release(0)` 在加速表发布之后。
  - **提交尾段 `[IDB_VERIFIED]`**。Forge 12719 模块基址 `0x7FF763100000` 的副本证实：`0x2A0C0C3` 调用加载器虚表 `+0x60`，`0x2A0C0CC..0x2A0C105` 轮询其完成任务。随后 `0x2A0C1DC` 的 `E8 CF 3F 01 00` 调用 `0x2A201B0` 清理并交换两个资源树，`0x2A0C1E1` 的 `E8 EA 44 01 00` 调用 `0x2A206D0`；后者获取 `0x6CB5D98`、通过 `0x2A1FA20` 交换资源树，并由 `0x2A20610` 清标记。该函数无直接调用 `0x29F4ED0` 或 `0x29EF9E0`；`0x29EF9E0` 调用 `0x110A200` 的实证位点是 `0x29EFAA5`。正式 release 的调用指令是 `0x2A0C271`，返回地址是 `0x2A0C273`。
  - **资源卸载 `[IDB_VERIFIED]`**。`reload(0)` 在 `0x15C7D55` 调用 `0x2A22080`，后者经 `0x2A22250` 获取 `0x6CB5D98`，按当前线程 `TLS[0x13A6]` 在 `0x6CB5E08`（普通）或 `0x6CB5E18`（staged）查找，再经 `0x2A22300 -> 0x2A221F0 -> 0x2A09DE0` 递交卸载工作。已核实提交尾段的资源树调用顺序。加载器完成任务返回时各替换行是否仍有 `row+8`、新卸载项实际在哪次工作循环被处理，仍需核对 `[UNVERIFIED]`。
  - **必须保留的行为保证**：同一原生加载涉及多个 bank 时，不得因软件代次划分遗漏依赖或误清其它仍有效的对象；`prepare` 须补齐所属冷预提升的依赖与常驻材质，`reload(arg)` 须与实际完成/取消对应，`release(arg)` 仅能退休其负责的对象，不能无条件清空新一轮已预提升的库。封印方式、计数字段与 `preparedKeys` 是实现选择；其与原生顺序的对应关系须经上述取证门核定。
- **`B-EXEC` Stage 8 同步执行 `reload` 与无锁依赖证明 `[IDB_VERIFIED]`**：
  - Stage 7（`0x2A04DD0`）在进入 Stage 8 之前通过 `0x2A07DE0("Shader Banks")` 等待 `0x61B0330` 集合中**所有**已登记着色器库（含 `prepareDependencies` 补入项）全部进入 `state == 2`（LOADED）；Stage 8（`0x2A06220`）在调用 `reload(v2)` 之前已释放 `0x2A09B70` 并已将当前线程 `TLS[0x13A6]` 置为 `1`，且不持有任何引擎锁。
  - 核查 `reload(0) (0x15C7C10 -> 0x15C7250 -> 0x15C7810 -> 0x29F6F20 -> 0x2A09670)`：当目标库 `*(row + 4) == 2` 时，`0x2A09670` 直接无锁返回 `*(_OWORD*)(row + 32)`；即便回退至 `state == 1`，`0x2A0E040` 亦仅等待工作队列 4，不依赖 Frame 3。同时主线程在 `0xA777B0 -> 0x2A0BAD0 -> 0x2A0DEC0` 等待 Stage 8 期间不持有 Frame 3（仅 `0x5E5E30` 在 `dword_50B04D0 == 1` 时瞬时借还）。
  - 上述已核路径支持 `reloadCallback` 在释放自建 `SRWLOCK` 后获取 `acquireFrame(3)` 并同步执行 `reload(argument)`；`0x2A06220 @ 0x2A06501` 在 `reload` 返回后执行 `"Shader unload"`，不得恢复延期队列或借 `0x2A05D19 unowned` 执行 `reload`。这是执行依赖的证据，不能外推为整个资源发布窗口和所有运行交错已安全。原生 `0x15C7760 (release)` 清理由 `reload(0) (0x15C7C10 @ 0x15C7CE1)` 移入的退休材质向量 `0x61B0380`；原 Repairs-01 的 `retiredOwnerGeneration_` 和现役 R1-BR 的退休向量区间是不同软件实现，均须满足“迟到清理不影响新加载”的行为保证，不能仅凭区间相等宣称对象复用或迟到 `release(1)` 已被全面排除。
  - `mats` 对象寿命：`prepareCallback` 在 Stage 7 运行于 Stage 8 与卸载之前，常驻 `mats` 在整个 Stage 7 期间滞留标签池且 `0x15C7A60` 内部自持 `0x61B0340` 完成入队。
- **`B-TLS` Forge PE 静态 TLS 契约 `[IDB_VERIFIED]`**：
  - `halo5forge.exe` 磁盘 PE TLS 目录（`RVA 0x3CF8308`，大小 `0x28`）确认 `AddressOfIndexRva = 0x5F1D56C`（即 `TlsIndex`），静态 TLS 模板尺寸 `RawSize = 0x4D50`（19,792 B），`ZeroFill = 0`。原生 `0x6DE780`、`0x6DE730`、`0x2A02B50`、`0x2A09670` 均直接按 `*(gs:[0x58] + (uint32_t)TlsIndex)` 寻址，无 `128` 或 `1088` 硬编码上限；`0x13A6`（`5030`）、`0x15A0`（`5536`）与 Frame 槽偏移 `0x130 + 8*3` 均位于 `[0, 0x4D50)` 模板区间内。Stage 8 直调 `reload` 后 `RenderLifecycle` 不再需要自行改写 `TLS[0x13A6]`（原生 Stage 8 已设 `1`）。
- **渲染门禁现状与已证伪方案** `[CODE_VERIFIED]` `[LOG_VERIFIED]`：现役为 `BankPostDispatch` + `DecideFramePermit`（`RenderGate.h` / `RenderLifecycle.cpp`）：不按调用者过滤的 `swapIn` 首拍即调 `runDeferred()`，`releaseCallback` 位于 `0x2A201B0 / 0x29EF490` 之后兜底。曾尝试的 `MinimalRenderGate` 加 `0x2A0C1DC` 钩子会扫描到将被 `0x2A201B0` 丢弃的未提升 `alternate`，使 `publicationPending=1` 永久锁死，进关加载页黑屏转圈（两次实机复现），已回退；Stage 8 包装器传递调用的材质诊断仍含同步 `WriteFile/FlushFileBuffers`。历史转储中的两个异常点：
  - **2026-11-28 异常 RVA `0x15DE0C8`（PID `5392`，`exception-5392.dmp`）**：位于 `sub_7FF7646DE090`（RVA `0x15DE090`，D3D12 描述符块归还助手）对空指针 `a2[1] == 0` 写入 `+0x1C`，`RDI = halo5forge.exe + 0x6141F80`（CBV/SRV/UAV 描述符池互斥体，仅由视图析构 `0x157A640` 传入）。`render-5392.jsonl` 证实 `render.bank-lifecycle` 已于崩前 13.3s 归零（0 `pipeline-rejected`），进程经历 3 次 UWP `application.suspending` 与 `tid=50316` 交换链创建 `0x155C7BD` DXGI `0x80070005 (E_ACCESSDENIED)` 后崩溃（单线程 dump 缺栈，上游调用者 `[UNVERIFIED]`），**直接异常位置已定位；上游缺栈，不能仅凭 lifecycle 归零及无空 PSO 绝对排除更早的资源/生命周期错误，因果关系保持 `[UNVERIFIED]`**。
  - **2026-11-28 异常 RVA `0xA44653`（PID `44208`，`exception-44208.dmp`，`w3_citadel`）**：位于 `sub_7FF763B44520`（RVA `0xA44520`，Wwise `AK::SoundEngine` 语音实例 `std::list` 遍历，调用链 `0xA44653 <- 0xAAB4CB ("voice_variation") <- ... <- 0xAE2D66`）解引用损坏非规范节点指针 `RCX = 0x1DD0D82EC8000`；`render.bank-lifecycle` 已于崩前 ~14.3 分钟结束（0 `pipeline-rejected`，后续稳定渲染 127,501 帧），**直接异常属于音频列表消费；稳定渲染时长与无空 PSO 是反面线索，不能单凭它们绝对排除更早内存损坏来源，上游因果保持 `[UNVERIFIED]`**。

**纹理流送、退休与《未证实》设备移除**

- `[IDB_VERIFIED]` `[CODE_VERIFIED]` Forge 在 `0x6D9592` 原生调用 `0x1560B70 (wait = 1)`。非等待补丁改用 `0x1560B40 (wait = 0)`。两者经 `0x1560000` 提交纹理拷贝、屏障和 Fence Signal，再由 `0x6D94F0` 排队替换句柄。等待版在返回前执行 CPU Fence 等待。帧侧 `0x6D9DB0` 调 `0x6D9E60` 出队，在 `0x6D9E0A` 调 `0x6D97C0` 登记旧句柄，随后 `0x6D9E13` 把新句柄写到 `streamInstance + 0x1C`。
- `[IDB_VERIFIED]` `[CODE_VERIFIED]` `0x6DA190` 通过 `0x6141C48` 的 COM 队列 Signal 纹理退休 Fence `0x58FBB18`，`0x6DA200` 按该 Fence 完成值在 `0x6DA265` 调 `0x1561060`。句柄释放按低 16 位查 `*(0x6141BB8) + 0x58` 指向的 24 字节行。引用归零时，行 `+0x10` 的视图经 `0x15610B9 -> 0x157A640` 释放，视图 `+0x30` / `+0x38` 所引用的对象可继续走 `0x157A700`。`0x157A700` 经 `+0x48` 取 context，归零时走虚析构 `0x157A8D0 -> 0x157A5D0`。`0x157A840` 是另一条经子对象 `+0x8` 的释放入口。探针 `GpuDeferredRelease` 的四帧与 `0x6141C40 + 0x148` Fence 保活覆盖 `context + 0x18` 的底层 `ID3D12Resource*`，CPU context 与描述符记录各有生命周期。
- `[IDB_VERIFIED]` 追加器 `0x15775B0` / `0x1577700` 通过描述符的 `+0x10` 取 wrapper，将 `wrapper + 0x48` 的 context 指针追加到向量；前者还可读取 `descriptor + 0x18` 的第二个 wrapper。`0x1582830` 在 `0x158287F` Close，在 `0x15828DE` 把 `commandContext + 0x40` 的向量交给 `0x15C4380`，再在 `0x15828F3` 提交。`0x15C4433` 是向量消费处对 context `+0xBC` 的读取。`0x15D9B33` 执行 COM 列表，`0x15D9B4B` Signal 提交 Fence。`0x15836D3` / `0x15836F4` 是同一 command context 的两条 COM 列表 Reset。提交需要按 COM 列表、成功 Reset 代次和实际 Signal 配对。
- `[IDB_VERIFIED]` `[LOG_VERIFIED]` 2026-11-30《未证实》2560×1440 的 `dist-client` 样本中，内核先记录 GPU MMU Fault 和 `0x141` 超时。非等待纹理上传随后在 `0x15EBF48` 的 `Map` 报 `0x887A0005`。约 45 ms 后，`0xAB11AB` 在 Structure BSP Query Data Buffer 三槽结构的第二槽读取空映射基址（`RAX = 0`，访问 `0x208`），属于设备移除后的次生访问违例。首个异常 GPU 提交的资源来源仍为 `[UNVERIFIED]`。
- `[LOG_VERIFIED]` 同一 PID 52060 的 DRED attempt 1 提供 85 个未完成 breadcrumb，分布在一个队列和 25 个 COM 列表指针上，其中 22 个指针重复。`pageFaultVA = 0`，现存和近期释放的 allocation 节点均为 0。DRED 与首次 `Map` 异常的日志行顺序逆于 QPC 顺序。复盘按 QPC 排序，并把 breadcrumb 中的列表地址与成功 Reset 的代次关联。
- `[IDB_VERIFIED]` `[CODE_VERIFIED]` `c33c8ec` 的冷提升快照来自 `0x29EFC40`，正常替换与取消整理均可到达该入口。Stage 7 在 `0x61B0340` 内复核 `mtsb` 主表行的当前句柄、`BankDependencyKey`、卸载掩码 `0xc010` 和有根时的根指针、虚表、根句柄。冷提升要求当前 `alternate == 0`，其余常规替换由 `0x15C7250` 消费。补入常驻 `mats` 时还需核对主表句柄、根指针、卸载掩码、根虚表和 `mats + 104` 的当前银行关联。通过复核后，释放锁再调用自持该锁的 `0x15C7A60`。
- `[IDB_VERIFIED]` `[LOG_VERIFIED]` `[DUMP_VERIFIED]` **2K（`2560×1440`）《未证实》中段检查点流送池触顶与 `Evict × 0x1577E00` GPU MMU 页错误机理**：
  1. 原生 `0x155E9F0 -> 0x2A16A40(0x6CB5940, v7)` 按 `min(TotalPhysRAM + DedicatedVRAM - 5.5 GiB - RT_Estimate, 5.0 GiB)` 计算纹理流送预算，在 1080p 与 2K 下均硬封顶于 **`5.0 GiB`（`0x140000000`）**；切换至 `2560×1440` 后像素量 `+77.8%`、`0x155B1F0` RT 估算暴涨 `+152.05 MiB`（`283.99 -> 436.04 MiB`）且跨过 `0x155D590` 的 `width > 1920`（`0x155D6B2`）高分分支并拉取 4 倍体积 Mip-0 页；崩前约 4.2 秒（`sequence 4401`），关卡脚本通过 `0x5A3C720` 新增 5 个非材质钉住对象（`pins=5, notMaterial=3000`），原生 `0x949C29 -> 0xA48EF0 -> 0x9463D0` 把全部关联位图推入全 Mip 请求表 `0x2A19930`。
  2. 显存越过 DXGI `Budget` / `1.0526 * Budget`（`0x15D9CD0`）时，`0x15C47C0` 未等 GPU 围栏完成即调用 `ID3D12Device::Evict`（`0x15C4A86`，`*(wrapper + 190) = 2`）；同时 `0x1577E00`（`0x1577F08..0x1577F1E` 及 `0x1577FB0`/`0x1577B20`/`0x15781A0`）在首次绑定 SRV 后把持久 `ShaderPipelineContext` 槽 `*(v22 + 8)` 清零，导致描述符环回绕（`0x1582830 -> 0x15E55D0`）后新命令列表经 `0x1578C30` 重绑时跳过 `cmdlist + 64` 登记而漏调 `0x15C4380 (MakeResident)`，引发 `27× nvlddmkm Event 13` 与 `0x887A0006`（`pageFaultVA=0`）。
- `[CODE_VERIFIED]` `[LOG_VERIFIED]` **生产态渲染与流送减量边界（`FT-RD-03`）**：`UR-1` 实机 `PID 12704` 已证实禁用 `AsyncTextureUpload`（`wait=1`）不能阻止上述 2K 页错误，仅降低流送流畅度；此外 Revived `AsarInitializeGame` 在设备创建前无条件调用 `EnableDeviceRemovedExtendedData()` 置三项 `D3D12_DRED_ENABLEMENT_FORCED_ON`，偏离 V1 生产态零 `DRED` 运行时插桩链路。生产构建须恢复 `AsyncTextureUpload` 默认启用、默认关闭 `DRED` 强制插桩（仅设 `ASARNEXUS_ENABLE_DRED=1` 时开启）并恢复 `CreateCommittedResource` 失败观测绑定，严禁在 `0x1577E00`/`0x15C47C0`/`0x155E9F0` 叠加未经实机隔离验证的渲染干预。
- `[IDB_VERIFIED]` `[LIVE_VERIFIED]` `[CODE_VERIFIED]` **Forge 过场与全局纹理流送路径断链机理（2026-12-02 `PID 2096` 实机取证）**（[流送异常交接](../evidence/cutscene-material-blur-live-snapshot.md)）：
  1. `UR-2`（`9772e52`）实机 `PID 2096` 在《未证实》（`w1_unconfirmed_reports`）已通过原 2K 崩溃检查点（73,081+ 帧零 `overflow`/`unsafe`、`used = 1.38 GiB / 5.00 GiB`，但全局 `Streamer+264` `2,547` 个位图中仍有 `1,608` 个停留在 `loaded <= 0 && max > 1`，`prio 1 = 0`、`prio 3 = 52 MiB`）。
  2. 过场期间 `ComposerShow::Enter`（`0x81C090 -> 0x805700 -> 0x805770 -> 0xA48970`）向 **`0x5A3C720`** 写入的是 `{uint32 tagHandle, int32 variant, uint32 pinCount}`（实机为 11 个 `'bipd'` / `'scen'` 对象定义标签，而非《同盟》等脚本直钉 `'mat '` 的场景）；但 [`MaterialPinStreaming.cpp`](../../../native/forge_probe/graphics/MaterialPinStreaming.cpp) 仅接纳 `'mat '`（`added = 0, notMaterial = 100%`），而原生 `0x949350` 在 `0x949C29 -> 0xA48EF0 @ 0xA48F1E` 错读另一棵只收运行时 `object_data` 句柄的空树 **`0x5A3C730`**，且回调 `0x948400` 仅认 `TLS+19304` 实例句柄。
  3. 同时常规距离流送（`0x9493FD -> 0x2A1A170`）在 **`0x949477`**（`GetIsHidden`）跳过未入镜 `*(obj+24) & 1 != 0` 的过场角色（实机 88 个位图 0 个流送），并在 **`0x2A1A663..0x2A1A6B7`** 对小包围球近景模型算得 `v56 = 211.6 < 256.0`（对照 `0x35CDA40` 给 `desiredMip = 0`）；待对照 `x1.i64` 与 `forge.i64` 差分查明后精准恢复 Forge 原生正常纹理流送路径。
- **R1-BR 渲染门禁回归的四个根因** `[LOG_VERIFIED]`：① Stage 8 的 `reload(0)` 提前 3.3–5.6 s 置 `pending=1`，帧率被钉在约 16–17 FPS；② 7.7 MiB `VirtualAlloc` 加 87,040 行池扫描期间持有 Frame 3，造成 297–1,422 ms 卡顿；③ 重载后的正常 `swapIn` 被误判为冷预提升，Gen1 键漏进 Gen2；④ `swapIn` 与常驻材质收集每资产 6 次以上 `ReadProcessMemory`，持有 `0x61B0340` 时累计可达 5 万次以上。
- **Wwise `voice_variation` 崩溃完整栈** `[CODE_VERIFIED]`（PID 44208）：`0xA44653 ← 0xAAB4CB ← 0xA8E19F ← 0xA8C5FA ← 0xA908BA ← 0xAA5829 ← 0xAA338E ← 0x759AFA ← 0xAA342F ← 0xAA366B ← 0x66404D ← 0xAE2D66`。

### 5.4 Solo Normal 完赛任务调度队列耗尽根因

- **完整崩溃调用链与精确失败谓词 `[IDB_VERIFIED]` `[DUMP_VERIFIED]` `[LOG_VERIFIED]`**：
  - 实机样本 PID `42632`（`exit-42632-1.dmp` + `render-42632.jsonl` 第 13,388 行，基址 `0x7ff743130000` 换算模块 RVA）：`0x2561466 (ClientEndGameHandler::Update 0x2561330)` → `0x255EE93 (0x255EDC0)` → `0x255DF5A (0x255DC60)` → `0x255E15F (0x255DFD0)` → `0x6643BA (0x664230 _ScheduleContinuation)` → `0x6644EC (0x6644A0)` → `0x64ABC5 (0x64AB80 pplx::scheduler_interface::schedule)` → `0x648402 (0x648360)` → `0xAE2F10 -> 0xAE1F60 -> 0xAE2120`（无锁空闲表弹出返回 `0`，`freeListHead == -1`）→ `0xAE5487 (0xAE5460`，全镜像唯一引用 `"Failed to schedule task"` `@ 0x344A128`）→ `0x64F190 -> 0x656BE4 (0x656BC0 RaiseException(0xC033343D, 0xC0000025, 1, &"Failed to schedule task"))`。
  - `0x64AB80` 经 `off_7FF7677C68F0` + `0x647A10` 固定投递至 **Queue 23（`L"Default"`，于 `0x645710 @ 0x646130..0x646157` 初始化为固定容量 `256` 槽）**。
- **精确根因（无 `actionInFlight` 重入守卫 + Loom 解压阻塞 Queue 23 工人） `[IDB_VERIFIED]` `[DUMP_VERIFIED]`**：
  - Solo Normal 完赛后进入 `ClientEndGameHandler::Update (0x2561330)`（`activity == 3`，`IsCampaignScoreAttack == false`，`LobbyManager::lifecycle (0x21E22D0) == 1` [OfflineLobby / `OfflineGameSession`]）：
    1. **第 1 帧**：`0x2561443` 调 `CampaignEndGameAction(handler, &task, action=2)`（`0x255FAD0`）。此时 `*(handler+91) (actionInFlight) == 0`、`*(handler+92) (actionSucceeded) == 0`，函数置 `*(handler+91) = 1`，调 `OfflineGameSession::IncrementCampaignMission (0x25D9600, vt+0xF8)` 将真实任务 `0x25D8760` 排入 Queue 23 并串联 `0x255EFC0 (0x2560B00)`（成功置 `+92=1,+91=0`；失败递增重试 `+96`，超 5 次置 `+90=1,+92=1` 并清 `+91=0`）；随后 `0x2561461` 调 `0x255EDC0` 挂接 `.then(0x2560AC0)`（返回 `true` 时置 `*(handler+88)=1`）。
    2. **第 2..257 帧**：`exit-42632-1.dmp` 证实其余 7 条引擎工人线程空闲在 `WaitForMultipleObjects (0xAE49F2)`，而承担资源加载与 Queue 23 的工作线程 `TID=37440` 正在后台解压 `cin_060-rtx-*.module` Loom 块（`0xA5AF60 -> 0xABCE80 -> InflateAccel`，持续超过 2.1 秒）。但 **`0x2561428..0x2561466` 未检查 `*(handler+91)`**，在 ~120 FPS 下每帧重入调用 `0x255FAD0`；`0x255FB41` 见 `*(handler+91) == 1` 立刻返回**已完成（`state == 3`）的 `pplx::task<bool>(false)`**，`0x2561461` 再对其挂接 `.then(0x2560AC0)` → `0x664230` 见前驱已完成遂**同步向 Queue 23 压入一条无用空续体**。约 2.1 秒（~256 帧）后 Queue 23 `256/256` 耗尽，触发 `RaiseException(0xC033343D)`。
  - **合作与 Action 29/37 对照 `[IDB_VERIFIED]`**：合作模式 `CoreGameSession::vt+0xF8`（`0x25ED9D0`）恒返 `task_from_result(false)` 且 `LobbyManager::lifecycle == 0`，走 `else` 分支不进入 `0x2561428`；Action 29 / Action 37 不在此调度失败路径内。
  - **最小精准修复边界**：`ClientEndGameHandler` 为静态嵌入式单例（`0x6418E90 + 0x1BF0 = RVA 0x641AA80`，虚表 `0x3860580`），`Enter (0x2560DC0)` 每次进关清零 `+88/+90/+91/+92/+96/+100`；普通分支 `0x2560B00` 可重试失败（`+96 <= 5`）清 `+91=0` 留 `+92=0`，成功或超 5 次置 `+92=1/+91=0`；终章 `v10 == -1` 路径经 `0x255F0C0 -> 0x25611B0 -> 0x25604E0 -> 0x2560AA0` 恒置 `+92=1/+91=0/+90=1`。在 `0x2561443`/`0x2561461` 仅使用纯原生状态 `handler != 0 && action == 2 && !endComplete(+88) && !actionInFlight(+91) && !actionSucceeded(+92)` 放行派发（不维护第二套 `lastSoloDispatchHandler` 状态；压制时写 `{0, 0}` 至 `taskOut` 经 `0x2561466..0x25614d9` 与 `UnwindState[1]` `0x31B0C2C` 实证 100% ABI/EH 安全）；严禁吞 `0x6643BA`、严禁伪写 `handler+88 = 1`、严禁改变重试次数/错误语义/Score Attack/Coop 分支。

### 5.5 原生 PGCR 证据门与合作第二关 Pregame 证据门

- **`C-ID` / `C-REQUEST` 顺序与唯一调用者 `[IDB_VERIFIED]`**：
  - `game_end (0x135F7C0)` 仅在 `*(game + 0x56750) (endRequested) == 0` 时进入；**先于**写入 `endRequested=1 / endProcessed=0 / endReason=a1 / +0x5675A=0 / +0x5675B=0` 调用 `0x135EC30`（全镜像唯一代码调用者为 `0x135F82F`）。
  - 战役模式下 `0x135F7C0` 仅当 `0x131D6D0() != 0`（核验变体 `*(v0+216368) == 3 && 0x13F82C0(v0) != 0 && (*(tls[5440]+426) & 0xC) == 0`，即计分模式启用且无禁标）且无下一关（`0xAD78E0(...) == -1`）且 `0xACFF90() == 0` 时才触发 `0x135EC30`；常规未开计分战役不调用 `0x135EC30`。
  - `0x135EC30` 先读 `0x2146AB0`（网络会话 `vt+64` 为真时取 `vt+8` MatchId），为零时回退 `0x22673B0 -> 0x22677E0`（`0x6525230 + 16`）；当生命周期活动（`0x2336DB0`）为 `-1` 或 MatchId 全零时记录 `"Cannot retrieve exit experience, life cycle entry activity is None or bad matchid"` 并发出 `Game_RequestExitExperienceError`；有效且 `activity != 1` 时调用 `PlayerStatsServices (0x230D210)` 的 `vt+144` 与 `vt+104`。
- **`C-COMMIT` 服务锁与续体契约 `[IDB_VERIFIED]`**：
  - `0x22FD040` 通过 `0x9F61D0 (*a1 + 1064)` 获取服务锁、`0x64D1A0` 释放；反编译确认该锁为**可重入互斥锁**（`+20` 存 `GetCurrentThreadId()`、`+24` 存递归计数）。
  - `0x22FD040` 查找/按 `i343::Memory::AllocUntracked(0x1A0)` + `0x1CC1CB0` 构造报告，在 `try` 中调 `0x232ECF0` + `0x22FC890` 填充并在末尾调用 `0x230E1C0(service, mode, success=1, msg, isMatchOver=*(BYTE*)report)` 后清零 `*service + 772`；异常分支（`ServiceLinkException` / `...`）仍向下穿透并把 `isMatchOver == 0` 传给 `0x230E1C0`（仅记录 `"Received Exit Experience, but IsMatchOver is set to false"`，不触发 `0x2149FC0` UI 通知）。
- **`C-UI` / `B-FADE` 视口与 PGCR 状态机 `[IDB_VERIFIED]`**：
  - `0x61E6A94` 经 `0x15CF050`（`0x15CF0C1` / `0x15CF1B0`）与 `0x15CF2C0` 按值传入 `0x152A3D0 -> 0x152D400`，按 4 个 `int16_t` 拆包（`HIWORD`/`WORD2`/`SWORD1`/`int16`）作为**打包视口矩形（`short_rectangle2d`）**，**绝非指针**（禁止按指针解引用或覆盖）。
  - `0x1DDECA0` 读 `PlayerStatsServices::vt+112()` 驱动 `0x6415D98` 在 `0..5` 间切换，表项 `0x6415D58..0x6415D6C`（含 `0x6415D68` 对应状态 `4`）均为经 `0x1DDCF30 -> 0x1DE1050` 派发的 UI 事件 ID；`0x1DDE280` 负责清零 `0x6415D98 -> 0`、调 `0x152A090(0,0)` 并重置 `0x6415AA8 = 2` 及 `lifecycle::vt+72(0)`。`0x1767650` 为 Campaign PGCR ViewModel 更新器（门控 `0x176BDC0(a1) == 3`，消费 `*(0x1CC2F30() + 32)` 报告数据）。CUI/Lua 焦点与实机窗口可见性以及 `C-WORLD` 世界卸载期间 ViewModel 生存期仍需实机验证（Track C 生产接线保持 `BLOCKED BY EVIDENCE`）。
- **`D-E2` Forge 合作第二关 Pregame 消费与 `activity` 分叉 `[IDB_VERIFIED]`**：
  - `CoreGameSession::OnGameSessionStateChanged (0x27E4380)` 观测到 `stage 3 -> 4` 时记录 `MatchOverMovingToTransition`，`stage == 6` 时记录 `GameGrainDead` 并调 `0x1C06F00(1)`；非 `6` 且 `*(a2+48) != 0` 时调用 `0x27E1F10`。
  - **`0x27E1F10` 仅对 `stage == 7 && activity ∈ {3, 5} && lifecycle::vt+536() == 3` 触发 `a1->vt+304()`**（`activity == 1` Campaign 不走此分支）；Campaign Pregame 设置由 `0x254DA70` 与 `0x256D770` 调用 `0x27BDB00`，在 **`*(MatchSettings + 5176) == 1`** 时进入 `0x27BD980 -> 0x27BC660` 解码 `CampaignClientState` 并配置任务/地图/变体（而 `activity ∈ 2..5` 走另一套多人/Forge 管线）。
  - **`ClientPreGameHandler`（虚表 `0x38601B0..0x38601F8`：`Enter 0x256E6D0`、`Update 0x256EBF0 -> 0x256D910`、`Transition 0x256D320 -> 0x27BEC30`）与 `CoreGameSession`（`vptr 0x3914890`）同连接跨关契约 `[IDB_VERIFIED]`**：
    1. 普通合作战役（`ScoreAttack() == false`）第 1 关结束进入 `4 (ClientEndGame) -> 1 (ClientPreGame)` 时，底层专服 UDP 连接仍保持已建立态（`0x225ED70` 检查 `*(session + 2657048) == 5` 为 `false`），`0x256D910` 直接走 `else { *(DWORD*)(handler + 88) = 3; }` 分支，跳过首次进局的 `0x256D4C0`（UDP Join），原位等待 DS `13 (HostPreGame)` 通过现有 UDP 会话参数通道同步下一关 `MapId` 与场景路径（就绪后 `0x256EBF0` 置 `*(BYTE*)(handler + 92) = 1`）。
    2. `0x27BEC30`（地图预缓存与 `1 -> 2` 转换门控）在 `LobbyManager::lifecycle == 0`（合作大厅态）下，显式要求 **`CoreGameSession::GetStage() == 3`（`*(a1 + 620) == 3`，即 `GameSessionStage.InGame`）** 才读取专服 Peer 预缓存槽（`v20 + 224 * peerIdx + 200 / 204`）比对宿主与本地 `MapId`；且若底层会话意外断开回落 `*(session + 2657048) == 5`，`CoreGameSession::vt+208 (0x25EE7B0)` 在 `targetGameId (+0x23C) == joinedGameId (+0x24C)` 时返回 `3`（触发 `0x256D910` 报 `ClientPreGameUnexpectedState`、`+88 = 7` 退会）。因此跨关 `Action 34` 更新必须保持 **`State = GameSessionStage.InGame (3)`、同一 `GameId`、同一 `GameSessionActivationNonce = 1`**，且全程严禁触发 `Action 3` 撤防或断开 `ClientUdpRelay`。
