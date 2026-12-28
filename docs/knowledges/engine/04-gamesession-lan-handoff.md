# 04｜游戏会话交接、`GameConnectionHolders`、文档隔离边界与 LAN 路由契约

> 定位：只记录 `Halo5Forge.exe`（`0x5A9E5422`，`0x0751A000`）从合作大厅切入 LocalDS 专服时的原生引擎接口、对象 ABI、线程所有权、门控状态机与失败语义。

---

## 1. 大厅 → 专服交接的触发时序与 `/gameSession/` 路由边界

当 Forge 通过大厅推送 `LobbySessionParameters` 收到 `SessionGameStartStatus = Starting/InGame`、非空 `GameSessionGrainId` 且本玩家 `SessionType = Game` 后，引擎异步触发三条并行链路：

```text
[前置就绪] CoreLobby 活跃 && 存在活跃 CoopLobbyGrant && LAN 路由 Acquire 已在主更新线程确认生效
   │
   ├─ [1] ServiceLink::Listen (method=2, PUT)
   │       路径: /h5pc/(gamesession|gamesessions|session|sessions)/{GameSessionId}
   │       宿主: lobby.svc.halowaypoint.com / lobbies.svc.halowaypoint.com
   │       └─ 等待推送 Bond GameSessionState（含 MatchSettings / SessionDetails / MultiplayerSessionReference）
   │
   ├─ [2] XboxLiveServicesWrapper IAT (3 槽)
   │       └─ GameSession_JoinGameSessionDocument / GetCorrelationId / LeaveGameSessionDocument
   │
   └─ [3] 底层专服路由与 UDP 握手 (0x6418E98 + 0x50B48C4 + CoreLobby.isLan)
           └─ 进入 DedicatedJoin (0x256D4C0) -> CoreEndpoint (0x27E3280) -> EndpointResult (0x256D5D2) -> UdpJoinStarted (0x256D601)
```

### 1.1 `/gameSession/` 路由文法与 `HookListen` / `HookStop` 裁决契约
| 维度 | 引擎/线协议契约 | 源码锚点 |
| :--- | :--- | :--- |
| **合法路径与 Method** | 严格限定 `method == 2`（PUT），`host` 为 `lobby.svc.halowaypoint.com` 或 `lobbies.svc.halowaypoint.com`；路径前缀仅允许 `/h5pc/gamesession/`、`/h5pc/gamesessions/`、`/h5pc/sessions/`、`/h5pc/session/`；严禁包含 `% ? # \ { }`，后缀必须为精确 36 字符非零连字符 GUID 且紧接 `\0` | `[CODE_VERIFIED: CoopLobbyRoute.h:140-143,277-304]` |
| **`HookListen` 拦截与 20s 宽限** | 只要 **`activeOwnsGameSession(gameSessionId) \|\| HasActiveCoopLobbyGrant(GetTickCount64())`** 为真即进入 `localGameTransport->TryListen`；即使 `Action 34` 晚于大厅 `Starting` 快照到达，活跃合作大厅态也会先在本地建槽并保留 **`20,000 ms`**（`kPendingGameGrantTimeoutMilliseconds`）等待匹配 `gameId` 授权到达。`TryListen` 失败时递增无锁原子统计、`SetLastError(ERROR_NOT_READY)` 并**抛出 `std::runtime_error`**，绝不回退至 `originals[1]` 透传微软公网（`f47c775` 后 `CoopLobbyHooks.cpp:440-451` 仅维护无锁原子计数，不再写入 `events[]`）；仅在两者均不成立时才放行 `originals[1]` | `[CODE_VERIFIED: native/forge_probe/coop/CoopLobbyHooks.cpp:190,315-333,440-451; CoopLocalGameTransport.cpp:15,518-527]` |
| **`HookStop` 拦截与防外泄** | 先尝试 `gameTransport->TryStop(method, user, path, host)`；即便活跃表已无条目，只要 `activeOwnsGameSession(id) \|\| IsLocalGrantedGameSessionId(id) \|\| HasActiveCoopLobbyGrant(GetTickCount64())` 任一为真，仍返回 `true` 本地完成，不放行 `originals[2]` | `[CODE_VERIFIED: native/forge_probe/coop/CoopLobbyHooks.cpp:354-364]` |
| **去重与重入边界** | `GameTransport::TryListen` 仅在 `active_` 中查重 `{method, user, path, host}`（命中返 `duplicate-active-route`），不扫描 `stopping_`；若 `Listen` 在 `lease` 绑定前被并发 `TryStop` 取消，则释放 `staging` 任务、取消 `lease` 并以 `notifyClose = false` 回滚 | `[CODE_VERIFIED: CoopLocalGameTransport.cpp:293-308,364-391,440-443]` |

### 1.2 冷进程加入既有会话的静态边界

- `[IDB_VERIFIED]` `ClientPreGame` 更新 `0x256D910` 在内部状态 `+88==2` 时于 `0x256DB67` 调 `0x256D4C0`。端点允许且有效时经 `0x256D5FC → 0x220EA40 → 0x24EFF10` 提交 UDP 加入。`0x256D601` 位于提交后，此采样只能证明已发起原生加入流程。
- `[IDB_VERIFIED]` `0x27E4380` 能保存 nonce 相符的 `GameSessionState(stage=3)` 与会话引用。`0x27E1F10` 的 `vt+304` 预备分支比较 `stage==7`。`[CODE_VERIFIED]` `MatchRunner.BuildGameSessionStateBytes` 在现有 LAN 开局交接及连续换关中构造 `stage=3`。`[UNVERIFIED]` 冷进程首次看到 `LobbySessionParameters.InGame` 与 `GameSessionState(stage=3)` 时，能否通过正常 CoreLobby 跟随、进入客户端预备并加入已有世界，仍需独立验证。

---

## 2. `GameConnectionHolders` 回调 ABI 与 `epoch` 强校验

- [IDB_VERIFIED] Forge `0x25ED1C0` 将 Connect GameId 存至对象 `+572`（十进制）。`0x25EC650` 增加 owner `+36` 的 epoch，将 GameId 与 epoch 分别捕获到消息和关闭 holder，调用 Dispatcher `vt+0x60`。`0x25EFF30 → 0x25EC3A0` 提升弱引用并匹配 GameId 后才提交回调。下游 `0x27E4890 → 0x27E4380` 独立检查消息类型、Bond 与外层 activation nonce。`0x25ED660` 有以当前 URI 调用 Stop 的分支。 [原生参考模型 NC-015–017](../evidence/campaign-reference-behavior-model.md)

所属模块：`Halo5Forge.exe`（验证 PE 头、`Machine == AMD64`、`Magic == 0x020B`、`EntryPoint == 0x10EB824` 及 6 个方法地址与前导字节）`[CODE_VERIFIED: CoopGameConnectionHolders.cpp:15-36]`。与大厅 `Subscription` 回调体系完全隔离：

### 2.1 64 B Holder 虚表、签名与绑定内存布局
| 项目 | 精确 RVA / 偏移 | 原型、布局与校验规则 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`Holder` 容器** | `sizeof == 64 B`, `alignas(16)` | 仅允许拷贝至全零目标缓冲（覆写已拷贝弱引用会造成引用泄漏） | `[CODE_VERIFIED: CoopGameConnectionHolders.h:10-11; CoopGameConnectionHolders.cpp:69-76]` |
| **`messageHolder` 虚表** | **`0x3914E28`** | • `+0x00 Copy`: `0x25EF610`（`void*(__fastcall*)(const void* src, void* dst)`，入口 `40 53 48 83 EC 20 48 8B DA`）<br>• **`+0x10 Call`: `0x25EFF30`**（**`void(__fastcall*)(void* holder, const void* transportMessagePair)`**，入口 `48 83 C1 08 E9`；**返回 `void`**，仅表示已投递，**不代表引擎接受或专服连上**）<br>• `+0x20 Delete`: `0x25EFB70`（`void(__fastcall*)(void* holder, bool dealloc)`，固定传 `false`） | `[CODE_VERIFIED: CoopGameConnectionHolders.h:8-9; CoopGameConnectionHolders.cpp:7-10,27-34,73,81,88]` |
| **`closeHolder` 虚表** | **`0x3914E58`** | • `+0x00 Copy`: `0x25EF560`<br>• **`+0x10 Call`: `0x25EFEB0`**（`void(__fastcall*)(void* holder)`）<br>• `+0x20 Delete`: `0x25EFA30`（`void(__fastcall*)(void* holder, bool dealloc)`，固定传 `false`） | `[CODE_VERIFIED: CoopGameConnectionHolders.cpp:7-10,91-95]` |
| **内嵌 `Binding` 偏移** | `message` / `close` 64 B 内部 | • `+0x08`: `void* weakObject`（8 B）<br>• `+0x10`: `void* weakControl`（8 B）<br>• `+0x18`: `void* owner`（8 B）—— **两 Holder 的 `+0x08..+0x1F` 共 24 字节必须逐字节相等且三指针均非空**<br>• `message + 0x20`: `GUID gameId`（16 B，非零且等于 URI `gameSessionId`）<br>• **`close + 0x20`**: **`uint32_t holderEpoch`（4 B，必须 `!= 0`）** | `[CODE_VERIFIED: CoopGameConnectionHolders.cpp:49-68; CoopLocalGameTransport.cpp:129-140]` |
| **`owner + 0x24` Epoch 校验** | `*(uint32_t*)(binding.owner + 0x24)` | `prodAcquireLease` 先校验 `validateQueue(queue)`，再读 `close + 0x20` 得 `holderEpoch != 0`，经 `ValidatePair` 验证后，**强校验 `*(uint32_t*)(binding.owner + 0x24) == holderEpoch`**；不匹配记入 `epochMismatches` 并拒绝建槽 | `[CODE_VERIFIED: CoopLocalGameTransport.cpp:124-148,317-326]` |

### 2.2 线程与重入契约（`HolderLease` & `GameTransport::Update`）
1. **跨线程初始化，单线程派发/终结**：`HookListen` 可在任意 ServiceLink PPL 工作线程执行 `HolderLease::Initialize`；但 **`HolderLease::Dispatch`、`Finish` 与 `GameTransport::Update`/`DrainStopping` 必须在 Forge 主更新线程（`ServiceCoopLobbyHooks` 记录的 `hooksUpdateThreadId`）执行**，入口强校验 `queue_.isCurrent(queue_.context)` `[CODE_VERIFIED: CoopGameConnectionHolders.cpp:111-112,129,154; CoopLobbyHooks.cpp:456-485]`。
2. **严禁持锁回调与同步重入防死锁**：`HolderLease::Dispatch` 在调用 `api_.DispatchMessage` 前释放 `lock_`，并登记 `dispatchThread_ = GetCurrentThreadId()`；若原生回调内部同步重入 `HookStop -> Finish`，`Finish` 仅置 `finishing_ = true` 立即返回，由外层 `Dispatch` 在原生回调返回后执行 `Finalize(notify)` `[CODE_VERIFIED: CoopGameConnectionHolders.cpp:135-146,160-171]`。
3. **析构零 `DispatchClose`**：`~HolderLease()` 仅调用 `Cancel()`、等待 `drained_` 条件变量排空并释放两个 Holder 引用，**绝不在任意析构线程调用 `DispatchClose`** `[CODE_VERIFIED: CoopGameConnectionHolders.cpp:96-108]`。
4. **超时自动关闭**：若订阅超过 `20,000 ms` 仍未匹配活跃 `Action 34` 授权且尚未投递，`GameTransport::Update()` 将其移入 `stopping_` 并置 `notifyCloseOnFinalize = true`，由主线程 `DrainStopping` 触发 `DispatchClose` 通知引擎退出等待 `[CODE_VERIFIED: CoopLocalGameTransport.cpp:518-535]`。
5. **Action 34 租约槽与 16 槽进程历史环**：`CoopGameSessionGrantCommand` 固定 `488 B`（`+72 scid[64]`、`+136 templateName[128]`、`+264 sessionName[224]`，快照上限 `16 KiB`，寿命上限 `600,000 ms`），拒绝 `leaseId <= highestLeaseId`（`ERROR_REVISION_MISMATCH`）；身份变化或超时由 `ServiceCoopGameSessionGrant` 自动清空活跃槽，但 **`state.history[16]` 进程生命周期历史环永不因 Revoke 清空**，确保局末延迟 `Stop` 与 `LeaveGameSessionDocument` 持续本地收敛 `[CODE_VERIFIED: native/include/AbiContracts.h:531-635; CoopGameSessionGrant.cpp:9,102-132,219-231,363-405]`。

---

## 3. `CoopSessionDocumentBoundary`（Action 37 · 3 个 IAT 隔离槽）

所属模块：`Halo5Forge.exe` IAT → `XboxLiveServicesWrapperLib_Release_UWP.dll` 导出。安装/卸载仅在主更新线程 `ServiceCoopSessionDocumentBoundary()` 执行 8 B 原子交换（`NativePatchSet::ExchangeInstruction`），安装前严格核验 Forge PE + `kForgeEntryPoint`、3 个 IAT 槽当前值精确等于 Wrapper 导出地址，并调用 `PinModuleFor` 同时钉住 Hook 模块与 Wrapper 模块；部分槽失败即反向回滚 `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:208-251,282-353,408-421]`。

| 槽位 | Forge IAT RVA | `XboxLiveServicesWrapperLib_Release_UWP.dll` 导出符号 | 本地完成参数 | 源码锚点 |
| :-: | :--- | :--- | :--- | :--- |
| `0` | **`0x3284678`** | `?GameSession_JoinGameSessionDocument@...@i343@@SAXAEBV?$tuple@PEBDPEBDPEBD@std@@V?$function@$$A6AX_N@Z@6@@Z` | `const bool result = false` | `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:11-13,115-116]` |
| `1` | **`0x3284670`** | `?GameSession_LeaveGameSessionDocument@...@i343@@SAXAEBV?$tuple@PEBDPEBDPEBD@std@@V?$function@$$A6AX_N@Z@6@@Z` | `const bool result = false` | `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:11,14,115-116]` |
| `2` | **`0x3284648`** | `?GameSession_GetCorrelationId@...@i343@@SAXAEBV?$tuple@PEBDPEBDPEBD@std@@V?$function@$$A6AXV?$STLStringWithAllocator@_W...@i343@@@Z@6@@Z` | 32 B `EmptyForgeWString { buf[8]{}, size=0, capacity=7 }` | `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:11,15,106-113]` |

### 3.1 MSVC x64 逆序 `std::tuple` 布局与按值 `std::function` 内存所有权
1. **逆序三元组存储**：MSVC x64 对 `std::tuple<const char*, const char*, const char*>` 按声明逆序排布：
   - **`tuplePtr[0]` = `sessionName`**、`tuplePtr[1]` = `templateName`、**`tuplePtr[2]` = `scid`** `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:80-89]`。
2. **被调方析构所有权**：x64 MSVC 将按值传入的 `std::function` 放在调用方栈帧并由**被调方负责析构**。本地拦截 `completeLocalCallback` 读取 `impl = *(void**)(func + 0x38)`，通过 `vt[2](impl, &arg)` 同步回调后，必须重新读取 `implAfter = *(void**)(func + 0x38)`，调用 **`vtAfter[4](implAfter, implAfter != func)`** 销毁（内联存储传 `false`、堆存储传 `true`），并将 `*(void**)(func + 0x38) = nullptr` 防止调用方重复释放 `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:99-131]`。
3. **拦截判定**：`IsLocalGrantedSessionDocumentTuple(scid, templ, sessionName)`（含 16 槽进程历史环）**或** `_stricmp(templ, "asarnexus-local-campaign") == 0` 任一成立即本地同步完成；其余官方会话三元组完整转发 `originals[Index](tuplePtr, func)` `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:17,159-197]`。
4. **交接观测挂点（`CoopHandoffObserver`）**：Action 37 Observe 同时采样 `0x50B48C4` 与 `CoopHandoffObserver`（自旧 `CoopSessionStart` 剥离独立）的 4 处交接计数：`0x256D4C0`（`dedicatedJoinEnter`）、`0x27E3280`（`coreEndpointEnter`）、`0x256D5D2`（`endpointResult` 含 `sessionByte/resultAl`）、`0x256D601`（`udpJoinStarted`）`[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:365,381-390; native/forge_probe/coop/CoopHandoffObserver.cpp:7-10]`。

---

## 4. LAN 专服路由状态机（`0x6418E98` + `0x50B48C4` + `CoreLobby.isLan`）

### 4.1 引擎全局路由结构与函数坐标（`Halo5Forge.exe`）
| RVA / 偏移 | 名称、类型与校验特征 | 引擎语义与前置要求 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`0x6418E90`** | `uint8 sessionReady` | 网络会话注册表就绪标志；Acquire / Release 均要求 `!= 0` | `[CODE_VERIFIED: CoopBridge.cpp:420-465]` |
| **`0x50B48C4`** | **`uint8 routeInitializingGate`** | 路由初始化/过渡门控（校验 `0x2215926` 与 `0x2215670` 两处 `cmp byte ptr [rip+disp32], 0` 均指向此址）；**非零时 Acquire 与 Release 均拒绝返回 `ERROR_NOT_READY`** | `[CODE_VERIFIED: CoopBridge.cpp:200-245,420-465; CoopSessionDocumentBoundary.cpp:10]` |
| **`0x6418E98`** (`root`) | 网络会话根对象 | • `+0x2EC`（`+748`）：32 B `std::string` 本地地址（SSO 阈值 15）<br>• **`+0x1A44`**：`uint32` 路由门控态（Acquire/Release 均要求 **`<= 1`**）<br>• **`+0x1A4C`**：`uint8 enabled`（AutoConnect/LAN 开关）<br>• **`+0x1AB8`**：`char[256]` 主机名字符串 | `[CODE_VERIFIED: CoopBridge.cpp:240-260,420-470]` |
| **`0x2215920`** | `void(*)(const char* ipv4)` | 原生启用本地专服地址命令（置 `root+0x1A4C = 1` 并写入 `+0x2EC` 与 `+0x1AB8`） | `[CODE_VERIFIED: CoopBridge.cpp:210-235,440-460]` |
| **`0x21E2E10 / 0x21E2E20 / 0x21E3470`** | Release 恢复三元组 | `SetEnabled(root, prev)`、`SetAddress(root, prevAddr)`、`SetHost(root, prevHost)`，主更新线程还原 | `[CODE_VERIFIED: CoopBridge.cpp:210-235,465-485]` |
| **`0x2078EA0` / `0x21E32E0` / `0x22776B0`** | `RootConfig` LAN 地址链 | `GetRootConfig()`、`SetRootLanAddress(cfg, buf)`、`FormatTransportAddr(addr24, buf, 256, 0)` | `[CODE_VERIFIED: CoopBridge.cpp:35-45,115-135]` |
| **`CoreLobby` LAN 虚表槽** | `0x641B310+0x20`（`vt 0x390E020`，经 `0x2079780` 取 `shared_ptr`） | • `vt+0x160`（`0x25C1C50`）：读 `+0x4C9 isLan`<br>• `vt+0x168`（`0x25C4280`）：写 `+0x4C9 isLan`<br>• `vt+0x178`（`0x25C44F0`）：写服务器名（32 B `ForgeStdWString` 经 `0x62A520` 赋值，堆串经 IAT `0x32837D0` 释放）<br>• `vt+0x188`（`0x25C44D0`）：写 `+0x4F0` 24 B `TransportAddr24`（`type=4`） | `[CODE_VERIFIED: CoopBridge.cpp:35-66,115-190; CoopCoreLobbyLan.h:6-11]` |

### 4.2 开启 / 释放状态机、异步入队确认与空大厅持续撤防（本仓已修复）
```text
[IPC 线程] Action 2 (Acquire) / Action 3 (Release) / Action 4 (Cancel)
   └─ CoopBridgeRequest 经 CoopBridgeQueue::submit 入队即返回 ERROR_SUCCESS (0) —— 【仅代表 Accepted】
      (Action 2 额外校验: port==1343, 严格单播 IPv4 != 0.0.0.0, generation 单调递增)
   │
   ▼ [Forge 主更新线程 ServiceCoopBridge() 每帧至多消费 1 条 queue 命令]
   ├─ Action 2 (Acquire):
   │   1. 核验 identityPermits + 三门控 (0x6418E90!=0 && 0x50B48C4==0 && root+0x1A44<=1) + hasValidCoreLobby
   │   2. ExecuteCoopEndpointAcquire: 调 0x2215920(ip) -> armCoreLobbyLan(isLan=1 + RootConfig + Addr24) -> 核验
   │   3. 成功置 activeEndpointOwned=1，失败完整回滚 -> 写结果入 events[64]
   │
   └─ Action 3 (Release):
       1. 核验 owner 一致 + 三门控；若遇 0x50B48C4!=0 或 root+0x1A44>1 返回 ERROR_NOT_READY
       2. 恢复 0x21E2E20 / 0x21E3470 / 0x21E2E10 并核验；若 coreLobbyLanArmed:
          └─ 调 ClearCoreLobbyLan (CoopCoreLobbyLan.h:6-11)：若 lobby == nullptr 返回 ERROR_NOT_READY（绝不误返成功！）
       3. CoopBridgeQueue::complete (CoopBridgeQueue.h:51-54)：对 Action 3 的 ERROR_NOT_READY / ERROR_RETRY 自动挂回 pendingRelease_ 持续每帧重试，直至观测 isLan == 0 才清 owned 并写入 events[64]
```

**三类典型边界与本仓落地保护（全部经源码证实）**：
1. **绝不把 IPC 入队 `0` 当生效**：`CoopBridgeRequest`（`CoopBridge.cpp` / `CoopBridgeQueue.h:16-33`）仅做入队即返 `ERROR_SUCCESS`，实际执行结果必须通过 Action 1 轮询 `events[64]` 中对应 `generation` 的 `error == 0 && enabled == 1`（或释放时 `enabled == 0`）确认 `[CODE_VERIFIED: native/forge_probe/coop/CoopBridgeQueue.h:16-77]`。
2. **过渡期与空大厅持续撤防自愈（V1 缺陷已修）**：历史 V1 在菜单重载无 `CoreLobby`（`lobby == nullptr`）时误返 `ERROR_SUCCESS` 丢弃撤防追踪；本仓 `ClearCoreLobbyLan`（`CoopCoreLobbyLan.h:6-11`）在 `!lobby` 时返回 **`ERROR_NOT_READY`**，并由 `CoopBridgeQueue::complete`（`CoopBridgeQueue.h:51-54`）保持 **`pendingRelease_`** 持续重试，直至新 `CoreLobby` 出现并确认 `isLan == 0` `[CODE_VERIFIED: native/forge_probe/coop/CoopCoreLobbyLan.h:6-11; CoopBridgeQueue.h:51-54; CoopBridge.cpp:166-178]`。
3. **切队 `CoopLanJoin` 撞 `isLan == 1` 自愈**：`PrepareCoreLobbyLanJoin`（`CoopCoreLobbyLan.h:14-18`）在检测到 `wasLan == true` 时，若有活跃 `GameSessionGrant` 直接返回 `ERROR_ALREADY_EXISTS` 拒绝对局切队；无活跃会话时主动调用 `CoopBridgeDisarmCoreLobbyLan()` 清理残留 `isLan` 并重采样 `[CODE_VERIFIED: native/forge_probe/coop/CoopCoreLobbyLan.h:14-18; CoopLanJoin.cpp:250-300]`。

---

自然完赛的托管回厅屏障在投递 `Action 3` 前有界等待客户端离开 `ClientInGame(3)`，避免在仿真运行时撤除 `CoopSimulationCompat`。主动退队和被踢仍需局中撤防，因此原生 `releaseEndpoint` 保留这些入口。 `[IDB_VERIFIED: V4 修复规格 §0、§3 Step 1]`

## 5. 游戏会话交接与 LAN 路由禁止违反清单（`FT-GS-*`）

| 编号 | 禁止行为（绝对红线） | 违背后果 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`FT-GS-01`** | 在无活跃 `CoopLobbyGrant` 且未预置 `Action 34` 的状态下推送含 `GameSessionGrainId` 的切局快照，或在 20s 宽限期内未上传 `Action 34` | 前者令 `HookListen` 透传 `originals[1]` 泄露微软公网；后者在 20s 超时后触发 `DispatchClose` 中断进图 | `[CODE_VERIFIED: CoopLobbyHooks.cpp:315-333; CoopLocalGameTransport.cpp:15,518-527]` |
| **`FT-GS-02`** | 在 `HookListen` 本地建槽失败后回退执行 `originals[1]`，或在活跃合作态允许 `/gameSession/` `Stop` 透传 `originals[2]` | 向官方 Waypoint 泄露本地虚拟 `GameSessionId`，导致 404/超时卡死或污染微软会话 | `[CODE_VERIFIED: CoopLobbyHooks.cpp:315-333,354-364]` |
| **`FT-GS-03`** | 在非 Forge 主更新线程调用 `HolderLease::Dispatch`/`Finish` 或 `GameTransport::Update`，或在 `~HolderLease()` 析构中调用 `DispatchClose` | 违反 `isCurrentUpdateThread` 强校验被拒或引发跨线程 UAF/崩溃 | `[CODE_VERIFIED: CoopGameConnectionHolders.cpp:96-108,129,154; CoopLocalGameTransport.cpp:492]` |
| **`FT-GS-04`** | 忽略 `closeHolder + 0x20` 与 `binding.owner + 0x24` 的 `epoch` 一致性校验，或误把 `messageHolder`（返回 `void`）的派发成功当成专服连上 | 向已过期的 `CoreGameSession` 代次投递状态导致引擎状态错乱，或误判玩家已进服 | `[CODE_VERIFIED: CoopGameConnectionHolders.h:8-9; CoopLocalGameTransport.cpp:129-148]` |
| **`FT-GS-05`** | 在 `CoopSessionDocumentBoundary` 中按正序读取 `std::tuple`（误把 `[0]` 当 `scid`），或本地完成回调后漏调 `std::function` `vt[4]` 析构并清零 `+0x38` | 三元组永不命中导致会话外泄微软，或泄漏/双删 `std::function` 捕获对象触发堆损坏 | `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:80-89,119-126]` |
| **`FT-GS-06`** | 在局末 `Action 34 Revoke` 时清空 `state.history[16]` 进程级历史环 | 引擎延迟发出的 `LeaveGameSessionDocument` 与 `HookStop(/gameSession/)` 泄露至微软公网 | `[CODE_VERIFIED: CoopGameSessionGrant.cpp:102-118,363-405; CoopLobbyHooks.cpp:358]` |
| **`FT-GS-07`** | 把 `CoopBridgeRequest(Action 2/3)` 返回 `0`（仅入队）当成 LAN 路由已生效/已释放，不轮询 `events[64]` 核验 `generation` 与 `error == 0` | 忽略主线程 `0x50B48C4 != 0` / `root+0x1A44 > 1` 拒收，造成连官方地址失败或 `isLan == 1` 残留锁死下次切队 | `[CODE_VERIFIED: CoopBridgeQueue.h:51-77; CoopCoreLobbyLan.h:6-18]` |
| **`FT-GS-08`** | 向 `Action 2 (Acquire)` 传入域名、非单播地址（如 `0.0.0.0`）或非 `1343` 端口，或在持有自建锁期间调用 `CoreLobby` / 回调 Holder | 前者直接被 `ipv4()`/`port != 1343` 拒收返回 `ERROR_INVALID_PARAMETER`；后者在原生同步重入时死锁 | `[CODE_VERIFIED: CoopBridge.cpp:104,203-210,480-520]` |
