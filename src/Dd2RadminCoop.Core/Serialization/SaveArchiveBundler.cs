using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Dd2RadminCoop.Core.Serialization
{
    public static class StateHasher
    {
        private const ulong FnvOffsetBasis = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        public static ulong ComputeFnv1a(byte[] data)
        {
            if (data == null) return 0UL;
            ulong hash = FnvOffsetBasis;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= FnvPrime;
            }
            return hash;
        }

        public static ulong ComputeFnv1a(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0UL;
            return ComputeFnv1a(Encoding.UTF8.GetBytes(text));
        }

        public static string ComputeHex(string text)
        {
            return ComputeFnv1a(text).ToString("x16");
        }

        public static string ComputeHex(byte[] data)
        {
            return ComputeFnv1a(data).ToString("x16");
        }
    }

    public sealed class SaveBundleMetadata
    {
        public int CheckpointId { get; set; }
        public uint ProfileGuid { get; set; }
        public uint NextActorGuid { get; set; }
        public int RunSeed { get; set; }
        public string HostGameMode { get; set; }
        public string Reason { get; set; }
        public string ContentHashHex { get; set; }
        public int FileCount { get; set; }
    }

    public static class SaveArchiveBundler
    {
        private const uint Magic = 0x44443252; // "DD2R"
        public const int DefaultChunkSize = 28 * 1024; // 28 KB safe UDP reliable chunk
        public const int MaxTotalUnpackedBytes = 64 * 1024 * 1024; // 64 MB save bundle cap
        public const int MaxRelativePathLength = 260;
        public const int DefaultMaxDecompressedUtf8Bytes = 4 * 1024 * 1024; // 4 MB JSON cap

        private static readonly HashSet<string> WindowsReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        public static byte[] PackDirectory(string rootDir, out int fileCount)
        {
            return PackDirectory(rootDir, null, out fileCount);
        }

        public static byte[] PackDirectory(string rootDir, Func<string, bool> relativePathFilter, out int fileCount)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            {
                throw new DirectoryNotFoundException($"Save directory not found: {rootDir}");
            }

            string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var files = Directory.GetFiles(fullRoot, "*", SearchOption.AllDirectories)
                .Where(f =>
                {
                    if (relativePathFilter == null) return true;
                    string rel = f.Substring(fullRoot.Length + 1).Replace('\\', '/');
                    return relativePathFilter(rel);
                })
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            using (var compressedStream = new MemoryStream())
            {
                using (var deflate = new DeflateStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true))
                using (var bw = new BinaryWriter(deflate, Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(Magic);
                    bw.Write(files.Length);
                    foreach (string file in files)
                    {
                        string rel = file.Substring(fullRoot.Length + 1).Replace('\\', '/');
                        byte[] bytes = ReadFileShared(file);
                        bw.Write(rel);
                        bw.Write(bytes.Length);
                        bw.Write(bytes);
                    }
                }

                fileCount = files.Length;
                return compressedStream.ToArray();
            }
        }

        public static int UnpackToDirectory(byte[] compressedBundle, string targetRootDir, bool cleanExisting = true)
        {
            if (compressedBundle == null || compressedBundle.Length == 0)
            {
                throw new ArgumentException("Save bundle is empty.", nameof(compressedBundle));
            }
            if (string.IsNullOrWhiteSpace(targetRootDir))
            {
                throw new ArgumentException("Target directory is empty.", nameof(targetRootDir));
            }

            string fullTargetRoot = Path.GetFullPath(targetRootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string stagingDir = fullTargetRoot + ".staging";
            string backupDir = fullTargetRoot + ".prev";

            if (Directory.Exists(stagingDir))
            {
                Directory.Delete(stagingDir, recursive: true);
            }
            Directory.CreateDirectory(stagingDir);

            int unpackedCount;
            try
            {
                using (var input = new MemoryStream(compressedBundle))
                using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
                using (var br = new BinaryReader(deflate, Encoding.UTF8))
                {
                    uint magic = br.ReadUInt32();
                    if (magic != Magic)
                    {
                        throw new InvalidDataException("Invalid DD2R save bundle header.");
                    }

                    int count = br.ReadInt32();
                    if (count < 0 || count > 10000)
                    {
                        throw new InvalidDataException($"Suspicious file count in save bundle: {count}");
                    }

                    long totalUnpackedBytes = 0;
                    for (int i = 0; i < count; i++)
                    {
                        string rel = ReadBoundedString(br, MaxRelativePathLength * 4);
                        int len = br.ReadInt32();
                        if (len < 0 || len > MaxTotalUnpackedBytes)
                        {
                            throw new InvalidDataException($"Invalid file size in save bundle: {len}");
                        }

                        totalUnpackedBytes += len;
                        if (totalUnpackedBytes > MaxTotalUnpackedBytes)
                        {
                            throw new InvalidDataException($"Save bundle exceeded maximum unpacked size ({MaxTotalUnpackedBytes} bytes).");
                        }

                        if (!IsSafeRelativePath(rel))
                        {
                            throw new InvalidDataException($"Unsafe relative path in save bundle: {rel}");
                        }

                        byte[] content = br.ReadBytes(len);
                        if (content.Length != len)
                        {
                            throw new EndOfStreamException($"Truncated file entry in save bundle: {rel} (expected {len}, got {content.Length}).");
                        }

                        string outPath = Path.GetFullPath(Path.Combine(stagingDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                        if (!outPath.StartsWith(stagingDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException($"Path traversal blocked: {rel}");
                        }

                        string dir = Path.GetDirectoryName(outPath);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }
                        File.WriteAllBytes(outPath, content);
                    }

                    unpackedCount = count;
                }

                // Atomically commit staging directory after full validation succeeds
                if (cleanExisting)
                {
                    if (Directory.Exists(backupDir))
                    {
                        Directory.Delete(backupDir, recursive: true);
                    }

                    bool hadExisting = Directory.Exists(fullTargetRoot);
                    if (hadExisting)
                    {
                        Directory.Move(fullTargetRoot, backupDir);
                    }

                    try
                    {
                        Directory.Move(stagingDir, fullTargetRoot);
                    }
                    catch
                    {
                        if (hadExisting && Directory.Exists(backupDir) && !Directory.Exists(fullTargetRoot))
                        {
                            Directory.Move(backupDir, fullTargetRoot);
                        }
                        throw;
                    }

                    if (hadExisting && Directory.Exists(backupDir))
                    {
                        try { Directory.Delete(backupDir, recursive: true); } catch { }
                    }
                }
                else
                {
                    Directory.CreateDirectory(fullTargetRoot);
                    foreach (string srcFile in Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories))
                    {
                        string rel = srcFile.Substring(stagingDir.Length + 1);
                        string dstFile = Path.Combine(fullTargetRoot, rel);
                        string dstParent = Path.GetDirectoryName(dstFile);
                        if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
                        File.Copy(srcFile, dstFile, overwrite: true);
                    }
                    try { Directory.Delete(stagingDir, recursive: true); } catch { }
                }

                return unpackedCount;
            }
            catch
            {
                if (Directory.Exists(stagingDir))
                {
                    try { Directory.Delete(stagingDir, recursive: true); } catch { }
                }
                throw;
            }
        }

        private static string ReadBoundedString(BinaryReader br, int maxByteLength)
        {
            int byteLen = 0;
            int shift = 0;
            while (true)
            {
                if (shift >= 35) throw new InvalidDataException("Invalid 7-bit encoded string length.");
                byte b = br.ReadByte();
                byteLen |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }

            if (byteLen < 0 || byteLen > maxByteLength)
            {
                throw new InvalidDataException($"String length in save bundle out of bounds: {byteLen}");
            }
            if (byteLen == 0) return string.Empty;

            byte[] bytes = br.ReadBytes(byteLen);
            if (bytes.Length != byteLen)
            {
                throw new EndOfStreamException($"Truncated string entry in save bundle (expected {byteLen}, got {bytes.Length}).");
            }
            return Encoding.UTF8.GetString(bytes);
        }

        public static List<byte[]> SplitIntoChunks(byte[] payload, int chunkSize = DefaultChunkSize)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            if (chunkSize <= 0) chunkSize = DefaultChunkSize;

            var list = new List<byte[]>();
            if (payload.Length == 0)
            {
                list.Add(Array.Empty<byte>());
                return list;
            }

            for (int offset = 0; offset < payload.Length; offset += chunkSize)
            {
                int take = Math.Min(chunkSize, payload.Length - offset);
                byte[] chunk = new byte[take];
                Buffer.BlockCopy(payload, offset, chunk, 0, take);
                list.Add(chunk);
            }
            return list;
        }

        public static bool IsSafeRelativePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Length > MaxRelativePathLength) return false;
            if (Path.IsPathRooted(relativePath)) return false;
            string norm = relativePath.Replace('\\', '/');
            if (norm.StartsWith("/") || norm.Contains(":")) return false;
            foreach (char c in norm)
            {
                if (c < 0x20) return false;
            }
            char[] invalidNameChars = Path.GetInvalidFileNameChars();
            foreach (string part in norm.Split('/'))
            {
                if (string.IsNullOrEmpty(part) || part == "." || part == "..") return false;
                if (part.EndsWith(" ") || part.EndsWith(".")) return false;
                if (part.IndexOfAny(invalidNameChars) >= 0) return false;
                int dotIdx = part.IndexOf('.');
                string baseName = dotIdx >= 0 ? part.Substring(0, dotIdx) : part;
                if (WindowsReservedNames.Contains(baseName)) return false;
            }
            return true;
        }

        public static byte[] CompressUtf8(string text)
        {
            byte[] raw = Encoding.UTF8.GetBytes(text ?? string.Empty);
            using (var ms = new MemoryStream())
            {
                using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    ds.Write(raw, 0, raw.Length);
                }
                return ms.ToArray();
            }
        }

        public static string DecompressUtf8(byte[] compressed, int maxBytes = DefaultMaxDecompressedUtf8Bytes)
        {
            if (compressed == null || compressed.Length == 0) return string.Empty;
            if (maxBytes <= 0) maxBytes = DefaultMaxDecompressedUtf8Bytes;

            using (var input = new MemoryStream(compressed))
            using (var ds = new DeflateStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int total = 0;
                int read;
                while ((read = ds.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                    {
                        throw new InvalidDataException($"Decompressed payload exceeded limit ({maxBytes} bytes).");
                    }
                    output.Write(buffer, 0, read);
                }
                return Encoding.UTF8.GetString(output.ToArray());
            }
        }

        private static byte[] ReadFileShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var ms = new MemoryStream())
            {
                fs.CopyTo(ms);
                return ms.ToArray();
            }
        }
    }

    public sealed class SaveChunkAssembler
    {
        public const int MaxChunks = 4096;
        public const int MaxChunkBytes = 32 * 1024;
        public const int MaxTotalArchiveBytes = 32 * 1024 * 1024;
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

        private int _activeCheckpointId = -1;
        private SaveBundleMetadata _meta;
        private byte[][] _chunks;
        private int _receivedCount;
        private long _totalBytes;
        private DateTime _lastChunkUtc = DateTime.MinValue;

        public event Action<int, int, int> ChunkProgress;
        public event Action<SaveBundleMetadata, byte[]> BundleCompleted;
        public event Action<SaveBundleMetadata, string> BundleFailed;

        public void BeginCheckpoint(SaveBundleMetadata meta, int totalChunks)
        {
            if (meta == null || totalChunks <= 0 || totalChunks > MaxChunks)
            {
                if (meta != null)
                {
                    BundleFailed?.Invoke(meta, $"Invalid chunk count: {totalChunks}");
                }
                return;
            }
            _activeCheckpointId = meta.CheckpointId;
            _meta = meta;
            _chunks = new byte[totalChunks][];
            _receivedCount = 0;
            _totalBytes = 0;
            _lastChunkUtc = DateTime.UtcNow;
        }

        public void PushChunk(int checkpointId, int chunkIndex, int totalChunks, byte[] data)
        {
            if (_chunks != null && _lastChunkUtc != DateTime.MinValue && DateTime.UtcNow - _lastChunkUtc > StallTimeout)
            {
                var stalledMeta = _meta;
                Reset();
                BundleFailed?.Invoke(stalledMeta, "Save transfer stalled (timeout).");
                return;
            }

            if (checkpointId != _activeCheckpointId || _chunks == null || totalChunks != _chunks.Length)
            {
                return;
            }
            if (chunkIndex < 0 || chunkIndex >= _chunks.Length || data == null)
            {
                return;
            }
            if (data.Length > MaxChunkBytes)
            {
                var failedMeta = _meta;
                Reset();
                BundleFailed?.Invoke(failedMeta, $"Chunk exceeded max size ({data.Length} > {MaxChunkBytes}).");
                return;
            }

            _lastChunkUtc = DateTime.UtcNow;

            if (_chunks[chunkIndex] == null)
            {
                _totalBytes += data.Length;
                if (_totalBytes > MaxTotalArchiveBytes)
                {
                    var failedMeta = _meta;
                    Reset();
                    BundleFailed?.Invoke(failedMeta, $"Save transfer exceeded max archive size ({MaxTotalArchiveBytes} bytes).");
                    return;
                }

                _chunks[chunkIndex] = data;
                _receivedCount++;
                ChunkProgress?.Invoke(checkpointId, _receivedCount, _chunks.Length);
            }

            if (_receivedCount == _chunks.Length)
            {
                int totalLen = checked((int)_totalBytes);
                byte[] full = new byte[totalLen];
                int offset = 0;
                for (int i = 0; i < _chunks.Length; i++)
                {
                    Buffer.BlockCopy(_chunks[i], 0, full, offset, _chunks[i].Length);
                    offset += _chunks[i].Length;
                }

                string actualHash = StateHasher.ComputeHex(full);
                var meta = _meta;
                Reset();

                if (!string.Equals(actualHash, meta.ContentHashHex, StringComparison.OrdinalIgnoreCase))
                {
                    BundleFailed?.Invoke(meta, $"Save bundle hash mismatch: expected {meta.ContentHashHex}, got {actualHash}");
                    return;
                }

                BundleCompleted?.Invoke(meta, full);
            }
        }

        public void Reset()
        {
            _activeCheckpointId = -1;
            _meta = null;
            _chunks = null;
            _receivedCount = 0;
            _totalBytes = 0;
            _lastChunkUtc = DateTime.MinValue;
        }
    }
}
