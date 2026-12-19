import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { RootsListChangedNotificationSchema } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import fs from "fs";
import crypto from "node:crypto";
import path from "path";
import { fileURLToPath } from "url";
import {
  findUnityProjectRoot,
  hasValidPort,
  heartbeatStaleMilliseconds,
  instanceDirs,
  isExactProject,
  listInstances,
  resolveInstance,
} from "./registry.js";

// Unity allows 20 seconds to start queued work and 25 seconds to report its outcome.
const TIMEOUT_MS = 30000;
const MAX_RETRIES = 2;
const DEFAULT_CONNECT_TIMEOUT_SECONDS = 20;
const GUARDED_PREFIX = "/ai-unity-mcp/v1/";
const COMMANDS_PATH = path.join(path.dirname(fileURLToPath(import.meta.url)), "commands.json");

// An explicit allowlist fails closed for new commands and stateful read-like tools.
const RETRY_SAFE_PATHS = new Set([
  "/ping", "/compile-status", "/scene/list", "/scene/hierarchy", "/scene/count",
  "/asset/find", "/audit/textures", "/audit/unused", "/audit/empty-folders",
  "/console/read", "/console/logfile", "/console/logs", "/object/inspect",
  "/selection/get", "/script/read", "/diagnose/state", "/diagnose/deep",
  "/diagnose/fusion", "/perf/audit", "/perf/worst", "/code/refactor-audit",
  "/watch/get", "/event/log-get", "/asset/so-read", "/scene/raycast",
  "/scene/overlap", "/scene/navmesh-path", "/console/alert-get",
  "/diagnose/exceptions", "/git/status", "/tests/results", "/uitk/inspect",
  "/uitk/validate",
]);

let selectedTarget = null;
let selectionRevision = 0;
let selectingRevision = 0;
let clientRoots = null;
let hadClientUnityRoot = false;
let selectionError = null;
const connectionHistory = [];
const responseTarget = Symbol("Unity response target");

// Notifications are best effort; the Editor's owner event journal remains authoritative.
class ManagedOwnerNotifications {
  constructor(send) { this.send = send; this.groups = new Map(); this.warned = false; }
  warn() {
    if (!this.warned) console.error("[AI Unity MCP Server] Owner notifications unavailable; read unity_session events for durable closure history.");
    this.warned = true;
  }
  remember(response, request, target) {
    const id = response?.sessionId || request.sessionId;
    const capability = response?.capability || request.capability;
    if (response?.error || !id || !capability || !target?.projectPath) return false;
    const file = path.resolve(target.projectPath, "Library", "AIUnityMCPServer", "managed-sessions", "registry.json");
    let group = this.groups.get(file);
    const existing = group?.owners.get(id);
    const count = [...this.groups.values()].reduce((total, item) => total + item.owners.size, 0);
    if (!existing && count >= 16) { this.warn(); return false; }
    if (!group) {
      group = { file, owners: new Map(), reading: false, pending: false, failures: 0, closed: false };
      try {
        group.watcher = fs.watch(path.dirname(file), { persistent: false }, (_event, filename) => {
          if (filename == null || String(filename).toLowerCase() === path.basename(file).toLowerCase()) this.schedule(group);
        });
        group.watcher.on("error", () => { this.warn(); this.close(group); });
        this.groups.set(file, group);
      } catch { this.warn(); return false; }
    }
    if (existing?.timer) clearTimeout(existing.timer);
    const owner = existing || { id, cursor: 0 };
    owner.capability = capability;
    group.owners.set(id, owner);
    this.expire(group, owner, response.leaseUntilUnixMs || Date.now() + 1800000);
    this.schedule(group);
    return true;
  }
  expire(group, owner, leaseUntil) {
    clearTimeout(owner.timer);
    const milliseconds = Math.max(1000, Math.min(7350000, Number(leaseUntil) - Date.now() + 150000));
    owner.timer = setTimeout(() => this.remove(group, owner.id), milliseconds);
    owner.timer.unref();
  }
  schedule(group) {
    if (group.closed) return;
    clearTimeout(group.timer);
    group.timer = setTimeout(() => this.read(group), 25);
    group.timer.unref();
  }
  async read(group) {
    if (group.closed) return;
    if (group.reading) { group.pending = true; return; }
    group.reading = true;
    try {
      if ((await fs.promises.stat(group.file)).size > 8 * 1024 * 1024) throw new Error("Registry budget exceeded");
      const text = await fs.promises.readFile(group.file, "utf8");
      if (Buffer.byteLength(text) > 8 * 1024 * 1024) throw new Error("Registry budget exceeded");
      const registry = JSON.parse(text);
      if (registry.schemaVersion !== 1 || !Array.isArray(registry.sessions) || !Array.isArray(registry.runs)) throw new Error("Unsupported registry");
      group.failures = 0;
      for (const owner of [...group.owners.values()]) {
        if (group.closed || group.owners.get(owner.id) !== owner) break;
        const session = registry.sessions.find(item => item.id === owner.id);
        const hash = crypto.createHash("sha256").update(owner.capability).digest("hex");
        if (!session || !/^[0-9a-f]{64}$/.test(session.capabilityHash || "") ||
            !crypto.timingSafeEqual(Buffer.from(hash, "hex"), Buffer.from(session.capabilityHash, "hex"))) {
          this.remove(group, owner.id);
          continue;
        }
        this.expire(group, owner, session.leaseUntil);
        const events = (Array.isArray(session.events) ? session.events : []).slice(-128).filter(item => item.sequence > owner.cursor).sort((a, b) => a.sequence - b.sequence);
        for (const event of events) {
          owner.cursor = Math.max(owner.cursor, Number(event.sequence) || 0);
          if (event.type !== "player_closed") continue;
          const data = { type: "player_closed", sessionId: owner.id, owner: session.label, runId: event.runId, jobId: event.jobId,
            sequence: event.sequence, time: event.time, reason: event.reason };
          let deadline;
          try {
            await Promise.race([this.send({ level: "info", logger: "AIUnityMCPServer.sessions", data }),
              new Promise((_, reject) => { deadline = setTimeout(() => reject(new Error("Notification deadline")), 1000); deadline.unref(); })]);
          } catch { this.warn(); }
          finally { clearTimeout(deadline); }
        }
        if (["closed", "expired", "failed"].includes(session.state) &&
            !registry.runs.some(run => run.sessionId === owner.id && ["starting", "running", "closing"].includes(run.state))) this.remove(group, owner.id);
      }
    } catch {
      if (++group.failures <= 3) this.schedule(group);
      else this.warn();
    } finally {
      group.reading = false;
      if (group.pending) { group.pending = false; this.schedule(group); }
    }
  }
  remove(group, id) {
    const owner = group.owners.get(id);
    if (owner) { clearTimeout(owner.timer); owner.capability = ""; group.owners.delete(id); }
    if (!group.owners.size) this.close(group);
  }
  close(group) {
    group.closed = true;
    clearTimeout(group.timer);
    group.watcher?.close();
    for (const owner of group.owners.values()) { clearTimeout(owner.timer); owner.capability = ""; }
    group.owners.clear(); this.groups.delete(group.file);
  }
  closeAll() { for (const group of [...this.groups.values()]) this.close(group); }
}

const sleep = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));

function fixedPort() {
  if (!process.env.UNITY_MCP_PORT) return null;
  const port = Number(process.env.UNITY_MCP_PORT);
  return Number.isInteger(port) && port > 0 && port <= 65535 ? port : Number.NaN;
}

function targetIdentity(instance) {
  return {
    instanceId: instance.instanceId || "",
    pid: instance.pid || 0,
    port: instance.port || 0,
    label: instance.label || "",
    projectPath: instance.projectPath || "",
  };
}

function connectionError(code, error, action, details = {}) {
  return { code, error, action, ...details };
}

function selectionChanged(revision) {
  return revision !== selectionRevision;
}

function changedSelection() {
  return connectionError("TARGET_CHANGED", "The Unity project scope changed while this request was waiting.",
    "Check unity_connection_status before issuing another command.");
}

function cancelledConnection() {
  return connectionError("CANCELLED", "The client cancelled the request before it reached Unity.",
    "Retry the operation if you still need it.");
}

function discoverClientRoots() {
  if (!server.server.getClientCapabilities()?.roots) return Promise.resolve([]);
  if (clientRoots) return clientRoots;

  const request = server.server.listRoots(undefined, { timeout: 1200 }).then(({ roots }) => {
    const projects = [];
    for (const root of roots) {
      let directory;
      try {
        directory = fileURLToPath(root.uri);
      } catch {
        continue;
      }
      const project = findUnityProjectRoot(directory);
      if (project && !projects.some(existing => isExactProject(existing, project))) projects.push(project);
    }
    return projects;
  });
  clientRoots = request;
  request.catch(() => { if (clientRoots === request) clientRoots = null; });
  return request;
}

async function projectContext(revision) {
  const configuredPort = fixedPort();
  const pin = process.env.UNITY_PROJECT_PATH?.trim();
  if (Number.isNaN(configuredPort) || (pin && (!path.isAbsolute(pin) || !isExactProject(pin, findUnityProjectRoot(pin))))) {
    return { error: connectionError("INVALID_CONFIG",
      "UNITY_MCP_PORT must be a valid TCP port and UNITY_PROJECT_PATH must be the absolute root of a Unity project when configured.",
      "Fix or remove the configured override, then restart the MCP client session.") };
  }

  let roots;
  try {
    roots = await discoverClientRoots();
  } catch {
    return { error: connectionError("ROOTS_UNAVAILABLE", "The MCP client did not supply its project roots.",
      "Retry unity_connection_status when the client workspace is available.") };
  }
  if (selectionChanged(revision)) return { error: changedSelection() };
  if (!roots.length && hadClientUnityRoot) {
    return { error: connectionError("ROOTS_UNAVAILABLE", "The client no longer supplies a Unity project root.",
      "Open a client session from the intended Unity project before issuing a command.") };
  }
  if (roots.length) hadClientUnityRoot = true;

  const cwdRoot = findUnityProjectRoot(process.cwd());
  if (pin && ((cwdRoot && !isExactProject(pin, cwdRoot)) || (roots.length && !roots.some(root => isExactProject(root, pin))))) {
    return { error: connectionError("PROJECT_SCOPE_MISMATCH", "UNITY_PROJECT_PATH conflicts with this client's Unity workspace.",
      "Remove the shared UNITY_PROJECT_PATH override or open a client session for the pinned project.") };
  }
  if (!pin && roots.length > 1) {
    return { error: connectionError("AMBIGUOUS", "The MCP client has more than one Unity project root.",
      "Open a client session scoped to one Unity project.", { projectRoots: roots }) };
  }
  if (!pin && roots[0] && cwdRoot && !isExactProject(roots[0], cwdRoot)) {
    return { error: connectionError("PROJECT_SCOPE_MISMATCH", "The MCP client root and the Node working directory identify different Unity projects.",
      "Open a client session with a single matching Unity workspace.") };
  }
  const preferredRoot = pin ? path.resolve(pin) : roots[0] ?? cwdRoot;
  return { preferredRoot, configuredPort, revision };
}

function resolveTarget(context, { target, selected } = {}) {
  const explicitRoot = target && path.isAbsolute(target) && isExactProject(target, findUnityProjectRoot(target)) ? target : null;
  const discoveryRoot = context.preferredRoot ?? selected?.projectPath ?? explicitRoot;
  const instances = listInstances(discoveryRoot);
  const resolved = resolveInstance(instances, { target, selected, preferredRoot: context.preferredRoot });
  if (resolved.instance && context.configuredPort && resolved.instance.port !== context.configuredPort) {
    return { instances, error: connectionError("PORT_CONFLICT",
      "UNITY_MCP_PORT disagrees with the port advertised by the intended Unity Editor.",
      "Remove the fixed port override to let the bridge follow that Editor's registered port.") };
  }
  return { ...resolved, instances };
}

async function fetchUnity(instance, request) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), request.timeoutMs);
  try {
    const response = await fetch("http://127.0.0.1:" + instance.port + request.path, {
      method: "POST",
      redirect: "error",
      headers: {
        "Content-Type": "application/json",
        ...(Number.isFinite(request.latencyMs) ? { "X-AI-Unity-MCP-Probe-Ms": String(request.latencyMs) } : {}),
      },
      body: JSON.stringify(request.body),
      signal: controller.signal,
    });
    const body = await response.text();
    return { status: response.status, listenerId: response.headers.get("X-AI-Unity-MCP-Listener"), body: JSON.parse(body) };
  } finally {
    clearTimeout(timer);
  }
}

function hasListenerIdentity(instance) {
  return instance.schemaVersion >= 3 && typeof instance.instanceId === "string" && !!instance.instanceId
    && typeof instance.listenerId === "string" && /^[0-9a-f]{32}$/.test(instance.listenerId);
}

function loadCommands() {
  try {
    let text = fs.readFileSync(COMMANDS_PATH, "utf8");
    if (text.charCodeAt(0) === 0xFEFF) text = text.slice(1);
    return JSON.parse(text).commands || [];
  } catch (error) {
    console.error(`[AI Unity MCP Server] Could not load commands.json: ${error.message}`);
    return [];
  }
}

function toZodShape(parameters) {
  const shape = {};
  for (const [key, parameter] of Object.entries(parameters || {})) {
    let schema;
    switch (parameter.type) {
      case "number": schema = z.number(); break;
      case "integer": schema = z.number().int(); break;
      case "boolean": schema = z.boolean(); break;
      case "enum": schema = z.enum(parameter.values); break;
      case "number[]": schema = z.array(z.number()); break;
      case "object[]": schema = z.array(z.record(z.any())); break;
      default: schema = z.string();
    }
    if (Object.prototype.hasOwnProperty.call(parameter, "min")) schema = schema.min(parameter.min);
    if (Object.prototype.hasOwnProperty.call(parameter, "max")) schema = schema.max(parameter.max);
    if (Object.prototype.hasOwnProperty.call(parameter, "minItems")) schema = schema.min(parameter.minItems);
    if (Object.prototype.hasOwnProperty.call(parameter, "maxItems")) schema = schema.max(parameter.maxItems);
    if (parameter.desc) schema = schema.describe(parameter.desc);
    if (Object.prototype.hasOwnProperty.call(parameter, "default")) schema = schema.optional().default(parameter.default);
    else if (parameter.opt) schema = schema.optional();
    shape[key] = schema;
  }
  return shape;
}

function publicInstance(instance) {
  return {
    schemaVersion: instance.schemaVersion,
    instanceId: instance.instanceId || undefined,
    label: instance.label,
    project: instance.project,
    projectPath: instance.projectPath,
    pid: instance.pid,
    port: instance.port,
    serverOn: !!instance.serverOn,
    stale: !!instance.stale,
    heartbeatAgeMs: Number.isFinite(instance.heartbeatAgeMs) ? Math.round(instance.heartbeatAgeMs) : undefined,
    packageVersion: instance.packageVersion,
    editorPhase: instance.editorPhase,
    manualStop: !!instance.manualStop,
  };
}

function textResult(value) {
  return { content: [{ type: "text", text: JSON.stringify(value, null, 2) }] };
}

async function probe(instance, timeoutMs = 1200) {
  if (!hasListenerIdentity(instance) || !hasValidPort(instance)) {
    return { reachable: false, error: "Presence does not identify a live guarded TCP listener." };
  }
  const started = performance.now();
  try {
    const response = await fetchUnity(instance, { path: GUARDED_PREFIX + "health", body: {}, timeoutMs });
    const health = response.body;
    const verified = response.status === 200 && response.listenerId === instance.listenerId
      && health?.status === "ok" && health.transportProtocol === 1 && health.listenerId === instance.listenerId
      && health.pid === instance.pid && health.instanceId === instance.instanceId
      && typeof health.projectPath === "string" && isExactProject(health.projectPath, instance.projectPath)
      && typeof health.writeCommandsAllowed === "boolean";
    if (!verified) return { reachable: false, error: "TCP listener identity or project path could not be confirmed." };
    return {
      reachable: true, latencyMs: Math.round(performance.now() - started),
      editorPhase: health.editorPhase, heartbeatUnixMs: health.heartbeatUnixMs,
      writeCommandsAllowed: health.writeCommandsAllowed, version: health.version,
    };
  } catch (error) {
    return { reachable: false, error: error.name === "AbortError" ? "TCP health probe timed out." : "TCP health probe failed." };
  }
}

function describeConnection(instance, health) {
  const heartbeatAgeMs = Number.isFinite(health?.heartbeatUnixMs)
    ? Math.max(0, Date.now() - health.heartbeatUnixMs)
    : instance.heartbeatAgeMs;
  if (instance.manualStop && !instance.serverOn) return "stopped";
  if (heartbeatAgeMs > heartbeatStaleMilliseconds()) return "unresponsive";
  const phase = health?.editorPhase ?? instance.editorPhase;
  if (["compiling", "importing", "reloading"].includes(phase)) return phase;
  if (health?.reachable) return "connected";
  return instance.serverOn ? "unresponsive" : "offline";
}

function recordConnectionState(instance, status, reason) {
  if (!instance) return;
  const last = connectionHistory.at(-1);
  if (last?.projectPath === instance.projectPath && last.status === status && last.reason === reason) return;
  connectionHistory.push({ at: new Date().toISOString(), projectPath: instance.projectPath, status, reason });
  if (connectionHistory.length > 24) connectionHistory.shift();
}

function writeStartRequest(instance, explicitStart, expiresAtUnixMs) {
  const directory = path.join(instance.projectPath, "Library", "AIUnityMCPServer");
  const pending = path.join(directory, "request-start." + crypto.randomUUID() + ".tmp");
  try {
    fs.mkdirSync(directory, { recursive: true });
    fs.writeFileSync(pending, JSON.stringify({
      pid: instance.pid, instanceId: instance.instanceId, expiresAtUnixMs,
      explicitStart, preserveWritePreference: true,
    }), { flag: "wx" });
    fs.renameSync(pending, path.join(directory, "request-start"));
    return null;
  } catch (error) {
    try {
      fs.rmSync(pending, { force: true });
    } catch (cleanupError) {
      console.error("[AI Unity MCP Server] Could not remove temporary start request: " + cleanupError.code);
    }
    return connectionError("START_REQUEST_FAILED", "Could not request Unity TCP startup (" + (error.code ?? "I/O error") + ").",
      "Start the server from AI Unity MCP Server → Server → Start in the intended Editor.");
  }
}

async function waitForUnity(context, { target, selected, deadline, signal, explicitStart = false, allowBusy = false, adaptTimeout = false }) {
  const exactTarget = target && path.isAbsolute(target) ? target : null;
  const canWaitForDiscovery = !!(selected || context.preferredRoot || exactTarget);
  const startAttempts = new Map();
  let lastFailure;
  let lastInstance;
  let pinned = selected;
  let startRequested = false;

  while (performance.now() < deadline) {
    if (signal?.aborted) return { error: cancelledConnection() };
    if (selectionChanged(context.revision)) return { error: changedSelection() };
    const resolved = resolveTarget(context, pinned ? { selected: pinned } : { target });
    if (resolved.error) {
      lastFailure = resolved.error;
      const knownEditor = lastFailure.code === "NOT_FOUND" || lastFailure.code === "SELECTED_NOT_FOUND";
      if (!knownEditor || !(pinned || canWaitForDiscovery)) return { error: lastFailure };
      recordConnectionState(lastInstance ?? pinned, "offline", lastFailure.code);
    } else {
      const instance = resolved.instance;
      lastInstance = instance;
      if (instance.schemaVersion < 3 || !instance.instanceId) {
        return { error: connectionError("UPGRADE_REQUIRED", "The target Editor does not advertise guarded TCP support.",
          "Install AI Unity MCP Server 2.3.0 or newer in this Unity project.") };
      }
      pinned ??= targetIdentity(instance);
      const health = instance.serverOn
        ? await probe(instance, Math.max(1, Math.min(1200, deadline - performance.now())))
        : null;
      if (signal?.aborted) return { error: cancelledConnection() };
      if (selectionChanged(context.revision)) return { error: changedSelection() };
      const status = describeConnection(instance, health);
      recordConnectionState(instance, status, health?.error);
      if (adaptTimeout && ["compiling", "importing", "reloading"].includes(status)) {
        deadline += 5000;
        adaptTimeout = false;
      }
      if (health?.reachable && (allowBusy || status === "connected")) {
        return { instance, health, status, source: resolved.source, startRequested, pinned };
      }
      if (status === "stopped" && !explicitStart) {
        return { error: connectionError("SERVER_STOPPED", "The target TCP listener was explicitly stopped.",
          "Use unity_connect or the Editor's Start command to enable it again.") };
      }
      const attempt = startAttempts.get(instance.pid) ?? { count: 0, retryAt: 0 };
      if (!instance.serverOn && ["offline", "stopped"].includes(status) && attempt.count < 3 && performance.now() >= attempt.retryAt) {
        const error = writeStartRequest(instance, explicitStart, Date.now() + Math.ceil(deadline - performance.now()));
        if (error) return { error };
        startAttempts.set(instance.pid, { count: attempt.count + 1, retryAt: performance.now() + (2000 * (attempt.count + 1)) });
        startRequested = true;
        recordConnectionState(instance, "reconnecting", explicitStart ? "Client requested startup" : "Automatic TCP recovery");
      }
      lastFailure = connectionError("CONNECT_TIMEOUT", "Unity was " + status + " during the connection attempt.",
        "Use unity_connection_status to check the intended Editor.", { status });
    }

    const remaining = deadline - performance.now();
    if (remaining > 0) await sleep(Math.min(350, remaining));
  }

  return {
    pinned: pinned ?? (exactTarget ? { projectPath: exactTarget } : null),
    error: {
      ...lastFailure, code: "CONNECT_TIMEOUT",
      error: lastFailure?.error ?? "The intended Unity Editor did not become ready before the connection timeout.",
      lastDiscoveryCode: lastFailure?.code,
      target: lastInstance ? publicInstance(lastInstance) : undefined,
    },
  };
}

async function callUnity(requestPath, body = {}, options = {}, signal) {
  if (signal?.aborted) return cancelledConnection();
  if (selectingRevision) return changedSelection();
  if (selectionError) return selectionError;
  const revision = selectionRevision;
  const selected = selectedTarget;
  const context = await projectContext(revision);
  if (context.error) return context.error;

  const deadline = performance.now() + DEFAULT_CONNECT_TIMEOUT_SECONDS * 1000;
  const retrySafe = RETRY_SAFE_PATHS.has(requestPath);
  const maxAttempts = retrySafe ? options.maxRetries ?? MAX_RETRIES : 1;
  let pinned = selected;
  for (let attempt = 0; attempt < maxAttempts; attempt++) {
    const result = await waitForUnity(context, { selected: pinned, deadline, signal, allowBusy: requestPath === "/ping", adaptTimeout: true });
    if (result.error) return result.error;
    if (signal?.aborted) return cancelledConnection();
    if (selectionChanged(revision)) return changedSelection();
    const { instance, health } = result;
    pinned = result.pinned;
    selectedTarget ??= pinned;
    let transportCode;
    try {
      const response = await fetchUnity(instance, {
        path: GUARDED_PREFIX + instance.listenerId + requestPath, body, latencyMs: health.latencyMs,
        timeoutMs: options.timeoutMs ?? TIMEOUT_MS,
      });
      if (response.listenerId !== instance.listenerId) {
        transportCode = "TARGET_MISMATCH";
      } else {
        const value = response.body;
        if (value && typeof value === "object") Object.defineProperty(value, responseTarget, { value: targetIdentity(instance) });
        return value;
      }
    } catch (error) {
      transportCode = error.name === "AbortError" ? "TIMEOUT" : "CONNECTION_FAILED";
    }
    recordConnectionState(instance, "interrupted", transportCode);
    if (!retrySafe) {
      return connectionError("EXECUTION_OUTCOME_UNKNOWN", "Unity did not return a verified reply to the command.",
        "Inspect the intended Unity Editor before retrying. The bridge did not replay this command.",
        { retryable: false, transportCode, lastTarget: publicInstance(instance) });
    }
    if (attempt + 1 === maxAttempts || performance.now() >= deadline) {
      return connectionError(transportCode, "Unity did not return a verified reply after the available attempts.",
        "Check unity_connection_status and retry when the intended Editor is ready.");
    }
  }
}

async function connectToUnity(target, timeoutSeconds, selectOnly = false, signal) {
  if (signal?.aborted) return cancelledConnection();
  const revision = ++selectionRevision;
  selectingRevision = revision;
  const previousSelection = selectedTarget;
  if (target) {
    selectedTarget = null;
    selectionError = connectionError("SELECTION_REQUIRED", "The requested Unity target has not been confirmed.",
      "Use unity_connect to confirm the intended Unity target before issuing commands.");
  }
  const deadline = performance.now() + (timeoutSeconds ?? DEFAULT_CONNECT_TIMEOUT_SECONDS) * 1000;
  try {
    const context = await projectContext(revision);
    if (context.error) return context.error;
    const selected = target ? null : previousSelection;

    if (selectOnly) {
      const resolved = resolveTarget(context, { target, selected });
      if (resolved.error) return resolved.error;
      const health = resolved.instance.serverOn ? await probe(resolved.instance) : null;
      if (signal?.aborted) return cancelledConnection();
      if (selectionChanged(revision)) return changedSelection();
      if (!health?.reachable) return connectionError("NOT_CONNECTED", "The selected Unity TCP listener could not be verified.",
        "Use unity_connect to start or reconnect the intended Editor.");
      selectedTarget = targetIdentity(resolved.instance);
      selectionError = null;
      return { selected: publicInstance(resolved.instance), source: resolved.source, writeCommandsAllowed: health.writeCommandsAllowed };
    }

    const result = await waitForUnity(context, {
      target, selected, deadline, signal, explicitStart: true, allowBusy: true, adaptTimeout: timeoutSeconds == null,
    });
    if (signal?.aborted) return cancelledConnection();
    if (result.error) {
      if (!selectionChanged(revision) && target && result.pinned) {
        selectedTarget = result.pinned;
        selectionError = null;
      }
      return result.error;
    }
    if (selectionChanged(revision)) return changedSelection();
    selectedTarget = result.pinned;
    selectionError = null;
    return {
      status: result.status, target: publicInstance(result.instance), source: result.source,
      tcpReachable: true, writeCommandsAllowed: result.health.writeCommandsAllowed,
      writeGate: result.health.writeCommandsAllowed ? "ON" : "OFF",
      latencyMs: result.health.latencyMs, startRequested: result.startRequested,
    };
  } finally {
    if (selectingRevision === revision) selectingRevision = 0;
  }
}


const server = new McpServer({
  name: "AIUnityMCPServer",
  version: "2.4.0",
}, {
  capabilities: { logging: {} },
  instructions: "For gameplay, playtest, or run-game requests (including 'run Unity'), default to an owned managed session. Shared Main Play Mode requires an explicit user request. Connect/Ping never creates a session, build, or Player. Never silently fall back to Main. Managed private testing sessions are enabled in ordinary interactive Windows Editors on the exact qualified Unity version 6000.0.75f1; other versions fail closed, including 6000.5.10f1 which has not been requalified. Normal batch build workers remain inert; automated supervisors require -aiMcpManagedSupervisor. Managed code changes require a queued private build and Player restart; never promise instant hot reload or automatic source integration into main. Publishing private edits to Main requires explicit user intent: integration_plan, poll integration_status with planId, review conflicts and unsupported scopes, then integration_apply with the exact planHash and stable requestId while writes are ON. Poll the returned operationId through sourceApplied and compile result; compile_failed retains applied source and diagnostics. Closing never publishes. Other sessions stay pinned until explicit pristine-source refresh_from_main and rebuild/restart. Semantic input requires a game adapter; isolated saves require opt-in use of the per-run save directory. Use unity_connection_status when connection state is unknown. Use unity_connect for one-call discovery, startup with saved project write permission, selection, and health verification. If a result has code AMBIGUOUS, never guess: show the candidates and ask for an instanceId, pid, port, or full projectPath. Remote and automatic starts preserve this project's explicitly saved Allow Write Commands setting; projects without an opt-in stay OFF. Only a local user choice can grant permission. For gameplay/testing run requests, including plain 'run Unity', default to the caller-owned managed private flow: resume an existing owned unity_session using its saved capability or register one, wait for its private workspace, edit only that workspace, queue unity_player_build and poll status, then unity_player start. Preserve the returned owner capability and session/run IDs; never infer chat identity from a label. Use shared Main Editor play_control only when the user explicitly requests Main Editor Play Mode. If the managed Unity version, build, companion or game adapter is unavailable, report the limitation; never silently fall back to shared Main Play Mode. Connecting, discovery, health checks and PING alone must not register a session, build or create a Player; begin that workflow only for an actual gameplay/testing run request. These instructions guide this connector's AI tool choice; they do not implement a natural-language parser or intercept commands sent directly to other MCP servers.",
});
const ownerNotifications = new ManagedOwnerNotifications(params => server.sendLoggingMessage(params));
server.server.setNotificationHandler(RootsListChangedNotificationSchema, () => {
  clientRoots = null;
  selectionRevision++;
});
const previousClose = server.server.onclose;
server.server.onclose = () => { ownerNotifications.closeAll(); previousClose?.(); };
process.once("exit", () => ownerNotifications.closeAll());
process.stdin.once("end", () => ownerNotifications.closeAll());

server.tool("unity_list_instances", "List Unity Editors, their exact project paths, and the active target for this MCP session.", {}, async () => {
  const revision = selectionRevision;
  const selected = selectedTarget;
  const context = await projectContext(revision);
  const resolved = context.error || selectionError ? null : resolveTarget(context, { selected });
  const instances = resolved?.instances ?? listInstances(context.preferredRoot);
  const active = resolved?.instance;
  const output = instances.map(instance => ({
    ...publicInstance(instance),
    active: !!active && active.instanceId === instance.instanceId && isExactProject(active.projectPath, instance.projectPath),
  }));
  if (output.length) return textResult(output);
  return textResult({
    instances: [],
    note: "No Unity Editor with AI Unity MCP Server is discoverable.",
    action: "Open the intended Unity project and let it finish loading.",
    debug: { searched: instanceDirs(context.preferredRoot), preferredProject: context.preferredRoot, cwd: process.cwd() },
  });
});

server.tool("unity_connection_status", "Diagnose Unity MCP discovery and connectivity without starting a listener or modifying configuration.", {}, async () => {
  const revision = selectionRevision;
  const selected = selectedTarget;
  const context = await projectContext(revision);
  const resolved = context.error ? context : resolveTarget(context, { selected });
  const failure = context.error ?? selectionError ?? resolved.error;
  if (failure) {
    return textResult({
      status: failure.code === "AMBIGUOUS" ? "ambiguous" : "offline",
      ...failure, preferredProject: context.preferredRoot, discoveredCount: resolved.instances?.length ?? 0,
    });
  }

  const { instance } = resolved;
  const health = instance.serverOn ? await probe(instance) : null;
  if (selectionChanged(revision)) return textResult({ status: "offline", ...changedSelection() });
  const status = describeConnection(instance, health);
  const incompatible = instance.schemaVersion < 3 || !instance.instanceId;
  recordConnectionState(instance, status, health?.error);
  return textResult({
    status, target: publicInstance(instance), source: resolved.source, tcpReachable: !!health?.reachable,
    ...(incompatible ? { code: "UPGRADE_REQUIRED" } : {}),
    preferredProject: context.preferredRoot, discoveredCount: resolved.instances.length,
    writeCommandsAllowed: health?.writeCommandsAllowed, probe: health,
    recentEvents: connectionHistory.filter(event => isExactProject(event.projectPath, instance.projectPath)),
    action: incompatible ? "Upgrade the Unity Editor package to 2.3.0 or newer."
      : status === "connected" ? "Ready." : "Wait for the intended Unity Editor or use unity_connect to start its listener.",
  });
});

server.tool("unity_connect", "Connect to the intended Unity Editor, preserving its saved write permission and verifying its TCP identity. A scoped client cannot target another project.", {
  target: z.string().max(4096).optional().describe("Optional exact instanceId, pid, port, label, project name, or full projectPath"),
  timeoutSeconds: z.number().min(1).max(30).optional(),
}, async ({ target, timeoutSeconds }, extra) => textResult(await connectToUnity(target?.trim(), timeoutSeconds, false, extra.signal)));

server.tool("unity_select_instance", "Select a verified online Unity Editor for subsequent Unity commands. Prefer unity_connect.", {
  target: z.string().max(4096).describe("Exact instanceId, pid, port, label, project name, or full projectPath"),
}, async ({ target }, extra) => textResult(await connectToUnity(target.trim(), 3, true, extra.signal)));

server.tool("unity_start_instance", "Start and select a Unity Editor using its saved project write permission. Equivalent to unity_connect with a target.", {
  target: z.string().max(4096).describe("Exact instanceId, pid, port, label, project name, or full projectPath"),
}, async ({ target }, extra) => textResult(await connectToUnity(target.trim(), undefined, false, extra.signal)));


const commands = loadCommands();
for (const command of commands) {
  const options = { timeoutMs: command.timeoutMs, maxRetries: command.noRetry ? 1 : undefined };
  server.tool(command.tool, command.description, toZodShape(command.params), async (args, extra) => {
    const response = await callUnity(command.path, args || {}, options, extra.signal);
    if (command.command === "managed_session" && ownerNotifications.remember(response, args || {}, response?.[responseTarget]))
      response.notificationDelivery = "Best-effort owner-only MCP notifications/message for player_closed; poll events for durable history. AI wake-up depends on the client.";
    const screenshotPath = command.command === "capture_screenshot"
      ? response?.screenshot
      : command.command === "uitk_playtest" && response?.status === "done"
        ? response?.evidence?.screenshot
        : command.command === "managed_player" && response?.command?.state === "done"
          ? response.command.screenshot
          : null;
    if (screenshotPath && !response.error) {
      try {
        const png = fs.readFileSync(screenshotPath);
        const metadata = command.command === "capture_screenshot"
          ? {
              screenshot: response.screenshot,
              view: response.view,
              mode: response.mode,
              size: response.size,
              bytes: response.bytes,
            }
          : response;
        return { content: [
          { type: "text", text: JSON.stringify(metadata, null, 2) },
          { type: "image", data: png.toString("base64"), mimeType: "image/png" },
        ] };
      } catch (error) {
        return textResult({ ...response, imageReadError: error.message });
      }
    }
    return textResult(response);
  });
}
console.error(`[AI Unity MCP Server] registered ${commands.length} Unity tools from manifest + 5 connection tools`);

const transport = new StdioServerTransport();
await server.connect(transport);
