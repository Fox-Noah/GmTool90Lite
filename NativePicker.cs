using System;
using System.IO;
using System.Windows.Forms;

namespace GmTool90CN
{
    /// <summary>
    /// 让网页里的「浏览…」按钮弹出系统文件对话框。
    ///
    /// 页面跑在内嵌 WebView2 里，&lt;input type=file&gt; 只给得到浏览器沙箱里的假路径，
    /// 后端拿不到真实文件；所以改由页面调 /api/v3/settings/pick，
    /// 后端回到 WinForms UI 线程开原生对话框，把选中的真实路径回给页面。
    /// </summary>
    internal static class NativePicker
    {
        private static Control _owner;

        public static void Attach(Control owner) => _owner = owner;

        /// <summary>没挂窗口（理论上不会）时前端会退回「手填路径」。</summary>
        public static bool Available => _owner != null;

        public static string PickFile(string title, string filter, string hintPath)
        {
            return Invoke(() =>
            {
                using var dialog = new OpenFileDialog
                {
                    Title = string.IsNullOrWhiteSpace(title) ? "选择文件" : title,
                    Filter = string.IsNullOrWhiteSpace(filter) ? "所有文件 (*.*)|*.*" : filter,
                    CheckFileExists = true,
                    Multiselect = false,
                    RestoreDirectory = true,
                };

                if (!string.IsNullOrWhiteSpace(hintPath))
                {
                    try
                    {
                        if (File.Exists(hintPath))
                        {
                            dialog.InitialDirectory = Path.GetDirectoryName(hintPath) ?? "";
                            dialog.FileName = Path.GetFileName(hintPath);
                        }
                        else if (Directory.Exists(hintPath))
                        {
                            dialog.InitialDirectory = hintPath;
                        }
                        else
                        {
                            var dir = Path.GetDirectoryName(hintPath);
                            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                                dialog.InitialDirectory = dir;
                        }
                    }
                    catch
                    {
                        // 提示路径有问题就不预填，不挡着用户选
                    }
                }

                return dialog.ShowDialog(_owner) == DialogResult.OK ? dialog.FileName : "";
            });
        }

        public static string PickFolder(string title, string hintPath)
        {
            return Invoke(() =>
            {
                using var dialog = new FolderBrowserDialog
                {
                    Description = string.IsNullOrWhiteSpace(title) ? "选择文件夹" : title,
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = false,
                };

                try
                {
                    if (!string.IsNullOrWhiteSpace(hintPath) && Directory.Exists(hintPath))
                        dialog.SelectedPath = hintPath;
                }
                catch
                {
                }

                return dialog.ShowDialog(_owner) == DialogResult.OK ? dialog.SelectedPath : "";
            });
        }

        private static string Invoke(Func<string> func)
        {
            try
            {
                var owner = _owner;
                if (owner == null || !owner.IsHandleCreated)
                    return "";
                return owner.InvokeRequired
                    ? (string)owner.Invoke(func)
                    : func();
            }
            catch
            {
                return "";
            }
        }
    }
}
