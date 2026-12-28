# 10｜Forge 显示、节拍与过场

Forge 12719，PE 时间戳 `0x5A9E5422`。IDB 记录的输入 SHA-256 为 `D4CBAF4D675E3CF61A215944C8E75F60AFB1313FA71632C2C607C2AA33F1EE61`。本页地址以 IDB 基址 `0x7FF763100000` 换算为模块 RVA。查询在关闭自动分析的临时副本上进行。`[IDB_VERIFIED]`

## Bink 文件播片的输出矩形

- `[IDB_VERIFIED]` Forge 将解码出的 Bink 帧交给自己的 D3D12 绘制路径。`0xAD8BD0` 在没有显式矩形时，于每次绘制前从 `0xAD8BF5` 调 `0xAD93F0`，再读取 `playback+0x30` 的四个 float，按 `(left, top, right, bottom)` 调用 `0x6D6030`。该对象内的存储顺序是 `(left, right, top, bottom)`。`0x6D5A10` 将归一化矩形映射到裁剪空间，单独处理纹理采样坐标，再提交四顶点绘制。
- `[IDB_VERIFIED]` `0xAD93F0` 以 `playback+0x20` 的 `0x10` 位区分全屏和 384×384 离屏纹理路径。全屏的渲染线程分支调用 `0x1529990 → 0x155C530`，由 `0x4857610/14` 的渲染尺寸形成像素矩形。若 `0x80000` 置位，它从 `playback+0x10` 所指 Bink 句柄的 `+0/+4` 取源视频宽高，按 1:1 像素定大小再居中。1920×1080 源片在更大目标上仍占 1920×1080 像素。该分支每次绘制都重算，没有固定 1920×1080 常量或开播后复用旧矩形。Composer 的 `0x7032D0` 在相应播片选项上设置 `0x80000`。全屏的另一线程分支原样给出完整归一化矩形。`0x156BF40 → 0xAD9590` 的 384×384 离屏纹理也使用同一绘制函数。
- `[IDB_VERIFIED]` `0x15298D0` 返回当前线程的渲染上下文。`0x152D330 → 0x1584430` 将像素视口缓存至 `context+0x31980`，并向同一命令列表调用 `RSSetViewports`。宽高位于 `+0x31988/+0x3198C`。Bink 提交函数 `0x6D5A10` 沿用调用方已绑定的目标和视口。`0x729200` 系列的实时过场黑边是独立路径。
- `[CODE_VERIFIED]` `PrepareCampaignMovies` 在桥接事务内验证原生签名，仅重定向全屏入口 `0xAD9940` 的 `0xAD999F` 尾跳。`drawFullscreenMovie` 在帧就绪时按当前视口与 Bink 源尺寸计算最大等比内接矩形，经 `0xAD8BD0` 的显式矩形参数绘制。输出坐标归一化，视口原点由原生绘制处理。无有效尺寸时沿用原生计算。384×384 离屏调用继续直达原绘制入口。[缩放实现](../../../native/forge_probe/campaign/CampaignMovies.cpp)

## 4K UI 资产与 WPF 模式锁存

- `[IDB_VERIFIED]` Forge 1.194.6192.2 的 `0x1CAE830` 在栈序言后执行 `cmp byte ptr [rip+0x47412FA], 0`（`0x1CAE834`，`80 3D FA 12 74 04 00`）。下一条指令地址 `0x1CAE83B + 0x47412FA = 0x63EFB35`。`74 07` 跳至 `0x1CAE844` 继续尺寸和资产配置检查。禁用位非零时，`0x1CAE83D..0x1CAE843` 清 `AL` 并返回。20 字节签名覆盖入口到早退。此 `.data` 槽的直接交叉引用只有比较读点，相邻 `0x63EFB30` 的 DWORD 访问不覆盖禁用位，复核未发现常规渲染路径清零写者。
- `[IDB_VERIFIED]` 禁用位为零且资产配置有效时，`0x63EFB36` 非零可强制启用，否则按配置宽高区间选择。默认区间为 `[1921..4096] × [1201..2160]`，对应 1080p 和 5K 在区间外。`i343::wpfrender` 的 `0x160F410` 在 `0x160F5E8` 调用门控函数，于 `0x160F5ED` 取回结果并与 `+0x3A` 的旧值比较，5K → 2K 可触发 4K UI 资产切换。[待提交命令的资源寿命](11-forge-gpu-retirement.md)
- `[IDB_VERIFIED]` `0x15FEA90` 先读 32 位当前模式 `0x488C7A0`。当前模式为 1–3 时先调用 `0x15FC720` 排空工作，再把 32 位请求值 `0x620C1D0` 锁存到当前模式。单变量实验仅提交请求值，经既有帧计数及当前模式读回确认锁存。IDB 中未初始化区的填充值不能代替启动后的实机读回。
- `[IDB_VERIFIED]` Mode 2 的独立故障来自 FastHUD。`0x1BE17C0` 经接受 Mode 2/3 的 `0x15FE640` 注册 `0x1BE1B60`。`0x15FE650` 只在 Mode 3 从 RB 树 `*(a1 + 1208)` 传入有效 `a4`，Mode 2 经 `0x15FE808` 传入空值。`0x1BE1B60` 将 `a4 + 16 = 0x10` 经 `0x1BE1910 → 0x1BD8880 → 0x1A58690` 传至 `0x1621360`，读取 `0x8F0`。
- `[IDB_VERIFIED]` Mode 0 的画面异常来自跨 pass 重画。`0x15CEE80` 主菜单和 `0x15CF050` PostWorld UI 各以 pass 4、5 调 `0x1C057D0(a3=1)`，局内还有 `0x156D490` 的视口 RT 调用。Mode 0 的 `0x1602CB0` 每次都重画活动屏幕，跳过 `0x160BB90` 的 pass 归属，造成主菜单双叠画、局内头盔 HUD 三叠画泛白及紫边，随后 `0x15CF25F` 的 PerfOverlay 也消费了受影响的渲染状态。Mode 3 在 `0x1602CB0` 更新字库状态，再由 `0x15FE650` 按 pass 绘制。
- `[LIVE_VERIFIED]` 2026-12-04 Run A（`1,0,3,3`）通过 2K《未证实》桥头约 60 秒、《风暴前夕》和 5K → 2K 热切。该轮无 GPU 错误、`0x15C4433` 或画面异常。B1（`0,0,2,2`）进《未证实》时在 `0x1621360` 读 `0x8F0` 异常。B2（`0,0,0,0`）出现主菜单重影和局内 HUD 泛白彩边，暂停后画面恢复。B1/B2 均未观察到历史 GPU 错误。
- `[CODE_VERIFIED]` Ui4kAssetGate-01 的 `PrepareUi4kAssetGate` 先校验 20 字节签名和现有可写数据保护，并记下原值。桥接事务在兄弟线程挂起时只写 `0x63EFB35 = 1`，失败逆序恢复原值。强制位和两个模式槽只读，沿用原生 Mode 3。线程恢复后记录 `render.ui-4k-asset-gate` 的 `before/after/force/wpfReq/wpfCur`。高分辨率 FXAA 降阈默认保持关闭。用户实机验收通过。[生产事务](../../../native/forge_probe/campaign/CampaignPatchTransaction.cpp)

## 模拟与呈现

| 模块 RVA | 原生行为 |
| :--- | :--- |
| `0x3425078`、`0x5EB08B4`、`0xAD51CA`、`0xAD5217` | `[IDB_VERIFIED]` 模式为 32 位整数，周期表行距 16 B。模式 0/1 的周期为 16,666/33,333 µs。`0xAD51CA` 读取周期到 `RDI`，`0xAD520D` 的独立路径也可强制 `RDI=33333`。调用 `0x681EB0` 后，`0xAD5217` 的 `RAX` 为当前计时值，原指令取 `gs:[0x58]` 至 `RCX`。遇到表读数和独立强制值无法区分的切换拍，保留这一拍的 30 Hz。 |
| `0x1551ECF`、`0x155F483`、`0x152B290` | `[IDB_VERIFIED]` `R14D=1/2` 对应 `XMM10` 的两个 GPU 时间阈值。`0x155F483` 将配置字段 `+0xAC > 1` 导向 30 Hz 分支。`0x152B290` 调用 `0x155CA30` 完成呈现，队列尾续见下一条指令。 |
| `0x131AED2` | `[IDB_VERIFIED]` `XMM1` 合并速率、速度、经过时间和前一次余数，原指令将其截断到 `R8D`。`RDX+4` 是 16 位 tick rate，`+8` 为秒/tick。随后 `ECX` 是上限，`SIL` 控制原生覆盖分支。扩展档可以舍入，保持原生余数处理，并按模式基准缩放上限。 |
| `0x776EDB`、`0x7776C9` | `[IDB_VERIFIED]` 前者将 `XMM6` 的秒/tick 写到 `0x597A1D4`。`0x777680` 读取该值并分别传给多个回调，`0x7776C9` 把句柄 `ECX` 和秒数 `XMM1` 传给 `0x77FE70`。60 Hz 量化仅用于最后这个事件计时器，其余消费者使用模拟步长。 |
| `0x5903280 + 0xA8/+0xAC` | `[CODE_VERIFIED]` 现有 Window/Borderless 跟随路径读取这两个槽，等待发布索引被接收。`[UNVERIFIED]` 这三个候选地址在当前 IDB 无直接引用，尚未独立归属读写方。固定周期只消除了变频，生产与消费仍分线程。保留有界跟随，待实机对齐发布/接收与呈现后再裁剪。 |

`[IDB_VERIFIED]` 模拟帧尾在 `0x5E9576 → 0xAD5170` 运行节拍。`0xAD5217` 此时可写周期表，`0xAD52A8` 写 elapsed µs，`0xAD52C4` 用 `RDI` 记下一条截止线。若当前截止线已定，切档不重写此前的等待。在下一次 `0x5E6850` 模拟工作开头，`0xAD5100 → 0x135F5D0 → 0xAD4E60` 用 `1,000,000 / PeriodTable[mode]` 写 TLS 游戏全局块 `+0x14`。随后 `0xAD5128 → 0x131A020` 经 `0x13623D0` 读同一字，将 rate 写 `game_time+4`，在 `0x131A069` 写 `game_time+8 = 1.0f / rate`。

`[IDB_VERIFIED]` `0x5E6A11 → 0x131ACB0` 在上述 rate 更新之后计算本次步进数量。`0x131AED2` 看到新 `secPerTick` 和仍未增加的 `elapsedTicks`。之后 `0x5E6C25 → 0x1364090` 才调用每次 `game_tick`，由 `0x136401B → 0x131A280` 递增 `game_time+0xC`。分段起点取原始 `+0xC`，无需加减 1 或根据周期表预测步长。跳过步进的帧不会经过 `0x131AED2`。

## 分段时间调用点

`[IDB_VERIFIED]` `0x131A770` 没有入参，返回当前线程 `game_time+0xC` 乘 `+0x8` 的 `XMM0` 标量。`0x131A220` 接受并返回 `XMM0` 标量，原函数只乘当前步长，由调用者决定入参是绝对 tick 还是相对时长。下表的调用者均按 MS x64 调用约定留出栈空间，调用后依赖 `XMM0` 返回值。

| RVA | 原始 5 字节 | 结果消费和绝对时间判据 |
| :--- | :--- | :--- |
| `0x156E819` | `E8 52 BF DA FF` | `0x131A770` → `0x156E836` 写视图常量 `0x60AF5B0`（`cb8[25].x`）。 |
| `0x15E25CF` | `E8 9C 81 D3 FF` | `0x131A770` → `gldf` 选择器 0 的输入时间，经 `XMM8` 带入多条函数曲线。 |
| `0x1564032` | `E8 39 67 DB FF` | `0x131A770` → 乘频率后计算渲染周期相位。 |
| `0x158B843` | `E8 28 EF D8 FF` | `0x131A770` → 除以定义的 `+0x14` 周期，作为渲染函数曲线输入。 |
| `0x76A7CC` | `E8 4F FA BA 00` | `0x131A220` 将 `0x76A7C0` 读到的 `game_time+0xC` 转换为普通命中出生时间。 |
| `0x7A1DC2` | `E8 59 84 B7 00` | `0x131A220` 将 `0x7A1DB6` 读到的 `game_time+0xC` 转换为轨迹贴花端点时间。 |
| `0x15E2950` | `E8 CB 78 D3 FF` | `0x131A220` 直接转换 `0x15E2944` 读到的 `game_time+0xC`，结果再乘曲线倍率。 |
| `0x15DB6AD` | `E8 6E EB D3 FF` | `0x131A220` 的输入是渲染计时对象的绝对索引 `[RBX]`。模拟速度非零时由 `0x131A740` 读 `game_time+0xC`。速度为零时 `0x15DB67A` 直接递增 `[RBX]`，可脱离模拟 tick。相邻 `0x15DB697` 输入 `[RBX] - [RBX+4]`，是相对 tick。两处均保留原生换算。 |

`[IDB_VERIFIED]` `0x60AF5B0` 只有 `0x156E836` 的直接数据引用。定向复核贴花及邻近的 `0x131A220` 直接调用，确认普通命中与轨迹端点两处写 `POSITION.w` 时间来源。`0x761964`、`0x762776` 已先减对象记录的起始 tick，其他抽检点用于局部效果时间和持续时长。本次未发现第三个与该视图常量配对的出生点。[贴花消费链](09-forge-decal-timing.md#两个时间值的生产者)

2026-12-05 用户确认 AdaptiveStep-01 的可变步长 B 组实机验收通过。该结论来自分组回执，具体调档轨迹与贴花消费仍以各自原生证据为准。

## 原生性能计时槽

`[IDB_VERIFIED]` `0xAD1040` 在 `0xAD1208/0xAD1215/0xAD1222` 发布三项 `float` 毫秒值。三个生产辅助函数分别在 `0xAD48A0/0xAD4830/0xAD46B0` 维护各自的 12 项环形均值。

| 槽位 | 数据源及等待边界 |
| :--- | :--- |
| `0x6075F88` · `simMs` | `0x5E950C` 写模拟循环的 CPU 秒表毫秒数加 `1.4`。时间读取早于帧尾 `0xAD5217`，因而排除当拍节拍及 `pace()`、`follow()`。秒表覆盖 `0x5E6F40/0x5E6FC0`，这些路径可经 `0x5E8AA0 → 0xAD1040 → 0xAD1285` 内联呈现，不能保证排除 `Present()`。 |
| `0x6075F90` · `renMs` | `0x5E89D0` 读取 CPU 渲染工作线程秒表 `0x50B04A0`。`0xAD1208..0xAD1222` 的发布早于普通绘制的 `0xAD1285 → Present()`，`0xAD10B5/0xAD10D1` 还暂停及恢复部分计时。该秒表由 `0x5E8C70` 多条分支启停，存在 `0x5E907D` 交替呈现和休眠路径。普通绘制的读点顺序不足以证明该槽始终是纯工作时间。 |
| `0x6075F98` · `gpuMs` | `0xAD46B0 → 0x152AD00` 读计时对象 `+0x24`。`0x15521D9` 保存已完成的 GPU 时间戳对差值乘 `1000` 再除 GPU 时钟频率。起止查询分别经 `0x1552664` 及 `0x152B265 → 0x15528F0` 提交，后者早于 `0x152B290` 的呈现调用。`0x15DD180` 对已完成的查询做非等待读回。数值来自 GPU 时间戳，未把四个 CPU 等待调用的墙钟耗时加进统计。 |

## 高帧率渲染降级、BSP 遮挡与光照反馈

- `[IDB_VERIFIED]` RenderSimplification-01 以冻结 Forge 哈希复核 `0xAB1860`。函数在三个槽中选帧号最大者，要求帧号非零、至少为当前帧号减 3，且不大于已读取的 Fence 完成水位。 `0xABE1F0/0xABE1F3` 原样保存槽号，后续以 `-1` 决定是否映射。Track 1 的一帧限制在原生筛选之后生效，可拒绝已完成的槽并主动清待查询位。质量预算、光照反馈及 BSP 分别使用独立的计算与挂点。

- `[IDB_VERIFIED]` `0x1551E60` 以渲染选项 `0x614194C` 在 `XMM10` 选择质量预算。选项 1 加载 `16.667f`，选项 2 加载 `33.333f`，其他选项到 `0x1551ECF` 时为零。CPU/GPU 比较门限为该预算乘原生批数，超限每次扣 `0.033333335f`，下限 `0.5f`，回升每次加 `0.001666667f`。`0x155BBF0` 另有独立降级分支。共同尾部 `0x1552627` 可从计时对象 `RBX + 0x14/0x18/0x2C` 读取降级倍率与原生在途深度，包含原生覆盖值。
- `[IDB_VERIFIED]` `0x155243A` 仅为选项 1 进入限流。深度等于 2 时，静态门限在首次进入该分支时以 `XMM10 / 3.0f` 初始化，随后比较剩余预算；深度大于 2 的分支可将返回值置 1。返回 0 时，`0xAD1040` 跳过该拍绘制、渲染帧号递增和 `0xAD1285 → 0x152B200` 的 Present。`[CODE_VERIFIED]` 原生全屏中的 `pace()` 等待 `0x152B290` 调用包装器的 Present 通知，20 ms 超时后停用等待 250 ms。`follow()` 在窗口模式等待帧所有者取走已发布帧，信号来源不同。
- `[IDB_VERIFIED]` `0x15955B0` 在 BSP 的 `+0x600` 指针所指位图登记待查询位。后方遮挡位图以簇数 `+0x2CC` 计算跨度。`0xAB1BD0` 写三槽回读，槽帧号在回读对象 `+0x38 + 8 × slot`，由 `0x15B29A0` 读取 `0x485E470`。`0xAB1860` 用围栏完成值筛选最近三个渲染帧的有效槽，唯一代码调用方为 `0xABE180 @ 0xABE1EB`。`0xABE1F0` 读取其 32 位槽号。返回 `-1` 时不映射回读槽，原生清遮挡位并保留待查询位。有槽时，原生把当前待查询位与所选槽结果配对，零像素置遮挡，随后清该待查询位。待查询位无帧号。`[UNVERIFIED]` 仍需把实机中旧槽拦截增量与建筑闪变时段对齐。
- `[IDB_VERIFIED]` `0x1566576` 以 `ECX/XMM1` 将数量与预算倍率传给 `0x155D9B0`，更新 `0x614190C`。`0x1558091` 仅以 `ECX` 将数量传给 `0x155D940`，更新 `0x61418FC`，调用方未读取该函数的返回寄存器。两条反馈根据数量与预算的关系，每次调用乘 `1.1f` 或 `1.01f`，或乘 `0.99f` 再加对应的补数，最后钳位到至少 `1.0f`。原生函数未从时间差缩放步进。
- `[IDB_VERIFIED]` `0x2A1A0C2` 是 `0x2A19D10` 的唯一代码调用点。`RCX` 传资源流送对象。函数至少执行一次原生降档时以 `AL` 返回非零，调用方据此调整原有计数。一次命中可涉及多个资源，该值无法独立归属画面中某个材质。
- `[CODE_VERIFIED]` 扩展选项 3–5 在 `0x1551ECF` 显式写 `16.667f`，模拟步长仍由原计时器负责，30/60 FPS 保持各自原生预算。RenderSimplification-01 实验候选恢复 `0xABE1F0` 原生指令，待查询位和遮挡位完全由原生处理。 `0x155243A` 与 Present 路径沿用 Forge。BSP 删除对背景及建筑闪烁的影响未实测。
- `[CODE_VERIFIED]` 两处反馈调用在扩展选项按原生微秒时钟累计整数 60 Hz 步数。每步使用原生比较、乘数和下限。调档、时钟倒退或停顿超过 250 ms 后重建采样锚点。30/60 FPS 保持原生每次调用一步。读回极值和累计计数通过既有 `op 9` 的 `display.renderFeedback` 及 GPU 退休统计事件的 `displayFeedback` 读取。预算与倍率极值采自扩展档位，纹理调用和命中累计覆盖进程内各档位。详见 [PB-18](../diagnostics/troubleshooting-playbooks.md#pb-18高帧率阴影建筑与材质跳变)。
- `[LIVE_VERIFIED]` 2026-12-05，用户确认 Track 1 修复通过，高帧率渲染跳变已解决。回执支持画面验收结论。队列深度、BSP 拦截与纹理降档计数仍以原生日志为证。

## 过场

- `[LIVE_VERIFIED]` 2026-12-11 用户在第一关实时过场确认 60 FPS 下阴影、雾效闪烁消失。结论来自画面观察。新候选的节拍、呈现、动画速度与音画同步另行验收。
- `[IDB_VERIFIED]` 冻结 Forge 中 `0xAD4960` 写原生 Metronome Mode `0x5EB08B4`。帧末 `0xAD51CA` 用 16 B 步幅读取周期，`0xAD520D` 可独立加载 `33333`。`0xAD4E60` 用同一表将周期换算为模拟 tick rate。`0x71F610` 将 show tick 换算为秒，再乘 show 源帧率，调用 `floorf` 的既有替换路径在 60 Hz 继续交付分数帧。`0x152B200` 内的 Present sync interval 由图形配置和 VSync 位选择，模拟周期由主循环节拍拥有。
- `[IDB_VERIFIED]` `0x71BD94 → 0xACDDB0` 保存旧模式后进入 1，show 退出经 `0xACDCC0` 恢复旧值。正常多线程 3D 绘制中，`0x5E6F40 → 0x5E8B50` 发布帧信号，`0x5E8C70` 等待并重置后才进入 `0x5E8AA0 → 0xAD1040 → 0x152B200` 完成普通帧呈现。主线程绘制分支在同一主循环中消费。
- `[CODE_VERIFIED]` RenderSimplification-01 的实时过场候选在既有 `0xAD5217` 写入的 `PeriodTable[1]` 以 `16666 µs` 表示 60 Hz，原生 30 FPS 档保留 `33333 µs`。AdaptiveStep 保持过场暂停采样及出场预热，策略返回的游玩档只更新 `PeriodTable[0]`。周期表切换、独立强制 30 Hz 和原生呈现参数沿用既有路径。
| 模块 RVA | 原生行为 |
| :--- | :--- |
| `0x71CFA6`、`0x71CE94`、`0x71F69D` | `[IDB_VERIFIED]` 第一处仅放行 `EAX=30`。`0x71CE94` 在 show `+0x34` 为 1 且 `+0x38` bit 8 清零时，把插值分数 `XMM2` 置零。`0x71F69D` 尾跳 `floorf`，处理 show 浮点帧。扩展档开放 cinematic 模式的更新和上述两处插值。 |
| `0x71CB4F` | `[IDB_VERIFIED]` 原生把音频位置差从毫秒转换成 tick，再将余数转换回整数毫秒。高于 30 Hz 时保留毫秒小数余量，以限制长过场的累计音画偏差。 |
| `0x71D16F`、`0x71D392`、`0x71E5E5` | `[IDB_VERIFIED]` 区域加载比较 `+0x20 <= 300`，资源加载比较 `+0x30 < 120`。延续各自原生比较方向，阈值按模拟速率和模式基准换算。 |
| `0x7203F2/0x72051C`、`0x72046E/0x720564/0x7205C1/0x720610` | `[IDB_VERIFIED]` 事件首个 32 位字分别用 bits 4–17 和 18–31 存首尾等待。`0x720766` 与 `0x722D31` 读取并扣减等待；低位标志 `4/8` 标明计时启用。超出 `0x3FFF` 的正等待应暂存余量并在扣减前续填。固定档无需按速率重标已排队事件。 |

## FOV 与窗口模式

- `[IDB_VERIFIED]` `0x6F1F22` 调 `0x79A140`，`XMM3`/`XMM0` 分别是角度入参、返回值，调用者在 `0x6F1F4D` 写入结果。原生从效果强度差计算倍率，对完整角度用 `atanf(k * tanf(fov))`，再钳入 1°–150°。输入跨 90° 时，负切线会把结果压到下限。改用峰值前的安全参考角采样原生倍率，并在常规与扩展帧率下安装同一修复。
- `[IDB_VERIFIED]` `0x60BB97/0x60BB9D` 将 Alt+Enter 的目标与待处理位写入 `0x50B38D1/0x50B38D0`。原生 `0x610370` 也以两次 `xchg` 发布这两个值。`0x60FF6F..0x60FF91` 读取请求、经 `0x60FF89` 调 `0x612250(view, full)`，再清 pending。`0x50B3C9B` 表示原生全屏。
- `[IDB_VERIFIED]` `0x60D49E` 调 `0x6119D0(view)`。成功后原生更新全屏状态。Borderless 到达显示器尺寸时须在这个调用点阻止自动进入原生全屏。
- `[CODE_VERIFIED]` 外层 `ApplicationFrameWindow` 样式归托管跟随器。退出 Borderless 切回 FullScreen 时，先恢复外层样式，再由 Forge 发起 `0x610370` 请求。`DisplayOptions` 32 B 及 `H5DS` 资源格式保持原契约。贴花时钟的实机边界见[贴花时序](09-forge-decal-timing.md)。

## 局内自动分辨率与手动改分

- `[CODE_VERIFIED]` 启动器将 `3840 × 2160` 作为 `2160` 保存并交给 Forge 启动链路。冷启且已有 `graphics_settings` 时，按原有 v8 格式只更新宽高。窗口模式沿用 UWP `ApplicationView` 调整与渲染宽高回读，受实际可用窗口尺寸限制。分辨率预设与 4K UI 资产门控是独立设置。
- `[IDB_VERIFIED]` 渲染调用点 `0xAD1419 → 0x155F520` 在游戏模式和图形设置门控满足时，经唯一调用点 `0x155F612` 进入 `0x155E0C0`。采满 60 个合格样本后，它把 CPU/GPU 平均耗时写到 `0x614168C/0x6141690`，并置 `0x6141688`。随后 `game_tick` 经 `0x1363BE2 → 0x155F120 → 0x155F434` 消费该标志并调用 `0x155D590`。采样器的延迟分支还可用 `0x6141689` 请求 `0x155F3E8` 显式重用档位 0。
- `[IDB_VERIFIED]` `0x155D678` 将 `EDI` 初始化为 `-1`。在 CPU ≤ 6 ms、GPU > 9 ms 的宽度分支，`0x155D6A6` 读常量 `1920`，`0x155D6AC` 比较 `0x4857610`，`0x155D6B2` 的 `7E 37` 是短跳 `jle 0x155D6EB`。更宽时可计算出 `EDI=0..4`。档位变化时，`0x155D6F5` 调 `0x155D2E0`。`0x155D37C` 的 `E8 7F 15 00 00` 属于该函数按项目序号循环的 `case 0`，每个档位都会走该分辨率项目。`EDI ≥ 0` 时还可经 `0x155D713 → 0x155AFC0` 和 `0x155D720` 的 `E8 DB 11 00 00` 再调 `0x155E900`。同档位则经 `0x155D727 → 0x155DDF0`，有效的已存设置可在 `0x155E064` 调同一 setter。因此 `EDI=-1` 只能截断 `0x155D720`。
- `[IDB_VERIFIED]` `0x155E900 → 0x155B980` 置 `0x4857618` 并写入请求尺寸。渲染帧开头 `0xAD1414 → 0x15314F0` 消费尺寸变更并排空队列，在 `0x1531643 → 0x155CCE0` 调用交换链 `ResizeBuffers`。同一重建分支经 `0x1531674 → 0x1C04690 → 0x2EF1F30 → 0x2F1C140 → 0x2F23D90 → 0x2EF0FD0` 重建字体图集。旧 `0x6FDBE90` 的引用计数到释放分支时，`0x2EF1041 → 0x157A640 → 0x15DE090` 归还描述符。`[UNVERIFIED]` 仅凭此调用链无法归属 DRED 首个故障的具体资源或描述符槽。
- `[IDB_VERIFIED]` `0x155F609` 的 `76 0D` 是 `jbe 0x155F618`。使用等宽 `EB 0D` 走原生清理分支，跳过 `0x155F612` 的局内采样调用。原生启动读取 `0x155DD20 → 0x155DDF0`，默认值恢复经 `0x155E610 → 0x155E74C`，硬件检测回调经 `0x155D230`。菜单分辨率 setter 在 `0x1F83C7D` 直接调用 `0x155E900`。`[CODE_VERIFIED]` 启动器的 `GraphicsSettingsDispatch::applyResolution` 也直调 `0x155E900`，支持列表由现有入口校验。
- `[LIVE_VERIFIED]` 使用包含 `ALLOW_RENDER_TARGET` 豁免与 `0x155F609` 跳过局内 DRS 采样的同一探针（SHA-256 前缀 `09f38c2d692e69f9`）实测，`2K / 1800p / 4K` 仍全数复现 `0x887A0006`，证明局内 DRS 并非本次高分辨率跨档崩溃根因。
- `[CODE_VERIFIED]` HighRes-Fxaa-Fix-01 移除 `0x155F609` 的试验写入，恢复由原生 `76 0D` 分支决定局内采样。

## 后处理 FXAA（CS 211 vs PS 212）与高分辨率阈值边界

- `[IDB_VERIFIED]` **五档分辨率原生落地与唯一 `> 4096` 分叉**：`0x155E900 → 0x155B980 → 0x155B3E0` 匹配 `16:9` 预设表 `0x3618B70[0..9]`（`(960,540)` 至 `(5120,2880)`），`5K (5120×2880)` 以原生尺寸落地并创建 `0x4885480` 定义的全部 87 个 RT（`0x1530C00 → 0x1530920 → 0x1530480`，如主场景 `RT #6`/`#32` 与前景 `RT #5`），不存在 `4096` 分辨率钳制。全渲染器（`0x1500000..0x1650000`）与流送器（`0x6D8000..0x6DF000`、`0x2A00000..0x2A25000`）`.text` 中唯一的 `width > 0x1000 (4096)` 逻辑分叉由 `TLS[+0x3050]+0xA0` 经全模块唯一同步写点 `0x155EE30 @ 0x155F015` 写入全局 `dword_6141940`（全模块共 4 处引用：1 写 `0x155F015`，3 读 `0x15B9840`、`0x15B66AD`、`0x15B6725`），控制后处理 AA/FXAA 路径（`0x15B9790 → 0x15B65E0`）。
- `[IDB_VERIFIED]` `[FILE_VERIFIED]` **`CS 211`（`fxaa_cs`）硬上限越界与 `12-bit` 打包限制**：
  - 当 `dword_6141940 == 2`（原生 `width <= 4096`，覆盖 `1080p / 2K / 1800p / 4K`）时，`0x15B9790` 将 ToneMap 输出绑定至 `RT #6 (_surface_present)` 与 `RT #61 (_surface_fxaaLuminance)`，`0x15B65E0` 在主图形队列依次提交 4 个 `CS 211`（`fxaa_cs`, `0xc2fef12d`, stage `4`）Pass：`0x15B68C9/8F3` `(211,4,0)` `Dispatch(w/8,h/8,1)` → `0x15B6960/973` `(211,4,1)` `Dispatch(1,1,1)` → `0x15B69CC/9EF` & `0x15B6A06/A2A` 两次 `ExecuteIndirect` 写 `RT #6` UAV，最后 `0x15B6A9A/AC9` 调 `0x1585690(..., 8)` 清零计数器。
  - 两块全局 Counter StructuredBuffer `BUF[5]`（`0x488532C`）与 `BUF[6]`（`0x4885348`）硬编码为 `flags=0x408, kind=2, NumElements=0x80000 (524,288), StructureByteStride=16`（经 `0x1530C00 → 0x152F9E0 → 0x157A930/0x157B0B0` 创建 SRV+UAV 与 8B Counter，各固定 `8 MiB`，不随分辨率扩容）。
  - `fxaa_cs` DXBC 实证：① Pass #0（`variant #0`, `dxbc_len=4572`, `tg(8,8,1)`）用 `ishl r1.xy, vThreadID.yxyy, l(20, 8, 0, 0)` 进行 **12-bit** 位宽打包 `(X, Y)`（最大 `4095`），且对 `imm_atomic_alloc` 返回索引**无任何 `< 524,288` 边界检查**即直接 `store_structured u0/u1`；② Pass #1（`variant #1`, `dxbc_len=1668`, `tg(64,1,1)`）同样无上限写 `l(-1,-1,0,-1)` 并将未钳制的 `(N + 63) >> 6` 写入 Indirect 参数 `u2`；③ Pass #2/#3（`variants #2/#3`, `0x28390573`/`0xaa99e6b7`, `dxbc_len=3632`, `tg(64,1,1)`）消费 `t1` 时对 `vThreadID.x >= 524,288` 直接越界读并按 `0xFFF (4095)` 解包坐标。
  - 阈值占比：`524,288` 在 `1080p`（`2,073,600` px）占总像素 `25.28%`，在 `2K / 1800p / 4K`（`3,686,400 / 5,760,000 / 8,294,400` px）骤降至 `14.22% / 9.10% / 6.32%`，高对比或高清流送场景极易越界触发硬件 MMU Fault；且受限于 `12-bit` 坐标打包，单纯扩容 `BUF[5]/BUF[6]` 无法解除超 `4096` 宽度限制。
- `[IDB_VERIFIED]` `[FILE_VERIFIED]` **`PS 212`（`fxaa` variant `#2`）完备性与表面契约**：
  - 当 `dword_6141940 == 3`（原生 `width > 4096`）时，`0x15B9790` 输出至 `RT #32 (_surface_fxaaColor)` + `RT #61 (_surface_fxaaLuminance)`，`0x15B65E0`（`0x15B66B7..0x15B676C`）完全跳过 `CS 211` 与 `BUF[5]/BUF[6]`，调用 `0x15B5A80(212, dword_6141940 - 1, 32, 61, 6, 3, 1.0f, 1.0f, 1.0f, 1.0f)` 执行标准全屏归一化 UV 采样的 **`PS 212`（`fxaa variant #2`**，VS `692 B` / PS `7288 B`, `125` 指令槽）：绑定 RTV0=`RT #6`、SRV0=`RT #32`、SRV1=`RT #61`、Sampler `qword_6160BC0[3]`（`0x1588C40` `case 3`: `Filter=20` 线性、`AddressU/V/W=3` Clamp），实时从 `RT #32` 取 `1/w, 1/h` 写 `cbFXAAInputs`，**零 UAV、零 `12-bit` 坐标假设**，并在 `0x15B5CC6/0x15B5CD8` 主动解绑 SRV 0/1。
  - `RT #6`（`0x4885600`, `flags=0x2100`, `fmt=28`）、`RT #32`（`0x4885C80`, `flags=0x2100`, `fmt=28`）与 `RT #61`（`0x48863C0`, `flags=0x2180`, `fmt=61`）均为 `1.0×` 缩放、`flags & 0x200 == 0`，在全部分辨率冷启/改分/挂起恢复时无条件创建与释放（`0x1530C00`/`0x15312F0`/`0x15314F0`），且渲染器 `.text` 中 `RT #32/#61` 仅由 `0x15B9790 → 0x15B65E0 → 0x15B5A80` 消费。
  - 切勿仅改分派条件让 `dword_6141940 == 2` 落入 `0x15B5A80`，否则 `0x15B6725..0x15B6748` 会传入 `dword_6141940 - 1 = 1`，使着色器退化为 `variant #1`（171 槽）而非原生 5K 的 `variant #2`。
- `[IDB_VERIFIED]` `[CODE_VERIFIED]` **全模块仅有的 3 处 `width > 0x1000` 门禁与冷启契约**：
  - 全 `.text` 穷举仅存在 3 处 `cmp [reg+0A4h], 1000h` 门禁（与 `native/forge_probe/` 既有补丁零字节重叠）：① `0x155D435`（`imm32` 位于 `0x155D43B`，`0x155D2E0` 预设表 `case 6`）；② `0x155E971`（`imm32` 位于 `0x155E977`，`0x155E900` 分辨率设置与启动读盘校验 `0x155E064`）；③ `0x155EC9D`（`imm32` 位于 `0x155ECA3`，`0x155EC80` AA 设置器，输入 `0` 仍保持关闭 AA；UI Getter `0x1F80720` 与 Setter `0x1F83810` 经 `dword_3842B08` 同步 `2/3`）。
  - 静态模板 `0x4857720 + 0xA0` 初值为 `2`；Forge 启动读盘 `0x155DD20 → 0x155DDF0 → 0x155E064 → 0x155E900` 早于主菜单 `op 22` 桥接安装，因此冷启直入 `> 1920` 分辨率时，安装补丁后还须在持有有效 `TLS[+0x3050]` 的原生渲染线程上对已有 `== 2` 状态执行一次归一化（如调用已打补丁的 `0x155EC80(2)`）。
  - `[IDB_VERIFIED]` `0x155EC80..0x155EC8E` 入口 15 B 为 `8B 15 E6 E8 9B 04 65 48 8B 04 25 58 00 00 00`。前两条指令读 `TlsIndex` 和 `GS:[0x58]`，随后沿静态 TLS 槽取 `+0x3050` 指向的设置块。函数至 `0x155ECCC` 只用 `RAX/RDX/R8/RCX` 等易失寄存器，不调整栈、不调用其他函数。UI 调用点 `0x1F83825` 以 `ECX` 传参，返回后直接收栈。因此探针可按 `void __fastcall(int32_t)` 调用。两条分支只写设置块的 `+0xA0`，等宽降阈后，宽度大于 1920 时传入 `2` 产生 `3`，不触发 `ResizeBuffers`。此次在关闭自动分析的 IDB 副本上核对 48、64 和 77 B 三段原始字节，关闭时未保存，随后删除副本。
  - `[CODE_VERIFIED]` `PrepareHighResFxaaThreshold` 全字节检查 `0x155D425..0x155D454`、`0x155E960..0x155E99F` 与 `0x155EC80..0x155ECCC`，再检查 3 个 `imm32` 的写入范围。检查通过后将 `00 10 00 00 → 80 07 00 00` 加入同一 `NativePatchSet`。桥接事务写完阈值才启用归一化。现有 Frame 3 入口在读到有效设置块后抢占一次任务，只有 `width > 1920 && aa == 2` 才调用原生 AA 设置器。主更新路径继续服务已存在的图形工作。候选在冷启时的帧消费与画面仍待实机验收。
- `[IDB_VERIFIED]` `[LIVE_VERIFIED]` **`i343::wpfrender` 主帧提交顺序、五档对照与 DRED 边界**：
  - 主帧时序：`0xAD12E0` 先经 `0x155F520 → 0x155EE30` 刷新 `dword_6141940`，再于 `0x156D216 → 0x15B9790 → 0x15B65E0` 录制 4 个 `CS 211` Pass（无中间 GPU 同步）；随后 `0x156D2E7 → 0x156D490 → 0x156D55B → 0x1C057D0 → 0x15FE650` 在 `dword_488C7A0 == 3` 时先调 `0x1529700(1, 0)`（仅轮换状态对象不等待）并紧接经 `0x15FE7EA` 回放 `i343::wpfrender`（`L"UIUpdate"` @ `0x331B140`）工作线程命令列表（`0x160F410`，`logicalIndex = 9` 文本 `DrawIndexedInstanced(600)`），最后于 `0xAD1285 → 0x152B200 → 0x152B290 → 0x155CA30` 执行 `Present`。
  - 五档同探针（`09f38c2d692e69f9`，已含 RT 豁免与 `0x155F609` 跳过 DRS）实机对照：`1080p` **PASS**；`2K / 1800p / 4K` 均在《未证实》`w1_unconfirmed_reports` /《风暴前夕》`w2_campsite_return` 触发 `0x887A0006`（DRED 死点 `0x160F410` `logicalIndex = 9`、`nvlddmkm Event 13` 恒为 `(0x4, 0x1c813b60, 0x1104)`）；`5K (PID 42164)` 连续通过两关后，**同进程切回 `2K` 立即复现 `0x887A0006`**。`[UNVERIFIED]` “DRED 停于 `0x160F410` `logicalIndex = 9` 系异步批内 `CS 211` 越界触发 TDR 的硬件滞后表现”在降阈补丁实机验收通过前仍保持未证实边界。

- `[LIVE_VERIFIED]` 2026-12-03，HighRes-Fxaa-Fix-01 的已加载探针经转储与暂存 DLL 哈希核对，桥接提交返回 0。PID 36556 在《未证实》再次观察到 `0x887A0006` 与 27 条 `nvlddmkm Event 13`。`[UNVERIFIED]` 此次转储和日志缺少阈值读回、实际宽度、AA 全局模式与着色器分支，尚无法确认崩前消费的是 `CS 211` 或 `PS 212`。

- `[LIVE_VERIFIED]` HighRes-Fxaa-Fix-01 后续 PID `42084`（直接关闭 AA）与 `49964`（手动改分后关闭 AA）在用户操作后均于《未证实》复现 `0x887A0006`、27 条 Event 13 及相同 ESR，两轮均有崩溃前的材质 pin 采样。`[UNVERIFIED]` 当轮未同步读取 AA 全局值、实际着色器分支、GPU 故障 VA 或故障资源。
- `[CODE_VERIFIED]` StreamFix-01 的生产默认值 `ASAR_HIGH_RES_FXAA_THRESHOLD=0` 排除 `prepare-high-res-fxaa-threshold` 注册项，桥接提交因此也不会为该项启用冷启归一化。阈值准备与冷启判定函数仍由 `TestHighResFxaaThreshold` 覆盖。[生产注册表](../../../native/forge_probe/campaign/CampaignPatchTransaction.cpp) · [原生测试](../../../native/tests/DisplayPolicy.cpp)

## UWP 恢复时的交换链重建

- [IDB_VERIFIED] 原生渲染线程在 `0x5E8D6D` 调用旧资源清理 `0x1530E30`，随后在 `0x5E8D8F` 调用重建 `0x1530DC0`。重建先调用 `0x1530C00` 初始化渲染目标，再经 `0x1529DD0 → 0x155C220 → 0x155CC60 → 0x155C620` 建交换链。`0x155C7B7` 调用工厂虚表 `+0x80`，返回地址为 `0x155C7BD`。交换链成功后才经 `0x15309E0` 创建并绑定后缓冲区视图。
- [IDB_VERIFIED] 创建失败时 `0x155C220` 返回索引 `-1`，`0x1529DD0` 将其写入 `0x6075F44`，随后在 `0x1529EAF` 将操作返回码转为正数 `1`。`0x1530DC0` 只在有符号负值时跳过 `0x15CF5F0`，故仍执行成功分支。`0x5E8DB3` 也会在这条返回路径设置状态位 `0x50B0710`，该位由 `0x5E8020` 查询。内部状态可标成就绪，即使当前交换链索引无效。
- [IDB_VERIFIED] `0x155C280` 对符合条件的旧链调用 `0x155CAF0`，后者先调用交换链 COM `Release`，随后循环三次经 `0x1531230 → 0x15311B0 → 0x1530FA0` 释放三个后缓冲区渲染目标（`0x158A520 → 0x157A640` 释放 RTV、`0x158A580 → 0x157A700` 将后缓冲区底层资源包装入队至 `0x6141C40 + 0x1B8` 原生延迟销毁队列 `0x15DA0D0`），再清零本地链槽并将活动计数 `a1[9348]` 复位为 `0`、空闲槽表 `a1[9349..9351]` 复位为 `{0, 1, 2}`。随后 `0x1530E30` 经 `0x15312F0` 释放其余渲染目标、经 `0x15C5D50` 释放全局视图，最后在 `0x1530EA2` 调用 `0x15D9460(&0x6141C40, 0, a3=1)`：先经 `0x15D9DC0`（Queue `Signal`）与 `0x15DA330`（`WaitForSingleObject` 同步围栏等待）完成 GPU 排空，再清空原生延迟销毁队列，经 `0x157A840 → 0x157A8D0 → 0x157A5D0` 释放包括三个旧交换链后缓冲区在内的所有 `ID3D12Resource*`。
- [IDB_VERIFIED] `0x155C220` 在整个二进制内仅有唯一调用者 `0x1529DD0`，且 `0x1529DD0` 在调用前必先执行 `0x155C280` 复位 `a1[9348]=0` 与 `a1[9349..9351]={0, 1, 2}`；因此新建交换链成功时写入 `0x6075F44` 的活动链索引恒为 `0`（失败时为 `-1`），`SurfaceResumeGuard` 按槽 0（`manager + 24`）寻址与原生一致。
- [IDB_VERIFIED] 描述符归还 `0x15DE090` 在 `0x15DE0C8` 更新 `descriptorBlock + 0x1C`，要求块指针有效。`0x157A640` 用 `0x6142080` 归还类型 4 的 RTV 描述符，分配侧 `0x157ACF0` 调用 `CreateRenderTargetView`。`[LOG_VERIFIED]` `render-17204.jsonl`（`sequence: 3214`，`process.exit-stack`，模块基址 `0x7FF6DE110000`）已抓到完整 16 帧栈：`0x5E9FD1 → 0x5E8D6D (ret 0x5E8D72) → 0x1530E30 (+0x5D) → 0x15C5DDA → 0x157A640 (+0x4C) → 0x15DE0C8`，确认为交换链重建失败后未绑定有效描述符块导致的次生清理崩溃。
- [IDB_VERIFIED] `0x5E8D40` 的读位控制包含原生挂起/恢复事件的整个渲染段。`0x5E57F0` 和 `0x5E5840` 会同步 `0x50B1988`、`0x50B1998` 两个事件，渲染段在 `0x5E8D5C`、`0x5E8D79`、`0x5E8DA0` 配合推进。[LIVE_VERIFIED] 2026-12-03，实验性延后该渲染段时，Forge 在恢复动作前以 Windows Application Hang 1002、`Quiesce` 退出。后续实验保留握手并拒绝发布无效交换链，恢复时仍报同样的 DXGI 错误，关窗阶段复现空描述符归还。两项实验补丁已回撤。
- [LIVE_VERIFIED] 五次恢复故障包含同一 DXGI 失败栈。`CreateSwapChainForCoreWindow → InitializeSwapChainCompositionState → UpdateGlobalDCompositionInfo` 路径抛出 `E_ACCESSDENIED`。六份转储均在 `0x15DE0C8` 写入地址 `0x1C`，归还逻辑涉及 RTV 和 CBV/SRV/UAV 两类描述符池。另有同探针版本的挂起恢复后原生出帧正例（`render-52640.jsonl`，挂起/恢复发生在探针桥接安装之前）。
- [IDB_VERIFIED] 当 `GpuDeferredRelease` 在 `0x157A5D0` 无条件对所有资源执行额外 `AddRef()` 与 4 帧保活时，`0x1530E30 → 0x15D9460(a3=1)` 释放的旧交换链后缓冲区因挂起停帧无法归零，占死 `CoreWindow` 的 DirectComposition 组合层，导致唤醒建链 `0x80070005`。[GPU 退休边界](11-forge-gpu-retirement.md)
- [UNVERIFIED] 豁免 `D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET` 资源延迟释放后的实机挂起/恢复出帧与正常关窗验收仍待受控实机复验。

- `[IDB_VERIFIED]` dxgi.dll（PE 时间戳 `0x43E01DCB`、大小 `0x13B000`、CodeView GUID `789AB40681C0E74D317E847CB26B52DB` age 1；Windows build 26300、NVIDIA 32.0.16.2114）失败栈：`+0x8DFC8 CreateSwapChainForCoreWindow → +0x2E7C3 CreateSwapChainImpl → +0x1E86C InitializeSwapChainCompositionState → +0x87306 UpdateGlobalDCompositionInfo → +0xC4AC DXGIThrowFailure`。
- `[LIVE_VERIFIED]` 六份崩溃转储寄存器一致：`RIP=Forge+0x15DE0C8`、`RAX=0`、`RSI=1`、写地址 `0x1C`；三份 `RDI=Forge+0x6142080`（RTV 池），三份 `RDI=Forge+0x6141F80`（CBV/SRV/UAV 池）。

## 未移植的上游补偿与开关

- `[CODE_VERIFIED]` 上游 Plus 的两处补偿刻意未移植：`0x7229B2`（`ComposerFunctionCompletion` 的 `bamf` 补丁）与 `0x8549AF`（Lua 等待重标定 `rescaleWaits`）。只有实机证明扩展帧率下单人脚本计时漂移时才重新评估 `0x8549AF`。
- `[CODE_VERIFIED]` 自适应分段步长只在冷启动时读取 `ASARNEXUS_ADAPTIVE_STEP=1` 且已开启扩展帧率支持时启用（`native/forge_probe/graphics/DisplayTiming.h`）。
- `[UNVERIFIED]` 若跳过 DRS 后仍崩溃，下一个待查假设是 WPF 文本批次 `0x800` 与 VS `0xab5200fb` 的 `CB4[256]` 容量关系（WPF 文本批次检查位于 `0x2F18D67`）。
