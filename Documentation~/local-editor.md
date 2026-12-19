# Local Editor Mode

Local Editor Mode installs AI Unity MCP Server under `Assets/AIUnityMCPServerLocal`. It uses
the project's existing Newtonsoft JSON, Unity UI and Unity Test Framework packages. The
installer leaves the Unity manifest, lockfile, Git hooks and project MCP configuration intact.
The install folder and its `.meta` are excluded through the repository's local Git exclusions.
Linked worktrees share that Git exclusions file.

## Install and verify

Use Node.js 18 or newer, Git, and a Unity 6 project which has already resolved the required
packages. Git should already exclude Unity's `Library` cache. Close the project's Editor before
running the installer. If the project already has
an AI Unity MCP Server UPM installation, keep a backup outside the project, remove it using its
original installation method and let Package Manager resolve the old entry before proceeding.

From the AI Unity MCP Server release source directory, run these commands with the real Unity
project path.

```sh
node Tools~/LocalEditor/install.mjs plan --project "/path/to/UnityProject"
node Tools~/LocalEditor/install.mjs install --project "/path/to/UnityProject"
```

Open the project and check **AI Unity MCP Server → Connections** for **Local Editor Mode**.
Use the existing guarded Node registration or configure the Node client from that menu.
Local Editor Mode provides Node/TCP, the in-Editor tools and the optional Native connector
when the required Native package is already available. The Unity Pipeline adapter is part of
the standard UPM installation.

Ordinary game builds exclude the Local Editor assets and the runtime companion code.
The managed build pipeline enables that companion in its private build snapshot.
Apply to Main excludes the Local Editor installation from eligible source changes.

## Update or uninstall

```sh
node Tools~/LocalEditor/install.mjs update --project "/path/to/UnityProject"
node Tools~/LocalEditor/install.mjs uninstall --project "/path/to/UnityProject"
```

Run the installer from the release version you want to install. Update and uninstall verify
installed files against their original receipt and preserve the previous files in an operation
backup under `Library/AIUnityMCPServer/local-editor`. Copy a backup outside `Library` if it
must survive clearing Unity's cache. Uninstall removes the exclusions it added if the local
exclusions file still matches its receipt. When the file has since changed, the installer
preserves that Git file.
