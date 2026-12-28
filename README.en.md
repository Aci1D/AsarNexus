# AsarNexus-Revived

English | [简体中文](README.md)

AsarNexus-Revived is a community-developed platform for playing the **Halo 5: Guardians** campaign in single-player and 2–4-player co-op using the Windows UWP release of **Halo 5: Forge**.

The launcher handles:

- Game asset conversion.
- Native module injection and launching Halo 5: Forge.
- Cooperative campaign lobbies.
- Local dedicated server hosting (LocalDS, `halo5server.exe`).

The project is built with Avalonia 12 and .NET 10 NativeAOT. For an overview of how it works, see the [architecture and troubleshooting guide](docs/knowledges/00-how-it-works.md) (in Chinese).

## Building from source

Requirements:

- Visual Studio 2022 with the MSVC x64 toolchain.
- CMake 3.24 or later.
- .NET SDK 10.0.404 or a later 10.0 release.

Run the following commands in PowerShell from the repository root.

### Native modules and tests

```powershell
cmake -S native -B artifacts/native -G "Visual Studio 17 2022" -A x64
cmake --build artifacts/native --config Release --parallel
./artifacts/native/tests/Release/AsarNexus.NativeTests.exe
```

### Managed code and tests

The managed tests use the native modules built in the previous step. Use `dotnet run`, not `dotnet test`.

```powershell
dotnet build AsarNexus.slnx -c Release
dotnet run --project tests/AsarNexus.V2.Tests -c Release --no-build
```

### Publishing NativeAOT executables

```powershell
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"   # vswhere.exe is required when linking
dotnet publish src/AsarNexus.NexusProbe -c Release -r win-x64 -o artifacts/aot/probe
dotnet publish src/AsarNexus.ConversionWorker -c Release -r win-x64 -o artifacts/aot/worker
dotnet publish src/AsarNexus.Launcher -c Release -r win-x64 -o artifacts/aot/launcher
```

Once the build is complete, run `artifacts/aot/launcher/AsarNexus.Launcher.exe`. The launcher locates the other components under `artifacts/`.

For co-op across different networks, download [EasyTier 2.6.4](https://github.com/EasyTier/EasyTier/releases/tag/v2.6.4) separately and set the `ASARNEXUS_VIRTUAL_LAN_BIN_DIR` environment variable to its directory.

The launcher requires administrator privileges. Run it from an elevated PowerShell session.

## Repository structure

| Path | Purpose |
| :--- | :--- |
| `src/AsarNexus.Contracts` | DTOs, control protocols, Bond wire formats, invitations, network configuration, and PE fingerprints |
| `src/AsarNexus.Probe.Core` | Agent and host backend logic, implemented around single-writer actors |
| `src/AsarNexus.NexusProbe` | NativeAOT host for Probe.Core |
| `src/AsarNexus.Converter`, `src/AsarNexus.DsCache` | PC campaign asset conversion and LocalDS asset generation |
| `src/AsarNexus.ConversionWorker` | Host for conversion tasks |
| `src/AsarNexus.Launcher` | Launcher user interface |
| `tests/AsarNexus.V2.Tests` | Managed tests |
| `native/` | ForgeProbe, DsProbe, Diagnostics, ShaderTools, InjectorHost, and NativeTests |

## Documentation

- [`docs/knowledges/`](docs/knowledges/INDEX.md): reverse-engineering findings, engine behavior, platform implementation, and troubleshooting. The knowledge base is primarily written in Chinese.

## Acknowledgments

- [danielmccluskey/halo5onpc](https://github.com/danielmccluskey/halo5onpc): pioneering work on bringing the Halo 5 campaign to PC and an important reference for this project.
- [Avalonia](https://github.com/AvaloniaUI/Avalonia), [EasyTier](https://github.com/EasyTier/EasyTier), [miniz](https://github.com/richgel999/miniz), the DXIL hash implementation from DirectXShaderCompiler, and the other projects this work depends on.
- Everyone who helped test the project or supported its development through donations.

## License

The source code of this project is released under the [GNU General Public License v3.0 (GPL-3.0)](LICENSE). The following exceptions remain subject to their respective licenses or ownership:

- `vendor/miniz`: [MIT](vendor/miniz/LICENSE).
- `native/shader_tools/dxilhash`: [LLVM / NCSA](native/shader_tools/dxilhash/LICENSE.TXT).
- Halo-related names, trademarks, and game assets belong to their respective rights holders and are not covered by the GPL-3.0 license.

## Disclaimer

AsarNexus-Revived is a free, unofficial, non-commercial project. It is not affiliated with, authorized by, or associated with Microsoft, Xbox, 343 Industries, or Halo Studios. Halo and all related names, trademarks, and game assets belong to their respective rights holders.
