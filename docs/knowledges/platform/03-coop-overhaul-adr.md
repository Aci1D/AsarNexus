# 03｜合作大厅与联机网络的设计决策

---

## 0. 核心工程决议

实机与全栈源码联合尸检证实：原工程（V1）在火力小队大厅与合作连接上暴露出的 **“邀请连不上、连上加不进、进队自动掉线、互看不见名牌、大厅进不去专服、退队无法重进”** 并非孤立 Bug，而是 **9 处 100% 确定性触发的代码缺陷** 与 **“四端各自捏造状态、靠 75ms 轮询拼手速”的分裂架构** 共同导致的系统性崩塌。

为此正式决定：
1. **彻底废弃原工程的合作大厅状态机、连接编排与自动公网探测逻辑**（不再迁移 `NexusSessionFsm`、`FireteamSwitchTransaction`、`HandoffCoordinator`、`NexusSessionSnapshotPublisher`、`HostRoomAuthority`、`HostDsCoordinator` 与 `PublicEndpointProbe`）。
2. **统一手动双端点网络模型**：取消 `PublicAuto`（STUN / HTTPS IP / UPnP），统一采用显式保存的 `CoopNetworkOptions(ListenAddress, ListenPort, AdvertisedTcpEndpoint, AdvertisedUdpEndpoint)`，公网直连、FRP、局域网与虚拟组网共用唯一协议链路。
3. **协同落地 Step 02 原生去自锁底座与 Step 04 启动器预备大厅 + 原生 `CoreLobby` 两段式控制面（均已落地）**：已拔除原生探针自设锁、异步入队假成功与 `Action 36` 单线程无限阻塞隐患（`CoopLanJoinQueue.h:46-65` 非阻塞化），建立“单一房间权威 + 启动器预备大厅（`TCP + 1343/udp` 真实双向连通体检、玩家列表可见、全员就绪后统一进入 Forge，不设第二套战役设置层）+ 房主游戏内原生配置 + 真实生效确认的四步交接”。

---

## 1. 历史 V1 七大故障现象的源码级根因账本（均已根治）

### 1.1 邀请链接无法连通（Unreachable Invite）
- **公网探测错置前端且静默吐私网废链接**（`MainWindow.CoopServer.cs:31-52`、`NetworkAdapterCatalog.cs:54`）：默认绑内网网卡，STUN 探测慢于点击或处于 CGNAT 时静默回退签发仅含 `192.168.x.x:1343` 的链接。
- **本机 `frpc` 回环与对外宣告互斥**（`MainWindow.CoopServer.cs:40`）：绑 `127.0.0.1` 供本机 `frpc` 穿透时，`adapter.IsLoopback == true` 直接短路跳过全部外部端点配置。
- **公网链接混入 RFC1918 私网 IP 污染**（`HostSeatLedger.cs:462`）：`BuildAdvertisedEndpoints` 追加本机 `192.168.x.x`，同网段远端玩家误连自家路由器超时。
- **TLS SNI 硬编码**（`PeerSessionChannel.cs:69-86`）：`TargetHost` 写死 `"asarnexus-coop-host"`，导致基于域名 SNI 路由的隧道网关握手失败。

### 1.2 邀请链接无法加入火力小队（100% 必败的切队参数反传与单线程无限等待风险）
- **【根因 #1】`Action 35` 与 `Action 36` 源/目标 Party GUID 传反**（`FireteamSwitchTransaction.cs:106, 116` vs `CoopLanJoin.cpp:304-322`）：
  1. `Action 35` 签发切队 `handle` 时传 `lobbyGuid = sourcePartyA`、`targetLobbyGuid = targetPartyB`；
  2. 第 116 行调用 `Action 36`（`CoopLanJoin`）时，C# 误将 `command.lobbyGuid` 传成 **`targetPartyB`**；
  3. C++ `CoopLanJoin.cpp:306-320` 核验 `before.lobbyGuid == command.lobbyGuid` 100% 恒返 `ERROR_NOT_READY` / `ERROR_REVISION_MISMATCH`。
- **【根因 #2】`Action 36` 无意义 IPv4 校验与 `INFINITE` 管道锁死隐患**（`CoopLanJoin.cpp:447, 496`）：底层 `CoreLobby vt+0x78` 根本不读 `command.address`，外层却强验 `!ipv4(command.address)`；且一旦进入 `Pending::Processing`，`CoopLanJoinRequest` 在单工作线程 `ProbePipeWorker` 上调用 `WaitForSingleObject(event, INFINITE)`，若遇 PLM 挂起或主线程异常卡顿将永久锁死探针管道。

### 1.3 房主看不到成员，成员也看不到房主（双端平行宇宙与乱序覆盖）
- **【根因 #3】房主滞留单人假小队**：因根因 #1，房主未能切入 `SharedPartyGuid`，停留在初始 `standbyPartyA` 消费临时 `new RoomService()` 捏造的单人假快照。
- **【根因 #4】客机落入无主空房**：`HostDsCoordinator.cs:74` 开局 `LeaderXuid = null`，`ServiceLobbyProjection.cs:88` 投影出 `FireteamLeader = null`，原生大厅 UI 处于残缺态。
- **【根因 #5】双路无版本门控导致旧快照覆盖新成员**（`NexusSessionFsm.cs:453, 471`）：`SubmitRequests` 回包与异步 `pendingPushes` 并发写 `Action 27`，未检查同一房间代次内的 `RoomRevision` 单调递增。

### 1.4 加入后几秒自动断联跳走（Nonce 自杀与单槽互踢）
- **【根因 #6】Nonce 变更触发原生订阅“自杀式断连”**（`NexusSessionFsm.cs:325` + `HostSeatLedger.cs:388` + `CoopLocalLobbyTransport.cpp:477` + `CoopLocalSubscription.cpp:386`）：服务端重绑递增 `nonce`，客户端上传后 C++ `SameStableGrantIdentity` 因 `key.nonce != current.nonce` 将活跃订阅移入 `retired_` 并调 `invokeCloseHolder_`，导致 Forge 立即销毁小队跳往随机 `Party C`。
- **【根因 #7】全局单槽 `pendingJoin` 互相挤占回 503**（`CoopLocalLobbySend.cpp:25, 378`）：全进程仅 1 个 `PendingJoinSlot`，原生重试即触发 `AbandonPendingJoin` 返回 `HTTP 503` 踢退客户端。

### 1.5 进入大厅后无法连接到专服（四重断链）
- **【根因 #8A】交接时序倒置，游戏连接订阅漏向微软公网**（`NexusSessionFsm.cs:471-479` + `CoopLobbyHooks.cpp:447`）：先调 `Action 27` 推入含 `GameSessionGrainId` 的 `Starting` 快照，后上传 `Action 34`，几毫秒内 `HookListen("/gameSession/...")` 因 `activeOwnsGameSession == false` 直发微软公网。
- **【根因 #8B】`Action 2` 异步入队假成功**（`CoopBridge.cpp:695` + `HandoffCoordinator.cs:84`）：`Action 2` 仅入队 `queue[16]` 即返 `0`（`Accepted`），C# 未确认主更新线程实际生效（`Applied`）便回发 `HandoffAck`。
- **【根因 #8C】FRP 域名进图裸调 `IPAddress.TryParse` 崩溃**（`HandoffCoordinator.cs:62`）。
- **【根因 #8D】专服 `DsProtocol` 4-IP 白名单误杀公网 CGNAT / NAT 回流 / FRP 玩家**（`HostDsCoordinator.cs:204`）：仅放行 TCP `ClientIp`，UDP 出口 IP 不一致时跳过 `12719 <-> 97230` 翻译。

### 1.6 退出队伍后无法再次加入（三重永久死锁）
- **【根因 #9A】`CoreLobby::isLan` 残留焊死重入**（`CoopLanJoin.cpp:323` + `CoopBridge.cpp:180, 482`）：退局时 `Action 3` 遇 `0x50B48C4 != 0` 失败或菜单重载 `active.lobby == nullptr` 提前清空撤防追踪，`CoreLobby` `lan (+0x4C9)` 残留 `1` 导致后续切队恒返 `ERROR_ALREADY_EXISTS`。
- **【根因 #9B】`retired_` 路由墓碑抛异常炸毁重入订阅**（`CoopLocalLobbyTransport.cpp:277` + `CoopLobbyHooks.cpp:442`）。
- **【根因 #9C】假退队与一次性邀请耗尽**：退队只断 TLS 未将原生 `CoreLobby` 迁出 `SharedPartyGuid`，且一次性邀请已标 `Consumed = true`。

---

## 2. 推翻重构的五大核心架构支柱

### 支柱一：手动双端点、启动器预备大厅（`TCP + 1343/udp` 双栈预检）与统一进入 Forge
1. **显式手动双端点 `CoopNetworkOptions`**：玩家明确配置 `ListenAddress / ListenPort`、`AdvertisedTcpEndpoint` 与 `AdvertisedUdpEndpoint`（两个宣告端点均显式保存，彻底废除自动探测与私网混装）；邀请链接仅含 `AdvertisedTcpEndpoint` 与 **256 位（32 字节 / 64 个十六进制字符）SHA-256 证书指纹**。
2. **启动器预备大厅（`Staging`）与零额外端口的 `1343/udp` 真实连通体检**：建房无需先盲开 `Halo5Forge.exe`（规避 UWP 后台挂起与 3 分钟后才暴露 UDP 不通），`RoomAuthorityActor` 直接在专服未启动期绑定本机 `1343/udp` 运行定长 48B HMAC 回显探针，让队友在启动器内秒级完成 `TCP` 控制通道与 `AdvertisedUdpEndpoint -> 1343/udp` 游戏通道双向实证、核对本地资源并在玩家信息列表看到全员状态；全员就绪后点击**【统一进入 Forge】**同步拉起游戏、经 `UserFacade` 槽 0 实名绑定真实 `XUID` 并成团汇入 `SharedPartyGuid`（房主先落位 `Slot 0`）。**启动器绝不加入第二套战役设置层，100% 保留房主在 Forge 游戏内选关、难度、骷髅头与开局的原生流程**。
3. **本机特权认证分离、恒定身份与非盲改补人边界**：绝不因 Socket 来自 `127.0.0.1` 认定为本机玩家；本机房主凭 `CurrentUserOnly` 本机 IPC `LocalBootstrapSecret` + 已登记存活 Forge 进程核验获得 `VerifiedLocalProcess`。同 `(RoomGeneration, Xuid)` 全周期保持恒定 `ClientActivationNonce`，客户端仅在同一 `(RoomId, RoomGeneration)` 作用域内执行 `RoomRevision` 单调门控。大厅等待期（`InForgeLobby` 未拉起专服且席位 `< 4`）允许迟到玩家验通 `TCP+UDP` 后汇入；专服对局期严格遵循 `DsPlatform.cpp` `FT-DS-05` `startupExpected` 冻结边界，支持原成员中途退局（Drop-Out）与重连，拒绝开局名单外新玩家局中空降。

### 支柱二：声明式小队切换与“真退队 + 默认可重入邀请”
1. `Action 35` 与 `Action 36` 严格统一传当前所在 `sourcePartyGuid`（仅 `Action 35.targetLobbyGuid` 填目标小队），移除 `address` IPv4 硬限制。
2. 玩家主动退队或被踢出时，先确认撤销游戏会话并释放端点（`CleanupCompleted`），再生成全新随机 `LocalStandbyPartyGuid` 驱动原生 `CoreLobby` 真正切离 `SharedPartyGuid`。
3. 邀请链接在当前房间有效期内默认允许退队重入，配房主一键刷新失效与踢人 `Xuid` 黑名单。

### 支柱三：基于真实完成确认的四步零泄漏交接（Zero-Leak Game Handoff）
1. 客户端经系统 DNS 解析并校验 `PrepareHandoff` 下发的 `AdvertisedUdpEndpoint`，按需拉起 `ClientUdpRelay`（`127.0.0.1:1343 <-> ResolvedIpv4:Port`）；
2. 上传 `Action 34` 预装 `GameSessionState` 授权并核验成功；
3. 下发 `Action 2` 入队，通过主更新线程执行完成事件**确认 `127.0.0.1:1343` 与 `isLan = 1` 实际生效（`Applied`）**，随后才回发 `HandoffAck(Ok: true)`；
4. 房主集齐在线成员 `HandoffAck` 后，**最后一步**广播带 `GameSessionGrainId` 的 `Action 27` `Starting` 快照，确保零公网泄漏。

### 支柱四：沿用 V1 `DSC1 / DPA1` ABI 的专服会话级单播翻译
- 保持 V1 既有 64B/80B `DSC1` 与 96B `DPA1 v4` 二进制结构不变（**不引入新 `modeFlags`**），默认启用 `ASARNEXUS_DS_PROTOCOL_ANY_UNICAST=1`：在活跃 `DsReadyTicket` 会话期（`Lifecycle in [13, 16]` 且 `GSG + GameId16` 匹配）对合法单播 UDP 执行 `12719 <-> 97230` 翻译，由专服 `DPA1` 冻结 `MatchId + XUID Roster` 把关准入（并在实机阶段补齐 `0x221A140` 非授权 XUID 负例核验）。

### 支柱五：无自锁、零无限阻塞的原生探针底座
- **消除 `Action 36` 无限等待（已落地）**：`CoopLanJoinQueue.h:46-65` 已移除 `ProbePipeWorker` 单线程 `WaitForSingleObject(..., INFINITE)`，改为非阻塞返回 `ERROR_IO_PENDING`；`CoopCoreLobbyLan.h:14-18` 入口自动清理无活跃会话残留的 `before.lan != 0`。
- **保持 `CoopBridge` `Action 2/3/4` 非阻塞队列（已落地）**：通过主线程执行事件确认完成；`ClearCoreLobbyLan`（`CoopCoreLobbyLan.h:6-11`）在空大厅时返 `ERROR_NOT_READY`，`CoopBridgeQueue.h:51-54` 保持 `pendingRelease_` 每帧重试直至 `isLan == 0`。
- `CoopLocalSubscription.cpp:375-380` 存活键仅认 `(xuid, identityRevision, SameGrantParty)`；`CoopLocalLobbyTransport.cpp:253-260` 仅对 `active_` 去重；`CoopLocalLobbySend.cpp:31` 使用 4 槽 `pendingJoins`；`GameTransport` 保持活跃合作态 20s Pending 拦截窗。
