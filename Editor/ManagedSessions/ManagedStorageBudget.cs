using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace AIUnityMCPServer
{
    // Project-specific policy for the existing shared retained-storage measurement.
    // This does not reserve storage or isolate one project's bytes from another.
    internal static class ManagedStorageBudget
    {
        internal const int DefaultGiB = 64;
        internal const int MinimumGiB = 64;
        internal const int MaximumGiB = 128;

        internal static string PreferenceKeyForProject(string projectRoot)
        {
            string normalized = Path.GetFullPath(projectRoot).Replace('\\', '/').TrimEnd('/');
            if (Application.platform == RuntimePlatform.WindowsEditor) normalized = normalized.ToLowerInvariant();
            return "AIUnityMCPServer_ManagedStorageBudgetGiB_Project_" + Hash128.Compute(normalized);
        }

        internal static long BytesForProject(string projectRoot) =>
            Math.Max(MinimumGiB, Math.Min(MaximumGiB,
                EditorPrefs.GetInt(PreferenceKeyForProject(projectRoot), DefaultGiB))) * 1024L * 1024 * 1024;
    }
}
