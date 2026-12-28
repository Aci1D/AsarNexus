# 证据：2K / 60 FPS GPU 页错误与 DRED 实机对照（2026-12-02）

> **证据附录**：原始取证记录，按原文保留；其中的日期、基线提交和候选包均为当时的值。已沉淀的结论见 [`docs/knowledges/`](../INDEX.md) 各主题页，以主题页为准。

[纹理驻留边界](../engine/08-forge-texture-streaming.md#4-2k-驻留边界)

## 60 FPS 对照

两关均复现崩溃。同一 `AsarNexus-Independent-01` 候选，ForgeProbe SHA-256 前缀 `1ad0a33b4966ae45`，Diagnostics 前缀 `6ad24da3a7aa6785`。启动器关闭解锁高帧率，Forge `display.ini` 为 `FrameRate=60`。两场实际读取原生 `0x61E6A94` 得 `{0,0,1440,2560}`，对应 **2560×1440**。用户操作单人关卡并报告闪退。

| 关卡 | 进程与会话 | 首条材质采样 | 同轮驱动与设备结果 |
| :--- | :--- | :--- | :--- |
| 《未证实》`w1_unconfirmed_reports` | PID `52532`，Creation FILETIME `134406950090616889`，`2178ff512e254d6b8ac1dffa6347b4e5` | seq `636`，`pins=5, addedLast=16, frames=1` | 首条 Event 13 为 `14:24:20.7719812Z`，记录 `92665..92691`。DRED seq `637` QPC `452389987272` 已读到 `0x887A0006`。 |
| 《风暴前夕》`w2_campsite_return` | PID `14344`，Creation FILETIME `134406951106268939`，`bdd34ebc6af14293bfbd05f5471b736f` | seq `684`，`pins=15, addedLast=42, frames=1` | 首条 Event 13 为 `14:28:15.1000897Z`，记录 `92697..92723`。DRED seq `688` QPC `454733526641` 已读到 `0x887A0006`。 |

- `[LIVE_VERIFIED]` 两场各有 27 条 `nvlddmkm Event 13` 和 3 条 Event 153，并都记录 ESR `0x549734=0x4 0x549728=0x1c813b60 0x54972c=0x1104`。固定 180 FPS 并非这两关复现的必要条件。当前仅有各一次对照，无法据此估计帧率对复现概率的影响。
- `[LIVE_VERIFIED]` `52532` 的退休队列崩前最大采样 `pending=71`，最后为 12。`14344` 材质采样附近 `pending=16 → 395 → 62 → 53`，会话最大采样为 1,130。两场均为 `overflow=0, unsafe=0`。这些是 CPU 退休队列的采样，不能定位故障 GPU 页或 DXGI 驻留量。
- `[LIVE_VERIFIED]` `52532` 的两份转储分别在 `Forge+0x6DA871` 读 `0x68`，以及在 `D3D12Core+0x23BF54` 读 `0xCC`，后者有 `Forge+0x158406A` 调用帧。两次 CPU AV 均晚于首个已观测设备错误。两场 DRED 的两项输出均返回 `0x887A0004`，故障资源及首次异常提交仍未关联。

原始 JSONL 和转储位于本机 `%LOCALAPPDATA%/AsarNexus/diagnostics/<会话目录>/`。时间表用 UTC，现场为 UTC+8。原始日志和转储留在原目录。

## 180 FPS DRED 取证

180 FPS，环境变量方式，复现崩溃。以普通权限调用 `IPackageDebugSettings::EnableDebugging`，向新 Forge 进程传入 `ASARNEXUS_ENABLE_DRED=1`，用启动回调恢复初始线程，并读回该进程的环境。随后还原包调试注册。用户通过同一 Independent-01 附加并复现《风暴前夕》。PID `48412`，Creation FILETIME `134406957532014815`，会话 `c5942a8e0b124b379d2f50fba6ec5fa3`。实测 `2560×1440`，`FrameRate=180`。

- seq `1`，QPC `459407753049` 记录 `render.dred-enable`，三项设置返回 0。Diagnostics 初始化完成 UTC 为 `14:35:56.4689923Z`。
- seq `217` 记录 `pins=15, addedLast=42, frames=1`。驱动首条 Event 13 为 `14:36:51.4125260Z`，记录 `92731..92757`，另有 2 条 Event 153。
- seq `220`，QPC `459850959088` 记录 `0x887A0006`。`GetAutoBreadcrumbsOutput` 与 `GetPageFaultAllocationOutput` 均为 `0x887A0004`。seq `221` 的 `render.dred-complete` 证明批次写入完成。该设备的 DRED 数据不可用，进程内设置调用发生于已有设备创建之后是待验证的解释。

## D3DConfig 冷启动补采

180 FPS，设备创建前启用 DRED，复现崩溃。D3DConfig 应用列表只临时加入 Forge 的完整映像路径，`auto-breadcrumbs` 和 `page-faults` 均读回 `force-on`。仍由原启动器在 180 FPS 启动，原生视口仍为 `2560×1440`。PID `41528`，Creation FILETIME `134406958974536140`，会话 `d1c30622239d4fc0b4c4b3576526faa3`。采集后已读回应用列表为空，两项恢复 `system-controlled`。[DirectX 设置文档](https://learn.microsoft.com/windows/pix/directx-dump-files/generate-dump-files)

- `[LIVE_VERIFIED]` seq `314` 为 `pins=15, addedLast=42, frames=1`。相邻退休队列采样 `pending=0 → 422 → 30`，`overflow=0, unsafe=0`。Windows 首条 Event 13 为 `14:39:22.3965916Z`，共 27 条（`92762..92788`），另有两条 Event 153（`92761`、`92789`）。
- `[LIVE_VERIFIED]` 首个应用内 `0x887A0005` 在 seq `397`，TID `43668`，QPC `461361419543`，UTC `14:39:23.8303194Z`。`0.1166 ms` 后，同线程 DRED 读到 `0x887A0006`，seq `317`，QPC `461361420709`。CPU AV 位于 QPC `461361458954`。QPC 频率为 10 MHz，诊断日志的落盘序号与事件发生顺序不同。
- `[LIVE_VERIFIED]` 首轮 DRED 两项查询都返回 `S_OK`，`pageFaultVA=0`。两张分配名单各 0 节点。74 个 breadcrumb 节点全部可读且未截断，属于同一队列、13 个命令列表指针。73 个节点未完成，其中 72 个进度为零。唯一有部分进度的是 index `1`，完成 9 / 22，next logical index `9` 为 `DRAWINDEXEDINSTANCED`。一个已完成的 DXGI 内部列表在 index `0`。DRED 只能给出附近的命令进度，具体故障指令、资源身份和命令列表录制代次仍待证。[DRED 进度语义](https://learn.microsoft.com/en-us/windows/win32/direct3d12/use-dred)

A/B 裁决需要能关联资源与提交代次的驻留或退休事件。现有 DRED 列表不足以按指针识别出唯一一次录制。

## 隔离驻留观测候选

首阶段针对 A 分支的两个预算查询和唯一 `Evict` 调用点。在 `artifacts/tmp/forge-residency-01-src` 的独立工作树编译，从 `AsarNexus-Independent-01` 复制至 `artifacts/dist/AsarNexus-Independent-01-Residency`，仅替换 ForgeProbe 和 Diagnostics 两个 DLL。全包 11/11 个 PE32+ 均无 CLR，两个 DLL 的导出符号和序号与原包一致（5 和 15）。ABI 文件和 7 枚冻结指纹原样沿用。

- `[CODE_VERIFIED]` 三处调用点在现有 CampaignBridge 事务中逐字节核验。原始 COM 调用、返回和线程 last error 继续转发。探针记录 QPC、TID、local/non-local 的 `Budget/CurrentUsage/CurrentReservation`，以及 `Evict` 计数、HRESULT 和 pageable 指针。热路径写有界标量缓冲。首次 `_com_error` 或设备移除观测冻结，由诊断路径写 JSONL。
- 首轮日志的 `installedQpc` 到 `freezeQpc` 才是覆盖窗口。需要检查 `dropped`、`unsettled` 和序列覆盖。指针序列与命令列表录制代次尚未做配对，非零计数不足以证明 A。
- 本轮核销 `FT-GL-01..05`、`FT-RD-01..03`。安装沿用已核验的补丁事务，采样无引擎写入和 COM 额外引用。发布门禁、NativeTests 12/12 与 test-host 异常及正常退出采集通过。启动实机停点见下节。

## 隔离包实机停点

- PID `41744`（`fd4604d6511e42c998b32826e21e5b2e`）安装了 120 处桥接补丁，随后以退出码 1 结束。未记录目标关卡切换、设备移除或异常转储。
- PID `48372`（`ce267e1ae7304196aa6825508a893d7c`）在 `WaitingForMainMenu` 期间收到 UWP `application.suspending`。既有恢复命令返回 `state=1, S_OK`，本场随后由启动器取消。该轮的启动清理出现 `CAMPAIGN_ROLLBACK_UNCONFIRMED`。
- 冷启动重采 PID `47488`，Creation FILETIME `134406966304152070`，会话 `049a8a0b68554e2d90080ad6196a7ea4`。两份隔离 DLL 已加载，补丁事务安装成功，原生视口为 2560×1440。用户点击存档后留在菜单。Agent 在 `14:50:52.1775910Z` 进入 `ApplyingCampaignMenu`，约 60 秒后开始撤销，最终 `CAMPAIGN_BOOTSTRAP_MENU_TIMEOUT`。最后一次 op 12 为 `menuPhase=3, registryPhase=3, reportPhase=0, soloPhase=0, titlePhase=3, mainMenu=False, screen=True, node=3916597022`。没有进入目标关卡、设备移除或冻结环输出。原包 Agent 日志在 `13:00:04.4814399Z` 也有同错误码及相同阶段组合，节点为 `403847147`。菜单超时的根因与存档是否曾被原生读取仍未证实。

隔离取证未获得可用的 `Evict` 样本，A/B 根因未裁决。按用户要求停止实机与探针工作。生产修复规格暂缺归因依据。

