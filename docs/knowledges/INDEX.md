# 技术知识库

先读 [**运行原理与排障速查**](00-how-it-works.md)。其余页面按主题记录逆向结论与实现契约。

所有 RVA 只对 [engine/00](engine/00-binary-fingerprints-and-abi.md) 中 7 个已验证 PE 指纹成立。证据标签：

- `[IDB_VERIFIED]`：IDA 静态逆向；
- `[CODE_VERIFIED]`：本仓源码；
- `[LIVE_VERIFIED]` / `[LOG_VERIFIED]`：真实运行或日志，仅限该次运行；
- `[UNVERIFIED]`：推测，改动前需要先取证。

文中的短提交号（如 `c695d0e`）和日期来自开源前的私有开发历史，仅作时间参考。

## 引擎（Forge / LocalDS 原生行为）

| 文档 | 内容 |
| :--- | :--- |
| [engine/00](engine/00-binary-fingerprints-and-abi.md) | 7 个 PE 指纹、MSVC/pplx ABI、线程归属与全局并发禁区 |
| [engine/01](engine/01-identity-profile-startup.md) | 槽 0 身份、ConnectedStorage、玩家档案、冷启动门禁 |
| [engine/02](engine/02-servicelink-dispatcher.md) | ServiceLink 收发与 URI 路由 |
| [engine/03](engine/03-corelobby-fireteam.md) | `CoreLobby` 布局、切队、`closeHolder`、`LeaveLobby`、Action 26 历史 |
| [engine/04](engine/04-gamesession-lan-handoff.md) | `/gameSession/`、连接持有者、LAN 路由 |
| [engine/05](engine/05-localds-engine-wire.md) | LocalDS 生命周期、启动链、协议翻译、成员表 `0x6A84A20`、管道顺序 |
| [engine/06](engine/06-selection-ui-dual-storage.md) | 选人界面、WGS 0..4 与 TMS 5..9、续玩变体比较 |
| [engine/07](engine/07-localds-runtime-sources-and-boot.md) | LocalDS 程序来源、PE 依赖、早启、VFS 分层 |
| [engine/08](engine/08-forge-texture-streaming.md) | 纹理流送五条路径、定义/实例钉住、预算、2K 驻留与已排除的假设 |
| [engine/09](engine/09-forge-decal-timing.md) | 命中贴花的渐变与时钟 |
| [engine/10](engine/10-forge-display-and-timing.md) | 计时与步进、过场、FOV、FXAA、分辨率、UWP 恢复 |
| [engine/11](engine/11-forge-gpu-retirement.md) | D3D12 队列、围栏、资源退休、PSO 库、DRED 采集 |
| [engine/12](engine/12-forge-module-inflate-and-sound-tags.md) | 模块 zlib 解压、`snd!` 标签校验 |

## 玩法

| 文档 | 内容 |
| :--- | :--- |
| [gameplay/01](gameplay/01-coop-gameplay-contracts.md) | 合作选人、难度与骷髅头、TMS 存档、PGCR、通关判定与换关 |
| [gameplay/02](gameplay/02-four-player-architecture.md) | 2–4 人合作的网络、交接、选人、存档与掉线 |

## 平台（本仓实现）

| 文档 | 内容 |
| :--- | :--- |
| [platform/01](platform/01-platform-architecture.md) | 工程依赖、进程与状态归属、控制协议、转换器与 LocalDS 运行库契约 |
| [platform/02](platform/02-abi-and-acceptance.md) | 跨进程结构体索引（59 个 / 282 条 `static_assert`）、ShaderTools ABI、验证方式 |
| [platform/03](platform/03-coop-overhaul-adr.md) | 合作大厅与网络层的设计决策 |
| [platform/04](platform/04-distribution-cache-and-services.md) | 发行包与版本、缓存身份、来源署名、虚拟局域网、TLS |

## 排障

| 文档 | 内容 |
| :--- | :--- |
| [diagnostics/troubleshooting-playbooks.md](diagnostics/troubleshooting-playbooks.md) | 按症状排障（PB-1..21） |
| [diagnostics/error-code-catalog.md](diagnostics/error-code-catalog.md) | 错误码与进程异常码 |
| [diagnostics/ft-invariants-matrix.md](diagnostics/ft-invariants-matrix.md) | 原生禁区 `FT-*` 与对应回归测试 |

## 原始取证（[evidence/](evidence/)）

[合作战役参考行为模型](evidence/campaign-reference-behavior-model.md) · [完赛与 MissionAdvance](evidence/campaign-mission-advance.md) · [完赛状态机差异](evidence/campaign-completion-differential.md) · [JIP 复入调查](evidence/jip-recovery-research.md) · [过场材质模糊现场](evidence/cutscene-material-blur-live-snapshot.md) · [2K/60 FPS DRED 现场](evidence/streaming-crash-dred-live.md)
