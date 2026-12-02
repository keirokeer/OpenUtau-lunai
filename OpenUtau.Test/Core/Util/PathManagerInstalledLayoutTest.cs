using System;
using System.IO;
using OpenUtau.Core;
using Xunit;

namespace OpenUtau.Test.Core.Util {
    public class PathManagerInstalledLayoutTest {
        [Fact]
        public void DetectsNsisInstalledTxt() {
            string root = Path.Combine(Path.GetTempPath(), "ou-inst-" + Path.GetRandomFileName());
            Directory.CreateDirectory(root);
            try {
                File.WriteAllText(Path.Combine(root, "installed.txt"), "yes");
                Assert.True(PathManager.IsWindowsInstalledLayout(root));
            } finally {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void DetectsVelopackUpdateExeInParent() {
            string pack = Path.Combine(Path.GetTempPath(), "ou-vp-" + Path.GetRandomFileName());
            string current = Path.Combine(pack, "current");
            Directory.CreateDirectory(current);
            try {
                File.WriteAllText(Path.Combine(pack, "Update.exe"), "fake");
                // Velopack Setup: exe lives in current\, Update.exe sits one level up (no .portable).
                Assert.True(PathManager.IsWindowsInstalledLayout(current));
                Assert.True(PathManager.IsWindowsInstalledLayout(pack));
                Assert.False(PathManager.IsVelopackPortableLayout(current));
            } finally {
                Directory.Delete(pack, recursive: true);
            }
        }

        [Fact]
        public void VelopackPortableMarkerIsNotInstalledAndKeepsDataOutsideCurrent() {
            string pack = Path.Combine(Path.GetTempPath(), "ou-vp-port-" + Path.GetRandomFileName());
            string current = Path.Combine(pack, "current");
            Directory.CreateDirectory(current);
            try {
                File.WriteAllText(Path.Combine(pack, "Update.exe"), "fake");
                File.WriteAllBytes(Path.Combine(pack, ".portable"), Array.Empty<byte>());
                Assert.True(PathManager.IsVelopackPortableLayout(current));
                Assert.False(PathManager.IsWindowsInstalledLayout(current));
                Assert.True(PathManager.TryGetVelopackPortableRoot(current, out var root));
                Assert.Equal(pack, root);
                Assert.Equal(
                    Path.Combine(pack, PathManager.PortableDataFolderName),
                    PathManager.ResolveWindowsPortableDataPath(current));
            } finally {
                Directory.Delete(pack, recursive: true);
            }
        }

        [Fact]
        public void PortableWithoutMarkersIsNotInstalled() {
            string root = Path.Combine(Path.GetTempPath(), "ou-port-" + Path.GetRandomFileName());
            Directory.CreateDirectory(root);
            try {
                Assert.False(PathManager.IsWindowsInstalledLayout(root));
            } finally {
                Directory.Delete(root, recursive: true);
            }
        }

        [Theory]
        [InlineData("net8.0-windows", true)]
        [InlineData("net10.0-windows", true)]
        [InlineData("net10.0", true)]
        [InlineData("Debug", false)]
        [InlineData("OpenUtau-Lunai-Data", false)]
        public void DetectsDotnetTfmOutputFolderNames(string name, bool expected) {
            Assert.Equal(expected, PathManager.IsDotnetTfmOutputFolderName(name));
        }

        [Fact]
        public void PortableDataPathUsesStableFolderBesideTfmOutput() {
            string config = Path.Combine(Path.GetTempPath(), "ou-tfm-" + Path.GetRandomFileName());
            string tfm = Path.Combine(config, "net10.0-windows");
            Directory.CreateDirectory(tfm);
            try {
                string data = PathManager.ResolveWindowsPortableDataPath(tfm);
                Assert.Equal(Path.Combine(config, PathManager.PortableDataFolderName), data);
            } finally {
                Directory.Delete(config, recursive: true);
            }
        }

        [Fact]
        public void PortableZipLayoutKeepsDataNextToExe() {
            string root = Path.Combine(Path.GetTempPath(), "ou-zip-" + Path.GetRandomFileName());
            Directory.CreateDirectory(root);
            try {
                Assert.Equal(root, PathManager.ResolveWindowsPortableDataPath(root));
            } finally {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void ReleasePublishFolderWinX64IsNotTfmDataRedirect() {
            // release-lunai.yml: dotnet publish -o bin/win-x64 — must keep prefs next to exe on update.
            string root = Path.Combine(Path.GetTempPath(), "ou-pub-" + Path.GetRandomFileName(), "win-x64");
            Directory.CreateDirectory(root);
            try {
                Assert.False(PathManager.IsDotnetTfmOutputFolderName(Path.GetFileName(root)));
                Assert.Equal(root, PathManager.ResolveWindowsPortableDataPath(root));
                Assert.False(PathManager.IsPortableTfmSiblingDataPath(root));
            } finally {
                Directory.Delete(Path.GetDirectoryName(root)!, recursive: true);
            }
        }

        [Fact]
        public void DocumentsLunaiPathIsNotTfmMigrationTarget() {
            string docs = Path.Combine(Path.GetTempPath(), "Docs-" + Path.GetRandomFileName(), "OpenUtau-Lunai");
            Assert.False(PathManager.IsPortableTfmSiblingDataPath(docs));
            Assert.False(PathManager.IsPortableTfmSiblingDataPath(
                Path.Combine(Path.GetTempPath(), "OpenUtau")));
        }
    }
}
