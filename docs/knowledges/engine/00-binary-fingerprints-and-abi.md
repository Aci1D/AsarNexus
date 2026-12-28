# 00｜Forge & LocalDS 原生引擎接口知识库总纲与二进制指纹基线

> 定位：**只记录 `Halo5Forge.exe` 与 `halo5server.exe` 自身原生接口、内存 ABI、线程所有权与引擎反应**，剥离一切旧版胶水。
> **源码锚点说明**：全部 `engine/00..06` 与 `diagnostics/ft-invariants-matrix.md` 均对照本仓现役 `native/` 与 `src/` 源码实证核对；引擎物理硬约束与已拆除历史自设锁的逐项裁决见 **`ft-invariants-matrix.md` §1**。

---

## 1. 证据分级标签约定（全库强制执行）

本库所有 RVA、结构偏移、协议语义与行为结论均必须附带来源标注，严禁无据推测：

| 标签 | 含义与可信边界 |
| :--- | :--- |
| **`[CODE_VERIFIED: <path>:<line>]`** | 直接核实自本仓现役 `native/` 或 `src/` 源码常量、前导字节与 `static_assert` |
| **`[IDB_VERIFIED: <addr>]`** | 核实自 `Halo5Forge.exe (12719)` / `halo5server.exe (97230)` / X1 `game_Release.exe` / `ServiceLink` / `Wrapper` 的 IDA 反编译与模块相对 RVA |
| **`[LIVE_VERIFIED: <ref>]`** | 经真实 `Halo5Forge.exe` / `halo5server.exe` 实机运行观测证实 |
| **`[UNVERIFIED]`** | 现役源码与研究记录均未覆盖的边界；修改涉及此处逻辑前必须先补实机或 IDB 核准 |

---

## 2. 引擎知识库目录导航（`engine/00..06` + `ft-invariants-matrix`）

| 编号 | 文档 | 核心覆盖范围 | 状态 |
| :-: | :--- | :--- | :---: |
| **`00`** | [`00-binary-fingerprints-and-abi.md`](00-binary-fingerprints-and-abi.md) | 7 枚目标 PE 精确指纹、MSVC x64 公共对象 ABI、全局 4 类线程与锁禁区 | **已同步 (`3d26c7f`)** |
| **`01`** | [`01-identity-profile-startup.md`](01-identity-profile-startup.md) | `UserFacade` 身份双核、`ConnectedStorage` 与 `c_player_profile`、冷启标题/主菜单与 `op 27` 最小契约 | **已同步 (`3d26c7f`)** |
| **`02`** | [`02-servicelink-dispatcher.md`](02-servicelink-dispatcher.md) | `ServiceLink + 0x1D54A0`（Send/Listen/Stop）、`Message/Control`、`TaskPair` 与全量 URI 裁决矩阵 | **已同步 (`3d26c7f`)** |
| **`03`** | [`03-corelobby-fireteam.md`](03-corelobby-fireteam.md) | `CoreLobby (0x390E020)` 字段布局、`vt+0x78` 切队时序、`closeHolder`/`nonce`/`LeaveLobby` 引擎行为 | **已同步 (`3d26c7f`)** |
| **`04`** | [`04-gamesession-lan-handoff.md`](04-gamesession-lan-handoff.md) | `/gameSession/` 监听与 `GameConnectionHolders`、`DocumentBoundary` IAT、`0x6418E98`/`0x50B48C4` LAN 路由 | **已同步 (`3d26c7f`)** |
| **`05`** | [`05-localds-engine-wire.md`](05-localds-engine-wire.md) | `halo5server.exe` 生命周期与完赛、`DsStart`/`DsLobby`/`DsProtocol`/`DsSimScriptGuard`/`DsBootstrap`、`DSR1`/`DSC1`/`DPA1` 与 `0x6A84A20` | **已同步 (`3d26c7f`)** |
| **`06`** | [`06-selection-ui-dual-storage.md`](06-selection-ui-dual-storage.md) | 选人 UI（`0x1326F21`/`0x15CF20B`/`0x1C8847A`/WPF Mode 0）、`DsSelectionObserver`、`WGS(0..4)` vs `TMS(5..9)` 硬隔离与 `FILETIME` | **已同步 (`3d26c7f`)** |
| **`FT`** | [`ft-invariants-matrix.md`](../diagnostics/ft-invariants-matrix.md) | **引擎硬约束 vs 历史自设锁** 对照审计 + 全量 52 条 `FT-* -> 回归测试` 映射矩阵 | **已同步 (`main`)** |

---

## 3. 目标二进制精确指纹总表（PE32+ / AMD64）

所有 Hook 入口、虚表交换与内存读回前，必须严格核验 `IMAGE_DOS_SIGNATURE (0x5A4D)`、`IMAGE_NT_SIGNATURE (0x4550)`、`IMAGE_FILE_MACHINE_AMD64 (0x8664)`、`IMAGE_NT_OPTIONAL_HDR64_MAGIC (0x020B)` 及下表指纹：

| 目标模块 | 所属进程 / 包家族 | `TimeDateStamp` | `SizeOfImage` | `AddressOfEntryPoint` & 入口前导字节 | 源码锚点 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`Halo5Forge.exe`** | `Microsoft.Halo5Forge_8wekyb3d8bbwe`<br>（`1.194.6192.2`） | **`0x5A9E5422`**<br>(`1520325666`) | **`0x0751A000`**<br>(`122,789,888`) | `0x010EB824`<br>`48 83 EC 28 E8 43 03 00 00` | `[CODE_VERIFIED: native/include/ImageProfiles.h:13,20; CoopLocalSubscription.cpp:166-172]` |
| **`ServiceLink_Release_UWP.dll`** | Forge 进程内 | **`0x5A9E5085`** | **`0x00B04000`**<br>(`11,550,720`) | `0x00185BF0`<br>`48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 20 49` | `[CODE_VERIFIED: native/include/ImageProfiles.h:15,21; CoopLobbyHooks.cpp:370-374]` |
| **`XboxLiveServicesWrapperLib_Release_UWP.dll`** | Forge 进程内 | **`0x5A9E4EF3`**<br>(`1520324339`) | **`0x002B1000`**<br>(`2,822,144`) | `[UNVERIFIED]`（运行时按导出符号与虚表地址核验） | `[CODE_VERIFIED: native/include/ImageProfiles.h:14; CoopBridge.cpp:277; StorageReadinessProbe.cpp:150]` |
| **`NetProtocolCpp_Release_UWP.dll`** | Forge 进程内 | **`0x5A9E5026`** | **`0x025EC000`**<br>(`39,763,968`) | 运行时按导出符号 `SerializeBondMessage<PartyRosterUpdateRequest>` 与 PE 头严格核验 | `[CODE_VERIFIED: native/include/ImageProfiles.h:16]` |
| **`halo5server.exe`** | `Microsoft.Halo5LocalDS_8wekyb3d8bbwe`<br>或 Standalone（`97230`） | **`0x5A965B9D`** | **`0x07DB4000`**<br>(`131,809,280`) | `[UNVERIFIED]`（各模块按目标站点指令前导字节 `bytesMatch` 核验） | `[CODE_VERIFIED: native/include/ImageProfiles.h:17; DsProbe.cpp:116; DsProcessHost.Native.cs]` |
| **`ServiceLink_release.dll`** | LocalDS 进程内 | **`0x5A965898`** | **`0x00234000`**<br>(`2,310,144`) | `[UNVERIFIED]`（按导出与辅助 RVA 核验） | `[CODE_VERIFIED: native/include/ImageProfiles.h:18; DsLobby.cpp:17]` |
| **`NetProtocolCpp_release.dll`** | LocalDS 进程内 | **`0x5A96582A`** | **`0x01A2D000`**<br>(`27,447,296`) | `[UNVERIFIED]`（按 `DeserializeBondMessage` 导出核验） | `[CODE_VERIFIED: native/include/ImageProfiles.h:19; DsLobby.cpp:364,452; DsStart.cpp:144]` |

### 3.1 历史文档勘误清单（以现役源码与 PE 为准）
1. **`Halo5Forge.exe` 时间戳勘误**：旧资料曾误将 `1520325666` 写作 `0x5A9F4542`，正确十六进制为 **`0x5A9E5422`** `[CODE_VERIFIED: native/include/ImageProfiles.h:13]`。
2. **LocalDS `NetProtocolCpp` 文件名勘误**：专服加载模块名为 **`NetProtocolCpp_release.dll`**（`0x5A96582A`, `SizeOfImage = 0x1A2D000`），客户端模块名才是 `NetProtocolCpp_Release_UWP.dll`（`0x5A9E5026`, `0x25EC000`）`[CODE_VERIFIED: native/include/ImageProfiles.h:16,19]`。
3. **全量严格 AMD64 PE 校验**：`native/include/ImageProfiles.h`、`src/AsarNexus.Contracts/Environment/NativeBinaryFingerprints.cs` 与本文 §3 必须保持一致；运行时严格校验 `Machine == IMAGE_FILE_MACHINE_AMD64 && Magic == IMAGE_NT_OPTIONAL_HDR64_MAGIC`，不存在宽松 `Machine == 0` 分支。

---

## 4. MSVC x64 原生跨边界对象 ABI 速查表

`Halo5Forge.exe` 与 `halo5server.exe` 均编译自 MSVC x64 STL/pplx，所有进程内桥接代码跨模块构造、拷贝或销毁引擎对象时**必须严格匹配下列布局与分配器边界**（**绝不可跨 CRT 堆 `delete`/`free`**）：

| 原生类型 | 精确尺寸与布局 | 跨边界内存释放 / 析构契约 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`std::string` (Forge)** | **`32 B`**：`+0x00` union `{ char buf[16]; char* ptr; }`、`+0x10 uint64 size`、`+0x18 uint64 capacity`（SSO 阈值 `15`） | 写入优先调 Forge `0x5EC340`（`Assign`）；若 `capacity >= 16`，必须经 Forge IAT **`0x32837D0`**（`freeUntracked`）释放 | `[CODE_VERIFIED: native/forge_probe/coop/CoopLanJoin.cpp:36-49,170-182]` |
| **`std::wstring` (Forge / Wrapper)** | **`32 B`**：`+0x00` union `{ wchar_t buf[8]; wchar_t* ptr; }`、`+0x10 uint64 size`、`+0x18 uint64 capacity`（SSO 阈值 `7`） | 写入调 Forge `0x62A520`；若 `capacity >= 8`，必须经 Forge IAT **`0x32837D0`** 释放 | `[CODE_VERIFIED: native/forge_probe/coop/CoopBridge.cpp:45-58,125-138; StorageReadinessProbe.cpp:50-80]` |
| **`std::function` (64B Holder)** | **`64 B`（`alignas(16)`）**：`+0x00` 栈内联存储或指针，`+0x38 void* _Impl_base`（`vt[2]` = invoke，`vt[4](impl, dealloc)` = destroy） | 按值传入的 `std::function` 由被调方调用 `vt[4](impl, impl != func)` 析构并置 `+0x38 = nullptr`；`ServiceLink` 回调 Holder 必须走引擎自带 Copy/Call/Delete 虚表槽 | `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:104-127; CoopLocalSubscription.h:15-17]` |
| **`std::shared_ptr` / `TaskPair`** | **`16 B`**：`+0x00 void* raw`、`+0x08 void* control`；控制块 `+0x08 volatile LONG strong`、`+0x0C volatile LONG weak`，`vt[0]` destroy、`vt[1]` deallocate | 释放必须原子 `InterlockedDecrement(control + 2)` 归零后调 `vt[0]`，再 `InterlockedDecrement(control + 3)` 归零后调 `vt[1]`；`LocalDS` 与 `ServiceLink` 的 `pplx` 不可混用 | `[CODE_VERIFIED: CoopLobbyOutbound.cpp:32-41; DsLobby.cpp:32-34,90-100]` |
| **`std::tuple<A, B, C>` (MSVC x64)** | 成员按**声明逆序**存放在栈/内存中：`tuplePtr[0] = C (sessionName)`、`tuplePtr[1] = B (template)`、`tuplePtr[2] = A (scid)` | `CoopSessionDocumentBoundary` 读取三元组必须按逆序索引 `[0]/[1]/[2]` | `[CODE_VERIFIED: CoopSessionDocumentBoundary.cpp:80-89]` |
| **`BondBlob` (ServiceLink)** | **`32 B`**：`+0x00` `sharedOwnerRaw`、`+0x08` `sharedOwnerControl`、`+0x10 void* data`、`+0x18 uint32 size` | `HookBody (+0x58)` 只能从 `+0x10`/`+0x18` 读取真实 Bond 载荷，前 16B 为共享所有权控制对 | `[CODE_VERIFIED: CoopLobbyOutbound.cpp:47-56]` |
| **`TransportAddr24` (Forge)** | **`24 B`**：`+0x00 uint8 bytes[18]`（IPv4 写 `bytes[0..3]`）、`+0x12 uint16 type`（`4` = IPv4）、`+0x14 uint32 reserved` | 经 `0x22776B0` 格式化为字符串并喂给 `CoreLobby vt+0x188` | `[CODE_VERIFIED: CoopBridge.cpp:60-65,98-100]` |

---

## 5. 全局线程模型与并发重入铁律

Forge 与 LocalDS 进程内同时存在 **4 类截然不同的执行线程**，跨线程乱调引擎接口是崩溃与死锁的首要根源：

```text
[1] Forge 主更新线程 (0x8730B0 -> 0x869460 每帧驱动)
     ├─ 唯一合法拥有者：CoreLobby(0x641B310)、UserFacade(0x2843D0)、CampaignBridge、ServiceLink 虚表安装/卸载、TmsMainThreadRefresh
     ├─ 串行调度：ServiceCoopBridge() -> LobbyGrant / GameSessionGrant / LobbyHooks / LobbyEndpoint / LanJoin / DocBoundary，以及 ServiceTmsClientMainThread()
     └─ 注意：此线程上的原生调用可能**同步重入** ServiceLink Dispatcher 或 Probe 状态！

[2] ServiceLink / 异步工作线程 (Dispatcher::Send / Listen / Stop 并发入口)
     ├─ 仅做受保护的快速路由分类、邮箱入队、本地 TaskPair 构造
     ├─ 严禁阻塞等待跨进程管道 I/O；严禁跨 native 回调/Release 持有 SRWLOCK
     └─ HookSend / HookListen 严禁声明 noexcept（须允许引擎原生 C++ 异常穿透）

[3] Probe 重叠 I/O 管道线程 (ProbePipeWorker -> AsarProbe · 单工作线程串行循环)
     ├─ 永不直接调用 Forge 游戏对象虚表或 UI/CoreLobby 成员函数
     ├─ 只读写原子/SRWLOCK 保护的发布快照，或将指令非阻塞投递至主更新线程队列并通过完成事件/状态轮询回读
     └─ 严禁在此单线程上执行无限等待（历史 V1 CoopLanJoin 的 INFINITE 等待已于 Step 02 消除，现由 CoopLanJoinQueue.h:46-65 非阻塞返回 ERROR_IO_PENDING）

[4] UWP UI 线程 (CoreApplication::MainView::Dispatcher) & PLM 挂起边界
     ├─ CoreWindow::Activate (op 23) 与 GameSaveProvider::GetForUserAsync (op 27) 优先调度至主 UI Apartment
     └─ UWP 最小化/后台时 Windows PLM 可冻结全部应用线程；此时返回 ERROR_PROCESS_IS_PROTECTED (1293 / 0x50D) 或 700 为可恢复挂起态
```

### 5.1 全局并发禁止违反清单（`FT-GL-*`）

| 编号 | 禁止行为（绝对红线） | 违背后果 | 源码锚点 |
| :--- | :--- | :--- | :--- |
| **`FT-GL-01`** | 在 Probe IPC 线程直接调用 `CoreLobby`、`UserFacade`、`LobbyPartyManager` 或安装/卸载 `ServiceLink` 虚表 | 数据竞争、虚表撕裂或直接 AV 崩溃 | `[CODE_VERIFIED: native/forge_probe/coop/CoopBridge.cpp:420-480; CoopLobbyHooks.cpp:456-475]` |
| **`FT-GL-02`** | 持有任何自建 `SRWLOCK` 期间调用引擎 `messageHolder`、`closeHolder`、`releaseTask` 或 `CoreLobby` 方法 | 原生回调同步重入 `Dispatcher`/`Stop` 立即发生自死锁 | `[CODE_VERIFIED: CoopLobbyHooks.cpp:456-485; CoopLocalLobbyTransport.cpp:542]` |
| **`FT-GL-03`** | 在未卸载/未排空前卸载承载 Hook 函数的 DLL 模块，或跨不同模块 CRT 释放 `std::string`/`pplx::task` | 执行已卸载页崩溃（0xC0000005）或堆损坏；必须 `PinModuleFor` | `[CODE_VERIFIED: CoopLobbyHooks.cpp:385-386; CoopUpdateService.cpp:77; DsLobby.cpp:32]` |
| **`FT-GL-04`** | 将 UWP PLM 挂起错误（`ERROR_PROCESS_IS_PROTECTED` = `1293` / `0x50D`，或 `700`）误判为进程崩溃并强杀或销毁会话状态 | 玩家切屏/最小化窗口即被误杀重来 | `[CODE_VERIFIED: RemoteCallPlmGuard.h; src/AsarNexus.Probe.Core/Transport/ForgeProbeTransport.cs:201]` |
| **`FT-GL-05`** | 生产路径放行 `Machine == 0` 或 `Magic == 0` 的 PE 头校验，或未做目标指令前导字节 `bytesMatch` 即写代码段 | 游戏更新或错误进程注入导致内存破坏 | `[CODE_VERIFIED: native/include/ImageProfiles.h:28-39; CoopUpdateService.cpp:42]` |

---

## 6. `c_rasterizer_draw_string` 字体包与 `UiFontGuard` 隔离契约（`Halo5Forge.exe`）

| 锚点 RVA / 偏移 | 原生机制与字段语义（`[IDB_VERIFIED]`） | 安全使用与禁止混用边界 |
| :--- | :--- | :--- |
| **`0x5B71268`** (`FontPackagePtr` → `0x5B71270` `49152B`)<br>**`0x0AB9580`** (`GetFontHeader`)<br>**`0x0AB7130`** (`SetFont`) | `0x0AB9C80`/`0x0AB9DD0` 启动载入 `maps\fonts\font_package[_<lang>].bin`（不加载 `*_4k.bin`）。包内仅 `2` 字体（`+0x308` `id_to_index[64] = {0,1,-1,...}`）：槽 `0` 为 `fixedsys-9`（`15px`、`9×16`、1-bit 二值 alpha `[0,15]`）；槽 `1` 为 `subtitle-20`（`en/ru` `25+7=32px`、`cht/jpn/kor` `27+7=34px`，**4-bit AA 8 级灰度 `[0..15]`**，全语言 ASCII `0x20..0x7E` `0` 缺失）。`SetFont` 硬夹紧 `font_id` 至 `[0, 1]` 并写 `+0x14`/`+0x18`。 | `PerfOverlay` 选用 `SetFont(..., 1)` 即可零新增渲染器获得平滑字形；严禁盲试 `>= 2` 索引或修改全局字体包资源。 |
| **`0x1569070` / `0x0AB5270`** (`DrawString` 构造)<br>**`+0x4C`** (`user_scale`, 初值 `0x0AB52D9`: `1.0f`)<br>**`+0x50`** (`display_scale`, `0x1C77B60`)<br>**`0x0AB6850`** (`GetLineHeight`, `+0x0AB686E`) | 无独立 `SetScale` 导出方法；`0x0AB5E10`、`0x0AB63A0`、`0x156A340` 与 `0x0AB6850` 统一乘以 `(+0x4C) * (+0x50)`（基准 `1280×720`：`720p=1.0`, `1080p=1.5`, `1440p=2.0`, `4K=3.0`）。`0x1569390` 经 `0x15692A0` 绑定 `512×512` 图集 `0x6144AE8` 与双线性采样器 `0x6160BD8`（`0x1588C40` case 3 `filter=20`, `CLAMP`），`0x15694C0` 按 1px 零边框打包 RLE 字形后经 `0x1569D90` 转 `RGBA8` 上传。 | 直接写 `drawStr + 0x4C = 0.50f`（对应 `16/24/32/48px`、`1440p` 精确 `1:1`），同时以 `ByteGuard` 锁死 `0x0AB52D9`（`7B`）与 `0x0AB686E`（`10B`）指令字节 `[CODE_VERIFIED: PerfOverlay.cpp]`。 |
| **`0x6C0B500`** (`UiFontTagTable`)<br>**`0x1105050` / `0x2ED71C1`** (`UiFontGuard` / FreeType) | `UiFontGuard` 守护 Blofeld `fnts`/`font` 标签动态驻留；FreeType（`0x2E8F050`/`0x2E8F2B0`）仅服务保留模式 Noesis `1408B` `Font`（`0x17111B0`、`0x17103F0`）与 Scaleform GFx（`0x2F1BD50`），依赖 UI/地图标签挂载且需防溢出。 | 全局渲染 Hook `0x15CF25F` 下严禁复用 `fnts` 标签字体或 FreeType/Noesis 显示列表链路。 |
