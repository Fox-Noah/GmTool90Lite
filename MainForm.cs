using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GmTool90CN
{
    /// <summary>
    /// 主窗口：无边框（FormBorderStyle.None）+ 内嵌 Chromium 视图（WebView2），
    /// 加载进程内 Kestrel 提供的同一套 115 界面。
    ///
    /// 无边框后，系统的标题栏按钮和拖拽都没了，改为由页面顶栏接管：
    ///   页面顶部条（品牌区等非交互区域）按住拖动 → 窗口移动（走系统 WM_NCLBUTTONDOWN，带贴边吸附）；
    ///   顶栏右侧的小按钮 → 最小化 / 最大化·还原 / 关闭；
    ///   页面四边与四角 5px 隐形条 → 拉伸改变窗口大小（因为 WebView2 铺满客户区，
    ///   系统收不到边框的 WM_NCHITTEST，这里用鼠标轮询的方式自己拉伸）。
    /// 通信方式：JS 里 window.chrome.webview.postMessage('drag' / 'min' / 'max' / 'close' / 'resize:se')。
    /// </summary>
    internal sealed class MainForm : Form
    {
        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 0x0002;

        // Win11 圆角（Win10 上调用会直接失败，忽略即可）
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;
        private const int DWMWCP_DONOTROUND = 1;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref int value, int size);

        private readonly string _url;
        private readonly WebView2 _web = new();
        private readonly Label _splash = new();

        // 拉伸：JS 按下边缘 → 起定时器跟鼠标，松开即停。
        private readonly Timer _resizeTimer = new() { Interval = 15 };
        private string _resizeEdge = "";
        private Point _resizeStartCursor;
        private Rectangle _resizeStartBounds;

        private bool _maximized;
        private FormWindowState _chromeState = (FormWindowState)(-1);

        private const int CS_DROPSHADOW = 0x00020000;

        /// <summary>
        /// 无边框窗口的阴影用 CS_DROPSHADOW。
        /// 不要用 DwmExtendFrameIntoClientArea(1px) 那套：Win10 会顺手画出系统默认的
        /// 亮色 1px 描边（右侧一条白线特别扎眼），且 DWMWA_BORDER_COLOR 在 Win10 上不生效。
        /// </summary>
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ClassStyle |= CS_DROPSHADOW;
                // 无边框窗口默认没有最小化能力样式，任务栏点击不会最小化/恢复。
                // WS_SYSMENU(0x80000) + WS_MINIMIZEBOX(0x20000) 让系统把它当"可最小化窗口"处理。
                cp.Style |= 0x00080000 | 0x00020000;
                return cp;
            }
        }

        public MainForm(string url, int port)
        {
            _url = url;

            Text = "90轻装GM工具";
            Name = "90轻装GM工具";
            FormBorderStyle = FormBorderStyle.None;   // 无系统外框
            // 默认窗口固定 2K（2560x1440）；最小尺寸保留 900x600，前端在 1320 / 900 / 640 CSS 像素处切换布局。
            // 屏幕小于 2560x1440 时窗口会超出可视区，可手动拉伸或点右上角最大化。
            var workArea = Screen.PrimaryScreen != null
                ? Screen.PrimaryScreen.WorkingArea
                : new Rectangle(0, 0, 2560, 1440);
            var maxWidth = Math.Max(640, workArea.Width - 48);
            var maxHeight = Math.Max(480, workArea.Height - 48);
            MinimumSize = new Size(Math.Min(900, maxWidth), Math.Min(600, maxHeight));
            Width = 2560;
            Height = 1440;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(20, 22, 26);
            Font = new Font("Microsoft YaHei UI", 9F);
            KeyPreview = true;
            DoubleBuffered = true;

            // 窗口/任务栏图标：取 exe 内嵌的 app.ico（csproj ApplicationIcon）。
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { /* 取不到就用默认 */ }

            _splash.Dock = DockStyle.Fill;
            _splash.TextAlign = ContentAlignment.MiddleCenter;
            _splash.ForeColor = Color.FromArgb(200, 208, 220);
            _splash.Font = new Font("Microsoft YaHei UI", 11F);
            _splash.Text = "正在启动 90轻装GM工具（本地端口 " + port + "）…";

            _web.Dock = DockStyle.Fill;
            _web.Visible = false;
            _web.DefaultBackgroundColor = Color.FromArgb(20, 22, 26);

            Controls.Add(_web);
            Controls.Add(_splash);

            _resizeTimer.Tick += OnResizeTick;
            Load += OnLoadAsync;
            Shown += (_, _) => ApplyWindowChrome();
            Resize += (_, _) => ApplyWindowChrome();
        }

        // ---------- 无边框外观 ----------

        /// <summary>给无边框窗口补 Win11 圆角（Win10 无此特性，调用失败就忽略，不影响别的）。</summary>
        private void ApplyWindowChrome()
        {
            if (!IsHandleCreated) return;

            // 只在最大化/还原切换时重设
            if (_chromeState == WindowState) return;
            _chromeState = WindowState;

            try
            {
                var round = WindowState == FormWindowState.Maximized ? DWMWCP_DONOTROUND : DWMWCP_ROUND;
                DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            }
            catch
            {
                // Win10 或禁用了 DWM 时没有圆角，不影响使用。
            }
        }

        // ---------- 页面消息：拖动 / 窗口按钮 / 拉伸 ----------

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string msg;
            try
            {
                msg = e.TryGetWebMessageAsString();
            }
            catch
            {
                return;
            }

            if (string.IsNullOrEmpty(msg)) return;

            switch (msg)
            {
                case "drag":
                    BeginDragMove();
                    break;
                case "min":
                    WindowState = FormWindowState.Minimized;
                    break;
                case "max":
                    ToggleMaximize();
                    break;
                case "close":
                    Close();
                    break;
                default:
                    if (msg.StartsWith("resize:", StringComparison.Ordinal))
                    {
                        BeginResize(msg.Substring("resize:".Length));
                    }
                    break;
            }
        }

        /// <summary>交给系统做拖动：带屏幕边缘吸附、多显示器正确。</summary>
        private void BeginDragMove()
        {
            if (WindowState == FormWindowState.Maximized) return;   // 最大化时先点「还原」
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }

        private void ToggleMaximize()
        {
            _maximized = !_maximized;

            if (_maximized)
            {
                // 无边框窗口默认会盖住任务栏，必须给出最大化边界。
                MaximizedBounds = Screen.FromControl(this).WorkingArea;
                WindowState = FormWindowState.Maximized;
            }
            else
            {
                WindowState = FormWindowState.Normal;
            }
        }

        private void BeginResize(string edge)
        {
            if (string.IsNullOrEmpty(edge)) return;
            if (_maximized || WindowState == FormWindowState.Maximized) return;

            _resizeEdge = edge;
            _resizeStartCursor = Cursor.Position;
            _resizeStartBounds = Bounds;
            _resizeTimer.Start();
        }

        private void OnResizeTick(object sender, EventArgs e)
        {
            if ((Control.MouseButtons & MouseButtons.Left) == 0)
            {
                _resizeTimer.Stop();
                _resizeEdge = "";
                return;
            }

            var cursor = Cursor.Position;
            var dx = cursor.X - _resizeStartCursor.X;
            var dy = cursor.Y - _resizeStartCursor.Y;
            var b = _resizeStartBounds;

            var left = b.Left;
            var top = b.Top;
            var width = b.Width;
            var height = b.Height;

            if (_resizeEdge.IndexOf('w') >= 0) { left = b.Left + dx; width = b.Width - dx; }
            if (_resizeEdge.IndexOf('e') >= 0) { width = b.Width + dx; }
            if (_resizeEdge.IndexOf('n') >= 0) { top = b.Top + dy; height = b.Height - dy; }
            if (_resizeEdge.IndexOf('s') >= 0) { height = b.Height + dy; }

            if (width < MinimumSize.Width)
            {
                if (_resizeEdge.IndexOf('w') >= 0) left = b.Right - MinimumSize.Width;
                width = MinimumSize.Width;
            }

            if (height < MinimumSize.Height)
            {
                if (_resizeEdge.IndexOf('n') >= 0) top = b.Bottom - MinimumSize.Height;
                height = MinimumSize.Height;
            }

            Bounds = new Rectangle(left, top, width, height);
        }

        // ---------- 启动 ----------

        private async void OnLoadAsync(object sender, EventArgs e)
        {
            try
            {
                // 用户数据（缓存/IndexedDB）放到 LocalAppData，程序目录保持干净、可直接拷走。
                var dataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "90轻装GM工具", "WebView2");
                Directory.CreateDirectory(dataFolder);

                var environment = await CoreWebView2Environment.CreateAsync(null, dataFolder);
                await _web.EnsureCoreWebView2Async(environment);

                var settings = _web.CoreWebView2.Settings;
                settings.AreDefaultContextMenusEnabled = false;
                settings.IsStatusBarEnabled = false;
                settings.AreDevToolsEnabled = false;
                settings.IsZoomControlEnabled = false;
                settings.IsSwipeNavigationEnabled = false;
                settings.AreBrowserAcceleratorKeysEnabled = false;   // 干掉 Ctrl+P/F5 之类"浏览器味"快捷键

                // 页面顶栏的拖动 / 窗口按钮 / 边缘拉伸
                _web.CoreWebView2.WebMessageReceived += OnWebMessage;

                // 页面里若有 target=_blank，仍在同一窗口打开，不弹第二个窗。
                _web.CoreWebView2.NewWindowRequested += (_, args) =>
                {
                    args.Handled = true;
                    _web.CoreWebView2.Navigate(args.Uri);
                };

                _web.CoreWebView2.NavigationCompleted += (_, args) =>
                {
                    if (args.IsSuccess)
                    {
                        _web.Visible = true;
                        _splash.Visible = false;
                        return;
                    }

                    _splash.Text = "页面加载失败：" + args.WebErrorStatus +
                                   "\r\n请确认本地服务是否被杀毒软件拦截，然后重开本工具。";
                };

                _web.CoreWebView2.Navigate(_url);
            }
            catch (Exception ex)
            {
                _splash.Text = "无法初始化内嵌浏览器内核：\r\n" + ex.GetBaseException().Message +
                               "\r\n\r\n请安装 Microsoft Edge WebView2 Runtime 后重开本工具。";
            }
        }
    }
}
