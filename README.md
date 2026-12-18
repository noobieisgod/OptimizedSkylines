# Optimized Skylines Performance Mod

[Install from Paradox Mods](https://mods.paradoxplaza.com/mods/172585/Windows) | [Apache License 2.0](LICENSE)

Optimized Skylines is a Cities: Skylines II code mod that reduces work in rendering, animation, pathfinding and simulation. New installations use the Recommended preset. It preserves the game's selected graphics preset while tuning rendering and simulation work at runtime.

This repository contains the **0.2.0 development source**. The version on Paradox Mods is 0.1.0. In 0.2.0, use the top-left gameplay menu or the mod's General options to switch CPU and GPU optimizations independently. Both groups start enabled.

## Build on Windows

Use a local installation of Cities: Skylines II and the official modding toolchain. The current compatibility checks target game version 1.7.0f1. Install the toolchain through the game's modding options, then open a new PowerShell session with the .NET SDK available.

From the repository root, build into an isolated directory to avoid replacing an installed mod.

```powershell
$staging = Join-Path $PWD 'artifacts'
dotnet build .\OptimizedSkylines.sln -c Release "-p:LocalModsPath=$staging" "-p:DeployDir=$staging\OptimizedSkylines"
```

Keep the generated native Burst library, managed assemblies, mod.json and OptimizedSkylines.mjs together. Avoid loading a local build alongside the subscribed version.

## Source

The entry point is [Mod.cs](OptimizedSkylines/Mod.cs). The [optimization modules](OptimizedSkylines/Modules), [settings](OptimizedSkylines/Settings) and [gameplay menu](OptimizedSkylines/UI) are part of the mod. The public build uses normal gameplay defaults with experimental switches inactive.

This repository does not distribute game files or game assemblies. Harmony is restored from NuGet. Third-party dependencies retain their respective licenses.
