using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GmTool90CN
{
    /// <summary>
    /// PVF 内单个文件条目。保持为紧凑值类型：百万级目录项不能各自持有
    /// Name/Directory/Path 三份字符串和独立对象头。运行期只保留字符串表偏移
    /// 以及读取正文所需的整数；完整路径由 PvfArchive.GetPath 按需重建。
    /// </summary>
    public readonly struct PvfEntry
    {
        public PvfEntry(int nameOffset, int directoryOffset, int chunk, int dataOffset, int dataSize, int dataType)
        {
            NameOffset = nameOffset;
            DirectoryOffset = directoryOffset;
            Chunk = chunk;
            DataOffset = dataOffset;
            DataSize = dataSize;
            DataType = dataType;
        }

        public int NameOffset { get; }
        public int DirectoryOffset { get; }
        public int Chunk { get; }
        public int DataOffset { get; }
        public int DataSize { get; }
        public int DataType { get; }
    }

    /// <summary>
    /// DNF Script.pvf (protected_nkpi) 只读读取器。
    ///
    /// V2 低内存版：
    /// - 不再 File.ReadAllBytes 整个 Script.pvf；
    /// - 目录区按需读取，正文 chunk 使用 RandomAccess 区间读取；
    /// - 解压 chunk 缓存按字节预算限制，而不是按 chunk 数量；
    /// - 单个超大 chunk 超过预算时直接使用但不缓存。
    /// </summary>
    public sealed class PvfArchive : IDisposable
    {
        private const uint MagicSignature = 0x69706B6E;
        private const int HeaderSize = 0x30;
        private const int FileItemSize = 0x18;
        private const int GroupItemSize = 8;
        private const long MaxChunkCacheBytes = 32L * 1024 * 1024;

        private SafeFileHandle _handle;
        private long _fileLength;
        private long _sourceLastWriteUtcTicks;
        private byte[] _strA = Array.Empty<byte>();
        private byte[] _strW = Array.Empty<byte>();
        private int[] _groupEnd = Array.Empty<int>();
        private PvfEntry[] _items = Array.Empty<PvfEntry>();
        // 百万文件只常驻 32-bit OrdinalIgnoreCase hash -> index。真正路径按需由
        // NameOffset/DirectoryOffset 从字符串表重建；hash 冲突再走极小 collision 列表。
        private readonly Dictionary<int, int> _pathIndex = new();
        private readonly Dictionary<int, List<int>> _pathCollisions = new();
        private long _bodyOffset;

        private readonly object _chunkSync = new();
        private readonly Dictionary<int, byte[]> _chunkCache = new();
        private readonly LinkedList<int> _chunkLru = new();
        private long _chunkCacheBytes;
        private bool _disposed;

        public int FileCount { get; private set; }
        public int GroupCount { get; private set; }
        public int HashSize { get; private set; }
        public int NameSize { get; private set; }
        public string Format { get; private set; } = "unknown";
        public string SourcePath { get; private set; } = "";
        public IReadOnlyList<PvfEntry> Items => _items;
        public long ChunkCacheBytes
        {
            get { lock (_chunkSync) return _chunkCacheBytes; }
        }
        public long ChunkCacheLimitBytes => MaxChunkCacheBytes;

        public bool IsSourceCurrent()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(SourcePath) || _handle == null || _handle.IsClosed)
                    return false;
                var info = new FileInfo(SourcePath);
                return info.Exists &&
                       info.Length == _fileLength &&
                       info.LastWriteTimeUtc.Ticks == _sourceLastWriteUtcTicks;
            }
            catch
            {
                return false;
            }
        }

        public static PvfArchive Open(string path)
        {
            var archive = new PvfArchive();
            archive.Load(path);
            return archive;
        }

        public void Load(string path)
        {
            ResetFile();
            SourcePath = path ?? "";
            if (string.IsNullOrWhiteSpace(SourcePath))
                throw new InvalidOperationException("PVF 路径为空");

            var sourceInfo = new FileInfo(SourcePath);
            _handle = File.OpenHandle(SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.RandomAccess);
            _fileLength = sourceInfo.Length;
            _sourceLastWriteUtcTicks = sourceInfo.LastWriteTimeUtc.Ticks;
            if (_fileLength < HeaderSize)
                throw new InvalidOperationException("PVF 文件过短，头部不完整");

            var header = ReadRange(0, HeaderSize);
            header = DecryptProtectedCore("hEAd", header, 0x269EC3);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != MagicSignature)
                throw new InvalidOperationException("不支持的 PVF 格式（protected_nkpi 签名不匹配）");

            FileCount = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24));
            var bodySize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32));
            GroupCount = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(36));
            HashSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(40));
            NameSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(44));
            Format = "protected_nkpi";

            if (FileCount < 0 || GroupCount < 0 || HashSize < 0 || NameSize < 0 || bodySize < 0)
                throw new InvalidOperationException("PVF 头部字段非法");

            long tableOffset = HeaderSize;
            long tableBytes = checked((long)FileCount * FileItemSize);
            long pos = checked(tableOffset + tableBytes + HashSize);
            long nameOffset = pos;
            pos = checked(pos + NameSize);
            long groupOffset = pos;
            pos = checked(pos + (long)GroupCount * GroupItemSize);
            _bodyOffset = pos;

            if (_bodyOffset > _fileLength)
                throw new InvalidOperationException("PVF 目录区越界，文件可能已损坏");

            BuildStringBuffers(nameOffset, NameSize);
            BuildGroups(groupOffset);
            BuildItems(tableOffset);
        }

        private byte[] ReadRange(long offset, int length)
        {
            if (_handle == null || _handle.IsInvalid || _handle.IsClosed)
                throw new ObjectDisposedException(nameof(PvfArchive));
            if (offset < 0 || length < 0 || offset + (long)length > _fileLength)
                throw new InvalidOperationException($"PVF 读取区间越界: offset={offset}, length={length}");

            var data = new byte[length];
            var total = 0;
            while (total < length)
            {
                var read = RandomAccess.Read(_handle, data.AsSpan(total), offset + total);
                if (read <= 0)
                    throw new EndOfStreamException($"PVF 读取提前结束: {offset}+{length}");
                total += read;
            }
            return data;
        }

        private void BuildStringBuffers(long nameOffset, int nameSize)
        {
            if (nameSize < 16 || nameOffset < 0 || nameOffset + nameSize > _fileLength)
                return;
            var buf = ReadRange(nameOffset, nameSize);
            int at = 8;
            _strA = ReadPString(buf, "StRa", 0xAA74472E, ref at) ?? Array.Empty<byte>();
            _strW = ReadPString(buf, "StRw", 0x9A82F037, ref at) ?? Array.Empty<byte>();
        }

        private static byte[] ReadPString(byte[] buf, string key, uint xorConst, ref int at)
        {
            if (at + 8 > buf.Length)
                return null;
            int encSize = unchecked((int)(BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(at)) ^ xorConst));
            at += 8;
            if (encSize <= 0 || at + encSize > buf.Length)
                return null;
            var enc = new byte[encSize];
            Buffer.BlockCopy(buf, at, enc, 0, encSize);
            at += encSize;
            var dec = DecryptPString(key, enc);
            try { return Inflate(dec); }
            catch { return null; }
        }

        private void BuildGroups(long groupOffset)
        {
            _groupEnd = new int[GroupCount];
            if (GroupCount == 0)
                return;
            var byteLength = checked(GroupCount * GroupItemSize);
            var bytes = ReadRange(groupOffset, byteLength);
            bytes = DecryptProtectedCore("grpi", bytes, 0x269EC3);
            for (var i = 0; i < GroupCount; i++)
                _groupEnd[i] = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i * GroupItemSize));
        }

        private void BuildItems(long tableOffset)
        {
            _items = new PvfEntry[FileCount];
            _pathIndex.Clear();
            _pathCollisions.Clear();
            _pathIndex.EnsureCapacity(FileCount);
            var tableSize = checked(FileCount * FileItemSize);
            var table = ReadRange(tableOffset, tableSize);

            for (var i = 0; i < FileCount; i++)
            {
                var off = i * FileItemSize;
                var nameOff = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(off));
                var pathOff = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(off + 4));
                var chunk = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(off + 8));
                var dataOff = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(off + 12));
                var dataSize = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(off + 16));
                var dataType = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(off + 20));

                _items[i] = new PvfEntry(nameOff, pathOff, chunk, dataOff, dataSize, dataType);
                var full = GetPath(i);
                if (full.Length == 0)
                    continue;

                var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(full);
                if (_pathIndex.TryAdd(hash, i))
                    continue;

                var first = _pathIndex[hash];
                if (string.Equals(GetPath(first), full, StringComparison.OrdinalIgnoreCase))
                    continue; // duplicate path: preserve the first entry, matching the old dictionary behavior.

                if (!_pathCollisions.TryGetValue(hash, out var collisions))
                {
                    collisions = new List<int>(1);
                    _pathCollisions[hash] = collisions;
                }
                var duplicate = false;
                foreach (var candidate in collisions)
                {
                    if (!string.Equals(GetPath(candidate), full, StringComparison.OrdinalIgnoreCase))
                        continue;
                    duplicate = true;
                    break;
                }
                if (!duplicate)
                    collisions.Add(i);
            }
        }

        public string GetPath(int idx)
        {
            if (idx < 0 || idx >= _items.Length)
                return "";
            var entry = _items[idx];
            var name = ResolveString(entry.NameOffset);
            var dir = ResolveString(entry.DirectoryOffset);
            return string.IsNullOrEmpty(dir) ? NormalizePath(name) : NormalizePath(dir + "/" + name);
        }

        public int Find(string relPath)
        {
            var normalized = NormalizePath(relPath);
            if (normalized.Length == 0)
                return -1;
            var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(normalized);
            if (!_pathIndex.TryGetValue(hash, out var idx))
                return -1;
            if (string.Equals(GetPath(idx), normalized, StringComparison.OrdinalIgnoreCase))
                return idx;
            if (!_pathCollisions.TryGetValue(hash, out var collisions))
                return -1;
            foreach (var candidate in collisions)
            {
                if (string.Equals(GetPath(candidate), normalized, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
            return -1;
        }

        public List<int> FindFuzzy(string keyword, int limit)
        {
            var result = new List<int>();
            var kw = (keyword ?? "").Trim();
            if (kw.Length == 0 || limit <= 0)
                return result;
            // Fuzzy path search is diagnostic-only and has no production callers.
            // Reconstruct paths on demand instead of retaining one million strings.
            for (var i = 0; i < _items.Length; i++)
            {
                if (!GetPath(i).Contains(kw, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(i);
                if (result.Count >= limit)
                    break;
            }
            return result;
        }

        public string ResolveString(int off)
        {
            if (off < 0) return "";
            return (off & 1) != 0 ? ReadUtf16(_strW, (off >> 1) * 2) : ReadCString(_strA, off >> 1);
        }

        private byte[] Chunk(int idx)
        {
            lock (_chunkSync)
            {
                if (idx < 0 || idx >= _groupEnd.Length)
                    throw new InvalidOperationException("PVF chunk 下标越界: " + idx);
                if (_chunkCache.TryGetValue(idx, out var cached))
                {
                    _chunkLru.Remove(idx);
                    _chunkLru.AddLast(idx);
                    return cached;
                }

                var prev = idx > 0 ? _groupEnd[idx - 1] : 0;
                var curr = _groupEnd[idx];
                if (curr <= prev) throw new InvalidOperationException("PVF chunk 区间非法: " + idx);
                var size = curr - prev;
                var start = _bodyOffset + prev;
                if (start < 0 || start + size > _fileLength)
                    throw new InvalidOperationException("PVF chunk 数据越界: " + idx);

                var enc = ReadRange(start, size);
                enc = DecryptProtectedCore("bODy", enc, 0x269EC3);
                var plain = Inflate(enc);
                if (plain.LongLength > MaxChunkCacheBytes)
                    return plain;

                while (_chunkCacheBytes + plain.LongLength > MaxChunkCacheBytes && _chunkLru.First != null)
                    EvictOldestChunk();
                _chunkCache[idx] = plain;
                _chunkLru.AddLast(idx);
                _chunkCacheBytes += plain.LongLength;
                return plain;
            }
        }

        private void EvictOldestChunk()
        {
            var node = _chunkLru.First;
            if (node == null) return;
            var key = node.Value;
            _chunkLru.RemoveFirst();
            if (_chunkCache.TryGetValue(key, out var bytes))
            {
                _chunkCacheBytes -= bytes.LongLength;
                _chunkCache.Remove(key);
            }
        }

        public byte[] ReadRaw(int idx)
        {
            var entry = _items[idx];
            var chunk = Chunk(entry.Chunk);
            if (entry.DataOffset < 0 || entry.DataSize < 0 || entry.DataOffset + entry.DataSize > chunk.Length)
                return Array.Empty<byte>();
            var raw = new byte[entry.DataSize];
            Buffer.BlockCopy(chunk, entry.DataOffset, raw, 0, entry.DataSize);
            return raw;
        }

        public Dictionary<int, byte[]> ReadRawBatch(IEnumerable<int> indexes)
        {
            var byChunk = new Dictionary<int, List<int>>();
            foreach (var idx in indexes)
            {
                if (idx < 0 || idx >= _items.Length) continue;
                var chunk = _items[idx].Chunk;
                if (!byChunk.TryGetValue(chunk, out var list)) { list = new List<int>(); byChunk[chunk] = list; }
                list.Add(idx);
            }
            var result = new Dictionary<int, byte[]>();
            foreach (var pair in byChunk)
            {
                byte[] chunk;
                try { chunk = Chunk(pair.Key); }
                catch { continue; }
                foreach (var idx in pair.Value)
                {
                    var entry = _items[idx];
                    if (entry.DataOffset < 0 || entry.DataSize < 0 || entry.DataOffset + entry.DataSize > chunk.Length) continue;
                    var raw = new byte[entry.DataSize];
                    Buffer.BlockCopy(chunk, entry.DataOffset, raw, 0, entry.DataSize);
                    result[idx] = raw;
                }
            }
            return result;
        }

        public string ReadText(int idx)
        {
            var entry = _items[idx];
            return DecodeText(ReadRaw(idx), entry.DataType);
        }

        public string DecodeText(byte[] raw, int dataType)
        {
            if (raw == null || raw.Length == 0) return "";
            if (dataType == 1) return DecodeScript(raw, ResolveString);
            if (dataType == 3) return Encoding.Unicode.GetString(raw);
            return DecodeByteText(raw);
        }

        public string DecodeScript(byte[] raw) => DecodeScript(raw, ResolveString);

        public static string DecodeScript(byte[] raw, Func<int, string> resolveString)
        {
            var sb = new StringBuilder(raw.Length);
            var lineCount = raw.Length / 5;
            for (var i = 0; i < lineCount; i++)
            {
                var off = i * 5;
                var tokenType = raw[off];
                var value = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(off + 1));
                switch (tokenType)
                {
                    case 0: sb.Append(value.ToString(CultureInfo.InvariantCulture)).Append(' '); break;
                    case 2: sb.Append(BitConverter.Int32BitsToSingle(value).ToString("0.00", CultureInfo.InvariantCulture)).Append(' '); break;
                    case 3: sb.Append('\n').Append(resolveString(value)).Append('\n'); break;
                    case 5: sb.Append("\n{5=``}"); break;
                    case 6: sb.Append('`').Append(resolveString(value)).Append("` "); break;
                    case 7: sb.Append("\n{7=``}"); break;
                }
            }
            return sb.ToString();
        }

        public static byte[] DecryptProtectedCore(string key, byte[] buf, uint magic)
        {
            if (string.IsNullOrEmpty(key) || buf == null || buf.Length < 4 || key.Length < 4) return buf;
            var work = new byte[buf.Length];
            Buffer.BlockCopy(buf, 0, work, 0, buf.Length);
            uint w0 = key[0], w1 = key[1], w2 = key[2], w3 = key[3];
            uint seed = unchecked(0x339E9711u * w0 + 0x393u * (w3 + 0x393u * (w2 + 0x393u * w1)));
            var size = work.Length;
            var quadCount = size >> 2;
            var tail = size - (quadCount << 2);
            for (var i = 0; i < quadCount; i++)
            {
                var t1 = unchecked(0x343FDu * seed + magic);
                seed = unchecked(0x343FDu * t1 + magic);
                var xorKey = unchecked((t1 & 0xFFFF0000u) + (seed >> 16));
                var off = i << 2;
                var v = BinaryPrimitives.ReadUInt32LittleEndian(work.AsSpan(off)) ^ xorKey;
                BinaryPrimitives.WriteUInt32LittleEndian(work.AsSpan(off), v);
            }
            if (tail > 0)
            {
                var t1 = unchecked(0x343FDu * seed + magic);
                var t2 = unchecked(0x343FDu * t1 + magic);
                var finalKey = unchecked((t1 & 0xFFFF0000u) + (t2 >> 16));
                var kb = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(kb, finalKey);
                var start = size - tail;
                for (var i = 0; i < tail; i++) work[start + i] ^= kb[i];
            }
            return work;
        }

        public static byte[] DecryptPString(string key, byte[] buf) => DecryptProtectedCore(key, buf, 0x269EC9);

        private static byte[] Inflate(byte[] data)
        {
            using var input = new MemoryStream(data, false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }

        private static string ReadCString(byte[] buf, int start)
        {
            if (buf == null || start < 0 || start >= buf.Length) return "";
            var end = Array.IndexOf(buf, (byte)0, start);
            if (end < 0) return "";
            return DecodeByteText(buf.AsSpan(start, end - start));
        }

        private static string ReadUtf16(byte[] buf, int start)
        {
            if (buf == null || start < 0 || start >= buf.Length) return "";
            var end = start;
            while (end + 1 < buf.Length) { if (buf[end] == 0 && buf[end + 1] == 0) break; end += 2; }
            if (end <= start) return "";
            return Encoding.Unicode.GetString(buf, start, end - start);
        }

        private static readonly Encoding Gb18030 = CreateGb18030();

        private static Encoding CreateGb18030()
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); return Encoding.GetEncoding("gb18030"); }
            catch { return null; }
        }

        public static string DecodeByteText(ReadOnlySpan<byte> raw)
        {
            if (raw.Length == 0) return "";
            try { return new UTF8Encoding(false, true).GetString(raw); }
            catch { }
            if (Gb18030 != null) { try { return Gb18030.GetString(raw); } catch { } }
            return Encoding.Latin1.GetString(raw);
        }

        public static string DecodeByteText(byte[] raw) => raw == null ? "" : DecodeByteText(raw.AsSpan());

        public static string NormalizePath(string value)
        {
            value = (value ?? "").Replace('\\', '/').Trim();
            while (value.StartsWith("./") || value.StartsWith("/")) value = value.StartsWith("./") ? value[2..] : value[1..];
            if (value.Length == 0) return "";
            var parts = new List<string>();
            foreach (var part in value.Split('/'))
            {
                if (part.Length == 0 || part == ".") continue;
                if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
                parts.Add(part);
            }
            return string.Join('/', parts);
        }

        public static string PathKey(string value) => NormalizePath(value).ToLowerInvariant();

        private void ResetFile()
        {
            lock (_chunkSync)
            {
                _chunkCache.Clear();
                _chunkLru.Clear();
                _chunkCacheBytes = 0;
                _pathIndex.Clear();
                _pathCollisions.Clear();
                _items = Array.Empty<PvfEntry>();
                _groupEnd = Array.Empty<int>();
                _strA = Array.Empty<byte>();
                _strW = Array.Empty<byte>();
                _bodyOffset = 0;
                FileCount = 0;
                GroupCount = 0;
                HashSize = 0;
                NameSize = 0;
                Format = "unknown";
                if (_handle != null) { try { _handle.Dispose(); } catch { } _handle = null; }
                _fileLength = 0;
                _sourceLastWriteUtcTicks = 0;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ResetFile();
            GC.SuppressFinalize(this);
        }
    }
}
