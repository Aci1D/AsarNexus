# AsarNexus-Revived

简体中文 | [English](README.en.md)

在 Windows UWP版 **Halo 5: Forge** 上运行 Halo 5: Guardians 战役的单人与 2–4 人合作平台。启动器负责：

- 资源转换；
- 注入并启动 Forge；
- 合作房间；
- 托管本机专用服务器（LocalDS，`halo5server.exe`）。

此项目使用 Avalonia 12 + .NET 10 NativeAOT 构建，想了解它怎么运行，请阅读 [运行原理与排障速查](docs/knowledges/00-how-it-works.md)。

## 从源码构建

需要 Visual Studio 2022（MSVC x64 工具集）、CMake 3.24+ 和 .NET SDK 10.0.404 或更新的 10.0 版本。在仓库根目录的 PowerShell 中执行。

原生模块与测试：

```powershell
cmake -S native -B artifacts/native -G "Visual Studio 17 2022" -A x64
cmake --build artifacts/native --config Release --parallel
./artifacts/native/tests/Release/AsarNexus.NativeTests.exe
```

托管代码与测试（测试会用到上一步的原生模块；请用 `dotnet run`，不是 `dotnet test`）：

```powershell
dotnet build AsarNexus.slnx -c Release
dotnet run --project tests/AsarNexus.V2.Tests -c Release --no-build
```

NativeAOT 程序：

```powershell
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"   # 链接阶段需要 vswhere.exe
dotnet publish src/AsarNexus.NexusProbe -c Release -r win-x64 -o artifacts/aot/probe
dotnet publish src/AsarNexus.ConversionWorker -c Release -r win-x64 -o artifacts/aot/worker
dotnet publish src/AsarNexus.Launcher -c Release -r win-x64 -o artifacts/aot/launcher
```

完成后运行 `artifacts/aot/launcher/AsarNexus.Launcher.exe`，它会从 `artifacts/` 找到其余组件。异地组网需要另外下载 [EasyTier 2.6.4](https://github.com/EasyTier/EasyTier/releases/tag/v2.6.4)，并用环境变量 `ASARNEXUS_VIRTUAL_LAN_BIN_DIR` 指向其目录。

启动器要求管理员权限，请在管理员 PowerShell 中运行。

## 代码结构

| 路径 | 内容 |
| :--- | :--- |
| `src/AsarNexus.Contracts` | DTO、控制协议、Bond 线格式、邀请与网络配置、PE 指纹 |
| `src/AsarNexus.Probe.Core` | Agent / Host 后台逻辑（单写者 Actor） |
| `src/AsarNexus.NexusProbe` | Probe.Core 的 NativeAOT 宿主 |
| `src/AsarNexus.Converter`、`src/AsarNexus.DsCache` | PC 战役转换、LocalDS 资源构建 |
| `src/AsarNexus.ConversionWorker` | 转换任务宿主 |
| `src/AsarNexus.Launcher` | 启动器界面 |
| `tests/AsarNexus.V2.Tests` | 托管测试 |
| `native/` | ForgeProbe、DsProbe、Diagnostics、ShaderTools、InjectorHost、NativeTests |

## 文档

- [`docs/knowledges/`](docs/knowledges/INDEX.md)：逆向结论、引擎机制、平台实现与排障。

## 致谢

- [danielmccluskey/halo5onpc](https://github.com/danielmccluskey/halo5onpc)：Halo 5 战役 PC 化的先行探索，本项目的重要参考。
- [Avalonia](https://github.com/AvaloniaUI/Avalonia)、[EasyTier](https://github.com/EasyTier/EasyTier)、[miniz](https://github.com/richgel999/miniz)、DirectXShaderCompiler 的 DXIL 哈希实现，以及其他依赖项目。
- 所有参与测试和赞助支持的朋友。

## 许可证

本项目源码以 [GPL-3.0](LICENSE) 发布。以下内容除外，按各自的许可或权利归属处理：

- `vendor/miniz`：[MIT](vendor/miniz/LICENSE)
- `native/shader_tools/dxilhash`：[LLVM / NCSA](native/shader_tools/dxilhash/LICENSE.TXT)
- Halo 相关名称、商标和游戏素材：归各自权利方所有，不在 GPL-3.0 授权范围内

## 声明

本项目免费、非官方、非商业，与 Microsoft、Xbox、343 Industries、Halo Studios 没有隶属、授权或合作关系。Halo 及相关名称、商标和游戏素材归各自权利方所有。
