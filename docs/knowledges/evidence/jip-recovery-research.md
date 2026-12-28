# 证据：原生战役复入（JIP）机制调查（2026-12-06）

> **证据附录**：原始取证记录，按原文保留；其中的日期、基线提交和候选包均为当时的值。已沉淀的结论见 [`docs/knowledges/`](../INDEX.md) 各主题页，以主题页为准。

2026-12-06（Asia/Taipei） · Revived 源码基线 `5d3d84e3055f`

## 1. 工程裁决

**原生能力部分保留。** PC Forge 与 LocalDS 保留了专服加入、原生 Peer/Player 分配、在运行世界中为 Peer 建立仿真视图、实体复制，以及同标识仿真玩家的离开和恢复分支。现有 Revived 对普通队员保留原席位和冻结名单，但冷启动的 Forge 没有完整的局中重新入队与交接路径。开局者进程退出还会使 Host 主动清理当前 LocalDS。当前证据支持开展原名单单席位复入验证，尚不足以承诺同一战役世界中的角色自动恢复。

范围限定为 Launcher、Agent、Host 和 LocalDS 存活，至少一名队友继续游玩，崩溃玩家以原 XUID 拉起新 Forge。本轮只做静态调查。下文 `[IDB_VERIFIED]` 为匹配样本中的反编译及交叉引用，`[CODE_VERIFIED]` 为当前仓库源码，`[UNVERIFIED]` 为尚未证实的跨端条件。历史实机仅供定位，2026-12-02 的复入验收覆盖合作大厅。调查期间出现了独立的 Agent 工作树编辑，复核后确认局中入队门、准备包相位门及 Host 的重发范围仍在。

| 核心问题 | 裁决 |
| --- | --- |
| 1. DS 保留世界并接受原玩家 | 普通队员解绑后，其他原参战进程有效时 Host 可保留 DS。原生 `HostInGame` 的零 Peer 分支与一般报错仍能结束世界。新连接可进入有条件的原生准入链，同 XUID 在运行战役获准仍待实机。 |
| 2. 新 Forge 直接沿现有交接进局 | 当前代码没有该闭环。现有 Relay、Action 34 和 Action 2 可以作为复入的运输基础。冷进程的原生 CoreLobby 跟随、配置与首次局中快照消费仍需验证。 |
| 3. 世界同步与角色重新接管 | PC 两端保留仿真视图、实体复制和仿真玩家重入。旧角色的 AI 接管、回交，以及恢复输入的整条战役路径待证。 |
| 4. 身份与索引关系 | 冻结资格以 XUID 判定。UDP 地址和 Peer 键定位网络 Peer。PlayerIdentifier、PeerIndex、InputIndex、Sequence 属于成员记录。仿真恢复另比对仿真索引、标识和离开位。 |
| 5. 开局者与普通队员 | 已证差异在 Host 停服和任务更新策略。Forge 专服发起及 DS 加入链所见门控未按 Revived 的开局者席位分支。原生战役主角、输入槽与开局者是不同身份域。 |
| 6. 换关期间复入 | 可复用已应用的 `CurrentMission`、`MissionGeneration` 与对应的 `GameSessionState`。进行中的换代需要等待原生应用和新世界就绪，再为新进程取同一快照，跨换代的冷进程消费待证。 |
| 7. 最小实现边界 | 先验证普通队员的稳定关卡复入。必要变更集中于 Host 的逐席交接、Agent 的进程代次与冷启、启动入口的原席限制。是否需要改 Forge 或 LocalDS 以实际首个失败的原生条件裁决。 |

## 2. 取证样本

复制既有 Forge、DS 的 `.i64` 至本仓 `artifacts/tmp/` 下的独立目录。使用本机 IDA Pro idalib，以 `run_auto_analysis=False` 打开，无保存关闭。将交叉引用的 EA 减对应 image base。下文原生地址均为所属模块 RVA，`object+N` 为对象字段偏移。

| 模块 | IDB image base | AMD64 PE32+ TimeDateStamp / SizeOfImage | PE 与 IDB 输入的相同 SHA-256 |
| --- | --- | --- | --- |
| Forge 12719 | `0x7FF763100000` | `0x5A9E5422 / 0x0751A000` | `D4CBAF4D675E3CF61A215944C8E75F60AFB1313FA71632C2C607C2AA33F1EE61` |
| LocalDS 97230 | `0x140000000` | `0x5A965B9D / 0x07DB4000` | `A45424D600E1FC5A9FF83638AC1F15C940170B8FF5CAF4E5F94B353BE0904703` |

Forge 使用已有运行镜像样本，DS 使用现存 Standalone payload 交叉校验。旧版工程的只读研究以 LocalDS native baseline 的 R066/R068/R074 及 R250 成员表报告定位队列、准入和成员观察入口，关键地址在上述两份副本重新核对。三端参考模型仅用于区分状态域和识别既有调用，Xbox 行为未作为 PC 实现证据。[指纹库](../engine/00-binary-fingerprints-and-abi.md) · [三端原生参考](campaign-reference-behavior-model.md)

## 3. Forge 原生消费与冷启动边界

| 环节 | 证据和分支 |
| --- | --- |
| CoreLobby 接受房态 | `[IDB_VERIFIED]` `0x27D54D0` 在 `0x27D594B` 调 `0x27D3770`，消费前后大厅开始状态、当前活动和本地会话等信息，另有 `0x27D2CE0` 处理 GameId 漂移。普通开局由大厅的 `Starting/InGame`、有效 GrainId、玩家 `SessionType=Game` 与有效 CoreLobby 共同驱动。冷进程原生房态此前可能为空，激活时的首拍消费和玩家条目是独立条件。 |
| GameSession 订阅 | `[IDB_VERIFIED]` `0x25ED1C0`（虚表引用 `0x39148B0`）保存 GameId 至对象 `+572`。Listen 的 `0x25EC650` 增加 owner `+36` epoch 并调用 Dispatcher `vt+0x60`。消息 `0x25EFF30 → 0x25EC3A0` 提升弱引用并比较 GameId，随后由 `0x27E4890` 按类型解码入 `0x27E4380`。游戏快照准入还验 `+1050==0` 与 `+1224==0 或等于 doc+168`。 |
| 任务准备与引用 | `[IDB_VERIFIED]` `0x27E4380` 保存 stage 到 `+620`、会话引用到 `+624`，可触发 `vt+296` 的文档操作。其调用 `0x27E1F10`，后者在 stage `7`、引用和 MatchSettings 有效、活动 `3/5`、本地谓词通过时才走 `vt+304` 的预备链。stage `3` 可被消费，单凭它不会走此分支。`[CODE_VERIFIED]` 现有 LAN 首局和换关的 Action 34 正文由 `BuildGameSessionStateBytes` 构造，外层 stage 为 `3`，内层 host state 是另一枚举。正常 LAN 开局已有别的预备来源，冷启局中是否也能走通该路径待证。 |
| 专服端点 | `[IDB_VERIFIED]` `0x256D910` 在内部 `+88==2` 时于 `0x256DB67` 调 `0x256D4C0`。重试受 `+92` 与原生时钟限频。端点虚调用 `vt+0xD8` 落到 `0x27E3280`，`0x256D5D2` 后依次检查 pending 与 AL。成功经 `0x256D5FC → 0x220EA40 → 0x24EFF10` 提交网络加入，`0x256D601` 是调用后的挂点。Action 2 通过原生 `0x2215920` 在允许条件下写本地端点，并校验 CoreLobby LAN 路由。 |
| 已进入游戏的判据 | `[IDB_VERIFIED]` Forge 的 `ClientPreGame → ClientStarting → ClientInGame` 是本地状态迁移，`0x21E4E20` 为生命周期入口锚。端点成功与 UDP 发起只覆盖加入前半程。必须继续看 DS 原生成员、仿真视图、游戏内玩家/单位与输入。 |

`LobbyActivationNonce` 是席位各自稳定的大厅 nonce。GameSession 外层 nonce 属于游戏快照，现有构造器为 `1`。holder epoch 与 Action 34 lease/revision 分别约束新进程内的订阅和传输对象。复用房间的身份和值时仍须创建新进程的 CoreLobby 上下文、holder 和租约。Action 37 的本地文档隔离回调保留真实返回语义，文档操作与 LAN/UDP 加入分别观察。[会话交接与 IAT 契约](../engine/04-gamesession-lan-handoff.md) · [身份与冷启](../engine/01-identity-profile-startup.md) · [CoreLobby](../engine/03-corelobby-fireteam.md)

## 4. LocalDS 准入、旧成员与世界

### 4.1 准入调用链

1. `[IDB_VERIFIED]` `0x2506EF0` 的版本检查通过后，于 `0x2506F51` 调 `0x2818F50`。后者再查 build range / 类型，于 `0x281907A` 通过宿主 `vt+0x160`（表项 `0x3BFBA10 → 0x221A140`）提交解码外层请求 `+56` 的 XUID。`0x2219960` 检查 GameId 和会话对象；谓词为真时执行 XUID 树和限制检查，谓词为假时该虚调用返回通过。缺少资格可暂排队，超时原因 `20`。心跳名单的生产者是 `0x221ACB0`。DS 协议版本映射只解决运输兼容。
2. `[IDB_VERIFIED]` XUID 调用通过后，`0x28190C4 → 0x21393E0` 将解码请求放进 join queue，检查拒绝字段、队列容量和 join attempt 去重。实际分配的 xref 是 `0x24CFA30 → 0x24CF780 → 0x24CF96B → 0x213E550`。消费要求网络会话状态 `4..7`、dedicated 标记、非阻塞状态（`0x213A110` 读 `session+2660912`）；会话拒绝码 / 容量字段在 `session+2660904` 起。此状态枚举独立于 `0x6A6A948` 的 lifecycle `14`。
3. `[IDB_VERIFIED]` `0x213E550` 用 `0x21A46C0 → 0x24CA060` 按源地址找 Peer，用 `0x21A2BA0 → 0x24CA030` 按请求 Peer 键找记录。两项命中不一致，或二者一致但对应仍存在的旧 Peer，均在当前 join accept 走原因 `6`。地址比较包括 16 B IP 与 2 B 端口；`0x2503190` 独立比较完整 24 B 地址、管理 64 槽运输状态。Relay 新建远端 UDP socket 时绑定端口 `0`，应记录 DS 实际看到的源端口。源端口变更无法改变 XUID 或消除标识冲突。
4. `[IDB_VERIFIED]` `0x213BC30 → 0x213BDE0` 检查 dedicated、输入标识、槽位、容量、已有 PlayerIdentifier 的 Peer 所有者及条件式游戏资格；异 Peer 标识冲突返回 `12`。每请求最多两个有效输入记录，Peer/Player 数组各为 32 槽。同 Peer、InputIndex 且标识相同，`0x21A42D0` 可复用已有成员索引。常规新 Peer 路径先走 `0x21A2ED0` 挑空槽，再经 `0x213E748 → 0x21A42D0 → 0x21A3370` 建 Player，Sequence 按 `0x100000` 递增回绕；`0x21A7670` 写玩家配置。拒绝或 observer 失败可经 `0x213A7C0` 和 `0x213B880` 清理本次 join。无依据直接重绑原 PeerIndex、回收其他玩家或恢复已缩容 XUID。

`0x6A84A20` 成员快照以 `session+96` 为基址，Peer mask 在 `+68`，Player count/mask 在 `+7240/+7244`。从 `+7248` 起每条 408 B，`+4/+12/+16/+20` 为 PlayerIdentifier、PeerIndex、InputIndex、Sequence，`+56` 来自原生玩家配置的 8 B 用户值。一条正常加入的 `0x213E550` 分配支路把输入记录的用户值同时传给 `0x21A42D0` 与配置。实机以已验证 XUID 和该字段关联此记录，另外对照仿真 datum 标识。成员双读相同只表明观测一致。

### 4.2 世界、角色与模式

- `[IDB_VERIFIED]` `HostInGame::Update 0x2526460` 在 `0x2526513` 取 membership，检查 `membership+64` Peer count。落到零 Peer 分支且游戏状态允许时可调用 `0x13533C0(0)`，并锁存离场标志。还有资源、会话和致命错误支路。剩余有效 Peer 能避免这一个退出条件。用 `0x6A6A948`、`*(0x6A6CFF8)+32` 以及进程和 GameId 验证同一权威世界持续在 `(14,4)`，并观察余下玩家的世界推进。
- `[IDB_VERIFIED]` DS `0x2507B60` 与 Forge `0x251BA00` 按通道分派 view-establishment。两端 `set_view_establishment` 分别为 `0x21B1FC0`、`0x21F9990`；`distributed_join_in_progress` 在 DS `0x21B1210`（字符串 xref `0x21B14BA`）和 Forge `0x21F8DD0`（`0x21F907A`）检查复制就绪及剩余实体。DS `0x21B2310` 还等待目标 zoneset 激活和预处理。Forge `0x20F6C20` 解码实体更新及 baseline，`0x20FF770`、`0x2792430` 是 object / player 实体创建锚。DS 与 Forge 都保留 distributed-client 仿真重置为重入做准备的分支（DS `0x209AF00`、Forge `0x2077E60`），它属于已有仿真客户端状态，不能据此推定冷进程必走。
- `[IDB_VERIFIED]` DS `0x25E37F0 → 0x12F3C40 → 0x12F3910` 核对仿真索引和标识，解除现有绑定、清机器与本地输入映射并置 datum `+8 & 2`。有有效 unit 且命中离开处理条件时，战役谓词 `0x12D1770` 可使该路径先隐藏 unit，随后 `0x12F5E20(player, -1, …)` 清理 unit/玩家关联，原 unit 索引写到 datum `+44`。成员记录的移除是另一条路径，`0x21A4BE0 → 0x21A6D30` 清有效位和 408 B 记录。DS `0x25E3280` 查同索引、同标识及仿真离开位，在 `0x25E36D4` 调 `0x12F4DA0` 更新既有 datum，并调游戏引擎 `vt+0x98`。新建分支走 `0x12F3D20`。Forge 有对应消费 `0x2528D80` 和 `0x2528820`。通用 unit→player 绑定 DS `0x2109850` / Forge `0x20EFC90` 还检查离开状态及当前 unit。相同 XUID 进入 GSG 名单仍需证明能生成匹配的仿真标识并通过该恢复分支。
- `[IDB_VERIFIED]` 战役选角有独立 `JIPSelectionTime(4)` 与 `MainCharacterReplacementTime(5)`，并复制选角组件；Forge 选角更新 `0x1323770` 和进入阶段 `0x1323310` 是观测点。`[UNVERIFIED]` 从 UDP 超时到特定角色被 AI 接管，再到同一实体把输入权交还给新进程的完整链尚未闭合。验证须记录 unit datum、控制者、选角状态、实际操作。通用网络与仿真入口同时服务多种玩法，DS `0x213BDE0` 还有条件式游戏资格分支；现有证据只足以确认战役拥有专用角色状态和通用复制构件，尚不足以判定与普通多人有相同的准入、重生和控制恢复条件。

[LocalDS 成员和管道契约](../engine/05-localds-engine-wire.md) · [合作选角和状态](../gameplay/01-coop-gameplay-contracts.md) · [四人架构](../gameplay/02-four-player-architecture.md)

## 6. 待验证事项与判据

| 场景 | 判据 |
| --- | --- |
| 基线与旧 Peer 释放 | 沿用现行正常 2P 开局做同批对照。普通队员的 Forge 进程异常退出，另一人持续在同局操作。先取 DS 原地址、Peer、Player、仿真角色和 unit，退出后跟踪到最后一拍，记录 native Peer/Player 清理和离场标记，记是否有 AI 正在控制同 unit。 |
| 普通队员冷启、同原 XUID、不同源端口 | 用新 PID/Creation 和已验证原 XUID 重绑，保留同 GSG 与 Mission。观测新进程 Action 26、34、2，再看 CoreLobby 房态、holder 与 `0x256D5D2/0x256D601`。区分早于旧 Peer 释放的原因 `6/12`、资格失败和新地址正常分配。通过要求 DS 实际接纳、视图/实体同步、角色输入有效、另一人世界持续。 |
| 恢复原角色与模式对照 | 对照退出前后的仿真 PlayerIdentifier、仿真 datum、unit datum、机器/输入关联与 `mgrState/player+0x544A/+0x544B`。既有 unit 的 AI→人接管、原角色重生和新角色重选分别记结果。普通多人同样本 JIP 只用作运输及视图对照，战役才判定本目标。 |
| 换关、开局者和负例 | 先验证稳定关卡，再测 Native `15 → 13 → 16 → 14` 窗口，按 DSU1 nonce、DPA1 消费、DSR1 场景和同一 GSG 的新 MatchId 对齐。开局者退出用现行基线先确认 Host 清理，再在独立候选中验证原世界保留。负例覆盖真实非冻结 XUID、已移除席位、旧实例回执、旧任务快照、全部 Peer 离场、房间主动停服。 |

四路取证按同一时间线关联。A 记录 `AgentSnapshot/HostSnapshot`、错误码、连接实例与各代次。B 记录 Forge `op 12`、`op 41`、`game-*.jsonl`、Action 37 和仿真/角色数据。C 记录 Action 28 的 seq/path/type/disposition/revision 及对应 CoreLobby 房态。D 记录 `dsprobe.log`、DSR1、DSU1、DPA1、`0x6A84A20` 双读及必要的原生只读观察。回执与包到达归运输，成员与仿真归原生消费，图像及可操作性另由两端玩家反馈。历史正常合作和大厅复入只支持对照，本轮未启动 Forge 或 LocalDS。

已按 `FT-ID-04/06` 核对真实身份与进程作用域，按 `FT-CL-08/09`、`FT-LB-01` 核对真实入队与单所有者，按 `FT-GS-01..08` 核对先装租约、订阅和主线程 Applied，按 `FT-DS-05..08` 核对冻结名单、任务换代、原生观察和停服资源所有权。后续测试应使用原生结果裁决，保留所有原有准入门及真实文档回执。[FT 矩阵](../diagnostics/ft-invariants-matrix.md) · [合作与 LocalDS 排障](../diagnostics/troubleshooting-playbooks.md)
