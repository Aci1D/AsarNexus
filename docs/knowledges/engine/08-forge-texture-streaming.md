# 08｜Forge 与 X1 的原生纹理流送

> 2026-12-02（Asia/Taipei）｜Forge 1.194.6192.2，X1 零售 1.1.31695.21。下文地址均为对应模块 RVA。[门禁与 PE 指纹](00-binary-fingerprints-and-abi.md) · [PID 2096 现场记录](../evidence/cutscene-material-blur-live-snapshot.md)

- `[IDB_VERIFIED]` `Halo5Forge.exe` 输入 SHA-256 为 `d4cbaf4d675e3cf61a215944c8e75f60afb1313fa71632c2c607c2aa33f1ee61`，`game_Release.exe` 为 `9faf8f8a9eeb2371e094059ed19754fbf58562ce5e71525ed88884434f36d7d2`。函数角色按调用与字段读写识别。

## 1. 收集入口和五条路径

`[IDB_VERIFIED]` Forge `0x949350` 唯一静态代码调用来自仿函数 `0x948470 @ 0x948499`（vtable `0x33C8800 + 0x10`）。`0x947C20` 由 `game_tick @ 0x1363DA6` 及 `0x5E6850` 的四个加载侧位置调用，经过 `0x947460 → 0x945FE0` 构造工单交虚表派发。仿函数将自身 `+0x08` 的 vector 传给收集器。X1 同型链为 `game_tick @ 0x618F3E` 或 `0x5C5768 → 0x936044 → 0x9360FC → 0x93618C`，vtable `0x2ACDCC8 + 0x10 → 0x9B74A0 @ 0x9B74C9 → 0x63496C`。这是游戏更新或加载请求发起的预测，实际发布和 worker 调度各有节拍。

`[IDB_VERIFIED]` 两端构造的每条记录是 8 字节 `(tagHandle, variant string_id)`，由本机玩家索引 `0` 的三条角色/外观选择记录产生。Forge `0x947C9C..0x947D30` 调 `0x132ECD0(0,…)`，遍历三个 24 字节子项，跳过类型 `3` 和无效标签，经 `0x13D7280` 解开选择记录，取 `+0` 的 TagHandle、`+8` 的 string_id；X1 `0x1E722CB..0x1E7231C` 同样构造三选项的 vector。Forge `0x13610D0` 和 X1 `0x660760` 有同类 TLS/场景类型门槛，条件未满足时仍可发布空 vector。收集器另有场景地址守卫（Forge `0x5A62538`，X1 `0x4D69298`）。

| 路径 | Forge | X1 对照与实际输入 |
| --- | --- | --- |
| 1．对象距离 | `0x9493F6..0x94955E`，`0x2882600` 起遍历对象，`0x949470 → 0x2828B60` 跳过隐藏实例，`0x6DCAA0 → 0x946600/0x9464E0` 生成位置、半径、材质需求 | `0x6349E1..0x634AB2`，同样跳过隐藏对象（`0x634A18 → 0x6347D4`）并收集可用的运行时对象 |
| 2．效果距离 | `0x949565..0x94966B`，走 TLS 效果实例，`'effe'` 当前事件中的材质经 `0x2A18B90` 进入距离向量 | `0x634AB2..0x634B81`，同样扫描活动效果事件并经 `0x6359AC` 提交 |
| 3．玩家外观 | `0x94968B..0x949B28`，玩家迭代器 `0xAD08A0/0xAD1E00`。有有效对象时收集本机玩家及配装。无对应对象（`0x1318950 == -1`）且 `0x13610D0` 真时，用 `a1` 选项和当前配装生成预取材质 | `0x634BA6..0x634D0F`，有实例走配装，无实例分支在 `0x1D9E48C..0x1D9E503` 处理同型选项（`0x660760` 为真），`0x8CEDD8` 查变体，`0x931E20` 展开 |
| 4．模式门控的玩家材质预热 | `0x949B3E..0x949B9F` 同时要求游戏引擎类型 `4`（`0x1366530`）、引擎配置标志为真（`0x139F470 → 0x13AB860`）和玩家计数 `<= 8`（`0x133FBD0`）。逐个提交参数 `playerDatum+0xE8` 到 `0x13203E0`，后者只有 `B0 01 C3`，返回成功 | 同样三重判断（`0x63496C` 尾部、`0x1D9E6A4`）。`0x216DFD0 → 0x88F2A8` 按玩家的角色、配装和模型变体选材质，`0x280376C` 把材质键加入或刷新 `Streamer+0x280` 短期请求。返回值汇总是否已就绪。两端下游均保留该队列的消费 |
| 5．运行实例钉住 | `0x949BED..0x949C8D`，`0xA48EF0 → 0x948400` 访问对象实例，结果经 `0x9463D0 → 0x9462C0 → 0x2A19930` 进入本帧优先请求列表 | `0x634D68..0x634D8D`，`0x9AC2C4 → 0x1F9DA40` 从实例树收集对象及适用附属对象，`0x916354` 提交到预测 |

- `[IDB_VERIFIED]` Forge `0x47363BC`（Path 3）、`0x47363BF`（Path 1）、`0x47363C0`（Path 2）加载字节均为 `1`，各自只找到预测函数的读引用。`0x47363BD/BE` 为 `FF FF`，所查代码无对应门控引用。Path 4 使用上表运行条件，Path 5 通过外层场景守卫后执行。X1 `0x63496C` 没有 Forge 这三枚逐路径字节测试，Path 4 保有原生条件与实现。`0x47363C1` 属于 Forge `0x947C20` 的一次跳过逻辑，会清零，与前三项是不同的入口条件。
- `[IDB_VERIFIED]` Forge Path 3 在 `0x949852..0x9498A4` 遍历玩家选项并由 `0x9498A4 → 0x29EFB20(...,'obje')` 查定义。`0x9498C3 → 0x2825880` 将 string_id 解析为 hlmt 的有符号变体索引，`0x949909 → 0x6DC1C0 → 0x6DC020` 枚举选中渲染模型区段的材质，`0x945ED0` 构造的回调在 `0x9483E0` 调用 `0x2A19930`。这个输入来自玩家外观选择，无 `0x5A3C720` 合并点。现场 11 个定义树键没有通过该树进入 Path 3，个别标签是否也由独立的玩家来源提出属于运行时问题。
- `[IDB_VERIFIED]` Path 4 的缺失是生产端。Forge 读取引擎类型字节 `0x5FA9B50`、当前引擎配置对象的 `+0x08` 字节，以及 TLS 玩家计数。满足门槛才遍历 `playerDatum+0xE8`，没有静态默认启用字节。X1 `0x280376C` 在 `Streamer+0x240` 的原生临界区登记 `{material, age/ready}`，刷新低 31 位，保留就绪位。X1 `0x61F360` 和 Forge `0x2A1A170` 都按原生调度周期递增年龄，`age <= 5` 时消费，以位图最高可用档和 pending 状态汇总 ready，超过窗口移除。Forge 的空实现还被 `0x2071DC9/0x2071F0B` 当布尔就绪条件使用。 `[UNVERIFIED]` PID 2096 是否满足三重门槛及会覆盖哪些普通场景材质。
- `[IDB_VERIFIED]` Forge `0x1369C30` 换图初始化先在 `0x1369C9B` 调 `0x1366740(0)` 清引擎类型，再从当前 `GameOptions` 的 variant 经 `0x139DDD0` 读取有效的 `1..4`，在 `0x1369CE0` 构造对应引擎。值 `4` 走 `0x1365370 → 0x139E2B0`，由 `0x13653D9` 写 `0x5FA9B50`。工单入口 `0x947C20` 另受 `0x50B48C0` 就绪字节与 `0x47363C1` 一次跳过控制。工单完成时 `0x948470` 写 `0x5A15620=1`，跳过工单的路径也写 `1`。因此该完成字节只能说明这轮入口已处理，资源图发布必须另查。

## 2. Composer、定义钉住与实例钉住

- `[IDB_VERIFIED]` Forge 定义路径的实 RVA 是 `0x71C090 @ 0x71C280 → 0x705700 → 0x705770 @ 0x705816 → 0xA48970`。在 `0x705770`，选入组成项类型 `1`、puppet 定义标志 `+0x14 & 0x1000`、标签有效且 `& 2 == 0` 时，经 `0x2825880` 解析 string_id，向 `0x5A3C720` 增加 `(TagPool handle, int32 variantIndex)` 的引用计数。节点键在 `+0x1C/+0x20`，计数 `+0x24`。脚本入口在 `0x8F8520` 的 `0x927416/0x92754C` 绑定同一写入函数。原生引用为初始化、增计数、减计数（`0xA49050`）、清图和销毁。零售 Forge 的图像交叉引用及这些处理体中未发现定义树的纹理预测消费者。
- `[IDB_VERIFIED]` X1 `0x6F8C40` 受 `0x940730/0x941034/0x941A74` 等 show 生命周期调用，保留同样的 `0x1000` 与 `& 2 == 0`，经 `0x8CEDD8` 解析变体，进/退走 `0x931C94/0x931D78`。对显式变体的有效 `'obje'`，`0x931E20 → 0x932038` 展开 `hlmt → mode` 的所选 model regions/permutations 到材质。回调 `0x93219C → 0x9321CC` 在 `Streamer+0x2C0` 原生临界区向 `+0x300` 对资源依赖键加引用计数，`0x93228C → 0x9322BC` 对称减计数并在归零时移除。对 `variantIndex == -1` 或非对象类型，直接登记原标签，由 `0x88DD24` 所在链路解析资源依赖。X1 `0x61F360` 消费 persistent keys。Forge `0x2A1A170` 保留同型 `+0x300` 和帧级列表的消费者，现有定义写入函数只操作另一张 `0x5A3C720` 树。
- `[IDB_VERIFIED]` 两端 puppet 实例路径都在定义 `& 2`（`Player`）的分支内检查 `& 0x1000`（`Pin Textures`）。X1 `composerPuppetFlags` 名称表 `0x4743990` 的第 1/12 位分别对齐这两项。Forge `0x70D5F0 @ 0x70D98C/0x70D9A1 → 0xA48FD0` 从对象 datum 取有效句柄地址，另一调用点 `0x2071AD2` 传的是实例记录内的句柄地址。 `0xA48640` 解引用该指针后写入实例树 `0x5A3C730`。X1 `0x6F7F28 @ 0x1DD44E5 → 0x1FF61E4` 写入对应的实例 set `0x548FD08`。这与定义路径的 `& 2 == 0` 分工相配。
- `[IDB_VERIFIED]` Forge `0xA48F1E` 和 X1 `0x9AC2F0` 读取各自实例树，回调各自解析 TLS `object_data` 句柄（Forge `0x948416/0x94842B`，X1 `0x1F9DA56/0x1F9DA6B`），再补适用的附属对象。Forge 空树通过比较 `head->left == head` 退出。两个键域职责一致，Forge 的移植差异落在定义钉住的资源登记边上。
- `[IDB_VERIFIED]` Forge 定义 pin 节点的 `+0x20` 已是解析后的索引。 `0x2825880 → 0x2820190` 的入参才是 string_id，零值会采用 `obje+0x9C` 的默认 string_id，无匹配时也可重试默认；无有效模型或无匹配时返回 `-1`。 `0x6DC290` 接受适用的 `0..variantCount-1`，`-1` 直接过范围检查失败。对显式 pin，X1 的 `-1` 语义是走通用依赖登记。
- `[IDB_VERIFIED]` X1 `0x931C94` 的定义 pin 分支契约：仅当 `variantIndex == -1` 或标签不继承 `'obje'`（`0x6F626A65`）时直接登记原 `tagHandle`（`0x9321CC`）；一旦满足 `'obje'` 且 `variantIndex != -1`，即进入 `0x931E20 → 0x932038 → 0x932878`，若对象缺少 `hlmt`（`+0xBC`）、模型缺少 `mode`（`+0x2C`）或 `variantIndex < 0 || variantIndex >= variantCount`，均执行静默空操作并销毁回调，绝不回退登记原 `tagHandle`。
- `[IDB_VERIFIED]` Forge `'obje'` 组继承表与无锁只读核验边界（`0x29EFB20` / `0x29EDCD0` / `0x29EE960` / `0x29F4C00`）：
  1. `0x29EFB20(const uint32_t* pHandle, uint32_t groupTag)` 返回 Blofeld 根定义指针 `rootPtr`（等价于 `88 B` `TagPool 0x5F20768` 行 `+0x28` 所存指针，如传给 `0x6DC1C0` 的 `objDef`，其 `*(uint32_t*)(rootPtr + 0x0C) == handle`）。
  2. 全局快表 `qword_6C0B500` 在地图加载起点 `0x2A0A7DD` 清零，并在冷同步 `0x2A0C1F4 → 0x29EF490` 填充 `fastTable[handle >> 15] = *(row + 0x28)`。当且仅当只读同时满足：`fastTable != 0`、`TagPool (0x5F20768)` 行合法（`stride == 88`、`index = handle >> 15 < count`、`*(uint16_t*)(row + 0x00) != 0`、`*(uint32_t*)(row + 0x00) == handle`、`*(uintptr_t*)(row + 0x08) == 0`、`(*(uint16_t*)(row + 0x50) & 0xC018) == 0`、`*(uint8_t*)(row + 0x40) != 0 || *(int32_t*)(row + 0x3C) == 3`、`rootPtr = *(uintptr_t*)(row + 0x28) != 0`、`fastTable[index] == rootPtr` 且 `*(uint32_t*)(rootPtr + 0x0C) == handle`），即可在不调用 `0x29EFB20` 的情况下对齐已发布快路径，完全避开 `0x29EDCD0` 临界区（`0x29EE4A0`）与 `0x29EA9E0` 同步加载。注意当 `fastTable != 0` 时 `0x29EFB20` 自身会跳过 `groupTag` 校验，因此 `'obje'` 继承必须单独核验 `row + 0x20`。
  3. `row + 0x20` 指向全局 `tag_group` 表 `[*(0x6CB5650), *(0x6CB5658))` 中的表项，表项步长固定为 `1616`（`0x650`）字节：`+0x0C` 为本组 FourCC `groupTag`，`+0x10` 为直接父组 FourCC `parentGroupTag`（根组为 `0xFFFFFFFF`，例如 `'bipd' → 'unit' → 'obje'`、`'scen' → 'obje'`）。
- `[IDB_VERIFIED]` Forge `0x6DC1C0` 变体材质枚举 ABI：
  - 原型为 `void __fastcall EnumObjectVariantMaterials(const void* objDef /*RCX*/, int32_t variantIndex /*EDX*/, void* stdFuncHolder64 /*R8*/)`，入口前 16 字节为 `48 8B C4 4C 89 40 18 57 48 83 EC 70 48 C7 40 A8`。
  - `0x6DC1C0` 经 `0x1105050` / `0x29EE670` 解析 `objDef + 0xBC`（`hlmt`），`0x6DC020` 同样解析 `hlmtDef + 0x2C`（`mode`）并调用 `0x6DC290`（当 `fastTable != 0` 时 `0x1105050` / `0x29EE670` 为无锁数组直读；提前以同一只读核验预检 `hlmt`/`mode` 可彻底规避 `0x29EDCD0` 锁与加载路径）。
  - 对传入的 `64 B std::function`（`R8`）：当 `impl = *(R8 + 0x38)` 为内联 `impl == R8` 时，`0x6DC1C0` 调 `vt[0](impl, &localFunc)` 拷贝栈副本，随后 `0x6DC020` 对每个选中 `'mat '` 调 `vt[2](localImpl, &matTag)`，且 `0x6DC020` 与 `0x6DC1C0` 退出前均无条件调 `vt[4](impl, impl != holder)` 并把 `*(holder + 0x38)` 清零（按值销毁契约；循环调用前必须重设 `holder[7] = &holder`）。
- `[CODE_VERIFIED]` UR-2 的 `MaterialPinStreaming.cpp` 在 `0x949C29` 先调用实例回调，再从定义树接入 `'mat '` 标签。`[LIVE_VERIFIED]` PID 2096 日志序列 `1121..2843` 的 83 条采样均为 `pins=11, addedLast=0, added=0, frames=0`。现场定义类别为 `'bipd'/'scen'`，实例树为空。[现场记录](../evidence/cutscene-material-blur-live-snapshot.md)
- `[CODE_VERIFIED]` StreamFix-01 在同一提交点先走原生实例树。定义树直接输入只接受已发布的 `'mat '` 和 `'bitm'`。`'obje'` 子类先核验 `hlmt (+0xBC) → mode (+0x2C)` 的句柄、发布状态和类型。有效显式变体仍经 `0x6DC1C0` 枚举所选区段，仅接收已发布的 `'mat '`。原生默认查找返回 `-1` 时，只将此链的 `'mode'` 键交给通用依赖解析，范围收窄到渲染模型。模型键仍可包含同一模型的多个材质，缺少已发布模型时跳过该 pin。过滤的无关类型计入 `notMaterial`。[候选生成](../../../native/forge_probe/graphics/MaterialPinStreaming.cpp)
- `[CODE_VERIFIED]` RenderSimplification-01 候选在每个有效预测中补全经核验且未列入原生向量的需求。先执行原生实例遍历。对象变体、材质和位图的展开及去重沿用既有条件。锁内仅复制正引用计数的定义键，锁外执行依赖预检和原生追加。保留 512 个定义、1024 个展开键和读取原生已有键最多 8192 项的防护边界。原生向量的增长、档位、页预算、上传与降档由 Forge 管理。追加异常结束本次声明，下次预测按当时有效需求重建。旧版四拍爬坡在候选变化时可撤回仍有效的需求，现已从实验候选移除。[实现](../../../native/forge_probe/graphics/MaterialPinStreaming.cpp) · [测试](../../../native/tests/ProbePipeAndCampaign.cpp)

- `[IDB_VERIFIED]` 桶 1 的预测帧 `frame + 0x18` 是每轮替换的声明。State 0 中 `0x2A1A000 → 0x2A19A30` 把各位图需求档设回 `-1` 并清本轮命中位。随后 `0x2A1A170` 从当前帧及独立 pin 来源重建桶 1，再按距离生成桶 3。被距离路径标记的位图不会由 `0x2A1A850` 的桶 4 保档路径补回。裁切后 `0x2A19D10` 降档，`0x2A19630` 按原生上传深度等条件升档。
- `[IDB_VERIFIED]` `0x2A19930` 将 `frame + 0x18` 传给 `0x2A1D4A0`。标签向量的首尾及容量尾指针在 `frame + 0x18 / 0x20 / 0x28`。`end == capacityEnd` 时原生经 `0x2A1B600` 扩容，随后写键并推进尾指针。当前存储容量可由原生增长。
- `[LIVE_VERIFIED]` 《未证实》结尾过场旧候选 PID 24224 的 `render-24224.jsonl` 自序号 3061 起连续记录 `pins=11, addedLast=29`，稳定样本每 600 个有效预测新增 17,850 项。过场前序号 3005–3055 的降档命中为 2.64 次/秒、1.54%，退休计数增加 8.64 次/秒。过场序号 3120–3150、3200–3230、3500–3530 的降档命中约 17–20 次/秒、63%–73%，退休计数增加约 769–904 次/秒。全过场窗（3062–7551，约 721 秒）降档命中 18.93 次/秒、46.92%，退休计数增加 348,496。旧滑动窗反复撤回桶 1 声明与画面跳变同窗出现。日志未逐键枚举位图，约 119 项候选来自轮转节拍推算。
- `[LIVE_VERIFIED]`（用户画面回执）2026-12-05 用户复验《未证实》结尾过场，确认角色盔甲材质不再跳变。修复后的原生流送计数未随回执归档。

### 2.1 Forge 预测提交与资源登记

- `[IDB_VERIFIED]` RenderSimplification-01 复核 `0x5A3C720` 的引用与两路消费。 `0x2A1A221/0x2A1A225` 取预测向量尾和首指针，逐键在 `0x2A1A23F` 解析依赖。 `0x2A1A2C8/0x2A1A2CC` 用持久节点键调用同一解析器。两路随后各以相同的桶 1 请求参数查已注册位图。帧声明随共享预测替换，持久登记依赖成对引用释放，具有不同的所有权。

- `[IDB_VERIFIED]` `0x949C29` 的原始调用为 `E8 C2 F2 0F 00 → 0xA48EF0`。后续 `0x949CE0` 是 `E8 CB FF 0C 02 → 0x2A19CB0`。前者及玩家请求均已完成。后者的 `RCX` 来自 `0x2A19130`（初始化并返回 Streamer），`RDX` 指向栈上的 16B `{frame, control}`。`0x2A19CB0 → 0x2A18A30` 在 `Streamer+0x1C0` 锁内复制该共享所有权至 `+0x200/+0x208`，增加新引用并释放旧引用。调用者返回后再释放自己的引用。
- `[IDB_VERIFIED]` 帧 `+0x18` 向量的 32 位标签键和 `Streamer+0x300` 键分别经 `0x2A1A23F/0x2A1A2CC → 0x2A19260` 进入**同一个通用依赖解析**。Worker 的缓存 miss 由 `0x1104FC0 → 0x110A440` 取 TagPool 行（按 `handle >> 15`）的资源图标识，再送 `0x2A22250 → 0x2A212B0 → 0x2A22300`。这条链按 `TLS+0x13A6` 一致选择普通或 staged 行和图。`0x2A1AAD0` 仅从 `'bitm'` 图节点收集资源 ID；`0x2A19BE0` 按该 ID 查 `Streamer+0x108` 已注册位图。入口不测试根标签是 `'mat '`。默认对象键能走通用路径，但具体键仍须有同代图节点和已注册依赖。
- `[IDB_VERIFIED]` `0x110A440` 自身直接取槽，完整句柄需由调用者校验。`0x2A22250` 用 `0xA3A570` 取得 `0x6CB5D98` 的排他锁，再递增全局遍历号。`0x2A22300` 写节点的访问标记并递归调用两字段 native visitor，回调没有提前终止接口。位图 visitor `0x2A1AAD0 → 0x11070E0 → 0x1107070` 还嵌套取得 `0x5A0ECE0` 资源注册表的共享锁。`0xA3A530` 和 `0xA3A570` 都以 `INFINITE` 调底层锁，给底层入口零超时只能影响该锁自身的等待。显式变体的 `0x6DC1C0 → 0x6DC020` 使用另一种 64B holder，`+0x38` 保存实现指针，复制后经 `vt[2](impl, &tagHandle)` 逐个传材质，内外两份 holder 各由原生 `vt[4](impl, dealloc)` 销毁。[跨模块 ABI](00-binary-fingerprints-and-abi.md#4-msvc-x64-原生跨边界对象-abi-速查表)
- `[IDB_VERIFIED]` `0x2A191C0` 返回缓存头 `0x6CB5A28`。`0x2A19260` 在 worker 的 `Streamer+0xC0` 临界区内按完整标签键查找，缓存节点 `+0x20` 为键，`+0x30/+0x38` 为位图 ID 向量首尾。命中直接返回，未命中会插入并解析资源图。`0x2A18DB0` 在同一 `+0xC0` 锁内撤掉 `Streamer+0x180/+0x188` 与 `+0x200/+0x208` 两份所有权对并清整张缓存。
- `[IDB_VERIFIED]` 冷同步 `0x2A0BAD0` 在 `0x2A0BC87` 调 `0x2A18DB0`，其后在 `0x2A0C1DC` 交换前一层资源树、`0x2A0C1E1 → 0x2A206D0` 持 `0x6CB5D98` 清普通图并交换 staged 图，`0x2A0C1F4` 调 `0x29EF490` 收束标签发布。有一段原生缓存已空、普通图尚未交换的窗口。`0x49EC208` 在 staged 图开始构建时由 `0x2A207F0` 置 `1`，在 `0x2A20220` 丢弃 staged 图时清零。`0x2A206D0` 的交换体没有这项清零写入。缓存空、图构建位或相同标签句柄都不能作为资源发布完成的证据。[换关提交端](../gameplay/01-coop-gameplay-contracts.md)

## 3. 区域、距离、预算和上传

| 下一段 | Forge | X1 |
| --- | --- | --- |
| 发布与调度 | `0x949CE0 → 0x2A19CB0` 在锁下发布预测到 `Streamer+0x200`，worker `0x2A071F0 → 0x2A1A000` 提交下一轮需求 | `0x634DC6 → 0x916408` 发布同位置，`0x64B4A0 → 0x5B71C0` 调度 |
| 区域集/beam 预热 | `0x2A086E0 → 0x2A19520/0x2A19390` 发布 zone 表；`0x2A1A9C0 → 0x2A19E30 → 0xA48C40`（换 scenario/zone 时 `0xA48800` 重建 spatial hash）。要求有效 zone index、`scnr` zone 行 `+0x178` 的 `'SDzs'` 引用、资源就绪及当前位置的 beam 命中。查表后将 tag/mip 对转成已注册 bitmap 请求，归桶 2 | `0x61A468 → 0x61BCBC → 0x932AAC`，`0x932980` 重建，`0x932CBC` 解析同样 `scnr+0x264` 的 536 字节 zone 行及 `+0x178` 的 `'SDzs'`，同样归桶 2 |
| 钉住与距离 | `0x2A1A170` 从 frame `+0x18`、persistent `Streamer+0x300`、短期 `Streamer+0x280` 投桶 1。从距离向量投桶 3 | `0x61F360` 的三种 pin 和距离入口、索引布局与桶号相同 |
| 未覆盖位图及降档 | `0x2A1A850` 用桶 4 处理本轮未置需求标志的位图；`0x2A18EE0` 裁剪需求，`0x2A19D10` 先降级，`0x2A19630` 发升级，轮次等降级窗口及原生队列进度 | `0x621590 → 0x5B6F50 → 0x5B7D64 → 0x653B24` 为同型步骤 |
| 注册、I/O 完成与 GPU 上传 | `0x6D90E0 → 0x6DA710` 从 `'bitm'` 图像记录和模块资源句柄构造消费条目，worker tag fixup 经 `0x2A0D810 → 0x2A18CD0` 登记全局表；完成回调 `0x6D8DB0 → 0x6D94F0 @ 0x6D9592` 从原生数据建立上传并发布替换，失败可还原状态；`0x6D99A0` 保有层请求路径 | `0x64B4A0 → 0x64B6D4` 的资源 fixup 与原生资源虚回调、`0x653B24` 逐级调度为功能对应；Xbox 平台上传后端与 Forge D3D12 RVA 分别核验 |

- `[IDB_VERIFIED]` 区域表读取链存在于两个冻结镜像。两端脚本注册的 `scenario_zone_set_streaming_cache_enable` 都传空回调（Forge `0x92737C`，X1 `0x1BBB21A`），命令名本身不能证明预热开关已生效。此处 `SDzs` 是 beam 纹理预热资源，`pvsb` 是 baked PVS 可见性数据，各有独立引用。
- `[FILE_VERIFIED]` 只读比对《未证实》当前发布清单 `768567F4…0208D5` 和零售源模块。两个平台全部 19 个关卡层的目录核对后，`deploy/any` 的 `-rtx-1.module` 中 7 个 `SDzs` 和 6 个 `pvsb` 各有一个有体积的资源子条目，13 个根和 13 个子资源解压后逐字节相同。 `deploy/x1` 到 `deploy/pc` 的 3 个 `scnr 0040150C` 根（`-1`、`-75160-3`、`-81409-2`）解压后逐字节相同，保留 13 个原始引用。按 `ModuleFile`/ `TagFile` 的目录、分块和引用布局只读复算；这一项证明文件存在与内容同一，运行时已消费的 beam、资源注册和 bucket 2 的实际贡献仍待同拍采样。[模块读取器](../../../src/AsarNexus.Converter/Content/ModuleFile.cs) · [标签读取器](../../../src/AsarNexus.Converter/Content/TagFile.cs)
- `[IDB_VERIFIED]` Forge `0xA48C40` 和 X1 `0x932AAC → 0x932BF8` 用 `floor((positionXY − originXY) / cellSizeXY)` 查格。`SDzs` 资源根 `+0x00/+0x04` 为原点，`+0x08/+0x0C` 为格长，`+0x2C` 为 beam 数组、`+0x3C` 为记录数。两端的 beam 都是 44B，前 16B 为 `int32 x, int32 y, float zMin, float zMax`。同格取序号 0 与 1，再比较高度。格内没有记录时直接返回空，选择过程不会去邻格查找。Forge `0xA496A0` 的哈希最多收 6,151 条记录。
- `[IDB_VERIFIED]` Forge `0x2A19390` 建立 8B 区域表行，把目标字段的初值置 `-1`。只有换到新的有效 beam，`0x2A19E30` 才把 beam 的 16 位原始请求值交类型虚函数，经核验后更新表。资源未就绪、空格或仍在同一 beam 时，Forge `0x2A1A9C0` 仍可遍历先前的区域表，X1 `0x61A468 → 0x61BCBC` 同理。两端都先置已注册位图的本轮命中位，再比较有符号档位。表行仍为 `-1` 时可以置命中位且增加零页，并使该位图不进入桶 4。桶 2 的非零数值因此不能单独证明当前相机命中了新 beam。
- `[IDB_VERIFIED]` 桶 4 存在平台差分。对本轮未命中的位图，Forge `0x2A1A850` 与 X1 `0x621590` 在各自资源年龄计数差 `<10` 时可请求至 `max−1`。差值 `>=10` 时，Forge 可继续为已载位图保留当前档（`loaded>=0`），X1 不再给这一类位图生成桶 4 请求。这个差分可能改变稳态驻留，现场各位图的命中位、计数差和来源还未成对取证。

### 3.1 《未证实》区域格复算

`[FILE_VERIFIED]` 以发布清单 `768567F4…0208D5` 校验 `deploy/any` 的 `-rtx-1.module`，其 SHA-256 为 `36E3FC3522E9F05E23D9632BF4B3583CDFAA20DB4F3EF7EE0AF034722ED5C8E7`。该模块的七份 `SDzs` resource child 按 `ucsh` 结构链接和上面的 44B 布局读取。三个已发布 `scnr 0040150C` 给出同一组 zone 对应关系。PID 2096 收存的主相机样本 `(210.03, -509.57, -147.97)` 在七表均无新 beam 命中。按现场坐标舍入误差 `±0.005` 复算结论相同。[现场相机坐标](../evidence/cutscene-material-blur-live-snapshot.md)

| `scnr` zone index | `SDzs` Tag ID | beam 数 | 相机查格 `(x,y)` |
| --- | --- | ---: | --- |
| 0 | `18E06DB7` | 4,085 | `(80,-159)` |
| 1 | `0040DAE6` | 5,044 | `(54,-97)` |
| 2 | `0040DAA9` | 4,516 | `(32,-56)` |
| 3 | `0040DAE7` | 3,266 | `(49,-27)` |
| 4 | `0040DAE8` | 3,321 | `(53,-1)` |
| 5 | `9DAF5876` | 3,967 | `(105,-56)` |
| 6 | `8E2724C9` | 0 | 空表 |

`[FILE_VERIFIED]` 六份非空表的最小 Y 格均为 `0`，beam 数低于 Forge 的哈希容量。正对照取 zone 4 的格 `(53,0)` 中心 `(209.4808,-506.3262,-147.97)`。磁盘顺序里的 beam `1478` 与 `1479` 同格，现场高度落在 `1478` 区间 `[-481.4915,-131.5874]`，按两端选择规则取 `1478`，其带有 161 个 16 位原始请求值。`[UNVERIFIED]` 原运行的实际 zone index、是否启用第二相机位置、PVS 可见性及上一份有效区域表。由此可判定主相机坐标缺少 authored beam，桶 2 实际来源及全表低档归因仍需按工单对证。

### 3.2 距离分桶与调度细节

- `[IDB_VERIFIED]` 两端距离项 32 字节，`+0x00` 位置、`+0x0C` 半径、`+0x10` 覆盖率、`+0x14` 材质键、`+0x1C` 使用预给覆盖率的标志。Forge `0x2A1A601..0x2A1A7D0` 用 `radius / (distance × tan(0.6806784)) × 1920 × 2.0`，`0x49EC200` 是只读到的初始倍率 `2.0`，阈值数组在 **`0x39CDA40`**。X1 `0x61F832..0x61F879` 的等价正切常量为 `0.80978405`，默认基数 `1920`，`GetConsoleType()`（`0x4D3E70`）结果为 `3/4` 时用 `3840`，再乘 `2.0`，表在 `0x34D2040`。两个表都是 `128,256,…,16384`，已核实每位图倍率 `>1` 时另算一遍。Forge 的公式不读取 2K 视口宽度。现场 `r=0.470, d=10.53` 的默认分支得约 `211.6`，恰好落在目录档位 `0`；X1 的 1920 分支同档，3840 分支约 `423.3` 落在档位 `1`。
- `[IDB_VERIFIED]` `Streamer+0x108` 为已注册位图树，总数可含本轮无距离/PVS 请求的资源。目标档位 `node+0x29` 每轮初始化为 `-1`，调度档 `+0x28`、档数上限 `+0x2A`、数目 pending `+0x2B`。`0x2A19BE0` 读取 `node+0x2C+2×mip` 的 `int16` 页数，逐级形成请求。桶 1 的原生目标是 `min(8, max-1)`，桶 2 按区域资源档位，桶 3 按覆盖率，桶 4 保持已载档或按 `0x2A09200` 的 `10` 门槛补请求。`0x2A18EE0` 从原生预算减已用量得到余量，二者按 `64 KiB` 页计（已用量余数大于 `0x2800` 时多算一页）。桶 `1→2→3→4` 顺序分配，桶 2 封顶桶 1 分配后余量的 `0.75`（Forge `0x49EC204` / X1 `0x5B6F50`）。超额档位从高档向下裁，桶记录 `+8` 为裁后页数，`+16` 为原始请求页数。这些计数属于纹理调度，独立于 DXGI 驻留字节。
- `[IDB_VERIFIED]` Forge `0x2A1A000` 用 `Streamer+0xC0` 临界区串行调度，`0x2A18CD0` 注册位图与 `0x2A19B50` 完成回调也持同一锁。`0x2A19630` 在请求接受前先增 `node+0x28`，请求失败回减（`0x2A19755`），接受则增 `+0x2B`（`0x2A1975A`）；`0x2A19BC0` 才减 pending。`+0x28` 的历史名 `loaded` 记录调度进度，判定可用还需要 `pending==0` 和实际上传、发布证据。`0x6D94F0` 会在前后台替换队列不可用时释放新句柄并回滚。原生队列按层推进，降级后可等待三拍，升级有十项（pin）与五项（普通遍历）在途门槛，出队循环使用原生时钟与 `0x27100` 比较（Forge `0x2A071F0/0x681F00`，X1 `0x64B4A0/0x64B658`）。
- `[LIVE_VERIFIED]` PID 2096 已记录 `used=0x5893×64 KiB ≈ 1.38 GiB`、`budget=5.00 GiB`、桶 1 为 0、桶 3 为 52 MiB，距离向量 116 项（26 个位置/半径簇），`1,608/2,547` 节点低档，隐藏的预备 puppet 未预热，在镜 `scen 0x608DC12F` 的 12 张位图均为 `(loaded, desired, max)=(0,0,3..4)`。需求输入缺失与低覆盖率能解释这一组 puppet 及一帧的低桶读数。`[UNVERIFIED]` 其余节点的可见性、beam、依赖映射、当前请求与上传阶段未在同一工单按位图关联，无法从单次分布判定普通战役的全局故障或精确归因 1,608 项。[现场记录](../evidence/cutscene-material-blur-live-snapshot.md)

## 4. 2K 驻留边界

- `[IDB_VERIFIED]` `0x155E9F0` 的上限为 `0x140000000`，另有 RT 估算、64 KiB 对齐和低端下限。`0x155D590` 在其它质量/档位条件同时为真才走 `width > 1920` 分支。`0x2A1A170` 的预测宽度固定为 1920，旧审计中「2K 使距离流送倍率直接增加四倍」缺少该路径的支持。
- `[IDB_VERIFIED]` `0x15D9CD0` 用设备 LUID 找到并缓存 `IDXGIAdapter3`；`0x15C47C0 @ 0x15C4847/0x15C4872` 在 node 0 分别查询 local/non-local。每段 `+0x00` 为 `Budget`、`+0x08` 为 `CurrentUsage`、`+0x18` 为 `CurrentReservation`。任一段的 `CurrentUsage` 严格超过 `min(floor(Budget×100/95), CurrentReservation)` 才进入该函数的驱逐分支。分支分别取两段中最大的年龄压力和紧急压力，资源年龄未达约 1,000 ms 时，只有超过 `floor(Budget×100/95)` 的紧急压力可以继续驱逐。`0x15C4A86` 调 `Evict`，`0x1577F1E` 在首绑后清持久 SRV 槽标志。流送池余量和调度桶不能推出 DXGI 的驻留边界。
- `[IDB_VERIFIED]` 取证点 `0x15C4847` 和 `0x15C4872` 分别经适配器虚表 `+0x70` 原样查询 node 0 的 local 和 non-local 段。查询输出为调用者栈缓冲，结果须在原调用返回后读取。 `0x15C4A86` 经设备虚表 `+0x118` 调用 `Evict`，`EDX` 是数量，`R8` 是 pageable 指针数组。引擎继续执行时未消费该 HRESULT。仅统计非零调用次数只能证明触发过该分支，判定故障资源还需要配对实际提交和驻留状态。
- `[LIVE_VERIFIED]` `PID 12704` 的既有日志序列 `4401` 记录 `pins=5, added=0`。没有该进程的实例树、资源提交与实际 Evict/SRV 命令关联。那 5 个定义钉住项导致全档推送及触发驱逐的断言缺少证据。 `PID 2096` 通过原 2K 崩点，是 UR-2 基线。 `[UNVERIFIED]` 恢复定义输入后的 2K 驻留安全需实际验证。
- `[LIVE_VERIFIED]` Independent-01 在原生 `2560×1440`、固定 60 FPS 下，PID `52532`（《未证实》）与 `14344`（《风暴前夕》）均在首条材质钉住采样附近复现 `0x887A0006` 和 27 条 `nvlddmkm Event 13`。高于 60 FPS 并非该页错误的必要条件。`[UNVERIFIED]` 两场待定位的 GPU VA、消费命令和分配的驻留或退休历史。[60 FPS 实机对照](../evidence/streaming-crash-dred-live.md)
- `[LIVE_VERIFIED]` PID `42084` 和 `49964` 的 JSONL 均先记录 `pins=5, addedLast=16, frames=1`，随后记录设备原因 `0x887A0006`。两场 AA 关闭由当时的用户操作供证。`[UNVERIFIED]` 日志未把 pin 键关联到首个失效资源或驱逐事件，故障因果仍待同资源取证。
- `[IDB_VERIFIED]` `0x1577E00 @ 0x1577F1E` 清零的持久槽标志（共性路径含 `0x1577B20`/`0x15780E0`）位于单个 `CommandContext` 局部绑定槽缓存而非全局 SRV/资源对象本体；CPU 描述符池 `0x6141F80`、GPU 描述符堆回收池（`0x15E5D10`）、DirectQueue `0x6141C40` 与驻留管理器 `0x6141EC0` 为全线程共用。
- `[IDB_VERIFIED]` `0x160F410`（`i343::wpfrender`）提交链（`0x15817B0 → 0x1582830`）在队列锁内正常调用 `0x15C4380`（`MakeResident`），其 `0x1585690 → 0x15EC2C0` 2 MiB Staging 页与 GPU 描述符环均以 `0x15D9E60(&qword_6141C40, fence)` 校验 DirectQueue 完成后才复用；`0x1561060 → 0x15DE090` 归还 CPU 描述符槽仅递增块释放计数并由 `0x157A700 → 0x15DA0D0` 按 Fence 延后释放底层资源，整块 256 槽 CPU 描述符块在 `0x15DE120` 经 DirectQueue Fence 校验复用（`[UNVERIFIED]` `chunk+40` Fence 写点尚待补齐）。另已核实 `0x160F410` 固定写入 `RT #5 (_surface_present_foreground)`，`cb4` 经 `0x15E9870 / 0x15780E0` 为 Root CBV。
- `[IDB_VERIFIED]` `0x155B1F0` 按精确公式 `RT_Estimate = (uint64)((float)((w * 98.854164f * h) + *(float*)0x4857658) + 27269312.0f)` 估算显存（静态 `0x4857658 = 65536000.0f`），在 RAM+VRAM 充裕主机上 `1080p..5K` 流送池上限均饱和于 `0x140000000 (5 GiB)`（不触发 `+0x94` `9..12` 钳制）。`[LIVE_VERIFIED]` `5K (PID 42164)` 在携带全开 `UR-3` 高清材质流送下连续通过《未证实》与《风暴前夕》，证伪了“显存/RT 体积单调压线或 `UR-3` 自身导致 2K 崩溃”的猜想；高分辨率崩溃归因详见 [10-forge-display-and-timing.md](10-forge-display-and-timing.md)。
### 4.1 已排除的假设与现场快照

- `[LOG_VERIFIED]` `GpuDeferredRelease` 溢出已排除：UR-1（PID 12704）4,266 条统计中 installed=1、最大待释放 1339/4096、overflow=0、unsafe=0、released=60189。
- `[LOG_VERIFIED]` 崩溃前 14.9 分钟内 `render.bank-lifecycle` 与 `render.pipeline-rejected` 事件均为 0，冷提升或 Early-Z 空 PSO 不是原因。
- `[LOG_VERIFIED]` 以 `ASAR_ASYNC_TEXTURE_UPLOAD=0` 强制 `0x1560B70 (wait=1)` 仍在同一检查点崩溃，`wait=0` 不是原因；同一缓存在 1920×1080 稳定运行，转换产物与金样 724/724 逐字节一致。
- `[IDB_VERIFIED]` 分派表 `0x485BD70` 槽 1/8 为追加器 `0x15775B0` / `0x1577700`。退休路径 `0x6DA1C7` / `0x6DA1D4 → 0x6DA265` 经 `0x6141C48` COM 队列 Signal 围栏 `0x58FBB18`，并释放已到完成值的旧句柄。
- `[LIVE_VERIFIED]` Streamer 全局位于 `0x6CB5A40`：`+0x00` 预算 = 0x14000 个 64 KiB 页，`+0x08` 已用（现场 0x5893 ≈ 1.38 GiB）；优先级桶对 prio1 `+0x20/+0x28`、prio2 `+0x38/+0x40`、prio3 `+0x50/+0x58`（distanceReqs）、prio4 `+0x68/+0x70`；`0x6CB5940+0x48` 读得上限 0x140000000。`'mat '` 根虚表 `0x361E0A0`。过场现场（PID 2096）：`0x5A3C720` 的 11 个定义 pin 仅 `'bipd'/'scen'`，实例树 `0x5A3C730` 为空，镜头内 `scen 0x608dc12f` 的 12/12 位图停在 (0,0,3..4)，Streamer 位图树 2,547 节点中 2,213 个 `loaded < max-1`。完整快照见 [过场材质模糊现场快照](../evidence/cutscene-material-blur-live-snapshot.md)。
- `[LIVE_VERIFIED]` 崩溃模式：UR-3（PID 24220）在《未证实》动态约 75 FPS 通过；Independent-01 与 UR-3 在 2560×1440 固定 160–180 FPS 下于 `w2_campsite_return` 崩溃。PID 16476 / 47472 首次进入即崩，`pins=15, addedLast=42..45`，待处理数从 0..10 跃升到 478..901。关闭 AA 的 PID 42084 在首次 `0x887A0005` 时正经流送线程栈 `0x6D9597 → 0x1560B5D → 0x157AB2E` 创建 2048×2048 与 1024×2048 的 12 级 mip BC 纹理。DRED 时间线见 [60 FPS DRED 现场](../evidence/streaming-crash-dred-live.md)。
- 上述 `0x887A0006` 与 WPF A/B 结果均来自同一测试环境：RTX 5070 Ti Laptop、驱动 32.0.16.2114、Forge 包 1.194.6192.2。

## 5. 纹理上传顺序与退休

- `[IDB_VERIFIED]` `0x6D9592` 调 `0x1560B70`。`0x1560B70` 和 `0x1560B40` 都向 `0x1560000` 转发同一组实参和返回缓冲，唯一的逻辑差异是栈参 `[rsp+0x28]` 的等待位 `1/0`。`FT-RD-03` 只重定向这个调用的 5 B `E8 rel32`。
- `[IDB_VERIFIED]` `0x1580B7E` 把 `0x6141C40` 写入上传 context `+0x58`，再经 `0x15D99F0` 构造 direct 命令列表。`0x1582830` 在列表 Close 后于 `0x15828F3` 调原生提交函数 `0x15D9AE0`，与渲染共用该 manager 的队列与提交 Fence。返回值随 allocator、引用和暂存分配器提交给原生退休路径（`0x1582942/0x1582979/0x15829B5`）。等待位只决定调用方是否同步等待已提交工作。
- `[IDB_VERIFIED]` 上传完成围栏与 `0x58FBB18` 的纹理句柄替换退休围栏各自跟踪自己的值。资源包装的额外 COM 生命周期见 [GPU 退休](11-forge-gpu-retirement.md)。此处的队列顺序只覆盖上述调用点，其他上传入口保持各自原生行为。
- `[CODE_VERIFIED]` RenderSimplification-01 的定义钉住随有效预测完整声明。`AsyncTextureUpload` 非等待调用点、原生提交 Fence 与现有退休机制继续负责各自的生命周期。候选上传峰值、驻留与画面表现待实机验证。
