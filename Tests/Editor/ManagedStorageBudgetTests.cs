using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace AIUnityMCPServer.Tests
{
    public sealed class ManagedStorageBudgetTests
    {
        const long GiB = 1024L * 1024 * 1024;
        string root, main, other, mainKey, otherKey;

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "AIUnityMCPServer-storage-budget-" + Guid.NewGuid().ToString("N"));
            main = Path.Combine(root, "main"); other = Path.Combine(root, "other");
            mainKey = ManagedStorageBudget.PreferenceKeyForProject(main);
            otherKey = ManagedStorageBudget.PreferenceKeyForProject(other);
        }

        [TearDown]
        public void TearDown()
        {
            EditorPrefs.DeleteKey(mainKey); EditorPrefs.DeleteKey(otherKey);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }

        [Test]
        public void MissingPreferenceKeepsDefaultWithoutCreatingPreference()
        {
            Assert.That(EditorPrefs.HasKey(mainKey), Is.False);
            Assert.That(ManagedStorageBudget.BytesForProject(main), Is.EqualTo(64 * GiB));
            Assert.That(EditorPrefs.HasKey(mainKey), Is.False);
        }

        [TestCase(int.MinValue, 64)]
        [TestCase(0, 64)]
        [TestCase(63, 64)]
        [TestCase(64, 64)]
        [TestCase(96, 96)]
        [TestCase(128, 128)]
        [TestCase(129, 128)]
        [TestCase(int.MaxValue, 128)]
        public void StoredBudgetIsBounded(int stored, int expected)
        {
            EditorPrefs.SetInt(mainKey, stored);
            Assert.That(ManagedStorageBudget.BytesForProject(main), Is.EqualTo(expected * GiB));
        }

        [Test]
        public void EquivalentPathsShareKeyAndOtherProjectKeepsDefault()
        {
            Assert.That(ManagedStorageBudget.PreferenceKeyForProject(Path.Combine(main, ".")), Is.EqualTo(mainKey));
            Assert.That(ManagedStorageBudget.PreferenceKeyForProject(main + Path.DirectorySeparatorChar), Is.EqualTo(mainKey));
            Assert.That(ManagedStorageBudget.PreferenceKeyForProject(Path.GetRelativePath(Directory.GetCurrentDirectory(), main)), Is.EqualTo(mainKey));
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                Assert.That(ManagedStorageBudget.PreferenceKeyForProject(main.ToUpperInvariant()), Is.EqualTo(mainKey));
                Assert.That(ManagedStorageBudget.PreferenceKeyForProject(main.Replace('\\', '/')), Is.EqualTo(mainKey));
            }
            Assert.That(otherKey, Is.Not.EqualTo(mainKey));
            EditorPrefs.SetInt(mainKey, 96);
            Assert.That(ManagedStorageBudget.BytesForProject(main), Is.EqualTo(96 * GiB));
            Assert.That(ManagedStorageBudget.BytesForProject(other), Is.EqualTo(64 * GiB));
            Assert.That(EditorPrefs.HasKey(otherKey), Is.False);
        }

        [TestCase(64)]
        [TestCase(96)]
        [TestCase(128)]
        public void AdmissionPreservesReserveAndFreeDiskFloor(int budgetGiB)
        {
            long budget = budgetGiB * GiB;
            Assert.DoesNotThrow(() => ManagedSessionManager.ValidateStorageAdmission(budget - 16 * GiB, 17 * GiB, budget));
            var error = Assert.Throws<InvalidOperationException>(() => ManagedSessionManager.ValidateStorageAdmission(budget - 16 * GiB + 1, 17 * GiB, budget));
            StringAssert.Contains("shared " + budgetGiB + " GiB budget", error.Message);
            Assert.Throws<InvalidOperationException>(() => ManagedSessionManager.ValidateStorageAdmission(0, 17 * GiB - 1, budget));
            Assert.Throws<InvalidOperationException>(() => ManagedSessionManager.ValidateStorageAdmission(49 * GiB, 17 * GiB));
        }

        [TestCase(64, 64, true)]
        [TestCase(96, 64, false)]
        [TestCase(96, 95, false)]
        [TestCase(96, 96, true)]
        [TestCase(128, 128, true)]
        [TestCase(96, -1, true)]
        [TestCase(128, -1, true)]
        public void RunningBudgetUsesProjectSettingAndLowDiskSentinel(int budgetGiB, int measuredGiB, bool cancelled)
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("Managed storage is Windows-only.");
            EditorPrefs.SetInt(mainKey, budgetGiB);
            Directory.CreateDirectory(main);
            var manager = new ManagedSessionManager(main, "unused", "test", Path.Combine(root, "storage"));
            var state = (ManagedSessionState)typeof(ManagedSessionManager).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manager);
            string source = Path.Combine(main, "unpublished.txt"); File.WriteAllText(source, "preserve source");
            var session = new ManagedSessionRecord { id = "owner", state = "ready", workspace = main };
            state.sessions.Add(session);
            var build = new ManagedBuildRecord { id = "building", sessionId = session.id, state = "building", pid = 0 };
            state.builds.Add(build);
            var run = new ManagedRunRecord { id = "running", sessionId = session.id, jobId = "previous-build", state = "running" };
            state.runs.Add(run);
            // Keep the unit fixture synchronous: do not launch a real storage scan or build.
            typeof(ManagedSessionManager).GetField("nextStorageMeasurement", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(manager, long.MaxValue);
            typeof(ManagedSessionManager).GetField("storageMeasurement", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(manager, Task.FromResult(measuredGiB < 0 ? long.MaxValue : measuredGiB * GiB));
            typeof(ManagedSessionManager).GetMethod("TickStorageBudget", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(manager, null);
            Assert.That(build.state, Is.EqualTo(cancelled ? "cancelled" : "building"));
            Assert.That(build.error, Is.EqualTo(cancelled ? "global_storage_budget" : null));
            Assert.That(run.state, Is.EqualTo("running")); Assert.That(session.state, Is.EqualTo("ready"));
            Assert.That(File.ReadAllText(source), Is.EqualTo("preserve source"));
        }
    }
}
