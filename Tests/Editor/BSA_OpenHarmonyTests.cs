// Better Streaming Assets - OpenHarmony HAP & Rawfile Unit Tests

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Better.StreamingAssets
{
    public class OpenHarmonyHapTests
    {
        private string m_tempDir;
        private string m_hapPath;

        private readonly Dictionary<string, byte[]> m_expectedFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        [SetUp]
        public void SetUp()
        {
            m_tempDir = Path.Combine(Path.GetTempPath(), "bsa_oh_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(m_tempDir);
            m_hapPath = Path.Combine(m_tempDir, "entry.hap");
            m_expectedFiles.Clear();

            var rng = new Random(42);
            byte[] binaryPayload = new byte[128 * 1024 + 37];
            rng.NextBytes(binaryPayload);

            m_expectedFiles["root.txt"] = Encoding.UTF8.GetBytes("hello openharmony\nsecond line\nthird line");
            m_expectedFiles["Config/GameSettings.xml"] = Encoding.UTF8.GetBytes("<settings><fps>60</fps></settings>");
            m_expectedFiles["Config/Sub/deep.bytes"] = binaryPayload;
            m_expectedFiles["配置表/技能配置.json"] = Encoding.UTF8.GetBytes("{\"skillId\":1001,\"name\":\"火球术\"}");
            m_expectedFiles["Deflated/compressed_note.txt"] = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("compressible-content-", 500)));
            m_expectedFiles["empty.bin"] = new byte[0];

            using (var fs = File.Create(m_hapPath))
            using (var zip = new System.IO.Compression.ZipArchive(fs, ZipArchiveMode.Create))
            {
                // Non-StreamingAssets HAP files that must be ignored
                WriteZipEntry(zip, "module.json", Encoding.UTF8.GetBytes("{\"module\":{\"name\":\"entry\"}}"), CompressionLevel.Optimal);
                WriteZipEntry(zip, "ets/modules.abc", new byte[] { 1, 2, 3, 4 }, CompressionLevel.NoCompression);
                WriteZipEntry(zip, "resources/rawfile/Data/boot.config", Encoding.UTF8.GetBytes("gfx-enable-gfx-jobs=1"), CompressionLevel.NoCompression);

                foreach (var kv in m_expectedFiles)
                {
                    bool deflated = kv.Key.StartsWith("Deflated/", StringComparison.Ordinal);
                    WriteZipEntry(
                        zip,
                        "resources/rawfile/Data/StreamingAssets/" + kv.Key,
                        kv.Value,
                        deflated ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
                }
            }

#if UNITY_EDITOR
            BetterStreamingAssets.InitializeWithExternalHap(m_hapPath);
#else
            BetterStreamingAssets.Initialize(
                m_hapPath,
                "jar:file://" + m_hapPath + "!/resources/rawfile/Data/StreamingAssets");
#endif
        }

        [TearDown]
        public void TearDown()
        {
            if (!string.IsNullOrEmpty(m_tempDir) && Directory.Exists(m_tempDir))
            {
                try
                {
                    Directory.Delete(m_tempDir, recursive: true);
                }
                catch (Exception)
                {
                }
            }
        }

        private static void WriteZipEntry(System.IO.Compression.ZipArchive zip, string entryName, byte[] content, CompressionLevel level)
        {
            var entry = zip.CreateEntry(entryName, level);
            using (var s = entry.Open())
            {
                if (content.Length > 0)
                    s.Write(content, 0, content.Length);
            }
        }

        [Test]
        public void TestFileExistsAndCaseInsensitivity()
        {
            Assert.IsTrue(BetterStreamingAssets.FileExists("root.txt"));
            Assert.IsTrue(BetterStreamingAssets.FileExists("/root.txt"));
            Assert.IsTrue(BetterStreamingAssets.FileExists("Config/GameSettings.xml"));
            Assert.IsTrue(BetterStreamingAssets.FileExists("config/gamesettings.xml"));
            Assert.IsTrue(BetterStreamingAssets.FileExists("配置表/技能配置.json"));
            Assert.IsTrue(BetterStreamingAssets.FileExists("Deflated/compressed_note.txt"));
            Assert.IsTrue(BetterStreamingAssets.FileExists("empty.bin"));

            Assert.IsFalse(BetterStreamingAssets.FileExists("boot.config"));
            Assert.Throws<IOException>(() => BetterStreamingAssets.FileExists("../boot.config"));
            Assert.IsFalse(BetterStreamingAssets.FileExists("module.json"));
            Assert.IsFalse(BetterStreamingAssets.FileExists("nonexistent.txt"));
        }

        [Test]
        public void TestDirectoryExists()
        {
            Assert.IsTrue(BetterStreamingAssets.DirectoryExists("/"));
            Assert.IsTrue(BetterStreamingAssets.DirectoryExists("."));
            Assert.IsTrue(BetterStreamingAssets.DirectoryExists("Config"));
            Assert.IsTrue(BetterStreamingAssets.DirectoryExists("config"));
            Assert.IsTrue(BetterStreamingAssets.DirectoryExists("Config/Sub"));
            Assert.IsTrue(BetterStreamingAssets.DirectoryExists("配置表"));
            Assert.IsTrue(BetterStreamingAssets.DirectoryExists("Deflated"));

            Assert.IsFalse(BetterStreamingAssets.DirectoryExists("root.txt"));
            Assert.IsFalse(BetterStreamingAssets.DirectoryExists("MissingDir"));
        }

        [Test]
        public void TestGetFilesFilteringAndRecursion()
        {
            string[] allFiles = BetterStreamingAssets.GetFiles("/", "*", SearchOption.AllDirectories);
            Assert.AreEqual(m_expectedFiles.Count, allFiles.Length);

            string[] topFiles = BetterStreamingAssets.GetFiles("/", "*", SearchOption.TopDirectoryOnly);
            CollectionAssert.AreEquivalent(new[] { "root.txt", "empty.bin" }, topFiles);

            string[] configTop = BetterStreamingAssets.GetFiles("config", "*", SearchOption.TopDirectoryOnly);
            CollectionAssert.AreEquivalent(new[] { "Config/GameSettings.xml" }, configTop);

            string[] configAll = BetterStreamingAssets.GetFiles("config", "*", SearchOption.AllDirectories);
            CollectionAssert.AreEquivalent(new[] { "Config/GameSettings.xml", "Config/Sub/deep.bytes" }, configAll);

            string[] jsonFiles = BetterStreamingAssets.GetFiles("/", "*.json", SearchOption.AllDirectories);
            CollectionAssert.AreEquivalent(new[] { "配置表/技能配置.json" }, jsonFiles);

            Assert.Throws<DirectoryNotFoundException>(() => BetterStreamingAssets.GetFiles("NoSuchFolder"));
            Assert.Throws<IOException>(() => BetterStreamingAssets.GetFiles("root.txt"));
            Assert.Throws<IOException>(() => BetterStreamingAssets.GetFiles(".."));
        }

        [Test]
        public void TestReadAllBytesAndTextAndLines()
        {
            foreach (var kv in m_expectedFiles)
            {
                byte[] actual = BetterStreamingAssets.ReadAllBytes(kv.Key);
                CollectionAssert.AreEqual(kv.Value, actual, "Mismatch for " + kv.Key);
            }

            string chineseJson = BetterStreamingAssets.ReadAllText("配置表/技能配置.json");
            Assert.AreEqual("{\"skillId\":1001,\"name\":\"火球术\"}", chineseJson);

            string[] lines = BetterStreamingAssets.ReadAllLines("root.txt");
            CollectionAssert.AreEqual(new[] { "hello openharmony", "second line", "third line" }, lines);

            Assert.Throws<FileNotFoundException>(() => BetterStreamingAssets.ReadAllBytes("missing.file"));
        }

        [Test]
        public void TestOpenReadSeekingAndConcurrentThreads()
        {
            byte[] expected = m_expectedFiles["Config/Sub/deep.bytes"];

            using (Stream stream = BetterStreamingAssets.OpenRead("Config/Sub/deep.bytes"))
            {
                Assert.IsTrue(stream.CanRead);
                Assert.IsTrue(stream.CanSeek);
                Assert.IsFalse(stream.CanWrite);
                Assert.AreEqual((long)expected.Length, stream.Length);

                byte[] tail = new byte[25];
                stream.Seek(-25, SeekOrigin.End);
                int read = stream.Read(tail, 0, tail.Length);
                Assert.AreEqual(25, read);
                CollectionAssert.AreEqual(expected.Skip(expected.Length - 25).ToArray(), tail);

                byte[] middle = new byte[64];
                stream.Seek(1024, SeekOrigin.Begin);
                read = stream.Read(middle, 0, middle.Length);
                Assert.AreEqual(64, read);
                CollectionAssert.AreEqual(expected.Skip(1024).Take(64).ToArray(), middle);
            }

            // Concurrent multi-threaded random-offset reads
            Parallel.For(0, 32, workerId =>
            {
                using (Stream s = BetterStreamingAssets.OpenRead("Config/Sub/deep.bytes"))
                {
                    int sliceOffset = (workerId * 3137) % (expected.Length - 256);
                    s.Seek(sliceOffset, SeekOrigin.Begin);
                    byte[] slice = new byte[256];
                    int total = 0;
                    while (total < slice.Length)
                    {
                        int n = s.Read(slice, total, slice.Length - total);
                        Assert.Greater(n, 0);
                        total += n;
                    }
                    for (int i = 0; i < slice.Length; ++i)
                    {
                        Assert.AreEqual(expected[sliceOffset + i], slice[i]);
                    }
                }

                byte[] deflated = BetterStreamingAssets.ReadAllBytes("Deflated/compressed_note.txt");
                Assert.AreEqual(m_expectedFiles["Deflated/compressed_note.txt"].Length, deflated.Length);
            });
        }

#if BSA_POSIX_TESTS
        [Test]
        public void TestPosixArchiveFdModeZeroPathAccess()
        {
            using (FileStream fs = File.OpenRead(m_hapPath))
            {
                int rawFd = (int)fs.SafeFileHandle.DangerousGetHandle();
                BetterStreamingAssets.OpenHarmonyImpl.InitializeWithArchiveFd(rawFd, "Data/StreamingAssets");
            }

            // Even after original FileStream is closed, dup'ed fd inside OpenHarmonyImpl serves all reads thread-safely!
            foreach (var kv in m_expectedFiles)
            {
                byte[] actual = BetterStreamingAssets.ReadAllBytes(kv.Key);
                CollectionAssert.AreEqual(kv.Value, actual, "FD mode mismatch for " + kv.Key);
            }

            byte[] expected = m_expectedFiles["Config/Sub/deep.bytes"];
            Parallel.For(0, 16, workerId =>
            {
                using (Stream s = BetterStreamingAssets.OpenRead("Config/Sub/deep.bytes"))
                {
                    int off = (workerId * 4099) % (expected.Length - 128);
                    s.Seek(off, SeekOrigin.Begin);
                    byte[] buf = new byte[128];
                    int r = s.Read(buf, 0, buf.Length);
                    Assert.AreEqual(128, r);
                    for (int i = 0; i < 128; ++i)
                        Assert.AreEqual(expected[off + i], buf[i]);
                }
            });
        }
#endif
    }
}
