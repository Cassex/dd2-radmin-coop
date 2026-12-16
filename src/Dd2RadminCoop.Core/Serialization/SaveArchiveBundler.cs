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

        public static byte[] PackDirectory(string rootDir, out int fileCount)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            {
                throw new DirectoryNotFoundException($"Save directory not found: {rootDir}");
            }

            string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var files = Directory.GetFiles(fullRoot, "*", SearchOption.AllDirectories)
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
            if (cleanExisting && Directory.Exists(fullTargetRoot))
            {
                Directory.Delete(fullTargetRoot, recursive: true);
            }
            Directory.CreateDirectory(fullTargetRoot);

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

                for (int i = 0; i < count; i++)
                {
                    string rel = br.ReadString();
                    int len = br.ReadInt32();
                    if (len < 0 || len > 64 * 1024 * 1024)
                    {
                        throw new InvalidDataException($"Invalid file size in save bundle: {len}");
                    }

                    if (!IsSafeRelativePath(rel))
                    {
                        throw new InvalidDataException($"Unsafe relative path in save bundle: {rel}");
                    }

                    byte[] content = br.ReadBytes(len);
                    string outPath = Path.GetFullPath(Path.Combine(fullTargetRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!outPath.StartsWith(fullTargetRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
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

                return count;
            }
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
            if (string.IsNullOrWhiteSpace(relativePath)) return false;
            if (Path.IsPathRooted(relativePath)) return false;
            string norm = relativePath.Replace('\\', '/');
            if (norm.StartsWith("/") || norm.Contains(":")) return false;
            foreach (string part in norm.Split('/'))
            {
                if (part == "..") return false;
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

        public static string DecompressUtf8(byte[] compressed)
        {
            if (compressed == null || compressed.Length == 0) return string.Empty;
            using (var input = new MemoryStream(compressed))
            using (var ds = new DeflateStream(input, CompressionMode.Decompress))
            using (var sr = new StreamReader(ds, Encoding.UTF8))
            {
                return sr.ReadToEnd();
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
        private int _activeCheckpointId = -1;
        private SaveBundleMetadata _meta;
        private byte[][] _chunks;
        private int _receivedCount;

        public event Action<int, int, int> ChunkProgress;
        public event Action<SaveBundleMetadata, byte[]> BundleCompleted;

        public void BeginCheckpoint(SaveBundleMetadata meta, int totalChunks)
        {
            if (meta == null || totalChunks <= 0) return;
            _activeCheckpointId = meta.CheckpointId;
            _meta = meta;
            _chunks = new byte[totalChunks][];
            _receivedCount = 0;
        }

        public void PushChunk(int checkpointId, int chunkIndex, int totalChunks, byte[] data)
        {
            if (checkpointId != _activeCheckpointId || _chunks == null || totalChunks != _chunks.Length)
            {
                return;
            }
            if (chunkIndex < 0 || chunkIndex >= _chunks.Length || data == null)
            {
                return;
            }

            if (_chunks[chunkIndex] == null)
            {
                _chunks[chunkIndex] = data;
                _receivedCount++;
                ChunkProgress?.Invoke(checkpointId, _receivedCount, _chunks.Length);
            }

            if (_receivedCount == _chunks.Length)
            {
                int totalLen = _chunks.Sum(c => c.Length);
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
                    throw new InvalidDataException($"Save bundle hash mismatch: expected {meta.ContentHashHex}, got {actualHash}");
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
        }
    }
}
