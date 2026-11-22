using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace AIUnityMCPServer.Tests
{
    public sealed class ManagedBuildCacheTests
    {
        string root, project;

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "AIUnityMCPServer-cache-" + Guid.NewGuid().ToString("N"));
            project = Path.Combine(root, "b-0123456789abcdef", "project");
            Directory.CreateDirectory(Path.Combine(project, "Library", "nested"));
            File.WriteAllText(Path.Combine(project, "Library", "nested", "import.bin"), "reproducible");
        }

        [TearDown]
        public void TearDown() { if (Directory.Exists(root)) Directory.Delete(root, true); }

        [Test]
        public void RemovesOnlyLibraryAndIsIdempotent()
        {
            foreach (string folder in new[] { "Assets", "Packages", "ProjectSettings", "UserSettings" })
            {
                Directory.CreateDirectory(Path.Combine(project, folder));
                File.WriteAllText(Path.Combine(project, folder, "keep.txt"), folder);
            }
            string artifact = Path.Combine(root, "b-0123456789abcdef", "artifact");
            Directory.CreateDirectory(artifact);
            File.WriteAllText(Path.Combine(artifact, "Game.exe"), "retained");
            ManagedBuildCache.RemoveLibrary(root, project);
            ManagedBuildCache.RemoveLibrary(root, project);
            Assert.That(Directory.Exists(Path.Combine(project, "Library")), Is.False);
            foreach (string folder in new[] { "Assets", "Packages", "ProjectSettings", "UserSettings" })
                Assert.That(File.ReadAllText(Path.Combine(project, folder, "keep.txt")), Is.EqualTo(folder));
            Assert.That(File.ReadAllText(Path.Combine(artifact, "Game.exe")), Is.EqualTo("retained"));
        }

        [Test]
        public void OpenUnityLockPreventsCleanup()
        {
            Directory.CreateDirectory(Path.Combine(project, "Temp"));
            using (new FileStream(Path.Combine(project, "Temp", "UnityLockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                Assert.Throws<IOException>(() => ManagedBuildCache.RemoveLibrary(root, project));
            Assert.That(File.Exists(Path.Combine(project, "Library", "nested", "import.bin")), Is.True);
        }

        [Test]
        public void RejectsSiblingRootAndWorkspace()
        {
            Assert.Throws<InvalidDataException>(() => ManagedBuildCache.RemoveLibrary(root + "-sibling", project));
            string workspace = Path.Combine(root, "w-0123456789abcdef", "project");
            Directory.CreateDirectory(workspace);
            Assert.Throws<InvalidDataException>(() => ManagedBuildCache.RemoveLibrary(root, workspace));
        }

        [Test]
        public void ExistingBuildRecordsDoNotOptIntoCacheDeletion()
        {
            var oldRecord = Newtonsoft.Json.JsonConvert.DeserializeObject<ManagedBuildRecord>("{\"state\":\"succeeded\"}");
            Assert.That(oldRecord.reclaimImportCache, Is.False);
            var optedIn = Newtonsoft.Json.JsonConvert.DeserializeObject<ManagedBuildRecord>("{\"reclaimImportCache\":true}");
            Assert.That(optedIn.reclaimImportCache, Is.True);
        }

        [Test]
        public void TerminalBuildSnapshotCleanupPreservesWorkspaceArtifactAndWorkerLog()
        {
            string workspace = Path.Combine(root, "w-0123456789abcdef", "Assets");
            Directory.CreateDirectory(workspace);
            File.WriteAllText(Path.Combine(workspace, "private.txt"), "unpublished source");
            string buildRoot = Path.GetDirectoryName(project);
            string artifact = Path.Combine(buildRoot, "artifact");
            Directory.CreateDirectory(artifact);
            File.WriteAllText(Path.Combine(artifact, "Game.exe"), "retained player");
            File.WriteAllText(Path.Combine(buildRoot, "worker.log"), "diagnostic evidence");
            Directory.CreateDirectory(Path.Combine(project, "Assets"));
            File.WriteAllText(Path.Combine(project, "Assets", "copy.txt"), "disposable snapshot");

            ManagedBuildCache.RemoveBuildData(root, project, false);

            Assert.That(Directory.Exists(Path.Combine(project, "Assets")), Is.False);
            Assert.That(Directory.Exists(Path.Combine(project, "Library")), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(workspace, "private.txt")), Is.EqualTo("unpublished source"));
            Assert.That(File.ReadAllText(Path.Combine(artifact, "Game.exe")), Is.EqualTo("retained player"));
            Assert.That(File.ReadAllText(Path.Combine(buildRoot, "worker.log")), Is.EqualTo("diagnostic evidence"));

            ManagedBuildCache.RemoveBuildData(root, project, true);
            ManagedBuildCache.RemoveBuildData(root, project, true);
            Assert.That(Directory.Exists(artifact), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(workspace, "private.txt")), Is.EqualTo("unpublished source"));
        }

        [Test]
        public void BuildDataCleanupRejectsWorkspaceAndExclusiveLock()
        {
            string workspace = Path.Combine(root, "w-0123456789abcdef", "project");
            Directory.CreateDirectory(workspace);
            Assert.Throws<InvalidDataException>(() => ManagedBuildCache.RemoveBuildData(root, workspace, true));
            Directory.CreateDirectory(Path.Combine(project, "Temp"));
            using (new FileStream(Path.Combine(project, "Temp", "UnityLockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                Assert.Throws<IOException>(() => ManagedBuildCache.RemoveBuildData(root, project, true));
            Assert.That(File.Exists(Path.Combine(project, "Library", "nested", "import.bin")), Is.True);
        }

        [Test]
        public void ArtifactPolicyRetainsLatestAndPinnedBuilds()
        {
            var session = new ManagedSessionRecord { id = "owner", state = "ready" };
            var old = new ManagedBuildRecord { sessionId = session.id, state = "succeeded", created = 1 };
            var latest = new ManagedBuildRecord { sessionId = session.id, state = "succeeded", created = 2 };
            var builds = new[] { old, latest };
            Assert.That(ManagedSessionManager.ShouldReclaimArtifact(session, old, builds, false), Is.True);
            Assert.That(ManagedSessionManager.ShouldReclaimArtifact(session, old, builds, true), Is.False);
            Assert.That(ManagedSessionManager.ShouldReclaimArtifact(session, latest, builds, false), Is.False);
            session.state = "closed";
            Assert.That(ManagedSessionManager.ShouldReclaimArtifact(session, latest, builds, false), Is.True);
            Assert.That(ManagedSessionManager.ShouldReclaimArtifact(session, latest, builds, true), Is.False);
            latest.state = "building";
            Assert.That(ManagedSessionManager.ShouldReclaimArtifact(session, latest, builds, false), Is.False);
        }

        [Test]
        public void AdmissionReservesSnapshotHeadroomAtExactBoundaries()
        {
            long limit = ManagedSessionFiles.MaximumRetainedBytes;
            long reserve = ManagedSessionFiles.MaximumSnapshotBytes;
            long free = reserve + 1024L * 1024 * 1024;
            Assert.DoesNotThrow(() => ManagedSessionManager.ValidateStorageAdmission(limit - reserve, free));
            Assert.Throws<InvalidOperationException>(() => ManagedSessionManager.ValidateStorageAdmission(limit - reserve + 1, free));
            Assert.Throws<InvalidOperationException>(() => ManagedSessionManager.ValidateStorageAdmission(0, free - 1));
        }

        [Test]
        public void MeasurementIncludesSiblingProjectsAndHonorsCancellation()
        {
            string a = Path.Combine(root, "project-a");
            string b = Path.Combine(root, "project-b");
            Directory.CreateDirectory(a); Directory.CreateDirectory(b);
            File.WriteAllBytes(Path.Combine(a, "a.bin"), new byte[17]);
            File.WriteAllBytes(Path.Combine(b, "b.bin"), new byte[23]);
            Assert.That(ManagedSessionManager.MeasureStorage(root, CancellationToken.None), Is.EqualTo(52));
            Assert.Throws<OperationCanceledException>(() => ManagedSessionManager.MeasureStorage(root, new CancellationToken(true)));
        }

        [Test]
        public void ManagerChurnRetainsPinnedArtifactAndWorkspaceUntilRunEnds()
        {
            string main = Path.Combine(root, "main");
            Directory.CreateDirectory(Path.Combine(main, "Assets"));
            Directory.CreateDirectory(Path.Combine(main, "Packages"));
            Directory.CreateDirectory(Path.Combine(main, "ProjectSettings"));
            var manager = new ManagedSessionManager(main, "unused", "test", root);
            var state = (ManagedSessionState)typeof(ManagedSessionManager).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manager);
            string workspace = Path.Combine(root, "w-0123456789abcdef");
            Directory.CreateDirectory(Path.Combine(workspace, "Assets"));
            string source = Path.Combine(workspace, "Assets", "private.txt");
            File.WriteAllText(source, "keep unpublished source");
            var session = new ManagedSessionRecord { id = "session-fixture", state = "ready", workspace = workspace };
            state.sessions.Add(session);
            ManagedBuildRecord latest = null;
            for (int i = 0; i < 3; i++)
            {
                string buildRoot = Path.Combine(root, "b-" + (i + 1).ToString("x16"));
                var build = new ManagedBuildRecord { id = "build-" + i, sessionId = session.id, state = "succeeded", created = i + 1,
                    project = Path.Combine(buildRoot, "project"), output = Path.Combine(buildRoot, "artifact", "Game.exe"), reclaimImportCache = true };
                Directory.CreateDirectory(Path.Combine(build.project, "Assets"));
                File.WriteAllText(Path.Combine(build.project, "Assets", "copy.txt"), "snapshot");
                Directory.CreateDirectory(Path.GetDirectoryName(build.output));
                File.WriteAllText(build.output, "player");
                state.builds.Add(build);
                DrainCleanup(manager);
                Assert.That(build.snapshotReclaimed, Is.True);
                Assert.That(File.Exists(build.output), Is.True);
                if (latest != null) Assert.That(latest.artifactReclaimed, Is.True);
                latest = build;
            }
            var run = new ManagedRunRecord { id = "run-fixture", sessionId = session.id, jobId = latest.id, state = "running", executable = latest.output };
            state.runs.Add(run);
            session.state = "closed";
            DrainCleanup(manager);
            Assert.That(File.Exists(latest.output), Is.True);
            run.state = "closed";
            DrainCleanup(manager);
            Assert.That(latest.artifactReclaimed, Is.True);
            Assert.That(File.Exists(latest.output), Is.False);
            Assert.That(File.ReadAllText(source), Is.EqualTo("keep unpublished source"));
            var launch = typeof(ManagedSessionManager).GetMethod("Launch", BindingFlags.Instance | BindingFlags.NonPublic);
            var result = (Newtonsoft.Json.Linq.JObject)launch.Invoke(manager, new object[] { session, latest, new Newtonsoft.Json.Linq.JObject() });
            Assert.That(result.Value<string>("code"), Is.EqualTo("ARTIFACT_RECLAIMED"));
        }

        static void DrainCleanup(ManagedSessionManager manager)
        {
            var tick = typeof(ManagedSessionManager).GetMethod("TickBuildCaches", BindingFlags.Instance | BindingFlags.NonPublic);
            var taskField = typeof(ManagedSessionManager).GetField("cacheCleanup", BindingFlags.Instance | BindingFlags.NonPublic);
            for (int i = 0; i < 20; i++)
            {
                tick.Invoke(manager, null);
                var task = (Task)taskField.GetValue(manager);
                if (task == null) return;
                Assert.That(task.Wait(10000), Is.True, "Cleanup must finish within fixture deadline.");
            }
            Assert.Fail("Cleanup did not drain within twenty operations.");
        }

        [Test]
        public void FailedCleanupBacksOffThenRetriesWithoutLosingPendingMarker()
        {
            string main = Path.Combine(root, "main"); Directory.CreateDirectory(main);
            var manager = new ManagedSessionManager(main, "unused", "test", root);
            var state = (ManagedSessionState)typeof(ManagedSessionManager).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manager);
            var owner = new ManagedSessionRecord { id = "owner", state = "closed" }; state.sessions.Add(owner);
            var build = new ManagedBuildRecord { id = "build", sessionId = owner.id, state = "succeeded", project = project, reclaimImportCache = true };
            state.builds.Add(build);
            var tick = typeof(ManagedSessionManager).GetMethod("TickBuildCaches", BindingFlags.Instance | BindingFlags.NonPublic);
            var taskField = typeof(ManagedSessionManager).GetField("cacheCleanup", BindingFlags.Instance | BindingFlags.NonPublic);
            Directory.CreateDirectory(Path.Combine(project, "Temp"));
            var previousHandler = UnityEngine.Debug.unityLogger.logHandler;
            UnityEngine.Debug.unityLogger.logHandler = new ManagedLogHandler();
            try
            {
                object retry;
                using (new FileStream(Path.Combine(project, "Temp", "UnityLockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    tick.Invoke(manager, null);
                    Assert.That(build.artifactReclaimPending, Is.True);
                    var persisted = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(root, "registry.json")));
                    Assert.That(persisted["builds"][0].Value<bool>("artifactReclaimPending"), Is.True);
                    var task = (Task)taskField.GetValue(manager);
                    Assert.That(SpinWait.SpinUntil(() => task.IsCompleted, 10000), Is.True);
                    Assert.That(task.IsFaulted, Is.True);
                    tick.Invoke(manager, null);
                    var retries = (System.Collections.IDictionary)typeof(ManagedSessionManager).GetField("storageRetries", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manager);
                    retry = retries[build.id];
                    Assert.That((int)retry.GetType().GetField("attempts", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(retry), Is.EqualTo(1));
                    Assert.That((long)retry.GetType().GetField("after", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(retry), Is.GreaterThan(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    tick.Invoke(manager, null);
                    Assert.That(taskField.GetValue(manager), Is.Null, "Immediate retry must honor backoff.");
                }
                retry.GetType().GetField("after", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(retry, 0L);
                DrainCleanup(manager);
                Assert.That(build.snapshotReclaimed && build.artifactReclaimed, Is.True);
                Assert.That(build.artifactReclaimPending, Is.False);
            }
            finally { UnityEngine.Debug.unityLogger.logHandler = previousHandler; }
        }

        sealed class ManagedLogHandler : UnityEngine.ILogHandler
        {
            public void LogFormat(UnityEngine.LogType type, UnityEngine.Object context, string format, params object[] args) { }
            public void LogException(Exception exception, UnityEngine.Object context) { throw exception; }
        }

        [Test]
        public void StorageMutexSerializesManagerInstancesAndAllowsCancellation()
        {
            string main = Path.Combine(root, "main"); Directory.CreateDirectory(main);
            var first = new ManagedSessionManager(main, "unused", "test", root);
            var second = new ManagedSessionManager(main, "unused", "test", root);
            var storageLock = typeof(ManagedSessionManager).GetMethod("WithStorageLock", BindingFlags.Instance | BindingFlags.NonPublic).MakeGenericMethod(typeof(bool));
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var cancellation = new CancellationTokenSource())
            {
                var held = Task.Run(() => storageLock.Invoke(first, new object[] { CancellationToken.None, new Func<bool>(() => { entered.Set(); release.Wait(); return true; }) }));
                Assert.That(entered.Wait(10000), Is.True);
                bool secondEntered = false;
                try
                {
                    var blocked = Task.Run(() => storageLock.Invoke(second, new object[] { cancellation.Token, new Func<bool>(() => { secondEntered = true; return true; }) }));
                    Assert.That(blocked.Wait(200), Is.False);
                    cancellation.Cancel();
                    Assert.That(SpinWait.SpinUntil(() => blocked.IsCompleted, 5000), Is.True);
                    Assert.That(blocked.Exception.InnerExceptions.Single().InnerException, Is.InstanceOf<OperationCanceledException>());
                    Assert.That(secondEntered, Is.False);
                }
                finally { release.Set(); Assert.That(held.Wait(10000), Is.True); }
            }
        }

        [Test]
        public void OverBudgetMeasurementCancelsBuildAndPreservesPlayerAndSource()
        {
            string main = Path.Combine(root, "main"); Directory.CreateDirectory(main);
            var manager = new ManagedSessionManager(main, "unused", "test", root);
            var state = (ManagedSessionState)typeof(ManagedSessionManager).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manager);
            string source = Path.Combine(main, "unpublished.txt");
            File.WriteAllText(source, "preserve source");
            var session = new ManagedSessionRecord { id = "owner", state = "ready", workspace = main };
            state.sessions.Add(session);
            var build = new ManagedBuildRecord { id = "building", sessionId = session.id, state = "building", pid = 0 };
            state.builds.Add(build);
            var run = new ManagedRunRecord { id = "running", sessionId = session.id, jobId = "previous-build", state = "running" };
            state.runs.Add(run);
            typeof(ManagedSessionManager).GetField("storageMeasurement", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(manager, Task.FromResult(ManagedSessionFiles.MaximumRetainedBytes));
            typeof(ManagedSessionManager).GetMethod("TickStorageBudget", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(manager, null);
            Assert.That(build.state, Is.EqualTo("cancelled"));
            Assert.That(build.error, Is.EqualTo("global_storage_budget"));
            Assert.That(run.state, Is.EqualTo("running"));
            Assert.That(session.state, Is.EqualTo("ready"));
            Assert.That(File.ReadAllText(source), Is.EqualTo("preserve source"));
        }
    }
}
