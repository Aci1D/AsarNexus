# 02｜`ServiceLink` 虚表拦截界面、异步响应任务与全量 URI 路由契约

> 定位：拆解 `ServiceLink_Release_UWP.dll` 唯一网络边界的虚表 ABI、出站 `Message` 包装器、入站 `Response`/`Stream`/`TaskPair` 原生构造、订阅回调 Holder 以及全量 URI 路由与官方透传规则。

---

## 1. `ServiceLink` Dispatcher 唯一拦截边界

所属模块：`ServiceLink_Release_UWP.dll`（`TimeDateStamp = 0x5A9E5085`，`SizeOfImage = 0xB04000`，`EntryPoint = 0x185BF0`）`[CODE_VERIFIED: native/include/ImageProfiles.h:15,21; CoopLobbyHooks.cpp:370-374]`。

### 1.1 Dispatcher 虚表三槽与 `Uri` 访问器 ABI
虚表基址：`ServiceLink + 0x1D54A0`（仅替换 `+0x58`、`+0x60`、`+0x68` 三个指针槽，安装前须原子核验原始目标并 `PinModuleFor` 双模块防卸载）`[CODE_VERIFIED: CoopLobbyHooks.cpp:20-26,370-405]`：

| 虚表偏移 / RVA | 原始目标 RVA | 精确 x64 原型与返回约定 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| `+0x58` (`Send`) | `0xC8EB0` | `void* (__fastcall*)(void* self, void* out, unsigned method, unsigned user, const void* uri, const void* queue)`<br>返回 `RAX == out`（`out` 为未构造 `shared_ptr<OutboundMessage>` 输出对） | `[CODE_VERIFIED: CoopLobbyHooks.cpp:21-23,277-284]` |
| `+0x60` (`Listen`) | `0xC9710` | `void* (__fastcall*)(void* self, void* out, unsigned method, unsigned user, const void* uri, const void* msgHolder, const void* closeHolder, const void* queue)`<br>返回 `RAX == out`（`out` 为未构造 `pplx::task<uint32_t>` 16B 所有权对） | `[CODE_VERIFIED: CoopLobbyHooks.cpp:21-24,285-333]` |
| `+0x68` (`Stop`) | `0xC9E90` | `bool (__fastcall*)(void* self, unsigned method, unsigned user, const void* uri)` | `[CODE_VERIFIED: CoopLobbyHooks.cpp:21-25,334-365]` |
| `Uri::GetPath` | `0xED610` | `const char* (__fastcall*)(const void* uri)` — 优先读取路径；若为空或 `"/"` 回退 `GetAmqpLink` | `[CODE_VERIFIED: CoopLobbyHooks.cpp:139-147,388-395]` |
| `Uri::GetHost` | `0xED5E0` | `const char* (__fastcall*)(const void* uri)` — 返回主机名（大小写不敏感） | `[CODE_VERIFIED: CoopLobbyHooks.cpp:388-395]` |
| `Uri::GetAmqpLink` | `0xED590` | `const char* (__fastcall*)(const void* uri)` — AMQP/WebSocket 订阅主题路径回退 | `[CODE_VERIFIED: CoopLobbyHooks.cpp:141-145,388-395]` |
| `Uri::GetQuery` | `0xED640` | `const char* (__fastcall*)(const void* uri)` — Waypoint `OnlineUriDirectory` 将 Query 从 `GetPath` 剥离至此（`RegisterJoinLobbyHandle` / `JoinLobby` 实机常带 Query） | `[CODE_VERIFIED: CoopLobbyHooks.cpp:150-170,388-395; CoopLocalLobbySend.cpp:211-216]` |

### 1.2 异常穿透与线程重入规则
- `HookSend`、`HookListen` **严禁声明 `noexcept`**：原始引擎在认证/构造失败时可能抛出 C++ 异常，必须允许其沿调用栈自然穿透回 Forge 调用方 `[CODE_VERIFIED: CoopLobbyHooks.cpp:277,285]`。
- 安装/卸载虚表三槽仅允许在**主更新线程 `ServiceCoopLobbyHooks()`** 执行；`HookSend`/`HookListen`/`HookStop` 本身可由任意 `ServiceLink` 工作线程并发重入 `[CODE_VERIFIED: CoopLobbyHooks.cpp:456-485]`。

---

## 2. 出站 `Send` 包装器（`Message` / `Control`）与 `BondBlob` ABI

`Dispatcher::Send` 返回后，`out` 中写入的是一个 16B `shared_ptr<OutboundMessage>`（`{ raw, control }`），`raw` 指向带有 **19 槽虚表（`+0x00 .. +0x90`）** 的出站消息对象 `[CODE_VERIFIED: CoopLobbyOutbound.cpp:11-40,145-169]`：

| 虚表槽位 | 索引 | 原型与 Forge 调用顺序 | 源码锚点 |
| :--- | :---: | :--- | :--- |
| **`+0x58`** (`SetBody`) | `11` | `void (__fastcall*)(void* self, const BondBlob* blob)`<br>`BondBlob` 固定 **`32 B`**：`+0x00/+0x08` sharedOwner、`+0x10 void* data`、`+0x18 uint32 size`（前 16B 非正文） | `[CODE_VERIFIED: CoopLobbyOutbound.cpp:13,47-56,161,171]` |
| **`+0x80`** (`SetContentType`) | `16` | `void (__fastcall*)(void* self, const char* ct)` — Bond 请求恒为 `"application/x-bond-compact-binary"` | `[CODE_VERIFIED: CoopLobbyOutbound.cpp:14,166,192; CoopLobbyOutbound.h:16]` |
| **`+0x88`** (`SetTypeName`) | `17` | `void (__fastcall*)(void* self, const char* typeName)` — 格式为 `i343.NetProtocol.LobbyService.<Name>` 或 `i343::NetProtocol::LobbyService::<Name>` | `[CODE_VERIFIED: CoopLobbyOutbound.cpp:15,167,214; CoopLobbyOutbound.h:18-28]` |
| **`+0x18`** (`Execute`) | `3` | `void* (__fastcall*)(void* self, void* taskOutput)` — 最终派发点；收到未构造的 `taskOutput` 并返回 `taskOutput` | `[CODE_VERIFIED: CoopLobbyOutbound.cpp:12,153,278]` |
| 其余 15 个槽位 | `0..2, 4..10, 12..15, 18` | 通过汇编桩（`CoopLobbyOutboundForward.asm`）保护 `rdx/r8/r9/xmm0..xmm5` 与栈参后直接 `jmp` 尾转发给原生对象 | `[CODE_VERIFIED: CoopLobbyOutboundForward.asm:1-66]` |

- **权威不可回退语义（`AuthorizationBlockNativeFallback`）**：一旦请求跨过本地大厅接管边界，即便租约在 `SetBody` 与 `Execute` 之间过期或格式异常，本地必须构造有效本地 `503` `TaskPair` 返回，**严禁回退调用 `nativeExecute` 把伪造/局域请求泄露给微软公网服务** `[CODE_VERIFIED: CoopLobbyOutbound.h:90; CoopLobbyOutbound.cpp:285-315]`。
- **不污染 `taskOutput` 原则**：`Execute` 的 `taskOutput` 是未构造输出槽；若本地 Responder 失败或抛异常，绝不可留半构造的 `TaskPair`，必须仅在全部验证通过后一次性 `memcpy` 移交所有权 `[CODE_VERIFIED: CoopLobbyOutbound.h:135-163; CoopLocalLobbySend.cpp:365-424]`。

---

## 3. 入站响应、异步 Task 与推送订阅原生构造 ABI

### 3.1 Forge `pplx::task_options` 与 `TaskPair` 工厂（绝不跨模块混用）
| 工厂函数 | 模块 + RVA | 原型与所有权转移契约 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| `TaskOptions::GetScheduler` / `Init` / `Destroy` | `Halo5Forge.exe` `0x10DF090` / `0x65D8B0` / `0x65F130` | 构造 Forge 自有 `0x58` 字节 `task_options`；`Init` 消费移动语义 scheduler 引用，析构前不得重复释放 | `[CODE_VERIFIED: CoopNativeTaskOptions.cpp:25-67]` |
| `CreateCompletedResponseTask` | `Halo5Forge.exe + 0x741260` | `void* (*)(void* outTask, SharedPtrPair* responsePair, const void* taskOptions)` — **消费** `responsePair`（调用前清零本地 `shared_ptr` 防双删） | `[CODE_VERIFIED: CoopLocalResponse.cpp:17,774-789]` |
| `CreatePendingEvent` / `CopyScheduler` / `CopyCancellation` / `CreatePendingTask` / `CompleteEvent` | `Halo5Forge.exe` `0x741100` / `0x664AC0` / `0x664A90` / `0x740FB0` / `0x744E20` | 构造挂起的 `202 Pending` 响应任务；`0x740FB0` 消费事件拷贝并销毁 `optionsCopy`，保留一份强引用在 `outEventPair` 中供更新线程稍后调 `0x744E20` 完成（消费 `responsePair`） | `[CODE_VERIFIED: CoopLocalResponse.cpp:18-24,625-680]` |
| `CreateSuccessTask` (`Listen` 返回值) | `ServiceLink + 0x226B0` | `void* (*)(void* outTask, uint32_t result /*0*/, const void* options)` | `[CODE_VERIFIED: CoopLocalSubscription.cpp:12,248-257]` |
| `CreateSizeTask` (`ReadBody`/`ReadAsync` 返回值) | `ServiceLink + 0x227E0` | `void* (*)(void* outTask, uint64_t bytesRead, const void* options)` | `[CODE_VERIFIED: CoopLocalPushMessage.cpp:9,138; CoopLocalResponse.cpp:25]` |
| `SharedOwnerReset` | `ServiceLink + 0x72BD0` | `void (*)(TransportMessage* owner, void* obj, void* ctrl)` — 安全释放部分构造的 `ServiceLink` 任务对 | `[CODE_VERIFIED: CoopLocalSubscription.cpp:20,271; CoopLocalPushMessage.cpp:10]` |

### 3.2 `CoopInboundResponseAbi`（17 槽）与 `ServiceLinkException`
- `ServiceLink + 0x1CF160` 声明 **17 个连续虚表槽（`+0x00 .. +0x80`），无虚析构函数**（由 `shared_ptr` 控制块按具体类型销毁）；核心槽位包括：`+0x00 Success()`、`+0x08 Error()`、`+0x10 StatusMessage(out64)`、`+0x28 RequestState()`、`+0x30 HttpStatus()`、`+0x40 HeaderLookup`、`+0x48 ContentType`、`+0x50 CopyTimeInfo(24B)`、`+0x58 BodySize()`、`+0x78 CopyStream`（流对象 `+0xA0 ReadAsync`）`[CODE_VERIFIED: CoopLocalResponse.cpp:91-155]`。
- **错误响应异常构造（`ServiceLinkException`）**：当 `+0x08 Error()` 为 `true`（如 HTTP `503`），Forge 在栈上分配 **`0x40` 字节** 传入 `+0x10` 并直接 `throw` 为 `i343::ServiceLink::ServiceLinkException`（Forge RVA `0x25B4600` 族）；该对象必须由 `ServiceLink + 0x23DB0` 构造，以确保 `+0x18 std::string` 消息属于 `ServiceLink` 自身分配器 `[CODE_VERIFIED: CoopLocalResponse.h:42-52; CoopLocalResponse.cpp:29-31,191-210]`。
- **Hopper 缓存时钟契约**：HTTP `Cache-Control` 单独写入不足以填充 Forge 下载对象的 `TimedExpiryEntity`，必须同步填充 `+0x50` 的 **`24B CoopLocalResponseTimeInfo`**（`mode=2, cacheable=1, adjustedTick, expiry`），且 `ticks` 必须通过 `ServiceLink + 0x1BA2F8` 导入的 `MSVCP140_APP.dll!_Xtime_get_ticks` 读取（100 ns 单位）`[CODE_VERIFIED: CoopLocalResponse.h:13-26; CoopLocalResponse.cpp:702-724; CoopLocalLobbySend.cpp:166-184]`。

### 3.3 推送消息与订阅回调 Holder ABI
- **推送消息对象（`CoopLocalPushMessage`）**：`8` 槽虚表，仅实现 **`+0x28 GetBodyLength`** 与 **`+0x38 ReadBody(outTask, dest, count)`**（内部调 `ServiceLink + 0x227E0` 返回已读字节数的 `pplx::task<size_t>`）`[CODE_VERIFIED: CoopLocalPushMessage.cpp:47-63]`。
- **大厅订阅回调 Holder（`64B`）与队列验证**：
  - `messageHolder` 虚表：`Halo5Forge.exe + 0x390F150`（`Copy = 0x25CC5E0`、`Call = 0x25CE350` 返回 `unsigned char`、`Delete = 0x25CD1E0`）；
  - `closeHolder` 虚表：`Halo5Forge.exe + 0x390F180`（`Copy = 0x25CCB50`、`Call = 0x25CE9E0` 返回 `void`、`Delete = 0x25CDE10`）；
  - 目标队列必须精确匹配 **`Halo5Forge.exe + 0x50B46C8`**（`NetworkLobbyConnectionQueue`，虚表 `0x33242D8`、名指针 `0x331B710`、名表 `0x46C6AC0`）`[CODE_VERIFIED: CoopLocalSubscription.cpp:13-24,183-218,354-368]`。

---

## 4. 全量 URI 路由裁决矩阵（接管边界 vs 官方透传白名单）

`ServiceLink` 拦截的**唯一主机白名单**为 `lobby.svc.halowaypoint.com` 与 `lobbies.svc.halowaypoint.com`（大小写不敏感）`[CODE_VERIFIED: CoopLobbyRoute.h:140-143]`。

| 类别 | Host / Path / Method 模式 | 拦截动作与本地应答语义 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **切队 JoinHandle 注册** | `lobby(ies).svc...`<br>`PUT(2)/DELETE?(3)` `/h5pc/handles/{32hex}/players/xuid(N)` 或 `/h5pc/lobby(ies)/players/xuid(N)/handles/{32hex}`（无 body，可带 Query） | **本地接管**：匹配单次 `Action 35` 凭据且 XUID 一致 → 回 `200` + `RegisterJoinLobbyHandleResponse { f1: targetLobbyGuid }`；其余形态/过期一律回本地 **`503`**（绝不外发公网） | `[CODE_VERIFIED: CoopLobbyRoute.h:221-258,337-365; CoopLocalLobbySend.cpp:205-256]` |
| **本地 Hopper 定义下载** | `lobby(ies).svc...`<br>`GET(0)` 或 `Send(1)` `/h5pc/lobbies/{partyGuid}/hoppers/123de4a1-4132-4aef-9ff5-b9a539b0510a`（**严禁含 Query/`%`/`#`/`{}`**） | **本地接管**：回 `200` + 固定 **`208 B`** Bond 载荷 + `ETag` + `Cache-Control` + `24B TimeInfo`；其他 Hopper ID 或带 Query 须透传原生 | `[CODE_VERIFIED: CoopLobbyRoute.h:162-186; CoopHopperContent.h:1-34; CoopLobbyHooks.cpp:192]` |
| **大厅加入（`JoinLobbyRequest`）** | `lobby(ies).svc...`<br>`method == 2` `/h5pc/lobbies/{party}/players/...` 或 `.../join`，`typeName == JoinLobbyRequest` | **本地接管并入邮箱（`kind=1`）**：若该 Party 已有活跃授权 → 立即回 `200` + `JoinLobbyResponse { f0:0, f1:nonce }`；若授权尚未到达（切队竞态窗）→ 回 **`202 Pending`** 挂入 4 槽 `pendingJoins`（按 `partyGuid` 复用，最长 20s 等授权到达后完成 `200`，超时回 `503`） | `[CODE_VERIFIED: CoopLobbyRoute.h:89-96; CoopLocalLobbySend.cpp:31,340-427]` |
| **早期名单上报（`PartyRosterUpdateRequest`）** | `lobby(ies).svc...`<br>`method == 2` `/h5pc/lobbies/{party}/...`，`typeName == PartyRosterUpdateRequest` | **本地接管并入邮箱（`kind=2`）**：即使尚未持有该 Party 的 `leaseId`（`leaseId == 0`），也必须回 **`200` 空体**（避免切队初期触发 Forge 报错） | `[CODE_VERIFIED: CoopLocalLobbySend.cpp:283,312-338]` |
| **大厅控制命令（30 种列表，含 `PartyRosterUpdateRequest` 之外 29 种）** | `lobby(ies).svc...`<br>`method == 2` `/h5pc/lobbies/{party}/...`，`typeName` 属 `IsLobbyCommandTypeName`（`InitializeLobby`、`UpdateCampaignUi`、`StartCampaign`、`LeaveLobby`、`KickMemberFromFireteam` 等） | **本地接管并入邮箱（`kind=2`）**：验证正文非空与有效租约后回 `200` 空体，由托管房主消费邮箱更新房间状态并推新快照 | `[CODE_VERIFIED: CoopLobbyOutbound.h:38-73; CoopLocalLobbySend.cpp:280-303,365-400]` |
| **大厅状态推送（`Listen`/`Stop`）** | `lobby(ies).svc...`<br>`method == 2` `/(h5pc/)?lobb(y\|ies)/{party}...` | **本地接管**：创建本地 `Subscription`（若授权未到允许 20s Pending 宽限期），经 `messageHolder` 投递 `LobbySessionParameters`；`Stop` 仅退订本地，绝不发往微软 | `[CODE_VERIFIED: CoopLobbyHooks.cpp:285-314,340-353; CoopLocalLobbyTransport.cpp:295-350]` |
| **游戏会话推送（`Listen`/`Stop`）** | `lobby(ies).svc...`<br>`method == 2` `/h5pc/(gamesession(s)?\|session(s)?)/{gameId}`（无 Query/`{}`） | **本地接管**（详见 `04-gamesession-lan-handoff.md`）：本地合作态下投递 `GameSessionState`，`Stop` 绝不发往微软 | `[CODE_VERIFIED: CoopLobbyRoute.h:263-286; CoopLobbyHooks.cpp:315-333,354-364]` |
| **官方必透传流量白名单** | • `settings.svc.halowaypoint.com`（`/settings/h5pc/*`、`/spartan-token`、`/users/me/spartan-token`）<br>• `profile.svc.halowaypoint.com`（`/h5pc/profiles/batch`、`/h5pc/profiles/*`）<br>• 非 `lobby(ies).svc` 域名、未接管 Hopper、非合作模式 | **100% 原样透传微软官方服务**（绝不 WrapSend、绝不拦截 Listen/Stop） | `[CODE_VERIFIED: CoopLobbyRoute.h:131-155,288-323]` |

---

## 5. `ServiceLink` 边界禁止违反清单（`FT-SL-*`）

| 编号 | 禁止行为（绝对红线） | 违背后果 | 锚点 |
| :--- | :--- | :--- | :--- |
| **`FT-SL-01`** | 拦截或修改 `settings.svc.halowaypoint.com`（配置/Spartan Token）或 `profile.svc.halowaypoint.com` 流量 | Xbox 认证与资料加载失败，触发登录死锁或“设定档读取错误” | `[CODE_VERIFIED: CoopLobbyRoute.h:145-155,288-323]` |
| **`FT-SL-02`** | 让带有 `AuthorizationBlockNativeFallback` 的本地大厅/JoinHandle 请求在校验失败后回退执行 `nativeExecute` | 本地虚拟 Party/Handle 外泄至微软 Waypoint 公网并返回异常状态 | `[CODE_VERIFIED: CoopLobbyOutbound.h:90; CoopLocalLobbySend.cpp:208]` |
| **`FT-SL-03`** | 给 `HookSend` 或 `HookListen` 加上 `noexcept` | 阻断引擎原生 C++ 异常传播直接触发 `std::terminate` 进程闪退 | `[CODE_VERIFIED: CoopLobbyHooks.cpp:277,285]` |
| **`FT-SL-04`** | 跨模块混用 `Halo5Forge.exe` 与 `ServiceLink_Release_UWP.dll` 的 `pplx` 分配器，或自行构造 `ServiceLinkException` 而不调 `ServiceLink + 0x23DB0` | 跨 CRT 释放引发堆破坏（0xC0000374） | `[CODE_VERIFIED: CoopLocalResponse.h:42-52; CoopLocalResponse.cpp:191-210]` |
| **`FT-SL-05`** | 在 `Hopper GET` 应答中只写 HTTP `Cache-Control` 而不填 `24B TimeInfo`（或不用 `ServiceLink + 0x1BA2F8` 时钟） | Forge 下载对象缓存失效或永不过期，导致服务缓存初始化异常 | `[CODE_VERIFIED: CoopLocalResponse.h:13-26; CoopLocalLobbySend.cpp:166-184]` |
| **`FT-SL-06`** | 丢弃带 Query 参数的 `JoinLobbyRequest` 或 `RegisterJoinLobbyHandle` 请求 | Waypoint `OnlineUriDirectory` 实机会附加 Query 参数，一刀切拒绝会导致实机 100% 切队/加入失败 | `[CODE_VERIFIED: CoopLocalLobbySend.cpp:211-216; CoopLobbyHooks.cpp:150-170]` |
| **`FT-SL-07`** | 在校验通过前提前写入 `taskOutput`，或构造了未清理的半完成 `TaskPair` 后再回退原函数 | 双重构造/泄漏或调用方解引用非法控制块崩溃 | `[CODE_VERIFIED: CoopLocalSubscription.cpp:542-569; CoopLocalLobbySend.cpp:365-424]` |
| **`FT-SL-08`** | 在 `ServiceLink` 回调线程内直接做跨进程命名管道阻塞 I/O | 卡死 Forge 网络工作池导致整个游戏大厅/服务心跳超时断联 | `[CODE_VERIFIED: CoopLobbyHooks.cpp:456-485; CoopLobbyRequestMailbox.cpp:39-54]` |
