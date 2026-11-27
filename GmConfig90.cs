using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace GmTool90CN
{
    /// <summary>
    /// config.ini 加载 / 保存，以及运行时可切换的数据库与 PVF 路径。
    /// 参考 S4A21GmTool 的 GmConfig：路径可被前端改写并落盘。
    /// </summary>
    public sealed class GmConfig90
    {
        private const int MaxRecent = 8;
        private static readonly TimeSpan RunningServerProbeInterval = TimeSpan.FromSeconds(1);
        private readonly object _sync = new();
        private readonly List<string> _recentDatabases = new();
        private bool _databasePinnedForSession;
        private DateTime _lastRunningServerProbeUtc = DateTime.MinValue;
        private string _lastDetectedRunningDatabase = "";

        public int ListenPort { get; private set; } = 5070;
        public string BindHost { get; private set; } = "localhost";
        /// <summary>
        /// 版本等级上限。PVF 经验表里可能写着更高的行数（本档表算到 100），
        /// 但 90CN 是 90 级版本，界面与校验都以本值为准。config.ini: level_cap=90
        /// </summary>
        public int LevelCap { get; private set; } = 90;
        public string DatabasePath { get; private set; } = "";
        public string PvfPath { get; private set; } = "";
        public string NpkPath { get; private set; } = "";
        /// <summary>
        /// 服务端 MySQL 连接串（config.ini: mysql_connection=）。
        /// 留空 = 沿用服务端 instance.json / 兜底本机 3306；
        /// 填上则优先用它 —— 这就是「连接外网/云服务器」的入口。
        /// </summary>
        public string MySqlConnection { get; private set; } = "";
        public string ConfigPath { get; private set; } = "";

        public IReadOnlyList<string> RecentDatabases
        {
            get
            {
                lock (_sync)
                    return _recentDatabases.ToArray();
            }
        }

        public static GmConfig90 LoadOrCreate(string[] args)
        {
            var config = new GmConfig90();
            var databasePinnedForSession = false;
            var dir = AppContext.BaseDirectory;
            config.ConfigPath = Path.Combine(dir, "config.ini");

            if (!File.Exists(config.ConfigPath))
            {
                try
                {
                    var assembly = typeof(GmConfig90).Assembly;
                    using var stream = assembly.GetManifestResourceStream("GmTool90CN.config.ini");
                    if (stream != null)
                    {
                        using var reader = new StreamReader(stream, Encoding.UTF8);
                        File.WriteAllText(config.ConfigPath, reader.ReadToEnd(), new UTF8Encoding(false));
                    }
                }
                catch
                {
                    // 嵌入资源读取失败时保留默认值
                }
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(config.ConfigPath))
            {
                foreach (var raw in File.ReadAllLines(config.ConfigPath))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                        continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;
                    var key = line[..eq].Trim();
                    var value = line[(eq + 1)..].Trim().Trim('\'', '"');
                    values[key] = value;
                }
            }

            if (values.TryGetValue("listen_port", out var portText)
                && int.TryParse(portText, out var port) && port > 0 && port < 65536)
                config.ListenPort = port;
            // 端口可被环境变量覆盖，便于用 --db 指向副本、在另一端口并行跑第二个实例做隔离测试，
            // 而完全不动主实例的 config.ini。（LoadOrCreate 不回写配置，--db 亦为临时覆盖）
            var envPort = Environment.GetEnvironmentVariable("DNF90_GM_PORT");
            if (int.TryParse(envPort, out var envPortValue) && envPortValue > 0 && envPortValue < 65536)
                config.ListenPort = envPortValue;
            if (values.TryGetValue("bind", out var bindText) && !string.IsNullOrWhiteSpace(bindText))
                config.BindHost = bindText.Trim().ToLowerInvariant();
            // level_cap：版本等级上限（90CN = 90）。留空或写 0 则退回 PVF 经验表的最大等级。
            if (values.TryGetValue("level_cap", out var levelCapText)
                && int.TryParse(levelCapText, out var levelCap) && levelCap > 0 && levelCap <= 200)
                config.LevelCap = levelCap;
            if (values.TryGetValue("database_path", out var dbPath))
                config.DatabasePath = dbPath.Trim();
            if (values.TryGetValue("pvf_path", out var pvfPath))
                config.PvfPath = pvfPath.Trim();
            if (values.TryGetValue("npk_path", out var npkPath))
                config.NpkPath = npkPath.Trim();
            if (values.TryGetValue("mysql_connection", out var mysqlConnection))
                config.MySqlConnection = mysqlConnection.Trim();
            if (values.TryGetValue("recent_databases", out var recentText))
            {
                foreach (var part in recentText.Split('|', StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = part.Trim();
                    if (trimmed.Length > 0 && !config._recentDatabases.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                        config._recentDatabases.Add(trimmed);
                }
            }

            // 命令行 --db / --pvf / --npk 优先级最高
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--db", StringComparison.OrdinalIgnoreCase))
                {
                    config.DatabasePath = args[i + 1];
                    databasePinnedForSession = true;
                }
                else if (string.Equals(args[i], "--pvf", StringComparison.OrdinalIgnoreCase))
                    config.PvfPath = args[i + 1];
                else if (string.Equals(args[i], "--npk", StringComparison.OrdinalIgnoreCase))
                    config.NpkPath = args[i + 1];
            }

            var envDb = Environment.GetEnvironmentVariable("DNF90_GM_DB");
            if (!databasePinnedForSession && !string.IsNullOrWhiteSpace(envDb))
            {
                config.DatabasePath = envDb;
                databasePinnedForSession = true;
            }
            if (!databasePinnedForSession)
            {
                config.DatabasePath = NormalizePath(config.DatabasePath);
                if (string.IsNullOrWhiteSpace(config.DatabasePath) || !File.Exists(config.DatabasePath))
                {
                    var runningDb = FindSingleRunningServerDatabase();
                    config.DatabasePath = !string.IsNullOrWhiteSpace(runningDb)
                        ? runningDb
                        : FindDefaultDatabase(dir);
                }
            }
            config.DatabasePath = NormalizePath(config.DatabasePath);

            config.PvfPath = NormalizePath(config.PvfPath);
            if (string.IsNullOrWhiteSpace(config.PvfPath) || !File.Exists(config.PvfPath))
            {
                var runningPvf = FindSingleRunningServerPvf();
                config.PvfPath = !string.IsNullOrWhiteSpace(runningPvf)
                    ? runningPvf
                    : (FindDefaultPvf(dir) ?? "");
            }
            config.PvfPath = NormalizePath(config.PvfPath);

            if (string.IsNullOrWhiteSpace(config.NpkPath))
            {
                var envNpk = Environment.GetEnvironmentVariable("DNF90_GM_NPK");
                if (!string.IsNullOrWhiteSpace(envNpk))
                    config.NpkPath = envNpk;
            }
            config.NpkPath = NormalizePath(config.NpkPath);

            if (config.DatabasePath.Length > 0)
                config.RememberDatabase(config.DatabasePath);
            config._databasePinnedForSession = databasePinnedForSession;

            return config;
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "";
            try
            {
                return Path.GetFullPath(path.Trim());
            }
            catch
            {
                return path.Trim();
            }
        }

        /// <summary>从工具目录向上查找 dnf90.db（最多 6 层）。</summary>
        private static string FindDefaultDatabase(string baseDir)
        {
            try
            {
                var dir = new DirectoryInfo(baseDir);
                for (var i = 0; i < 6 && dir != null; i++)
                {
                    var candidate = Path.Combine(dir.FullName, "dnf90.db");
                    if (File.Exists(candidate))
                        return candidate;
                    dir = dir.Parent;
                }
            }
            catch
            {
            }
            return Path.GetFullPath(Path.Combine(baseDir, "dnf90.db"));
        }

        private static string FindSingleRunningServerDatabase()
        {
            return FindSingleRunningServerRuntimeFile(Path.Combine("data", "dnf90.db"));
        }

        private static string FindSingleRunningServerPvf()
        {
            return FindSingleRunningServerRuntimeFile(Path.Combine("data", "dnf", "Script.pvf"));
        }

        private static string FindSingleRunningServerRuntimeFile(string relativePath)
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Process[] processes;
            try { processes = Process.GetProcessesByName("DNF90Server"); }
            catch { return ""; }

            foreach (var process in processes)
            {
                try
                {
                    var exe = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(exe))
                        continue;
                    var dir = new FileInfo(exe).Directory;
                    for (var i = 0; i < 5 && dir != null; i++, dir = dir.Parent)
                    {
                        if (!string.Equals(dir.Name, "runtime", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var candidate = Path.Combine(dir.FullName, relativePath);
                        if (File.Exists(candidate))
                            candidates.Add(Path.GetFullPath(candidate));
                        break;
                    }
                }
                catch { }
                finally { try { process.Dispose(); } catch { } }
            }

            return candidates.Count == 1 ? candidates.First() : "";
        }

        /// <summary>向上查找 90CN 运行目录或相邻源码树里的 Script.pvf（只读使用，不修改）。</summary>
        private static string FindDefaultPvf(string baseDir)
        {
            try
            {
                var dir = new DirectoryInfo(baseDir);
                for (var i = 0; i < 6 && dir != null; i++)
                {
                    foreach (var relative in new[]
                    {
                        Path.Combine("runtime", "data", "dnf", "Script.pvf"),
                        Path.Combine("DNF90-source-oneclick", "runtime", "data", "dnf", "Script.pvf"),
                        Path.Combine("90cn最新版", "DNF90-source-oneclick", "runtime", "data", "dnf", "Script.pvf"),
                        "Script.pvf",
                    })
                    {
                        var candidate = Path.Combine(dir.FullName, relative);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    dir = dir.Parent;
                }
            }
            catch
            {
            }
            return null;
        }

        // ---------------- 运行时修改 ----------------

        public bool SyncRunningServerDatabase()
        {
            lock (_sync)
            {
                if (_databasePinnedForSession)
                    return false;
                var now = DateTime.UtcNow;
                if (now - _lastRunningServerProbeUtc < RunningServerProbeInterval)
                    return false;
                _lastRunningServerProbeUtc = now;
            }

            var detected = FindSingleRunningServerDatabase();
            if (string.IsNullOrWhiteSpace(detected))
                return false;
            detected = NormalizePath(detected);

            lock (_sync)
            {
                if (_databasePinnedForSession)
                    return false;
                _lastDetectedRunningDatabase = detected;
                if (string.Equals(DatabasePath, detected, StringComparison.OrdinalIgnoreCase))
                    return false;
                DatabasePath = detected;
            }

            RememberDatabase(detected);
            Save();
            return true;
        }

        public string LastDetectedRunningDatabase
        {
            get { lock (_sync) return _lastDetectedRunningDatabase; }
        }

        public void SetDatabasePath(string path)
        {
            DatabasePath = NormalizePath(path);
            _databasePinnedForSession = DatabasePath.Length > 0;
            if (DatabasePath.Length > 0)
                RememberDatabase(DatabasePath);
        }

        public void SetPvfPath(string path)
        {
            PvfPath = NormalizePath(path);
        }

        public void SetNpkPath(string path)
        {
            NpkPath = NormalizePath(path);
        }

        /// <summary>写入 MySQL 连接串（空串 = 清除，回到自动探测）。</summary>
        public void SetMySqlConnection(string connectionString)
        {
            MySqlConnection = (connectionString ?? "").Trim();
        }

        private void RememberDatabase(string path)
        {
            lock (_sync)
            {
                _recentDatabases.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                _recentDatabases.Insert(0, path);
                while (_recentDatabases.Count > MaxRecent)
                    _recentDatabases.RemoveAt(_recentDatabases.Count - 1);
            }
        }


        public void Save()
        {
            try
            {
                var lines = File.Exists(ConfigPath)
                    ? File.ReadAllLines(ConfigPath).ToList()
                    : new List<string>();

                SetKey(lines, "database_path", DatabasePath);
                SetKey(lines, "pvf_path", PvfPath);
                SetKey(lines, "npk_path", NpkPath);
                SetKey(lines, "mysql_connection", MySqlConnection);
                SetKey(lines, "recent_databases", string.Join('|', RecentDatabases));

                File.WriteAllLines(ConfigPath, lines, new UTF8Encoding(false));
            }
            catch
            {
                // 写盘失败不影响当前会话使用
            }
        }

        private static void SetKey(List<string> lines, string key, string value)
        {
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i].TrimStart();
                if (line.StartsWith("#") || line.StartsWith(";"))
                    continue;
                var eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                if (string.Equals(line[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = key + "=" + value;
                    return;
                }
            }
            lines.Add(key + "=" + value);
        }
    }
}
