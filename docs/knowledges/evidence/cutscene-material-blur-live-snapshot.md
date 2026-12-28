# 证据：《未证实》过场材质模糊现场内存快照（2026-12-02）

> **证据附录**：原始取证记录，按原文保留；其中的日期、基线提交和候选包均为当时的值。已沉淀的结论见 [`docs/knowledges/`](../INDEX.md) 各主题页，以主题页为准。

> 日期：2026-12-02（Asia/Taipei）｜基线：`main @ 6f0b95e`（含 `9772e52` UR-2 交付）

> 双库复核确认，`0xA48EF0` 的职责是读取实例树。Forge 缺失 `0x5A3C720` 的定义键到 Streamer 资源请求的接线。普通战役的低档分布仍需按同一工单关联区域、距离、注册与上传。[双库实证](../engine/08-forge-texture-streaming.md)

---

## 1. 实机现场概况

- **受测运行实例**：用户于 `2026-12-02 12:13–12:58` 实机运行 `Halo5Forge.exe`（`PID = 2096`）与 `halo5server.exe`（`PID = 15032`），加载合作战役《未证实》（`w1_unconfirmed_reports`，诊断包 `%LOCALAPPDATA%\AsarNexus\diagnostics\d48207eefb9e430fa7550923da1173f4\render-2096.jsonl`）。
- **UR-2 通过原 2K 崩溃检查点。** `[LIVE_VERIFIED]` `6f0b95e`（含 `9772e52`）通过之前曾记录 `nvlddmkm Event 13` / `0x887A0006` 的《未证实》检查点。`render-2096.jsonl` 第 `3401` 行（序列 `2617`、帧 `73,081`）为 `GpuDeferredRelease pending=0, overflow=0, unsafe=0, released=10966`。
- **过场定义钉住未进入现役预测。** `[LIVE_VERIFIED]` `[IDB_VERIFIED]` `[CODE_VERIFIED]`
  - `render-2096.jsonl` 中首 `83` 条 `render.material-pin-streaming`（序列 `1121..2843`）均为 `pins=11, addedLast=0, added=0, frames=0`。`notMaterial` 从 `6,598` 累增至 `547,798`，`notLoaded`、`walkStops` 均为 `0`。
  - 被动只读快照为 `1.38 GiB / 5.00 GiB`，占纹理池的 `27.7%`。`Streamer+0x108` 的 `2,547` 个位图资源节点有 `2,213` 个 `loaded < max - 1`，`1,608` 个 `loaded <= 0 && max > 1`。桶 1 为 `0`，距离桶 3 为 `0x340`（`52 MiB`）。
  - 现役探针只把 `0x5A3C720` 中的 `'mat '` 送入原生帧列表。现场 11 项是 `'bipd'/'scen'`。后续按 X1 原版接回定义依赖，普通场景按同窗资源证据核验。[现役 `MaterialPinStreaming.cpp`](../../../native/forge_probe/graphics/MaterialPinStreaming.cpp)

---

## 2. 现场被动只读内存快照完整证据（`Halo5Forge.exe PID = 2096` `[LIVE_MEM_VERIFIED]`）

> 取证方式：仅使用 `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, FALSE, 2096)` + `ReadProcessMemory` 并在 `finally` 中立即 `CloseHandle`；零调试附加、零挂起线程、零内存写入、零管道接入、零启停进程。

### 2.1 模块基址与流送池全局用量（`Streamer @ 0x6CB5A40`）
- **`Halo5Forge.exe` 基址**：`0x7FF6CB3C0000`（镜像大小 `0x751A000`）；`AsarNexus.ForgeProbe.1fa9843a0a7d27d7.dll` 基址：`0x7FFE5EB90000`（大小 `0x34F000`）。
- **`AsarMaterialPinStreamingState`（Probe RVA `0x25D2A0`）**：`magic = 0x534D5041`, `installed = 1`, `lastPins = 11`, `addedLast = 0`, `added = 0`, `frames = 0`。
- **流送预算与桶用量**：
  - `0x6CB5940 + 0x48 = 0x140000000`（`5.00 GiB`）；
  - `Streamer @ 0x6CB5A40`，`budget (+0x00) = 0x14000`（`81,920 × 64 KiB`），`used (+0x08) = 0x5893`（`22,675 × 64 KiB ≈ 1.38 GiB`），`prio 1 (+0x20/+0x28) = 0`，`prio 2 (+0x38/+0x40) = 0x115B`，`prio 3 (+0x50/+0x58 distanceReqs) = 0x340`，`prio 4 (+0x68/+0x70) = 0x25F3`。
  - 预测帧指针 `st+0x200` 指向的帧为 `distanceReqs = 116`（`26` 个 `(pos, rad)` 簇），`pinnedMats = 0`，`cam_pos = (210.03, -509.57, -147.97)`。
  - 位图树 `st+0x108` 的 `2,547` 个节点中，`2,213` 个 `loaded < max - 1`，`1,608` 个 `loaded <= 0 && max > 1`。
- **`TagPool @ base + 0x5F20768`（字段校验）**：`rowBytes (+0x20) = 0x58`（`88` B），`count (+0x4C) = 50,378`，`storage (+0x58)`，槽索引 `tagHandle >> 15`。对照真 `'mat '` 标签（`0x3a79f4f4`, `0x58bd318e`, `0x59a03354`）实测 `*(uint32_t*)(groupPtr + 0x0C) == 0x6D617420 ('mat ')`、`*groupPtr = "material"`、`rootPtr vtable RVA = 0x361E0A0`。

### 2.2 双红黑树对比与 `0x5A3C720` 全部 `11` 个过场钉住节点
- **`0x5A3C720`（Tag 定义钉住树）**：`size = 11`，节点布局 `+0x1C uint32 tagHandle, +0x20 int32 variant, +0x24 uint32 pinCount`。
- **`0x5A3C730`（运行时实例钉住树）**：`size = 0`（空树）。
- `0x5A3C720` 当前全量 `11` 项及其 `objDef+188 (hlmt) -> hlmt+44 (mode) -> bitm` 在 `Streamer+264` 上的实时 `(loadedMip, desiredMip, maxMip)` 状态：

| 过场对象 / Puppet | `0x5A3C720` 钉住项 `(tagHandle, var, pin)` | `group+0x0C` | `hlmt (+188) -> mode (+44)` | 实时位图流送状态（`Streamer+264`） |
| :--- | :--- | :---: | :--- | :--- |
| `PUPPET[7..9]`（未入镜预备，`hidO=1`） | `0x589cb14d` (`var=0,1,2`, `pin=1`, ×3) | `'bipd'` (`0x62697064`) | `0x4f6e9ef1 -> 0x4f6f1ef2`（18 材质 / 66 位图） | **48 个 `(-1, -1, 2..4)` + 18 个未注册（0 个已流送）** |
| `PUPPET[4]`（未入镜预备，`hidO=1`） | `0x6259c4c7` (`var=0`, `pin=1`)<br>`0x4dd69bc1` (`var=3`, `pin=1`) | `'bipd'` (`0x62697064`) | `0x4d5a9ac9` / `0x4dd71bc2 -> 0x4d5b1aca`（6 材质 / 22 位图） | **15 个 `(-1, -1, 2..4)` + 7 个未注册（0 个已流送）** |
| **`PUPPET[6]`（当前在镜，`OBJ[102]`，`hidO=0`）** | **`0x608dc12f` (`var=0`, `pin=2`)** | **`'scen'` (`0x7363656e`)** | **`0x4beb97eb -> 0x4bec17ec`（12 材质 / 12 位图）** | **12/12 个全部卡在 `(0, 0, 3..4)`（最低 Mip 0，肉眼模糊）** |
| 其余 `5` 个过场布景 | `0x56402c94` (`var=-1, pin=1`) 等 5 项 | `'scen'` (`0x7363656e`) | 各自 `hlmt -> mode` | `0x56402c94` 含 1 个 `(-1, -1, 3)` 和 4 个 `max-1`，其余 4 项观测达 `max-1`。具体请求来源待同窗对证。 |

---

## 3. 现场与双库对照的流送坐标

### 3.1 探针侧局部假设缺口：[MaterialPinStreaming.cpp](../../../native/forge_probe/graphics/MaterialPinStreaming.cpp)
- **`pinnedTags`（第 168–170 行）**：仅读取 `node + 0x1C (tagHandle)`，未读取 **`node + 0x20 (int32_t variant)`**。
- **`material`（第 128–132 行）**。仅在 `group+0x0C == 0x6D617420 ('mat ')` 时入队。`ComposerShow::Enter`（`0x71C090 → 0x705700 → 0x705770 → 0xA48970`）写入的 `'bipd'/'scen'` 定义在当前实现走 `Verdict::Other`。

### 3.2 定义与运行实例的原生入口

- `[IDB_VERIFIED]` `0x5A3C720` 保存 `(TagPool handle, int32 variantIndex, pinCount)`，由 `0x705770 → 0xA48970` 和脚本 `0x8F8520` 写入。零售 Forge 的引用与写入体缺少定义资源登记。X1 的同类定义钉住走 `0x931C94 → 0x9321CC`，由 `Streamer+0x300` 提供给 worker。
- `[IDB_VERIFIED]` `0x5A3C730` 保存 `object_data` 句柄。`composerpuppet` 的 `0x70D9A1` 在 `Player` 及 `Pin Textures` 标志门内经 `0xA48FD0` 写入，另有 `0x2071AD2` 实例入口。Path 5 由 `0x949C29 → 0xA48EF0` 扫此树，`0x948400` 访问对应的 TLS 实例表。现场树空时 `0xA48EF0` 原样退出。X1 对应入口同样消费实例句柄。[双库对照](../engine/08-forge-texture-streaming.md#2-composer定义钉住与实例钉住)

### 3.3 原生常规流送（`0x9493FD -> 0x2A1A170`）兜底失效点
1. **隐藏预备期被距离路径跳过（`0x949477`）**。未切镜的过场角色（`PUPPET[4]`、`PUPPET[7..9]`）处于 `*(obj + 24) & 1 != 0`（`hidO = 1`）。`0x2828B60` 的隐藏判定使 Path 1 跳过该实例。
2. **在镜小包围球命中第 0 档（`0x2A1A663..0x2A1A6B7`）**。在镜的 `PUPPET[6]`（`scen 0x608dc12f`）距相机 `10.53 m`、包围球半径 `0.470 m`，计算覆盖率约 `211.6`。阈值表 `0x39CDA40` 为 `[128, 256, 512, ...]`，故 `desiredMip = 0`。[公式与 X1 对照](../engine/08-forge-texture-streaming.md#3-区域距离预算和上传)
3. **钉住推送目标（`0x2A1A25D`）**。帧 `+0x18` 的标签经通用依赖解析后，已注册位图由 `0x2A19BE0(streamer, bitmRes, 8, 1)` 向桶 1 请求至 `min(8, maxMip - 1)`，随后按原生预算裁剪与升降档。[登记与调度](../engine/08-forge-texture-streaming.md#21-forge-预测提交与资源登记)

---

## 4. 原生多路径线索与参考样本（`forge.i64` + `x1.i64` `[IDB_VERIFIED]`）

- `[IDB_VERIFIED]` Forge `0x949350` Path 3（`0x949852..0x9498A4`）用本机玩家外观选择形成 `(tagHandle, variant string_id)` 列表，解析对象与变体后调用 `0x6DC1C0`。该列表没有从定义树输入的入口。Path 4 另有当前模式、配置、人数的门槛，Forge 的短期材质生产端为空实现。[五条路径与门控](../engine/08-forge-texture-streaming.md#1-收集入口和五条路径)

---
