# AI Unity MCP Server

![Unity 6000.0+](https://img.shields.io/badge/Unity-6000.0%2B-222222)
![Version 2.2.3](https://img.shields.io/badge/version-2.2.3-2d6cdf)
![77 Unity tools](https://img.shields.io/badge/tools-77-2d6cdf)
![MIT](https://img.shields.io/badge/license-MIT-green)

Connect Codex, another MCP client, or the built-in chat to a Unity 6 project. You can inspect scenes
and assets, read Console errors, run tests, and make Editor changes with project-level write
permission. On qualified Windows Editors, you can also build and run a private standalone Player
for playtesting.

## Install version 2.2.3

Use Unity **6000.0 or newer**. Unity Package Manager resolves the package's declared dependencies,
Unity Pipeline (`com.unity.pipeline` 0.6.0-exp.1) and Unity UI (`com.unity.ugui` 2.0.0).

Add this entry to the existing `dependencies` object in your project's `Packages/manifest.json`.
It pins the 2.2.3 source to a specific Git commit.

```json
"com.villadiego.ai-mcp-unity-server": "https://github.com/villadiego2020/ai-mcp-unity-server.git#68f2d1091173bfd41518228d082b060408cbf0b3"
```

- **Prefer a Git tag?** The latest published tag is `v2.2.1`. Use the same Git URL ending in
  `#v2.2.1` to install that version.
- **Working from a local checkout?** In Unity Package Manager, choose **Add package from disk**
  and select the repository's `package.json`.
- **Upgrading from 1.0.0?** Replace the old package identity using the [migration and rollback guide](Documentation~/migration-2.0.md).

### OpenUPM availability

The package is pending publication on OpenUPM. Once 2.2.3 appears there, add the registry to
`scopedRegistries` and use the version number in `dependencies`. Merge these entries into your
existing manifest.

```json
{
  "scopedRegistries": [
    {
      "name": "package.openupm.com",
      "url": "https://package.openupm.com",
      "scopes": ["com.villadiego.ai-mcp-unity-server"]
    }
  ],
  "dependencies": {
    "com.villadiego.ai-mcp-unity-server": "2.2.3"
  }
}
```

## Connect Codex

Install Node.js 18 or newer with npm for the Node/TCP connection. Automatic registration uses
the Codex CLI.

1. Open the Unity project and wait for Package Manager and compilation to finish.
2. In Unity, open **AI Unity MCP Server → Setup → Configure Codex**.
3. Run **AI Unity MCP Server → Setup → Doctor** to check the Node runtime, registration, and Editor.
4. Start a new Codex session. Ask Codex to check `unity_connection_status` and connect using
   `unity_connect`.
5. If several Editors match, use `unity_list_instances` and pass the intended `projectPath` or
   `instanceId` to `unity_connect`. Set `UNITY_PROJECT_PATH` in the MCP client environment to pin
   discovery to one project.

Configure Codex registers `AIUnityMCPServer` globally and reuses its versioned Node runtime cache
in Local Application Data. New projects and sessions can reuse a valid registration. For other
Node/TCP clients, use the cached `index.js` path with the [MCP configuration template](Documentation~/.mcp.json.template).

## Choose a connection

| Connection | How to use it | What you get |
| --- | --- | --- |
| In-Editor chat | Open **AI Unity MCP Server → Chat** or press **F12** | Unity tools from inside the Editor |
| Node/TCP | Follow the Codex steps or configure another stdio MCP client | 77 Unity tools, 5 connection tools, and inline screenshots |
| Unity CLI / MCP | Target the Unity project through the Unity CLI and Pipeline integration | `ai_mcp_list_commands` lists the schemas and `ai_mcp_dispatch` runs the tools |
| Native Unity MCP | Use Unity AI Assistant 2.18.0-pre.2 through 2.18.x and configure the client through Native Settings | 77 individual tools, local PNG screenshot paths, and no Node requirement |

Open **AI Unity MCP Server → Connections** to check the selected project, Editor identity, write
state, and client connections. The Activity view shows requests that reach this package's
dispatcher. Unity's built-in tools use their own permissions and logs.

Unity has deprecated Native MCP in favor of Unity CLI. The package retains the optional adapter
for supported Assistant versions. See the [Native setup guide](Documentation~/native-mcp.md).

## Inspect, test, and edit

- Start with a read-only task such as inspecting the active scene, listing build settings, or
  reading recent Console errors.
- To allow changes, enable **AI Unity MCP Server → Allow Write Commands** in the target Editor.
  Projects start read-only until you opt in. Unity remembers the choice for that exact project path
  across reconnects, script reloads, and Editor restarts. Turning the switch off saves the read-only
  choice. **Start Native with Our Writes OFF** also saves it.
- The loopback Node/TCP server and the other connections share one Unity dispatcher. Mutating
  commands require the write switch. If a write times out, inspect the project before retrying.

Use the [command catalogue](Server~/commands.json) for exact tool names and parameters. The tools
cover scenes, assets, code, builds, runtime diagnostics, Unity Test Runner, and UI Toolkit. Photon
Fusion tools require Fusion in the project.

## Playtest in a private Player

Managed Players are qualified on **Windows with Unity 6000.0.75f1**. The managed tools reject
other Editor versions, including 6000.5.10f1. Build with the Windows standalone toolchain and at
least one saved, enabled build scene.

For gameplay and playtest requests, including “run Unity,” the connector guides the AI client
to use an owned managed session. Shared Main Editor Play Mode is reserved for explicit requests.
Connection and health checks only check the Editor connection.

1. Enable **Allow Write Commands** and create or resume an owned `unity_session`. Keep its owner
   capability private. Wait for the private workspace to be ready.
2. Edit saved source in the private workspace using `unity_workspace`. Queue a build with
   `unity_player_build` and wait for it to succeed.
3. Start the build with `unity_player`. Rebuild and restart the Player to run later edits.
   Semantic input requires a game adapter. Isolated saves require the game to opt into the
   per-run save directory.
4. Use **AI Unity MCP Server → Managed Sessions** to see builds and close Players. Closing
   preserves private source. To publish Assets changes to Main, explicitly review an integration
   plan, resolve conflicts, and apply the reviewed plan with writes enabled.

New workspaces, build artifacts, and run files live under
`%LOCALAPPDATA%\AIUnityMCPServer\s\<project-hash>` by default. To use another fixed local drive
for new sessions, set `AI_UNITY_MCP_MANAGED_STORAGE_BASE` to an existing absolute directory,
then restart Unity and its launcher. Existing session paths stay where they are.

Version 2.2.3 reclaims disposable build snapshots and unpinned obsolete Player artifacts while
preserving private source. Shared storage admission checks headroom against a 64 GiB budget.
See [managed sessions](Documentation~/managed-sessions.md) for storage limits, recovery, and the
Main review and apply workflow.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Codex cannot see Unity tools | Run **Configure Codex** and **Doctor**, then start a new Codex session. Use **Repair Codex Registration** if setup reports a conflicting entry you intend to replace. |
| Several Editors match | Choose the exact instance or project path in `unity_connect`. |
| A command reports writes are off | Check **Allow Write Commands** in the target Editor. |
| A managed Player cannot start | Confirm the exact Unity version, enabled build scenes, Windows build support, and available storage. Check the build status and worker log. |
| Native tools are missing | Check the supported Assistant version and the package group and tool switches in Native Settings. |

## Documentation

- [Managed sessions and private Players](Documentation~/managed-sessions.md)
- [UI Toolkit tools](Documentation~/ui-toolkit.md)
- [Runtime inspection](Documentation~/runtime-inspection.md)
- [Native setup](Documentation~/native-mcp.md)
- [Migration and rollback](Documentation~/migration-2.0.md)
- [Changelog](CHANGELOG.md)
- [MIT license](LICENSE.md) and [bundled font license](Editor/Fonts/OFL.txt)
