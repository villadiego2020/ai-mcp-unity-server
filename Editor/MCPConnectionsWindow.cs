using System;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace AIUnityMCPServer
{
    public sealed class MCPNativeStatus
    {
        public bool Available;
        public bool Running;
        public int RegisteredTools;
        public int EnabledTools;
        public int ConnectedClients;
        public string Details = "Native integration unavailable. Requires Assistant 2.18.0-pre.2 through 2.18.x; check the package version and compilation. Node/TCP and Unity CLI remain available.";
    }

    /// <summary>The optional native assembly owns these hooks for one Editor domain lifetime.</summary>
    public static class MCPNativeConnection
    {
        public static Func<MCPNativeStatus> ReadStatus;
        public static Action StartReadOnly;
        public static Action OpenSettings;
        public static MCPNativeStatus Status => ReadStatus?.Invoke() ?? new MCPNativeStatus();
    }

    public sealed class MCPConnectionsWindow : EditorWindow
    {
        Vector2 scrollPosition;
        bool showConnectionHistory;
        [MenuItem("AI Unity MCP Server/Connections", priority = 1)]
        public static void Open()
        {
            var window = GetWindow<MCPConnectionsWindow>("MCP Connections");
            window.minSize = new Vector2(400, 430);
        }

        void OnInspectorUpdate() => Repaint();

        void OnGUI()
        {
            scrollPosition = EditorGUILayout.BeginScrollView(scrollPosition);
            var native = MCPNativeConnection.Status;
            EditorGUILayout.LabelField("AI Unity MCP Server", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Project", MCPPackagePaths.ProjectRoot());
            EditorGUILayout.LabelField("Editor", Application.unityVersion);
            EditorGUILayout.LabelField("Editor instance", MCPServer.InstanceId);
            EditorGUILayout.LabelField("Package", MCPPackagePaths.PackageVersion());
            bool localEditorInstall = MCPPackagePaths.IsLocalEditorInstall();
            EditorGUILayout.LabelField("Installation", localEditorInstall ? "Local Editor Mode" : "Unity Package Manager");
            if (GUILayout.Button("Managed Sessions / Player Windows")) ManagedSessionsWindow.Open();
            EditorGUILayout.Space();
            bool writes = MCPHandlers.AllowWrites;
            bool selected = EditorGUILayout.Toggle("Allow Write Commands", writes);
            if (selected != writes) MCPHandlers.AllowWrites = selected;
            EditorGUILayout.HelpBox("The write switch is remembered for this project across Editor restarts and protects this package's tools on every connection. Unity's built-in tools have separate permissions in Native Settings.", MessageType.Info);

            EditorGUILayout.LabelField("Native Unity MCP (compatibility)", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Server", native.Available ? native.Running ? "Running" : "Stopped" : "Unavailable");
            EditorGUILayout.LabelField("Our tools", $"{native.EnabledTools} enabled / {native.RegisteredTools} registered");
            EditorGUILayout.LabelField("Connected clients", native.ConnectedClients.ToString());
            EditorGUILayout.HelpBox(native.Details, native.Available ? MessageType.Info : MessageType.Warning);
            using (new EditorGUI.DisabledScope(!native.Available))
            {
                if (GUILayout.Button("Start Native with Our Writes OFF")) MCPNativeConnection.StartReadOnly?.Invoke();
                if (GUILayout.Button("Native Settings / Configure Client")) MCPNativeConnection.OpenSettings?.Invoke();
            }
            EditorGUILayout.HelpBox("Enable the AI Unity MCP Server tool group in Native Settings if previously disabled. Native uses Unity's existing relay; it starts no extra Node process. Unity is migrating Native MCP to Unity CLI.", MessageType.Info);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField(localEditorInstall ? "Node/TCP" : "Node/TCP and Unity CLI", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("TCP", MCPServer.IsRunning ? $"Running on port {MCPServer.Port}" : "Stopped");
            EditorGUILayout.LabelField("Editor status", MCPServer.EditorPhase);
            EditorGUILayout.LabelField("Heartbeat", HeartbeatAge());
            EditorGUILayout.LabelField("TCP restarts this Editor run", MCPServer.ReconnectCount.ToString());
            EditorGUILayout.LabelField("Last verified command", LastBridgeContact());
            EditorGUILayout.LabelField("Last client latency", MCPServer.LastProbeLatencyMs < 0 ? "No sample" : $"{MCPServer.LastProbeLatencyMs} ms");
            using (new EditorGUI.DisabledScope(MCPServer.IsRunning))
            {
                if (GUILayout.Button("Reconnect TCP with Saved Write Permission")) MCPServer.Start();
            }
            if (GUILayout.Button("Configure Node Client")) EditorApplication.ExecuteMenuItem("AI Unity MCP Server/Setup/Configure Codex");
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Connection Doctor")) EditorApplication.ExecuteMenuItem("AI Unity MCP Server/Setup/Doctor");
                if (GUILayout.Button("Repair Codex Registration")) EditorApplication.ExecuteMenuItem("AI Unity MCP Server/Setup/Repair Codex Registration");
            }
            if (GUILayout.Button("Copy Connection Report")) EditorGUIUtility.systemCopyBuffer = ConnectionReport();
            showConnectionHistory = EditorGUILayout.Foldout(showConnectionHistory, "Recent Connection Events", true);
            if (showConnectionHistory)
            {
                var events = MCPServer.ConnectionHistory;
                for (int i = events.Length - 1; i >= 0; i--) EditorGUILayout.LabelField(events[i], EditorStyles.wordWrappedLabel);
            }
            EditorGUILayout.HelpBox(localEditorInstall
                ? "Local Editor Mode uses Node/TCP without adding the Unity Pipeline package. Target this exact project."
                : "Unity CLI exposes ai_mcp_list_commands (full tool schemas) and ai_mcp_dispatch. Target this exact project. Activity records all calls to our dispatcher, including Native and Pipeline.", MessageType.None);
            EditorGUILayout.EndScrollView();
        }

        static string LastBridgeContact()
        {
            long contact = MCPServer.LastBridgeContactUnixMs;
            if (contact == 0) return "No client command received in this Editor domain";
            return DateTimeOffset.FromUnixTimeMilliseconds(contact).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz");
        }

        static string HeartbeatAge()
        {
            long heartbeat = MCPServer.LastHeartbeatUnixMs;
            if (heartbeat == 0) return "Waiting for first update";
            double seconds = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - heartbeat) / 1000.0;
            return $"{seconds:F1} seconds ago";
        }

        static string ConnectionReport()
        {
            var report = new StringBuilder("AI Unity MCP Server connection report\n");
            report.AppendLine($"Project: {MCPPackagePaths.ProjectRoot()}");
            report.AppendLine($"Unity: {Application.unityVersion}");
            report.AppendLine($"Package: {MCPPackagePaths.PackageVersion()}");
            report.AppendLine($"Editor instance: {MCPServer.InstanceId}");
            report.AppendLine($"Editor status: {MCPServer.EditorPhase}");
            report.AppendLine($"Heartbeat: {HeartbeatAge()}");
            report.AppendLine($"TCP restarts this Editor run: {MCPServer.ReconnectCount}");
            report.AppendLine(MCPServer.IsRunning ? $"TCP: listening on {MCPServer.Port}" : "TCP: stopped");
            report.AppendLine($"Allow Write Commands: {(MCPHandlers.AllowWrites ? "ON" : "OFF")}");
            report.AppendLine($"Last verified command: {LastBridgeContact()}");
            if (MCPServer.LastProbeLatencyMs >= 0) report.AppendLine($"Last client latency: {MCPServer.LastProbeLatencyMs} ms");
            foreach (string entry in MCPServer.ConnectionHistory) report.AppendLine(entry);
            return report.ToString();
        }
    }
}
