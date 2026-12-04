# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.2.0] - 2026-12-04

### Added
- **Cooperative Multiplayer Neow Reroll (Scheme B — Host Per-Owner Arbitration)**:
  - Single concrete network message `NeowRerollProtocolMessageV1` (`INetMessage`, `IRunLocationTargetedMessage`, `ShouldBroadcast = false`, `Mode = Reliable`, `ShouldBuffer = true`) with strict magic, protocol major, enum, and variable-width `RunLocation` exact byte-length ingress validation.
  - Per-owner independent transaction coordinator (`NeowVisitCoordinator`) supporting `VisitOpen` / `VisitAck` / `VisitReady` baseline handshake and `Request` → `Prepare` → `DigestAck` → `Commit` → `AppliedAck` → `Resume` two-phase synchronization across all simulated player copies, plus `Fault` fail-closed termination.
  - Lobby & run-setup compatibility guard (`NeowMultiplayerCompatibility`) appending a SHA-256 protocol marker (`NeowRerollProtocol-<64HEX>`) to `PeerVersionInfo.LocalDefault().gameplayAffectingMods`, binding game DLL MVID, Mod DLL SHA-256, frozen gameplay config hash, and full `MessageTypes` wire-map hash.
  - Independent multiplayer Harmony patch group (`NeowMultiplayerPatches`, `NeowRerollMod.Multiplayer`) covering lobby admission/start preflight, fresh standard run intent (`RunManager.SetUpNewMultiplayer`), `EventSynchronizer` lifecycle and choice arbitration (`ChooseLocalOption` / `HandleEventOptionChosenMessage`), `RunLocationTargetedMessageBuffer.OnLocationChanged`, `RunManager.CleanUp`, and Host/Client packet ingress & `Update()` drivers.
  - Composite bridge (`NeowRerollBridge`) strictly routing confirmed singleplayer runs to `LocalRerollBridge` and fresh standard multiplayer runs to `MultiplayerRerollBridge`.
  - Optional `network` timeout settings (`handshakeTimeoutMs`, `transactionTimeoutMs`) in `settings.json`, `settings.example.json`, and `settings.schema.json` (backward compatible with v0.1.0 `schemaVersion: 1` configs).
- Explicit `"affects_gameplay": true` field in `mod_manifest.json`.

### Changed
- `RerollSession` now supports strict multiplayer 3-option validation (rejecting locked, proceed, chosen, or non-relic options), independent dual-member restoration in `Prepare` `finally`, and a main-thread `ForceFault()` entry while keeping singleplayer behavior unchanged.
- `RerollDeterminism` adds multiplayer structured `eventVisitKey` formatting, frozen gameplay config hashing, and visit baseline aggregate digest calculation while keeping v0.1.0 singleplayer `DeriveSeed` and `OptionDigest` bit-identical.
- `NeowInputRouter` removes concrete `LocalRerollBridge` coupling and supports event-driven asynchronous multiplayer refresh awaiting both `NeowMeasuredReflow` settling and protocol `Resume` (in either order).
- `EventOptionClickPatch` uses the composite `IRerollBridge` with synchronous single-call click tickets and finalizer cleanup.

## [0.1.0] - 2026-12-04

### Added
- Singleplayer Neow initial blessing reroll via configurable hotkey (default: `R`).
- Deterministic per-generation seed derivation (`RerollDeterminism`) using SHA-256 without advancing the main run RNG or original event RNG.
- UI-independent reroll state machine (`RerollSession`) using native `GenerateInitialOptionsWrapper()` and `SetEventState()` while keeping `_generatedOptions` and `CurrentOptions` synchronized.
- Managed input router (`NeowInputRouter`) patched onto `NEventLayout._Input` with screen/business gates and selection mutual exclusion (`EventOptionClickPatch`).
- Frame-based geometric layout measurement and bottom-clipping compensation (`NeowMeasuredReflow`) with configurable `layout` settings in `settings.json`.
- External JSON configuration (`settings.json`, `settings.example.json`) with JSON Schema (`settings.schema.json`).
