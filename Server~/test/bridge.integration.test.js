import assert from "node:assert/strict";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { ListRootsRequestSchema } from "@modelcontextprotocol/sdk/types.js";
import { fixtureIdentity, guardedRoute, makeUnityProject, writePresence } from "./guarded-fixture.js";

const testDirectory = path.dirname(fileURLToPath(import.meta.url));
const serverDirectory = path.resolve(testDirectory, "..");
const serverEntry = path.join(serverDirectory, "index.js");
const commands = JSON.parse(fs.readFileSync(path.join(serverDirectory, "commands.json"), "utf8")).commands;

function parseToolResult(result) {
  return JSON.parse(result.content.find(item => item.type === "text").text);
}

async function startFakeUnity(identity, healthOptions = {}) {
  const server = http.createServer((request, response) => {
    const route = guardedRoute(request, response, identity, healthOptions);
    if (!route) return;
    request.resume();
    request.on("end", () => {
      response.writeHead(200, { "Content-Type": "application/json" });
      response.end(JSON.stringify({ ok: true, port: server.address().port, path: route }));
    });
  });
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", resolve);
  });
  return server;
}

async function stopServer(server) {
  if (!server) return;
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
}

async function openClient(home, cwd, options = {}) {
  const env = { ...process.env, HOME: home, USERPROFILE: home };
  delete env.UNITY_PROJECT_PATH;
  delete env.UNITY_MCP_PORT;
  const transport = new StdioClientTransport({
    command: process.execPath, args: [serverEntry], cwd, env, stderr: "pipe",
  });
  const client = new Client({ name: "mcp-connection-recovery-tests", version: "1.0.0" },
    options.roots ? { capabilities: { roots: { listChanged: true } } } : undefined);
  if (options.roots) {
    client.setRequestHandler(ListRootsRequestSchema, async () => ({
      roots: options.roots.map(project => ({ uri: pathToFileURL(project).href })),
    }));
  }
  await client.connect(transport);
  return { client, call: async (name, args = {}, requestOptions) =>
    parseToolResult(await client.callTool({ name, arguments: args }, undefined, requestOptions)) };
}

test("MCP handshake exposes connection tools and reconnects an offline Editor without changing its saved permission", async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "mcp-bridge-"));
  const home = path.join(root, "home");
  const project = path.join(root, "UnityProject");
  const requestDirectory = path.join(project, "Library", "AIUnityMCPServer");
  const customConfig = path.join(home, ".codex", "config.toml");
  makeUnityProject(project);
  fs.mkdirSync(requestDirectory, { recursive: true });
  fs.mkdirSync(path.dirname(customConfig), { recursive: true });
  const originalConfig = "[mcp_servers.unityMCP]\ncommand = \"official-unity-mcp\"\n";
  fs.writeFileSync(customConfig, originalConfig);

  let fakeUnity = null;
  let reboundUnity = null;
  let client = null;
  let transport = null;
  try {
    const identity = fixtureIdentity(project, "unity-test-project");
    fakeUnity = await startFakeUnity(identity, { writeCommandsAllowed: true });
    transport = new StdioClientTransport({
      command: process.execPath,
      args: [serverEntry],
      cwd: root,
      stderr: "pipe",
      env: {
        ...process.env,
        HOME: home,
        USERPROFILE: home,
        UNITY_PROJECT_PATH: project,
      },
    });
    client = new Client({ name: "mcp-bridge-tests", version: "1.0.0" });
    await client.connect(transport);

    const tools = await client.listTools();
    const toolNames = new Set(tools.tools.map(tool => tool.name));
    assert.equal(tools.tools.length, commands.length + 5);
    for (const name of ["unity_connection_status", "unity_connect", "unity_list_instances", "unity_ping"]) {
      assert.equal(toolNames.has(name), true, `${name} must be registered`);
    }

    writePresence(home, identity, fakeUnity.address().port, { serverOn: false });
    const initialStatus = parseToolResult(await client.callTool({ name: "unity_connection_status", arguments: {} }));
    assert.equal(initialStatus.status, "offline");

    const activate = setTimeout(() => writePresence(home, identity, fakeUnity.address().port), 150);
    const connected = parseToolResult(await client.callTool({
      name: "unity_connect",
      arguments: { target: "unity-test-project", timeoutSeconds: 3 },
    }));
    clearTimeout(activate);
    assert.equal(connected.status, "connected");
    assert.equal(connected.writeGate, "ON");
    assert.equal(connected.writeCommandsAllowed, true);

    const startRequest = JSON.parse(fs.readFileSync(path.join(requestDirectory, "request-start"), "utf8"));
    assert.equal(startRequest.instanceId, "unity-test-project");
    assert.equal(startRequest.preserveWritePreference, true);
    assert.equal(startRequest.readOnly, undefined);

    const reboundIdentity = { ...identity, listenerId: "b".repeat(32) };
    reboundUnity = await startFakeUnity(reboundIdentity);
    await stopServer(fakeUnity);
    fakeUnity = null;
    writePresence(home, reboundIdentity, reboundUnity.address().port);

    const ping = parseToolResult(await client.callTool({ name: "unity_ping", arguments: {} }));
    assert.equal(ping.ok, true);
    assert.equal(ping.port, reboundUnity.address().port);
    assert.equal(ping.path, "/ping");

    const reboundStatus = parseToolResult(await client.callTool({ name: "unity_connection_status", arguments: {} }));
    assert.equal(reboundStatus.status, "connected");
    assert.equal(reboundStatus.target.port, reboundUnity.address().port);
    assert.equal(fs.readFileSync(customConfig, "utf8"), originalConfig);
  } finally {
    await client?.close().catch(() => {});
    await transport?.close().catch(() => {});
    await stopServer(fakeUnity);
    await stopServer(reboundUnity);
    fs.rmSync(root, { recursive: true, force: true });
  }
});

test("queued requests can wait beyond eight seconds and uncertain mutations are never replayed", async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "mcp-queue-bridge-"));
  const project = path.join(root, "UnityProject");
  makeUnityProject(project);
  const identity = fixtureIdentity(project);
  const calls = new Map();
  const timers = new Set();
  const fakeUnity = http.createServer((request, response) => {
    const route = guardedRoute(request, response, identity);
    if (!route) return;
    request.resume();
    request.on("end", () => {
      const count = (calls.get(route) || 0) + 1;
      calls.set(route, count);
      if (route === "/gameobject/delete" || (route === "/scene/list" && count === 1)) {
        response.destroy();
        return;
      }
      const reply = () => {
        response.writeHead(200, { "Content-Type": "application/json" });
        response.end(JSON.stringify({ ok: true }));
      };
      if (route === "/gameobject/create") {
        const timer = setTimeout(() => { timers.delete(timer); reply(); }, 8500);
        timers.add(timer);
      } else reply();
    });
  });
  await new Promise(resolve => fakeUnity.listen(0, "127.0.0.1", resolve));
  writePresence(root, identity, fakeUnity.address().port);
  const transport = new StdioClientTransport({
    command: process.execPath,
    args: [serverEntry],
    cwd: root,
    stderr: "pipe",
    env: { ...process.env, HOME: root, USERPROFILE: root, UNITY_PROJECT_PATH: project },
  });
  const client = new Client({ name: "mcp-queue-tests", version: "1.0.0" });
  try {
    await client.connect(transport);
    const delayed = parseToolResult(await client.callTool({ name: "unity_create_gameobject", arguments: { name: "QueueFixture" } }));
    assert.equal(delayed.ok, true);
    assert.equal(calls.get("/gameobject/create"), 1, "a queued write must complete without timeout replay");

    const uncertain = parseToolResult(await client.callTool({ name: "unity_delete_gameobject", arguments: { name: "QueueFixture" } }));
    assert.equal(uncertain.code, "EXECUTION_OUTCOME_UNKNOWN");
    assert.equal(uncertain.retryable, false);
    assert.equal(calls.get("/gameobject/delete"), 1, "a connection loss after dispatch must not replay a mutation");

    const recoveredRead = parseToolResult(await client.callTool({ name: "unity_scene_list", arguments: {} }));
    assert.equal(recoveredRead.ok, true);
    assert.equal(calls.get("/scene/list"), 2, "safe reads retain bounded reconnect retries");
  } finally {
    for (const timer of timers) clearTimeout(timer);
    await client.close();
    await transport.close();
    fakeUnity.closeAllConnections();
    await stopServer(fakeUnity);
    fs.rmSync(root, { recursive: true, force: true });
  }
});

test("one registration routes two project clients independently and waits for the intended project", async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "mcp-two-projects-"));
  const a = path.join(root, "A");
  const b = path.join(root, "B");
  makeUnityProject(a);
  makeUnityProject(b);
  const identityA = fixtureIdentity(a, "unity-a");
  const identityB = fixtureIdentity(b, "unity-b", "b".repeat(32));
  const editorA = await startFakeUnity(identityA);
  const editorB = await startFakeUnity(identityB);
  let clientA;
  let clientB;
  let neutral;
  try {
    writePresence(root, identityB, editorB.address().port);
    const rootsA = [a];
    clientA = await openClient(root, root, { roots: rootsA });
    clientB = await openClient(root, b);
    neutral = await openClient(root, root);
    assert.equal((await clientA.call("unity_connection_status")).code, "NOT_FOUND");
    assert.equal((await neutral.call("unity_scene_list")).code, "AMBIGUOUS");
    assert.equal((await clientB.call("unity_scene_list")).port, editorB.address().port);
    assert.equal((await neutral.call("unity_connect", { target: b })).status, "connected");
    assert.equal((await neutral.call("unity_select_instance", { target: a })).code, "NOT_FOUND");
    assert.equal((await neutral.call("unity_scene_list")).code, "SELECTION_REQUIRED");

    // A presence record exists but points at B's listener. A must wait for a verified A.
    writePresence(root, identityA, editorB.address().port);
    const wrongPort = await clientA.call("unity_connection_status");
    assert.equal(wrongPort.tcpReachable, false);
    assert.equal(wrongPort.status, "unresponsive");
    const waiting = clientA.call("unity_scene_list");
    await new Promise(resolve => setTimeout(resolve, 250));
    writePresence(root, identityA, editorA.address().port);
    assert.equal((await waiting).port, editorA.address().port);

    rootsA.splice(0, 1, b);
    await clientA.client.sendRootsListChanged();
    assert.equal((await clientA.call("unity_scene_list")).code, "PROJECT_SCOPE_MISMATCH");
    rootsA.length = 0;
    await clientA.client.sendRootsListChanged();
    assert.equal((await clientA.call("unity_scene_list")).code, "ROOTS_UNAVAILABLE");
  } finally {
    await clientA?.client.close();
    await clientB?.client.close();
    await neutral?.client.close();
    await stopServer(editorA);
    await stopServer(editorB);
    fs.rmSync(root, { recursive: true, force: true });
  }
});

test("a cancelled Unity command cannot execute after delayed startup", async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "mcp-cancelled-request-"));
  const project = path.join(root, "Game");
  makeUnityProject(project);
  const identity = fixtureIdentity(project);
  const writes = [];
  const editor = http.createServer((request, response) => {
    const route = guardedRoute(request, response, identity);
    if (!route) return;
    request.resume();
    if (route === "/gameobject/create") writes.push(route);
    response.end(JSON.stringify({ ok: true }));
  });
  await new Promise(resolve => editor.listen(0, "127.0.0.1", resolve));
  let bridge;
  try {
    writePresence(root, identity, editor.address().port, { serverOn: false });
    bridge = await openClient(root, project);
    const abort = new AbortController();
    const cancelled = assert.rejects(bridge.call("unity_create_gameobject", { name: "MustNotExist" }, { signal: abort.signal }));
    const startRequest = path.join(project, "Library", "AIUnityMCPServer", "request-start");
    for (let i = 0; i < 30 && !fs.existsSync(startRequest); i++) await new Promise(resolve => setTimeout(resolve, 30));
    assert.equal(JSON.parse(fs.readFileSync(startRequest, "utf8")).explicitStart, false);
    abort.abort();
    await cancelled;
    writePresence(root, identity, editor.address().port);
    await new Promise(resolve => setTimeout(resolve, 500));
    assert.deepEqual(writes, []);
    assert.equal((await bridge.call("unity_scene_list")).ok, true);
  } finally {
    await bridge?.client.close();
    await stopServer(editor);
    fs.rmSync(root, { recursive: true, force: true });
  }
});
