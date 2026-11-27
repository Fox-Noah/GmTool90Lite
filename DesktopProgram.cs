using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GmTool90CN
{
    /// <summary>
    /// 90轻装GM工具（桌面版）入口。
    ///
    /// 结构：
    ///   1. 进程内起一个 Kestrel（只绑 127.0.0.1 + 随机空闲端口），复用已验证的
    ///      GmService90 / ItemCatalog 读写路径；
    ///   2. 同一个进程里开一个 WinForms 窗口，用 WebView2 加载 http://127.0.0.1:port/，
    ///      于是页面是"应用窗口"而不是浏览器标签页（无地址栏、无书签、无标签）。
    ///
    /// 为什么要内嵌一个本地 HTTP 服务：前端是普通 fetch 调用 /api/v3/*，
    /// 直接用它既不用重写 550 行 JS，也不会出现 file:// 下的跨域问题。
    /// 端口随机且只绑环回，进程退出即停止，不留常驻端口。
    /// </summary>
    internal static class DesktopProgram
    {
        private const string MutexName = "90LightGmTool.SingleInstance.7A2C";
        private static readonly StringBuilder StartupLog = new();

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); } catch { }

            using var mutex = new Mutex(true, MutexName, out var isFirst);
            if (!isFirst)
            {
                MessageBox.Show("90轻装GM工具已经在运行了。\r\n请在任务栏找到它的窗口。",
                    "90轻装GM工具", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                Run(args);
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动失败：\r\n" + ex.GetBaseException().Message,
                    "90轻装GM工具", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }

        private static void Run(string[] args)
        {
            var config = GmConfig90.LoadOrCreate(args);
            config.SyncRunningServerDatabase();

            var catalog = new ItemCatalog();
            var expTable = new ExpTableProvider();
            var service = new GmService90(config, catalog, expTable);
            // NPK 图标 / 角色纸娃娃渲染（与主工具 GmTool90CN 同一份实现）。
            var iconService = new NpkIconService();
            iconService.Configure(config.NpkPath);
            var portraitService = new CharacterPortraitService(config, catalog, iconService);

            catalog.EnsureLoaded(config.PvfPath);
            if (catalog.Ready)
                expTable.EnsureLoaded(catalog.Archive, out _);
            // 名称索引缓存命中的话可以秒开搜索；没有缓存也不在启动阶段扫全量 PVF。
            if (catalog.Ready && !catalog.NameIndexReady)
            {
                try { catalog.ReloadNameIndexCache(); } catch { }
            }

            // 首选端口来自 config.ini 的 listen_port（默认 5090），被占用则自动顺延。
            var port = PickPort(Math.Clamp(config.ListenPort, 1, 65535));
            var devWebRoot = ResolveDevWebRoot();
            var app = BuildServer(port, config, catalog, expTable, service, iconService, portraitService, devWebRoot);
            app.Start();

            Log("监听 : http://127.0.0.1:" + port + "/");
            Log("界面 : " + (devWebRoot != null
                ? "热更新已开启（源码 wwwroot: " + devWebRoot + "）"
                : "内嵌资源 / 本地 wwwroot"));
            Log("数据库: " + config.DatabasePath);
            Log("PVF  : " + config.PvfPath);
            Log("PVF目录: " + (catalog.Ready ? "装备 " + catalog.EquipmentCount + " / 堆叠 " + catalog.StackableCount
                : "未加载 - " + catalog.LoadError));
            Log("NPK   : " + (iconService.Ready ? "已加载（按需解码图标/外观）" : "未加载 - " + iconService.Error));
            WriteLogFile();

            try
            {
                var form = new MainForm("http://127.0.0.1:" + port + "/", port);
                // 设置页的「浏览…」要把系统文件对话框弹到这个窗口上。
                NativePicker.Attach(form);
                Application.Run(form);
            }
            finally
            {
                try { app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); } catch { }
            }
        }

        // ---------------------------------------------------------------- 服务端

        private static WebApplication BuildServer(int port, GmConfig90 config, ItemCatalog catalog,
            ExpTableProvider expTable, GmService90 service, NpkIconService iconService,
            CharacterPortraitService portraitService, string devWebRoot)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = Array.Empty<string>(),
                ContentRootPath = AppContext.BaseDirectory,
                ApplicationName = "GmTool90Lite",
                // 开发期直接托管源码 wwwroot，保存 CSS/JS 后页面立刻能拿到新文件。
                WebRootPath = devWebRoot ?? "wwwroot",
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:" + port);

            var app = builder.Build();

            // 任何未捕获异常都折成 JSON，前端统一按 payload.error 展示，不白屏。
            app.Use(async (context, next) =>
            {
                try
                {
                    await next(context);
                }
                catch (Exception ex)
                {
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "application/json; charset=utf-8";
                    await context.Response.WriteAsJsonAsync(new
                    {
                        success = false,
                        error = ex.GetBaseException().Message,
                    });
                }
            });

            // Script.pvf 可能在工具运行期间被换掉：每次 API 请求重新探一次来源身份。
            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    catalog.EnsureLoaded(config.PvfPath);
                    if (catalog.Ready)
                        expTable.EnsureLoaded(catalog.Archive, out _);
                }
                await next(context);
            });

            // 成品模式优先取 exe 内嵌资源（成品目录可以不带 wwwroot）。
            // 开发模式改为直接读源码 wwwroot，保证保存文件后立即生效。
            if (devWebRoot == null)
            {
                app.Use(async (context, next) =>
                {
                    var path = context.Request.Path.Value ?? "/";
                    if (path.Length <= 1)
                        path = "/index.html";
                    var key = "web" + path.Replace('/', '.');
                    var stream = typeof(DesktopProgram).Assembly.GetManifestResourceStream(key);
                    if (stream == null)
                    {
                        await next(context);
                        return;
                    }

                    context.Response.ContentType = path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                        ? "application/javascript; charset=utf-8"
                        : path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
                            ? "text/css; charset=utf-8"
                            : "text/html; charset=utf-8";
                    context.Response.Headers["Cache-Control"] = "no-store";
                    await using (stream)
                    {
                        await stream.CopyToAsync(context.Response.Body);
                    }
                });
            }

            app.UseDefaultFiles();
            // 前端三件套以嵌入资源随 exe 发布，若让 WebView2 缓存住旧的 app.js/style.css，
            // 换新版 exe 后界面会“看起来没更新” —— 统一禁用缓存。
            app.UseStaticFiles(new StaticFileOptions
            {
                OnPrepareResponse = staticCtx =>
                {
                    staticCtx.Context.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                    staticCtx.Context.Response.Headers["Pragma"] = "no-cache";
                    staticCtx.Context.Response.Headers["Expires"] = "0";
                }
            });

            // ---- 页面需要的少量基础接口 ----

            app.MapGet("/api/status", () => Results.Json(new
            {
                success = true,
                engine = "MySQL " + MySqlCompat.MySqlTarget.Current.Database,
                database = MySqlCompat.MySqlTarget.Current.Endpoint,
                pvf = config.PvfPath,
                catalog = catalog.Status(),
                expTable = expTable.Status(),
            }));

            app.MapGet("/api/pvf/status", () => Results.Json(new
            {
                success = true,
                catalog = catalog.Status(),
                expTable = expTable.Status(),
            }));

            app.MapPost("/api/pvf/build-name-index", () =>
            {
                catalog.EnsureLoaded(config.PvfPath);
                if (!catalog.Ready)
                    throw new InvalidOperationException("PVF 未加载: " + (catalog.LoadError ?? "未设置路径"));

                var loadedFromCache = catalog.ReloadNameIndexCache();
                if (!catalog.NameIndexReady && !catalog.NameIndexBuilding)
                    catalog.StartBuildNameIndex();

                return Results.Json(new
                {
                    success = true,
                    loadedFromCache,
                    started = !loadedFromCache && catalog.NameIndexBuilding,
                    status = catalog.Status(),
                    note = loadedFromCache
                        ? "名称索引已从本地缓存加载。"
                        : catalog.NameIndexReady
                            ? "名称索引已就绪。"
                            : "未找到匹配当前 PVF 的缓存，名称索引正在后台构建。",
                });
            });

            // 开发期界面热更新：监听源码 wwwroot，页面通过 SSE 自动刷新。
            if (devWebRoot != null)
            {
                var hotReload = new DevHotReload(devWebRoot);
                hotReload.Map(app);
                app.Lifetime.ApplicationStopping.Register(hotReload.Dispose);
            }

            // 115 界面（/api/v3/*），写入走 GmService90 这一条已验证路径。
            V3Endpoints.Map(app, config, catalog, expTable, service, iconService, portraitService);

            return app;
        }

        // ---------------------------------------------------------------- 开发模式

        /// <summary>
        /// 从 exe 所在目录向上找项目文件；只有源码树里才返回 wwwroot。
        /// 成品目录没有 .csproj，因此不会误开热更新。
        /// </summary>
        private static string ResolveDevWebRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 6 && dir != null; depth++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "GmTool90Lite.csproj")) &&
                    File.Exists(Path.Combine(dir.FullName, "wwwroot", "index.html")))
                {
                    return Path.Combine(dir.FullName, "wwwroot");
                }
            }
            return null;
        }

        // ---------------------------------------------------------------- 端口

        private static int PickPort(int preferred)
        {
            for (var port = preferred; port < preferred + 20; port++)
            {
                if (IsFree(port))
                    return port;
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var ephemeral = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return ephemeral;
        }

        private static bool IsFree(int port)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ---------------------------------------------------------------- 日志

        private static void Log(string line) => StartupLog.AppendLine(line);

        private static void WriteLogFile()
        {
            try
            {
                var directory = Path.Combine(AppContext.BaseDirectory, "logs");
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "desktop-start.log");
                File.AppendAllText(path,
                    "==== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ====" + Environment.NewLine +
                    StartupLog + Environment.NewLine, new UTF8Encoding(false));
            }
            catch
            {
                // 日志失败不影响启动。
            }
        }
    }
}
