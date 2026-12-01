// Better Streaming Assets - OpenHarmony (Tuanjie Engine) Implementation

#if UNITY_EDITOR || UNITY_OPENHARMONY || BSA_OPENHARMONY_TESTS
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Better.StreamingAssets;
using Better.StreamingAssets.ZipArchive;
using UnityEngine;

public static partial class BetterStreamingAssets
{
    internal static class OpenHarmonyImpl
    {
        private enum ArchiveKind
        {
            FilePath,
            PosixFd,
        }

        private struct ArchiveSource
        {
            public ArchiveKind kind;
            public string filePath;
            public int fd;
            public long fileLength;
        }

        internal enum PartKind
        {
            LooseFile,
            ArchiveStored,
            ArchiveDeflated,
            RawFileBridge,
        }

        internal struct PartInfo
        {
            public PartKind kind;
            public int archiveIndex;
            public string looseOrRawPath;
            public long size;
            public long compressedSize;
            public long offset;
            public uint crc32;
        }

        private static readonly string[] s_emptyArray = new string[0];
        private static string[] s_paths = s_emptyArray;
        private static PartInfo[] s_streamingAssets = new PartInfo[0];
        private static ArchiveSource[] s_archives = new ArchiveSource[0];
        private static string s_streamingAssetsBaseUrl = string.Empty;
        private static string s_rawfileSubDir = "Data/StreamingAssets";

        public static string s_root;

        public static void Initialize(string dataPath, string streamingAssetsPath)
        {
            ReleaseOwnedResources();

            dataPath = dataPath ?? string.Empty;
            streamingAssetsPath = streamingAssetsPath ?? string.Empty;
            s_streamingAssetsBaseUrl = streamingAssetsPath.Replace('\\', '/').TrimEnd('/');

            List<string> paths = new List<string>();
            List<PartInfo> parts = new List<PartInfo>();
            List<ArchiveSource> archives = new List<ArchiveSource>();

            bool isOpenHarmonyUri = PathUtil.TryParseOpenHarmonyStreamingAssetPath(
                streamingAssetsPath,
                out string parsedSubDir,
                out string explicitArchivePath);

            s_rawfileSubDir = isOpenHarmonyUri ? parsedSubDir : "Data/StreamingAssets";

            if (string.IsNullOrEmpty(explicitArchivePath) &&
                !string.IsNullOrEmpty(dataPath) &&
                IsHapOrHspFilePath(dataPath) &&
                File.Exists(dataPath))
            {
                explicitArchivePath = dataPath;
            }

            if (!string.IsNullOrEmpty(explicitArchivePath))
            {
                s_root = explicitArchivePath;
                TryScanArchiveByFilePath(explicitArchivePath, s_rawfileSubDir, archives, paths, parts);
            }
            else if (!isOpenHarmonyUri && !ContainsUriScheme(streamingAssetsPath) && Directory.Exists(streamingAssetsPath))
            {
                s_root = Path.GetFullPath(streamingAssetsPath).Replace('\\', '/').TrimEnd('/');
                IndexLooseDirectory(s_root, paths, parts);
            }
            else
            {
                s_root = !string.IsNullOrEmpty(s_streamingAssetsBaseUrl) ? s_streamingAssetsBaseUrl : dataPath;
                DiscoverRuntimeOpenHarmonyAssets(s_rawfileSubDir, archives, paths, parts);
            }

            s_archives = archives.ToArray();
            s_paths = paths.ToArray();
            s_streamingAssets = parts.ToArray();
        }

#if (UNITY_OPENHARMONY && !UNITY_EDITOR) || BSA_POSIX_TESTS
        internal static void InitializeWithArchiveFd(int archiveFd, string rawfileSubDir = "Data/StreamingAssets", string streamingAssetsPath = "jar:file://rawfile/Data/StreamingAssets")
        {
            if (archiveFd < 0)
                throw new ArgumentOutOfRangeException(nameof(archiveFd));

            ReleaseOwnedResources();

            s_rawfileSubDir = (rawfileSubDir ?? string.Empty).Trim('/');
            s_streamingAssetsBaseUrl = (streamingAssetsPath ?? string.Empty).Replace('\\', '/').TrimEnd('/');
            s_root = !string.IsNullOrEmpty(s_streamingAssetsBaseUrl) ? s_streamingAssetsBaseUrl : "rawfile/" + s_rawfileSubDir;

            List<string> paths = new List<string>();
            List<PartInfo> parts = new List<PartInfo>();
            List<ArchiveSource> archives = new List<ArchiveSource>();

            if (PosixFileInterop.TryGetRegularFileInfo(archiveFd, out long length, out _, out _) && length >= 22)
            {
                int dupFd = PosixFileInterop.Dup(archiveFd);
                if (dupFd >= 0)
                {
                    if (!TryScanArchiveByPosixFd(dupFd, length, s_rawfileSubDir, archives, paths, parts, keepEvenIfEmpty: true))
                    {
                        PosixFileInterop.Close(dupFd);
                    }
                }
            }

            s_archives = archives.ToArray();
            s_paths = paths.ToArray();
            s_streamingAssets = parts.ToArray();
        }
#endif

        private static void ReleaseOwnedResources()
        {
#if (UNITY_OPENHARMONY && !UNITY_EDITOR) || BSA_POSIX_TESTS
            if (s_archives != null)
            {
                for (int i = 0; i < s_archives.Length; ++i)
                {
                    if (s_archives[i].kind == ArchiveKind.PosixFd && s_archives[i].fd >= 0)
                    {
                        PosixFileInterop.Close(s_archives[i].fd);
                        s_archives[i].fd = -1;
                    }
                }
            }
#endif
            s_archives = new ArchiveSource[0];
            s_paths = s_emptyArray;
            s_streamingAssets = new PartInfo[0];
        }

        private static void DiscoverRuntimeOpenHarmonyAssets(
            string rawfileSubDir,
            List<ArchiveSource> archives,
            List<string> paths,
            List<PartInfo> parts)
        {
            HashSet<string> scannedFilePaths = new HashSet<string>(StringComparer.Ordinal);
            List<string> candidateBundleDirs = new List<string>();
            List<string> candidateArchiveFiles = new List<string>();

            string bridgeBundleDir = TryGetBundleCodeDirFromJSBridge();
            if (!string.IsNullOrEmpty(bridgeBundleDir))
                AddUniqueString(candidateBundleDirs, bridgeBundleDir.TrimEnd('/'));

            AddUniqueString(candidateBundleDirs, "/data/storage/el1/bundle");

            CollectCandidatesFromProcMaps(candidateBundleDirs, candidateArchiveFiles);

            string persistentPath = SafeGetPersistentDataPath();
            if (!PathUtil.TryExtractOpenHarmonyModuleName(persistentPath, out string preferredModule) ||
                string.IsNullOrEmpty(preferredModule))
            {
                preferredModule = "entry";
            }

            // 1. Check unpacked rawfile / resfile directories inside sandbox bundle dirs
            string subPathSuffix = string.IsNullOrEmpty(rawfileSubDir) ? string.Empty : ("/" + rawfileSubDir);
            for (int b = 0; b < candidateBundleDirs.Count; ++b)
            {
                string bundleDir = candidateBundleDirs[b];
                TryIndexUnpackedBundleDir(bundleDir + "/" + preferredModule + "/resources/rawfile" + subPathSuffix, paths, parts);
                TryIndexUnpackedBundleDir(bundleDir + "/tuanjieLib/resources/rawfile" + subPathSuffix, paths, parts);
                TryIndexUnpackedBundleDir(bundleDir + "/resources/rawfile" + subPathSuffix, paths, parts);
                TryIndexUnpackedBundleDir(bundleDir + "/" + preferredModule + "/resources/resfile" + subPathSuffix, paths, parts);

                try
                {
                    if (Directory.Exists(bundleDir))
                    {
                        string[] subDirs = Directory.GetDirectories(bundleDir);
                        for (int d = 0; d < subDirs.Length; ++d)
                        {
                            string modDir = subDirs[d].Replace('\\', '/').TrimEnd('/');
                            TryIndexUnpackedBundleDir(modDir + "/resources/rawfile" + subPathSuffix, paths, parts);
                            TryIndexUnpackedBundleDir(modDir + "/resources/resfile" + subPathSuffix, paths, parts);
                        }
                    }
                }
                catch (Exception)
                {
                    // Ignore directory listing restrictions on sandbox root
                }
            }

            // 2. Probe .hap and .hsp archives by file path (entry/preferred module first)
            List<string> orderedArchives = new List<string>();
            for (int b = 0; b < candidateBundleDirs.Count; ++b)
            {
                string bundleDir = candidateBundleDirs[b];
                AddUniqueString(orderedArchives, bundleDir + "/" + preferredModule + ".hap");
                AddUniqueString(orderedArchives, bundleDir + "/entry.hap");
                AddUniqueString(orderedArchives, bundleDir + "/tuanjieLib.hsp");

                try
                {
                    if (Directory.Exists(bundleDir))
                    {
                        string[] allFiles = Directory.GetFiles(bundleDir);
                        Array.Sort(allFiles, StringComparer.OrdinalIgnoreCase);
                        for (int f = 0; f < allFiles.Length; ++f)
                        {
                            if (allFiles[f].EndsWith(".hap", StringComparison.OrdinalIgnoreCase))
                                AddUniqueString(orderedArchives, allFiles[f].Replace('\\', '/'));
                        }
                        for (int f = 0; f < allFiles.Length; ++f)
                        {
                            if (allFiles[f].EndsWith(".hsp", StringComparison.OrdinalIgnoreCase))
                                AddUniqueString(orderedArchives, allFiles[f].Replace('\\', '/'));
                        }
                    }
                }
                catch (Exception)
                {
                    // Ignore if Directory.GetFiles is disallowed while direct File.OpenRead works
                }
            }

            for (int i = 0; i < candidateArchiveFiles.Count; ++i)
            {
                AddUniqueString(orderedArchives, candidateArchiveFiles[i]);
            }

            for (int i = 0; i < orderedArchives.Count; ++i)
            {
                string hapPath = orderedArchives[i];
                if (!scannedFilePaths.Add(hapPath))
                    continue;

                if (TryScanArchiveByFilePath(hapPath, rawfileSubDir, archives, paths, parts))
                {
                    if (s_root == s_streamingAssetsBaseUrl)
                        s_root = hapPath;
                }
            }

            // 3. Inspect already-open HAP/HSP file descriptors in current process (BMS / ResourceManager IPC fds)
#if (UNITY_OPENHARMONY && !UNITY_EDITOR) || BSA_POSIX_TESTS
            DiscoverFromOpenProcessFds(rawfileSubDir, scannedFilePaths, archives, paths, parts);
#endif

            // 4. Optional UI-thread ArkTS bridge fallback (if user registered BSAOpenHarmonyBridge)
            if (paths.Count == 0)
            {
                TryDiscoverFromJSBridge(rawfileSubDir, archives, paths, parts);
            }

            // 5. Fallback for projects that pre-extract StreamingAssets into persistentDataPath/StreamingAssets
            if (paths.Count == 0 && !string.IsNullOrEmpty(persistentPath))
            {
                string sandboxStreamingAssets = persistentPath.Replace('\\', '/').TrimEnd('/') + "/StreamingAssets";
                TryIndexUnpackedBundleDir(sandboxStreamingAssets, paths, parts);
            }
        }

        private static void CollectCandidatesFromProcMaps(List<string> bundleDirs, List<string> archiveFiles)
        {
            try
            {
                if (!File.Exists("/proc/self/maps"))
                    return;

                using (var sr = new StreamReader(File.OpenRead("/proc/self/maps")))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        int slashIndex = line.IndexOf('/');
                        if (slashIndex < 0)
                            continue;

                        string mappedPath = line.Substring(slashIndex).Trim();
                        if (mappedPath.EndsWith(" (deleted)", StringComparison.Ordinal))
                            continue;

                        if (IsHapOrHspFilePath(mappedPath))
                        {
                            AddUniqueString(archiveFiles, mappedPath);
                        }

                        int libsIdx = mappedPath.IndexOf("/libs/", StringComparison.Ordinal);
                        if (libsIdx > 0)
                        {
                            AddUniqueString(bundleDirs, mappedPath.Substring(0, libsIdx));
                        }
                    }
                }
            }
            catch (Exception)
            {
                // /proc/self/maps may be unavailable on non-Linux hosts
            }
        }

#if (UNITY_OPENHARMONY && !UNITY_EDITOR) || BSA_POSIX_TESTS
        private static void DiscoverFromOpenProcessFds(
            string rawfileSubDir,
            HashSet<string> scannedFilePaths,
            List<ArchiveSource> archives,
            List<string> paths,
            List<PartInfo> parts)
        {
            HashSet<ulong> seenDevIno = new HashSet<ulong>();
            List<int> candidateFds = new List<int>();

            try
            {
                if (Directory.Exists("/proc/self/fd"))
                {
                    string[] entries = Directory.GetFileSystemEntries("/proc/self/fd");
                    for (int i = 0; i < entries.Length; ++i)
                    {
                        string name = Path.GetFileName(entries[i]);
                        if (int.TryParse(name, out int fd) && fd >= 3)
                            candidateFds.Add(fd);
                    }
                }
            }
            catch (Exception)
            {
                // Fall back to bounded descriptor range below
            }

            if (candidateFds.Count == 0)
            {
                for (int fd = 3; fd < 512; ++fd)
                    candidateFds.Add(fd);
            }

            List<int> unnamedRegularFds = new List<int>();
            List<long> unnamedRegularLengths = new List<long>();

            for (int i = 0; i < candidateFds.Count; ++i)
            {
                int fd = candidateFds[i];
                if (!PosixFileInterop.TryGetRegularFileInfo(fd, out long fileLen, out ulong dev, out ulong ino))
                    continue;

                if (fileLen < 22)
                    continue;

                if (dev != 0 || ino != 0)
                {
                    ulong combined = (dev * 1099511628211UL) ^ ino;
                    if (!seenDevIno.Add(combined))
                        continue;
                }

                string linkTarget = PosixFileInterop.ReadLink("/proc/self/fd/" + fd);
                if (!string.IsNullOrEmpty(linkTarget))
                {
                    if (linkTarget.EndsWith(" (deleted)", StringComparison.Ordinal))
                        continue;

                    if (IsHapOrHspFilePath(linkTarget))
                    {
                        if (scannedFilePaths.Contains(linkTarget))
                            continue;

                        scannedFilePaths.Add(linkTarget);
                        if (TryScanArchiveByFilePath(linkTarget, rawfileSubDir, archives, paths, parts))
                            continue;

                        int dupFd = PosixFileInterop.Dup(fd);
                        if (dupFd >= 0)
                        {
                            if (!TryScanArchiveByPosixFd(dupFd, fileLen, rawfileSubDir, archives, paths, parts, keepEvenIfEmpty: false))
                                PosixFileInterop.Close(dupFd);
                        }
                    }
                }
                else
                {
                    unnamedRegularFds.Add(fd);
                    unnamedRegularLengths.Add(fileLen);
                }
            }

            // Fallback when readlink is restricted: check regular fds with ZIP local header magic PK\x03\x04
            if (paths.Count == 0 && unnamedRegularFds.Count > 0)
            {
                byte[] magic = new byte[4];
                for (int i = 0; i < unnamedRegularFds.Count; ++i)
                {
                    int fd = unnamedRegularFds[i];
                    long fileLen = unnamedRegularLengths[i];
                    if (PosixFileInterop.Pread(fd, magic, 0, 4, 0) != 4)
                        continue;

                    if (magic[0] != 0x50 || magic[1] != 0x4B || magic[2] != 0x03 || magic[3] != 0x04)
                        continue;

                    int dupFd = PosixFileInterop.Dup(fd);
                    if (dupFd >= 0)
                    {
                        if (!TryScanArchiveByPosixFd(dupFd, fileLen, rawfileSubDir, archives, paths, parts, keepEvenIfEmpty: false))
                            PosixFileInterop.Close(dupFd);
                    }
                }
            }
        }

        private static bool TryScanArchiveByPosixFd(
            int ownedDupFd,
            long fileLength,
            string rawfileSubDir,
            List<ArchiveSource> archives,
            List<string> paths,
            List<PartInfo> parts,
            bool keepEvenIfEmpty)
        {
            try
            {
                int archiveIndex = archives.Count;
                using (var stream = new PosixPreadStream(ownedDupFd, fileLength, ownsFd: false))
                {
                    int added = ScanHapZipStream(stream, archiveIndex, rawfileSubDir, paths, parts);
                    if (added > 0 || keepEvenIfEmpty)
                    {
                        archives.Add(new ArchiveSource
                        {
                            kind = ArchiveKind.PosixFd,
                            fd = ownedDupFd,
                            fileLength = fileLength,
                        });
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // Not a valid ZIP/HAP or unreadable
            }

            return false;
        }
#endif

        private static bool TryScanArchiveByFilePath(
            string archivePath,
            string rawfileSubDir,
            List<ArchiveSource> archives,
            List<string> paths,
            List<PartInfo> parts)
        {
            try
            {
                if (!File.Exists(archivePath))
                    return false;

                using (var stream = File.OpenRead(archivePath))
                {
                    int archiveIndex = archives.Count;
                    int added = ScanHapZipStream(stream, archiveIndex, rawfileSubDir, paths, parts);
                    if (added > 0)
                    {
                        archives.Add(new ArchiveSource
                        {
                            kind = ArchiveKind.FilePath,
                            filePath = archivePath,
                            fd = -1,
                            fileLength = stream.Length,
                        });
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // File may not exist or may be restricted by sandbox
            }

            return false;
        }

        private static int ScanHapZipStream(
            Stream stream,
            int archiveIndex,
            string rawfileSubDir,
            List<string> paths,
            List<PartInfo> parts)
        {
            if (!stream.CanRead || !stream.CanSeek || stream.Length < 22)
                return 0;

            string primaryPrefix = string.IsNullOrEmpty(rawfileSubDir)
                ? "resources/rawfile/"
                : "resources/rawfile/" + rawfileSubDir + "/";

            string secondaryPrefix = string.IsNullOrEmpty(rawfileSubDir)
                ? "rawfile/"
                : "rawfile/" + rawfileSubDir + "/";

            List<string> pendingRelPaths = new List<string>();
            List<PartInfo> pendingParts = new List<PartInfo>();

            using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                ZipArchiveUtils.ReadEndOfCentralDirectory(stream, reader, out long expectedNumberOfEntries, out long centralDirectoryStart);

                try
                {
                    stream.Seek(centralDirectoryStart, SeekOrigin.Begin);
                    long numberOfEntries = 0;

                    while (ZipCentralDirectoryFileHeader.TryReadBlock(reader, out ZipCentralDirectoryFileHeader header))
                    {
                        string fileName = Encoding.UTF8.GetString(header.Filename).Replace('\\', '/');

                        if (!fileName.EndsWith("/", StringComparison.Ordinal))
                        {
                            string matchedPrefix = null;
                            if (fileName.StartsWith(primaryPrefix, StringComparison.Ordinal))
                                matchedPrefix = primaryPrefix;
                            else if (fileName.StartsWith(secondaryPrefix, StringComparison.Ordinal))
                                matchedPrefix = secondaryPrefix;

                            if (matchedPrefix != null)
                            {
                                // Keep leading '/'
                                string relativePath = fileName.Substring(matchedPrefix.Length - 1);

                                if (header.CompressionMethod == 0 && header.CompressedSize == header.UncompressedSize)
                                {
                                    pendingRelPaths.Add(relativePath);
                                    pendingParts.Add(new PartInfo
                                    {
                                        kind = PartKind.ArchiveStored,
                                        archiveIndex = archiveIndex,
                                        crc32 = header.Crc32,
                                        offset = header.RelativeOffsetOfLocalHeader,
                                        size = header.UncompressedSize,
                                        compressedSize = header.CompressedSize,
                                    });
                                }
                                else if (header.CompressionMethod == 8)
                                {
                                    pendingRelPaths.Add(relativePath);
                                    pendingParts.Add(new PartInfo
                                    {
                                        kind = PartKind.ArchiveDeflated,
                                        archiveIndex = archiveIndex,
                                        crc32 = header.Crc32,
                                        offset = header.RelativeOffsetOfLocalHeader,
                                        size = header.UncompressedSize,
                                        compressedSize = header.CompressedSize,
                                    });
                                }
                                else
                                {
#if UNITY_ASSERTIONS
                                    Debug.LogAssertionFormat(
                                        "BetterStreamingAssets: file {0} in HAP uses unsupported compression method {1}.",
                                        fileName,
                                        header.CompressionMethod);
#endif
                                }
                            }
                        }

                        numberOfEntries++;
                    }

                    if (numberOfEntries != expectedNumberOfEntries)
                        throw new ZipArchiveException("Number of entries does not match");
                }
                catch (EndOfStreamException ex)
                {
                    throw new ZipArchiveException("CentralDirectoryInvalid", ex);
                }

                // Resolve local file header data offsets and insert non-duplicate paths
                int addedCount = 0;
                for (int i = 0; i < pendingParts.Count; ++i)
                {
                    var entry = pendingParts[i];
                    stream.Seek(entry.offset, SeekOrigin.Begin);

                    if (!ZipLocalFileHeader.TrySkipBlock(reader))
                        throw new ZipArchiveException("Local file header corrupt");

                    entry.offset = stream.Position;

                    string relativePath = pendingRelPaths[i];
                    int index = paths.BinarySearch(relativePath, StringComparer.OrdinalIgnoreCase);
                    if (index < 0)
                    {
                        paths.Insert(~index, relativePath);
                        parts.Insert(~index, entry);
                        addedCount++;
                    }
                }

                return addedCount;
            }
        }

        private static void TryIndexUnpackedBundleDir(string dirPath, List<string> paths, List<PartInfo> parts)
        {
            try
            {
                if (string.IsNullOrEmpty(dirPath) || !Directory.Exists(dirPath))
                    return;

                IndexLooseDirectory(dirPath, paths, parts);
            }
            catch (Exception)
            {
                // Ignore inaccessible paths
            }
        }

        private static void IndexLooseDirectory(string rootDir, List<string> paths, List<PartInfo> parts)
        {
            rootDir = rootDir.Replace('\\', '/').TrimEnd('/');
            string[] files = Directory.GetFiles(rootDir, "*", SearchOption.AllDirectories);
            for (int i = 0; i < files.Length; ++i)
            {
                string fullPath = files[i].Replace('\\', '/');
#if UNITY_EDITOR
                if (fullPath.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    continue;
#endif
                string relativePath = fullPath.Substring(rootDir.Length);
                if (relativePath.Length == 0 || relativePath[0] != '/')
                    relativePath = "/" + relativePath;

                int index = paths.BinarySearch(relativePath, StringComparer.OrdinalIgnoreCase);
                if (index < 0)
                {
                    paths.Insert(~index, relativePath);
                    parts.Insert(~index, new PartInfo
                    {
                        kind = PartKind.LooseFile,
                        archiveIndex = -1,
                        looseOrRawPath = fullPath,
                        size = new FileInfo(fullPath).Length,
                        offset = 0,
                    });
                }
            }
        }

        private static string TryGetBundleCodeDirFromJSBridge()
        {
#if UNITY_OPENHARMONY && !UNITY_EDITOR
            try
            {
                return OpenHarmonyJSClass.CallOnUIThread<string>("BSAOpenHarmonyBridge", "getBundleCodeDir");
            }
            catch (Exception)
            {
                // Optional bridge not installed
            }
#endif
            return null;
        }

        private static void TryDiscoverFromJSBridge(
            string rawfileSubDir,
            List<ArchiveSource> archives,
            List<string> paths,
            List<PartInfo> parts)
        {
#if UNITY_OPENHARMONY && !UNITY_EDITOR
            try
            {
                int rawFd = OpenHarmonyJSClass.CallOnUIThread<int>("BSAOpenHarmonyBridge", "getArchiveFd", rawfileSubDir ?? string.Empty);
                if (rawFd >= 0 && PosixFileInterop.TryGetRegularFileInfo(rawFd, out long len, out _, out _) && len >= 22)
                {
                    int dupFd = PosixFileInterop.Dup(rawFd);
                    OpenHarmonyJSClass.CallOnUIThread("BSAOpenHarmonyBridge", "releaseArchiveFd");
                    if (dupFd >= 0)
                    {
                        if (TryScanArchiveByPosixFd(dupFd, len, rawfileSubDir, archives, paths, parts, keepEvenIfEmpty: false))
                            return;
                        PosixFileInterop.Close(dupFd);
                    }
                }
            }
            catch (Exception)
            {
                // Optional bridge not installed or getRawFdSync unsupported
            }

            try
            {
                string[] rawFiles = OpenHarmonyJSClass.CallOnUIThread<string[]>("BSAOpenHarmonyBridge", "listFiles", rawfileSubDir ?? string.Empty);
                if (rawFiles != null)
                {
                    string prefix = string.IsNullOrEmpty(rawfileSubDir) ? string.Empty : (rawfileSubDir + "/");
                    for (int i = 0; i < rawFiles.Length; ++i)
                    {
                        string rel = rawFiles[i];
                        if (string.IsNullOrEmpty(rel))
                            continue;

                        string normalizedRel = rel[0] == '/' ? rel : ("/" + rel);
                        string fullRawPath = prefix + normalizedRel.Substring(1);
                        int index = paths.BinarySearch(normalizedRel, StringComparer.OrdinalIgnoreCase);
                        if (index < 0)
                        {
                            paths.Insert(~index, normalizedRel);
                            parts.Insert(~index, new PartInfo
                            {
                                kind = PartKind.RawFileBridge,
                                archiveIndex = -1,
                                looseOrRawPath = fullRawPath,
                                offset = 0,
                                size = -1,
                            });
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Optional bridge not installed
            }
#endif
        }

        private static string SafeGetPersistentDataPath()
        {
            try
            {
                return Application.persistentDataPath;
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static bool TryGetPart(string path, out string canonicalRelativePath, out PartInfo part)
        {
            string normalized = PathUtil.NormalizeRelativePath(path);
            int index = Array.BinarySearch(s_paths, normalized, StringComparer.OrdinalIgnoreCase);
            if (index < 0)
            {
                canonicalRelativePath = null;
                part = default;
                return false;
            }

            canonicalRelativePath = s_paths[index];
            part = s_streamingAssets[index];
            return true;
        }

        public static bool TryGetInfo(string path, out ReadInfo info)
        {
            info = new ReadInfo();
            if (!TryGetPart(path, out string canonicalRelPath, out PartInfo part))
                return false;

            info.size = part.size;
            info.crc32 = part.crc32;

            switch (part.kind)
            {
                case PartKind.LooseFile:
                    info.readPath = part.looseOrRawPath;
                    info.offset = 0;
                    break;

                case PartKind.ArchiveStored:
                    ArchiveSource src = s_archives[part.archiveIndex];
                    if (src.kind == ArchiveKind.FilePath)
                    {
                        info.readPath = src.filePath;
                        info.offset = part.offset;
                    }
                    else
                    {
                        info.readPath = BuildRawfileStreamingUrl(canonicalRelPath);
                        info.offset = 0;
                    }
                    break;

                case PartKind.ArchiveDeflated:
                case PartKind.RawFileBridge:
                    info.readPath = BuildRawfileStreamingUrl(canonicalRelPath);
                    info.offset = 0;
                    break;
            }

            return true;
        }

        public static bool DirectoryExists(string path)
        {
            string normalized = PathUtil.NormalizeRelativePath(path, forceTrailingSlash: true);
            if (normalized == "/")
                return s_paths.Length > 0 || !string.IsNullOrEmpty(s_root);

            int dirIndex = GetDirectoryIndex(normalized);
            return dirIndex >= 0 && dirIndex < s_paths.Length;
        }

        public static string[] GetFiles(string path, string searchPattern, SearchOption searchOption)
        {
            if (path == null)
                throw new ArgumentNullException(nameof(path));

            string actualDirPath = PathUtil.NormalizeRelativePath(path, forceTrailingSlash: true);

            if (s_paths.Length == 0 && actualDirPath == "/")
                return s_emptyArray;

            // Check if path points to an existing file rather than a directory
            if (actualDirPath.Length > 1)
            {
                string asFilePath = actualDirPath.Substring(0, actualDirPath.Length - 1);
                if (Array.BinarySearch(s_paths, asFilePath, StringComparer.OrdinalIgnoreCase) >= 0 &&
                    GetDirectoryIndex(actualDirPath) >= s_paths.Length)
                {
                    throw new IOException("The directory name is invalid: " + path);
                }
            }

            int index = GetDirectoryIndex(actualDirPath);
            if (index < 0)
                throw new IOException();
            if (index == s_paths.Length)
                throw new DirectoryNotFoundException("Directory not found: " + path);

            Predicate<string> filter;
            if (string.IsNullOrEmpty(searchPattern) || searchPattern == "*")
            {
                filter = null;
            }
            else if (searchPattern.IndexOf('*') >= 0 || searchPattern.IndexOf('?') >= 0)
            {
                var regex = PathUtil.WildcardToRegex(searchPattern);
                filter = (x) => regex.IsMatch(x);
            }
            else
            {
                filter = (x) => string.Compare(x, searchPattern, StringComparison.OrdinalIgnoreCase) == 0;
            }

            List<string> results = new List<string>();

            for (int i = index; i < s_paths.Length; ++i)
            {
                string filePath = s_paths[i];

                if (!filePath.StartsWith(actualDirPath, StringComparison.OrdinalIgnoreCase))
                    break;

                string fileName;
                int dirSeparatorIndex = filePath.LastIndexOf('/', filePath.Length - 1, filePath.Length - actualDirPath.Length);
                if (dirSeparatorIndex >= 0)
                {
                    if (searchOption == SearchOption.TopDirectoryOnly)
                        continue;

                    fileName = filePath.Substring(dirSeparatorIndex + 1);
                }
                else
                {
                    fileName = filePath.Substring(actualDirPath.Length);
                }

                if (filter == null || filter(fileName))
                {
                    Debug.Assert(filePath[0] == '/');
                    results.Add(filePath.Substring(1));
                }
            }

            return results.ToArray();
        }

        public static byte[] ReadAllBytes(string path)
        {
            if (!TryGetPart(path, out _, out PartInfo part))
                ThrowFileNotFound(path);

            switch (part.kind)
            {
                case PartKind.LooseFile:
                    return File.ReadAllBytes(part.looseOrRawPath);

                case PartKind.ArchiveStored:
                    return ReadStoredArchiveBytes(part);

                case PartKind.ArchiveDeflated:
                    return ReadDeflatedArchiveBytes(part);

                case PartKind.RawFileBridge:
                    return ReadRawFileBridgeBytes(part.looseOrRawPath);

                default:
                    throw new NotSupportedException();
            }
        }

        public static Stream OpenRead(string path)
        {
            if (!TryGetPart(path, out _, out PartInfo part))
                ThrowFileNotFound(path);

            switch (part.kind)
            {
                case PartKind.LooseFile:
                {
                    Stream fileStream = File.OpenRead(part.looseOrRawPath);
                    try
                    {
                        return new SubReadOnlyStream(fileStream, leaveOpen: false);
                    }
                    catch (Exception)
                    {
                        fileStream.Dispose();
                        throw;
                    }
                }

                case PartKind.ArchiveStored:
                {
                    Stream archiveStream = OpenArchiveStream(part.archiveIndex);
                    try
                    {
                        return new SubReadOnlyStream(archiveStream, part.offset, part.size, leaveOpen: false);
                    }
                    catch (Exception)
                    {
                        archiveStream.Dispose();
                        throw;
                    }
                }

                case PartKind.ArchiveDeflated:
                {
                    byte[] decompressed = ReadDeflatedArchiveBytes(part);
                    return new MemoryStream(decompressed, writable: false);
                }

                case PartKind.RawFileBridge:
                {
                    byte[] rawBytes = ReadRawFileBridgeBytes(part.looseOrRawPath);
                    return new MemoryStream(rawBytes, writable: false);
                }

                default:
                    throw new NotSupportedException();
            }
        }

        public static AssetBundle LoadAssetBundle(string path, uint crc = 0)
        {
            if (!TryGetPart(path, out string canonicalRelPath, out PartInfo part))
                ThrowFileNotFound(path);

            if (part.kind == PartKind.LooseFile)
                return AssetBundle.LoadFromFile(part.looseOrRawPath, crc, 0);

            if (part.kind == PartKind.ArchiveStored)
            {
                ArchiveSource src = s_archives[part.archiveIndex];
#if UNITY_OPENHARMONY && !UNITY_EDITOR
                string rawfileUrl = BuildRawfileStreamingUrl(canonicalRelPath);
                if (!string.IsNullOrEmpty(rawfileUrl))
                {
                    AssetBundle ab = AssetBundle.LoadFromFile(rawfileUrl, crc, 0);
                    if (ab != null)
                        return ab;
                }

                if (src.kind == ArchiveKind.FilePath && !string.IsNullOrEmpty(src.filePath))
                {
                    AssetBundle ab = AssetBundle.LoadFromFile(src.filePath, crc, (ulong)part.offset);
                    if (ab != null)
                        return ab;
                }

                return AssetBundle.LoadFromStream(OpenRead(path), crc);
#else
                if (src.kind == ArchiveKind.FilePath && !string.IsNullOrEmpty(src.filePath))
                    return AssetBundle.LoadFromFile(src.filePath, crc, (ulong)part.offset);

                return AssetBundle.LoadFromStream(OpenRead(path), crc);
#endif
            }

            return AssetBundle.LoadFromStream(OpenRead(path), crc);
        }

        public static AssetBundleCreateRequest LoadAssetBundleAsync(string path, uint crc = 0)
        {
            if (!TryGetPart(path, out string canonicalRelPath, out PartInfo part))
                ThrowFileNotFound(path);

            if (part.kind == PartKind.LooseFile)
                return AssetBundle.LoadFromFileAsync(part.looseOrRawPath, crc, 0);

            if (part.kind == PartKind.ArchiveStored)
            {
                ArchiveSource src = s_archives[part.archiveIndex];
#if UNITY_OPENHARMONY && !UNITY_EDITOR
                string rawfileUrl = BuildRawfileStreamingUrl(canonicalRelPath);
                if (!string.IsNullOrEmpty(rawfileUrl))
                    return AssetBundle.LoadFromFileAsync(rawfileUrl, crc, 0);

                if (src.kind == ArchiveKind.FilePath && !string.IsNullOrEmpty(src.filePath))
                    return AssetBundle.LoadFromFileAsync(src.filePath, crc, (ulong)part.offset);

                return AssetBundle.LoadFromStreamAsync(OpenRead(path), crc);
#else
                if (src.kind == ArchiveKind.FilePath && !string.IsNullOrEmpty(src.filePath))
                    return AssetBundle.LoadFromFileAsync(src.filePath, crc, (ulong)part.offset);

                return AssetBundle.LoadFromStreamAsync(OpenRead(path), crc);
#endif
            }

            return AssetBundle.LoadFromStreamAsync(OpenRead(path), crc);
        }

        private static Stream OpenArchiveStream(int archiveIndex)
        {
            ArchiveSource src = s_archives[archiveIndex];
            if (src.kind == ArchiveKind.FilePath)
                return File.OpenRead(src.filePath);

#if (UNITY_OPENHARMONY && !UNITY_EDITOR) || BSA_POSIX_TESTS
            if (src.kind == ArchiveKind.PosixFd)
                return new PosixPreadStream(src.fd, src.fileLength, ownsFd: false);
#endif

            throw new InvalidOperationException("Unsupported archive source kind: " + src.kind);
        }

        private static byte[] ReadStoredArchiveBytes(PartInfo part)
        {
            if (part.size > int.MaxValue)
                throw new IOException("Streaming asset exceeds maximum supported byte[] size.");

            int totalCount = (int)part.size;
            byte[] buffer = new byte[totalCount];
            if (totalCount == 0)
                return buffer;

#if (UNITY_OPENHARMONY && !UNITY_EDITOR) || BSA_POSIX_TESTS
            ArchiveSource src = s_archives[part.archiveIndex];
            if (src.kind == ArchiveKind.PosixFd)
            {
                int offset = 0;
                int remaining = totalCount;
                while (remaining > 0)
                {
                    long read = PosixFileInterop.Pread(src.fd, buffer, offset, remaining, part.offset + offset);
                    if (read <= 0)
                        throw new EndOfStreamException();
                    offset += (int)read;
                    remaining -= (int)read;
                }
                return buffer;
            }
#endif

            using (Stream stream = OpenArchiveStream(part.archiveIndex))
            {
                if (part.offset != 0)
                {
                    if (stream.Seek(part.offset, SeekOrigin.Begin) != part.offset)
                        throw new IOException();
                }

                int offset = 0;
                int remaining = totalCount;
                while (remaining > 0)
                {
                    int num = stream.Read(buffer, offset, remaining);
                    if (num == 0)
                        throw new EndOfStreamException();
                    offset += num;
                    remaining -= num;
                }
            }

            return buffer;
        }

        private static byte[] ReadDeflatedArchiveBytes(PartInfo part)
        {
            if (part.size > int.MaxValue)
                throw new IOException("Streaming asset exceeds maximum supported byte[] size.");

            int totalCount = (int)part.size;
            byte[] buffer = new byte[totalCount];
            if (totalCount == 0)
                return buffer;

            using (Stream archiveStream = OpenArchiveStream(part.archiveIndex))
            using (var sliceStream = new SubReadOnlyStream(archiveStream, part.offset, part.compressedSize, leaveOpen: true))
            using (var deflateStream = new DeflateStream(sliceStream, CompressionMode.Decompress, leaveOpen: true))
            {
                int offset = 0;
                int remaining = totalCount;
                while (remaining > 0)
                {
                    int num = deflateStream.Read(buffer, offset, remaining);
                    if (num == 0)
                        throw new EndOfStreamException();
                    offset += num;
                    remaining -= num;
                }
            }

            return buffer;
        }

        private static byte[] ReadRawFileBridgeBytes(string rawfileRelativePath)
        {
#if UNITY_OPENHARMONY && !UNITY_EDITOR
            var arrayBuffer = OpenHarmonyJSClass.CallOnUIThread<OpenHarmonyJSArrayBuffer>(
                "BSAOpenHarmonyBridge",
                "readFile",
                rawfileRelativePath);
            if (arrayBuffer != null)
                return arrayBuffer.GetData();
#endif
            throw new FileNotFoundException("Failed to read rawfile via bridge", rawfileRelativePath);
        }

        private static string BuildRawfileStreamingUrl(string canonicalRelPath)
        {
            if (!string.IsNullOrEmpty(s_streamingAssetsBaseUrl) &&
                (s_streamingAssetsBaseUrl.StartsWith("jar:file://rawfile", StringComparison.Ordinal) ||
                 s_streamingAssetsBaseUrl.StartsWith("rawfile", StringComparison.Ordinal)))
            {
                return s_streamingAssetsBaseUrl + canonicalRelPath;
            }

            string subDir = string.IsNullOrEmpty(s_rawfileSubDir) ? string.Empty : ("/" + s_rawfileSubDir);
            return "jar:file://rawfile" + subDir + canonicalRelPath;
        }

        private static int GetDirectoryIndex(string normalizedDirWithTrailingSlash)
        {
            Debug.Assert(s_paths != null);

            int index = Array.BinarySearch(s_paths, normalizedDirWithTrailingSlash, StringComparer.OrdinalIgnoreCase);
            if (index >= 0)
                return ~index;

            index = ~index;
            if (index == s_paths.Length)
                return index;

            for (int i = index; i < s_paths.Length && s_paths[i].StartsWith(normalizedDirWithTrailingSlash, StringComparison.OrdinalIgnoreCase); ++i)
            {
                Debug.Assert(s_paths[i].Length > normalizedDirWithTrailingSlash.Length);

                if (normalizedDirWithTrailingSlash[normalizedDirWithTrailingSlash.Length - 1] == '/')
                    return i;

                if (s_paths[i][normalizedDirWithTrailingSlash.Length] == '/')
                    return i;
            }

            return s_paths.Length;
        }

        private static bool IsHapOrHspFilePath(string path)
        {
            return path.EndsWith(".hap", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".hsp", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsUriScheme(string path)
        {
            return !string.IsNullOrEmpty(path) && path.IndexOf("://", StringComparison.Ordinal) >= 0;
        }

        private static void AddUniqueString(List<string> list, string value)
        {
            if (string.IsNullOrEmpty(value))
                return;

            for (int i = 0; i < list.Count; ++i)
            {
                if (string.Equals(list[i], value, StringComparison.Ordinal))
                    return;
            }

            list.Add(value);
        }
    }
}
#endif
