using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace AIUnityMCPServer
{
    [InitializeOnLoad]
    public static class MCPServer
    {
        const int BASE_PORT = 23457;
        const int PORT_RANGE = 10;
        const int PRESENCE_SCHEMA_VERSION = 3;
        const string GuardedPrefix = "/ai-unity-mcp/v1/";
        const string HealthRoute = GuardedPrefix + "health";
        const string TargetHeader = "X-AI-Unity-MCP-Listener";
        const string ProbeLatencyHeader = "X-AI-Unity-MCP-Probe-Ms";
        const int ConnectionHistoryLimit = 32;
        const double HEARTBEAT_INTERVAL = 2.0;
        const double REGISTRY_SWEEP_INTERVAL = 30.0;
        const double PRESENCE_WARNING_INTERVAL = 30.0;
        const int PRESENCE_WRITE_ATTEMPTS = 3;
        const int PRESENCE_RETRY_DELAY_MS = 5;
        enum PresenceServerState { Offline, Online }
        static int _port;

        static TcpListener _listener;
        static Thread _thread;
        static volatile bool _running;
        static volatile ListenerIdentity _listenerIdentity;
        static volatile bool _listenerFaulted;
        static string _editorPhase = "initializing";
        static bool _compiling;
        static bool _reloading;
        static long _lastBridgeContactUnixMs;
        static long _lastHeartbeatUnixMs;
        static int _lastProbeLatencyMs = -1;
        static readonly List<string> _connectionHistory = new List<string>();

        sealed class ListenerIdentity
        {
            public readonly string InstanceId;
            public readonly string ProjectPath;
            public readonly string ListenerId;
            public readonly string Version;
            public readonly int Pid;

            public ListenerIdentity(string instanceId, string projectPath, string version, int pid)
            {
                InstanceId = instanceId;
                ProjectPath = projectPath;
                ListenerId = Guid.NewGuid().ToString("N");
                Version = version;
                Pid = pid;
            }
        }

        static string _label;        // "Main" / "Clone 0" / "Clone 1"
        static string _instanceId;
        static long _startedAtUnixMs;
        static double _lastHeartbeat;
        static double _lastRegistrySweep;
        static readonly Dictionary<string, double> _lastPresenceWarningByDirectory = new Dictionary<string, double>();
        public static string Label => _label ?? (_label = DetectLabel());
        public static string InstanceId => _instanceId ?? (_instanceId = CreateStableInstanceId());
        public static int Port => _port;

        static string DetectLabel()
        {
            try
            {
                // Application.dataPath = ".../<ProjectName>[_clone_N]/Assets"
                string proj = Directory.GetParent(Application.dataPath)?.Name ?? "";
                var m = System.Text.RegularExpressions.Regex.Match(proj, @"_clone_(\d+)$");
                if (m.Success) return $"Clone {m.Groups[1].Value}";
                var t = FindType("ParrelSync.ClonesManager");
                var mi = t?.GetMethod("IsClone", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (mi != null && mi.Invoke(null, null) is bool b && b) return "Clone";
                return "Main";
            }
            catch { return "Main"; }
        }

        static int CloneIndex()
        {
            var m = System.Text.RegularExpressions.Regex.Match(Label, @"(\d+)");
            return m.Success ? int.Parse(m.Value) + 1 : 0;   // Main=0 → 23457, Clone 0=1 → 23458
        }

        static string CreateStableInstanceId()
        {
            string projectPath = ToForwardSlashes(ProjectRoot()).TrimEnd('/');
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                projectPath = projectPath.ToLowerInvariant();
            }

            return "unity-" + Hash128.Compute(projectPath).ToString();
        }

        static long UnixMillisecondsNow() =>
            (DateTime.UtcNow.Ticks - 621355968000000000L) / TimeSpan.TicksPerMillisecond;

        static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var type = asm.GetType(fullName);
                    if (type != null)
                    {
                        return type;
                    }
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"[AI Unity MCP Server] Inspect assembly '{asm.FullName}' failed: {exception.Message}");
                }
            }
            return null;
        }

        static bool WasRunning
        {
            get => SessionState.GetBool("AIUnityMCPServer_WasRunning", false);
            set => SessionState.SetBool("AIUnityMCPServer_WasRunning", value);
        }

        static bool AutoStartEnabled
        {
            get => EditorPrefs.GetBool("AIUnityMCPServer_AutoStart", false);
            set => EditorPrefs.SetBool("AIUnityMCPServer_AutoStart", value);
        }

        static MCPServer()
        {
            if (ShouldSkipCurrentProcess())
            {
                return;
            }

            _startedAtUnixMs = UnixMillisecondsNow();
            MCPHandlers.LoadLog();
            LoadConnectionHistory();
            RecordConnectionEvent("Editor initialized");

            EditorApplication.delayCall += EnsureMcpJson;
            CompilationPipeline.compilationStarted += _ => SetCompilation(true);
            CompilationPipeline.compilationFinished += _ => SetCompilation(false);

            StartHeartbeat();

            if (WasRunning)
                Start();
            else if (AutoStartEnabled && !ManuallyStopped)
                Start();
            else
            {
                WriteOfflinePresence();
                StartWatching();
            }

            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                _reloading = true;
                UpdateEditorPhase();
                RecordConnectionEvent("Assembly reload started");
                MCPHandlers.SaveLog();
                StopHeartbeat();
                StopInternal();
            };
            EditorApplication.quitting += () =>
            {
                RecordConnectionEvent("Editor quitting");
                MCPHandlers.SaveLog();
                StopHeartbeat();
                StopInternal();
                RemovePresence();
            };
        }

        static bool ShouldSkipCurrentProcess() =>
            Application.isBatchMode || AssetDatabase.IsAssetImportWorkerProcess();

        public static bool IsRunning => _running;
        public static bool IsAutoStartEnabled => AutoStartEnabled;
        static bool ManuallyStopped
        {
            get => SessionState.GetBool("AIUnityMCPServer_ManuallyStopped", false);
            set => SessionState.SetBool("AIUnityMCPServer_ManuallyStopped", value);
        }

        internal static string EditorPhase => Volatile.Read(ref _editorPhase);
        internal static long LastBridgeContactUnixMs => Interlocked.Read(ref _lastBridgeContactUnixMs);
        internal static long LastHeartbeatUnixMs => Interlocked.Read(ref _lastHeartbeatUnixMs);
        internal static int LastProbeLatencyMs => Volatile.Read(ref _lastProbeLatencyMs);
        internal static int ReconnectCount => SessionState.GetInt("AIUnityMCPServer_ReconnectCount", 0);
        internal static string[] ConnectionHistory => _connectionHistory.ToArray();

        static string ConnectionHistoryPath() =>
            Path.Combine(ProjectRoot(), "Library", "AIUnityMCPServer", "connection-history.json");

        static void LoadConnectionHistory()
        {
            try
            {
                string path = ConnectionHistoryPath();
                if (!File.Exists(path) || new FileInfo(path).Length > 32 * 1024) return;
                var entries = JsonConvert.DeserializeObject<string[]>(File.ReadAllText(path));
                if (entries == null) return;
                for (int i = Math.Max(0, entries.Length - ConnectionHistoryLimit); i < entries.Length; i++)
                    if (!string.IsNullOrEmpty(entries[i])) _connectionHistory.Add(entries[i]);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[AI Unity MCP Server] Could not read connection history: {exception.Message}");
            }
        }

        static void RecordConnectionEvent(string description)
        {
            _connectionHistory.Add($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}  {description}");
            if (_connectionHistory.Count > ConnectionHistoryLimit) _connectionHistory.RemoveAt(0);
            try
            {
                string path = ConnectionHistoryPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                WritePresenceAtomically(path, JsonConvert.SerializeObject(_connectionHistory));
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[AI Unity MCP Server] Could not save connection history: {exception.Message}");
            }
        }

        static void SetCompilation(bool compiling)
        {
            _compiling = compiling;
            if (UpdateEditorPhase()) WriteCurrentPresence();
        }

        static bool UpdateEditorPhase()
        {
            string phase = _reloading ? "reloading"
                : _compiling || EditorApplication.isCompiling ? "compiling"
                : EditorApplication.isUpdating ? "importing"
                : "ready";
            if (phase == EditorPhase) return false;
            Volatile.Write(ref _editorPhase, phase);
            RecordConnectionEvent($"Editor state changed to {phase}");
            return true;
        }

        const string MENU_START = "AI Unity MCP Server/Server/Start";
        const string MENU_STOP  = "AI Unity MCP Server/Server/Stop";
        const string MENU_AUTO_START = "AI Unity MCP Server/Server/Auto Start";

        [MenuItem(MENU_START, true)]
        static bool ValidateStart()
        {
            Menu.SetChecked(MENU_START, _running);
            return !_running;
        }

        [MenuItem(MENU_STOP, true)]
        static bool ValidateStop()
        {
            Menu.SetChecked(MENU_STOP, !_running);
            return _running;
        }

        [MenuItem(MENU_AUTO_START, true)]
        static bool ValidateAutoStart()
        {
            Menu.SetChecked(MENU_AUTO_START, AutoStartEnabled);
            return true;
        }

        [MenuItem(MENU_AUTO_START)]
        static void ToggleAutoStart()
        {
            AutoStartEnabled = !AutoStartEnabled;
            Debug.Log($"[AI Unity MCP Server] Auto Start {(AutoStartEnabled ? "enabled" : "disabled")}");
            if (AutoStartEnabled && !_running)
            {
                Start();
            }
        }

        const string MENU_WRITE = "AI Unity MCP Server/Allow Write Commands";

        [MenuItem(MENU_WRITE, true)]
        static bool ValidateWrite()
        {
            Menu.SetChecked(MENU_WRITE, MCPHandlers.AllowWrites);
            return true;
        }

        [MenuItem(MENU_WRITE)]
        static void ToggleWrite()
        {
            MCPHandlers.AllowWrites = !MCPHandlers.AllowWrites;
            Debug.Log($"[AI Unity MCP Server] Write commands {(MCPHandlers.AllowWrites ? "ENABLED" : "disabled (read-only)")}");
        }

        [MenuItem(MENU_START)]
        public static void Start()
        {
            if (_running) return;

            ManuallyStopped = false;
            CleanTrigger();
            StopInternal();

            if (!TryBind())
            {
                RecordConnectionEvent("TCP start failed because no port could be bound");
                Debug.LogWarning($"[AI Unity MCP Server] Could not start: no free port in {BASE_PORT}..{BASE_PORT + PORT_RANGE - 1}. Another instance or stale process may own them.");
                WriteOfflinePresence();
                StartWatching();
                return;
            }

            var identity = new ListenerIdentity(InstanceId, ToForwardSlashes(ProjectRoot()), MCPPackagePaths.PackageVersion(), Pid);
            _listenerIdentity = identity;
            _listenerFaulted = false;
            _running = true;
            WasRunning = true;
            StopWatching();
            UpdateEditorPhase();
            WriteOnlinePresence(); // presence → serverOn:true + actual port
            TcpListener listener = _listener;
            _thread = new Thread(() => Listen(listener, identity)) { IsBackground = true, Name = "AIUnityMCPServer-Server" };
            _thread.Start();
            bool restarted = SessionState.GetBool("AIUnityMCPServer_StartedThisEditor", false);
            if (restarted) SessionState.SetInt("AIUnityMCPServer_ReconnectCount", ReconnectCount + 1);
            SessionState.SetBool("AIUnityMCPServer_StartedThisEditor", true);
            RecordConnectionEvent(restarted ? $"TCP recovered on port {_port}" : $"TCP started on port {_port}");
            Debug.Log($"[AI Unity MCP Server] Server started — {Label} @ port {_port}");
        }

        static void StartReadOnly()
        {
            MCPHandlers.AllowWrites = false;
            Start();
        }

        static bool TryBind()
        {
            int prefer = BASE_PORT + CloneIndex();
            for (int i = 0; i < PORT_RANGE; i++)
            {
                int p = BASE_PORT + (((prefer - BASE_PORT) + i) % PORT_RANGE);
                TcpListener candidate = null;
                try
                {
                    candidate = new TcpListener(IPAddress.Loopback, p);
                    MCPListenerSocket.PreventInheritance(candidate.Server);
                    candidate.Start();
                    _listener = candidate;
                    _port = p;
                    return true;
                }
                catch (SocketException)
                {
                    candidate?.Stop();
                    _listener = null;
                }
                catch (Exception exception)
                {
                    candidate?.Stop();
                    _listener = null;
                    Debug.LogWarning($"[AI Unity MCP Server] Bind port {p} failed: {exception.Message}");
                }
            }
            return false;
        }

        [MenuItem(MENU_STOP)]
        public static void Stop()
        {
            WasRunning = false;
            ManuallyStopped = true;
            StopInternal();
        }

        static void StopInternal()
        {
            if (!_running && _listener == null) return;
            _running = false;
            _listenerIdentity = null;
            _listenerFaulted = false;
            WriteOfflinePresence();
            try { _listener?.Stop(); }
            catch (Exception exception) { Debug.LogWarning($"[AI Unity MCP Server] Stop listener failed: {exception.Message}"); }
            try { _listener?.Server?.Dispose(); }
            catch (Exception exception) { Debug.LogWarning($"[AI Unity MCP Server] Dispose listener failed: {exception.Message}"); }
            _listener = null;
            try { _thread?.Join(300); }
            catch (Exception exception) { Debug.LogWarning($"[AI Unity MCP Server] Join listener thread failed: {exception.Message}"); }
            _thread = null;
            _lastWatchCheck = 0;
            StartWatching();
            RecordConnectionEvent("TCP stopped");
            Debug.Log("[AI Unity MCP Server] Server stopped");
        }

        static void StartHeartbeat()
        {
            EditorApplication.update -= HeartbeatUpdate;
            EditorApplication.update += HeartbeatUpdate;
            _lastHeartbeat = 0;
            _lastRegistrySweep = 0;
        }

        static void StopHeartbeat()
        {
            EditorApplication.update -= HeartbeatUpdate;
        }

        static void HeartbeatUpdate()
        {
            double now = EditorApplication.timeSinceStartup;
            if (_listenerFaulted)
            {
                RecordConnectionEvent("TCP listener exited unexpectedly. Restarting.");
                StopInternal();
                Start();
            }
            bool phaseChanged = UpdateEditorPhase();
            if (!phaseChanged && now - _lastHeartbeat < HEARTBEAT_INTERVAL)
            {
                return;
            }

            _lastHeartbeat = now;
            bool shouldSweep = now - _lastRegistrySweep >= REGISTRY_SWEEP_INTERVAL;
            if (shouldSweep)
            {
                _lastRegistrySweep = now;
            }

            if (shouldSweep)
            {
                SweepRegistry();
            }

            WriteCurrentPresence();
        }

        // key = PID → <dir>/<pid>.json = {pid, label, project, projectPath, port, serverOn}
        //   1) per-project <originalRoot>/Library/AIUnityMCPServer/instances (gitignored)
        static string ProjectInstancesDir()
        {
            string projRoot = Directory.GetParent(Application.dataPath).FullName;   // .../<project>[_clone_N]
            string parent   = Directory.GetParent(projRoot).FullName;
            string name     = Path.GetFileName(projRoot);
            var m = System.Text.RegularExpressions.Regex.Match(name, @"^(.*)_clone_\d+$");
            string origRoot = m.Success ? Path.Combine(parent, m.Groups[1].Value) : projRoot;
            return CreateDirOrEmpty(Path.Combine(origRoot, "Library", "AIUnityMCPServer", "instances"));
        }

        static string SharedInstancesDir()
        {
            string home = HomeDir();
            return string.IsNullOrEmpty(home) ? "" : CreateDirOrEmpty(Path.Combine(home, ".AIUnityMCPServer", "instances"));
        }

        static string HomeDir()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) home = Environment.GetEnvironmentVariable("USERPROFILE");
            if (string.IsNullOrEmpty(home)) home = Environment.GetEnvironmentVariable("HOME");
            return home ?? "";
        }

        static string CreateDirOrEmpty(string dir)
        {
            try { Directory.CreateDirectory(dir); return dir; }
            catch (Exception e) { Debug.LogWarning($"[AI Unity MCP Server] Could not create registry directory: {dir} ({e.Message})"); return ""; }
        }

        static List<string> InstancesDirs()
        {
            var dirs = new List<string>(2);
            string project = ProjectInstancesDir();
            if (!string.IsNullOrEmpty(project)) dirs.Add(project);
            string shared = SharedInstancesDir();
            if (!string.IsNullOrEmpty(shared)) dirs.Add(shared);
            return dirs;
        }

        static int Pid => System.Diagnostics.Process.GetCurrentProcess().Id;
        static string PresenceFileName => $"{Pid}.json";

        static void WriteOnlinePresence()
        {
            SweepRegistry();
            WritePresence(PresenceServerState.Online);
        }

        static void WriteOfflinePresence()
        {
            SweepRegistry();
            WritePresence(PresenceServerState.Offline);
        }

        static void WriteCurrentPresence()
        {
            WritePresence(_running ? PresenceServerState.Online : PresenceServerState.Offline);
        }

        static void WritePresence(PresenceServerState serverState)
        {
            long heartbeat = UnixMillisecondsNow();
            Interlocked.Exchange(ref _lastHeartbeatUnixMs, heartbeat);
            try
            {
                bool serverOn = serverState == PresenceServerState.Online;
                string listenerId = serverOn ? _listenerIdentity?.ListenerId : "";
                string projPath = Directory.GetParent(Application.dataPath)?.FullName ?? "";
                string proj = Path.GetFileName(projPath);
                int port = serverOn ? _port : (BASE_PORT + CloneIndex());   // off → preferred
                string json = $"{{\"schemaVersion\":{PRESENCE_SCHEMA_VERSION},\"instanceId\":\"{Escape(InstanceId)}\","
                            + $"\"pid\":{Pid},\"processKind\":\"editor\",\"label\":\"{Escape(Label)}\","
                            + $"\"project\":\"{Escape(proj)}\",\"projectPath\":\"{Escape(ToForwardSlashes(projPath))}\","
                            + $"\"port\":{port},\"serverOn\":{(serverOn ? "true" : "false")},"
                            + $"\"heartbeatUnixMs\":{heartbeat},\"startedAtUnixMs\":{_startedAtUnixMs},"
                            + $"\"packageVersion\":\"{Escape(MCPPackagePaths.PackageVersion())}\",\"listenerId\":\"{Escape(listenerId)}\","
                            + $"\"editorPhase\":\"{EditorPhase}\",\"manualStop\":{(ManuallyStopped ? "true" : "false")}}}";
                foreach (var dir in InstancesDirs())
                {
                    try { WritePresenceAtomically(Path.Combine(dir, PresenceFileName), json); }
                    catch (Exception e) { LogPresenceWarning(dir, e); }
                }
            }
            catch (Exception e) { Debug.LogWarning($"[AI Unity MCP Server] WritePresence failed: {e.Message}"); }
        }

        static void LogPresenceWarning(string directory, Exception exception)
        {
            double now = EditorApplication.timeSinceStartup;
            if (_lastPresenceWarningByDirectory.TryGetValue(directory, out double lastWarning)
                && now - lastWarning < PRESENCE_WARNING_INTERVAL)
            {
                return;
            }

            _lastPresenceWarningByDirectory[directory] = now;
            Debug.LogWarning($"[AI Unity MCP Server] Could not write presence to {directory}: {exception.Message}");
        }

        static void WritePresenceAtomically(string destinationPath, string json)
        {
            string temporaryPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporaryPath, json, new UTF8Encoding(false));

            try
            {
                for (int attempt = 1; attempt <= PRESENCE_WRITE_ATTEMPTS; attempt++)
                {
                    try
                    {
                        if (File.Exists(destinationPath))
                        {
                            File.Replace(temporaryPath, destinationPath, null);
                        }
                        else
                        {
                            File.Move(temporaryPath, destinationPath);
                        }

                        return;
                    }
                    catch (Exception exception) when (IsTransientPresenceWriteFailure(exception)
                                                      && attempt < PRESENCE_WRITE_ATTEMPTS)
                    {
                        Thread.Sleep(PRESENCE_RETRY_DELAY_MS * attempt);
                    }
                }
            }
            catch
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }

                throw;
            }
        }

        static bool IsTransientPresenceWriteFailure(Exception exception) =>
            exception is IOException || exception is UnauthorizedAccessException;

        static void RemovePresence()
        {
            foreach (var dir in InstancesDirs())
            {
                try { File.Delete(Path.Combine(dir, PresenceFileName)); }
                catch (Exception e) { Debug.LogWarning($"[AI Unity MCP Server] Could not remove presence from {dir}: {e.Message}"); }
            }
        }

        static void SweepRegistry()
        {
            foreach (var dir in InstancesDirs())
            {
                try
                {
                    foreach (var f in Directory.GetFiles(dir, "*.json"))
                        DeleteIfProcessDead(f);
                }
                catch (Exception e) { Debug.LogWarning($"[AI Unity MCP Server] Registry sweep failed at {dir}: {e.Message}"); }
            }
        }

        static void DeleteIfProcessDead(string presenceFile)
        {
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(presenceFile), "\"pid\"\\s*:\\s*(\\d+)");
                if (!m.Success) return;
                try { System.Diagnostics.Process.GetProcessById(int.Parse(m.Groups[1].Value)); }
                catch { File.Delete(presenceFile); }
            }
            catch (Exception e) { Debug.LogWarning($"[AI Unity MCP Server] Could not read or remove presence file {presenceFile}: {e.Message}"); }
        }

        static bool   _watching;
        static double _lastWatchCheck;
        const  double WATCH_INTERVAL = 1.5;

        [Serializable]
        sealed class StartRequest
        {
            public string instanceId;
            public int pid;
            public long expiresAtUnixMs;
            public bool explicitStart;
        }

        static string RequestStartPath()
        {
            string dir = Path.Combine(Application.dataPath, "..", "Library", "AIUnityMCPServer");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "request-start");
        }

        static void CleanTrigger()
        {
            try { var p = RequestStartPath(); if (File.Exists(p)) File.Delete(p); }
            catch (Exception exception) { Debug.LogWarning($"[AI Unity MCP Server] Clean start request failed: {exception.Message}"); }
        }

        static void StartWatching()
        {
            if (_watching) return;
            EditorApplication.update += WatchUpdate;
            _watching = true;
        }

        static void StopWatching()
        {
            if (!_watching) return;
            EditorApplication.update -= WatchUpdate;
            _watching = false;
        }

        static void WatchUpdate()
        {
            if (_running) { StopWatching(); return; }   // safety
            double now = EditorApplication.timeSinceStartup;
            if (now - _lastWatchCheck < WATCH_INTERVAL) return;
            _lastWatchCheck = now;
            try
            {
                string p = RequestStartPath();
                if (File.Exists(p))
                {
                    if (new FileInfo(p).Length > 4096)
                    {
                        File.Delete(p);
                        RecordConnectionEvent("Ignored oversized TCP start request");
                        return;
                    }
                    string json = File.ReadAllText(p);
                    File.Delete(p);
                    var request = JsonUtility.FromJson<StartRequest>(json);
                    long nowUnixMs = UnixMillisecondsNow();
                    if (request == null || request.pid != Pid || request.instanceId != InstanceId
                        || request.expiresAtUnixMs <= nowUnixMs || request.expiresAtUnixMs > nowUnixMs + 60_000
                        || (ManuallyStopped && !request.explicitStart))
                    {
                        RecordConnectionEvent("Ignored expired, mismatched or disabled TCP start request");
                        return;
                    }
                    RecordConnectionEvent(request.explicitStart ? "Received client start request" : "Received automatic recovery request");
                    Debug.Log("[AI Unity MCP Server] request-start detected; starting with this project's saved write permission");
                    Start();
                }
            }
            catch (Exception e) { Debug.LogWarning($"[AI Unity MCP Server] watch error: {e.Message}"); }
        }

        static void EnsureMcpJson()
        {
            try
            {
                string serverEntry = ResolveLegacyClientServerEntry();
                if (string.IsNullOrEmpty(serverEntry) || !File.Exists(serverEntry))
                {
                    return;
                }

                EnsureMcpJsonForServerEntry(serverEntry);
            }
            catch (Exception e) { Debug.LogWarning($"[AI Unity MCP Server] EnsureMcpJson failed: {e.Message}"); }
        }

        internal static void EnsureMcpJsonForServerEntry(string serverEntry)
        {
            try
            {
                if (MCPPackagePaths.IsLocalEditorInstall()) return;
                string projectRoot = ProjectRoot();
                string mcpPath = Path.Combine(projectRoot, ".mcp.json");
                string argsPath = McpArgsPath(serverEntry, projectRoot);
                string generated = GeneratedMcpJson(argsPath);

                if (!File.Exists(mcpPath)) { WriteTextNoBom(mcpPath, generated); return; }

                string existing = File.ReadAllText(mcpPath);
                if (IsGeneratedByThisPackage(existing))
                {
                    if (existing.Trim() != generated.Trim()) WriteTextNoBom(mcpPath, generated);
                    return;
                }

                WarnIfUnityEntryPathIsBroken(existing, projectRoot, argsPath, mcpPath);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[AI Unity MCP Server] EnsureMcpJsonForServerEntry failed: " + exception.Message);
            }
        }

        static string ResolveLegacyClientServerEntry()
        {
            if (!IsImmutablePackageInstall())
            {
                return ServerEntryPath();
            }

            if (!MCPRuntimeCache.TryCreatePlan(out MCPRuntimeCache.Plan runtimePlan, out _))
            {
                return "";
            }

            return MCPRuntimeCache.Inspect(runtimePlan, out _) == MCPRuntimeCache.CacheState.Ready
                ? runtimePlan.ServerEntryPath
                : "";
        }

        static string ProjectRoot() => MCPPackagePaths.ProjectRoot();

        static bool IsImmutablePackageInstall()
        {
            return MCPPackagePaths.IsImmutableInstall();
        }

        static string ServerEntryPath()
        {
            return MCPPackagePaths.ServerEntryPath();
        }

        internal static string McpArgsPath(string serverEntry, string projectRoot)
        {
            string entry = ToForwardSlashes(Path.GetFullPath(serverEntry));
            string root  = ToForwardSlashes(Path.GetFullPath(projectRoot)).TrimEnd('/');
            return entry.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)
                ? "./" + entry.Substring(root.Length + 1)
                : entry;
        }

        static string ToForwardSlashes(string path) => path.Replace("\\", "/");

        internal static string GeneratedMcpJson(string argsPath) =>
            "{\n  \"mcpServers\": {\n    \"AIUnityMCPServer\": {\n      \"command\": \"node\",\n      \"args\": [\""
            + argsPath.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"]\n    }\n  }\n}\n";

        internal static bool IsGeneratedByThisPackage(string json) =>
            System.Text.RegularExpressions.Regex.IsMatch(json,
                "^\\s*\\{\\s*\"mcpServers\"\\s*:\\s*\\{\\s*\"AIUnityMCPServer\"\\s*:\\s*\\{\\s*\"command\"\\s*:\\s*\"node\"\\s*,"
                + "\\s*\"args\"\\s*:\\s*\\[\\s*\"[^\"]*\"\\s*\\]\\s*\\}\\s*\\}\\s*\\}\\s*$");

        const string WARNED_MCP_JSON_KEY = "AIUnityMCPServer_WarnedMcpJson";

        static void WarnIfUnityEntryPathIsBroken(string json, string projectRoot, string correctArgs, string mcpPath)
        {
            var m = System.Text.RegularExpressions.Regex.Match(json, "\"AIUnityMCPServer\"\\s*:\\s*\\{[\\s\\S]*?\"args\"\\s*:\\s*\\[\\s*\"([^\"]+)\"");
            if (!m.Success) return;

            string configured = m.Groups[1].Value;
            string full = Path.IsPathRooted(configured) ? configured : Path.Combine(projectRoot, configured);
            if (File.Exists(full)) return;
            if (SessionState.GetBool(WARNED_MCP_JSON_KEY, false)) return;

            SessionState.SetBool(WARNED_MCP_JSON_KEY, true);
            Debug.LogWarning($"[AI Unity MCP Server] {mcpPath} points to missing entry '{configured}'. Set args to \"{correctArgs}\". "
                           + "The file was customized, so it was not overwritten automatically.");
        }

        static void WriteTextNoBom(string path, string text) =>
            File.WriteAllText(path, text, new System.Text.UTF8Encoding(false));

        static void Listen(TcpListener listener, ListenerIdentity identity)
        {
            while (ReferenceEquals(_listenerIdentity, identity))
            {
                try
                {
                    var client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(_ => HandleClient(client, identity));
                }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception e) { Debug.LogError($"[AI Unity MCP Server] Listen error: {e.Message}"); }
            }
            if (ReferenceEquals(_listenerIdentity, identity)) _listenerFaulted = true;
        }

        static void HandleClient(TcpClient client, ListenerIdentity identity)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    client.ReceiveTimeout = 5000;

                    var ms = new MemoryStream();
                    var buf = new byte[8192];
                    int headerEnd = -1, contentLength = 0;

                    while (true)
                    {
                        int n = stream.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                        var data = ms.GetBuffer();
                        int len = (int)ms.Length;

                        if (headerEnd < 0)
                        {
                            headerEnd = IndexOfCrlfCrlf(data, len);
                            if (headerEnd >= 0)
                            {
                                string header = Encoding.ASCII.GetString(data, 0, headerEnd);
                                contentLength = ParseContentLength(header);
                            }
                        }
                        if (headerEnd >= 0 && len - (headerEnd + 4) >= contentLength) break;
                    }

                    var all = ms.ToArray();
                    string headerText = headerEnd >= 0 ? Encoding.ASCII.GetString(all, 0, headerEnd) : "";
                    string path = ParsePath(headerText);
                    string body = "";
                    if (headerEnd >= 0 && contentLength > 0 && headerEnd + 4 + contentLength <= all.Length)
                        body = Encoding.UTF8.GetString(all, headerEnd + 4, contentLength);

                    int qIdx = path.IndexOf('?');
                    string query = qIdx >= 0 ? path.Substring(qIdx + 1) : "";
                    if (qIdx >= 0) path = path.Substring(0, qIdx);
                    if (path == HealthRoute)
                    {
                        if (!ReferenceEquals(_listenerIdentity, identity))
                        {
                            WriteTargetMismatch(stream);
                            return;
                        }
                        WriteResponse(stream, 200, ConnectionHealth(identity), identity.ListenerId);
                        return;
                    }

                    if (path == "/ping")
                    {
                        WriteResponse(stream, 200, MCPHandlers.Ping());
                        return;
                    }

                    string targetPrefix = GuardedPrefix + identity.ListenerId + "/";
                    if (!ReferenceEquals(_listenerIdentity, identity)
                        || !path.StartsWith(targetPrefix, StringComparison.Ordinal))
                    {
                        WriteTargetMismatch(stream);
                        return;
                    }

                    path = path.Substring(targetPrefix.Length - 1);
                    Interlocked.Exchange(ref _lastBridgeContactUnixMs, UnixMillisecondsNow());
                    if (int.TryParse(HeaderValue(headerText, ProbeLatencyHeader), out int latency) && latency >= 0 && latency <= 30_000)
                        Volatile.Write(ref _lastProbeLatencyMs, latency);
                    if (!string.IsNullOrEmpty(query) && (string.IsNullOrEmpty(body) || body == "{}"))
                        body = QueryToJson(query);

                    string result;
                    int status = 200;
                    try { result = MCPHandlers.DispatchFrom("Node/TCP", path, body); }
                    catch (Exception e) { result = $"{{\"error\":\"{Escape(e.Message)}\"}}"; status = 500; }

                    WriteResponse(stream, status, result, identity.ListenerId);
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[AI Unity MCP Server] Request error: {e.Message}");
            }
        }

        static string ConnectionHealth(ListenerIdentity identity) =>
            JsonConvert.SerializeObject(new
            {
                status = "ok",
                transportProtocol = 1,
                instanceId = identity.InstanceId,
                projectPath = identity.ProjectPath,
                listenerId = identity.ListenerId,
                version = identity.Version,
                pid = identity.Pid,
                editorPhase = EditorPhase,
                heartbeatUnixMs = LastHeartbeatUnixMs,
                writeCommandsAllowed = MCPHandlers.AllowWrites
            });

        static void WriteTargetMismatch(NetworkStream stream) =>
            WriteResponse(stream, 409, "{\"code\":\"TARGET_MISMATCH\",\"error\":\"Request does not match this TCP listener. Use the matching 2.3.0 bridge to connect.\"}");

        static void WriteResponse(NetworkStream stream, int status, string json, string listenerId = null)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json ?? "");
            var sb = new StringBuilder();
            string reason = status == 200 ? "OK" : status == 409 ? "Conflict" : "Internal Server Error";
            sb.Append($"HTTP/1.1 {status} {reason}\r\n");
            if (listenerId != null) sb.Append($"{TargetHeader}: {listenerId}\r\n");
            sb.Append("Content-Type: application/json; charset=utf-8\r\n");
            sb.Append($"Content-Length: {payload.Length}\r\n");
            sb.Append("Connection: close\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            stream.Write(head, 0, head.Length);
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }

        static int IndexOfCrlfCrlf(byte[] data, int len)
        {
            for (int i = 0; i + 3 < len; i++)
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                    return i;
            return -1;
        }

        static int ParseContentLength(string header)
        {
            return int.TryParse(HeaderValue(header, "Content-Length"), out int length) ? length : 0;
        }

        static string HeaderValue(string header, string name)
        {
            string prefix = name + ":";
            foreach (var line in header.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return t.Substring(prefix.Length).Trim();
            }
            return "";
        }

        // request line: "POST /path HTTP/1.1" → "/path"
        static string ParsePath(string header)
        {
            int nl = header.IndexOf('\n');
            string first = nl >= 0 ? header.Substring(0, nl) : header;
            var parts = first.Trim().Split(' ');
            return parts.Length >= 2 ? parts[1] : "/";
        }

        static string QueryToJson(string query)
        {
            if (string.IsNullOrEmpty(query)) return "{}";
            var sb = new StringBuilder("{");
            foreach (var pair in query.Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq < 0) continue;
                string k = Uri.UnescapeDataString(pair.Substring(0, eq));
                string v = Uri.UnescapeDataString(pair.Substring(eq + 1));
                bool isBool = v == "true" || v == "false";
                bool isNum  = double.TryParse(v, System.Globalization.NumberStyles.Any,
                                System.Globalization.CultureInfo.InvariantCulture, out _);
                string jsonVal = (isBool || isNum) ? v : $"\"{v.Replace("\"", "\\\"")}\"";
                if (sb.Length > 1) sb.Append(',');
                sb.Append($"\"{k}\":{jsonVal}");
            }
            sb.Append('}');
            return sb.ToString();
        }

        static string Escape(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ");
    }
}
