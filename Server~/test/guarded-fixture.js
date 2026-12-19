import fs from "node:fs";
import path from "node:path";

export function makeUnityProject(project) {
  fs.mkdirSync(path.join(project, "Assets"), { recursive: true });
  fs.mkdirSync(path.join(project, "ProjectSettings"), { recursive: true });
  fs.writeFileSync(path.join(project, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.75f1\n");
}

export function fixtureIdentity(project, instanceId = "unity-fixture", listenerId = "a".repeat(32)) {
  return { projectPath: project, instanceId, listenerId, pid: process.pid };
}

export function writePresence(home, identity, port, fields = {}) {
  const registry = path.join(home, ".AIUnityMCPServer", "instances");
  fs.mkdirSync(registry, { recursive: true });
  const file = path.join(registry, identity.instanceId + ".json");
  fs.writeFileSync(file, JSON.stringify({
    schemaVersion: 3, processKind: "editor", label: "Main", serverOn: true,
    editorPhase: "ready", heartbeatUnixMs: Date.now(), port, ...identity, ...fields,
  }));
  return file;
}

export function guardedRoute(request, response, identity, healthOptions = {}) {
  const prefix = "/ai-unity-mcp/v1/";
  const header = "X-AI-Unity-MCP-Listener";
  if (request.url === prefix + "health") {
    request.resume();
    response.writeHead(200, { [header]: identity.listenerId, "Content-Type": "application/json" });
    response.end(JSON.stringify({
      status: "ok", transportProtocol: 1, version: "2.3.0", editorPhase: "ready",
      writeCommandsAllowed: false, heartbeatUnixMs: Date.now(), ...identity, ...healthOptions,
    }));
    return null;
  }
  const expected = prefix + identity.listenerId + "/";
  if (!request.url.startsWith(expected)) {
    request.resume();
    response.writeHead(409, { "Content-Type": "application/json" });
    response.end(JSON.stringify({ code: "TARGET_MISMATCH", error: "Wrong listener" }));
    return null;
  }
  response.setHeader(header, identity.listenerId);
  return request.url.slice(expected.length - 1);
}
