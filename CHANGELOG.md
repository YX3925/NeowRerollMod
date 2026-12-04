# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased] - 0.2.0-dev (`feat/multiplayer-v0.2`)

> Status: Implemented and offline-verified (`.NET 9 Release` build against `sts2.dll` MVID `c0f649b8-8d57-4a9c-8b07-21aece97dca0`, native `PacketWriter`/`PacketReader` wire & truncation regressions, Harmony patch-group checks, and simulated-transport state-machine tests). Live two-instance ENet/Steam acceptance (T03, T05–T10, native checksums, and visual layout screenshots) is pending prior to an official 0.2.0 release.

### Added
- **Cooperative Multiplayer Neow Reroll (Scheme B — Host Per-Owner Arbitration)**:
  - Single concrete network message `NeowRerollProtocolMessageV1` (`INetMessage`, `IRunLocationTargetedMessage`, `ShouldBroadcast = false`, `Mode = Reliable`, `ShouldBuffer = true`) with strict magic, protocol major, enum, short-frame (< 9B), and bit-bounded variable-width `RunLocation` exact byte-length ingress validation, plus exception-contained Host/Client ingress guards.
  - Per-owner independent transaction coordinator (`NeowVisitCoordinator`) supporting `VisitOpen` / `VisitAck` / `VisitReady` baseline handshake (with bounded early `Prepare` buffering during `VerifiedAwaitReady`), `Request` → `Prepare` → `DigestAck` → `Commit` → `AppliedAck` → `Resume` two-phase synchronization, multi-generation stale ACK classification, and `Fault` fail-closed termination.
  - Lobby & run-setup compatibility guard (`NeowMultiplayerCompatibility`) appending a SHA-256 protocol marker (`NeowRerollProtocol-<64HEX>` or `NeowRerollProtocol-unavailable`) to `PeerVersionInfo.LocalDefault().gameplayAffectingMods`, binding game DLL MVID, Mod DLL SHA-256, frozen gameplay config hash, and full `MessageTypes` wire-map hash (recording and verifying all 5 critical message IDs: `ClientLobbyJoinRequestMessage`, `ClientLobbyJoinResponseMessage`, `InitialGameInfoMessage`, `NeowRerollProtocolMessageV1`, and `OptionIndexChosenMessage`).
  - Independent minimal capability gate Harmony group (`NeowRerollMod.CapabilityGate`) and multiplayer runtime Harmony group (`NeowRerollMod.Multiplayer`) with upper-level run-start abort (`NGame.StartNewMultiplayerRun` and `RunManager.SetUpNewMultiplayer`) so compatibility or scope-registration failures abort cleanly without leaving a half-initialized run, while MP patch failures keep singleplayer functional and still advertise `NeowRerollProtocol-unavailable`.
  - Host pre-relay read-only pre-check for `OptionIndexChosenMessage`, persistent controlled-visit fault gating, ticket option-reference verification, explicit `_modelBindings` cleanup, and pure value-type location tombstones.
  - Composite bridge (`NeowRerollBridge`) strictly routing confirmed singleplayer runs to `LocalRerollBridge` and fresh standard multiplayer runs to `MultiplayerRerollBridge`.
  - Optional `network` timeout settings (`handshakeTimeoutMs`, `transactionTimeoutMs`) in `settings.json`, `settings.example.json`, and `settings.schema.json` (backward compatible with v0.1.0 `schemaVersion: 1` configs).
- Explicit `"affects_gameplay": true` field in `mod_manifest.json`.

### Changed
- `NeowRerollRuntime` preserves the public v0.1.0 two-argument `Configure(IRerollBridge, RerollUiSettings)` entry and keeps the three-argument multiplayer overload `internal`.
- `LocalRerollBridge` distinguishes safe pre-publish UI/entry/`Prepare` failures (disabling reroll while preserving verified native option clicks) from post-`SetEventState` uncertain native states (blocking native selection).
- `RerollSession` adds strict multiplayer 3-option validation, independent dual-member restoration in `Prepare` `finally`, `IsNativeStateUncertain` tracking, and on-demand `VerifyLivePageIntegrity` checking live `TextKey`/`Relic.Id.Entry` digest and `_generatedOptions` reference identity.
- `RerollDeterminism` adds multiplayer structured `eventVisitKey` formatting, frozen gameplay config hashing, and visit baseline aggregate digest calculation while keeping v0.1.0 singleplayer `DeriveSeed` and `OptionDigest` bit-identical.
- `NeowInputRouter` removes concrete `LocalRerollBridge` coupling, awaits both `NeowMeasuredReflow` settling and protocol `Resume`, and logs distinct diagnostics for reflow completion within bounds vs failed/clipped vs exited pending without callback (while keeping `NeowMeasuredReflow.cs` unchanged from v0.1.0).
- `EventOptionClickPatch` uses the composite `IRerollBridge` with synchronous single-call click tickets and finalizer cleanup.

## [0.1.0] - 2026-12-04

### Added
- Singleplayer Neow initial blessing reroll via configurable hotkey (default: `R`).
- Deterministic per-generation seed derivation (`RerollDeterminism`) using SHA-256 without advancing the main run RNG or original event RNG.
- UI-independent reroll state machine (`RerollSession`) using native `GenerateInitialOptionsWrapper()` and `SetEventState()` while keeping `_generatedOptions` and `CurrentOptions` synchronized.
- Managed input router (`NeowInputRouter`) patched onto `NEventLayout._Input` with screen/business gates and selection mutual exclusion (`EventOptionClickPatch`).
- Frame-based geometric layout measurement and bottom-clipping compensation (`NeowMeasuredReflow`) with configurable `layout` settings in `settings.json`.
- External JSON configuration (`settings.json`, `settings.example.json`) with JSON Schema (`settings.schema.json`).
