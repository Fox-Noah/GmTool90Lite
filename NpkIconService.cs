using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace GmTool90CN
{
    /// <summary>
    /// Read-only DNF NPK/IMG item-icon renderer.
    ///
    /// Design goals:
    /// - never unpack all ImagePacks2 files;
    /// - derive the authoritative NPK from the PVF [icon] IMG path;
    /// - cache only small NPK directory metadata (bounded LRU);
    /// - render one frame on demand and persist the resulting PNG on disk.
    ///
    /// NPK/IMG layout follows the long-lived NeoplePack_Bill / Neople Img File
    /// format. The implementation was validated against the user's 90CN
    /// ImagePacks2 and intentionally fails closed on unsupported IMG variants.
    /// </summary>
    public sealed class NpkIconService
    {
        private const string NpkMagic = "NeoplePack_Bill";
        private const string ImgMagic = "Neople Img File";
        private const int NpkPathBytes = 256;
        private const int MaxDirectoryCacheEntries = 64;
        private const int RenderLockStripeCount = 64;
        private const int MaxNpkAlbumCount = 200000;
        private const int MaxImageDimension = 4096;
        private const int MaxFrameBytes = 64 * 1024 * 1024;

        private readonly object _sync = new();
        private readonly Dictionary<string, NpkDirectory> _directories =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _directoryLru = new();
        private readonly Dictionary<string, LinkedListNode<string>> _directoryLruNodes =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, NpkFileStamp> _npkFiles =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly object[] _renderLocks =
            Enumerable.Range(0, RenderLockStripeCount).Select(_ => new object()).ToArray();

        private string _root = "";
        private string _error = "";

        private static readonly byte[] NpkPathKey = BuildNpkPathKey();

        public string RootPath
        {
            get { lock (_sync) return _root; }
        }

        public string Error
        {
            get { lock (_sync) return _error; }
        }

        public bool Ready
        {
            get
            {
                lock (_sync)
                    return _root.Length > 0 && Directory.Exists(_root) && _npkFiles.Count > 0;
            }
        }

        public void Configure(string root)
        {
            root = NormalizeRoot(root);
            lock (_sync)
            {
                if (string.Equals(_root, root, StringComparison.OrdinalIgnoreCase) &&
                    _npkFiles.Count > 0)
                    return;

                _root = root;
                _error = "";
                _npkFiles.Clear();
                _directories.Clear();
                _directoryLru.Clear();
                _directoryLruNodes.Clear();

                if (root.Length == 0)
                {
                    _error = "未设置 NPK 目录";
                    return;
                }
                if (!Directory.Exists(root))
                {
                    _error = "找不到 NPK 目录: " + root;
                    return;
                }

                try
                {
                    foreach (var path in Directory.EnumerateFiles(root, "*.NPK", SearchOption.TopDirectoryOnly))
                    {
                        var info = new FileInfo(path);
                        _npkFiles[info.Name] = new NpkFileStamp(
                            info.FullName,
                            info.Length,
                            info.LastWriteTimeUtc.Ticks);
                    }
                    if (_npkFiles.Count == 0)
                        _error = "目录中没有找到 .NPK 文件: " + root;
                }
                catch (Exception ex)
                {
                    _npkFiles.Clear();
                    _error = "读取 NPK 目录失败: " + ex.GetBaseException().Message;
                }
            }
        }

        public object Status()
        {
            lock (_sync)
            {
                return new
                {
                    ready = _root.Length > 0 && Directory.Exists(_root) && _npkFiles.Count > 0,
                    path = _root,
                    npk_count = _npkFiles.Count,
                    directory_cache_count = _directories.Count,
                    png_cache_path = IconCacheDirectory,
                    error = string.IsNullOrWhiteSpace(_error) ? null : _error,
                    mode = "on_demand_npk_img_frame_to_png",
                };
            }
        }

        public bool TryRender(ItemInfo item, out NpkIconResult result)
        {
            result = new NpkIconResult();
            if (item == null || item.Id <= 0 ||
                string.IsNullOrWhiteSpace(item.IconPath) || item.IconIndex < 0)
            {
                result.Error = "物品 PVF 没有有效 [icon] 引用。";
                return false;
            }

            var imgPath = NormalizeImgPath(item.IconPath);
            if (imgPath.Length == 0)
            {
                result.Error = "物品图标 IMG 路径为空。";
                return false;
            }

            NpkFileStamp npk;
            lock (_sync)
            {
                if (_npkFiles.Count == 0)
                {
                    result.Error = _error.Length > 0 ? _error : "NPK 目录尚未加载。";
                    return false;
                }

                var npkName = NpkNameForImg(imgPath);
                if (!_npkFiles.TryGetValue(npkName, out npk))
                {
                    result.Error = $"找不到图标 NPK: {npkName}（IMG={imgPath}）";
                    return false;
                }
            }

            var cacheKey = IconCacheKey(npk, imgPath, item.IconIndex);
            var cachePath = Path.Combine(IconCacheDirectory, cacheKey + ".png");
            var renderLock = _renderLocks[
                (StringComparer.Ordinal.GetHashCode(cacheKey) & int.MaxValue) % _renderLocks.Length];
            lock (renderLock)
            {
                try
                {
                    if (File.Exists(cachePath))
                    {
                        result = new NpkIconResult
                        {
                            Success = true,
                            PngPath = cachePath,
                            NpkPath = npk.Path,
                            ImgPath = imgPath,
                            FrameIndex = item.IconIndex,
                            CacheHit = true,
                        };
                        return true;
                    }

                    var directory = GetDirectory(npk);
                    if (directory == null ||
                        !directory.ByPath.TryGetValue(imgPath, out var album))
                    {
                        result.Error = $"NPK 中找不到 IMG: {imgPath}";
                        return false;
                    }

                    using var stream = new FileStream(
                        npk.Path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        64 * 1024,
                        FileOptions.RandomAccess);

                    if (!TryDecodeFrame(stream, album, item.IconIndex, out var frame, out var decodeError))
                    {
                        result.Error = decodeError;
                        return false;
                    }
                    if (frame.Width <= 0 || frame.Height <= 0)
                    {
                        result.Error = $"IMG frame {item.IconIndex} 是空帧（0x0），没有可渲染的图像。";
                        return false;
                    }

                    Directory.CreateDirectory(IconCacheDirectory);
                    var png = PngEncoder.EncodeRgba(frame.Width, frame.Height, frame.Rgba);
                    var temp = cachePath + "." + Environment.ProcessId + "." +
                        Environment.CurrentManagedThreadId + ".tmp";
                    File.WriteAllBytes(temp, png);
                    File.Move(temp, cachePath, true);

                    result = new NpkIconResult
                    {
                        Success = true,
                        PngPath = cachePath,
                        NpkPath = npk.Path,
                        ImgPath = imgPath,
                        FrameIndex = item.IconIndex,
                        Width = frame.Width,
                        Height = frame.Height,
                        ImgVersion = frame.Version,
                        ColorBits = frame.ColorBits,
                        Compression = frame.Compression,
                        CacheHit = false,
                    };
                    return true;
                }
                catch (Exception ex)
                {
                    result.Error = ex.GetBaseException().Message;
                    return false;
                }
            }
        }

        public object InspectNpk(string npkName, string contains = "", int limit = 200)
        {
            npkName = Path.GetFileName((npkName ?? "").Trim());
            if (npkName.Length == 0)
                throw new InvalidOperationException("NPK 名称不能为空。");
            NpkFileStamp npk;
            lock (_sync)
            {
                if (!_npkFiles.TryGetValue(npkName, out npk))
                    throw new InvalidOperationException("找不到 NPK: " + npkName);
            }
            var directory = GetDirectory(npk);
            var needle = (contains ?? "").Trim();
            var paths = directory.ByPath.Keys
                .Where(x => needle.Length == 0 || x.Contains(needle, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Clamp(limit, 1, 2000))
                .ToArray();
            return new
            {
                success = true,
                npk = npkName,
                count = directory.ByPath.Count,
                matched = paths.Length,
                paths,
            };
        }

        public bool HasNpk(string npkName)
        {
            npkName = Path.GetFileName((npkName ?? "").Trim());
            if (npkName.Length == 0)
                return false;
            lock (_sync)
                return _npkFiles.ContainsKey(npkName);
        }

        public bool HasImg(string npkName, string imgPath)
        {
            npkName = Path.GetFileName((npkName ?? "").Trim());
            imgPath = NormalizeImgPath(imgPath);
            if (npkName.Length == 0 || imgPath.Length == 0)
                return false;

            NpkFileStamp npk;
            lock (_sync)
            {
                if (!_npkFiles.TryGetValue(npkName, out npk))
                    return false;
            }

            try
            {
                var directory = GetDirectory(npk);
                return directory != null && directory.ByPath.ContainsKey(imgPath);
            }
            catch
            {
                return false;
            }
        }

        public bool TryFindImgBySuffix(
            string npkName,
            string pathContains,
            string fileSuffix,
            out string imgPath)
        {
            imgPath = "";
            npkName = Path.GetFileName((npkName ?? "").Trim());
            pathContains = NormalizeImgFragment(pathContains);
            fileSuffix = (fileSuffix ?? "").Trim().Replace('\\', '/');
            if (npkName.Length == 0 || fileSuffix.Length == 0)
                return false;

            NpkFileStamp npk;
            lock (_sync)
            {
                if (!_npkFiles.TryGetValue(npkName, out npk))
                    return false;
            }

            try
            {
                var directory = GetDirectory(npk);
                var candidates = directory.ByPath.Keys
                    .Where(x =>
                        (pathContains.Length == 0 ||
                         x.Contains(pathContains, StringComparison.OrdinalIgnoreCase)) &&
                        ImgFileName(x).EndsWith(fileSuffix, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => ImgFileName(x).StartsWith("(tn)", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenBy(x => ImgFileName(x).Length)
                    .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (candidates.Length == 0)
                    return false;
                imgPath = candidates[0];
                return true;
            }
            catch
            {
                return false;
            }
        }

        public object InspectImg(string npkName, string imgPath, int limit = 200)
        {
            npkName = Path.GetFileName((npkName ?? "").Trim());
            imgPath = NormalizeImgPath(imgPath);
            if (npkName.Length == 0 || imgPath.Length == 0)
                throw new InvalidOperationException("NPK / IMG 参数不能为空。");
            NpkFileStamp npk;
            lock (_sync)
            {
                if (!_npkFiles.TryGetValue(npkName, out npk))
                    throw new InvalidOperationException("找不到 NPK: " + npkName);
            }
            var directory = GetDirectory(npk);
            if (!directory.ByPath.TryGetValue(imgPath, out var album))
                throw new InvalidOperationException("NPK 中找不到 IMG: " + imgPath);

            using var stream = new FileStream(npk.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var inspected = ReadFrameRecords(stream, album);
            var rows = inspected.Records
                .Take(Math.Clamp(limit, 1, 2000))
                .Select((x, i) => new
                {
                    index = i,
                    link = x.IsLink,
                    link_target = x.LinkTarget,
                    color_bits = x.Type,
                    compression = x.Compression,
                    width = x.Width,
                    height = x.Height,
                    x = x.X,
                    y = x.Y,
                    frame_width = x.FrameWidth,
                    frame_height = x.FrameHeight,
                })
                .ToArray();
            return new
            {
                success = true,
                npk = npkName,
                img = imgPath,
                version = inspected.Version,
                frame_count = inspected.Records.Length,
                frames = rows,
            };
        }

        public bool TryRenderFrame(string npkName, string imgPath, int frameIndex, out NpkFrameResult result)
        {
            result = new NpkFrameResult();
            npkName = Path.GetFileName((npkName ?? "").Trim());
            imgPath = NormalizeImgPath(imgPath);
            NpkFileStamp npk;
            lock (_sync)
            {
                if (!_npkFiles.TryGetValue(npkName, out npk))
                {
                    result.Error = "找不到 NPK: " + npkName;
                    return false;
                }
            }

            try
            {
                var directory = GetDirectory(npk);
                if (!directory.ByPath.TryGetValue(imgPath, out var album))
                {
                    result.Error = "NPK 中找不到 IMG: " + imgPath;
                    return false;
                }

                using var stream = new FileStream(npk.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (!TryDecodeFrame(stream, album, frameIndex, out var frame, out var error))
                {
                    result.Error = error;
                    return false;
                }
                if (frame.Width <= 0 || frame.Height <= 0)
                {
                    result.Error = $"IMG frame {frameIndex} 是空帧（0x0），没有可渲染的图像。";
                    return false;
                }

                var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes(
                    npk.Path + "|" + npk.Length + "|" + npk.LastWriteTicks + "|" + imgPath + "|" + frameIndex));
                var key = Convert.ToHexString(keyBytes.AsSpan(0, 12)).ToLowerInvariant();
                var dir = Path.Combine(AppContext.BaseDirectory, "cache", "npk_frames");
                Directory.CreateDirectory(dir);
                var pngPath = Path.Combine(dir, key + ".png");
                if (!File.Exists(pngPath))
                    File.WriteAllBytes(pngPath, PngEncoder.EncodeRgba(frame.Width, frame.Height, frame.Rgba));

                result = new NpkFrameResult
                {
                    Success = true,
                    PngPath = pngPath,
                    NpkName = npkName,
                    ImgPath = imgPath,
                    FrameIndex = frameIndex,
                    ResolvedFrameIndex = frame.ResolvedFrameIndex,
                    Width = frame.Width,
                    Height = frame.Height,
                    X = frame.X,
                    Y = frame.Y,
                    FrameWidth = frame.FrameWidth,
                    FrameHeight = frame.FrameHeight,
                    Version = frame.Version,
                };
                return true;
            }
            catch (Exception ex)
            {
                result.Error = ex.GetBaseException().Message;
                return false;
            }
        }

        public bool TryRenderComposite(
            IReadOnlyList<NpkCompositeLayer> layers,
            int frameIndex,
            int padding,
            out NpkCompositeResult result)
        {
            result = new NpkCompositeResult();
            if (layers == null || layers.Count == 0)
            {
                result.Error = "合成图层不能为空。";
                return false;
            }

            try
            {
                const string compositeRendererVersion = "20260925-pvf-palette-v7";
                var decoded = new List<(NpkCompositeLayer Layer, DecodedFrame Frame, NpkFileStamp Stamp)>();
                var keyBuilder = new StringBuilder();
                keyBuilder.Append(compositeRendererVersion)
                    .Append('|').Append(frameIndex).Append('|').Append(padding);
                foreach (var layer in layers)
                {
                    var npkName = Path.GetFileName((layer?.NpkName ?? "").Trim());
                    var imgPath = NormalizeImgPath(layer?.ImgPath ?? "");
                    var layerFrameIndex = layer?.FrameIndex ?? frameIndex;
                    var layerPaletteIndex = layer?.PaletteIndex ?? 0;
                    NpkFileStamp npk;
                    lock (_sync)
                    {
                        if (!_npkFiles.TryGetValue(npkName, out npk))
                            throw new InvalidOperationException("找不到 NPK: " + npkName);
                    }
                    var directory = GetDirectory(npk);
                    if (!directory.ByPath.TryGetValue(imgPath, out var album))
                        throw new InvalidOperationException("NPK 中找不到 IMG: " + imgPath);

                    using var stream = new FileStream(npk.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (!TryDecodeFrame(
                            stream,
                            album,
                            layerFrameIndex,
                            layerPaletteIndex,
                            out var frame,
                            out var error))
                        throw new InvalidOperationException(imgPath + ": " + error);
                    decoded.Add((layer, frame, npk));
                    keyBuilder.Append('|').Append(npkName).Append(':').Append(npk.Length)
                        .Append(':').Append(npk.LastWriteTicks).Append(':').Append(imgPath)
                        .Append(':').Append(layerFrameIndex)
                        .Append(':').Append(layerPaletteIndex)
                        .Append(':').Append(frame.ResolvedFrameIndex);
                }

                // IMG 的 0x0 帧表示该图层在这一帧不绘制，按透明处理。
                var visible = decoded
                    .Where(x => x.Frame.Width > 0 && x.Frame.Height > 0)
                    .ToList();
                if (visible.Count == 0)
                    throw new InvalidOperationException($"当前帧 {frameIndex} 的所有图层均为空帧，无法合成。");

                padding = Math.Clamp(padding, 0, 64);
                var minDrawX = visible.Min(x => x.Frame.X);
                var minDrawY = visible.Min(x => x.Frame.Y);
                var maxDrawX = visible.Max(x => x.Frame.X + x.Frame.Width);
                var maxDrawY = visible.Max(x => x.Frame.Y + x.Frame.Height);
                var canvasMinX = checked(minDrawX - padding);
                var canvasMinY = checked(minDrawY - padding);
                var canvasMaxX = checked(maxDrawX + padding);
                var canvasMaxY = checked(maxDrawY + padding);
                var canvasWidth = checked(canvasMaxX - canvasMinX);
                var canvasHeight = checked(canvasMaxY - canvasMinY);
                if (canvasWidth <= 0 || canvasHeight <= 0 ||
                    canvasWidth > MaxImageDimension || canvasHeight > MaxImageDimension)
                    throw new InvalidOperationException($"合成画布尺寸非法: {canvasWidth}x{canvasHeight}");

                var canvas = new byte[checked(canvasWidth * canvasHeight * 4)];
                foreach (var item in visible)
                    BlendLayer(canvas, canvasWidth, canvasHeight, item.Frame, -canvasMinX, -canvasMinY);

                var minX = canvasWidth;
                var minY = canvasHeight;
                var maxX = -1;
                var maxY = -1;
                for (var y = 0; y < canvasHeight; y++)
                {
                    for (var x = 0; x < canvasWidth; x++)
                    {
                        if (canvas[(y * canvasWidth + x) * 4 + 3] == 0)
                            continue;
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                    }
                }
                if (maxX < minX || maxY < minY)
                    throw new InvalidOperationException("合成结果完全透明。");

                minX = Math.Max(0, minX - padding);
                minY = Math.Max(0, minY - padding);
                maxX = Math.Min(canvasWidth - 1, maxX + padding);
                maxY = Math.Min(canvasHeight - 1, maxY + padding);

                var outWidth = maxX - minX + 1;
                var outHeight = maxY - minY + 1;
                var output = new byte[checked(outWidth * outHeight * 4)];
                for (var y = 0; y < outHeight; y++)
                {
                    Buffer.BlockCopy(
                        canvas,
                        ((minY + y) * canvasWidth + minX) * 4,
                        output,
                        y * outWidth * 4,
                        outWidth * 4);
                }

                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(keyBuilder.ToString()));
                var key = Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
                var dir = Path.Combine(AppContext.BaseDirectory, "cache", "character_composites");
                Directory.CreateDirectory(dir);
                var pngPath = Path.Combine(dir, key + ".png");
                var renderLock = _renderLocks[
                    (StringComparer.Ordinal.GetHashCode(key) & int.MaxValue) % _renderLocks.Length];
                lock (renderLock)
                {
                    if (!File.Exists(pngPath))
                    {
                        var temp = pngPath + "." + Environment.ProcessId + "." +
                                   Environment.CurrentManagedThreadId + ".tmp";
                        File.WriteAllBytes(temp, PngEncoder.EncodeRgba(outWidth, outHeight, output));
                        File.Move(temp, pngPath, true);
                    }
                }

                result = new NpkCompositeResult
                {
                    Success = true,
                    PngPath = pngPath,
                    FrameIndex = frameIndex,
                    CanvasWidth = canvasWidth,
                    CanvasHeight = canvasHeight,
                    CropX = minX,
                    CropY = minY,
                    Width = outWidth,
                    Height = outHeight,
                    LayerCount = decoded.Count,
                };
                return true;
            }
            catch (Exception ex)
            {
                result.Error = ex.GetBaseException().Message;
                return false;
            }
        }

        private static void BlendLayer(
            byte[] canvas,
            int canvasWidth,
            int canvasHeight,
            DecodedFrame frame,
            int offsetX,
            int offsetY)
        {
            for (var sy = 0; sy < frame.Height; sy++)
            {
                var dy = frame.Y + offsetY + sy;
                if (dy < 0 || dy >= canvasHeight)
                    continue;
                for (var sx = 0; sx < frame.Width; sx++)
                {
                    var dx = frame.X + offsetX + sx;
                    if (dx < 0 || dx >= canvasWidth)
                        continue;
                    var si = (sy * frame.Width + sx) * 4;
                    var sa = frame.Rgba[si + 3];
                    if (sa == 0)
                        continue;
                    var di = (dy * canvasWidth + dx) * 4;
                    if (sa == 255 || canvas[di + 3] == 0)
                    {
                        canvas[di] = frame.Rgba[si];
                        canvas[di + 1] = frame.Rgba[si + 1];
                        canvas[di + 2] = frame.Rgba[si + 2];
                        canvas[di + 3] = sa;
                        continue;
                    }
                    var da = canvas[di + 3];
                    var outA = sa + ((da * (255 - sa) + 127) / 255);
                    for (var c = 0; c < 3; c++)
                    {
                        var srcPremul = frame.Rgba[si + c] * sa;
                        var dstPremul = canvas[di + c] * da * (255 - sa) / 255;
                        canvas[di + c] = (byte)Math.Clamp((srcPremul + dstPremul + outA / 2) / outA, 0, 255);
                    }
                    canvas[di + 3] = (byte)outA;
                }
            }
        }

        public static string NormalizeImgPath(string value)
        {
            var path = (value ?? "").Trim()
                .Replace('\\', '/')
                .TrimStart('/');
            while (path.Contains("//", StringComparison.Ordinal))
                path = path.Replace("//", "/", StringComparison.Ordinal);
            if (!path.StartsWith("sprite/", StringComparison.OrdinalIgnoreCase))
                path = "sprite/" + path;
            return path.ToLowerInvariant();
        }

        private static string NormalizeImgFragment(string value)
        {
            var path = (value ?? "").Trim().Replace('\\', '/');
            while (path.Contains("//", StringComparison.Ordinal))
                path = path.Replace("//", "/", StringComparison.Ordinal);
            return path.Trim('/').ToLowerInvariant();
        }

        private static string ImgFileName(string value)
        {
            var path = (value ?? "").Replace('\\', '/').TrimEnd('/');
            var slash = path.LastIndexOf('/');
            return slash >= 0 ? path[(slash + 1)..] : path;
        }

        public static string NpkNameForImg(string imgPath)
        {
            imgPath = NormalizeImgPath(imgPath);
            var slash = imgPath.LastIndexOf('/');
            var folder = slash > 0 ? imgPath[..slash] : "sprite";
            return folder.Replace('/', '_') + ".NPK";
        }

        private string IconCacheDirectory =>
            Path.Combine(AppContext.BaseDirectory, "cache", "item_icons");

        private static string NormalizeRoot(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "";
            try { return Path.GetFullPath(value.Trim()); }
            catch { return value.Trim(); }
        }
        private NpkDirectory GetDirectory(NpkFileStamp stamp)
        {
            lock (_sync)
            {
                if (_directories.TryGetValue(stamp.Path, out var cached) &&
                    cached.Length == stamp.Length &&
                    cached.LastWriteTicks == stamp.LastWriteTicks)
                {
                    TouchDirectoryLru(stamp.Path);
                    return cached;
                }
            }

            var parsed = ReadNpkDirectory(stamp);
            lock (_sync)
            {
                _directories[stamp.Path] = parsed;
                TouchDirectoryLru(stamp.Path);
                while (_directories.Count > MaxDirectoryCacheEntries &&
                       _directoryLru.Last != null)
                {
                    var key = _directoryLru.Last.Value;
                    _directoryLru.RemoveLast();
                    _directoryLruNodes.Remove(key);
                    _directories.Remove(key);
                }
            }
            return parsed;
        }

        private void TouchDirectoryLru(string key)
        {
            if (_directoryLruNodes.TryGetValue(key, out var existing))
                _directoryLru.Remove(existing);
            var node = _directoryLru.AddFirst(key);
            _directoryLruNodes[key] = node;
        }

        private static NpkDirectory ReadNpkDirectory(NpkFileStamp stamp)
        {
            using var stream = new FileStream(
                stamp.Path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                64 * 1024,
                FileOptions.SequentialScan);
            var magicBytes = ReadExact(stream, 16);
            var magic = Encoding.ASCII.GetString(magicBytes).TrimEnd('\0');
            if (!string.Equals(magic, NpkMagic, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "不是 NeoplePack_Bill NPK: " + Path.GetFileName(stamp.Path));

            var count = ReadInt32(stream);
            if (count < 0 || count > MaxNpkAlbumCount)
                throw new InvalidOperationException("NPK IMG 数量非法: " + count);

            var byPath = new Dictionary<string, NpkAlbum>(count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < count; i++)
            {
                var offset = ReadInt32(stream);
                var length = ReadInt32(stream);
                var encrypted = ReadExact(stream, NpkPathBytes);
                var path = DecryptNpkPath(encrypted);
                if (path.Length == 0 || offset < 0 || length < 0)
                    continue;
                byPath.TryAdd(NormalizeImgPath(path), new NpkAlbum(offset, length));
            }
            return new NpkDirectory(stamp.Length, stamp.LastWriteTicks, byPath);
        }

        private static string DecryptNpkPath(byte[] encrypted)
        {
            Span<byte> decoded = stackalloc byte[NpkPathBytes];
            var length = 0;
            for (var i = 0; i < NpkPathBytes; i++)
            {
                var value = (byte)(encrypted[i] ^ NpkPathKey[i]);
                if (value == 0)
                    break;
                decoded[length++] = value;
            }
            if (length == 0)
                return "";
            // 90CN resource paths are overwhelmingly ASCII. UTF-8 matches the
            // classic ExtractorSharp reader and preserves all observed paths.
            return Encoding.UTF8.GetString(decoded[..length]);
        }

        private static byte[] BuildNpkPathKey()
        {
            const string header = "puchikon@neople dungeon and fighter ";
            var key = new byte[256];
            var headerBytes = Encoding.UTF8.GetBytes(header);
            Buffer.BlockCopy(headerBytes, 0, key, 0, headerBytes.Length);
            var dnf = Encoding.ASCII.GetBytes("DNF");
            for (var i = headerBytes.Length; i < 255; i++)
                key[i] = dnf[i % 3];
            key[255] = 0;
            return key;
        }

        private static string IconCacheKey(
            NpkFileStamp npk,
            string imgPath,
            int frameIndex)
        {
            var raw = string.Join(
                "|",
                npk.Path.ToLowerInvariant(),
                npk.Length.ToString(CultureInfo.InvariantCulture),
                npk.LastWriteTicks.ToString(CultureInfo.InvariantCulture),
                imgPath.ToLowerInvariant(),
                frameIndex.ToString(CultureInfo.InvariantCulture));
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
        }

        private static bool TryDecodeFrame(
            Stream stream,
            NpkAlbum album,
            int frameIndex,
            out DecodedFrame frame,
            out string error) =>
            TryDecodeFrame(
                stream,
                album,
                frameIndex,
                0,
                out frame,
                out error);

        private static bool TryDecodeFrame(
            Stream stream,
            NpkAlbum album,
            int frameIndex,
            int paletteIndex,
            out DecodedFrame frame,
            out string error)
        {
            frame = default;
            error = "";
            if (frameIndex < 0)
            {
                error = "IMG frame index 不能为负数。";
                return false;
            }
            if (album.Offset < 0 || album.Offset >= stream.Length)
            {
                error = "IMG offset 越界。";
                return false;
            }

            stream.Position = album.Offset;
            var magicBytes = ReadExact(stream, 16);
            var magic = Encoding.ASCII.GetString(magicBytes).TrimEnd('\0');
            if (!string.Equals(magic, ImgMagic, StringComparison.Ordinal))
            {
                error = "暂不支持该 IMG 头: " + magic;
                return false;
            }

            var indexLength = ReadInt64(stream);
            var version = ReadInt32(stream);
            var count = ReadInt32(stream);
            if (count <= 0 || count > 200000 || frameIndex >= count)
            {
                error = $"IMG frame 越界: index={frameIndex}, count={count}";
                return false;
            }
            if (indexLength < 0 || indexLength > album.Length)
            {
                error = "IMG index length 非法: " + indexLength;
                return false;
            }

            switch (version)
            {
                case 2:
                    return TryDecodeIndexedFrames(
                        stream,
                        album,
                        version,
                        count,
                        indexLength,
                        null,
                        frameIndex,
                        out frame,
                        out error);
                case 4:
                    {
                        var palette = ReadPalette(stream);
                        return TryDecodeIndexedFrames(
                            stream,
                            album,
                            version,
                            count,
                            indexLength,
                            palette,
                            frameIndex,
                            out frame,
                            out error);
                    }
                case 5:
                    return TryDecodeV5Frame(
                        stream,
                        album,
                        count,
                        frameIndex,
                        out frame,
                        out error);
                case 6:
                    {
                        var tableCount = ReadInt32(stream);
                        if (tableCount <= 0 || tableCount > 256)
                        {
                            error = "IMG v6 palette table 数量非法: " + tableCount;
                            return false;
                        }
                        var selectedPaletteIndex =
                            paletteIndex >= 0 && paletteIndex < tableCount
                                ? paletteIndex
                                : 0;
                        RgbaColor[] selected = null;
                        for (var i = 0; i < tableCount; i++)
                        {
                            var palette = ReadPalette(stream);
                            if (i == selectedPaletteIndex)
                                selected = palette;
                        }
                        return TryDecodeIndexedFrames(
                            stream,
                            album,
                            version,
                            count,
                            indexLength,
                            selected,
                            frameIndex,
                            out frame,
                            out error);
                    }
                default:
                    error = $"暂不支持 IMG v{version}；物品图标请求已安全跳过。";
                    return false;
            }
        }

        private static ImgInspection ReadFrameRecords(Stream stream, NpkAlbum album)
        {
            if (album.Offset < 0 || album.Offset >= stream.Length)
                throw new InvalidOperationException("IMG offset 越界。");
            stream.Position = album.Offset;
            var magicBytes = ReadExact(stream, 16);
            var magic = Encoding.ASCII.GetString(magicBytes).TrimEnd('\0');
            if (!string.Equals(magic, ImgMagic, StringComparison.Ordinal))
                throw new InvalidOperationException("暂不支持该 IMG 头: " + magic);

            var indexLength = ReadInt64(stream);
            var version = ReadInt32(stream);
            var count = ReadInt32(stream);
            if (count <= 0 || count > 200000)
                throw new InvalidOperationException("IMG frame count 非法: " + count);
            if (indexLength < 0 || indexLength > album.Length)
                throw new InvalidOperationException("IMG index length 非法: " + indexLength);

            switch (version)
            {
                case 2:
                    break;
                case 4:
                    _ = ReadPalette(stream);
                    break;
                case 5:
                    return ReadV5FrameRecords(stream, album, count);
                case 6:
                    {
                        var tableCount = ReadInt32(stream);
                        if (tableCount <= 0 || tableCount > 256)
                            throw new InvalidOperationException("IMG v6 palette table 数量非法: " + tableCount);
                        for (var i = 0; i < tableCount; i++)
                            _ = ReadPalette(stream);
                        break;
                    }
                default:
                    throw new InvalidOperationException("暂不支持 IMG v" + version);
            }

            var indexStart = stream.Position;
            var dataStart = checked(indexStart + indexLength);
            if (dataStart < indexStart || dataStart > stream.Length)
                throw new InvalidOperationException("IMG data start 越界。");

            var records = new FrameRecord[count];
            long dataCursor = dataStart;
            for (var i = 0; i < count; i++)
            {
                if (stream.Position + 4 > dataStart)
                    throw new InvalidOperationException("IMG frame index table 提前结束。");
                var type = ReadInt32(stream);
                if (type == 0x11)
                {
                    records[i] = new FrameRecord
                    {
                        Type = type,
                        LinkTarget = ReadInt32(stream),
                        IsLink = true,
                    };
                    continue;
                }

                var compression = ReadInt32(stream);
                var width = ReadInt32(stream);
                var height = ReadInt32(stream);
                var storedLength = ReadInt32(stream);
                var x = ReadInt32(stream);
                var y = ReadInt32(stream);
                var frameWidth = ReadInt32(stream);
                var frameHeight = ReadInt32(stream);

                // 0x0 是 IMG 的合法空帧：该帧不绘制任何像素，数据段通常为空。
                if (width == 0 && height == 0)
                {
                    if (storedLength < 0 || storedLength > MaxFrameBytes)
                        throw new InvalidOperationException($"IMG frame {i} 空帧数据长度非法: {storedLength}");
                    records[i] = new FrameRecord
                    {
                        Type = type,
                        Compression = compression,
                        StoredLength = storedLength,
                        EffectiveLength = storedLength,
                        X = x,
                        Y = y,
                        FrameWidth = frameWidth,
                        FrameHeight = frameHeight,
                        DataOffset = dataCursor,
                        IsEmpty = true,
                    };
                    dataCursor = checked(dataCursor + storedLength);
                    if (dataCursor > album.Offset + (long)album.Length || dataCursor > stream.Length)
                        throw new InvalidOperationException($"IMG frame {i} 数据越界。");
                    continue;
                }

                if (width < 0 || height < 0 ||
                    width > MaxImageDimension || height > MaxImageDimension)
                    throw new InvalidOperationException($"IMG frame {i} 尺寸非法: {width}x{height}");

                var expectedRaw = ExpectedRawBytes(type, width, height);
                var effectiveLength = compression == 0x05 ? expectedRaw : storedLength;
                if (effectiveLength < 0 || effectiveLength > MaxFrameBytes)
                    throw new InvalidOperationException($"IMG frame {i} 数据长度非法: {effectiveLength}");

                records[i] = new FrameRecord
                {
                    Type = type,
                    Compression = compression,
                    Width = width,
                    Height = height,
                    StoredLength = storedLength,
                    EffectiveLength = effectiveLength,
                    X = x,
                    Y = y,
                    FrameWidth = frameWidth,
                    FrameHeight = frameHeight,
                    DataOffset = dataCursor,
                };
                dataCursor = checked(dataCursor + effectiveLength);
                if (dataCursor > album.Offset + (long)album.Length || dataCursor > stream.Length)
                    throw new InvalidOperationException($"IMG frame {i} 数据越界。");
            }
            return new ImgInspection(version, records);
        }


        private static ImgInspection ReadV5FrameRecords(Stream stream, NpkAlbum album, int count)
        {
            ReadV5Index(stream, album, count, out var records, out _, out _);
            return new ImgInspection(5, records);
        }

        private static bool TryDecodeV5Frame(
            Stream stream,
            NpkAlbum album,
            int count,
            int requestedIndex,
            out DecodedFrame frame,
            out string error)
        {
            frame = default;
            error = "";
            try
            {
                ReadV5Index(stream, album, count, out var records, out var sprites, out var palette);

                var resolvedIndex = requestedIndex;
                var guard = 0;
                while (records[resolvedIndex].IsLink)
                {
                    var target = records[resolvedIndex].LinkTarget;
                    if (target < 0 || target >= count || target == resolvedIndex || guard++ > count)
                    {
                        error = $"IMG v5 link frame {resolvedIndex} 指向非法 target={target}";
                        return false;
                    }
                    resolvedIndex = target;
                }

                var record = records[resolvedIndex];
                if (record.IsEmpty)
                {
                    frame = new DecodedFrame(
                        0, 0, 5, record.Type, record.Compression,
                        0, 0, 0, 0, resolvedIndex, Array.Empty<byte>());
                    return true;
                }
                if (record.IsSprite)
                {
                    if (record.SpriteIndex < 0 || record.SpriteIndex >= sprites.Length)
                    {
                        error = $"IMG v5 sprite index 越界: {record.SpriteIndex}/{sprites.Length}";
                        return false;
                    }

                    var sprite = sprites[record.SpriteIndex];
                    stream.Position = sprite.DataOffset;
                    var packed = ReadExact(stream, sprite.DataLength);
                    var raw = InflateExact(packed, sprite.RawLength);
                    var source = DecodeSpritePayload(raw, sprite.Format, sprite.Width, sprite.Height);

                    var left = record.CropLeft;
                    var top = record.CropTop;
                    var right = record.CropRight;
                    var bottom = record.CropBottom;
                    if (left < 0 || top < 0 || right <= left || bottom <= top ||
                        right > sprite.Width || bottom > sprite.Height)
                    {
                        error = $"IMG v5 sprite crop 非法: [{left},{top},{right},{bottom}] in {sprite.Width}x{sprite.Height}";
                        return false;
                    }

                    var cropped = CropRgba(
                        source,
                        sprite.Width,
                        sprite.Height,
                        left,
                        top,
                        right,
                        bottom,
                        out var outWidth,
                        out var outHeight);

                    if (record.Rotate == 1)
                        cropped = RotateRgba90CounterClockwise(cropped, outWidth, outHeight, out outWidth, out outHeight);
                    else if (record.Rotate != 0)
                    {
                        error = "暂不支持 IMG v5 sprite rotate=" + record.Rotate;
                        return false;
                    }

                    frame = new DecodedFrame(
                        outWidth,
                        outHeight,
                        5,
                        sprite.Format,
                        0x07,
                        record.X,
                        record.Y,
                        record.FrameWidth,
                        record.FrameHeight,
                        resolvedIndex,
                        cropped);
                    return true;
                }

                if (record.Type != 0x0e && record.Type != 0x0f && record.Type != 0x10)
                {
                    error = $"暂不支持 IMG v5 普通 frame color bits 0x{record.Type:x2}";
                    return false;
                }
                if (record.Compression != 0x05 && record.Compression != 0x06)
                {
                    error = $"暂不支持 IMG v5 普通 frame extra 0x{record.Compression:x2}";
                    return false;
                }

                stream.Position = record.DataOffset;
                var stored = ReadExact(stream, record.EffectiveLength);
                byte[] decoded;
                if (record.Type == 0x0e &&
                    record.Compression == 0x06 &&
                    palette != null &&
                    palette.Length > 0)
                {
                    decoded = InflateExact(stored, checked(record.Width * record.Height));
                    var rgba = new byte[checked(record.Width * record.Height * 4)];
                    for (var i = 0; i < decoded.Length; i++)
                    {
                        var color = palette[decoded[i] % palette.Length];
                        var at = i * 4;
                        rgba[at] = color.R;
                        rgba[at + 1] = color.G;
                        rgba[at + 2] = color.B;
                        rgba[at + 3] = color.A;
                    }
                    frame = new DecodedFrame(
                        record.Width,
                        record.Height,
                        5,
                        record.Type,
                        record.Compression,
                        record.X,
                        record.Y,
                        record.FrameWidth,
                        record.FrameHeight,
                        resolvedIndex,
                        rgba);
                    return true;
                }

                var rawLength = ExpectedRawBytes(record.Type, record.Width, record.Height);
                decoded = record.Compression == 0x06
                    ? InflateExact(stored, rawLength)
                    : stored;
                if (decoded.Length < rawLength)
                {
                    error = $"IMG v5 普通 frame 解码长度不足: got={decoded.Length}, want={rawLength}";
                    return false;
                }

                frame = new DecodedFrame(
                    record.Width,
                    record.Height,
                    5,
                    record.Type,
                    record.Compression,
                    record.X,
                    record.Y,
                    record.FrameWidth,
                    record.FrameHeight,
                    resolvedIndex,
                    DecodePixels(decoded, record.Type, record.Width, record.Height));
                return true;
            }
            catch (Exception ex)
            {
                error = "IMG v5 解码失败: " + ex.Message;
                return false;
            }
        }

        private static void ReadV5Index(
            Stream stream,
            NpkAlbum album,
            int count,
            out FrameRecord[] records,
            out SpriteRecord[] sprites,
            out RgbaColor[] palette)
        {
            var spriteCount = ReadInt32(stream);
            _ = ReadInt32(stream); // IMG v5 file size; directory length is already authoritative.
            if (spriteCount < 0 || spriteCount > 200000)
                throw new InvalidOperationException("IMG v5 sprite count 非法: " + spriteCount);

            palette = ReadPalette(stream);

            // IMG v5 layout is:
            // sprite_count/file_size -> palette -> sprite headers -> frame headers -> sprite data -> frame data.
            // The previous decoder read frame headers before sprite headers, which shifted the stream
            // and made some v5 layers decode as bogus dimensions.
            sprites = new SpriteRecord[spriteCount];
            for (var i = 0; i < spriteCount; i++)
            {
                _ = ReadInt32(stream); // keep
                var format = ReadInt32(stream);
                var index = ReadInt32(stream);
                var dataLength = ReadInt32(stream);
                var rawLength = ReadInt32(stream);
                var width = ReadInt32(stream);
                var height = ReadInt32(stream);

                if (dataLength < 0 || dataLength > MaxFrameBytes ||
                    rawLength < 0 || rawLength > MaxFrameBytes)
                    throw new InvalidOperationException($"IMG v5 sprite {i} 数据长度非法: {dataLength}/{rawLength}");
                if (width <= 0 || height <= 0 ||
                    width > MaxImageDimension || height > MaxImageDimension)
                    throw new InvalidOperationException($"IMG v5 sprite {i} 尺寸非法: {width}x{height}");

                sprites[i] = new SpriteRecord
                {
                    Format = format,
                    Index = index,
                    DataLength = dataLength,
                    RawLength = rawLength,
                    Width = width,
                    Height = height,
                };
            }

            records = new FrameRecord[count];

            for (var i = 0; i < count; i++)
            {
                var type = ReadInt32(stream);
                if (type == 0x11)
                {
                    records[i] = new FrameRecord
                    {
                        Type = type,
                        LinkTarget = ReadInt32(stream),
                        IsLink = true,
                    };
                    continue;
                }

                var extra = ReadInt32(stream);
                var width = ReadInt32(stream);
                var height = ReadInt32(stream);
                var storedLength = ReadInt32(stream);
                var x = ReadInt32(stream);
                var y = ReadInt32(stream);
                var frameWidth = ReadInt32(stream);
                var frameHeight = ReadInt32(stream);

                if (width < 0 || height < 0 ||
                    width > MaxImageDimension || height > MaxImageDimension)
                    throw new InvalidOperationException($"IMG v5 frame {i} 尺寸非法: {width}x{height}");

                var record = new FrameRecord
                {
                    Type = type,
                    Compression = extra,
                    Width = width,
                    Height = height,
                    StoredLength = storedLength,
                    X = x,
                    Y = y,
                    FrameWidth = frameWidth,
                    FrameHeight = frameHeight,
                };

                if (extra == 0x07)
                {
                    _ = ReadInt32(stream); // keep
                    record.IsSprite = true;
                    record.SpriteIndex = ReadInt32(stream);
                    record.CropLeft = ReadInt32(stream);
                    record.CropTop = ReadInt32(stream);
                    record.CropRight = ReadInt32(stream);
                    record.CropBottom = ReadInt32(stream);
                    record.Rotate = ReadInt32(stream);
                }
                else
                {
                    if (extra != 0x05 && extra != 0x06)
                        throw new InvalidOperationException($"IMG v5 frame {i} extra 0x{extra:x2} 暂不支持");
                    if (width == 0 && height == 0)
                    {
                        // 0x0 空帧不占像素数据。
                        record.IsEmpty = true;
                        record.EffectiveLength = storedLength;
                    }
                    else
                    {
                        var rawBytes = ExpectedRawBytes(type, width, height);
                        if (rawBytes <= 0)
                            throw new InvalidOperationException($"IMG v5 frame {i} color bits 0x{type:x2} 暂不支持");
                        record.EffectiveLength = extra == 0x05 ? rawBytes : storedLength;
                    }
                    if (record.EffectiveLength < 0 || record.EffectiveLength > MaxFrameBytes)
                        throw new InvalidOperationException($"IMG v5 frame {i} 数据长度非法: {record.EffectiveLength}");
                }

                records[i] = record;
            }

            var cursor = stream.Position;
            var albumEnd = Math.Min(stream.Length, album.Offset + (long)album.Length);
            for (var i = 0; i < sprites.Length; i++)
            {
                var sprite = sprites[i];
                sprite.DataOffset = cursor;
                cursor = checked(cursor + sprite.DataLength);
                if (cursor > albumEnd)
                    throw new InvalidOperationException($"IMG v5 sprite {i} 数据越界");
                sprites[i] = sprite;
            }

            for (var i = 0; i < records.Length; i++)
            {
                var record = records[i];
                if (record.IsLink || record.IsSprite || record.IsEmpty)
                    continue;
                record.DataOffset = cursor;
                cursor = checked(cursor + record.EffectiveLength);
                if (cursor > albumEnd)
                    throw new InvalidOperationException($"IMG v5 frame {i} 数据越界");
                records[i] = record;
            }
        }

        private static byte[] DecodeSpritePayload(byte[] payload, int format, int width, int height)
        {
            if (format == 0x0e || format == 0x0f || format == 0x10)
            {
                var need = ExpectedRawBytes(format, width, height);
                if (payload.Length < need)
                    throw new InvalidOperationException($"IMG v5 sprite RAW 长度不足: got={payload.Length}, want={need}");
                return DecodePixels(payload, format, width, height);
            }

            if (format != 0x12 && format != 0x13 && format != 0x14)
                throw new InvalidOperationException($"IMG v5 sprite format 0x{format:x2} 暂不支持");

            var offset = 0;
            if (payload.Length >= 128 &&
                payload[0] == (byte)'D' &&
                payload[1] == (byte)'D' &&
                payload[2] == (byte)'S' &&
                payload[3] == (byte)' ')
                offset = 128;

            return DecodeDxt(payload, offset, format, width, height);
        }

        private static byte[] DecodeDxt(byte[] data, int offset, int format, int width, int height)
        {
            var output = new byte[checked(width * height * 4)];
            var blockBytes = format == 0x12 ? 8 : 16;
            var blocksX = (width + 3) / 4;
            var blocksY = (height + 3) / 4;
            var need = checked(blocksX * blocksY * blockBytes);
            if (offset < 0 || offset + need > data.Length)
                throw new InvalidOperationException($"DDS/DXT 数据长度不足: got={data.Length - offset}, want={need}");

            Span<byte> alpha = stackalloc byte[16];
            Span<byte> alphaTable = stackalloc byte[8];
            Span<byte> colors = stackalloc byte[16];
            for (var by = 0; by < blocksY; by++)
            {
                for (var bx = 0; bx < blocksX; bx++)
                {
                    var at = offset + (by * blocksX + bx) * blockBytes;
                    alpha.Fill(255);
                    var colorOffset = at;

                    if (format == 0x13) // DXT3
                    {
                        var alphaBits = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(at, 8));
                        for (var p = 0; p < 16; p++)
                            alpha[p] = (byte)(((alphaBits >> (p * 4)) & 0x0f) * 17);
                        colorOffset += 8;
                    }
                    else if (format == 0x14) // DXT5
                    {
                        var a0 = data[at];
                        var a1 = data[at + 1];
                        alphaTable[0] = a0;
                        alphaTable[1] = a1;
                        if (a0 > a1)
                        {
                            for (var i = 1; i <= 6; i++)
                                alphaTable[i + 1] = (byte)(((7 - i) * a0 + i * a1) / 7);
                        }
                        else
                        {
                            for (var i = 1; i <= 4; i++)
                                alphaTable[i + 1] = (byte)(((5 - i) * a0 + i * a1) / 5);
                            alphaTable[6] = 0;
                            alphaTable[7] = 255;
                        }

                        ulong alphaBits = 0;
                        for (var i = 0; i < 6; i++)
                            alphaBits |= (ulong)data[at + 2 + i] << (8 * i);
                        for (var p = 0; p < 16; p++)
                            alpha[p] = alphaTable[(int)((alphaBits >> (p * 3)) & 0x07)];
                        colorOffset += 8;
                    }

                    var c0 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(colorOffset, 2));
                    var c1 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(colorOffset + 2, 2));
                    WriteRgb565(colors, 0, c0, 255);
                    WriteRgb565(colors, 4, c1, 255);

                    if (format == 0x12 && c0 <= c1)
                    {
                        for (var k = 0; k < 3; k++)
                        {
                            colors[8 + k] = (byte)((colors[k] + colors[4 + k]) / 2);
                            colors[12 + k] = 0;
                        }
                        colors[11] = 255;
                        colors[15] = 0;
                    }
                    else
                    {
                        for (var k = 0; k < 3; k++)
                        {
                            colors[8 + k] = (byte)((2 * colors[k] + colors[4 + k]) / 3);
                            colors[12 + k] = (byte)((colors[k] + 2 * colors[4 + k]) / 3);
                        }
                        colors[11] = 255;
                        colors[15] = 255;
                    }

                    var colorBits = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(colorOffset + 4, 4));
                    for (var py = 0; py < 4; py++)
                    {
                        for (var px = 0; px < 4; px++)
                        {
                            var x = bx * 4 + px;
                            var y = by * 4 + py;
                            if (x >= width || y >= height)
                                continue;
                            var p = py * 4 + px;
                            var ci = (int)((colorBits >> (p * 2)) & 0x03);
                            var dst = (y * width + x) * 4;
                            var src = ci * 4;
                            output[dst] = colors[src];
                            output[dst + 1] = colors[src + 1];
                            output[dst + 2] = colors[src + 2];
                            output[dst + 3] = format == 0x12 && ci == 3 && c0 <= c1
                                ? (byte)0
                                : alpha[p];
                        }
                    }
                }
            }

            return output;
        }

        private static void WriteRgb565(Span<byte> target, int offset, ushort value, byte alpha)
        {
            var r5 = (value >> 11) & 0x1f;
            var g6 = (value >> 5) & 0x3f;
            var b5 = value & 0x1f;
            target[offset] = (byte)((r5 << 3) | (r5 >> 2));
            target[offset + 1] = (byte)((g6 << 2) | (g6 >> 4));
            target[offset + 2] = (byte)((b5 << 3) | (b5 >> 2));
            target[offset + 3] = alpha;
        }

        private static byte[] CropRgba(
            byte[] source,
            int sourceWidth,
            int sourceHeight,
            int left,
            int top,
            int right,
            int bottom,
            out int width,
            out int height)
        {
            width = right - left;
            height = bottom - top;
            var result = new byte[checked(width * height * 4)];
            for (var y = 0; y < height; y++)
            {
                var src = ((top + y) * sourceWidth + left) * 4;
                var dst = y * width * 4;
                Buffer.BlockCopy(source, src, result, dst, width * 4);
            }
            return result;
        }

        private static byte[] RotateRgba90CounterClockwise(
            byte[] source,
            int width,
            int height,
            out int rotatedWidth,
            out int rotatedHeight)
        {
            rotatedWidth = height;
            rotatedHeight = width;
            var result = new byte[checked(rotatedWidth * rotatedHeight * 4)];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var dx = y;
                    var dy = width - 1 - x;
                    var src = (y * width + x) * 4;
                    var dst = (dy * rotatedWidth + dx) * 4;
                    result[dst] = source[src];
                    result[dst + 1] = source[src + 1];
                    result[dst + 2] = source[src + 2];
                    result[dst + 3] = source[src + 3];
                }
            }
            return result;
        }

        private static RgbaColor[] ReadPalette(Stream stream)
        {
            var count = ReadInt32(stream);
            if (count < 0 || count > 65536)
                throw new InvalidOperationException("IMG palette 数量非法: " + count);
            var table = new RgbaColor[count];
            for (var i = 0; i < count; i++)
            {
                var rgba = ReadExact(stream, 4);
                // IMG palettes store R,G,B,A.
                table[i] = new RgbaColor(rgba[0], rgba[1], rgba[2], rgba[3]);
            }
            return table;
        }
        private static bool TryDecodeIndexedFrames(
            Stream stream,
            NpkAlbum album,
            int version,
            int count,
            long indexLength,
            RgbaColor[] palette,
            int requestedIndex,
            out DecodedFrame frame,
            out string error)
        {
            frame = default;
            error = "";
            var indexStart = stream.Position;
            var dataStart = checked(indexStart + indexLength);
            if (dataStart < indexStart || dataStart > stream.Length)
            {
                error = "IMG data start 越界。";
                return false;
            }

            var records = new FrameRecord[count];
            long dataCursor = dataStart;
            for (var i = 0; i < count; i++)
            {
                if (stream.Position + 4 > dataStart)
                {
                    error = "IMG frame index table 提前结束。";
                    return false;
                }
                var type = ReadInt32(stream);
                if (type == 0x11)
                {
                    records[i] = new FrameRecord
                    {
                        Type = type,
                        LinkTarget = ReadInt32(stream),
                        IsLink = true,
                    };
                    continue;
                }

                var compression = ReadInt32(stream);
                var width = ReadInt32(stream);
                var height = ReadInt32(stream);
                var storedLength = ReadInt32(stream);
                var x = ReadInt32(stream);
                var y = ReadInt32(stream);
                var frameWidth = ReadInt32(stream);
                var frameHeight = ReadInt32(stream);

                // 0x0 空帧表示该帧不绘制，合成时按透明图层跳过。
                if (width == 0 && height == 0)
                {
                    if (storedLength < 0 || storedLength > MaxFrameBytes)
                    {
                        error = $"IMG frame {i} 空帧数据长度非法: {storedLength}";
                        return false;
                    }
                    records[i] = new FrameRecord
                    {
                        Type = type,
                        Compression = compression,
                        StoredLength = storedLength,
                        EffectiveLength = storedLength,
                        X = x,
                        Y = y,
                        FrameWidth = frameWidth,
                        FrameHeight = frameHeight,
                        DataOffset = dataCursor,
                        IsEmpty = true,
                    };
                    dataCursor = checked(dataCursor + storedLength);
                    if (dataCursor > album.Offset + (long)album.Length ||
                        dataCursor > stream.Length)
                    {
                        error = $"IMG frame {i} 数据越界。";
                        return false;
                    }
                    continue;
                }

                if (width < 0 || height < 0 ||
                    width > MaxImageDimension || height > MaxImageDimension)
                {
                    error = $"IMG frame {i} 尺寸非法: {width}x{height}";
                    return false;
                }

                var expectedRaw = ExpectedRawBytes(type, width, height);
                var effectiveLength = storedLength;
                if (compression == 0x05)
                    effectiveLength = expectedRaw;
                if (effectiveLength < 0 || effectiveLength > MaxFrameBytes)
                {
                    error = $"IMG frame {i} 数据长度非法: {effectiveLength}";
                    return false;
                }

                records[i] = new FrameRecord
                {
                    Type = type,
                    Compression = compression,
                    Width = width,
                    Height = height,
                    StoredLength = storedLength,
                    EffectiveLength = effectiveLength,
                    X = x,
                    Y = y,
                    FrameWidth = frameWidth,
                    FrameHeight = frameHeight,
                    DataOffset = dataCursor,
                };
                dataCursor = checked(dataCursor + effectiveLength);
                if (dataCursor > album.Offset + (long)album.Length ||
                    dataCursor > stream.Length)
                {
                    error = $"IMG frame {i} 数据越界。";
                    return false;
                }
            }

            var resolvedIndex = requestedIndex;
            var guard = 0;
            while (records[resolvedIndex].IsLink)
            {
                var target = records[resolvedIndex].LinkTarget;
                if (target < 0 || target >= count || target == resolvedIndex || guard++ > count)
                {
                    error = $"IMG link frame {resolvedIndex} 指向非法 target={target}";
                    return false;
                }
                resolvedIndex = target;
            }

            var record = records[resolvedIndex];
            if (record.IsEmpty)
            {
                frame = new DecodedFrame(
                    0, 0, version, record.Type, record.Compression,
                    0, 0, 0, 0, resolvedIndex, Array.Empty<byte>());
                return true;
            }
            if (record.Type != 0x0e && record.Type != 0x0f && record.Type != 0x10)
            {
                error = $"暂不支持 IMG color bits 0x{record.Type:x2}（frame={resolvedIndex}, version={version}）。";
                return false;
            }
            if (record.Compression != 0x05 && record.Compression != 0x06)
            {
                error = $"暂不支持 IMG compression 0x{record.Compression:x2}。";
                return false;
            }

            stream.Position = record.DataOffset;
            var stored = ReadExact(stream, record.EffectiveLength);
            byte[] decoded;

            // v4/v6 commonly stores palette indices when color bits says 1555.
            if ((version == 4 || version == 6) &&
                record.Type == 0x0e &&
                record.Compression == 0x06 &&
                palette != null &&
                palette.Length > 0)
            {
                decoded = InflateExact(stored, checked(record.Width * record.Height));
                var rgba = new byte[checked(record.Width * record.Height * 4)];
                for (var i = 0; i < decoded.Length; i++)
                {
                    var color = palette[decoded[i] % palette.Length];
                    var at = i * 4;
                    rgba[at] = color.R;
                    rgba[at + 1] = color.G;
                    rgba[at + 2] = color.B;
                    rgba[at + 3] = color.A;
                }
                frame = new DecodedFrame(
                    record.Width,
                    record.Height,
                    version,
                    record.Type,
                    record.Compression,
                    record.X,
                    record.Y,
                    record.FrameWidth,
                    record.FrameHeight,
                    resolvedIndex,
                    rgba);
                return true;
            }

            var rawLength = ExpectedRawBytes(record.Type, record.Width, record.Height);
            if (rawLength <= 0 || rawLength > MaxFrameBytes)
            {
                error = "IMG raw frame 长度非法。";
                return false;
            }
            decoded = record.Compression == 0x06
                ? InflateExact(stored, rawLength)
                : stored;

            if (decoded.Length < rawLength)
            {
                error = $"IMG 解码后长度不足: got={decoded.Length}, want={rawLength}";
                return false;
            }

            var output = DecodePixels(
                decoded,
                record.Type,
                record.Width,
                record.Height);
            frame = new DecodedFrame(
                record.Width,
                record.Height,
                version,
                record.Type,
                record.Compression,
                record.X,
                record.Y,
                record.FrameWidth,
                record.FrameHeight,
                resolvedIndex,
                output);
            return true;
        }

        private static int ExpectedRawBytes(int type, int width, int height)
        {
            var pixels = checked(width * height);
            return type == 0x10
                ? checked(pixels * 4)
                : type == 0x0e || type == 0x0f
                    ? checked(pixels * 2)
                    : -1;
        }

        private static byte[] DecodePixels(
            byte[] source,
            int type,
            int width,
            int height)
        {
            var pixels = checked(width * height);
            var rgba = new byte[checked(pixels * 4)];
            if (type == 0x10)
            {
                // IMG ARGB8888 bytes are BGRA in the classic DNF reader.
                for (var i = 0; i < pixels; i++)
                {
                    var s = i * 4;
                    var d = i * 4;
                    rgba[d] = source[s + 2];
                    rgba[d + 1] = source[s + 1];
                    rgba[d + 2] = source[s];
                    rgba[d + 3] = source[s + 3];
                }
                return rgba;
            }

            for (var i = 0; i < pixels; i++)
            {
                var lo = source[i * 2];
                var hi = source[i * 2 + 1];
                byte a;
                byte r;
                byte g;
                byte b;
                if (type == 0x0e)
                {
                    a = (byte)((hi >> 7) * 0xff);
                    var r5 = (byte)((hi >> 2) & 0x1f);
                    var g5 = (byte)((lo >> 5) | ((hi & 3) << 3));
                    var b5 = (byte)(lo & 0x1f);
                    r = (byte)((r5 << 3) | (r5 >> 2));
                    g = (byte)((g5 << 3) | (g5 >> 2));
                    b = (byte)((b5 << 3) | (b5 >> 2));
                }
                else
                {
                    a = (byte)(hi & 0xf0);
                    r = (byte)((hi & 0x0f) << 4);
                    g = (byte)(lo & 0xf0);
                    b = (byte)((lo & 0x0f) << 4);
                }
                var d = i * 4;
                rgba[d] = r;
                rgba[d + 1] = g;
                rgba[d + 2] = b;
                rgba[d + 3] = a;
            }
            return rgba;
        }

        private static byte[] InflateExact(byte[] compressed, int expectedLength)
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var z = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: false);
            var output = new byte[expectedLength];
            var total = 0;
            while (total < output.Length)
            {
                var read = z.Read(output, total, output.Length - total);
                if (read <= 0)
                    break;
                total += read;
            }
            if (total != expectedLength)
                throw new InvalidOperationException(
                    $"IMG zlib 解压长度不符: got={total}, want={expectedLength}");
            return output;
        }

        private static int ReadInt32(Stream stream)
        {
            Span<byte> bytes = stackalloc byte[4];
            ReadExact(stream, bytes);
            return BinaryPrimitives.ReadInt32LittleEndian(bytes);
        }

        private static long ReadInt64(Stream stream)
        {
            Span<byte> bytes = stackalloc byte[8];
            ReadExact(stream, bytes);
            return BinaryPrimitives.ReadInt64LittleEndian(bytes);
        }

        private static byte[] ReadExact(Stream stream, int length)
        {
            var bytes = new byte[length];
            ReadExact(stream, bytes.AsSpan());
            return bytes;
        }

        private static void ReadExact(Stream stream, Span<byte> buffer)
        {
            var total = 0;
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer[total..]);
                if (read <= 0)
                    throw new EndOfStreamException();
                total += read;
            }
        }

        private readonly record struct NpkFileStamp(
            string Path,
            long Length,
            long LastWriteTicks);

        private sealed class NpkDirectory
        {
            public NpkDirectory(
                long length,
                long lastWriteTicks,
                Dictionary<string, NpkAlbum> byPath)
            {
                Length = length;
                LastWriteTicks = lastWriteTicks;
                ByPath = byPath;
            }

            public long Length { get; }
            public long LastWriteTicks { get; }
            public Dictionary<string, NpkAlbum> ByPath { get; }
        }

        private readonly record struct NpkAlbum(int Offset, int Length);

        private struct FrameRecord
        {
            public int Type;
            public int Compression;
            public int Width;
            public int Height;
            public int StoredLength;
            public int EffectiveLength;
            public int X;
            public int Y;
            public int FrameWidth;
            public int FrameHeight;
            public long DataOffset;
            public bool IsEmpty;
            public bool IsLink;
            public int LinkTarget;
            public bool IsSprite;
            public int SpriteIndex;
            public int CropLeft;
            public int CropTop;
            public int CropRight;
            public int CropBottom;
            public int Rotate;
        }

        private struct SpriteRecord
        {
            public int Format;
            public int Index;
            public int DataLength;
            public int RawLength;
            public int Width;
            public int Height;
            public long DataOffset;
        }

        private readonly record struct RgbaColor(byte R, byte G, byte B, byte A);

        private readonly record struct ImgInspection(int Version, FrameRecord[] Records);

        private readonly record struct DecodedFrame(
            int Width,
            int Height,
            int Version,
            int ColorBits,
            int Compression,
            int X,
            int Y,
            int FrameWidth,
            int FrameHeight,
            int ResolvedFrameIndex,
            byte[] Rgba);
    }

    public sealed class NpkCompositeLayer
    {
        public string NpkName { get; set; } = "";
        public string ImgPath { get; set; } = "";
        public int? FrameIndex { get; set; }
        public int? PaletteIndex { get; set; }
    }

    public sealed class NpkCompositeResult
    {
        public bool Success { get; set; }
        public string PngPath { get; set; } = "";
        public int FrameIndex { get; set; }
        public int CanvasWidth { get; set; }
        public int CanvasHeight { get; set; }
        public int CropX { get; set; }
        public int CropY { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int LayerCount { get; set; }
        public string Error { get; set; } = "";
    }

    public sealed class NpkFrameResult
    {
        public bool Success { get; set; }
        public string PngPath { get; set; } = "";
        public string NpkName { get; set; } = "";
        public string ImgPath { get; set; } = "";
        public int FrameIndex { get; set; }
        public int ResolvedFrameIndex { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int FrameWidth { get; set; }
        public int FrameHeight { get; set; }
        public int Version { get; set; }
        public string Error { get; set; } = "";
    }

    public sealed class NpkIconResult
    {
        public bool Success { get; set; }
        public string PngPath { get; set; } = "";
        public string NpkPath { get; set; } = "";
        public string ImgPath { get; set; } = "";
        public int FrameIndex { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int ImgVersion { get; set; }
        public int ColorBits { get; set; }
        public int Compression { get; set; }
        public bool CacheHit { get; set; }
        public string Error { get; set; } = "";
    }

    internal static class PngEncoder
    {
        private static readonly byte[] Signature =
        {
            137, 80, 78, 71, 13, 10, 26, 10,
        };

        public static byte[] EncodeRgba(
            int width,
            int height,
            byte[] rgba)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width));
            var expected = checked(width * height * 4);
            if (rgba == null || rgba.Length != expected)
                throw new InvalidOperationException(
                    $"RGBA 长度不匹配: got={rgba?.Length ?? 0}, want={expected}");

            using var output = new MemoryStream();
            output.Write(Signature);

            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
            BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
            ihdr[8] = 8;  // bit depth
            ihdr[9] = 6;  // RGBA
            ihdr[10] = 0; // compression
            ihdr[11] = 0; // filter
            ihdr[12] = 0; // interlace
            WriteChunk(output, "IHDR", ihdr);

            var scanlineLength = checked(width * 4 + 1);
            var raw = new byte[checked(scanlineLength * height)];
            for (var y = 0; y < height; y++)
            {
                var dst = y * scanlineLength;
                raw[dst] = 0; // PNG filter: None
                Buffer.BlockCopy(
                    rgba,
                    y * width * 4,
                    raw,
                    dst + 1,
                    width * 4);
            }

            using var compressed = new MemoryStream();
            using (var z = new ZLibStream(
                       compressed,
                       CompressionLevel.SmallestSize,
                       leaveOpen: true))
            {
                z.Write(raw, 0, raw.Length);
            }
            WriteChunk(output, "IDAT", compressed.ToArray());
            WriteChunk(output, "IEND", ReadOnlySpan<byte>.Empty);
            return output.ToArray();
        }

        private static void WriteChunk(
            Stream output,
            string type,
            ReadOnlySpan<byte> data)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            output.Write(length);

            Span<byte> typeBytes = stackalloc byte[4];
            Encoding.ASCII.GetBytes(type.AsSpan(), typeBytes);
            output.Write(typeBytes);
            if (!data.IsEmpty)
                output.Write(data);

            var crc = Crc32(typeBytes, data);
            Span<byte> crcBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
            output.Write(crcBytes);
        }

        private static uint Crc32(
            ReadOnlySpan<byte> type,
            ReadOnlySpan<byte> data)
        {
            var crc = 0xffffffffu;
            for (var i = 0; i < type.Length; i++)
                crc = UpdateCrc(crc, type[i]);
            for (var i = 0; i < data.Length; i++)
                crc = UpdateCrc(crc, data[i]);
            return crc ^ 0xffffffffu;
        }

        private static uint UpdateCrc(uint crc, byte value)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0
                    ? 0xedb88320u ^ (crc >> 1)
                    : crc >> 1;
            return crc;
        }
    }
}
