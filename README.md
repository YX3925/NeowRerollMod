# Slay the Spire 2 — Neow Reroll Mod

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Target Framework](https://img.shields.io/badge/.NET-9.0-512BD4.svg)](NeowRerollMod.csproj)

English | [简体中文](README.zh-CN.md)

A singleplayer quality-of-life mod for **Slay the Spire 2** that lets you reroll Neow's initial blessing choices directly on the opening event screen with a single hotkey (default: `R`).

---

## Features

- **Instant Hotkey Reroll**: Press `R` during the initial Neow event (works during dialogue or once options are visible) to generate a fresh set of standard Neow options without restarting the run.
- **Deterministic & Non-Intrusive RNG**:
  - Derives a separate per-generation seed via SHA-256 from the run seed, player slot, event visit key, and reroll generation.
  - Temporarily swaps only the event-local `Rng` during candidate preparation and restores it immediately, leaving the main run RNG untouched.
- **Native Game Flow Preserved**:
  - Generates options through the game's native `GenerateInitialOptionsWrapper()` and updates both the live options list and the run-history cache with the same option instances.
  - Never manually grants relics, modifies HP/gold, or alters native completion/history handling.
- **Measured Layout Reflow**:
  - Native rerender transitions can leave the third option clipped at the bottom of the viewport. `NeowMeasuredReflow` samples actual rendered button bounds on `RenderingServer.FramePreDraw` and shifts the content container back into the visible area with a configurable bottom margin.
- **Selection Mutual Exclusion**:
  - Prevents stale button clicks, overlapping reroll requests during layout settling, or rerolling after an option has already been submitted.
- **Configurable**: Customize hotkey, modifier keys, reroll limit, and layout margin in `settings.json`.

---

## Installation (Prebuilt Release)

1. Download `NeowRerollMod-v0.1.0.zip` from the [Releases](https://github.com/YX3925/NeowRerollMod/releases) page.
2. Extract the `NeowRerollMod/` folder into your Slay the Spire 2 `mods/` directory so the layout looks like:
   ```text
   <Slay the Spire 2>/
   └── mods/
       └── NeowRerollMod/
           ├── NeowRerollMod.dll
           ├── mod_manifest.json
           └── settings.json
   ```
3. Launch the game with mods enabled, start a singleplayer run, and press `R` at Neow.

---

## Building from Source

### Prerequisites

- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- A local copy of **Slay the Spire 2**

### Steps

1. Copy the following assemblies from your local Slay the Spire 2 installation into the `lib/` directory of this repository:
   - `sts2.dll`
   - `GodotSharp.dll`
   - `0Harmony.dll`

   > **Compliance Notice**: These assemblies are proprietary/third-party game binaries and are intentionally excluded from this repository via `.gitignore`.

2. Build the project in `Release` configuration:
   ```bash
   dotnet build -c Release
   ```

3. Copy the output files from `bin/Release/` (`NeowRerollMod.dll`, `mod_manifest.json`, `settings.json`) into `<Slay the Spire 2>/mods/NeowRerollMod/`.

---

## Configuration (`settings.json`)

The mod reads `settings.json` (or falls back to `settings.example.json` / built-in defaults) from the mod directory. Full schema: [`settings.schema.json`](settings.schema.json).

```json
{
  "schemaVersion": 1,
  "seed": {
    "domain": "NeowRerollDraft/standard-options",
    "algorithmVersion": 1
  },
  "rules": {
    "maxRerolls": null,
    "allowModifierRuns": false,
    "allowDebugOverride": false
  },
  "ui": {
    "hotkey": "R",
    "ctrl": false,
    "alt": false,
    "shift": false,
    "meta": false,
    "showButton": false,
    "buttonText": "刷新涅奥选项",
    "buttonAnchor": "TopRight",
    "buttonOffsetX": -240,
    "buttonOffsetY": 24,
    "buttonMinWidth": 210,
    "buttonMinHeight": 44
  },
  "layout": {
    "bottomGap": 12,
    "tolerance": 0.5,
    "stableSamples": 2,
    "maxSamples": 12
  }
}
```

| Field | Description |
| --- | --- |
| `rules.maxRerolls` | Maximum rerolls allowed per Neow encounter (`null` = unlimited). |
| `ui.hotkey` | Godot `Key` enum name (e.g. `"R"`, `"F5"`). |
| `ui.ctrl` / `alt` / `shift` / `meta` | Required modifier keys for the hotkey. |
| `ui.showButton` | Optional on-screen button (`false` by default in v0.1.0; hotkey-first MVP). |
| `layout.bottomGap` | Minimum vertical margin (in logical UI pixels) between the bottom of the last option and the visible area edge. |
| `layout.tolerance` | Convergence tolerance in pixels for layout stability checks. |
| `layout.stableSamples` / `maxSamples` | Required consecutive stable pre-draw frames and maximum sampling bound before failing gracefully. |

---

## Project Structure

```text
NeowRerollMod/
├── ModEntry.cs              # [ModInitializer] entry point, config loading, Harmony setup
├── NeowRerollPatches.cs     # Harmony patches for event lifecycle, input, refresh, and choice gate
├── NeowInputRouter.cs       # Managed input router and per-layout UI state controller
├── NeowMeasuredReflow.cs    # FramePreDraw geometric measurement and bottom-clipping fix
├── LocalRerollBridge.cs     # Singleplayer IRerollBridge implementation
├── RerollSession.cs         # UI-independent reroll state machine (Reserve → Prepare → Commit)
├── RerollDeterminism.cs     # Versioned SHA-256 seed derivation and candidate option digest
├── NeowNative.cs            # Startup-validated reflection bindings to native methods/fields
├── RerollContracts.cs       # IRerollBridge interface, UI settings record, runtime holder
├── mod_manifest.json        # Slay the Spire 2 mod manifest
├── settings.json            # Default runtime configuration
├── settings.example.json    # Example configuration template
├── settings.schema.json     # JSON Schema for configuration validation
├── NeowRerollMod.csproj     # .NET 9 project file
├── ARCHITECTURE.md          # Technical architecture and design invariants
├── CHANGELOG.md             # Release notes
└── lib/.gitkeep             # Placeholder for local game assemblies
```

For architectural rationale, state-machine transitions, and multiplayer design boundaries, see [`ARCHITECTURE.md`](ARCHITECTURE.md).

---

## Known Limitations (v0.1.0)

- **Singleplayer only**: Requests are explicitly blocked in multiplayer sessions (`Players.Count != 1` or non-singleplayer `NetGameType`).
- **Standard Neow encounters only**: Disabled when run modifiers are active, `DebugOption` is set, the ancient event is disallowed by hooks, or the event starts pre-finished.
- **No save/reload persistence for reroll generation**: Saving and reloading on the Neow screen does not yet persist the reroll counter across restarts.

---

## Disclaimer & License

- **Unofficial Mod**: This project is an independent, community-made mod and is not affiliated with, endorsed by, or associated with Mega Crit Games or *Slay the Spire 2*.
- **No Game Assets Included**: This repository contains only original C# source code, configuration schemas, and documentation. It does not redistribute any game binaries, decompiled game code, or copyrighted game assets.
- **License**: Released under the [MIT License](LICENSE).
