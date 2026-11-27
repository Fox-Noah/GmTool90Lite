using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace GmTool90CN
{
    /// <summary>
    /// 技能定义的最小读取器：只取「固定等级技能」相关字段和技能名。
    ///
    /// 为什么需要它：PVF 里一觉被动这类技能是 [fixed level skill]（随角色等级自动提升，
    /// 不需要花 SP），服务端 profession.ResetGrants 会用 grantsAtCharacterLevel 把
    /// 授技等级抬到 FixedLevelForCharacter(等级) 的值，例如鬼剑士 85 号技能在 90 级是 9 级。
    /// GM 工具写库时要给出同样的等级，否则会出现「授了但等级偏低」。
    ///
    /// 解析路径与服务端 skill.Load 一致：
    ///   skill/skilllist.lst → 职业 lst（如 skill/SwordmanSkill.lst）→ 单个 .skl
    /// 全部按需读取并缓存，只有执行转职 / 觉醒或补授技能时才会碰到。
    /// </summary>
    internal sealed class SkillMetaCatalog90
    {
        private static readonly Regex ListEntryRegex = new(
            @"(?<!\d)(\d+)\s+\x60([^\x60]+)\x60",
            RegexOptions.Compiled);

        private readonly ItemCatalog _catalog;
        private readonly object _sync = new();
        private readonly Dictionary<int, Dictionary<int, string>> _jobSkillPaths = new();
        private readonly Dictionary<long, SkillMeta90> _meta = new();

        public SkillMetaCatalog90(ItemCatalog catalog)
        {
            _catalog = catalog;
        }

        /// <summary>
        /// 按角色等级算出该技能的免费等级；不是固定等级技能（或等级不足）时返回 0。
        /// 公式与 go-server skill.FixedLevelForCharacter 一致。
        /// </summary>
        public int FixedLevel(int job, int skillId, int characterLevel)
        {
            var meta = Load(job, skillId);
            if (meta == null || !meta.FixedLevelSkill)
                return 0;
            if (characterLevel < meta.RequiredLevel)
                return 0;

            var interval = meta.Interval > 0 ? meta.Interval : 1;
            var increment = meta.Increment > 0 ? meta.Increment : 1;
            var level = meta.BaseLevel + (characterLevel - meta.RequiredLevel) / interval * increment;
            if (level < 0)
                return 0;
            if (meta.MaximumLevel > 0 && level > meta.MaximumLevel)
                level = meta.MaximumLevel;
            return level;
        }

        public string SkillName(int job, int skillId)
            => Load(job, skillId)?.Name ?? "";

        private SkillMeta90 Load(int job, int skillId)
        {
            var archive = _catalog?.Archive;
            if (archive == null)
                return null;

            var key = ((long)job << 32) | (uint)skillId;
            lock (_sync)
            {
                if (_meta.TryGetValue(key, out var cached))
                    return cached;

                var meta = new SkillMeta90();
                var path = ResolvePath(archive, job, skillId);
                if (path.Length > 0)
                {
                    var index = archive.Find(path);
                    if (index >= 0)
                        Parse(archive.ReadText(index) ?? "", meta);
                }

                _meta[key] = meta;
                return meta;
            }
        }

        private string ResolvePath(PvfArchive archive, int job, int skillId)
        {
            if (!_jobSkillPaths.TryGetValue(job, out var map))
            {
                map = new Dictionary<int, string>();
                var listIndex = archive.Find("skill/skilllist.lst");
                if (listIndex >= 0)
                {
                    foreach (Match match in ListEntryRegex.Matches(archive.ReadText(listIndex) ?? ""))
                    {
                        if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var entryJob))
                            continue;
                        if (entryJob != job)
                            continue;

                        var listPath = Join("skill", match.Groups[2].Value);
                        var jobListIndex = archive.Find(listPath);
                        if (jobListIndex < 0)
                            continue;
                        foreach (Match skill in ListEntryRegex.Matches(archive.ReadText(jobListIndex) ?? ""))
                        {
                            if (!int.TryParse(skill.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                                continue;
                            if (id < 0 || id > 65535 || map.ContainsKey(id))
                                continue;
                            map[id] = Join("skill", skill.Groups[2].Value);
                        }
                        break;
                    }
                }
                _jobSkillPaths[job] = map;
            }

            return map.TryGetValue(skillId, out var path) ? path : "";
        }

        private static string Join(string root, string relative)
        {
            var value = (relative ?? "").Replace('\\', '/').Trim();
            while (value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith("/", StringComparison.Ordinal))
                value = value.TrimStart('.', '/');
            return root + "/" + value;
        }

        private static void Parse(string text, SkillMeta90 meta)
        {
            if (string.IsNullOrEmpty(text))
                return;

            var name = Regex.Match(text, @"(?im)^\s*\[\s*name\s*\]\s*\r?\n?\s*\x60([^\x60]+)\x60");
            if (name.Success)
                meta.Name = name.Groups[1].Value.Trim();

            meta.RequiredLevel = SectionInt(text, "required level", meta.RequiredLevel);
            meta.MaximumLevel = SectionInt(text, "maximum level", meta.MaximumLevel);

            var fixedSection = Regex.Match(text, @"(?im)^\s*\[\s*fixed level skill\s*\]");
            if (fixedSection.Success)
            {
                meta.FixedLevelSkill = true;
                // 真档里这个容器头后面没有数字（只能靠 [interval level] 判断节奏），
                // 老式数据可能写成 [fixed level skill]\n1，这里都兼容。
                var inline = Regex.Match(
                    text.Substring(fixedSection.Index + fixedSection.Length),
                    @"^\s*(-?\d+)");
                if (inline.Success &&
                    int.TryParse(inline.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var baseLevel) &&
                    baseLevel > 0)
                    meta.BaseLevel = baseLevel;
            }

            meta.Interval = SectionInt(text, "interval level", meta.Interval);
            meta.Increment = SectionInt(text, "add level per interval", meta.Increment);
        }

        /// <summary>读取 [tag] 段落的第一个整数（段落以行首 [ 结束）。</summary>
        private static int SectionInt(string text, string tag, int fallback)
        {
            var header = Regex.Match(text, @"(?im)^\s*\[\s*" + Regex.Escape(tag) + @"\s*\]");
            if (!header.Success)
                return fallback;

            var rest = text.Substring(header.Index + header.Length);
            var next = Regex.Match(rest, @"(?im)^\s*\[");
            var body = next.Success ? rest.Substring(0, next.Index) : rest;
            var number = Regex.Match(body, @"-?\d+");
            if (!number.Success)
                return fallback;
            return int.TryParse(number.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : fallback;
        }
    }

    internal sealed class SkillMeta90
    {
        public string Name { get; set; } = "";
        public bool FixedLevelSkill { get; set; }
        public int BaseLevel { get; set; } = 1;
        public int Interval { get; set; } = 1;
        public int Increment { get; set; } = 1;
        public int RequiredLevel { get; set; }
        public int MaximumLevel { get; set; }
    }
}
