# Optimized Skylines Performance Mod

[Install from Paradox Mods](https://mods.paradoxplaza.com/mods/172585/Windows)

Optimized Skylines is a Cities: Skylines II code mod that reduces work in rendering, animation, pathfinding and simulation. New installations use the Recommended preset. It preserves the game's selected graphics preset while tuning rendering and simulation work at runtime.

## Install and use

Subscribe on Paradox Mods and enable the mod in your active playset. No other mods are required. The [Nexus Mods download](https://www.nexusmods.com/citiesskylines2/mods/213) is a separate installation option and may be on an earlier version. Use only one copy at a time.

Open the **three-arrow button** at the top left of a loaded city or go to the mod's **General** options. Both switches start on. Switching either group off preserves your preset and individual settings.

- **CPU** smooths job searches, reduces repeated simulation work and skips idle interface updates.
- **GPU** tunes shadows, clouds, water and animation. It can change visible detail without changing the graphics preset shown in the game.

## Version 0.2.1

Road vehicles, trains and dispatch services use the game's own route request timing again. The mod also leaves car animation updates to the game at all distances. These changes address two potential sources of uneven motion. They do not change train signalling or track reservations.

Performance depends on the city, camera view, hardware and simulation speed. To compare, use the same save, view and speed, then toggle one group at a time. If vehicles still slow down cyclically or trains get stuck, [open an issue](https://github.com/noobieisgod/OptimizedSkylines/issues) with the game and mod versions, active mods, simulation speed, and whether the same situation occurs after reloading with this mod disabled.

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
