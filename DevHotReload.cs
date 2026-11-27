using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace GmTool90CN
{
    /// <summary>
    /// 开发期界面热更新：
    ///   - 监听源码 wwwroot 下的 html/css/js；
    ///   - 通过 SSE（/api/dev/reload）通知 WebView2 里的页面；
    ///   - CSS 直接换 link 的 href（保留当前页签与滚动位置），
    ///     JS / HTML 变更则整页重载。
    ///
    /// 只有从源码目录启动（能找到 GmTool90Lite.csproj）时才启用，
    /// 发布到成品目录后不会暴露 /api/dev/*。
    /// </summary>
    internal sealed class DevHotReload : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private readonly string _root;
        private readonly FileSystemWatcher _watcher;
        private readonly Timer _debounce;
        private readonly object _sync = new();
        private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Channel<string>> _clients = new();
        private bool _disposed;

        public DevHotReload(string webRoot)
        {
            _root = webRoot;
            _debounce = new Timer(Flush, null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(webRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName |
                               NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite |
                               NotifyFilters.Size,
                Filter = "*.*",
                EnableRaisingEvents = true,
            };
            _watcher.Changed += OnFileChanged;
            _watcher.Created += OnFileChanged;
            _watcher.Deleted += OnFileChanged;
            _watcher.Renamed += OnFileRenamed;
            // 编辑器写文件时偶尔会触发监听错误，重新挂上即可。
            _watcher.Error += (sender, args) =>
            {
                try { _watcher.EnableRaisingEvents = true; } catch { }
            };
        }

        public void Map(WebApplication app)
        {
            app.MapGet("/api/dev/status", () => Results.Json(new
            {
                enabled = true,
                root = _root,
            }));
            app.MapGet("/api/dev/reload", StreamAsync);
        }

        private async Task StreamAsync(HttpContext context)
        {
            var response = context.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "text/event-stream; charset=utf-8";
            response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            response.Headers["X-Accel-Buffering"] = "no";

            var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
            lock (_sync)
                _clients.Add(channel);

            try
            {
                await response.WriteAsync("retry: 1000\n\n", context.RequestAborted);
                await response.Body.FlushAsync(context.RequestAborted);
                await foreach (var payload in channel.Reader.ReadAllAsync(context.RequestAborted))
                {
                    await response.WriteAsync("data: " + payload + "\n\n", context.RequestAborted);
                    await response.Body.FlushAsync(context.RequestAborted);
                }
            }
            catch (OperationCanceledException)
            {
                // 页面关闭或刷新，正常断开。
            }
            catch (IOException)
            {
                // WebView2 刷新时连接会被直接掐断。
            }
            finally
            {
                lock (_sync)
                    _clients.Remove(channel);
                channel.Writer.TryComplete();
            }
        }

        private void OnFileChanged(object sender, FileSystemEventArgs e)
        {
            if (!IsTracked(e.FullPath))
                return;
            Queue(e.FullPath);
        }

        private void OnFileRenamed(object sender, RenamedEventArgs e)
        {
            if (IsTracked(e.FullPath) || IsTracked(e.OldFullPath))
                Queue(e.FullPath);
        }

        private void Queue(string fullPath)
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _pending.Add(Path.GetFileName(fullPath));
                try { _debounce.Change(180, Timeout.Infinite); }
                catch (ObjectDisposedException) { }
            }
        }

        private void Flush(object state)
        {
            string[] files;
            lock (_sync)
            {
                if (_disposed || _pending.Count == 0)
                    return;
                files = _pending.ToArray();
                _pending.Clear();
            }

            var cssOnly = files.All(x => x.EndsWith(".css", StringComparison.OrdinalIgnoreCase));
            var payload = JsonSerializer.Serialize(new
            {
                kind = cssOnly ? "css" : "reload",
                files,
                at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }, JsonOptions);

            Channel<string>[] clients;
            lock (_sync)
                clients = _clients.ToArray();
            foreach (var client in clients)
                client.Writer.TryWrite(payload);
        }

        private static bool IsTracked(string path)
        {
            var extension = Path.GetExtension(path);
            return extension.Equals(".css", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".js", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".htm", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".svg", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".woff", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".woff2", StringComparison.OrdinalIgnoreCase);
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
            }

            try { _watcher.EnableRaisingEvents = false; } catch { }
            _watcher.Dispose();
            _debounce.Dispose();

            Channel<string>[] clients;
            lock (_sync)
            {
                clients = _clients.ToArray();
                _clients.Clear();
            }
            foreach (var client in clients)
                client.Writer.TryComplete();
        }
    }
}
