using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace AIUnityMCPServer.Tests
{
    public sealed class ManagedBuildTimeoutTests
    {
        string root, main, other, mainKey, otherKey;

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "AIUnityMCPServer-timeout-" + Guid.NewGuid().ToString("N"));
            main = Path.Combine(root, "main");
            other = Path.Combine(root, "other");
            mainKey = ManagedBuildTimeout.PreferenceKeyForProject(main);
            otherKey = ManagedBuildTimeout.PreferenceKeyForProject(other);
        }

        [TearDown]
        public void TearDown()
        {
            EditorPrefs.DeleteKey(mainKey);
            EditorPrefs.DeleteKey(otherKey);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }

        [Test]
        public void MissingProjectPreferenceKeepsTwentyMinutesWithoutCreatingPreference()
        {
            Assert.That(EditorPrefs.HasKey(mainKey), Is.False);
            Assert.That(ManagedBuildTimeout.MinutesForProject(main), Is.EqualTo(20));
            Assert.That(ManagedBuildTimeout.DeadlineForProject(main, 1234), Is.EqualTo(1201234L));
            Assert.That(EditorPrefs.HasKey(mainKey), Is.False);
        }

        [TestCase(int.MinValue, 20)]
        [TestCase(0, 20)]
        [TestCase(19, 20)]
        [TestCase(20, 20)]
        [TestCase(90, 90)]
        [TestCase(120, 120)]
        [TestCase(121, 120)]
        [TestCase(int.MaxValue, 120)]
        public void StoredMinutesAreBounded(int stored, int expected)
        {
            EditorPrefs.SetInt(mainKey, stored);
            Assert.That(ManagedBuildTimeout.MinutesForProject(main), Is.EqualTo(expected));
            Assert.That(ManagedBuildTimeout.DeadlineForProject(main, 1000), Is.EqualTo(1000L + expected * 60000L));
        }

        [Test]
        public void EquivalentAbsoluteRelativeAndTrailingSeparatorPathsShareKey()
        {
            string absolute = Path.GetFullPath(main);
            Assert.That(ManagedBuildTimeout.PreferenceKeyForProject(Path.Combine(main, ".")), Is.EqualTo(mainKey));
            Assert.That(ManagedBuildTimeout.PreferenceKeyForProject(absolute + Path.DirectorySeparatorChar), Is.EqualTo(mainKey));
            string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), absolute);
            Assert.That(ManagedBuildTimeout.PreferenceKeyForProject(relative), Is.EqualTo(mainKey));
        }

        [Test]
        public void WindowsCaseAndSlashVariantsShareKey()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("Windows path equivalence applies to the managed Windows host.");
            Assert.That(ManagedBuildTimeout.PreferenceKeyForProject(main.ToUpperInvariant()), Is.EqualTo(mainKey));
            Assert.That(ManagedBuildTimeout.PreferenceKeyForProject(main.Replace('\\', '/')), Is.EqualTo(mainKey));
        }

        [Test]
        public void PreferenceIsProjectIsolated()
        {
            Assert.That(otherKey, Is.Not.EqualTo(mainKey));
            EditorPrefs.SetInt(mainKey, 90);
            Assert.That(ManagedBuildTimeout.MinutesForProject(main), Is.EqualTo(90));
            Assert.That(ManagedBuildTimeout.MinutesForProject(other), Is.EqualTo(20));
            EditorPrefs.SetInt(otherKey, 120);
            Assert.That(ManagedBuildTimeout.MinutesForProject(main), Is.EqualTo(90));
            Assert.That(ManagedBuildTimeout.MinutesForProject(other), Is.EqualTo(120));
        }

        [Test]
        public void AdmittedBuildCapturesDeadlineAndPreferenceChangesDoNotRewriteIt()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("Managed admission storage is Windows-only.");
            Directory.CreateDirectory(Path.Combine(main, "Assets"));
            string storage = Path.Combine(root, "storage");
            var manager = new ManagedSessionManager(main, "unused", "6000.0.75f1", storage);
            var state = (ManagedSessionState)typeof(ManagedSessionManager).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manager);
            string capability = ManagedSessionFiles.NewCapability();
            state.sessions.Add(new ManagedSessionRecord { id = "session-timeout-test", state = "ready", workspace = main,
                capabilityHash = ManagedSessionFiles.HashText(capability), leaseUntil = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3600000 });
            // Hold the queue behind an in-memory Main operation: no snapshot tasks, builds or Players may start.
            state.mainOperations.Add(new ManagedMainOperationRecord { id = "op-timeout-fixture", state = "queued", workOrder = 0 });
            try
            {
                var request = new JObject { ["action"] = "start", ["sessionId"] = "session-timeout-test", ["capability"] = capability, ["requestId"] = "first-build" };
                long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                JObject first = manager.Execute("build", request);
                Assert.That(first.Property("error"), Is.Null, first.ToString());
                var original = manager.Builds.Single();
                Assert.That(original.state, Is.EqualTo("snapshot_queued"));
                Assert.That(original.created, Is.InRange(before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                Assert.That(original.deadline - original.created, Is.EqualTo(1200000L));
                Assert.That(first.Value<long>("createdUnixMs"), Is.EqualTo(original.created));
                Assert.That(first.Value<long>("deadlineUnixMs"), Is.EqualTo(original.deadline));
                long captured = original.deadline;

                EditorPrefs.SetInt(mainKey, 90);
                JObject retry = manager.Execute("build", request);
                Assert.That(retry.Value<long>("deadlineUnixMs"), Is.EqualTo(captured), "An idempotent retry must preserve the original receipt.");
                JObject status = manager.Execute("build", new JObject { ["action"] = "status", ["sessionId"] = "session-timeout-test", ["capability"] = capability });
                Assert.That(status["builds"][0].Value<long>("deadlineUnixMs"), Is.EqualTo(captured));
                manager.Execute("build", new JObject { ["action"] = "cancel", ["sessionId"] = "session-timeout-test", ["capability"] = capability, ["jobId"] = original.id });
                Assert.That(original.deadline, Is.EqualTo(captured));

                request["requestId"] = "second-build";
                JObject second = manager.Execute("build", request);
                Assert.That(second.Property("error"), Is.Null, second.ToString());
                var next = manager.Builds.Single(item => item.id != original.id);
                Assert.That(next.state, Is.EqualTo("snapshot_queued"));
                Assert.That(next.deadline - next.created, Is.EqualTo(5400000L));
                Assert.That(original.deadline, Is.EqualTo(captured), "A later admission must not extend an older build.");

                state.mainOperations.Clear();
                manager.BeforeReload();
                EditorPrefs.SetInt(mainKey, 120);
                var recovered = new ManagedSessionManager(main, "unused", "6000.0.75f1", storage);
                Assert.That(recovered.Builds.Single(item => item.id == original.id).deadline, Is.EqualTo(captured));
                Assert.That(recovered.Builds.Single(item => item.id == next.id).deadline, Is.EqualTo(next.deadline), "Recovery must use saved deadlines, not current preferences.");
            }
            finally
            {
                state.mainOperations.Clear();
                manager.BeforeReload();
            }
        }
    }
}
