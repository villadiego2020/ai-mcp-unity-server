import { createHash, randomUUID } from "node:crypto";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const source = fileURLToPath(new URL("../../", import.meta.url));
const assetName = "AIUnityMCPServerLocal";
const assetPath = "Assets/" + assetName;
const receiptPath = ".ai-unity-mcp/installation.json";
const packageName = "com.villadiego.ai-mcp-unity-server";
const pipeline = "Editor/MCPHandlers.Pipeline.cs";
const editorAssembly = "Editor/AIUnityMCPServer.Editor.asmdef";
const tools = ["index.js", "registry.js", "commands.json", "package.json", "package-lock.json"];

function git(project, ...args) {
  return execFileSync("git", ["-C", project, ...args], { encoding: "utf8", timeout: 30000 }).trim();
}

function stat(file) {
  const info = fs.lstatSync(file, { throwIfNoEntry: false });
  if (info?.isSymbolicLink()) throw new Error("Linked paths are unsupported: " + file);
  return info;
}

function safePath(file) {
  for (let ancestor = file; ; ancestor = path.dirname(ancestor)) {
    stat(ancestor);
    if (path.dirname(ancestor) === ancestor) return;
  }
}

function regularFile(file) {
  if (!stat(file)?.isFile()) throw new Error("Expected a regular file: " + file);
  return fs.readFileSync(file);
}

function json(file) {
  return JSON.parse(regularFile(file).toString("utf8").replace(/^\uFEFF/, ""));
}

function hash(content) {
  return createHash("sha256").update(content).digest("hex");
}

function filesUnder(root, prefix = "") {
  const files = [];
  for (const name of fs.readdirSync(path.join(root, prefix)).sort()) {
    const relative = prefix ? prefix + "/" + name : name;
    const file = stat(path.join(root, relative));
    if (file?.isDirectory()) files.push(...filesUnder(root, relative));
    else if (file?.isFile()) files.push(relative);
    else throw new Error("Unsupported file in installation: " + relative);
  }
  return files;
}

function closeRequired(project) {
  if (stat(path.join(project, "Temp", "UnityLockfile")))
    throw new Error("Close this project's Unity Editor before changing the installation.");
}

function readOwnedInstallation(root, meta) {
  const receipt = json(path.join(root, receiptPath));
  if (receipt.schemaVersion !== 1 || receipt.packageName !== packageName
      || typeof receipt.version !== "string" || !receipt.files || !receipt.exclude)
    throw new Error("The destination does not contain a recognized Local Editor installation.");
  const actual = filesUnder(root).filter(file => file !== receiptPath);
  if (actual.length !== Object.keys(receipt.files).length
      || actual.some(file => hash(regularFile(path.join(root, file))) !== receipt.files[file])
      || hash(regularFile(meta)) !== receipt.metaHash)
    throw new Error("Local Editor files differ from the installation receipt. Preserve them and inspect before updating or uninstalling.");
  return receipt;
}

function inspect(project, action) {
  safePath(project);
  const gitRoot = fs.realpathSync(git(project, "rev-parse", "--show-toplevel"));
  const relativeProject = path.relative(gitRoot, fs.realpathSync(project));
  if (path.isAbsolute(relativeProject) || relativeProject.split(path.sep).includes(".."))
    throw new Error("Select a Unity project inside its Git working tree.");
  if (!stat(path.join(project, "Assets"))?.isDirectory()) throw new Error("Unity Assets directory is missing.");
  const engine = regularFile(path.join(project, "ProjectSettings", "ProjectVersion.txt")).toString("utf8");
  if (!/^m_EditorVersion:\s+6000\./m.test(engine)) throw new Error("Local Editor Mode requires Unity 6.");
  const root = path.join(project, assetPath);
  const meta = root + ".meta";
  const gitAsset = path.relative(gitRoot, root).replaceAll("\\", "/");
  if (/[\n\r*?[\]\\]/.test(gitAsset)) throw new Error("Unsupported Git exclusion path: " + gitAsset);
  const exclusions = ["/" + gitAsset + "/", "/" + gitAsset + ".meta"];
  const state = path.join(project, "Library", "AIUnityMCPServer", "local-editor");
  const exclude = git(project, "rev-parse", "--path-format=absolute", "--git-path", "info/exclude");
  const expectedExclude = path.join(git(project, "rev-parse", "--path-format=absolute", "--git-common-dir"), "info", "exclude");
  if (path.relative(expectedExclude, exclude)) throw new Error("Unexpected Git exclusion path.");
  const manifestPath = path.join(project, "Packages", "manifest.json");
  const lockPath = path.join(project, "Packages", "packages-lock.json");
  const embedded = path.join(project, "Packages", packageName);
  for (const target of [root, meta, state, exclude, manifestPath, lockPath, embedded]) safePath(target);
  if (git(project, "ls-files", "--", assetPath, assetPath + ".meta"))
    throw new Error("The Local Editor destination contains tracked files.");
  try {
    git(project, "check-ignore", "--", "Library/AIUnityMCPServer/local-editor/operation.lock");
  } catch {
    throw new Error("The Unity Library cache must already be excluded by Git before installing Local Editor Mode.");
  }
  const installed = stat(root);
  const existingMeta = stat(meta);
  const receipt = installed ? readOwnedInstallation(root, meta) : null;
  if (!receipt && existingMeta) throw new Error("The destination .meta file is already in use.");
  if (action === "install" && receipt) throw new Error("Local Editor Mode is installed. Use update.");
  if (["update", "uninstall"].includes(action) && !receipt) throw new Error("Local Editor Mode is not installed.");
  const manifest = json(manifestPath);
  const lock = json(lockPath);
  if (action !== "uninstall") {
    if (stat(embedded) || manifest.dependencies?.[packageName] || lock.dependencies?.[packageName])
      throw new Error("Remove the existing UPM installation and let Unity resolve its lockfile before using Local Editor Mode.");
    for (const dependency of ["com.unity.nuget.newtonsoft-json", "com.unity.ugui", "com.unity.test-framework"]) {
      if (!lock.dependencies?.[dependency]) throw new Error("Unity must already resolve " + dependency + ".");
    }
  }
  closeRequired(project);
  return { project, root, meta, state, exclude, receipt, exclusions };
}

function localPayload() {
  const version = json(path.join(source, "package.json")).version;
  if (json(path.join(source, "Server~", "package.json")).version !== version)
    throw new Error("The Editor and Node package versions disagree.");
  const contents = new Map();
  for (const file of filesUnder(path.join(source, "Editor"))) {
    const relative = "Editor/" + file;
    if (relative === pipeline || relative === pipeline + ".meta") continue;
    contents.set(relative, regularFile(path.join(source, relative)));
  }
  const assembly = JSON.parse(contents.get(editorAssembly).toString("utf8"));
  assembly.references = assembly.references.filter(reference => reference !== "Unity.Pipeline");
  contents.set(editorAssembly, Buffer.from(JSON.stringify(assembly, null, 2) + "\n"));
  contents.set("Editor.meta", regularFile(path.join(source, "Editor.meta")));
  for (const file of filesUnder(path.join(source, "Runtime"))) {
    contents.set(".ai-unity-mcp/Runtime/" + file, regularFile(path.join(source, "Runtime", file)));
  }
  contents.set(".ai-unity-mcp/Runtime.meta", regularFile(path.join(source, "Runtime.meta")));
  for (const file of tools) {
    contents.set(".ai-unity-mcp/Server~/" + file, regularFile(path.join(source, "Server~", file)));
  }
  contents.set(".ai-unity-mcp/LICENSE.md", regularFile(path.join(source, "LICENSE.md")));
  return { version, contents };
}

function guid(bytes) {
  return /^guid: ([a-f0-9]{32})\r?$/mi.exec(bytes.toString("utf8"))?.[1]?.toLowerCase();
}

function ownMeta(info) {
  if (info.receipt) return regularFile(info.meta);
  const id = randomUUID().replaceAll("-", "");
  return Buffer.from("fileFormatVersion: 2\nguid: " + id + "\nfolderAsset: yes\nDefaultImporter:\n  externalObjects: {}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
}

async function inspectAssetGuid(file, assetGuids) {
  const handle = await fs.promises.open(file, "r");
  try {
    const buffer = Buffer.alloc(256);
    const { bytesRead } = await handle.read(buffer, 0, buffer.length, 0);
    if (assetGuids.has(guid(buffer.subarray(0, bytesRead)))) throw new Error("An MCP asset GUID already exists at " + file);
  } finally {
    await handle.close();
  }
}

async function inspectDuplicateAssets(info, payload, rootMeta) {
  const assemblyNames = new Set();
  const assetGuids = new Set([guid(rootMeta)]);
  for (const [file, bytes] of payload.contents) {
    if (file.endsWith(".asmdef")) assemblyNames.add(JSON.parse(bytes.toString("utf8")).name);
    if (file.endsWith(".meta")) assetGuids.add(guid(bytes));
  }
  assetGuids.delete(undefined);
  const pendingMetas = [];
  for (const scope of ["Assets", "Packages"]) {
    const directories = [path.join(info.project, scope)];
    while (directories.length) {
      const directory = directories.pop();
      for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
        const file = path.join(directory, entry.name);
        if (file === info.root || file === info.meta || entry.name.startsWith(".") || entry.name.endsWith("~")) continue;
        if (entry.isSymbolicLink()) {
          if (fs.statSync(file, { throwIfNoEntry: false })?.isDirectory()) {
            throw new Error("Cannot verify duplicate assemblies through a linked directory: " + file);
          }
        } else if (entry.isDirectory()) {
          directories.push(file);
        } else if (entry.name.endsWith(".asmdef") && assemblyNames.has(json(file).name)) {
          throw new Error("An MCP assembly already exists at " + file);
        } else if (entry.name.endsWith(".meta")) {
          pendingMetas.push(file);
          if (pendingMetas.length >= 32) {
            await Promise.all(pendingMetas.splice(0).map(meta => inspectAssetGuid(meta, assetGuids)));
          }
        }
      }
    }
  }
  await Promise.all(pendingMetas.map(meta => inspectAssetGuid(meta, assetGuids)));
}

function planExclusions(info, action) {
  const existing = stat(info.exclude) ? regularFile(info.exclude).toString("utf8") : "";
  const installed = info.receipt?.exclude;
  if (installed && (typeof installed.suffix !== "string" || installed.suffix.split(/\r?\n/).some(line => line && !info.exclusions.includes(line))))
    throw new Error("Invalid Git exclusion receipt.");
  if (installed?.suffix && installed.afterHash === hash(existing) && existing.endsWith(installed.suffix)) {
    if (action === "uninstall") return { existing, next: existing.slice(0, -installed.suffix.length), receipt: installed };
    return { existing, next: existing, receipt: installed };
  }
  if (action === "uninstall") return { existing, next: existing, receipt: installed };
  const newline = existing.includes("\r\n") ? "\r\n" : "\n";
  const missing = info.exclusions.filter(entry => !existing.split(/\r?\n/).includes(entry));
  const suffix = missing.length
    ? (existing && !existing.endsWith("\n") ? newline : "") + missing.join(newline) + newline
    : "";
  return { existing, next: existing + suffix, receipt: { suffix, afterHash: hash(existing + suffix) } };
}

function writeExclusions(file, before, after) {
  if (before === after) return;
  const current = stat(file) ? regularFile(file).toString("utf8") : "";
  if (current !== before) throw new Error("Git exclusions changed during installation.");
  const temporary = file + "." + randomUUID() + ".tmp";
  fs.writeFileSync(temporary, after, { flag: "wx" });
  fs.renameSync(temporary, file);
}

function moveState(fromFolder, toFolder) {
  fs.renameSync(fromFolder, toFolder);
  try {
    fs.renameSync(fromFolder + ".meta", toFolder + ".meta");
  } catch (error) {
    fs.renameSync(toFolder, fromFolder);
    throw error;
  }
}

function apply(info, action, payload, rootMeta) {
  fs.mkdirSync(info.state, { recursive: true });
  const operationLock = path.join(info.state, "operation.lock");
  fs.mkdirSync(operationLock);
  try {
    closeRequired(info.project);
    if (info.receipt) readOwnedInstallation(info.root, info.meta);
    else if (stat(info.root) || stat(info.meta)) throw new Error("The destination changed after preflight.");
    const exclusionsPlan = planExclusions(info, action);
    const directory = fs.mkdtempSync(path.join(info.state, action + "-"));
    const backup = info.receipt ? path.join(directory, "backup") : null;
    const stage = payload ? path.join(directory, "incoming") : null;
    if (backup) fs.mkdirSync(backup);
    if (payload) {
      const stageRoot = path.join(stage, assetName);
      for (const [relative, bytes] of payload.contents) {
        const file = path.join(stageRoot, relative);
        fs.mkdirSync(path.dirname(file), { recursive: true });
        fs.writeFileSync(file, bytes, { flag: "wx" });
      }
      const receipt = {
        schemaVersion: 1, packageName, version: payload.version, metaHash: hash(rootMeta),
        exclude: exclusionsPlan.receipt,
        files: Object.fromEntries([...payload.contents].map(([file, bytes]) => [file, hash(bytes)])),
      };
      fs.writeFileSync(path.join(stageRoot, receiptPath), JSON.stringify(receipt, null, 2) + "\n", { flag: "wx" });
      fs.writeFileSync(stageRoot + ".meta", rootMeta, { flag: "wx" });
      readOwnedInstallation(stageRoot, stageRoot + ".meta");
    }

    let writtenExclusions = false;
    let backedUp = false;
    let activated = false;
    try {
      writeExclusions(info.exclude, exclusionsPlan.existing, exclusionsPlan.next);
      writtenExclusions = true;
      if (payload) {
        for (const target of [assetPath + "/Editor/AIUnityMCPServer.Editor.asmdef", assetPath + ".meta"]) {
          if (!git(info.project, "check-ignore", "--", target)) throw new Error("Local Editor files are not ignored: " + target);
        }
      }
      if (backup) {
        moveState(info.root, path.join(backup, assetName));
        backedUp = true;
      }
      if (stage) {
        moveState(path.join(stage, assetName), info.root);
        activated = true;
        readOwnedInstallation(info.root, info.meta);
      }
    } catch (error) {
      const failures = [];
      for (const rollback of [
        () => { if (activated) moveState(info.root, path.join(stage, assetName)); },
        () => { if (backedUp) moveState(path.join(backup, assetName), info.root); },
        () => { if (writtenExclusions) writeExclusions(info.exclude, exclusionsPlan.next, exclusionsPlan.existing); },
      ]) {
        try { rollback(); } catch (failure) { failures.push(failure.message); }
      }
      if (failures.length) throw new Error(error.message + " Recovery was incomplete. Check " + directory + ". " + failures.join(" "));
      throw error;
    }
    return { action, project: info.project, destination: info.root, version: payload?.version ?? info.receipt.version, backup };
  } finally {
    fs.rmdirSync(operationLock);
  }
}

async function run(args) {
  const [action, flag, project] = args;
  if (args.length !== 3 || !["plan", "install", "update", "uninstall"].includes(action) || flag !== "--project" || !project) {
    throw new Error("Usage: node Tools~/LocalEditor/install.mjs plan|install|update|uninstall --project <Unity project>");
  }
  const info = inspect(path.resolve(project), action);
  if (action === "uninstall") return apply(info, action, null, null);
  const payload = localPayload();
  const rootMeta = ownMeta(info);
  await inspectDuplicateAssets(info, payload, rootMeta);
  if (action === "plan") {
    return { action, project: info.project, destination: info.root, version: payload.version,
      installedVersion: info.receipt?.version ?? null, gitExclude: info.exclude, exclusions: info.exclusions };
  }
  return apply(info, action, payload, rootMeta);
}

try {
  console.log(JSON.stringify(await run(process.argv.slice(2)), null, 2));
} catch (error) {
  console.error("AI Unity MCP Server Local Editor Mode: " + error.message);
  process.exitCode = 1;
}
