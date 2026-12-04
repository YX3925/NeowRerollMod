# Slay the Spire 2 — Neow Reroll Mod

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Target Framework](https://img.shields.io/badge/.NET-9.0-512BD4.svg)](NeowRerollMod.csproj)

English | [简体中文](README.zh-CN.md)

A quality-of-life mod for **Slay the Spire 2** that lets you reroll Neow's initial blessing choices directly on the opening event screen with a configurable hotkey (default: `R`).

> **Development Branch Status (`feat/multiplayer-v0.2` / Unreleased)**:
> - **v0.1.0** (on `main`) is the current released Singleplayer version.
> - **v0.2.0 (Cooperative Multiplayer, Scheme B)** on `feat/multiplayer-v0.2` is **implemented and offline-verified** against `sts2.dll` (MVID `c0f649b8-8d57-4a9c-8b07-21aece97dca0`) via `.NET 9 Release` build, native `PacketWriter`/`PacketReader` wire & truncation tests, Harmony patch-group tests, and simulated-transport state-machine tests.
> - **Live two-instance multiplayer verification** (ENet and Steam transports, T03 / T05–T10, native post-room & first-combat checksums, and visual layout screenshots) is **pending** before an official v0.2.0 release package is published.

---

## Features

- **Hotkey Reroll (SP & Co-op MP)**: Press `R` during the opening Neow event (works during dialogue or once options are visible) to generate a fresh set of standard Neow options without restarting the run.
- **Per-Owner Independent Multiplayer Arbitration (Scheme B — Implemented, Pending Live Acceptance)**:
  - Each player's Neow options, reroll generation, and selection lock operate independently — Player A rerolling does not block Player B from rerolling or picking a blessing.
  - All peers execute a Host-arbitrated two-phase protocol (`Request` → `Prepare` → `DigestAck` → `Commit` → `AppliedAck` → `Resume`) over a single custom `INetMessage` (`NeowRerollProtocolMessageV1`), verifying identical 32-byte candidate digests before committing to every simulated copy.
  - Fail-closed protocol handling: on digest divergence, invalid phase, synchronous publication failure, timeout, or peer disconnect during an active controlled Neow visit, the mod freezes controlled interaction and schedules a disconnect instead of continuing in a diverged state.
- **Lobby & Run-Setup Compatibility Gate**:
  - Appends a SHA-256 compatibility marker (`NeowRerollProtocol-<64HEX>`, or `NeowRerollProtocol-unavailable` if MP patches/config/table are unavailable) to `PeerVersionInfo.LocalDefault().gameplayAffectingMods` binding game build MVID, Mod DLL SHA-256, frozen gameplay config hash, and the complete `MessageTypes` wire table.
  - Rejects mismatched clients at lobby admission (`NetError.ModMismatch`) and aborts incompatible standard multiplayer run startup (`NGame.StartNewMultiplayerRun` / `RunManager.SetUpNewMultiplayer`) before any custom gameplay packet is sent. UI/layout preferences (`hotkey`, `showButton`, `layout`) may differ freely per player.
  - **Matching gameplay mod stack prerequisite**: v0.2.0 requires all peers to run a matching gameplay mod stack (`affects_gameplay: true`). If peers load heterogeneous third-party gameplay mods that add `INetMessage` types sorting ahead of native handshake messages (`ClientLobbyJoinRequestMessage`, `ClientLobbyJoinResponseMessage`, `InitialGameInfoMessage`), native handshake decoding may fail before the Mod's `PeerVersionInfo` check runs.
- **Deterministic & Non-Intrusive RNG**:
  - Derives a separate per-generation seed via SHA-256 from the run seed, frozen native player slot, structured event visit key, and reroll generation.
  - Temporarily swaps only the event-local `Rng` during candidate preparation and restores both `_generatedOptions` and `Rng` independently in `finally`, leaving the main run RNG untouched.
- **Native Game Flow Preserved**:
  - Generates options through the game's native `GenerateInitialOptionsWrapper()` and updates both `_generatedOptions` and `CurrentOptions` with the exact same `EventOption` instances.
  - Never manually grants relics, alters native checksums, or modifies save serialization.
- **Measured Layout Reflow**:
  - Preserves v0.1.0 `NeowMeasuredReflow`, which samples rendered button bounds on `RenderingServer.FramePreDraw` and adjusts the content container to prevent bottom clipping of the third option (verified via `measured-reflow complete` logs and live layout screenshots). In multiplayer, only the local owner's refresh triggers reflow.
- **Selection Mutual Exclusion**:
  - Synchronous pre-clear UI click tickets (`OptionButtonClicked`) plus `EventSynchronizer.ChooseLocalOption`, `HandleEventOptionChosenMessage`, and Host pre-relay ingress checks block stale button clicks, overlapping rerolls, and out-of-phase native choices.

---

## Installation

- **Released Singleplayer Build (v0.1.0)**: Download `NeowRerollMod-v0.1.0.zip` from the [Releases](https://github.com/YX3925/NeowRerollMod/releases) page and extract `NeowRerollMod/` into `<Slay the Spire 2>/mods/`.
- **Development Multiplayer Build (`feat/multiplayer-v0.2` / Unreleased)**: No prebuilt v0.2.0 ZIP is published yet. Build from source below to test multiplayer locally. Every player in a standard cooperative lobby must use the **same build, matching gameplay mod stack, and identical gameplay settings** (`seed`, `rules`, `network`).

---

## Building from Source

### Prerequisites

- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- A local copy of **Slay the Spire 2** (verified build: `sts2.dll` MVID `c0f649b8-8d57-4a9c-8b07-21aece97dca0`)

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

The mod reads `settings.json` (or falls back to `settings.example.json` / built-in defaults) from the mod directory. Existing v0.1.0 `settings.json` files (without `network`) remain backward compatible. Full schema: [`settings.schema.json`](settings.schema.json).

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
  },
  "network": {
    "handshakeTimeoutMs": 20000,
    "transactionTimeoutMs": 10000
  }
}
```

| Field | Scope | Description |
| --- | --- | --- |
| `seed.domain` / `algorithmVersion` | Gameplay (must match in MP) | Seed derivation domain (exact Ordinal match) and version (`1`). |
| `rules.maxRerolls` | Gameplay (must match in MP) | Maximum rerolls per Neow encounter (`null` = unlimited; `0` = disables MP reroll and passes through natively). |
| `rules.allowModifierRuns` / `allowDebugOverride` | Gameplay (fixed `false`) | Must remain `false` in v0.2.0. |
| `network.handshakeTimeoutMs` | Gameplay (must match in MP) | Monotonic clock timeout in milliseconds for opening Neow baseline handshake (default `20000`). |
| `network.transactionTimeoutMs` | Gameplay (must match in MP) | Monotonic clock timeout in milliseconds per reroll transaction (default `10000`). |
| `ui.hotkey` / `ctrl` / `alt` / `shift` / `meta` | Local UI | Godot `Key` enum name and required modifiers (default `R`). |
| `ui.showButton` | Local UI | Optional on-screen button (`false` by default; hotkey-first). |
| `layout.*` | Local UI | Geometric reflow bottom margin, tolerance, and frame sampling limits. |

---

## Project Structure

```text
NeowRerollMod/
├── ModEntry.cs                                # [ModInitializer] entry point, frozen config, SP + CapabilityGate + MP Harmony setup
├── NeowRerollBridge.cs                        # Composite SP/MP router implementing IRerollBridge
├── LocalRerollBridge.cs                       # Singleplayer IRerollBridge implementation
├── RerollContracts.cs                         # IRerollBridge, RerollBlockReason, LocalChoiceTicket, runtime holder
├── RerollSession.cs                           # UI-independent per-owner state machine (Reserve → Prepare → Commit)
├── RerollDeterminism.cs                       # Versioned SHA-256 seed derivation, config/visit/option digests
├── NeowNative.cs                              # Startup-validated reflection bindings (SP + CapabilityGate + MP)
├── NeowRerollPatches.cs                       # Core observer, input, refresh, exit, and click-ticket Harmony patches
├── NeowInputRouter.cs                         # Managed input router with async MP Resume + reflow dual gate
├── NeowMeasuredReflow.cs                      # FramePreDraw geometric measurement and bottom-clipping fix (unchanged from v0.1.0)
├── Multiplayer/
│   ├── NeowRerollProtocolMessageV1.cs         # Single INetMessage/IRunLocationTargetedMessage + bit-bounded ingress validation
│   ├── NeowMultiplayerCompatibility.cs        # Wire-map fingerprint, protocol marker, lobby & setup roster checks
│   ├── NeowRerollTransaction.cs               # Pure simulation-thread visit & per-owner transaction coordinator
│   ├── MultiplayerRerollBridge.cs             # Scope lifecycle, early-packet staging, tombstones, choice arbitration
│   └── NeowMultiplayerPatches.cs              # Independent CapabilityGate + Multiplayer Harmony patch groups
├── mod_manifest.json                          # Slay the Spire 2 mod manifest (0.2.0 dev, affects_gameplay: true)
├── settings.json                              # Default runtime configuration
├── settings.example.json                      # Example configuration template
├── settings.schema.json                       # JSON Schema (v1, backward-compatible optional network section)
├── NeowRerollMod.csproj                       # .NET 9 project file
├── ARCHITECTURE.md                            # Technical architecture, protocol spec, and design invariants
├── CHANGELOG.md                               # Release & development changelog
└── lib/.gitkeep                               # Placeholder for local game assemblies
```

For architectural rationale, wire protocol, verified message table IDs, and state-machine invariants, see [`ARCHITECTURE.md`](ARCHITECTURE.md).

---

## Known Limitations (v0.2.0 Development Scope)

- **Fresh standard opening Neow only**: Multiplayer reroll applies only to new, standard, modifier-free, `DebugOption`-free cooperative runs. Runs with Modifiers, Daily/Custom modes, or pre-finished events pass through natively without arming multiplayer reroll.
- **No save/load recovery, reconnect, or host migration**: Loading a saved multiplayer run, rejoining mid-run, or migrating host is outside v0.2.0 scope. After a disconnect or fault, start a new run to use multiplayer reroll again.
- **Matching build, gameplay mod stack & frozen gameplay settings required**: All players in a standard lobby must use the same v0.2.0 build, matching `affects_gameplay: true` mod stack, and identical gameplay settings (`seed`, `rules`, `network`).
- **Pending live transport acceptance**: ENet and Steam live two-instance sessions are not yet signed off; offline verification covers Release build, wire/truncation checks, Harmony patch groups, and simulated transport trajectories.

---

## Disclaimer & License

- **Unofficial Mod**: This project is an independent, community-made mod and is not affiliated with, endorsed by, or associated with Mega Crit Games or *Slay the Spire 2*.
- **No Game Assets Included**: This repository contains only original C# source code, configuration schemas, and documentation. It does not redistribute any game binaries, decompiled game code, or copyrighted game assets.
- **License**: Released under the [MIT License](LICENSE).
