# 运行原理与排障速查

第一次接触项目先读这一页：程序由哪些进程组成、单人和合作各自怎么跑起来、数据和日志在哪、出问题先看哪里。细节在各主题页。

## 1. 进程

| 进程 | 来源 | 作用 |
| :--- | :--- | :--- |
| `AsarNexus.exe` | `src/AsarNexus.Launcher` | 界面。持有设置与输入草稿，通过唯一的 `BackendSupervisor` 连接后台；不直接碰游戏进程。需要管理员权限。 |
| `NexusProbe.exe --role agent` | `src/AsarNexus.NexusProbe` + `Probe.Core` | 常驻后台，`ForgeAgentActor` 负责本机 Forge：校验、注入、单人启动、合作客户端（`CoopClientCoordinator`）、客户端存档同步。 |
| `NexusProbe.exe --role host` | 同上 | 按需启动的合作房主：`RoomAuthorityActor`（房间、席位、TLS 对端服务）+ `MatchRunner`（LocalDS 启停与对局监控）。 |
| `AsarNexus.ConversionWorker.exe` | `src/AsarNexus.ConversionWorker` | 短生命周期转换进程，作业：`convert-pc`、`build-ds-overlay`、`build-ds-standalone`、`verify-cache`、`wgs-saves`。 |
| `AsarNexus.InjectorHost.exe` | `native/injector` | 把探针注入目标进程；也负责崩溃/退出采集。 |
| `AsarNexus.ForgeProbe.dll` + `AsarNexus.Diagnostics.dll` | `native/forge_probe`、`native/diagnostics` | 注入 `Halo5Forge.exe`：显示与计时补丁、合作大厅桥接、存档钩子、渲染保护、诊断日志。 |
| `AsarNexus.DsProbe.dll` | `native/ds_probe` | 注入 `halo5server.exe`（LocalDS）：启动参数、协议翻译、成员准入、DTMS 存档、状态上报。 |
| `AsarNexus.ShaderTools.dll` | `native/shader_tools` | 转换时在进程内做 DXBC 哈希与 D3D11 着色器校验。 |
| `easytier-core.exe` | 第三方（`bin/easytier/`） | 可选的虚拟局域网，由启动器托管。 |

进程间通信统一使用 8 字节帧头的全双工控制协议（`Magic 0x584E`，`Request/Reply/Push/Cancel`，单帧最大 512 KiB）。每个角色用一个当前用户命名空间的互斥量保证单实例：`Local\asarnexus-v2-{role}-mutex-{sid}`，控制管道为 `asarnexus-v2-{role}-{sid}`。

后台进程内部全是单写者 Actor：每个 Actor 用有界 `Channel` 串行处理事件，耗时 I/O 在 Actor 外执行，完成事件带 `(InstanceId, SessionEpoch, OperationId)` 回投，过期代次直接丢弃。取消分两步：`CancelAccepted` 只表示收到，资源真正释放后才是 `CleanupCompleted`。详见 [平台架构](platform/01-platform-architecture.md)。

## 2. 单人战役

1. 启动器读取 PC 转换缓存（`CampaignBundleIndex`，规则 `asar-conversion-2`，格式 4）并让 Agent 启动 Forge。
2. Agent 校验 Forge 及其模块的 PE 指纹（只支持 `Halo5Forge.exe` `0x5A9E5422` 这一版，见 [engine/00](engine/00-binary-fingerprints-and-abi.md)），把 ForgeProbe 和 Diagnostics 按内容哈希复制到 Forge 的 AppContainer 目录 `LocalState\AsarNexus\preparation\<hash>\`，再由 InjectorHost 注入。
3. ForgeProbe 打开探针管道，安装显示、计时、渲染等补丁，从标题页自动进入 Forge 主菜单，由玩家选择模式。
4. 单人存档是 Xbox WGS 槽 0..4；启动器只在 Forge 未运行时备份或修改（备份在 `save-backups\`）。

## 3. 合作战役

1. **建房**：房主启动 `--role host`。`CoopNetworkOptions` 分开填写本机监听地址/端口与对外公布的 TCP、UDP 端点（直连、FRP、局域网或内置虚拟局域网都走同一流程）。
2. **邀请**：`asarnexus://join/...` 链接只包含 TCP 控制端点和 64 位十六进制的 TLS 证书 SHA-256 指纹。客户端连上后在启动器的预备大厅中验证 TCP 与 UDP 1343 双向连通、核对资源、看到全员状态。
3. **进 Forge**：全员各自启动 Forge，以真实 XUID 进入原生 `CoreLobby` 小队。房主在游戏内原生界面选关、难度和骷髅头；启动器不提供第二套设置。Agent 通过 ForgeProbe 的 `op 39` 系列动作驱动原生大厅：`Action 26` 观察端点、`27` 大厅授权、`34` 游戏会话授权、`35/36` 加入。[engine/03](engine/03-corelobby-fireteam.md) · [engine/04](engine/04-gamesession-lan-handoff.md)
4. **开局**：`MatchRunner` 启动 LocalDS 并注入 DsProbe。Overlay 形态用商店版专服叠加转换出的资源，Standalone 形态用独立复制的 Win32 程序目录；程序来源顺序为内置、外部 Win32、默认商店 UWP。DS 通过命名管道 `asarnexus-ds-*-{pid}-{creation}` 收发启动命令、平台成员表、DTMS 存档和状态。[engine/05](engine/05-localds-engine-wire.md) · [engine/07](engine/07-localds-runtime-sources-and-boot.md)
5. **交接**：客户端先确认原生端点真正生效，再回 `HandoffAck`；房主收齐后广播开局。客户端 UDP 流量经 `ClientUdpRelay` 转发到 DS。
6. **对局**：DS 每秒上报 `DSR1`（lifecycle 13 预备 / 14 游戏中 / 15 结束 / 16 切图 / 17 拆毁）。通关、换关、掉线宽限都按它判断。合作存档在房主 `tms\` 下，同步到各客户端合作槽 5..9。[gameplay/01](gameplay/01-coop-gameplay-contracts.md)

## 4. 资源转换

- **PC 战役转换**（`convert-pc`）：从已安装的游戏资源生成 Forge 可加载的战役包；需要临时启动 Forge 读取受保护资源，读完自动关闭。中间数据存三个 `winsqlite3` 数据库，产物写入用户选择的目录，旧格式缓存会被拒绝并要求重建（见 [platform/04](platform/04-distribution-cache-and-services.md)）。
- **LocalDS 资源**（`build-ds-overlay` / `build-ds-standalone`）：转换 37 个战役 `scnr`，生成 Overlay 或 Standalone 运行库；两者共用 602 项核心资源。

## 5. 文件位置

均在 `%LOCALAPPDATA%\AsarNexus\` 下：

| 路径 | 内容 |
| :--- | :--- |
| `launcher-settings.json` | 启动器设置 |
| `diagnostics\launcher.jsonl`、`conversion-worker.jsonl` | 启动器与转换进程日志 |
| `diagnostics\nexusprobe-agent.jsonl`、`nexusprobe-host.jsonl` | 后台 Agent / Host 日志 |
| `diagnostics\<会话ID>\` | 一次注入会话的原生日志：`game-<pid>.jsonl`（战役状态与转场）、`render-<pid>.jsonl`（渲染）、`injector-<pid>.jsonl`，以及崩溃/退出快照 |
| `ds-runs\<运行ID>\dsprobe.log` | 每次 LocalDS 运行的 DsProbe 日志 |
| `tms\` | 房主保存的合作存档 |
| `save-backups\` | 单人 WGS 存档备份 |
| `VirtualLan\` | EasyTier 运行目录 |

Forge 进程内的文件在其 AppContainer 的本地数据目录下：注入用的探针副本在 `AsarNexus\preparation\`，D3D12 PSO 缓存在 `AsarNexus\pipelines\`。启动器“诊断”页可直接查看最近 1,000 行原始日志。

## 6. 环境变量

| 变量 | 作用 |
| :--- | :--- |
| `ASARNEXUS_ADAPTIVE_STEP=1` | Forge 冷启动时启用自适应分段步长（还需开启扩展帧率） |
| `ASARNEXUS_ENABLE_DRED=1` | 请求 D3D12 DRED；要拿到有效数据，需在设备创建前用 D3DConfig 打开（[engine/11](engine/11-forge-gpu-retirement.md)） |
| `ASARNEXUS_V2_NATIVE_DIRECTORY` | 覆盖原生模块目录（开发用；发行包按自身目录结构查找） |
| `ASARNEXUS_VIRTUAL_LAN_BIN_DIR` | 覆盖 EasyTier 二进制目录 |
| `ASARNEXUS_DS_*`、`ASARNEXUS_DSL_*` | `MatchRunner` 传给 LocalDS/DsProbe 的启动参数，不需要手动设置 |

## 7. 出问题先看哪里

1. 启动器界面的错误码 → [错误码目录](diagnostics/error-code-catalog.md)。
2. 按症状查 [排障手册](diagnostics/troubleshooting-playbooks.md)：例如掉帧看 PB-21 与 [engine/10](engine/10-forge-display-and-timing.md)、[engine/11](engine/11-forge-gpu-retirement.md)；流送/贴图问题看 [engine/08](engine/08-forge-texture-streaming.md)；合作掉线看 PB-3。
3. 按时间对齐四类证据：后台日志与 Agent/Host 快照；`game-*.jsonl` 中的 Forge 状态（`op 12`、`op 41`）；房主的命令流水；`dsprobe.log` 与 `DSR1`。
4. 修改 Hook、ABI、线程或存储前，查 [FT 禁区矩阵](diagnostics/ft-invariants-matrix.md)：每条原生约束对应哪个测试。
