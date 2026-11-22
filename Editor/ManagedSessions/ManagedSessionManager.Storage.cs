using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AIUnityMCPServer
{
    internal sealed partial class ManagedSessionManager
    {
        sealed class StorageRetry { internal int attempts; internal long after; }
        readonly Dictionary<string, StorageRetry> storageRetries = new Dictionary<string, StorageRetry>();
        Task cacheCleanup;
        string cleaningBuild;
        bool cleaningArtifact;
        readonly object storageScanLock = new object();
        Task<long> storageMeasurement;
        long nextStorageMeasurement;
        long maximumRetainedStorageBytes;
        string StorageScope => root == registryRoot ? root : Path.GetDirectoryName(root);

        internal static bool ShouldReclaimArtifact(ManagedSessionRecord session, ManagedBuildRecord build,
            IEnumerable<ManagedBuildRecord> builds, bool pinned)
        {
            if (pinned || Active(build)) return false;
            return !Active(session) || builds.Any(item => item.sessionId == build.sessionId && item.state == "succeeded" && item.created > build.created && !item.artifactReclaimed);
        }

        void TickBuildCaches()
        {
            TickStorageBudget();
            if (cacheCleanup != null)
            {
                if (!cacheCleanup.IsCompleted) return;
                var build = state.builds.First(item => item.id == cleaningBuild);
                if (cacheCleanup.IsFaulted)
                {
                    var retry = storageRetries[build.id];
                    retry.attempts++; retry.after = Now + Math.Min(300000, 5000L * (1L << Math.Min(retry.attempts, 6)));
                    string recovery = retry.attempts >= 5 ? "automatic cleanup stopped after five attempts; data retained" : "cleanup will retry with backoff";
                    UnityEngine.Debug.LogWarning("[AI Unity MCP Server] Disposable build data retained; " + recovery + ": " + cacheCleanup.Exception.GetBaseException().Message);
                }
                else
                {
                    build.snapshotReclaimed = true;
                    if (cleaningArtifact) { build.artifactReclaimed = true; build.artifactReclaimPending = false; }
                    storageRetries.Remove(build.id); Save();
                }
                cacheCleanup = null; cleaningBuild = null;
            }
            foreach (var build in state.builds.Where(item => item.reclaimImportCache && !Active(item) && !copies.ContainsKey(item.id)))
            {
                // A new storage location must not reclaim builds retained at an earlier location.
                if (!IsWithinDirectory(build.project, root)) continue;
                bool pinned = state.runs.Any(run => run.jobId == build.id && (Active(run) || IsOwnedProcessAlive(run.pid, run.processStart, run.executable)));
                var session = state.sessions.First(item => item.id == build.sessionId);
                bool artifact = build.artifactReclaimPending || ShouldReclaimArtifact(session, build, state.builds, pinned);
                if ((build.snapshotReclaimed && (!artifact || build.artifactReclaimed)) || pinned || IsOwnedProcessAlive(build.pid, build.processStart, editorExecutable)) continue;
                if (!storageRetries.TryGetValue(build.id, out var retry)) storageRetries.Add(build.id, retry = new StorageRetry());
                if (retry.attempts >= 5 || retry.after > Now) continue;
                cleaningBuild = build.id; cleaningArtifact = artifact;
                if (artifact) { build.artifactReclaimPending = true; Save(); }
                string project = build.project;
                cacheCleanup = Task.Run(() => WithStorageLock(CancellationToken.None, () =>
                { ManagedBuildCache.RemoveBuildData(root, project, artifact); return true; }));
                break;
            }
        }

        void TickStorageBudget()
        {
            long maximumRetainedBytes = ManagedStorageBudget.BytesForProject(mainProject);
            Interlocked.Exchange(ref maximumRetainedStorageBytes, maximumRetainedBytes);
            if (storageMeasurement != null && storageMeasurement.IsCompleted)
            {
                if (storageMeasurement.IsFaulted)
                {
                    UnityEngine.Debug.LogWarning("[AI Unity MCP Server] Storage measurement unavailable; build admission remains guarded: " + storageMeasurement.Exception.GetBaseException().Message);
                    foreach (var build in state.builds.Where(Active).ToArray()) CancelBuild(build, "storage_measurement_failed");
                }
                else if (storageMeasurement.Result >= maximumRetainedBytes)
                    foreach (var build in state.builds.Where(Active).ToArray()) CancelBuild(build, "global_storage_budget");
                storageMeasurement = null;
            }
            if (storageMeasurement == null && Now >= nextStorageMeasurement && state.builds.Any(Active))
            {
                nextStorageMeasurement = Now + 5000;
                storageMeasurement = Task.Run(() => WithStorageLock(CancellationToken.None, () =>
                    new DriveInfo(Path.GetPathRoot(root)).AvailableFreeSpace < 1024L * 1024 * 1024
                        ? long.MaxValue : MeasureRetainedStorage(CancellationToken.None)));
            }
        }

        internal static long MeasureStorage(string scope, CancellationToken token)
        {
            long size = 0;
            var pending = new Stack<string>(); pending.Push(scope);
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                if (!TryStorageEntry(directory, out bool directoryExists, out long ignored) || !directoryExists) continue;
                string[] entries;
                try { entries = Directory.GetFileSystemEntries(directory); }
                catch (DirectoryNotFoundException) { continue; } // Unity may finish deleting an import temporary directory.
                foreach (string entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (!TryStorageEntry(entry, out bool isDirectory, out long bytes)) continue;
                    if (isDirectory) pending.Push(entry);
                    else size = checked(size + bytes);
                }
            }
            return size;
        }

        static bool TryStorageEntry(string path, out bool directory, out long bytes)
        {
            directory = false; bytes = 0;
            try
            {
                ManagedSessionFiles.RejectLink(path);
                directory = (File.GetAttributes(path) & FileAttributes.Directory) != 0;
                if (!directory) bytes = new FileInfo(path).Length;
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        internal static void ValidateStorageAdmission(long retained, long free,
            long maximumRetainedBytes = ManagedSessionFiles.MaximumRetainedBytes)
        {
            if (retained > maximumRetainedBytes - ManagedSessionFiles.MaximumSnapshotBytes ||
                free < ManagedSessionFiles.MaximumSnapshotBytes + 1024L * 1024 * 1024)
                throw new InvalidOperationException("DISK_LIMIT: a snapshot requires 16 GiB reserved headroom within the shared " +
                    (maximumRetainedBytes / (1024L * 1024 * 1024)) + " GiB budget and 17 GiB free disk. Private source is preserved; reclaim inactive build data or export and explicitly discard old workspaces.");
        }

        T WithStorageAdmission<T>(CancellationToken token, Func<T> operation)
        {
            return WithStorageLock(token, () =>
            {
                ValidateStorageAdmission(MeasureRetainedStorage(token), new DriveInfo(Path.GetPathRoot(root)).AvailableFreeSpace,
                    Interlocked.Read(ref maximumRetainedStorageBytes));
                return operation();
            });
        }

        long MeasureRetainedStorage(CancellationToken token) => checked(MeasureStorage(StorageScope, token) +
            (root == registryRoot ? 0 : MeasureStorage(registryRoot, token)));

        T WithStorageLock<T>(CancellationToken token, Func<T> operation)
        {
            string mutexName = "Local\\AIUnityMCPServer.Storage." + ManagedSessionFiles.HashText(Path.GetFullPath(StorageScope).ToLowerInvariant()).Substring(0, 24);
            using (var mutex = new Mutex(false, mutexName))
            {
                bool acquired = false;
                try
                {
                    while (!acquired)
                    {
                        token.ThrowIfCancellationRequested();
                        try { acquired = mutex.WaitOne(100); }
                        catch (AbandonedMutexException) { acquired = true; }
                    }
                    lock (storageScanLock)
                    {
                        return operation();
                    }
                }
                finally { if (acquired) mutex.ReleaseMutex(); }
            }
        }
    }
}
