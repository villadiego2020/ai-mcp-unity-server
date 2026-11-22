using System;
using System.IO;
using System.Threading;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace AIUnityMCPServer.Tests
{
    public sealed class ManagedPackageSnapshotTests
    {
        string root, source, package;

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "AIUnityMCPServer-package-" + Guid.NewGuid().ToString("N"));
            source = Path.Combine(root, "source");
            package = Path.Combine(root, "package");
            Write(source, "Assets/source.txt", "source");
            Write(source, "ProjectSettings/ProjectVersion.txt", "qualified version");
            Write(package, "package.json", "{\"name\":\"com.example.fixture\",\"version\":\"1.0.0\"}");
            Write(package, "Runtime/Keep.cs", "// Package source");
            Write(source, "Packages/manifest.json", new JObject
            {
                ["dependencies"] = new JObject { ["com.example.fixture"] = "file:" + package.Replace('\\', '/') }
            }.ToString());
        }

        [TearDown]
        public void TearDown() { if (Directory.Exists(root)) Directory.Delete(root, true); }

        [TestCase("ProjectSettings")]
        [TestCase("projectsettings")]
        [TestCase("UserSettings")]
        [TestCase("USERSETTINGS")]
        [TestCase("UnityProjectResidue~")]
        public void VendorSkipsOnlyPackageRootResidueAndItsMetadata(string name)
        {
            Write(package, name + "/MemorySettings.asset", "native settings must not be imported");
            Write(package, name + ".meta", "residue metadata");
            string destination = Path.Combine(root, "snapshot");
            ManagedSessionFiles.Snapshot(source, destination, true, CancellationToken.None);
            string vendored = Path.Combine(destination, "ManagedVendor", "com.example.fixture");
            Assert.That(Directory.Exists(Path.Combine(vendored, name)), Is.False);
            Assert.That(File.Exists(Path.Combine(vendored, name + ".meta")), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(vendored, "Runtime", "Keep.cs")), Is.EqualTo("// Package source"));
            Assert.That(File.ReadAllText(Path.Combine(destination, "ProjectSettings", "ProjectVersion.txt")), Is.EqualTo("qualified version"));
            Assert.That(File.Exists(Path.Combine(package, name, "MemorySettings.asset")), Is.True, "Original package source is never mutated.");
        }

        [Test]
        public void SnapshotPreservesNestedPackageDirectoriesAndRealProjectSettings()
        {
            Write(package, "Runtime/ProjectSettings/Keep.txt", "nested package data");
            Write(package, "Runtime/ProjectSettings.meta", "nested metadata");
            Write(source, "Assets/UserSettings/Keep.txt", "project asset data");
            string destination = Path.Combine(root, "snapshot");
            ManagedSessionFiles.Snapshot(source, destination, true, CancellationToken.None);
            Assert.That(File.ReadAllText(Path.Combine(destination, "ManagedVendor", "com.example.fixture", "Runtime", "ProjectSettings", "Keep.txt")), Is.EqualTo("nested package data"));
            Assert.That(File.Exists(Path.Combine(destination, "ManagedVendor", "com.example.fixture", "Runtime", "ProjectSettings.meta")), Is.True);
            Assert.That(File.ReadAllText(Path.Combine(destination, "Assets", "UserSettings", "Keep.txt")), Is.EqualTo("project asset data"));
        }

        static void Write(string directory, string relative, string content)
        {
            string path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
        }
    }
}
