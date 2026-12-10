# Development prerequisites

The repository targets Windows x64. `global.json` pins the .NET SDK to
10.0.404; install a compatible .NET 10 SDK before building.

## Required components

| Component | Requirement | Used by |
| --- | --- | --- |
| .NET SDK | Exact version from `global.json` (currently 10.0.404) | Solution builds, publish, and the repository test harnesses |
| .NET Runtime | Major version 10, x64 | Framework-dependent .NET tools and applications |
| .NET Desktop Runtime | Major version 10, x64 | WPF/Windows Forms desktop test and launch paths |
| ASP.NET Core Runtime | Major version 10, x64 | `AetherManager.Tests`, which starts the framework-dependent manager server |
| Visual Studio Build Tools | MSBuild plus MSVC x64/x86 C++ tools | Native Windows screensaver discovery launcher (`Aether.scr`) |
| Windows SDK | x64 resource compiler, linker inputs, and Windows headers/libraries; 10.0.26100 was verified | Compiles `Launcher.rc` and links the native launcher |
| Inno Setup 6 | `ISCC.exe` | Builds the Windows installer and runs isolated installer/uninstall fixtures |

The exact Build Tools release can be newer than the tested baseline when it
includes the required x64/x86 C++ workload and Windows SDK. The project does
not require CMake or Ninja. The C# build uses the pinned .NET SDK rather than
the .NET Framework MSBuild toolchain.

## Read-only detection

From the repository root:

```powershell
dotnet --info
dotnet --list-sdks
dotnet --list-runtimes
& "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" `
  -all -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
  -property installationPath
```

Run the repository preflight to check the pinned SDK, all three .NET 10
runtimes, MSBuild, `cl.exe`, `link.exe`, `rc.exe`, `mt.exe`, the Visual Studio
developer command environment, and Inno Setup:

```powershell
.\build\Test-DevelopmentPrerequisites.ps1
```

The preflight is read-only. It reports missing components and exits nonzero; it
never installs or modifies tools. CMake/Ninja are not required by the current
native launcher recipe. `signtool.exe` and a valid code-signing certificate
are release-signing dependencies, not prerequisites for the unsigned internal
Beta build.
