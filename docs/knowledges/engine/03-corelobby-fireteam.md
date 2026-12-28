# 03｜`CoreLobby` 内存对象、火力小队切队时序与引擎断联/重入机理

> 定位：彻底拆解 `Halo5Forge.exe` 内部 `CoreLobby` / `OfflineLobby` 状态机、原生 `vt+0x78` JoinHandle 切队闭环、`LobbySessionParameters` Bond 字段真实引擎语义，以及导致“自动断联 / 互看不到 / 退队无法重入”的引擎反应机理与本仓已落地的去自锁实现。

---

## 1. 大厅管理器与 `CoreLobby` / `OfflineLobby` 完整对象地图

所属模块：`Halo5Forge.exe`（`0x5A9E5422`，`0x0751A000`）。全部字段均由 **Forge 主更新线程拥有**，仅可在 `ServiceCoopBridge()` 周期内读取或经主线程调用修改 `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:54-56; CoopLanJoin.cpp:113]`。

### 1.1 静态管理器与全局门控
| RVA / 偏移 | 名称与校验特征 | 引擎语义 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`0x641B310`** | `LobbyManager` 静态单例（getter `0x2081060`：`48 8D 05 A9 A2 39 04 C3`） | `+0x04 int32 managerLifecycle`<br>`+0x20 void* activeLobbyProvider`（当前活跃大厅指针）<br>`+0x150 uint8 manager336` | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:10-17,60-65; CoopLanJoin.cpp:25-26]` |
| **`0x6418E90`** | `uint8 sessionReady` | 引擎网络会话层是否就绪（切队与开启 LAN 路由均要求 `!= 0`） | `[CODE_VERIFIED: CoopLanJoin.cpp:28,118; CoopBridge.cpp:436]` |
| **`0x50B48C4`** | `uint8 dedicatedGate` / `RouteInitializingGate` | 非零表示客户端正处于专服路由初始化/过渡期；非零时禁止切队与修改 LAN 端点 | `[CODE_VERIFIED: CoopLanJoin.cpp:29,119; CoopBridge.cpp:436; CoopSessionDocumentBoundary.cpp:10]` |
| **`0x227B964`** | `PartyGateSite`（`cmp byte ptr [rip+disp32], 0`） | 指向全局 `partyCreationGate` 字节（仅观测） | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:14,45-48,62]` |
| **`0x2079780`** | `GetActiveCoreLobby(SharedPtrCoreLobby* out)` | 安全增加 `shared_ptr` 引用计数取得当前 `CoreLobby`（用完必须按 `refBase+2/+3` 释放） | `[CODE_VERIFIED: CoopLanJoin.cpp:18,57-65,163-185]` |
| **`0x2143BA0`** | `uint32_t GetLobbyPlayerCount()` | 原生多人确认弹窗（`0x2148750`）查询的当前小队人数（仅在 `sessionReady != 0` 且存在 `CoreLobby` 时可调） | `[CODE_VERIFIED: CoopLanJoin.cpp:22-24,136-137]` |

### 1.2 Provider 虚表识别与 `CoreLobby` 字段偏移表
通过 `*(uintptr_t*)activeLobbyProvider` 判断当前大厅提供者类型 `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:12-13,65-70]`：
- **`0x390E020`**（`vt[0] == 0x25C42D0`）→ **`CoreLobby`（在线/合作大厅，唯一支持 JoinHandle 切队与专服交接）**；
- **`0x3912DB0`**（`vt[0] == 0x25E2410`）→ **`OfflineLobby`（单人离线战役大厅；处于此态时 `CoreLobby` 不存在，绝对无法执行切队）**；
- `nullptr` → `None`（菜单切换过渡期或标题页）。

| `CoreLobby` 偏移 | 类型 / 大小 | 字段名 | 引擎真实含义 | 源码锚点 |
| :--- | :--- | :--- | :--- | :--- |
| **`+0x20`** | `uint8` | `connecting` | 正在与大厅服务建立连接 | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:71]` |
| **`+0x21`** | `uint8` | `connectedMirror` | 连接状态镜像位 | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:72]` |
| **`+0x24`** | `uint32` | `generation` | `CoreLobby` 实例代次（重建小队或切换时递增） | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:73; CoopLanJoin.cpp:130]` |
| **`+0x1D4`** | `GUID (16B)` | **`lobbyGuid`** | **当前小队的真实 Party GUID**（所有 `ServiceLink` 路径 `/h5pc/lobbies/{GUID}` 均源于此） | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:74; CoopLanJoin.cpp:129]` |
| **`+0x1E4`** | `int32` | **`nonce`** | 当前 `CoreLobby` 持有的 `LobbyActivationNonce`（由 `JoinLobbyResponse` 下发） | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:75]` |
| **`+0x1E8`** | `uint8` | `recovery` | 大厅断线恢复中标志 | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:76]` |
| **`+0x26D`** | `uint8` | `requested` | 已发出加入/连接请求 | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:77]` |
| **`+0x26E`** | `uint8` | **`connected`** | **大厅已连接就绪**（原生切队与常规大厅操作前提） | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:78; CoopLanJoin.cpp:131]` |
| **`+0x26F`** | `uint8` | `mode` | 大厅模式位 | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:79]` |
| **`+0x2B0 / +0x2C0`** | `uint64` | `raw688 / raw704` | 内部状态字（观测诊断） | `[CODE_VERIFIED: CoopLanJoin.cpp:134-135]` |
| **`+0x2E0`** | `uint8` | `joinPending` | 加入请求在途标志 | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:80]` |
| **`+0x300`** | `uint32` | `attempts` | 重试计数 | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:81]` |
| **`+0x4B8`** | `uint64` | `gate1208` | 内部门控字（观测） | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:82]` |
| **`+0x4C9`** | `uint8` | **`isLan`** | **LAN 专服模式标志**（由 `vt+0x160` 读、`vt+0x168` 写；**切队前必须为 `0`**） | `[CODE_VERIFIED: CoopLanJoin.cpp:87,132; CoopBridge.cpp:144-168]` |
| **`+0x4F0`** | `24 B` | `lanAddress` | `TransportAddr24` 本地 LAN 专服地址（`vt+0x180` 读、`vt+0x188` 写） | `[CODE_VERIFIED: CoopLanJoin.cpp:89,133; CoopBridge.cpp:128]` |

### 1.3 `CoreLobby` 关键虚表方法（基址 `0x390E020`）
| 虚表偏移 | 目标 RVA | 签名与用途 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`+0x78`** | **`0x25C5910`** | `void (__fastcall*)(void* coreLobby, const ForgeStdString* handleHex32, uint64_t zero, uint64_t xuid, int arg4 /*1*/, char arg5 /*1*/)`<br>**无 UI 弹窗切队入口**：直接触发 `CoreLobby` 用 32 位小写十六进制 `handle` 发起 `RegisterJoinLobbyHandle`，**不设置 `isLan`、不跳转 UI 页面、不消费任何 IPv4 地址参数**！ | `[CODE_VERIFIED: CoopLanJoin.cpp:16-23,160-177]` |
| `+0x160` | `0x25C1C50` | `uint8_t (__fastcall*)(void*)` — `IsLan()`（`movzx eax, byte ptr [rcx+4C9h]; ret`） | `[CODE_VERIFIED: CoopLanJoin.cpp:87; CoopBridge.cpp:229]` |
| `+0x168` | `0x25C4280` | `void (__fastcall*)(void*, uint8_t)` — `SetIsLan(bool)` | `[CODE_VERIFIED: CoopBridge.cpp:126,166,230]` |
| `+0x178` | `0x25C44F0` | `void (__fastcall*)(void*, const ForgeStdWString*)` — `SetServerName` | `[CODE_VERIFIED: CoopBridge.cpp:127,231]` |
| `+0x180` | `0x25C1240` | `const void* (__fastcall*)(void*)` — `GetLanAddress()`（`lea rax, [rcx+4F0h]; ret`） | `[CODE_VERIFIED: CoopLanJoin.cpp:89]` |
| `+0x188` | `0x25C44D0` | `void (__fastcall*)(void*, const TransportAddr24*)` — `SetLocalAddr` | `[CODE_VERIFIED: CoopBridge.cpp:128,232]` |
- **`Action 26` 原生历史** `[CODE_VERIFIED]`：Forge 主更新线程在 `CoreLobby` 样本变化时写入 64 项原生历史；固定 1800 B 回复（`CoopLobbyEndpointObservation`）在 `+136` 起最多回送 16 项，每项为 8 B 序号 + 96 B 样本。只消费 `current` 的托管轮询无法区分两次采样之间的 provider 退出、空 Party、连接失败或旧授权清除；排障时用请求的 `afterSequence` 分批取回历史，并按 Forge 创建时间与 `Action 27/28` 对齐。

### 1.4 Xbox Wrapper `LobbyPartyManager` 导出与本地/外部 Party 唯一 IAT 分界 `[IDB_VERIFIED]`
- 导出位于 `XboxLiveServicesWrapperLib_Release_UWP.dll`：`LobbyPartyManager_HasActiveParty`、`GetPartyGuid`（`GUID* (__fastcall*)(GUID* out)`，`Halo5Forge.exe` 包装器 `0x227BC70`）、`IsLocalClientPartyArbiter`、`GetActiveLocalPartyMemberCount`（IAT `0x3284720`）、`CreatePartyOfLocalUsers`（IAT **`0x3284778`**）、`SetPartyGuid`（IAT **`0x3284728`**）、`BuildPartyRosterUpdateRequest`（原 `op 39 Action 5` 已于 `f47c775` 移除）`[IDB_VERIFIED: Halo5Forge.exe 0x227BC70 / 0x227BDD0 / 0x25B50D0; CODE_VERIFIED: native/include/AbiContracts.h:1301-1304]`。
- **全镜像 IAT 交叉引用证实唯一来源分界**：
  - **本机自建小队唯一入口**：`CoreLobby::Update (0x27D7830) -> 0x227B990 -> 0x227BDD0 @ 0x227BE06` 读取 IAT **`0x3284778`**（`LobbyPartyManager_CreatePartyOfLocalUsers`），全镜像仅此 1 处引用；
  - **句柄切队（含外部 Xbox 邀请与本地 `Action 36`）唯一入口**：`StartJoinLobbyPartyFromHandle (0x25B50D0 @ 0x25B53BA)` 调用 IAT **`0x3284728`**（`LobbyPartyManager_SetPartyGuid(const GUID*)`），全镜像仅此 1 处引用。
- **Windows x64 调用形态** `[IDB_VERIFIED: Halo5Forge.exe 0x227A3B0 / 0x227BDD0 / 0x227BC70 / 0x25B53BA]`。Create 导出接收 tuple 引用与按值 `std::function<void(long)>` 的间接地址，返回 `void`，Hook 原样传递两个地址。Set 的按值 `GUID` 间接传参，返回 `void`。Get 导出从 IAT `0x32848C0` 取得，按值返回的 `GUID` 使用调用者提供的 16B 输出并在 RAX 返回该地址。

---

## 2. 火力小队切队与入厅端到端引擎时序（Party A → SharedPartyGuid B）

以下是 **`Halo5Forge.exe` 引擎真实执行的 6 步严格时序**（每一步失败的引擎反应均经源码证实）：

```text
[前置条件] CoreLobby 活跃 && lobbyGuid == Party A && connected == 1 && sessionReady == 1 && dedicatedGate == 0 && isLan == 0
   │
   ▼ Step 1 (主更新线程): 调用 CoreLobby->vt+0x78(active, handleHex32, 0, xuid, 1, 1)
   │  └─ 引擎仅携带 32 位 hex handle 与 xuid；不设 isLan，不弹 0x2148750 多人确认框，不读任何 IP 地址
   ▼ Step 2 (ServiceLink Send): Forge 发 PUT /h5pc/handles/{handle}/players/xuid({xuid}) (无 body，可带 Query)
   │  ├─ 本地回 200 + Bond RegisterJoinLobbyHandleResponse { f1: TargetPartyB }
   │  └─ [失败反应] 若回 503：Forge 立即重置 LAN 标志并中止切队，留在 Party A
   ▼ Step 3 (引擎内部切换): Forge 调用 ServiceLink::Stop 退订 Party A，将 CoreLobby+0x1D4 切换为 Party B
   │  └─ 切换瞬间 CoreLobby+0x26E (connected) 变为 0，+0x1E4 (nonce) 尚未就绪
   ▼ Step 4 (ServiceLink Send + Listen 并发): Forge 立即对 Party B 发出三条请求
   │  ├─ (a) PUT PartyRosterUpdateRequest -> 即使此时尚未绑定 Party B 租约，本地也必须立即回 200 空体
   │  ├─ (b) PUT JoinLobbyRequest         -> 本地回 200 + Bond JoinLobbyResponse { f0: 0, f1: clientNonce }
   │  │      (若授权尚未到达，必须返回 202 Pending 挂入 4 槽 pendingJoins 最长 20s；回 503 会直接踢出 Party B！)
   │  └─ (c) Listen /h5pc/lobbies/{PartyB}/... -> 建立本地 Subscription（允许 20s Pending 宽限期）
   ▼ Step 5 (引擎消费订阅推送): 本地经 messageHolder(0x25CE350) 推送 Bond LobbySessionParameters
   │  ├─ 引擎写入成员名单、FireteamLeader、SessionGameStartStatus、LobbyActivationNonce
   │  ├─ 若包含 Field 22 ArenaHoppers (指向 LocalHopperId)，引擎发起 GET /h5pc/lobbies/{PartyB}/hoppers/{LocalHopperId}
   │  └─ 本地回 200 (208 B + 24B TimeInfo) -> Forge 完成服务缓存初始化，CoreLobby+0x26E 变为 1
   ▼ Step 6 (稳态协同): 玩家在原生大厅内选关/改难度/改队伍/点开始/踢人
      └─ 引擎通过 ServiceLink::Send 发 LobbyCommand -> 本地回 200 并入邮箱 -> 房主更新权威状态并推送新 Revision 快照
```

---

## 3. 引擎内部关键反应机理（断联、漂移、回厅、Bond 缺省语义）

### 3.1 `closeHolder`（`0x25CE9E0`）的不可逆“断联”语义（V1 `nonce` 自杀锁已拆除）
- 当 `ServiceLink` 订阅侧调用 **`closeHolder`**（模拟微软大厅服务器主动断开推送通道）时，Forge 的 `CoreLobby` 立即判定当前房间已断线（`connected = 0, recovery = 1`），并很快放弃当前 `Party B`、重新向本地申请创建一个全新的随机 GUID（表现为 **`Party C` 漂移 / 刚进队几秒自动断联**）`[CODE_VERIFIED: CoopLocalSubscription.cpp:342-352,772-780; CoopLobbyEndpoint.cpp:76]`。
- **本仓已修复**：`CoreLobby` 自身并不要求在 `LobbyActivationNonce` 变化时断开推送通道。本仓 `SameStableGrantIdentity`（`CoopLocalSubscription.cpp:375-380`）**仅比较 `(xuid, identityRevision, SameGrantParty)`**，已彻底移除历史 V1 误将 `key.nonce == current.nonce` 纳入一致键进而触发 `retired_ -> invokeCloseHolder` 的自毁锁 `[CODE_VERIFIED: native/forge_probe/coop/CoopLocalSubscription.cpp:375-380]`。

### 3.2 重入同一 `PartyGuid` 与 `active_`-Only 路由去重（V1 `retired_` 墓碑已拆除）
- 当玩家退队或短暂断线后快速重进同一个房间（同一 `PartyGuid`），Forge 会在旧订阅尚未完全回收前发起新的 `ServiceLink::Listen(/h5pc/lobbies/{PartyB}/...)`。
- **本仓已修复**：引擎真正要求的是“同一路由不同时存在两个活跃的 `active_` 回调”，而非禁止重连已退役路由。本仓 `LobbyTransport::TryListen`（`CoopLocalLobbyTransport.cpp:253-260,295`）**仅在 `active_` 中查重**，不再扫描 `retired_`，彻底消除了历史 V1 命中 `duplicate-retired-route` 后抛 `std::runtime_error` 打断重连的缺陷 `[CODE_VERIFIED: native/forge_probe/coop/CoopLocalLobbyTransport.cpp:253-260,295]`。

### 3.3 `PendingJoin` 4 槽按 Party 复用（V1 单槽互踢已拆除）
- 历史 V1 全局仅保留单个 `PendingJoinSlot`，Forge 在 20s 宽限窗内重试 `JoinLobbyRequest` 即触发 `AbandonPendingJoin` 返回 HTTP 503 踢退客户端。
- **本仓已修复**：`CoopLocalLobbySend.cpp:31,350-360,402` 已升级为 **`std::array<PendingJoinSlot, 4> pendingJoins`**（按 `partyGuid` 复用槽位并在槽内缓存多条重试事件），待授权到达后统一完成 `200` `[CODE_VERIFIED: native/forge_probe/coop/CoopLocalLobbySend.cpp:31,350-360,402]`。

### 3.4 `LeaveLobby` 与 `LobbySessionParameters` 的引擎语义陷阱
- **`LeaveLobby` 不等于玩家主动退队**：当合作对局结束、Forge 退出地图重载主菜单 `theater_lobby` 界面时，引擎会自动发出一条 `LeaveLobby` 命令。房主收到后必须回 `200` 且**保留该成员席位**，绝不能将其踢出房间 `[CODE_VERIFIED: src/AsarNexus.Probe.Core/Host/LobbyProjector.Handlers.cs]`。
- **Bond 缺省省略 ≠ 空集合**：
  - `LobbySessionParameters.Players` 缺省（未编码该字段）表示“不更新现有成员列表”，而编码空列表会清空名牌 `[CODE_VERIFIED: src/AsarNexus.Probe.Core/Host/LobbyProjector.cs]`；
  - `Field 22 ArenaHoppers` 在尚未观察到真实 `JoinLobbyRequest` 前必须缺省省略，观察到后再投影单一 `LocalHopperId` 触发 `GET` 缓存完成 `[CODE_VERIFIED: src/AsarNexus.Probe.Core/Host/LobbyProjector.cs; src/AsarNexus.Contracts/Wire/ForgeHopperCodec.cs:159]`；
  - `FireteamLeader` 为 `null` 或不在 `Players` 中时，Forge 原生大厅处于无队长残缺态（无法正常显示/操作战役房主控件）`[CODE_VERIFIED: src/AsarNexus.Probe.Core/Host/LobbyProjector.cs]`。
- **单机 `OfflineLobby` 边界**：当玩家位于单人战役菜单（`CoreLobby` 虚表为 `0x3912DB0`）时，引擎没有 `CoreLobby` 实例，任何切队都必须先挂起等待玩家回到主菜单或切回 `CoreLobby`（绝不消耗切队重试次数或报致命错）`[CODE_VERIFIED: CoopLobbyEndpoint.cpp:66-68; CoopLanJoin.cpp:250-290]`。
- **空 `GameSessionGrainId` / 低大厅状态纯大厅投影安全边界（`E-G02`）`[IDB_VERIFIED]`**：`CoreLobbySession::OnMessage (0x27D54D0)` 经 `0x27D42B0` 提取新旧状态与 `GSG (+320)` 后进入 `CoreLobbySession::CheckForGameSessionChanges (0x27D2CE0)`。当 `*(newState + 320) == 0`（无 `GSG`）或 `*(newState + 88) == 0` 或 `*(int*)(newState + 84) < 5`（非 `Starting`/`InGame`）时，引擎**不触发** `CheckForGameSessionChangesJoinedOtherGame (0x27D32A8)` 与 `vt+0x30 (GSG)`（`0x27D3448`）；对未处于对局中（`oldGsg == 0`）的待机/等待席位而言直接返回，作为纯大厅快照安全消费，不会拉入运行中的专服对局。
- **ConcRT 工作线程建队时序与 IAT 精确来源识别（`E-G01` 闭合补正）`[IDB_VERIFIED]` `[LOG_VERIFIED]`**：
  1. 本地自建小队（`0x27D7830 -> 0x227B990 -> 0x227BDD0 -> IAT 0x3284778 CreatePartyOfLocalUsers`）的完成续体 `0x27CBF30 -> 0x25BF870 -> 0x25BF4B0` 运行在 **ConcRT 工作线程**（`isHooksUpdateThread == false`），在同一调用栈内经 `0x227BC70 (LobbyPartyManager_GetPartyGuid)` 写入 `+0x1D4 lobbyGuid` 并立即发起 `ServiceLink::Listen (0x20AFEC0)` 与 `JoinLobbyRequest (0x259E8F0)`。仅依赖主更新线程下一拍发布的 `published` 快照在工作线程 100% 滞后返回 `false`，导致新建本地小队穿透至公网 `lobby.svc.halowaypoint.com`（实机 `PID 48448` 冷启动 `0fbac5e4` 及退队后 `b051ae42 / fe86700d / 67c50bef` 均带公网随机 `nonce` 且下发 `+592 == 0`）。
  2. 全镜像 IAT 交叉引用证实：本地自建小队唯一经 `0x3284778`（`CreatePartyOfLocalUsers`），而外部邀请/句柄加入唯一经 `0x3284728`（`SetPartyGuid`，`0x25B50D0 @ 0x25B53BA`）。这证明调用来源路径，不自动证明异步 Create 完成时当前 GUID 的归属，更不能覆盖探针附着前已有 Party。`[CODE_VERIFIED: CoopLobbyHooks.cpp; CoopLobbyRoute.h, 61ca1569]` 当前实现先记录 Created、再调用 original，`MayOwnLocalParty` 仅排除已知 foreign GUID；`RoomBound` 上传另有直通分支。故“对全部冷附着/外部会话100%区分”证据不足；未连接状态和 Forge 进程由谁启动均不能补足正向来源。`[UNVERIFIED]` 异步创建完成和冷附着来源的完整判据仍需定向取证。
- **`IsThunderheadCampaignAllowed`（Field 39 / `LobbySessionParameters+0x250 (+592)`）真实引擎语义 `[IDB_VERIFIED]`**：`NetProtocolCpp_release_uwp.dll`（`0xA2665A..0xA266A8`）解码 Field `0x27` 至 `LobbySessionParameters+592`。全镜像交叉引用证实仅 `0x24311F0`（`v4 != 0 && *(v4+592) != 0`）读取该字段，且仅 `0x213EFA0 case 3`（战役 UI 导航 `@ 0x213F057`）调用之；**`0x256D4C0`（DS 发起）与 `0x27D3770`（客机自动跟随）均不检查 `+592`**。当 `LocalStandby` 下发 `+592 == 0` 时，`0x213EFA0` 直接以 `"thunderheadAtCapacity"` 硬阻断玩家打开合作战役大厅菜单；因此 `LocalStandby` 必须下发 `IsThunderheadCampaignAllowed = true`（而 DS 发射门仍由 `LocalLobbyState` 拒收 `StartCampaign (LOCAL_ROOM_REQUIRED)` 且 `GameSessionGrainId = null` 保证）。
- **单人离局 `OfflineLobbySession` 触发 `0x1DDDD50(7)` 契约 `[IDB_VERIFIED]` `[LIVE_VERIFIED]`**：`OfflineLobbySession`（`0x3912DB0`，`vt+0x160 -> 0x25E1A70` 恒返 `0`）在单人战役退回主菜单时经 `0x25DFD60 -> 0x27D54D0 -> 0x27D3770 -> 0x1DDDC60(3) -> 0x1DDDD50(7)` 触发原生 UI 转场（此时 `main_menu` `MenuGraphReceiver` 尚未挂载、`receiver == 0`）。若在 `postGameCoopReturnActive == false` 时吞掉 `eventIndex == 7`（返回 `DeferCoopReturn`），将阻断 `0x1DE0780` + `0x6F5A60`，导致主菜单永远无法挂载而永久卡在加载界面。因此 `ResolveCampaignCoopDispatch` 对 `eventIndex == 7` 仅在 `soloCarrierReady == true` 时重映射为 `6`，当 `soloCarrierReady == false` 且 `postGameCoopReturnActive == false` 时必须 `PassThrough`。

---

### 3.5 原生取得、授权维持与完成证据的范围（2026-11-30）

- `[CODE_VERIFIED]` `CoopLanJoin` 的 Action36 `Executed` 表示原生调用返回，`Faulted` 可以在进入原调用后发生；Action35 `Answered/200` 表示响应交付，`HookSetParty` 在调用 original 之前记录来源。上述状态及一次 Action26 目标可见，都不能单独证明异步 Set 已不存在迟到续体。`[UNVERIFIED]` 现有公开字段尚无经证明的完整 async-join terminal 判据。[源码](../../../native/forge_probe/coop/CoopLanJoin.cpp)
- `[CODE_VERIFIED]` Action 27 使用高于进程最高已见值的 lease。快照修订校验只作用于同 XUID、同 IdentityRevision、同 GUID 的活跃 RoomBound。等修订续租要求正文逐字节一致。LocalStandby 只按 lease 排序，撤销或过期后旧快照修订不再参与比较。Action 35、Action 36 最终校验和 join-handle responder 对同源允许活跃 lease 大于等于捕获的 sourceLease。Action 35 句柄的 30 秒期限独立于授权续租，HookSet 对 Answered/200 的 20 秒识别窗也不是终态保证。[Grant](../../../native/forge_probe/coop/CoopLobbyGrant.cpp) · [JoinHandle](../../../native/forge_probe/coop/CoopJoinHandleGrant.cpp) · [Send](../../../native/forge_probe/coop/CoopLocalLobbySend.cpp)
- `[CODE_VERIFIED]` Action 26 在 CoreLobby 建队期间可采到空 GUID 和 `Requested`、`Connecting` 或 `JoinPending`。U-3B 在此窗口内保留已由本地 Action 28 建立的状态，显式本地离队仍按离队处理。确认为离队时，NativeLoop 跳过该拍的旧快照上传。[NativeLoop](../../../src/AsarNexus.Probe.Core/Agent/CoopClientCoordinator.NativeLoop.cs)
- `[CODE_VERIFIED]` Action3 enqueue ACK 只表示接受。主更新线程对 exact endpoint tuple 撤防，`ClearCoreLobbyLan` 未安全完成会保留 pendingRelease；只有对应成功完成或精确进程退出能证明该运输不再被此端点使用。native retired ServiceLink holder 已由原引用计数持有；新待命小队可拥有新的 active holder，不能用全局 active==0 代替旧 owner 退休。[Bridge](../../../native/forge_probe/coop/CoopBridge.cpp) · [Transport](../../../native/forge_probe/coop/CoopLocalLobbyTransport.cpp)
- `[CODE_VERIFIED]` 本地 Action28 ring 有8槽、单 body 上限32KiB，托管读取批再 JSON/base64 编码可能超过 peer 64KiB 帧上限。二进制批可读不代表远程帧可发送；真实 Joined/Field22/Hopper 的先后仍须保留，不能由测试桩直接 Connected 替代。

上述为代码事实与证据边界。本次没有新增 IDB/LIVE 证明。

---

## 4. `CoreLobby` 与火力小队禁止违反清单（`FT-CL-*`）

| 编号 | 禁止行为（绝对红线） | 违背后果 | 锚点 |
| :--- | :--- | :--- | :--- |
| **`FT-CL-01`** | 调用 `CoreLobby vt+0x78`（Action 36）时将 `command.lobbyGuid` 传成目标 `targetPartyB` 而非当前活跃的 `sourcePartyA` | 三道 `sameGuid` 预检 100% 失败返回 `ERROR_NOT_READY`，彻底无法加入房间 | `[CODE_VERIFIED: CoopLanJoin.cpp:240-295]` |
| **`FT-CL-02`** | 在 `CoreLobby` 已切换至目标房间 `Party B` 后、但尚未完成服务端 `Bind` 前，向 `Party B` 上传客户端本地伪造的单人假快照 | 用错误的单人名单与随机 `standbyNonce` 污染目标房，随后真快照覆盖触发断联/互不可见 | `[CODE_VERIFIED: CoopLobbyGrant.cpp:208-221; src/AsarNexus.Probe.Core/Agent/CoopClientCoordinator.Assembly.cs]` |
| **`FT-CL-03`** | 仅因同一 Party 内 `nonce` 变动就主动调用 `closeHolder` 终止活跃的大厅 `Subscription` | 模拟微软服务器断线，导致 Forge 立即销毁当前小队跳向随机 `Party C` | `[CODE_VERIFIED: CoopLocalSubscription.cpp:375-380,772]` |
| **`FT-CL-04`** | 在 `LobbyTransport::TryListen` 中因 `retired_` 列表尚有旧条目就拒绝重连并向 Forge 抛出 `std::runtime_error` | 玩家退队或闪断后无法再次加入同一房间 | `[CODE_VERIFIED: CoopLocalLobbyTransport.cpp:253-260,295]` |
| **`FT-CL-05`** | 未清理上一局残留的 `CoreLobby+0x4C9 (isLan == 1)` 即尝试切队 | `CoopLanJoin` 命中 `before.lan != 0` 返回 `ERROR_ALREADY_EXISTS`，不重启游戏永不能再加队 | `[CODE_VERIFIED: CoopCoreLobbyLan.h:14-18; CoopLanJoin.cpp:260-290]` |
| **`FT-CL-06`** | 允许旧 `RoomRevision` 快照（或低版本回包）通过更高 `leaseId` 覆写 `CoopLobbyGrant` | 刚加入的成员名牌被旧快照擦除，造成房主/成员互不可见 | `[CODE_VERIFIED: CoopLobbyGrant.cpp:208-221]` |
| **`FT-CL-07`** | 在尚未观察到真实 `JoinLobbyRequest` 前投影 `Field 22 ArenaHoppers`，或在无租约切队初期对 `PartyRosterUpdateRequest` 返回 `503` | 破坏 Forge 原生服务缓存与切队初始化状态机 | `[CODE_VERIFIED: CoopLocalLobbySend.cpp:283,312-338; src/AsarNexus.Probe.Core/Host/LobbyProjector.cs]` |
| **`FT-CL-08`** | 收到引擎在退局回主菜单时发出的 `LeaveLobby` 后直接踢掉成员席位 | 每打完一关返回大厅全员掉队 | `[CODE_VERIFIED: src/AsarNexus.Probe.Core/Host/LobbyProjector.Handlers.cs]` |
| **`FT-CL-09`** | 客户端主动退队时只断外部连接、却让原生 `CoreLobby` 滞留在原房主 `Party B` 并灌入单人假快照 | 污染原房间 GUID 状态，导致后续再次加入同一房间失败 | `[CODE_VERIFIED: CoopLobbyEndpoint.cpp:74; src/AsarNexus.Probe.Core/Agent/CoopClientCoordinator.NativeOps.cs]` |
| **`FT-CL-10`** | 在 `CoreLobby` 为 `OfflineLobby (0x3912DB0)` 或 `sessionReady == 0` / `dedicatedGate != 0` 时强行调用 `vt+0x78` | 虚表不匹配崩溃或触发原生切队状态损坏 | `[CODE_VERIFIED: CoopLanJoin.cpp:167-170,250-290]` |
