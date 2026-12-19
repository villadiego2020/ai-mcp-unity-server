# Changelog

Notable changes are documented here using [Keep a Changelog](https://keepachangelog.com/en/1.1.0/)
and [Semantic Versioning](https://semver.org/).

## [2.4.0] - 2026-12-19

### Added

- Install a project-local Editor copy with Git exclusions and without adding a Unity package dependency or modifying MCP client configuration.
- Update or uninstall Local Editor Mode through a checked installer that preserves the previous copy for recovery.

### Changed

- Local Editor Mode uses the project's existing dependencies and omits the Unity Pipeline adapter. Managed Player workers enable the runtime companion in their isolated build snapshots.

## [2.3.0] - 2026-12-19

### Changed

- Share one Node registration across Unity workspaces. Bind each session to its intended project and reject mismatched Editors, clones and reused ports.
- Recover the same Editor on demand after startup, script reload and port changes with bounded waits. Preserve the saved write choice and avoid replaying uncertain mutations.
- Report Editor lifecycle, connection history and diagnostics in Connections. Upgrade the Editor package and Node bridge together for guarded TCP dispatch.

## [2.2.3] - 2026-11-03

### Changed

- Reclaim disposable managed build snapshots after workers stop and prune unpinned obsolete Player artifacts while preserving private editable workspaces.
- Guard new storage allocations with shared storage accounting and disk headroom; monitor active builds and retry transient cleanup failures with bounded backoff.
- Report reclaimed artifacts explicitly instead of starting a Player from a deleted build.
- Exclude accidental Unity project settings from vendored package roots while preserving real project settings and nested package content.

## [2.2.2] - 2026-11-02

### Changed

- Reclaim reproducible Unity import caches in the background after new managed builds finish, preserving private source and Player artifacts.
- Keep pre-existing build caches unchanged; refuse cleanup for locked projects or paths outside the private build layout.
- Serialize cache cleanup with retained-storage scans and retain bounded cleanup failure reporting.

## [2.2.1] - 2026-10-28

### Changed

- Remember explicit Allow Write choices per project across domain reloads and Editor restarts, preserving both enabled and disabled states.
- Automatic and remote starts retain the saved project choice; unset projects remain read-only and explicit read-only starts revoke saved write permission.
- Clarified connection setup, permission controls, and connector guidance; retained project isolation and existing write gates.

## [2.2.0] - 2026-10-28

### Added

- Added owned managed sessions with private source workspaces, queued builds, independent Player windows, and a session dashboard with owner closure events.
- Added conflict-checked Assets publication to Main with durable import/compile outcomes, recovery, and explicit refresh of pristine private workspaces.
- Exposed four managed tool groups, bringing the shared manifest to 77 tools; gameplay requests default to an owned private Player.

### Fixed

- Bounded request queues and timeouts, coalesced PING traffic, and prevented expired writes and inherited TCP listeners across reloads.
- Hardened Windows process ownership checks and accelerated large source hashing without weakening integrity validation.

### Compatibility

- Managed Players are qualified on Windows Unity 6000.0.75f1; other versions fail closed. Code and asset updates require rebuild/restart, semantic input requires a game adapter, and closing never publishes to Main.

## [2.1.0] - 2026-09-05

### Added

- Published all 73 shared tools, including UI Toolkit, through an optional Native Unity MCP adapter with matching input schemas and the existing write gate.
- Added a Connections window for Native status, tool counts, client setup, and explicit read-only starts without an extra Node process.
- Native screenshots return verified local PNG paths; use Node/TCP for inline images because Unity's tested Native relay drops image blocks.

### Changed

- Activity now identifies Native, Node/TCP, Pipeline, and Editor requests; Pipeline discovery includes full tool schemas.
- Scoped write permission to each Editor session so connecting one project read-only cannot change another Editor's write state.
- Documented Native compatibility, separate permissions for Unity's built-in tools, and the Unity CLI migration path.

## [2.0.2] - 2026-09-05

### Fixed

- Retried transient Windows presence-file replacement failures and limited repeated warnings.
- Refreshed the inbound command view automatically and clarified that official Unity MCP traffic uses a separate transport.

## [2.0.1] - 2026-09-05

### Fixed

- Restored UI Toolkit playtest compilation on Unity 6000.5 and newer by using the supported object identity API.

## [2.0.0] - 2026-09-04

### Breaking

- Renamed the UPM identity from `com.mcpbridge` to `com.villadiego.ai-mcp-unity-server` and the C# namespace/assembly to `AIUnityMCPServer`. Follow the [2.0 migration guide](Documentation~/migration-2.0.md) and replace the old manifest dependency; do not install both identities together.

### Added

- Added four bounded UI Toolkit tools for inspection, validation, optimistic source updates, and semantic Play Mode checks.
- Added Unity Pipeline commands `ai_mcp_list_commands` and `ai_mcp_dispatch` so the official Unity CLI/MCP path can use the same dispatcher beside the Node transport.

### Changed

- Setup now creates and reuses a per-user, content-addressed Node runtime cache for immutable Git and registry installs, with multi-Editor discovery and a read-only Doctor.
- Refreshed package metadata, documentation, license, and release validation for versioned OpenUPM distribution.

### Fixed

- Hardened instance selection, stale-presence handling, write-gate classification, UI Toolkit path checks, and rollback reporting.

## [1.0.0] - 2026-08-07

- Initial Unity 6 Editor package with an in-Editor chat, Node MCP transport, scene and asset tools, runtime diagnostics, performance inspection, and opt-in write commands.
- The original package identity was `com.mcpbridge`; it is retained here only as release history for 2.0 migration.

[2.4.0]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v2.3.0...v2.4.0
[2.3.0]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v2.2.3...v2.3.0
[2.2.3]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v2.2.2...v2.2.3
[2.2.2]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v2.2.1...v2.2.2
[2.2.1]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v2.2.0...v2.2.1
[2.2.0]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v2.1.0...v2.2.0
[2.1.0]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v2.0.2...v2.1.0
[2.0.2]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v2.0.1...v2.0.2
[2.0.1]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v2.0.0...v2.0.1
[2.0.0]: https://github.com/villadiego2020/ai-mcp-unity-server/compare/v1.0.0...v2.0.0
[1.0.0]: https://github.com/villadiego2020/ai-mcp-unity-server/releases/tag/v1.0.0
