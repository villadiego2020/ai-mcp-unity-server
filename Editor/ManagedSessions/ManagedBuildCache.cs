using System;
using System.IO;

namespace AIUnityMCPServer
{
    // Immutable build copies are disposable; editable session workspaces are never targets.
    internal static class ManagedBuildCache
    {
        internal static void RemoveBuildData(string storageRoot, string project, bool removeArtifact)
        {
            // Validate the exact immutable build layout with the same checks as cache cleanup.
            ValidateProject(storageRoot, project);
            string parent = Path.GetDirectoryName(project);
            if (Directory.Exists(project))
            {
                string temp = Path.Combine(project, "Temp");
                Directory.CreateDirectory(temp);
                ManagedSessionFiles.RejectLink(temp);
                string lockPath = Path.Combine(temp, "UnityLockfile");
                if (File.Exists(lockPath)) ManagedSessionFiles.RejectLink(lockPath);
                using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    foreach (string entry in Directory.GetFileSystemEntries(temp))
                    {
                        if (string.Equals(entry, lockPath, StringComparison.OrdinalIgnoreCase)) continue;
                        if (Directory.Exists(entry)) DeleteTree(entry);
                        else { ManagedSessionFiles.RejectLink(entry); File.Delete(entry); }
                    }
                    foreach (string entry in Directory.GetFileSystemEntries(project))
                    {
                        if (string.Equals(entry, temp, StringComparison.OrdinalIgnoreCase)) continue;
                        if (Directory.Exists(entry)) DeleteTree(entry);
                        else { ManagedSessionFiles.RejectLink(entry); File.Delete(entry); }
                    }
                }
                // Keep the empty project/Temp lock directory as a stable lock location.
            }
            string artifact = Path.Combine(parent, "artifact");
            if (removeArtifact && Directory.Exists(artifact)) DeleteTree(artifact);
        }

        static void ValidateProject(string storageRoot, string project)
        {
            string root = Path.GetFullPath(storageRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(project);
            string relative = full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full.Substring(root.Length) : "";
            string[] segments = relative.Split(Path.DirectorySeparatorChar);
            if (segments.Length != 2 || !System.Text.RegularExpressions.Regex.IsMatch(segments[0], "^b-[0-9a-f]{16}$") || segments[1] != "project")
                throw new InvalidDataException("Build data must belong to an immutable private build project.");
            string current = root.TrimEnd(Path.DirectorySeparatorChar);
            for (var ancestor = new DirectoryInfo(current); ancestor != null; ancestor = ancestor.Parent)
                ManagedSessionFiles.RejectLink(ancestor.FullName);
            if (!Directory.Exists(Path.GetDirectoryName(full))) throw new DirectoryNotFoundException("Private build directory is missing.");
            foreach (string part in segments)
            {
                current = Path.Combine(current, part);
                if (Directory.Exists(current)) ManagedSessionFiles.RejectLink(current);
            }
        }
        internal static void RemoveLibrary(string storageRoot, string project)
        {
            string root = Path.GetFullPath(storageRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(project);
            string relative = full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full.Substring(root.Length) : "";
            string[] segments = relative.Split(Path.DirectorySeparatorChar);
            if (segments.Length != 2 || !System.Text.RegularExpressions.Regex.IsMatch(segments[0], "^b-[0-9a-f]{16}$") || segments[1] != "project")
                throw new InvalidDataException("Build cache must belong to a private build project.");
            string current = root.TrimEnd(Path.DirectorySeparatorChar);
            ManagedSessionFiles.RejectLink(current);
            foreach (string part in full.Substring(root.Length).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                ManagedSessionFiles.RejectLink(current);
            }
            string library = Path.Combine(full, "Library");
            if (!Directory.Exists(library)) return;
            string temp = Path.Combine(full, "Temp");
            Directory.CreateDirectory(temp);
            ManagedSessionFiles.RejectLink(temp);
            string lockPath = Path.Combine(temp, "UnityLockfile");
            if (File.Exists(lockPath)) ManagedSessionFiles.RejectLink(lockPath);
            using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                DeleteTree(library);
        }

        static void DeleteTree(string path)
        {
            ManagedSessionFiles.RejectLink(path);
            foreach (string child in Directory.GetDirectories(path)) DeleteTree(child);
            foreach (string file in Directory.GetFiles(path))
            {
                ManagedSessionFiles.RejectLink(file);
                File.Delete(file);
            }
            Directory.Delete(path);
        }
    }
}
