using System;
using System.IO;
using UnityEditor;

namespace AIUnityMCPServer
{
    internal static class MCPPackagePaths
    {
        const string AssemblyDefinitionName = "AIUnityMCPServer.Editor";
        const string AssemblyDefinitionFileName = AssemblyDefinitionName + ".asmdef";
        internal const string LocalAssetName = "AIUnityMCPServerLocal";
        const string LocalDataName = ".ai-unity-mcp";
        static string _packageVersion = "";

        [Serializable]
        sealed class LocalInstallReceipt
        {
            public string version = "";
        }

        public static string ProjectRoot() =>
            Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));

        internal static string LocalAssetRoot(string project) => Path.Combine(project, "Assets", LocalAssetName);
        internal static string LocalDataRoot(string project) => Path.Combine(LocalAssetRoot(project), LocalDataName);
        internal static string LocalReceiptPath(string project) => Path.Combine(LocalDataRoot(project), "installation.json");
        internal static bool IsLocalEditorInstall() => CurrentPackage() == null && File.Exists(LocalReceiptPath(ProjectRoot()));
        internal static bool IsLocalEditorAsset(string relativePath) =>
            !string.IsNullOrEmpty(relativePath) && (relativePath.Equals("Assets/" + LocalAssetName, StringComparison.OrdinalIgnoreCase)
            || relativePath.Equals("Assets/" + LocalAssetName + ".meta", StringComparison.OrdinalIgnoreCase)
            || relativePath.StartsWith("Assets/" + LocalAssetName + "/", StringComparison.OrdinalIgnoreCase));

        public static string PackageRoot()
        {
            var package = CurrentPackage();
            if (package != null
                && !string.IsNullOrEmpty(package.resolvedPath)
                && Directory.Exists(package.resolvedPath))
            {
                return package.resolvedPath;
            }

            return File.Exists(LocalReceiptPath(ProjectRoot())) ? LocalAssetRoot(ProjectRoot()) : FindPackageRootFromAssemblyDefinition();
        }

        public static string ServerDirectory()
        {
            if (IsLocalEditorInstall()) return Path.Combine(LocalDataRoot(ProjectRoot()), "Server~");
            string root = PackageRoot();
            return string.IsNullOrEmpty(root) ? "" : Path.Combine(root, "Server~");
        }

        public static string ServerEntryPath()
        {
            string serverDirectory = ServerDirectory();
            return string.IsNullOrEmpty(serverDirectory) ? "" : Path.Combine(serverDirectory, "index.js");
        }

        public static string CommandManifestPath()
        {
            string serverDirectory = ServerDirectory();
            return string.IsNullOrEmpty(serverDirectory) ? "" : Path.Combine(serverDirectory, "commands.json");
        }

        public static string RuntimeCacheRoot()
        {
            string localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localApplicationData))
            {
                localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            return string.IsNullOrEmpty(localApplicationData)
                ? ""
                : Path.Combine(localApplicationData, "AIUnityMCPServer", "runtime");
        }

        public static bool IsImmutableInstall()
        {
            var package = CurrentPackage();
            return package != null
                && package.source != UnityEditor.PackageManager.PackageSource.Local
                && package.source != UnityEditor.PackageManager.PackageSource.Embedded;
        }

        public static string PackageVersion()
        {
            if (!string.IsNullOrEmpty(_packageVersion))
            {
                return _packageVersion;
            }

            var package = CurrentPackage();
            if (package != null && !string.IsNullOrEmpty(package.version))
            {
                _packageVersion = package.version;
            }
            else
            {
                string receipt = LocalReceiptPath(ProjectRoot());
                _packageVersion = File.Exists(receipt)
                    ? UnityEngine.JsonUtility.FromJson<LocalInstallReceipt>(File.ReadAllText(receipt))?.version ?? "unknown"
                    : "unknown";
            }
            return _packageVersion;
        }

        static UnityEditor.PackageManager.PackageInfo CurrentPackage() =>
            UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(MCPPackagePaths).Assembly);

        static string FindPackageRootFromAssemblyDefinition()
        {
            foreach (string guid in AssetDatabase.FindAssets($"{AssemblyDefinitionName} t:AssemblyDefinitionAsset"))
            {
                string assetPath = AssetDatabase.GUIDToAssetPath(guid);
                if (!assetPath.EndsWith("/" + AssemblyDefinitionFileName, StringComparison.Ordinal))
                {
                    continue;
                }

                string editorDirectory = Directory.GetParent(Path.GetFullPath(assetPath))?.FullName ?? "";
                return string.IsNullOrEmpty(editorDirectory)
                    ? ""
                    : Directory.GetParent(editorDirectory)?.FullName ?? "";
            }

            return "";
        }
    }
}
