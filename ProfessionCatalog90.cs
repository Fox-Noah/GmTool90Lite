using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace GmTool90CN
{
    internal sealed class ProfessionCatalog90
    {
        private static readonly Regex ListEntryRegex = new(
            @"(?<!\d)(\d+)\s+\x60([^\x60]+\.chr)\x60",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex GrowSectionRegex = new(
            @"(?im)^\s*\[growtype\s+(\d+)\]\s*$",
            RegexOptions.Compiled);

        private static readonly Regex AwakeningSectionRegex = new(
            @"(?im)^\s*\[awakening\s+(\d+)\]\s*$",
            RegexOptions.Compiled);

        private static readonly Regex IntegerRegex = new(@"-?\d+", RegexOptions.Compiled);

        private readonly ItemCatalog _catalog;
        private readonly object _sync = new();
        private PvfArchive _cachedArchive;
        private List<ProfessionJob90> _cachedJobs;

        public ProfessionCatalog90(ItemCatalog catalog)
        {
            _catalog = catalog;
        }

        public object Snapshot()
        {
            var jobs = ReadJobs();
            return new
            {
                success = true,
                source = "PVF character/character.lst + character/*.chr",
                encoding = "grow_type = awakening_stage << 4 | profession_branch",
                jobs,
            };
        }

        public bool IsSupported(int job, long growType, out string displayName, out string error)
        {
            displayName = "";
            error = "";
            if (job < 0 || job > 255 || growType < 0 || growType > 255)
            {
                error = $"职业编码超出范围: job={job}, grow_type={growType}";
                return false;
            }

            var jobs = ReadJobs();
            var profile = jobs.FirstOrDefault(x => x.Job == job);
            if (profile == null)
            {
                error = "当前 PVF 不支持职业 job=" + job;
                return false;
            }

            var branch = (int)growType & 0x0f;
            var awakening = ((int)growType >> 4) & 0x0f;
            var branchInfo = profile.Branches.FirstOrDefault(x => x.Branch == branch);
            if (branchInfo == null)
            {
                error = $"当前 PVF 不支持职业分支 job={job}, branch={branch}";
                return false;
            }

            var stage = branchInfo.Awakenings.FirstOrDefault(x => x.Stage == awakening);
            if (stage == null)
            {
                error = $"当前 PVF 不支持觉醒阶段 job={job}, branch={branch}, awakening={awakening}";
                return false;
            }

            displayName = awakening > 0 && stage.Name.Length > 0
                ? stage.Name
                : branchInfo.Name;
            return true;
        }

        /// <summary>
        /// 取该职业分支 / 觉醒阶段的「免费授技」清单（PVF 里自动学习、不花 SP 的技能）。
        ///
        /// 规则与服务端 profession.FreeGrants 完全一致：
        ///   初始段 [initial value] 里的 [skill] → 基础授技
        ///   [growtype N] 段里的 [skill]（N &gt;= 2）→ 该分支授技
        ///   [awakening S] 段里的 [awakening skill] → 逐级累加（1..S 全部叠加）
        /// 同一技能多次出现取最高等级。
        /// </summary>
        public IReadOnlyList<GrantSkill90> GrantsFor(int job, long growType, out string error)
        {
            error = "";
            var jobs = ReadJobs();
            var profile = jobs.FirstOrDefault(x => x.Job == job);
            if (profile == null)
            {
                error = "当前 PVF 不支持职业 job=" + job;
                return Array.Empty<GrantSkill90>();
            }

            var branch = (int)growType & 0x0f;
            var awakening = ((int)growType >> 4) & 0x0f;
            var branchInfo = profile.Branches.FirstOrDefault(x => x.Branch == branch);
            if (branchInfo == null)
            {
                error = $"当前 PVF 不支持职业分支 job={job}, branch={branch}";
                return Array.Empty<GrantSkill90>();
            }

            var stage = branchInfo.Awakenings.FirstOrDefault(x => x.Stage == awakening);
            if (stage == null)
            {
                error = $"当前 PVF 不支持觉醒阶段 job={job}, branch={branch}, awakening={awakening}";
                return Array.Empty<GrantSkill90>();
            }

            return stage.Grants ?? (IReadOnlyList<GrantSkill90>)Array.Empty<GrantSkill90>();
        }

        private List<ProfessionJob90> ReadJobs()
        {
            var archive = _catalog?.Archive;
            if (archive == null)
                throw new InvalidOperationException("PVF 尚未加载");

            lock (_sync)
            {
                if (ReferenceEquals(_cachedArchive, archive) && _cachedJobs != null)
                    return _cachedJobs;

                var listIndex = archive.Find("character/character.lst");
                if (listIndex < 0)
                    throw new InvalidOperationException("PVF 缺少 character/character.lst");

                var listText = archive.ReadText(listIndex) ?? "";
                var jobs = new List<ProfessionJob90>();
                foreach (Match match in ListEntryRegex.Matches(listText))
                {
                    if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var job))
                        continue;
                    if (job < 0 || job > 255)
                        continue;

                    var relative = match.Groups[2].Value.Replace('\\', '/').TrimStart('/');
                    var chrPath = "character/" + relative;
                    var chrIndex = archive.Find(chrPath);
                    if (chrIndex < 0)
                        continue;

                    var text = archive.ReadText(chrIndex) ?? "";
                    jobs.Add(ParseJob(job, chrPath, text));
                }

                _cachedArchive = archive;
                _cachedJobs = jobs.OrderBy(x => x.Job).ToList();
                return _cachedJobs;
            }
        }

        private static ProfessionJob90 ParseJob(int job, string chrPath, string text)
        {
            var names = ReadBacktickSection(text, "growtype name");
            var growMatches = GrowSectionRegex.Matches(text).Cast<Match>().ToArray();
            var branches = new List<ProfessionBranch90>();

            // 初始段 = 第一个 [growtype N] 之前的所有内容，里面的 [skill] 是任何分支都有的基础授技。
            var firstGrowIndex = growMatches.Length > 0 ? growMatches[0].Index : text.Length;
            var initialGrants = ParseGrantBlock(text.Substring(0, firstGrowIndex), "skill");

            // Branch zero is always the base profession. Its awakening support,
            // when present (Dark Knight / Creator in this PVF), is described by
            // [growtype 1], which the server maps to low nibble zero.
            if (growMatches.Length == 0)
            {
                branches.Add(new ProfessionBranch90
                {
                    Branch = 0,
                    Name = NameOrFallback(names, 0, "基础职业"),
                    Awakenings = new List<ProfessionAwakening90>
                    {
                        new()
                        {
                            Stage = 0,
                            Name = "未觉醒",
                            GrowType = 0,
                            Grants = initialGrants,
                        },
                    },
                });
            }
            else
            {
                for (var i = 0; i < growMatches.Length; i++)
                {
                    var match = growMatches[i];
                    if (!int.TryParse(match.Groups[1].Value, out var sectionNumber) ||
                        sectionNumber < 1 || sectionNumber > 16)
                        continue;

                    var branch = sectionNumber - 1;
                    if (branch > 0 &&
                        (branch >= names.Count ||
                         string.IsNullOrWhiteSpace(names[branch]) ||
                         (names.Count > 0 &&
                          string.Equals(
                              names[branch].Trim(),
                              names[0].Trim(),
                              StringComparison.OrdinalIgnoreCase))))
                        continue;

                    var segmentStart = match.Index + match.Length;
                    var segmentEnd = i + 1 < growMatches.Length
                        ? growMatches[i + 1].Index
                        : text.Length;
                    var segment = text.Substring(segmentStart, segmentEnd - segmentStart);

                    var awakeningNames = ReadBacktickSection(segment, "awakening name");
                    var awakeningMatches = AwakeningSectionRegex.Matches(segment).Cast<Match>().ToArray();
                    var supportedStages = awakeningMatches
                        .Select(x => int.TryParse(x.Groups[1].Value, out var n) ? n : -1)
                        .Where(x => x >= 1 && x <= 15)
                        .Distinct()
                        .OrderBy(x => x)
                        .ToArray();

                    // 分支授技：[growtype N] 段里第一个 [awakening S] 之前的 [skill]。
                    // 服务端只在 N >= 2 时采纳（[growtype 1] 是基础职业段，不是转职分支）。
                    var growEnd = awakeningMatches.Length > 0 ? awakeningMatches[0].Index : segment.Length;
                    var growGrants = sectionNumber >= 2
                        ? ParseGrantBlock(segment.Substring(0, growEnd), "skill")
                        : new List<GrantSkill90>();

                    var cumulative = MergeGrants(initialGrants, growGrants);
                    var awakenings = new List<ProfessionAwakening90>
                    {
                        new()
                        {
                            Stage = 0,
                            Name = "未觉醒",
                            GrowType = branch,
                            Grants = cumulative,
                        },
                    };

                    foreach (var stage in supportedStages)
                    {
                        var matchIndex = Array.FindIndex(awakeningMatches, x =>
                            int.TryParse(x.Groups[1].Value, out var n) && n == stage);
                        var stageMatch = awakeningMatches[matchIndex];
                        var stageEnd = matchIndex + 1 < awakeningMatches.Length
                            ? awakeningMatches[matchIndex + 1].Index
                            : segment.Length;
                        var stageGrants = ParseGrantBlock(
                            segment.Substring(stageMatch.Index, stageEnd - stageMatch.Index),
                            "awakening skill");
                        cumulative = MergeGrants(cumulative, stageGrants);

                        awakenings.Add(new ProfessionAwakening90
                        {
                            Stage = stage,
                            Name = NameOrFallback(
                                awakeningNames,
                                stage - 1,
                                stage == 1 ? "一觉" : stage == 2 ? "二觉" : $"觉醒{stage}"),
                            GrowType = (stage << 4) | branch,
                            Grants = cumulative,
                        });
                    }

                    branches.Add(new ProfessionBranch90
                    {
                        Branch = branch,
                        Name = NameOrFallback(names, branch, branch == 0 ? "基础职业" : $"转职{branch}"),
                        Awakenings = awakenings,
                    });
                }
            }

            if (!branches.Any(x => x.Branch == 0))
            {
                branches.Insert(0, new ProfessionBranch90
                {
                    Branch = 0,
                    Name = NameOrFallback(names, 0, "基础职业"),
                    Awakenings = new List<ProfessionAwakening90>
                    {
                        new() { Stage = 0, Name = "未觉醒", GrowType = 0, Grants = initialGrants },
                    },
                });
            }

            return new ProfessionJob90
            {
                Job = job,
                Name = NameOrFallback(names, 0, "Job " + job),
                PvfPath = chrPath,
                Branches = branches
                    .GroupBy(x => x.Branch)
                    .Select(x => x.First())
                    .OrderBy(x => x.Branch)
                    .ToList(),
            };
        }

        /// <summary>
        /// 解析一个授技块，例如
        ///   [skill] 179 7 174 1 169 1 [/skill]
        ///   [awakening skill] 90 1 85 1 [/awakening skill]
        /// 取块内所有整数按「ID 等级」成对读取，同一 ID 取最高等级。
        /// </summary>
        private static List<GrantSkill90> ParseGrantBlock(string text, string tag)
        {
            var result = new Dictionary<int, int>();
            if (string.IsNullOrEmpty(text))
                return new List<GrantSkill90>();

            var open = Regex.Match(
                text,
                @"(?im)^\s*\[\s*" + Regex.Escape(tag) + @"\s*\]");
            if (!open.Success)
                return new List<GrantSkill90>();

            var rest = text.Substring(open.Index + open.Length);
            var close = Regex.Match(
                rest,
                @"(?im)^\s*\[\s*/\s*" + Regex.Escape(tag) + @"\s*\]");
            var body = close.Success ? rest.Substring(0, close.Index) : rest;

            var numbers = IntegerRegex.Matches(body);
            for (var i = 0; i + 1 < numbers.Count; i += 2)
            {
                if (!int.TryParse(numbers[i].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var skillId))
                    continue;
                if (!int.TryParse(numbers[i + 1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level))
                    continue;
                if (skillId <= 0 || skillId > 65535 || level <= 0)
                    continue;
                if (!result.TryGetValue(skillId, out var current) || level > current)
                    result[skillId] = level;
            }

            return result
                .OrderBy(x => x.Key)
                .Select(x => new GrantSkill90 { SkillId = x.Key, Level = x.Value })
                .ToList();
        }

        /// <summary>按「同技能取最高等级」合并若干授技清单。</summary>
        private static List<GrantSkill90> MergeGrants(params List<GrantSkill90>[] lists)
        {
            var merged = new Dictionary<int, int>();
            foreach (var list in lists)
            {
                if (list == null)
                    continue;
                foreach (var grant in list)
                {
                    if (!merged.TryGetValue(grant.SkillId, out var current) || grant.Level > current)
                        merged[grant.SkillId] = grant.Level;
                }
            }
            return merged
                .OrderBy(x => x.Key)
                .Select(x => new GrantSkill90 { SkillId = x.Key, Level = x.Value })
                .ToList();
        }

        private static List<string> ReadBacktickSection(string text, string tag)
        {
            var lines = (text ?? "").Replace("\r", "").Split('\n');
            var marker = "[" + tag + "]";
            for (var i = 0; i < lines.Length; i++)
            {
                if (!string.Equals(lines[i].Trim(), marker, StringComparison.OrdinalIgnoreCase))
                    continue;

                var result = new List<string>();
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var line = lines[j].Trim();
                    if (line.StartsWith("[", StringComparison.Ordinal))
                        break;
                    foreach (Match m in Regex.Matches(line, @"\x60([^\x60]+)\x60"))
                    {
                        var value = m.Groups[1].Value.Trim();
                        if (value.Length > 0 && !value.StartsWith("//", StringComparison.Ordinal))
                            result.Add(value);
                    }
                }
                return result;
            }
            return new List<string>();
        }

        private static string NameOrFallback(IReadOnlyList<string> names, int index, string fallback)
        {
            if (index >= 0 && index < names.Count && !string.IsNullOrWhiteSpace(names[index]))
                return names[index].Trim();
            return fallback;
        }
    }

    internal sealed class ProfessionJob90
    {
        public int Job { get; set; }
        public string Name { get; set; } = "";
        public string PvfPath { get; set; } = "";
        public List<ProfessionBranch90> Branches { get; set; } = new();
    }

    internal sealed class ProfessionBranch90
    {
        public int Branch { get; set; }
        public string Name { get; set; } = "";
        public List<ProfessionAwakening90> Awakenings { get; set; } = new();
    }

    internal sealed class ProfessionAwakening90
    {
        public int Stage { get; set; }
        public string Name { get; set; } = "";
        public int GrowType { get; set; }

        /// <summary>
        /// 该阶段累计的免费授技（初始 + 分支 + 一觉..本阶段），与
        /// go-server profession.FreeGrants 的输出一一对应。
        /// </summary>
        public List<GrantSkill90> Grants { get; set; } = new();
    }

    /// <summary>PVF .chr 里的一条免费授技：技能 ID + 授予等级。</summary>
    public sealed class GrantSkill90
    {
        public int SkillId { get; set; }
        public int Level { get; set; }
    }
}
