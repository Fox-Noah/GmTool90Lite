using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace GmTool90CN.MySqlCompat
{
    /// <summary>
    /// 把原 GM 工具的「dnf90.db（SQLite 单文件）」抽象，改成本机 90CN 服务端的 MySQL 实例。
    ///
    /// 解析优先级（先命中者胜）：
    ///   1. 环境变量 DNF90_GM_MYSQL   —— 完整 MySQL 连接串
    ///   2. 环境变量 DNF90_GM_INSTANCE —— 指向 instance.json 的完整路径
    ///   3. 本工具目录 config.ini 的 mysql_connection=
    ///   4. 从工具目录向上逐级查找 90CN 服务端的 runtime/config/instance.json
    ///   5. 兜底：127.0.0.1:3306 / dnf_local
    ///
    /// 之所以要这一层：GM 工具全套代码都假设「一个本地文件 = 一个库」，
    /// 而 90CN 服务端用的是 MySQL（dnf_local 库，200+ 张 dnf_* 表）。
    /// 表结构、列名、ItemCore(0x77) 布局两端完全同源，唯一差别就是存储引擎。
    /// </summary>
    internal static class MySqlTarget
    {
        private const string FallbackHost = "127.0.0.1";
        private const int FallbackPort = 3306;
        private const string FallbackDatabase = "dnf_local";
        private const string FallbackUser = "root";
        private const string FallbackPassword = "5e1f80dc05aa5506ff78b5b740b6f59868f17a9c0ace3955";

        private static readonly object Sync = new();
        private static bool _resolved;
        private static ResolvedTarget _target;

        internal sealed class ResolvedTarget
        {
            public string Host = FallbackHost;
            public int Port = FallbackPort;
            public string Database = FallbackDatabase;
            public string User = FallbackUser;
            public string Password = FallbackPassword;
            public string Source = "fallback";

            public string BuildConnectionString(string extra)
            {
                var sb = new StringBuilder();
                sb.Append("Server=").Append(Host).Append(';');
                sb.Append("Port=").Append(Port).Append(';');
                sb.Append("Database=").Append(Database).Append(';');
                sb.Append("User ID=").Append(User).Append(';');
                sb.Append("Password=").Append(Password).Append(';');
                // SQLite 语义对齐：
                //  - AllowUserVariables=false：让 @x 一律按参数占位符解析（工具里全是 @ 参数）
                //  - UseAffectedRows=true：ExecuteNonQuery 返回"实际改变行数"，与 SQLite changes() 一致
                //
                // ⚠️ 这里绝对不能写 ConnectionReset=false！
                //    只读连接会执行 SET SESSION TRANSACTION READ ONLY；一旦禁止归还时重置，
                //    这个会话状态会跟着物理连接留在池里，下一条写连接复用到它就报
                //    ER_CANT_EXECUTE_IN_READ_ONLY_TRANSACTION（1792）"Cannot execute statement
                //    in a READ ONLY transaction." —— 表现就是点券充值 / 发物品全部失败。
                sb.Append("AllowUserVariables=false;UseAffectedRows=true;");
                if (!string.IsNullOrEmpty(extra))
                    sb.Append(extra);
                return sb.ToString();
            }

            /// <summary>纯目标地址，给界面用：主机:端口/库名（不带来源说明）。</summary>
            public string Endpoint
                => Host + ":" + Port + "/" + Database;

            /// <summary>带来源说明的完整描述，只给日志/诊断用。</summary>
            public string Describe()
                => Endpoint + " (via " + Source + ")";
        }

        public static ResolvedTarget Current
        {
            get
            {
                EnsureResolved();
                return _target;
            }
        }

        public static string DatabaseName => Current.Database;

        private static void EnsureResolved()
        {
            if (_resolved) return;
            lock (Sync)
            {
                if (_resolved) return;
                _target = ResolveCore();
                _resolved = true;
            }
        }

        private static ResolvedTarget ResolveCore()
        {
            // 1) 完整连接串
            var direct = Environment.GetEnvironmentVariable("DNF90_GM_MYSQL");
            if (!string.IsNullOrWhiteSpace(direct))
            {
                var t = ParseConnectionString(direct.Trim());
                if (t != null) { t.Source = "env:DNF90_GM_MYSQL"; return t; }
            }

            // 2) 显式 instance.json 路径
            var instancePath = Environment.GetEnvironmentVariable("DNF90_GM_INSTANCE");
            if (!string.IsNullOrWhiteSpace(instancePath) && File.Exists(instancePath.Trim()))
            {
                var t = ReadInstanceJson(instancePath.Trim());
                if (t != null) { t.Source = "env:DNF90_GM_INSTANCE"; return t; }
            }

            var baseDir = AppContext.BaseDirectory;

            // 3) 工具目录 config.ini 的 mysql_connection=
            var iniTarget = ReadIniConnection(baseDir);
            if (iniTarget != null) { iniTarget.Source = "config.ini"; return iniTarget; }

            // 4) 向上查找服务端 instance.json
            try
            {
                var dir = new DirectoryInfo(baseDir);
                for (var i = 0; i < 7 && dir != null; i++, dir = dir.Parent)
                {
                    foreach (var rel in new[]
                    {
                        Path.Combine("Server", "runtime", "config", "instance.json"),
                        Path.Combine("runtime", "config", "instance.json"),
                        Path.Combine("deploy", "config", "instance.json"),
                    })
                    {
                        var candidate = Path.Combine(dir.FullName, rel);
                        if (!File.Exists(candidate)) continue;
                        var t = ReadInstanceJson(candidate);
                        if (t != null)
                        {
                            t.Source = "instance.json@" + dir.Name;
                            return t;
                        }
                    }
                }
            }
            catch { }

            return new ResolvedTarget();
        }

        /// <summary>解析服务端 runtime/config/instance.json 的 database 段。</summary>
        private static ResolvedTarget ReadInstanceJson(string path)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                if (!doc.RootElement.TryGetProperty("database", out var db)) return null;
                var t = new ResolvedTarget { Source = path };
                if (db.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String) t.Host = h.GetString();
                if (db.TryGetProperty("port", out var p) && p.ValueKind == JsonValueKind.Number) t.Port = p.GetInt32();
                if (db.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) t.Database = n.GetString();
                if (db.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.String) t.User = u.GetString();
                if (db.TryGetProperty("password", out var pw) && pw.ValueKind == JsonValueKind.String) t.Password = pw.GetString();
                return t;
            }
            catch { return null; }
        }

        private static ResolvedTarget ReadIniConnection(string baseDir)
        {
            try
            {
                var ini = Path.Combine(baseDir, "config.ini");
                if (!File.Exists(ini)) return null;
                foreach (var raw in File.ReadAllLines(ini))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (!string.Equals(line[..eq].Trim(), "mysql_connection", StringComparison.OrdinalIgnoreCase)) continue;
                    var value = line[(eq + 1)..].Trim().Trim('\'', '"');
                    if (value.Length == 0) return null;
                    return ParseConnectionString(value);
                }
            }
            catch { }
            return null;
        }

        public static void Reload()
        {
            lock (Sync)
            {
                _resolved = false;
                _target = null;
            }
        }

        /// <summary>
        /// 用给定连接串连一次库，返回是否成功 + 可读的一句话。
        /// 「测试连接」按钮直接用它：既验证网络/账号，也顺带确认库名对不对。
        /// </summary>
        public static bool TryProbe(string connectionString, out string message, out string serverVersion)
        {
            message = "";
            serverVersion = "";
            var target = ParseConnectionString(connectionString ?? "");
            if (target == null)
            {
                message = "连接串格式不对，至少要写 Server= / Port= / Database= / User ID= / Password=";
                return false;
            }

            try
            {
                using var conn = new MySqlConnector.MySqlConnection(
                    target.BuildConnectionString("Pooling=False;Connection Timeout=6;"));
                conn.Open();
                serverVersion = conn.ServerVersion;

                string currentDatabase;
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT DATABASE()";
                    currentDatabase = Convert.ToString(cmd.ExecuteScalar()) ?? "";
                }
                catch
                {
                    currentDatabase = target.Database;
                }

                message = "连接成功：" + target.Host + ":" + target.Port + "，库 " + currentDatabase +
                          "，MySQL " + serverVersion;
                return true;
            }
            catch (Exception ex)
            {
                message = "连接失败：" + ex.GetBaseException().Message;
                if (message.IndexOf("Unable to connect", StringComparison.OrdinalIgnoreCase) >= 0)
                    message += "（外网服务器请确认端口已放通、MySQL 允许该用户从本机 IP 登录）";
                return false;
            }
        }

        /// <summary>解析形如 Server=..;Port=..;Database=..;User ID=..;Password=.. 的连接串。</summary>
        private static ResolvedTarget ParseConnectionString(string cs)
        {
            try
            {
                var t = new ResolvedTarget();
                var seen = false;
                foreach (var part in cs.Split(';'))
                {
                    var eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = part[..eq].Trim().ToLowerInvariant();
                    var val = part[(eq + 1)..].Trim();
                    switch (key)
                    {
                        case "server": case "host": case "data source": case "address": t.Host = val; seen = true; break;
                        case "port": if (int.TryParse(val, out var p)) t.Port = p; seen = true; break;
                        case "database": case "initial catalog": t.Database = val; seen = true; break;
                        case "user id": case "uid": case "user": case "username": t.User = val; seen = true; break;
                        case "password": case "pwd": t.Password = val; seen = true; break;
                    }
                }
                return seen ? t : null;
            }
            catch { return null; }
        }
    }
}
