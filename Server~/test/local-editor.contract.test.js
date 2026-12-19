import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

const installer = fileURLToPath(new URL("../../Tools~/LocalEditor/install.mjs", import.meta.url));
const packageName = "com.villadiego.ai-mcp-unity-server";
const relativeAsset = "Assets/AIUnityMCPServerLocal";

function git(root, ...args) {
  return execFileSync("git", ["-C", root, ...args], { encoding: "utf8" }).trim();
}

function fixture(t, nested = false) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "local-editor-contract-"));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const project = nested ? path.join(root, "Game") : root;
  for (const directory of ["Assets", "Packages", "ProjectSettings"])
    fs.mkdirSync(path.join(project, directory), { recursive: true });
  const manifest = JSON.stringify({ dependencies: { "com.unity.ugui": "2.0.0" } });
  const dependencies = Object.fromEntries(["com.unity.nuget.newtonsoft-json", "com.unity.ugui", "com.unity.test-framework"].map(name => [name, {}]));
  const lock = JSON.stringify({ dependencies });
  fs.writeFileSync(path.join(project, "ProjectSettings/ProjectVersion.txt"), "m_EditorVersion: 6000.0.75f1");
  fs.writeFileSync(path.join(project, "Packages/manifest.json"), manifest);
  fs.writeFileSync(path.join(project, "Packages/packages-lock.json"), lock);
  fs.writeFileSync(path.join(project, ".mcp.json"), "{}");
  fs.writeFileSync(path.join(project, ".gitignore"), "/Library/\n");
  git(root, "init", "-q");
  git(root, "add", ".");
  return { root, project, manifest, lock, destination: path.join(project, relativeAsset),
    exclude: path.join(root, ".git/info/exclude") };
}

function command(project, mode, expectedError) {
  const result = spawnSync(process.execPath, [installer, mode, "--project", project], { encoding: "utf8" });
  if (expectedError) {
    assert.equal(result.status, 1, result.stdout || result.stderr);
    assert.match(result.stderr, expectedError);
    return;
  }
  assert.equal(result.status, 0, result.stderr);
  return JSON.parse(result.stdout);
}

test("Local Editor install, update and uninstall preserve team inputs and retain the prior payload", t => {
  const { root, project, manifest, lock, destination, exclude } = fixture(t, true);
  const status = git(root, "status", "--short");
  const originalExclusions = fs.readFileSync(exclude, "utf8");
  const plan = command(project, "plan");
  assert.deepEqual(plan.exclusions, ["/Game/" + relativeAsset + "/", "/Game/" + relativeAsset + ".meta"]);
  assert.equal(fs.existsSync(destination), false);
  const installed = command(project, "install");
  assert.equal(installed.version, "2.4.0");
  assert.equal(git(root, "status", "--short"), status);
  const assembly = JSON.parse(fs.readFileSync(path.join(destination, "Editor/AIUnityMCPServer.Editor.asmdef"), "utf8"));
  assert.deepEqual(assembly.references, ["Unity.Nuget.Newtonsoft-Json"]);
  assert.deepEqual(assembly.includePlatforms, ["Editor"]);
  assert.equal(fs.existsSync(path.join(destination, "Runtime")), false);
  assert.equal(fs.existsSync(path.join(destination, ".ai-unity-mcp/Runtime/ManagedPlayerCompanion.cs")), true);
  assert.equal(fs.existsSync(path.join(destination, "Editor/MCPHandlers.Pipeline.cs")), false);
  const editorGuid = fs.readFileSync(destination + ".meta", "utf8");
  const update = command(project, "update");
  assert.equal(fs.readFileSync(destination + ".meta", "utf8"), editorGuid);
  assert.ok(fs.existsSync(path.join(update.backup, "AIUnityMCPServerLocal/Editor/AIUnityMCPServer.Editor.asmdef")));
  assert.equal(git(root, "status", "--short"), status);

  const uninstall = command(project, "uninstall");
  assert.equal(fs.existsSync(destination), false);
  assert.equal(fs.existsSync(destination + ".meta"), false);
  assert.equal(fs.readFileSync(exclude, "utf8"), originalExclusions);
  assert.ok(fs.existsSync(path.join(uninstall.backup, "AIUnityMCPServerLocal/Editor/AIUnityMCPServer.Editor.asmdef")));
  assert.equal(fs.readFileSync(path.join(project, "Packages/manifest.json"), "utf8"), manifest);
  assert.equal(fs.readFileSync(path.join(project, "Packages/packages-lock.json"), "utf8"), lock);
  assert.equal(fs.readFileSync(path.join(project, ".mcp.json"), "utf8"), "{}");
  assert.equal(git(root, "status", "--short"), status);
});

test("Local Editor refuses UPM duplicates and modified payloads", t => {
  const { project, destination } = fixture(t);
  const embedded = path.join(project, "Packages", packageName);
  fs.mkdirSync(embedded);
  command(project, "install", /existing UPM installation/);
  fs.rmdirSync(embedded);
  const duplicate = path.join(project, "Assets", "duplicate.asmdef");
  fs.writeFileSync(duplicate, JSON.stringify({ name: "AIUnityMCPServer.Editor" }));
  command(project, "install", /assembly already exists/);
  fs.unlinkSync(duplicate);
  command(project, "install");
  const modified = path.join(destination, "Editor/AIUnityMCPServer.Editor.asmdef");
  fs.appendFileSync(modified, "\n");
  command(project, "update", /differ from the installation receipt/);
  command(project, "uninstall", /differ from the installation receipt/);
  assert.equal(fs.existsSync(modified), true);
});

test("Local Editor refuses an open Editor and leaves unrelated exclusions intact", t => {
  const { project, exclude, destination } = fixture(t);
  const lock = path.join(project, "Temp", "UnityLockfile");
  fs.mkdirSync(path.dirname(lock));
  fs.writeFileSync(lock, "");
  command(project, "install", /Close this project's Unity Editor/);
  assert.equal(fs.existsSync(destination), false);
  fs.unlinkSync(lock);
  command(project, "install");
  fs.appendFileSync(exclude, "/user-owned-file\n");
  const before = fs.readFileSync(exclude, "utf8");
  command(project, "uninstall");
  assert.equal(fs.readFileSync(exclude, "utf8"), before);
});
