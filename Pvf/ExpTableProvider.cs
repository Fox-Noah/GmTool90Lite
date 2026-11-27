using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace GmTool90CN
{
    /// <summary>
    /// 等级经验表。对齐 S4A21GmTool 的 ExpTableProvider：
    /// 读取 PVF 的 character/ExpTable.tbl，作为一维整数序列；
    /// 达到 L 级所需的累计经验 = thresholds[L-2]（L>=2），L<=1 时为 0。
    ///
    /// 实测（本仓库 PVF）：
    ///   L=15 -> 303,835   L=17 -> 520,000
    ///   L=50 -> 62,540,578  （与库内 level=50 的 exp 一致，验证无误）
    ///   L=53 -> 82,434,478  L=86 -> 821,159,015
    /// </summary>
    public sealed class ExpTableProvider
    {
        private const string ExpTablePath = "character/ExpTable.tbl";
        private static readonly Regex NumberRegex = new(@"-?\d+", RegexOptions.Compiled);

        private readonly object _lock = new();
        private List<long> _thresholds;
        private PvfArchive _loadedArchive;
        private string _loadedFrom = "";
        private string _error;

        public bool Ready => _thresholds != null && _thresholds.Count > 0;
        public string Error => _error;
        public int MaxLevel => Ready ? _thresholds.Count + 1 : 0;
        public string LoadedFrom => _loadedFrom;

        public bool EnsureLoaded(PvfArchive archive, out string error)
        {
            error = null;
            lock (_lock)
            {
                if (archive == null)
                {
                    error = "PVF 未加载";
                    return false;
                }
                if (Ready && ReferenceEquals(_loadedArchive, archive))
                    return true;

                try
                {
                    var idx = archive.Find(ExpTablePath);
                    if (idx < 0)
                    {
                        error = "PVF 中找不到 " + ExpTablePath;
                        _error = error;
                        return false;
                    }
                    var text = archive.ReadText(idx);
                    var values = new List<long>();
                    foreach (Match m in NumberRegex.Matches(text))
                    {
                        if (long.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                            values.Add(v);
                    }
                    if (values.Count == 0)
                    {
                        error = ExpTablePath + " 未解析出任何数值";
                        _error = error;
                        return false;
                    }
                    _thresholds = values;
                    _loadedArchive = archive;
                    _loadedFrom = archive.SourcePath;
                    _error = null;
                    return true;
                }
                catch (Exception ex)
                {
                    error = "读取经验表失败: " + ex.GetBaseException().Message;
                    _error = error;
                    return false;
                }
            }
        }

        /// <summary>达到 level 级所需的累计经验；超出表范围时返回表内最大值（并标记 clamped）。</summary>
        public long ExpForLevel(int level, out bool clamped)
        {
            clamped = false;
            if (!Ready || level <= 1)
                return 0;
            var index = level - 2;
            if (index < 0)
                return 0;
            if (index >= _thresholds.Count)
            {
                clamped = true;
                return _thresholds[^1];
            }
            return _thresholds[index];
        }

        public long ExpForLevel(int level)
        {
            return ExpForLevel(level, out _);
        }

        public object Status()
        {
            return new
            {
                ready = Ready,
                error = _error,
                loaded_from = _loadedFrom,
                max_level = MaxLevel,
                entry_count = _thresholds?.Count ?? 0,
            };
        }
    }
}
