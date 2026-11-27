using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GmTool90CN.MySqlCompat;
using MySqlConnector;

// 说明：本文件刻意占用与官方包相同的命名空间 Microsoft.Data.Sqlite。
// GM 工具全部源码写的都是 `using Microsoft.Data.Sqlite;`，
// 我们在 csproj 里把官方包换成 MySqlConnector 后，这个命名空间由本文件提供，
// 于是 18 个业务源文件一个字都不用改，就整体跑在 MySQL 上。
namespace Microsoft.Data.Sqlite
{
    public enum SqliteOpenMode
    {
        ReadWriteCreate = 0,
        ReadWrite = 1,
        ReadOnly = 2,
        Memory = 3,
    }

    public class SqliteException : Exception
    {
        public SqliteException() { }
        public SqliteException(string message) : base(message) { }
        public SqliteException(string message, Exception innerException) : base(message, innerException) { }

        public int SqliteErrorCode { get; set; }
        public int SqliteExtendedErrorCode { get; set; }
    }

    /// <summary>仅为兼容源码里的 `new SqliteConnectionStringBuilder{...}.ToString()`。</summary>
    public sealed class SqliteConnectionStringBuilder
    {
        public string DataSource { get; set; } = "";
        public SqliteOpenMode Mode { get; set; } = SqliteOpenMode.ReadWriteCreate;
        public bool Pooling { get; set; } = true;

        public override string ToString()
            => $"Data Source={DataSource};Mode={Mode};Pooling={(Pooling ? "True" : "False")}";
    }

    public sealed class SqliteConnection : IDisposable
    {
        private MySqlConnection _inner;
        private bool _readOnly;
        private bool _noPooling = true;

        public SqliteConnection() { }

        public SqliteConnection(string connectionString)
        {
            ConnectionString = connectionString ?? "";
            ParseOptions(ConnectionString);
        }

        public string ConnectionString { get; set; } = "";
        public int DefaultTimeout { get; set; } = 30;

        public string Database => MySqlTarget.DatabaseName;

        public ConnectionState State { get; private set; } = ConnectionState.Closed;

        public string DataSource { get; private set; } = "";

        private void ParseOptions(string cs)
        {
            foreach (var part in (cs ?? "").Split(';'))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;
                var key = part[..eq].Trim().ToLowerInvariant();
                var val = part[(eq + 1)..].Trim();
                if (key == "mode")
                {
                    if (val.StartsWith("ReadOnly", StringComparison.OrdinalIgnoreCase)) _readOnly = true;
                }
                else if (key == "pooling")
                {
                    _noPooling = val.StartsWith("False", StringComparison.OrdinalIgnoreCase)
                              || val == "0";
                }
                else if (key == "data source")
                {
                    DataSource = val;
                }
            }
        }

        public void Open()
        {
            if (_inner != null) return;
            var target = MySqlTarget.Current;
            // 只读会话 + 连接池 = 会话状态串味：只读连接归还后，池里的物理连接
            // 仍处于 READ ONLY，下一条写连接复用到它就会报 1792。
            // 工具里所有连接都是「开-用-关」的短生命周期，直接不进池最干净。
            var extra = (_readOnly || _noPooling) ? "Pooling=False;" : "";
            _inner = new MySqlConnection(target.BuildConnectionString(extra));
            try
            {
                _inner.Open();
            }
            catch (MySqlException ex)
            {
                _inner = null;
                throw Wrap(ex);
            }

            // SQLite 没有 ONLY_FULL_GROUP_BY / STRICT_TRANS_TABLES 这套约束，
            // 而 GM 工具的 SQL 是按 SQLite 语义写的；把会话 sql_mode 放宽松，
            // 才能让「GROUP BY 取非聚合列」「宽松时间文本」等写法照常工作。
            try
            {
                using var cmd = _inner.CreateCommand();
                cmd.CommandText = "SET SESSION sql_mode = 'NO_ENGINE_SUBSTITUTION'";
                cmd.ExecuteNonQuery();
            }
            catch { }

            // 对齐 SQLite 的 Mode=ReadOnly：让误写直接失败，而不是静默改到在线库。
            if (_readOnly)
            {
                try
                {
                    using var ro = _inner.CreateCommand();
                    ro.CommandText = "SET SESSION TRANSACTION READ ONLY";
                    ro.ExecuteNonQuery();
                }
                catch { }
            }

            State = ConnectionState.Open;
        }

        public void Close()
        {
            if (_inner == null) return;
            ReleaseReadOnlySession();
            try { _inner.Close(); } catch { }
            State = ConnectionState.Closed;
        }

        /// <summary>
        /// 只读连接在归还/关闭前把会话恢复成可写。
        /// 双保险：即便将来有人又把连接池打开，也不会把 READ ONLY 状态留给下一条写连接。
        /// </summary>
        private void ReleaseReadOnlySession()
        {
            if (!_readOnly || _inner == null) return;
            try
            {
                using var rw = _inner.CreateCommand();
                rw.CommandText = "SET SESSION TRANSACTION READ WRITE";
                rw.ExecuteNonQuery();
            }
            catch { }
        }

        public SqliteCommand CreateCommand()
            => new SqliteCommand(this);

        public SqliteTransaction BeginTransaction() => BeginTransaction(false);

        /// <summary>SQLite 的 deferred / immediate 语义在 MySQL 下无对应物，直接开普通事务。</summary>
        public SqliteTransaction BeginTransaction(bool deferred) => BeginTransaction(IsolationLevel.Unspecified, deferred);

        public SqliteTransaction BeginTransaction(IsolationLevel isolationLevel, bool deferred)
        {
            EnsureOpen();
            MySqlTransaction tx = isolationLevel == IsolationLevel.Unspecified
                ? _inner.BeginTransaction()
                : _inner.BeginTransaction(isolationLevel);
            return new SqliteTransaction(tx);
        }

        public SqliteTransaction BeginTransaction(IsolationLevel isolationLevel)
            => BeginTransaction(isolationLevel, false);

        internal MySqlConnection Inner => _inner;

        private void EnsureOpen()
        {
            if (_inner == null) throw new InvalidOperationException("连接尚未打开。");
        }

        public static void ClearAllPools() => MySqlConnection.ClearAllPools();

        public static void ClearPool(SqliteConnection connection) { }

        /// <summary>
        /// 原 SQLite 的在线备份：source.BackupDatabase(destination)。
        /// MySQL 后端下的等价物 = 把当前库所有表导出成标准 SQL 转储脚本，
        /// 写到 destination.DataSource 指向的路径。
        /// 恢复方式：mysql -h host -P port -u user -p db &lt; dump.sql
        /// （脚本头部也写了同样的提示，别照搬 SQLite 时代「拷贝文件回去」的做法。）
        /// </summary>
        public void BackupDatabase(SqliteConnection destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            EnsureOpen();

            var targetPath = destination.DataSource;
            if (string.IsNullOrWhiteSpace(targetPath))
                targetPath = Path.Combine(AppContext.BaseDirectory,
                    "gmtool-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".sql");
            var full = Path.GetFullPath(targetPath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            var target = MySqlTarget.Current;
            sb.Append("-- 90CN GM Tool logical backup (MySQL backend)\n");
            sb.Append("-- source  : ").Append(target.Describe()).Append('\n');
            sb.Append("-- created : ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("-- restore : mysql -h ").Append(target.Host).Append(" -P ").Append(target.Port)
              .Append(" -u ").Append(target.User).Append(" -p ").Append(target.Database).Append(" < this-file\n");
            sb.Append("SET NAMES utf8mb4;\n");

            var tables = new List<string>();
            using (var cmd = _inner.CreateCommand())
            {
                cmd.CommandText = "SELECT TABLE_NAME FROM information_schema.tables " +
                                  "WHERE TABLE_SCHEMA = DATABASE() ORDER BY TABLE_NAME";
                using var r = cmd.ExecuteReader();
                while (r.Read()) tables.Add(r.GetString(0));
            }

            foreach (var table in tables)
                DumpTable(sb, table);

            File.WriteAllText(full, sb.ToString(), new UTF8Encoding(false));

            // 与「destination 已打开」的调用约定保持一致
            try { destination.Open(); } catch { }
        }

        private void DumpTable(StringBuilder sb, string table)
        {
            using var cmd = _inner.CreateCommand();
            cmd.CommandText = "SELECT * FROM `" + table.Replace("`", "``") + "`";
            using var r = cmd.ExecuteReader();
            var cols = new string[r.FieldCount];
            for (var i = 0; i < r.FieldCount; i++) cols[i] = r.GetName(i);

            sb.Append("\n-- ").Append(table).Append('\n');
            var any = false;
            while (r.Read())
            {
                any = true;
                sb.Append("INSERT INTO `").Append(table).Append("` (`")
                  .Append(string.Join("`,`", cols)).Append("`) VALUES (");
                for (var i = 0; i < r.FieldCount; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(SqlLiteral(r.GetValue(i)));
                }
                sb.Append(");\n");
            }
            if (!any) sb.Append("-- (empty)\n");
        }

        private static string SqlLiteral(object v)
        {
            if (v == null || v is DBNull) return "NULL";
            if (v is byte[] bytes) return "0x" + Convert.ToHexString(bytes);
            if (v is DateTime dt) return "'" + dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "'";
            if (v is bool b) return b ? "1" : "0";
            if (v is string s) return "'" + s.Replace("\\", "\\\\").Replace("'", "''") + "'";
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            if (_inner == null) return;
            ReleaseReadOnlySession();
            try { _inner.Dispose(); } catch { }
            _inner = null;
            State = ConnectionState.Closed;
        }

        internal static SqliteException Wrap(MySqlException ex)
            => new SqliteException(ex.Message, ex)
            {
                SqliteErrorCode = ex.Number,
                SqliteExtendedErrorCode = ex.Number,
            };
    }

    public sealed class SqliteParameter
    {
        public SqliteParameter() { }
        public SqliteParameter(string name, object value) { ParameterName = name; Value = value; }

        public string ParameterName { get; set; } = "";
        public object Value { get; set; } = DBNull.Value;

        internal MySqlParameter ToMySql()
        {
            return new MySqlParameter(ParameterName, SqlDialect.NormalizeParameterValue(Value) ?? DBNull.Value);
        }
    }

    public sealed class SqliteParameterCollection : IEnumerable<SqliteParameter>
    {
        private readonly List<SqliteParameter> _items = new();

        public int Count => _items.Count;
        public SqliteParameter this[int index] => _items[index];

        public SqliteParameter AddWithValue(string parameterName, object value)
        {
            var p = new SqliteParameter(parameterName, value);
            _items.Add(p);
            return p;
        }

        public SqliteParameter Add(SqliteParameter parameter)
        {
            _items.Add(parameter);
            return parameter;
        }

        public SqliteParameter Add(string parameterName, object value) => AddWithValue(parameterName, value);

        public void Clear() => _items.Clear();

        public IEnumerator<SqliteParameter> GetEnumerator() => _items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
    }

    public sealed class SqliteTransaction : IDisposable
    {
        private readonly MySqlTransaction _inner;

        internal SqliteTransaction(MySqlTransaction inner) { _inner = inner; }

        internal MySqlTransaction Inner => _inner;

        public void Commit() => _inner.Commit();
        public void Rollback() => _inner.Rollback();
        public void Dispose() => _inner.Dispose();
    }

    public sealed class SqliteCommand : IDisposable
    {
        private readonly SqliteConnection _connection;

        internal SqliteCommand(SqliteConnection connection) { _connection = connection; }

        public string CommandText { get; set; } = "";
        public SqliteConnection Connection { get; set; }
        public SqliteTransaction Transaction { get; set; }
        public int CommandTimeout { get; set; }

        public SqliteParameterCollection Parameters { get; } = new();

        private MySqlCommand Build()
        {
            var conn = _connection ?? Connection;
            if (conn == null) throw new InvalidOperationException("命令缺少连接。");
            conn.Open(); // 幂等；MySqlConnector 下已打开则直接返回
            var cmd = conn.Inner.CreateCommand();
            cmd.CommandText = SqlDialect.Translate(CommandText);
            if (Transaction != null) cmd.Transaction = Transaction.Inner;
            foreach (var p in Parameters)
                cmd.Parameters.Add(p.ToMySql());
            return cmd;
        }

        public object ExecuteScalar()
        {
            try
            {
                using var cmd = Build();
                var v = cmd.ExecuteScalar();
                return v is DBNull ? null : v;
            }
            catch (MySqlException ex) { throw SqliteConnection.Wrap(ex); }
        }

        public int ExecuteNonQuery()
        {
            try
            {
                using var cmd = Build();
                return cmd.ExecuteNonQuery();
            }
            catch (MySqlException ex) { throw SqliteConnection.Wrap(ex); }
        }

        public SqliteDataReader ExecuteReader()
        {
            try
            {
                var cmd = Build();
                var reader = cmd.ExecuteReader(CommandBehavior.Default);
                return new SqliteDataReader(reader, cmd);
            }
            catch (MySqlException ex) { throw SqliteConnection.Wrap(ex); }
        }

        public void Dispose() { }
    }

    public sealed class SqliteDataReader : IDisposable
    {
        private readonly MySqlDataReader _reader;
        private readonly IDisposable _owner;

        internal SqliteDataReader(MySqlDataReader reader, IDisposable owner)
        {
            _reader = reader;
            _owner = owner;
        }

        public int FieldCount => _reader.FieldCount;
        public bool HasRows => _reader.HasRows;

        public bool Read() => _reader.Read();
        public bool NextResult() => _reader.NextResult();
        public void Close() => _reader.Close();

        public bool IsDBNull(int ordinal) => _reader.IsDBNull(ordinal);
        public int GetOrdinal(string name) => _reader.GetOrdinal(name);

        /// <summary>
        /// SQLite 无原生 DATETIME，时间以文本存放。MySQL 会回 DateTime 对象，
        /// 这里统一成与 SQLite 文本一致的格式，避免调用方拿到宿主区域格式的字符串。
        /// </summary>
        public object GetValue(int ordinal)
        {
            var v = _reader.GetValue(ordinal);
            if (v is DateTime dt)
                return dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
            return v;
        }

        public string GetString(int ordinal)
        {
            var v = GetValue(ordinal);
            if (v == null || v is DBNull) return null;
            if (v is byte[] bytes) return Encoding.UTF8.GetString(bytes);
            if (v is string s) return s;
            return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
        }

        public long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length)
            => _reader.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

        public int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), CultureInfo.InvariantCulture);
        public long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), CultureInfo.InvariantCulture);
        public double GetDouble(int ordinal) => Convert.ToDouble(GetValue(ordinal), CultureInfo.InvariantCulture);
        public bool GetBoolean(int ordinal) => Convert.ToInt64(GetValue(ordinal), CultureInfo.InvariantCulture) != 0;
        public decimal GetDecimal(int ordinal) => Convert.ToDecimal(GetValue(ordinal), CultureInfo.InvariantCulture);

        public object this[int ordinal] => GetValue(ordinal);
        public object this[string name] => GetValue(GetOrdinal(name));

        public void Dispose()
        {
            try { _reader.Dispose(); } catch { }
            try { _owner?.Dispose(); } catch { }
        }
    }
}
