# AI Unity MCP Server

![Unity 6000.0+](https://img.shields.io/badge/Unity-6000.0%2B-222222)
![Version 2.4.0](https://img.shields.io/badge/version-2.4.0-2d6cdf)
![77 Unity tools](https://img.shields.io/badge/tools-77-2d6cdf)
![MIT](https://img.shields.io/badge/license-MIT-green)

Connect Codex, another MCP client, or the built-in chat to a Unity 6 project. You can inspect scenes
and assets, read Console errors, run tests, and make Editor changes with project-level write
permission. On qualified Windows Editors, you can also build and run a private standalone Player
for playtesting.

## What's new in 2.4.0

**Local Editor Mode** lets you use MCP in a shared Unity project without adding it to
`Packages/manifest.json` or `Packages/packages-lock.json`. Teammates can keep their existing
setup. The installer leaves Git hooks, the shared `.gitignore`, and `.mcp.json` untouched.

The local copy runs in the Editor. Only private Managed Player build snapshots enable the
runtime companion. See the [2.4.0 changelog](CHANGELOG.md#240---2026-12-19) for details.

## Install version 2.4.0

Choose **one** installation per Unity 6 project.

| Choose | When to use it | Unity Pipeline adapter |
| --- | --- | --- |
| [Local Editor Mode](#local-editor-mode) | You want MCP on your machine without changing the team's package dependencies. | Omitted |
| [Unity Package Manager](#unity-package-manager) | You want a project dependency or need the Unity CLI commands. | Included |

### Local Editor Mode

Use Git and Node.js 18 or newer. The project must already resolve Newtonsoft JSON, Unity UI,
and Unity Test Framework, and Git must ignore Unity's `Library/` directory.

**Moving from an embedded copy?** Back it up outside the project, then remove the old
`Packages/com.villadiego.ai-mcp-unity-server` folder. Let Unity resolve dependencies and
close the Editor. Review any existing lockfile changes separately. If the team tracks the
package, coordinate its removal before switching modes.

With the target Editor closed, run these commands from the 2.4.0 source directory.
Replace the example path with the folder containing the project's `Assets` and `Packages`.

```sh
node Tools~/LocalEditor/install.mjs plan --project "/path/to/UnityProject"
node Tools~/LocalEditor/install.mjs install --project "/path/to/UnityProject"
```

The installer adds `Assets/AIUnityMCPServerLocal/` and its sibling `.meta` to Git's local
`info/exclude`. Reopen Unity and check **AI Unity MCP Server → Connections → Installation**
for **Local Editor Mode**. Compare `git status --short` with the pre-install state.
For updates, removal, and backup locations, see the [Local Editor guide](Documentation~/local-editor.md#update-or-uninstall).

### Unity Package Manager

Unity Package Manager resolves the package's declared dependencies,
Unity Pipeline (`com.unity.pipeline` 0.6.0-exp.1) and Unity UI (`com.unity.ugui` 2.0.0).

Use a checkout of [AI Unity MCP Server](https://github.com/villadiego2020/ai-mcp-unity-server.git)
that contains version 2.4.0. In each Unity project, choose **Add package from disk** in Package Manager and select
`package.json` from this checkout. Projects can share the same checkout. Install the package
in every participating Editor and register the Node bridge once for your user account.
The Node bridge and Editor need guarded TCP support introduced in 2.3.0.

- **Upgrading from 1.0.0?** Replace the old package identity using the [migration and rollback guide](Documentation~/migration-2.0.md).

#### OpenUPM availability

Once 2.4.0 appears on OpenUPM, add the registry to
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
    "com.villadiego.ai-mcp-unity-server": "2.4.0"
  }
}
```

## Connect Codex

Install Node.js 18 or newer with npm for the Node/TCP connection. Automatic registration uses
the Codex CLI.

1. Open the Unity project and wait for Package Manager and compilation to finish.
2. In Unity, open **AI Unity MCP Server → Setup → Configure Codex**.
3. Run **AI Unity MCP Server → Setup → Doctor** to check the Node runtime, registration, and Editor.
4. Start a new Codex session in the Unity project. Check `unity_connection_status` for the
   resolved project. Open another session in a second project to work on both independently.
5. For clients without a Unity workspace, use `unity_list_instances` and pass an exact
   project path or instance ID to `unity_connect`. A single open Editor is insufficient
   evidence of intent. Keep `UNITY_PROJECT_PATH` and `UNITY_MCP_PORT` unset in a shared
   registration. Use them only to constrain a dedicated client.

Configure Codex registers `AIUnityMCPServer` globally and reuses its versioned Node runtime cache
in Local Application Data. New projects and sessions can reuse a valid registration. For other
Node/TCP clients, use the cached `index.js` path with the [MCP configuration template](Documentation~/.mcp.json.template).

### Recovery and project safety

The bridge checks the intended Editor when you send a command. During a reload or restart
it waits for that project to return and discovers its current port. If project A is unavailable,
the command cannot fall through to project B or a clone. Reopen A if you closed Unity.
After a timeout, the next request can recover without changing the registration.
If a write may have reached Unity, inspect the result before trying again.

If an explicit target change fails, use `unity_connect` to confirm the intended project
again. This prevents a subsequent command from reaching the previously selected Editor.
If you stopped the listener manually, use **Server → Start** or `unity_connect` to resume.

Open **AI Unity MCP Server → Connections** for local connection history and diagnostics.
Use `unity_connection_status` in the affected chat to check what that client can reach.
See [discovery and targeting](Documentation~/architecture.md#discovery-and-targeting) for the routing rules.

## Choose a connection

| Connection | How to use it | What you get |
| --- | --- | --- |
| In-Editor chat | Open **AI Unity MCP Server → Chat** or press **F12** | Unity tools from inside the Editor |
| Node/TCP | Follow the Codex steps or configure another stdio MCP client | 77 Unity tools, 5 connection tools, and inline screenshots |
| Unity CLI / MCP | Use the standard Unity Package Manager installation with Pipeline | `ai_mcp_list_commands` lists the schemas and `ai_mcp_dispatch` runs the tools |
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
| MCP reappears in `packages-lock.json` | Check for an embedded copy or a manifest dependency. Git exclusions alone cannot stop Unity from resolving a package. Follow the [Local Editor migration steps](#local-editor-mode). |
| A command reports writes are off | Check **Allow Write Commands** in the target Editor. |
| A managed Player cannot start | Confirm the exact Unity version, enabled build scenes, Windows build support, and available storage. Check the build status and worker log. |
| Native tools are missing | Check the supported Assistant version and the package group and tool switches in Native Settings. |

## Documentation

- [Local Editor Mode](Documentation~/local-editor.md)
- [Managed sessions and private Players](Documentation~/managed-sessions.md)
- [UI Toolkit tools](Documentation~/ui-toolkit.md)
- [Runtime inspection](Documentation~/runtime-inspection.md)
- [Native setup](Documentation~/native-mcp.md)
- [Migration and rollback](Documentation~/migration-2.0.md)
- [Changelog](CHANGELOG.md)
- [MIT license](LICENSE.md) and [bundled font license](Editor/Fonts/OFL.txt)
