using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GmTool90CN.MySqlCompat
{
    /// <summary>
    /// SQLite → MySQL 8 方言转换。
    ///
    /// 全部 140 条内嵌 SQL 里只有 5 类 SQLite 专有写法（已逐类实测 MySQL 8.4 行为）：
    ///   1. sqlite_master 表存在性探测        → information_schema.tables
    ///   2. PRAGMA table_info(x) 列探测       → information_schema.columns（保持 (cid,name,type,notnull,dflt_value,pk) 列序）
    ///   3. PRAGMA busy_timeout / foreign_keys → 空操作（MySQL 无对应概念）
    ///   4. INSERT .. ON CONFLICT(c) DO UPDATE SET x=excluded.x → ON DUPLICATE KEY UPDATE x=VALUES(x)
    ///   5. CAST(x AS INTEGER/REAL/TEXT)      → CAST(x AS SIGNED/DOUBLE/CHAR)（MySQL 8.4 不认 AS INTEGER，实测 1064）
    /// 另加两处标识符写法归一：
    ///   - [col] → `col`（MySQL 不认方括号）
    ///   - "col" → `col`（MySQL 默认把双引号当字符串字面量，实测会静默变成常量）
    /// 以及 || 字符串拼接 → CONCAT()。
    /// </summary>
    internal static class SqlDialect
    {
        private static readonly Regex RxNoOpPragma = new(
            @"^\s*PRAGMA\s+(busy_timeout|foreign_keys|journal_mode|synchronous|temp_store|cache_size|mmap_size|wal_checkpoint|optimize|auto_vacuum)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxTableInfo = new(
            @"^\s*PRAGMA\s+table_info\s*\(\s*[""'\[]?([A-Za-z0-9_]+)[""'\]]?\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxUtcText = new(
            @"^(\d{4}-\d{2}-\d{2})[ T](\d{2}:\d{2}:\d{2})(\.\d+)?\s*\+0000\s*UTC$",
            RegexOptions.Compiled);

        public static string Translate(string sql)
        {
            if (string.IsNullOrWhiteSpace(sql)) return sql;

            // 1) PRAGMA 空操作
            if (RxNoOpPragma.IsMatch(sql)) return "SELECT 1";

            // 2) PRAGMA table_info(<t>)
            var m = RxTableInfo.Match(sql);
            if (m.Success) return TableInfoSql(m.Groups[1].Value);

            var s = sql;

            // 3) sqlite_master
            if (s.IndexOf("sqlite_master", StringComparison.OrdinalIgnoreCase) >= 0)
                s = TranslateSqliteMaster(s);

            // 4) upsert
            if (Regex.IsMatch(s, @"\bON\s+CONFLICT\b", RegexOptions.IgnoreCase))
                s = TranslateUpsert(s);

            // 5) CAST 类型名
            if (s.IndexOf("CAST(", StringComparison.OrdinalIgnoreCase) >= 0)
                s = TranslateCast(s);

            // 6) 标识符写法（跳过单引号字符串内部）
            s = TransformOutsideSingleQuotes(s, static seg =>
            {
                seg = Regex.Replace(seg, @"\[([A-Za-z_][A-Za-z0-9_]*)\]", "`$1`");
                seg = Regex.Replace(seg, @"""([A-Za-z_][A-Za-z0-9_]*)""", "`$1`");
                return seg;
            });

            // 7) || 拼接
            if (s.Contains("||"))
                s = TranslateConcat(s);

            return s;
        }

        // ---------- sqlite_master ----------

        private static string TranslateSqliteMaster(string sql)
        {
            var s = Regex.Replace(sql, @"\bsqlite_master\b", "information_schema.tables", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\btype\s*=\s*'table'", "table_schema = DATABASE()", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\btype\s*=\s*""table""", "table_schema = DATABASE()", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\btype\s*=\s*@\w+", "table_schema = DATABASE()", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\bSELECT\s+name\s+FROM\b", "SELECT table_name FROM", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"(?<![A-Za-z0-9_.])name\s+IN\s*\(", "table_name IN (", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"(?<![A-Za-z0-9_.])name\s*=\s*(?=[@'""`])", "table_name = ", RegexOptions.IgnoreCase);
            return s;
        }

        /// <summary>
        /// 复刻 SQLite `PRAGMA table_info(t)` 的行结构，工具侧靠 GetValue(1) 取列名。
        /// </summary>
        private static string TableInfoSql(string table)
        {
            var t = table.Replace("'", "''");
            return "SELECT (ORDINAL_POSITION - 1) AS `cid`, COLUMN_NAME AS `name`, COLUMN_TYPE AS `type`, " +
                   "(CASE WHEN IS_NULLABLE = 'NO' THEN 1 ELSE 0 END) AS `notnull`, " +
                   "COLUMN_DEFAULT AS `dflt_value`, " +
                   "(CASE WHEN COLUMN_KEY = 'PRI' THEN 1 ELSE 0 END) AS `pk` " +
                   "FROM information_schema.columns " +
                   "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '" + t + "' " +
                   "ORDER BY ORDINAL_POSITION";
        }

        // ---------- upsert ----------

        private static string TranslateUpsert(string sql)
        {
            var s = Regex.Replace(
                sql,
                @"\bON\s+CONFLICT\s*\([^)]*\)\s*DO\s+UPDATE\s+SET\b",
                "ON DUPLICATE KEY UPDATE",
                RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\bexcluded\.([A-Za-z_][A-Za-z0-9_]*)", "VALUES($1)", RegexOptions.IgnoreCase);
            return s;
        }

        // ---------- CAST ----------

        private static string TranslateCast(string sql)
        {
            var s = Regex.Replace(sql, @"\bAS\s+INTEGER\b", "AS SIGNED", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\bAS\s+INT\b", "AS SIGNED", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\bAS\s+REAL\b", "AS DOUBLE", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\bAS\s+NUMERIC\b", "AS DECIMAL(30,10)", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\bAS\s+TEXT\b", "AS CHAR", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\bAS\s+BLOB\b", "AS BINARY", RegexOptions.IgnoreCase);
            return s;
        }

        // ---------- || ----------

        private static string TranslateConcat(string sql)
        {
            // 只处理简单二元 a || b（工具里仅 1 处，位于 probe 工具）。
            var layers = 0;
            while (sql.Contains("||") && layers++ < 8)
            {
                var next = Regex.Replace(
                    sql,
                    @"([A-Za-z0-9_\.\[\]`\)'""]+(?:\s*\([^()]*\))?)\s*\|\|\s*([A-Za-z0-9_\.\[\]`\)'""]+(?:\s*\([^()]*\))?)",
                    "CONCAT($1, $2)");
                if (next == sql) break;
                sql = next;
            }
            return sql;
        }

        // ---------- 标识符 ----------

        /// <summary>对单引号字符串之外的片段执行转换，避免误改字面量。</summary>
        private static string TransformOutsideSingleQuotes(string sql, Func<string, string> fn)
        {
            var sb = new StringBuilder(sql.Length + 16);
            var i = 0;
            while (i < sql.Length)
            {
                if (sql[i] == '\'')
                {
                    var j = i + 1;
                    while (j < sql.Length)
                    {
                        if (sql[j] == '\'')
                        {
                            if (j + 1 < sql.Length && sql[j + 1] == '\'') { j += 2; continue; }
                            break;
                        }
                        j++;
                    }
                    var end = Math.Min(j + 1, sql.Length);
                    sb.Append(sql, i, end - i);
                    i = end;
                }
                else
                {
                    var j = i;
                    while (j < sql.Length && sql[j] != '\'') j++;
                    sb.Append(fn(sql.Substring(i, j - i)));
                    i = j;
                }
            }
            return sb.ToString();
        }

        // ---------- 参数值 ----------

        /// <summary>
        /// SQLite 是动态类型且时间以文本存储，GM 工具的 NowText() 会产出
        /// "yyyy-MM-dd HH:mm:ss.fffffff +0000 UTC"。MySQL 的 DATETIME(6) 在
        /// STRICT_TRANS_TABLES 下会直接拒绝这个串 —— 这里剥掉时区后缀并截到 6 位微秒。
        /// </summary>
        public static object NormalizeParameterValue(object value)
        {
            if (value is not string s || s.Length < 19) return value;
            var m = RxUtcText.Match(s);
            if (!m.Success) return value;
            var frac = m.Groups[3].Success ? m.Groups[3].Value : "";
            if (frac.Length > 7) frac = frac[..7];   // ".1234567" → ".123456"
            return m.Groups[1].Value + " " + m.Groups[2].Value + frac;
        }

        public static string NormalizeUtcText(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 19) return s;
            var m = RxUtcText.Match(s);
            if (!m.Success) return s;
            var frac = m.Groups[3].Success ? m.Groups[3].Value : "";
            if (frac.Length > 7) frac = frac[..7];
            return m.Groups[1].Value + " " + m.Groups[2].Value + frac;
        }
    }
}
