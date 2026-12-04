# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.1.0] - 2026-12-04

### Added
- Singleplayer Neow initial blessing reroll via configurable hotkey (default: `R`).
- Deterministic per-generation seed derivation (`RerollDeterminism`) using SHA-256 without advancing the main run RNG or original event RNG.
- UI-independent reroll state machine (`RerollSession`) using native `GenerateInitialOptionsWrapper()` and `SetEventState()` while keeping `_generatedOptions` and `CurrentOptions` synchronized.
- Managed input router (`NeowInputRouter`) patched onto `NEventLayout._Input` with screen/business gates and selection mutual exclusion (`EventOptionClickPatch`).
- Frame-based geometric layout measurement and bottom-clipping compensation (`NeowMeasuredReflow`) with configurable `layout` settings in `settings.json`.
- External JSON configuration (`settings.json`, `settings.example.json`) with JSON Schema (`settings.schema.json`).
