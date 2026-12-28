# 01｜Xbox 身份核验、ConnectedStorage 资料链与冷启启动门控

> 定位：拆解 `Halo5Forge.exe` 从进程激活、窗口呈现、过标题页、Xbox Live 账号登录到 `ConnectedStorage` 与主菜单就绪的全部原生引擎接口与前置约束。

- [LIVE_VERIFIED] 2026-11-29 16:44–16:45，`R02-CLOSING-02` 的合作和单人请求均复用 15:55 创建的 Forge（PID 46924，CreationFileTime 134404125073152152）。模块枚举同时看到 `R02-CLOSING-01` 的 `3d9586c8ab249d1f` 和 `R02-CLOSING-02` 的 `3de47550284f473b` 两版探针。单人曾报告 `SoloReady`，未取得新的可见窗口或新进程证据。合作停在 `LEADER_LOBBY_NOT_INITIALIZED`，当轮未启动 LocalDS。
- [CODE_VERIFIED] 这轮的 InjectorHost 仅按完整文件名匹配已加载模块。内容寻址生成新文件名后，旧模块未被发现，新模块会再次加载。探针 IPC 名称只绑定 Forge 的 PID 与创建时间，因此同进程任一版本的握手都可能通过原校验。已安装 Hook 的 Forge 需要维持单一探针，遵守 `FT-GL-03`。窗口未呈现与跨版本附着之间的因果仍需冷启验收。

---

## 1. Xbox Live 账号身份双层核验接口（`XboxLiveServicesWrapperLib`）

### 1.1 ABI 表面与内存布局
所属模块：`XboxLiveServicesWrapperLib_Release_UWP.dll`（`TimeDateStamp = 0x5A9E4EF3 / 1520324339`，`SizeOfImage = 0x2B1000 / 2,822,144`）`[CODE_VERIFIED: native/include/ImageProfiles.h:14; CoopBridge.cpp:277; StorageReadinessProbe.cpp:150]`。

| 符号 / 偏移 | 原型与用途 | 源码锚点 |
| :--- | :--- | :--- |
| `UserManager_HasSignedInUser` | `bool (*)()` — 报告 UserManager 是否认为已有用户登录 | `[CODE_VERIFIED: CoopBridge.cpp:320; StorageReadinessProbe.cpp:154]` |
| `UserManager_GetCurrentXuid` | `uint64_t (*)()` — 读取当前数值 XUID（**单独使用不足以证明大厅已绑定真实用户**） | `[CODE_VERIFIED: CoopBridge.cpp:321; StorageReadinessProbe.cpp:156]` |
| `UserFacade::Get`（RVA **`0x69BB0`**） | `void* (*)()` — 静态 getter（前导 `48 8D 05 19 A8 21 00 C3`），固定返回单例 **`wrapper + 0x2843D0`** | `[CODE_VERIFIED: CoopBridge.cpp:280-310]` |
| `UserFacade` 虚表（RVA **`0x2758D8`**） | 四个必核槽位：<br>• `+0xD0` (`0x6B330`)：`bool ready(void*)`<br>• `+0xE0` (`0x6A3F0`)：`uint32_t userCount(void*)`（有效值 `1..2`）<br>• `+0xE8` (`0x69F50`)：`uint32_t engagedIndex(void*, 0)`（有效值 `!= UINT32_MAX`）<br>• `+0x70` (`0x6B0A0`)：`uint64_t slot0Xuid(void*, 0)`（与 `GetCurrentXuid` 一致） | `[CODE_VERIFIED: CoopBridge.cpp:285-315]` |
| `XboxLiveServicesEngineInterface::Get` | `void* (*)()` — 返回 Xbox Live 引擎实例 | `[CODE_VERIFIED: CoopBridge.cpp:324; StorageReadinessProbe.cpp:158]` |
| `HasXboxLIVEConnection` | `bool (*)(void* engine)` — 是否存在活跃 Xbox Live 网络连接 | `[CODE_VERIFIED: StorageReadinessProbe.cpp:160]` |
| `ConnectedStorageManager_IsReadyForXuid` | `bool (*)(void* engine, uint64_t xuid)` — 指定 XUID 的连接存储是否已就绪 | `[CODE_VERIFIED: CoopBridge.cpp:325; StorageReadinessProbe.cpp:162]` |

### 1.2 引擎行为契约与 `0x1E0F3` 离线占位陷阱
- **为什么必须交叉核对 `UserFacade` 槽 0**：`UserManager` 的登录状态与 `UserFacade` 活跃槽是两套独立状态；大厅消费方通过 `UserFacade +0xE8` 与 `+0x70` 解析玩家。游戏在未完成真实平台绑定时可能呈现离线占位值 **`0x1E0F3`**，`UserFacade +0x70` 在无真实平台用户时返回 `0`，因此必须同时满足 `ready() == true && userCount in [1,2] && engagedIndex != UINT32_MAX && slot0Xuid == currentXuid != 0`，并在读取前后二次复核防撕裂 `[CODE_VERIFIED: CoopBridge.cpp:262-358]`。
- **身份修订号单调语义（`CoopIdentityState`）**：仅当 `(xuid, signedIn, error)` 任一字段发生变化时，进程局部单调计数 `identityRevision` 递增 `1`；任何一次注销、换号或身份读取异常都会永久失效旧 `identityRevision` 下的全部在途命令与授权租约（即使同一 XUID 随后重新登录，`identityRevision` 也已递增，旧租约绝不复活）`[CODE_VERIFIED: CoopIdentityState.h:6-20]`。
- **线程约束**：`UserFacade` 与 `UserManager` 身份采样只能在**主更新线程 `ServiceCoopBridge()`** 内执行 `[CODE_VERIFIED: CoopBridge.cpp:420-480]`。

---

## 2. `ConnectedStorage` 与 `c_player_profile`（“设定档读取错误”根因链）

### 2.1 `ConnectedStorageManager` 内部容器布局（Wrapper `1.194.6192.2`）
- 内部单例位于 **`wrapper + 0x2841F0`**；
- **`manager + 0x38`**：`std::map<std::wstring /*十进制XUID*/, void* /*StorageObject*/>` 红黑树头节点 `head`；
- 节点布局：`+0x00 left`、`+0x08 parent/root`（`head + 0x08` 为 `root`）、`+0x10 right`、`+0x19 isNil`、`+0x20` `std::wstring` 键（32B）、**`+0x40 void* storageObject`**；
- **关键区分**：红黑树中存在匹配 XUID 的条目但 `storageObject == nullptr` 时，说明平台存储初始化请求仍在途，尚未真正就绪；需遍历上限 `128` 并在前后核对 `headAfter == head` 保证读回稳定 `[CODE_VERIFIED: native/forge_probe/storage/StorageReadinessProbe.cpp:80-148]`。

### 2.2 `c_player_profile` 资料加载与弹窗机制
- `Halo5Forge.exe` 内 `c_player_profile` 更新函数（`RVA 0x1C6F9B0` / `sub_7FF764D6F9B0`）以 `ConnectedStorageManager_IsReadyForXuid(engine, xuid)` 作为唯一就绪门控（调用点 `RVA 0x1C702D6`）：就绪后置位对象 `+0x2000` 标志并设置全局 `RVA 0x63B1480 = 1`，随即异步加载 `Save/progress.gs` 等资料组件 `[IDB_VERIFIED: Halo5Forge.exe 0x1C6F9B0 / 0x1C702D6]`。
- 若初始资料读取连续 **3 次失败**（每次间隔 ~1000 tick，对象 `+12` 已试次数、`+16` 下一 tick），且弹窗门控 `RVA 0x21432B0() == 2`，引擎弹出 **`player_profile_read_failed_controller0`（“设定档读取错误”）** `[IDB_VERIFIED: Halo5Forge.exe 0x00FF1A0]`。

### 2.3 WinRT `GameSaveProvider` 与冷启 `op 27` 最小不可删契约
- `StorageReadinessProbe`（`native/forge_probe/storage/StorageReadinessProbe.cpp:16`）直接固定主 SCID **`kScid = L"e51a0100-805a-4b6c-b777-5d492db37aec"`**（不再解析 `xboxservices.config`）。
- [CODE_VERIFIED] Action 2 的 `refresh()` 在现有 WinRT 协程中获取 `CoreApplication::MainView().Dispatcher()`，存在时切回主 UI 线程，枚举最多 8 个 `System::User` 并查询本地认证用户的 `GameSaveProvider`。原有互斥量只保护诊断 JSON `fresh`。[诊断入口](../../../native/forge_probe/storage/StorageReadinessProbe.cpp)
- [CODE_VERIFIED] 冷启动以 `op 27 { Requested = 0 }` 经探针线程在锁外直接采样原生 Wrapper 和存储映射，战役桥安装前即可读取。`CampaignBootstrap.StorageIsReady` 同时检查以下两组字段。
  1. `wrapperUser`：`hasSignedInUser == true`、`currentXuidPresent == true`、`xboxLiveConnected == true`、`connectedStorageReady == true`、`fault == 0`、`engineFault == 0`；
  2. `wrapperUser.storageMap` 要求 `versionMatched`、`stable`、`storageObjectPresent` 均为真且 `fault == 0`。
- [CODE_VERIFIED] `fresh` 供显式诊断刷新使用。就绪后仍由 `ObservePlayerAsync` 核验真实玩家身份。[引导实现](../../../src/AsarNexus.Probe.Core/Agent/CampaignBootstrap.cs)
- [CODE_VERIFIED] 2026-12-04 冷启回归的旧实现存在循环依赖。Action 0 只读初值为 `{}` 的 `wrapperUser`，常规采样位于 `CampaignUpdateUi`，其战役桥要等存储首次就绪后才由 `op 22` 安装。Action 2 曾另在 WinRT 诊断协程开头采样，因此改用 Action 0 后暴露该依赖。[原生入口](../../../native/forge_probe/storage/StorageReadinessProbe.cpp)
- **为何防漏钩子必须等登录/存储就绪后再挂载**：在 Xbox 登录与 `ConnectedStorage` 完成前，游戏正在与官方身份/资料服务握手；待存储就绪后再启用合作 `ServiceLink` 接管，既避免干扰 `c_player_profile` 初始加载，又能抢在 `CampaignBridge` 激活合作大厅前封住大厅/会话文档外泄路径 `[CODE_VERIFIED: src/AsarNexus.Probe.Core/Agent/CampaignBootstrap.cs]`。

---

## 3. UWP 窗口激活、标题页续行与主菜单状态机

### 3.1 UWP `CoreWindow` 激活（`op 23`）与 PLM 挂起边界
- `CoreWindow::Activate()` 必须在 UWP 主视图所属 UI Apartment 内经 `CoreApplication::MainView().Dispatcher().RunAsync(...)` 异步执行，**严禁在准备线程/管道线程缓存 `CoreWindow` 代理跨线程调用** `[CODE_VERIFIED: ForgeProbe.cpp:54-83]`。
- `op 23` 阶段回执：`state == 1`（调度中）、`state == 2 && visible == 1`（窗口已激活可见）、`state == 3`（激活失败，携带 `HRESULT`）`[CODE_VERIFIED: ForgeProbe.cpp:52,80,213-223]`。
- 若应用处于 UWP PLM `Suspending (2)` / `Suspended (3)`，外部注入器或控制端不得盲目发远程调用，需通过 `IPackageDebugSettings` 唤醒至 `Running (1)`，超时返回 **`ERROR_PROCESS_IS_PROTECTED (1293 / 0x50D)`**（托管侧 `ForgeProbeTransport.cs:201` 将 `1293 / 700` 均判为可恢复 PLM 挂起态）`[CODE_VERIFIED: RemoteCallPlmGuard.cpp; src/AsarNexus.Probe.Core/Transport/ForgeProbeTransport.cs:201]`。

- [CODE_VERIFIED] `injectProbe` 在检测到 PLM 挂起并获得调试豁免时，持有豁免至本次注入返回。`SurfaceResumeGuard` 在挂起事件后或渲染目标尚未有效时跳过开始渲染，恢复标记在渲染目标通过校验后清除。两种跳过共用 `render.resume-surface-guarded` 事件。[注入](../../../native/injector/RemoteModuleLoader.cpp) · [渲染保护](../../../native/forge_probe/graphics/SurfaceResumeGuard.cpp)
- [LIVE_VERIFIED] 2026-12-03，`Independent-01` 的 Forge 在 `SoloReady` 后经历挂起与恢复。恢复时交换链建立路径 `0x155C7BD` 返回 `0x80070005`，之后保护计数累计到 2,880 次跳过渲染入口。同一线程后来在 `0x15DE0C8` 写入 `0x1C`，触发访问违例。事件顺序与历史直接故障点相符。 · [历史故障点](../gameplay/01-coop-gameplay-contracts.md)
- [UNVERIFIED] 触发本次挂起的窗口动作、DXGI 拒绝的具体条件，以及交换链创建失败到描述符归还的完整调用链仍待取证。

### 3.2 标题页（`op 12 / 13 / 14 / 15`）

- [CODE_VERIFIED] 单人冷启动和合作待命共享标题页续行。观察到 `titleScreen=true` 且 `titlePhase=0` 时以 `op 13/14` 提交原生「继续」动作。提交后用 `op 15` 推进 XAML 恢复，原生主菜单稳定后挂载资源。玩家在主菜单选择游戏模式。源地图元数据捕获也可提交标题补丁。
- 引擎菜单节点名通过 Murmur3（seed `0`，`std::rotl(k * 0xcc9e2d51u, 15) * 0x1b873593u`）散列匹配：关键节点为 **`"title_screen"`**、**`"off"`**、**`"main_menu"`**、**`"theater_lobby"`** `[CODE_VERIFIED: CampaignBootstrap.cpp:173; CampaignLocalEntryRouter.cpp:146-148]`。
- 标题页 XAML 资源根 TagId 为 **`0x277A6`**（根虚表校验 `0x36A5548`，文本指针位于 `root + 160`，字节长度位于 `root + 184`）`[CODE_VERIFIED: CampaignBootstrap.cpp:201]`。
- **引擎安全替换时序（不可跳过 `"off"` 中间态）**：
  1. 在 `title_screen` 读出原 XAML，把原生 `<DoLuaAction LuaLine="CheckIsOnline()"/>` 复制进 `FrameworkElement.Loaded` 触发器（不伪造登录事件，走游戏自身在线校验流）；
  2. 派发 `goto_main_menu_off` 等待引擎切至 **`off` 且 `screen == nullptr`** 时，再将 `root + 160/+184` 切至新缓冲区并派发 `goto_title_screen`；
  3. 引擎自动执行 `CheckIsOnline()` 进入 `main_menu` 并连续稳定 **`>= 1000 ms`** 后，原样恢复 `root + 160/+184` 原始指针与长度，避免污染后续界面状态 `[CODE_VERIFIED: CampaignBootstrap.cpp:173-255]`。

### 3.3 主更新线程接管与菜单载体就绪门控
- **主更新线程调用点**：`Halo5Forge.exe + 0x8730B0`（原调用 `0x869460`，预期 8 字节 `E8 AB 63 FF FF 44 38 3D`）。存在两种互斥且可无缝交接的所有权模式：
  - `updateMode == 1`（`CoopUpdateService` 独立租约，`op 39#31 control=1`）：通过 8 字节原子 `ExchangeInstruction` 接管 `0x8730B0 -> CoopOnlyUpdate`，在安装 `CampaignBridge` 前提前驱动 **`ServiceCoopBridge()` 与 `asar::storage::ServiceTmsClientMainThread()`** `[CODE_VERIFIED: native/forge_probe/coop/CoopUpdateService.cpp:25-32]`；
  - `updateMode == 2`（借用模式，`CampaignBridge` 安装后 `0x8730B0` 指向 `CampaignUpdateUi`）：由 `CampaignUpdateUi` 统一调用 `ServiceCoopBridge()`、`ServiceTmsClientMainThread()`、`ServiceDeferredCoopReturn()` 与菜单/注册表推进 `[CODE_VERIFIED: CoopUpdateService.cpp:60-85; CampaignBootstrap.cpp:406-425]`。
- **主菜单可派发载体（Solo / Coop）的严格前提**：
  - 菜单图补丁已达 `menuPhase >= 4`，注册表导入 `registryPhase == 3`，驻留资产已就绪；
  - 当前 `screen` 已完成加载（`*(uint32_t*)(screen + 272) == 2` 且 `*(uintptr_t*)(screen + 480) != 0`）；
  - 全局切换忙标志 `*(uint32_t*)(image + 0x6415D98) == 0`；
  - 目标事件已在菜单事件总线（红黑树 `bus + 8`）中存在有效的 `receiver` 订阅；
  - [CODE_VERIFIED] 单人启动已退役 `op 19` 自动请求离线活动，菜单图补丁稳定在 phase 4。合作交接用现有原生节点、屏幕及 Action 36/37 证据核对返回。
  - `RequestGotoLobbyActivity` 在 `0x214A530` 收到前两参 `(6, 3)` 时将第二参规范化为 `1`，再走请求构造。活动完成处理 `0x213EFA0` 按活动值分支，`case 6` 派发 `0x1DDDD50(6)`，`case 3` 通过原生条件检查后才派发 `0x1DDDD50(7)`。`[IDB_VERIFIED: Halo5Forge.exe 0x214A530 / 0x213EFA0]`

- [CODE_VERIFIED] `StepMenuGraphTick` 在 `off` 写完 `gEdits` 后短暂置阶段 3。同一拍提交 `goto_main_menu` 并发布选择资源标记，随即置 `menuPhase=4`。阶段 4 确认资源写入和重挂事件已提交，当前节点与画面驻留时间由各自的消费者观察。
- [CODE_VERIFIED] 启动器以 `op 30/31` 原样确认已经验证并保留的 report 资源。相同 payload 只更新 `reportPhase`，可在任意画面完成。实际改写 XAML 仍需主菜单、无 PGCR 和安全换根。已开始挂载的引导续跑直接使用现有 `menuPhase`。
- [LIVE_VERIFIED] 2026-12-03，修复前的 HighResFxaa01 在阶段 3 还要求 `main_menu` 出现且计时达一秒。Forge PID 24932 在 `menuPhase=3, registryPhase=3, reportPhase=0, node=theater_lobby` 超时。该次首次离开主菜单的原生派发来源为 [UNVERIFIED]。

---

## 4. 禁止违反清单（`FT-ID-*`）

| 编号 | 禁止行为（绝对红线） | 违背后果 | 锚点 |
| :--- | :--- | :--- | :--- |
| **`FT-ID-01`** | 仅凭 `UserManager_GetCurrentXuid != 0` 认定玩家已登录，跳过 `UserFacade` 槽 0 核验 | 误把离线占位值 `0x1E0F3` 当真实 XUID，后续大厅授权全线失效 | `[CODE_VERIFIED: CoopBridge.cpp:262-315]` |
| **`FT-ID-02`** | 在 `CoreWindow` 未就绪线程外直接调用 `CoreWindow::Activate`，或跨线程持有 WinRT 窗口代理 | `RPC_E_WRONG_THREAD` 或窗口激活卡死 | `[CODE_VERIFIED: ForgeProbe.cpp:63-66]` |
| **`FT-ID-03`** | 在屏幕仍处于 `title_screen` / `main_menu` 渲染中（未切入 `off && screen == nullptr` 且 `0x6415D98 == 0`）直接覆写 XAML 根缓冲 `root + 160/+184` | UI 渲染线程读到悬垂或半更新缓冲引发崩溃 | `[CODE_VERIFIED: CampaignBootstrap.cpp:173-204]` |
| **`FT-ID-04`** | 伪造登录完成事件绕过标题页 `CheckIsOnline()`，或构造合成 XUID / 假 Xbox Live 会话 | 破坏 `ConnectedStorage` 与 `c_player_profile` 初始化，触发“设定档读取错误” | `[IDB_VERIFIED: Halo5Forge.exe 0x1C6F9B0 / 0x1C702D6]` |
| **`FT-ID-05`** | 仍持有 `CoopUpdateService` 独立补丁（`updateMode == 1`）未释放回原字节就尝试安装 `CampaignBridge`（`op 22`） | `0x8730B0` 预期前导字节不匹配导致 `CampaignBridge` 原子回滚失败 | `[CODE_VERIFIED: CoopUpdateService.cpp:66-92]` |
| **`FT-ID-06`** | 菜单图未就绪、PGCR 可见、屏幕未初始化或 `0x2147EC0()` 仍忙时执行 TMS 重挂载 | 菜单图尚在构造或切换，事件会丢失或触发原生大厅状态异常 | `[CODE_VERIFIED: TmsClientHooks.cpp; CampaignEntryRoute.h]` |
