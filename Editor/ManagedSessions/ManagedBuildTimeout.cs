using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace AIUnityMCPServer
{
    internal static class ManagedBuildTimeout
    {
        internal const int DefaultMinutes = 20;
        internal const int MinimumMinutes = 20;
        internal const int MaximumMinutes = 120;

        internal static string PreferenceKeyForProject(string projectRoot)
        {
            string normalized = Path.GetFullPath(projectRoot).Replace('\\', '/').TrimEnd('/');
            if (Application.platform == RuntimePlatform.WindowsEditor) normalized = normalized.ToLowerInvariant();
            return "AIUnityMCPServer_ManagedBuildTimeoutMinutes_Project_" + Hash128.Compute(normalized);
        }

        internal static int MinutesForProject(string projectRoot) =>
            Math.Max(MinimumMinutes, Math.Min(MaximumMinutes,
                EditorPrefs.GetInt(PreferenceKeyForProject(projectRoot), DefaultMinutes)));

        // Capture only when a new build is admitted. Existing records keep their saved deadline.
        internal static long DeadlineForProject(string projectRoot, long createdUnixMs) =>
            checked(createdUnixMs + MinutesForProject(projectRoot) * 60000L);
    }
}
