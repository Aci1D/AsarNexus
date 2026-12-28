# 11｜Forge D3D12 提交围栏与资源退休

Forge 12719，PE 时间戳 `0x5A9E5422`。IDB 输入 SHA-256 为 `D4CBAF4D675E3CF61A215944C8E75F60AFB1313FA71632C2C607C2AA33F1EE61`。以下地址为模块 RVA。`[IDB_VERIFIED]`

| 原生位置 | 调用与所有权 |
| :--- | :--- |
| `0x15610B9 → 0x157A640 → … → 0x157A700 → 0x157A8D0 → 0x157A5D0` | `[IDB_VERIFIED]` 纹理表及渲染目标释放视图与下层 context。`0x157A0F0`（唯一构造入口，仅由 `0x157B3E0` 调用）在 `RCX+0x18` 保存经 `GetDesc`（`vt+0x50`）与 `GetHeapProperties`（`vt+0x70`）核验的 `ID3D12Resource*`；析构 `0x157A5D0` 清私有数据并在 `0x157A624` 清槽，随后经虚表 `+0x10` 释放该 COM 引用。原生析构入口前 15 B 只保存栈与异常帧，适合用原样指令中继后从 `+0xF` 继续。 |
| `0x1530E30 → 0x155C280/0x15312F0 → 0x15D9460(a3=1)` | `[IDB_VERIFIED]` 交换链拆解经 `0x155CAF0 → 0x1531230 → 0x1530FA0 → 0x157A700` 将后缓冲区包装入队至 `0x6141C40 + 0x1B8`（`0x15DA0D0`），随后 `0x15D9460(a3=1)` 先执行 `0x15D9DC0`（Queue `Signal`）与 `0x15DA330`（`WaitForSingleObject` 同步 GPU 排空），再清空原生队列并经 `0x157A840 → 0x157A8D0 → 0x157A5D0` 释放底层 `ID3D12Resource*`。`0x157A0F0` 包装对象无独立“交换链后缓冲区”标志位，后缓冲区与渲染目标在 D3D12 侧以 `ID3D12Resource::GetDesc().Flags & D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET` 区分于普通只读流式贴图。 |
| `0x15D9AE0 @ 0x15D9B33/0x15D9B4B` | `[IDB_VERIFIED]` 在 manager `+0xA8` 的原生锁内，`+0x8` 是 D3D12 队列，先经槽 10 提交列表，再经槽 14 向 `+0x148` 的 Fence 发出 `+0x150` 的值。Signal 返回后 `+0x150` 加一，提交函数返回本次标记。 |
| `0x152B2B4/0x152B2BB → 0x15D9B90` | `[IDB_VERIFIED]` 调用方把 `0x6141C40` 的地址传入 `RCX`，原函数消费同一 manager。应先执行原函数，然后读取已提交值和同一 Fence 的完成值，以原样转发原函数返回值。下条原生指令会覆盖 `RAX`。 |

- `[CODE_VERIFIED]` 退休保活只增加底层 COM 引用。自有队列沿用四帧保留窗，为保留窗结束后的提交值等待完成证据。Fence 核验失败时不能把提交证书视为已完成。在 `0x157A5D0` 入口对携带 `D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET` 的 `ID3D12Resource` 必须放行原生即时释放（不额外 `AddRef()`、不入队 `HoldOwned`），避免 PLM 挂起停帧期间扣留旧交换链后缓冲区致唤醒建链 `E_ACCESSDENIED (0x80070005)`。
- 读取 `GetCompletedValue()` 不登记事件。D3D12 在设备已移除时返回 `UINT64_MAX`。应将该值作为终态处理，并区分正常围栏完成与停止或设备移除时的释放。[D3D12 Fence 文档](https://learn.microsoft.com/en-us/windows/win32/api/d3d12/nf-d3d12-id3d12fence-getcompletedvalue)
- `[CODE_VERIFIED]` 标准 PSO 持久化通过 `ID3D12PipelineLibrary`。设备可以按支持位拒绝该能力。载入 blob 的字节要存活到 Library 引用释放，对同一个 PSO 的并发 Load 需要调用端同步。序列化快照在同步段取得，实际文件写入在同步段外。[D3D12 Pipeline Library 文档](https://learn.microsoft.com/en-us/windows/win32/api/d3d12/nf-d3d12-id3d12device1-createpipelinelibrary)
- `[CODE_VERIFIED]` `libraryLock` 串行化 PSO 读取、写入及快照。原生 PSO 创建、文件写入、等待保存线程退出及退役对象释放都在锁外。桥接仅在兄弟线程恢复后启动保存线程或回滚库。游戏侧可等待快照完成，已查仓内调用链未形成闭合等待。

- `[IDB_VERIFIED]` `0x152B2BB → 0x15D9B90 → 0x15D9460(a3=0)` 的普通帧末回收获取 manager `+0x1E0` 的原生互斥量，在锁内轮询完成值并析构已完成的批次。尚未完成时退出回收循环。 `0x15D9460 @ 0x15D953F` 的显式 Fence 等待由 `a3 != 0` 控制。 `0x15DA330` 对未完成目标登记事件并无限等待，另有调用点 `0x15829F7`、`0x1582DAD`、`0x1587174` 和 `0x15DA291`。这些地址是可取证的等待路径，单凭调用图无法确认某次卡顿命中。
- `[CODE_VERIFIED]` 自有退休队列在原生帧末返回后采样 Fence。 `gpuWaits` 计入存在已标记但 Fence 未完成条目的累计区间数，`gpuWaitMs` 是截至采样的最长该类区间（毫秒）。该队列不会在帧末等 Fence 事件。保活队列的 COM 释放在工作线程锁外执行。统计不能标识调用线程的阻塞、原生等待点或 GPU 工作时长。

## Mode 3 待提交 WPF 命令与 4K UI 资产卸载

- `[IDB_VERIFIED]` `i343::wpfrender`（`0x160F410`）录制时，经 `0x15775B0` 把原始 `ResourceWrapper*` 写入 `CommandContext + 0x40`，引用计数 `ResourceWrapper + 0x10` 保持原值。待提交 context 可保留在 `0x620C800` 和 `*(qword_5EB0898 + 1208)` 的 RB 树内。`0x15FC840` 的两处调用是 `0x1530E30` 和 `0x15314F0` 的分辨率或交换链重置，持 `qword_60AF788 + 0x1F40` 的 SRW 锁。关卡区集切换及 4K UI 资产卸载路径没有这次排空。
- `[IDB_VERIFIED]` 加载冻结（`*(qword_5EB0898 + 1348) == 1`）时，旧资产经 `0x157A700` 入原生退休队列。`0x15D9460` 清理队列时，经 `0x157A840 → 0x157A8D0 → 0x157A5D0` 释放资源。`GpuDeferredRelease` 在 `0x157A5D0` 对底层 COM 引用实施四帧保活和已提交 Fence 核验。留在 RB 树的 context 尚未提交到 DirectQueue，已提交的 Fence 可正常完成，底层资源仍可在该 context 首次提交前释放并解除 GPU VA 映射。
- `[IDB_VERIFIED]` `zone_set #4` 首帧解冻后，`0x15FE650 → 0x160F0D0 → 0x2EEAA10 → 0x15817B0 → 0x1582830` 可提交陈旧 context。若 CPU wrapper 已失效，`0x15C4380` 在 `0x15C4433` 读 `+0xBC` 时访问违规。若 CPU 页还可读，`ExecuteCommandLists` 可继续，随后 Op 9 `DRAWINDEXEDINSTANCED` 采样已解映射的 VA，触发 GPU `SM Warp MMU Fault`。这两种结果共享待提交列表跨卸载的生存期缺口。
- `[LIVE_VERIFIED]` 历史现场分别捕获 CPU `0x15C4433`，以及 GPU WPF Op 9、`0x887A0006`、27 条 `nvlddmkm Event 13` 和 Event 153。围栏退休 `overflow=0/unsafe=0`、DRED `recentlyFreed=0` 与上述未提交窗口相容。Run A 在 Mode 3 禁用 4K UI 资产后通过两关和热切，GPU 与 CPU 故障均为零。[DRED 现场](../evidence/streaming-crash-dred-live.md) · [资产门控](10-forge-display-and-timing.md#4k-ui-资产与-wpf-模式锁存)

## 设备移除后的次生异常与 DRED 采集

- `[LIVE_VERIFIED]` 设备挂起后的 CPU 访问违例都是次生结果，不是根因：Forge `+0x6DA871` 读 `0x68`；`D3D12Core+0x23BF54` 读 `0xCC`（调用帧 `Forge+0x158406A`）；`+0x15CEA92`（PID 12024）；`0x15836D7` 是 `0x15836D3` 处命令列表 Reset 之后的返回地址（PID 12704）。
- `[LIVE_VERIFIED]` 设备创建后再用 `IPackageDebugSettings::EnableDebugging` + `ASARNEXUS_ENABLE_DRED=1` 开启 DRED 无效，两个 DRED 查询均返回 `0x887A0004`。在设备创建前用 D3DConfig 应用列表对 auto-breadcrumbs 与 page-fault 设 `force-on` 后查询返回 `S_OK`：`pageFaultVA=0`、74 个 breadcrumb 节点（73 个未完成，唯一部分完成的列表为 9/22，下一操作 `DRAWINDEXEDINSTANCED`）、0 个分配节点。
- `[LIVE_VERIFIED]` 同一线程上首个 `0x887A0005` 比 DRED 的 `0x887A0006` 早 0.1166 ms；日志序号顺序与 QPC 顺序不同，排序必须按 QPC。
