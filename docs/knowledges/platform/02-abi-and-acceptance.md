# 02｜原生 ABI 索引、`ShaderTools` ABI、转换器契约与验证入口

> 跨进程结构体的唯一真相是 [`native/include/AbiContracts.h`](../../../native/include/AbiContracts.h)：每个结构体紧随 `static_assert(sizeof/offsetof)`，编译即校验。本页按管道分组索引，数字以头文件为准。

---

## 1. 唯一权威 ABI 真相源（Single Source of Truth · A 类硬契约）

当前共 **59 个结构体、282 条 `static_assert`**（2026-12-20 按源码复核；旧文档中的 58/280 写于 2026-11-22，次日提交 `e84cdcb` 新增了 `PerfOverlayOptions`（16 B，2 条断言））。托管侧编解码由 `AsarNexus.V2.Tests` 的固定字节向量覆盖。

- **Forge 持久探针管（4 结构体）**：`ProbePipeEnvelope` (16B) + `ProbeFrame` (67624B) = `ProbePipeMessage` (67640B)；`ProbePipeInit` (520B)。
- **战役选项载荷（4 结构体）**：`DisplayOptions` (32B)、`SpartanChoiceOptions` (24B)、`InputBindingOptions` (20B)、`PerfOverlayOptions` (16B)。
- **Forge 合作大厅与会话授权（`op 39`，32 结构体）**：`CoopBridgeCommand` (72B, Action `1..4`) / `Event` (304B) / `Observation` (4944B) / `EndpointOwner` (24B)；Action 26 `Endpoint` (24/96/104/1800B)；Action 27 `LobbyGrant` (96B 命令 + 48/56/72B 应答)；Action 28 请求邮箱 (24/32/48B)；Action 29/30 `ServiceLink` 钩子 (24/560/4576B)；Action 31 `CoopUpdate` (24/40B)；Action 34 `GameSessionGrant` (488B 命令 + 56/160/64B 应答)；Action 35 `JoinHandleGrant` v2 (104/128B)；Action 36 `LanJoin` (88/96/408B)；Action 37 `SessionDocumentBoundary` (24/432/3600B)。（Action `5, 32` 已于 `f47c775` 移除。）
- **Forge 客户端 TMS（`op 49`, `pack(1)`, 3 结构体，`4a20d3a` 精简为纯本地权威）**：仅保留 `Action 3` (`ConfigureBridge`, `TmsClientConfigureCommand` 552B, `LocalOnly=2`)、`Action 4` (`ForceRecheck`, `TmsClientCommand` 16B) 与 `Action 6` (`ObserveEvents`, 16B)，统一返回 `TmsClientEventReply` (64B)。Action 6 的 `flags=0` 只读取脏位和成功写入序号。确认使用 bit 1、bits 8–12 的槽位掩码，以及 `waitTimeoutMs` 携带的 `saveCalls` 截止序号。（`TmsQuotaAbi` / `CloudUploadCommand` / `TmsClientReply` / `Actions 1, 2, 5` 已移除；进程内 `ForgeSaveGameMetadataAbi` 固定 128B，`+0x28` Windows `FILETIME`。）
- **诊断共享内存（5 结构体）**：`asar::Event` (32B)、`CrashSnapshot` (1408B)、`Shared` (22336B)、`Init` (2312B)、`GameInit` (2072B)。
- **LocalDS 独立三管道（`pack(1)`, 11 结构体 — 100% 沿用既有 ABI，零新增 `modeFlags`）**：
  1. `asarnexus-ds-*`：`ReportFrame` (`DSR1` 508B，含 bit 11 `0x0800 kDsReportFlagCampaignWon`) + `ProtocolCommand` / `ProtocolCommandV2` (`DSC1` 64B / 80B，`v2` `peerCount` `+56`、`peerIpv4s` `+60`、`reserved` `+76 == 0`)；
  2. `asarnexus-ds-platform-*`：`DPA1` `Header` (64B)、`HeaderV4Tail` (32B)、`HeaderV4` (96B)、`Ack` (64B)、`AckV4` (96B)、`Expectation` (356B)；
  3. `asarnexus-ds-tms-*`：`DtmsRequestHeader` (`DTMS` 48B) / `DtmsResponseHeader` (`DTMR` 32B)。
- **进程内 `AsarNexus.ShaderTools.dll` ABI（4 枚 `extern "C" __stdcall` 导出，`native/shader_tools/ShaderTools.cpp:18-27`）**：
  - `HRESULT AsarShaderHash(const uint8_t* data, uint32_t size, uint8_t* hash)`（DXBC 零售哈希）；
  - `HRESULT AsarShaderOpen(ID3D11Device** device)`；
  - `void AsarShaderClose(ID3D11Device* device)`；
  - `HRESULT AsarShaderValidateSession(ID3D11Device* device, const uint8_t* data, uint32_t size, uint32_t expectedVersion, const Binding* expected, uint32_t count, Validation* result)`（由 `AsarNexus.Converter` 经 `NativeLibrary` + `delegate* unmanaged[Stdcall]` 零反射调用）。

---

## 2. 深度源码复查与已落地工程冻结项

1. **`op 47`（`CoopSession*`）与 `op 48` / `op 4, 21, 25, 29, 43` 清理闭环**：
   - `CoopSession*` 与 `OfflineGameSession+0xD0` 钩子已彻底删除，服务 Action 37 的 4 处 `DedicatedJoin` 只读观测桩已独立为 `CoopHandoffObserver.cpp/.h/.asm`；
   - `f47c775` 清理零调用 `ProbeFrame` ops `4, 21, 25, 29, 43` 与 `op 39 Actions 5, 32`；`4a20d3a` 清理 `op 49 Actions 1, 2, 5`。
2. **三项原生诊断与编译保留红线**：完整保留 `CampaignRequestIdentity.h`、`DredObservation.h`、`GpuResourceObservation.h` 以及 `Diagnostics.dll` 全部 **15 个导出符号**。
3. **`ProbePipeWorker` 非阻塞化与自设锁清零（Step 02 已闭环）**：
   - `CoopBridge` `Action 2/3/4` 保持非阻塞队列 + `events[64]` 确认 + 空大厅持续撤防（`CoopCoreLobbyLan.h:6-11` + `CoopBridgeQueue.h:51-54`）；
   - 历史 V1 `CoopLanJoin`（`Action 36`）在 `ProbePipeWorker` 单线程上的 `WaitForSingleObject(..., INFINITE)` 阻塞已于 Step 02 彻底消除，现由 `CoopLanJoinQueue.h:46-65` 非阻塞返回 `ERROR_IO_PENDING` 并由 `CoopGrants.cpp` 单测锁死。
4. **PE 镜像指纹严格化**：`native/include/ImageProfiles.h` 与 `NativeBinaryFingerprints.cs` 两处 7 枚 PE32+ 指纹必须保持一致（`engine/00` 为人工维护的说明），彻底移除 `Machine == 0 || Magic == 0` 豁免。
5. **转换器与双形态运行库契约**：
   - 8B `DuplexControlProtocol`（`0x584E`, `v1`, `Kinds 1..4`, `512 KiB`）与 5 项 `WorkerMessages` 动词；
   - `winsqlite3.dll` 3 DB（`H5IX`/`H5FG`/`H5PL`）+ 0 字节 `"\0"u8` 哨兵 + 8 PC / 3 DS 内嵌资源 + 11 具名检查点 Key；
   - `DsManifestStore` 0 `.sha256` 侧车 + `runtime.lock`（写 `FileShare.None` → `DS_RUNTIME_IN_USE` vs 读 `FileShare.Read` → `DS_RUNTIME_LOCK_CONFLICT`）+ 跨卷 `X1RelativeRoot`；
   - Tier A 无损并行转换与单遍 `ModuleWriter`（实测 754/754 逐字节金样一致、0 缺失 AppContainer ACE、Stage 3 后自动退出临时 Forge）。

---

## 3. 验证入口

构建命令见 [README](../../../README.md#从源码构建)。

| 检查 | 入口 | 覆盖 |
| :--- | :--- | :--- |
| 原生 | `AsarNexus.NativeTests.exe`、`InjectorHost --self-test-game` / `--self-test-game-exit` | 原生逻辑测试、异常与退出采集 |
| ABI | 编译期 | `AbiContracts.h` 的 `static_assert`；托管 Wire 金样在 `AsarNexus.V2.Tests` |
| 托管 | `dotnet run --project tests/AsarNexus.V2.Tests` | 协议、房间、存档、转换器与界面 |
| NativeAOT | 三个 EXE 的 `--self-check-aot` | 裁剪与 AOT 后的序列化、资源与界面自检 |
| 实机 | 真实 `Halo5Forge.exe` / `halo5server.exe` | 结论区分原生消费证据、传输/编码证据与画面观察 |