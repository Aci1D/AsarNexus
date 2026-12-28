# 12｜Forge 模块解压与音频标签

Forge 12719，PE 时间戳 `0x5A9E5422`。IDB 输入 SHA-256 为 `D4CBAF4D675E3CF61A215944C8E75F60AFB1313FA71632C2C607C2AA33F1EE61`。以下地址为模块 RVA。`[IDB_VERIFIED]`

## zlib 模块块

- `[IDB_VERIFIED]` `0xABCE80` 把缓冲地址和大小写到对象内 `z_stream`（对象 `+8`），在 `0xABCEC9` 调 `0xDA7610(z_stream*, 0)`，随后回写缓冲地址和剩余量。`EDX=0` 对应 `Z_NO_FLUSH`。返回为 32 位 zlib 状态。入口指令与 `E8 42 A7 2E 00` 是加速安装的校验点。
- `[IDB_VERIFIED]` `z_stream` 的输入地址、剩余量、总量在 `+0/+8/+0xC`，输出对应 `+0x10/+0x18/+0x1C`。`+0x20` 为错误消息，`+0x28` 为状态，`+0x30/+0x38/+0x40` 为分配器、释放器、用户参数，`+0x48/+0x4C` 为 `data_type` 和 Adler-32。
- `[IDB_VERIFIED]` `0xDA8F20` 清状态的 `wsize/whave/wnext`，`0xDA9020` 重置流总量、消息、模式 `HEAD=0`、末块位、字典、`dmax` 与位累积器。状态 `+0x8` 为封装模式，`+0x14/+0x18/+0x1C` 为距离上限、校验和、累计输出，`+0x28..+0x3F` 为窗口参数及窗口地址，`+0x40/+0x44` 为位累积器和位数。
- `[IDB_VERIFIED]` zlib 校验块尾后推进到 `DONE=28`，返回 `1`。更新进出地址、剩余量、总量和校验和；正常 zlib 流的 `data_type=64`，位累积器为空。因为包装器使用 `Z_NO_FLUSH`，成功且有输出时 `0xDA90A0` 还会保留历史窗口。首次通过 `zalloc(opaque, 1 << wbits, 1)` 分配，保留最近至多 32 KiB。窗口初始为空时，`whave=min(written,wsize)`；`wnext` 为短输出长度，装满时为 0。
- `[CODE_VERIFIED]` miniz 只接收初始的整块 32 KiB 窗口 zlib 流。先在加载线程的暂存缓冲完成解码与校验。解码、分配或输入边界失配时，交原生函数消费原缓冲和原状态。对成功且可提交的流设置窗口、输出与 `DONE`。

## `snd!` 标签查询

- `[IDB_VERIFIED]` `0xA8DEBF`（所在函数入口 `0xA8DE80`，见 `SoundTagGuard.h`） 把标签句柄地址与 `EDX='snd!'` 传给 `0x29EFB20`，空返回沿原生静音路径离开。非空返回被读 `+0x10` 标志，并按分支读取 `+0x30/+0x50` 的 bank 引用及其 `+0x1C` 字段。
- `[IDB_VERIFIED]` `0x29EFB20` 的快路使用 `0x6C0B500`，以 `handle >> 15` 取表，匹配根 `+0x0C` 后直接返回，未使用 `EDX` 比较组。慢路在 `0x29EE960` 核验组。`0x5F20768` 的 `TagPool` 行跨度 88 B，行 `+0` 为完整句柄，`+0x20` 为组指针，`+0x28` 为根定义，组 `+0x0C` 为 FourCC。[纹理标签快表证据](08-forge-texture-streaming.md)
- `[IDB_VERIFIED]` `0xA9FEE8` 构造路径引用 `0x340C5D0` 为根虚表。`snd!` 护栏须同时证实行身份、`snd!` 组、根定义可读、根句柄和预期虚表。护栏验证根对象，bank 引用内部的后续消费仍由各自原生路径负责。
