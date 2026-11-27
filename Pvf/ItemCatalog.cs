using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GmTool90CN
{
    /// <summary>物品/装备在 PVF 中的解析结果。</summary>
    public sealed class ItemInfo
    {
        public long Id;
        public string Kind = "";        // equipment | stackable
        public string PvfPath = "";
        public string Name = "";
        public string IconPath = "";     // [icon] IMG path, e.g. Item/IconStackable.img
        public int IconIndex = -1;       // [icon] frame index
        public int Rarity;
        public int Grade;
        public int Durability;
        public int MinimumLevel;
        public int StackLimit;
        public string TypeLabel = "";   // [coat] / [flag gem] / [weapon] ...
        /// <summary>二级分类键（武器子类 katana/beamsword…，来自名称索引的 Sub 列）；无则为空。
        /// 只用于列表展示与筛选项回显，不参与 PVF 解析。</summary>
        public string Sub = "";
        public string AttachType = "";  // [trade] / [account] ...
        public string Description = "";       // 主描述：装备 [basic explain] / 堆叠 [explain]
        public string DetailDescription = ""; // [detail explain] 详细说明（装备才有）
        public string FlavorText = "";        // [flavor text] 风味文字，游戏里是斜体单独一行
        public string UsableJob = "";         // [usable job] 归一化后：全职业 / N 个职业
        public int PhysicalAttack;
        public int AddPhysicalAttack;
        public int MagicalAttack;
        public int AddMagicalAttack;
        public int SeparateAttack;
        public int AddSeparateAttack;
        public int PhysicalDefense;
        public int AddPhysicalDefense;
        public int MagicalDefense;
        public int AddMagicalDefense;
        public int Strength;
        public int Intelligence;
        public int Vitality;
        public int Spirit;
        public int HpMax;
        public int MpMax;
        public int AttackSpeed;
        public int CastSpeed;
        public int MoveSpeed;
        public int HitRecovery;
        public int PhysicalCritical;
        public int AddPhysicalCritical;
        public int MagicalCritical;
        public int AddMagicalCritical;
        public int FireResistance;
        public int WaterResistance;
        public int LightResistance;
        public int DarkResistance;
        public int AntiEvil;
        public int AddAntiEvil;
        public int Weight;                    // [weight] 单位克（1400 → 1.4kg）
        public int Price;                     // [price]
        public int Value;                     // [value]
        public int CoolTime;                  // [cool time] 毫秒
        public int PartSetIndex;              // [part set index] 套装索引，0=无
        public int SubType;                   // [sub type]
        public List<BoosterEntry> BoosterItems = new List<BoosterEntry>(); // 礼盒内容（[booster info]）
        public List<ItemEffectEntry> Effects = new List<ItemEffectEntry>();
        public bool Resolved;           // 是否在 PVF 中找到并解析成功

        public bool IsEquipment => string.Equals(Kind, "equipment", StringComparison.Ordinal);

        /// <summary>
        /// 按游戏 tooltip 的顺序组装属性行。全 0 的行直接不输出，
        /// 免得一堆「物理攻击力 0」把界面撑满。suffix 目前只有 "%"。
        /// </summary>
        public List<object> BuildStats()
        {
            var list = new List<object>();
            void Row(string label, int value, int add, string suffix)
            {
                if (value == 0 && add == 0)
                    return;
                list.Add(new { label, value, add, suffix });
            }
            Row("物理攻击力", PhysicalAttack, AddPhysicalAttack, "");
            Row("魔法攻击力", MagicalAttack, AddMagicalAttack, "");
            Row("独立攻击力", SeparateAttack, AddSeparateAttack, "");
            Row("物理防御力", PhysicalDefense, AddPhysicalDefense, "");
            Row("魔法防御力", MagicalDefense, AddMagicalDefense, "");
            Row("力量", Strength, 0, "");
            Row("智力", Intelligence, 0, "");
            Row("体力", Vitality, 0, "");
            Row("精神", Spirit, 0, "");
            Row("HP MAX", HpMax, 0, "");
            Row("MP MAX", MpMax, 0, "");
            /* 攻速/施放的原值是 **0.1% 单位**，÷10 才是百分比。
               实测各武器子类（同一子类内取值完全一致，说明这是武器类固有属性）：
                 光剑/魔杖/匕首/手套 100→+10%  太刀/镰刀 80→+8%  扫把 60→+6%  弩 20→+2%
                 钝器 -30→-3%  长矛 -50→-5%  战斧 -80→-8%  巨剑 -90→-9%  法杖 -100→-10%
               与 DNF 武器速度表逐一吻合；若按原值当百分比，光剑就成了 +100%（荒谬）。
               ⚠️ 别把这条规律套到别的字段上，同一份 PVF 里各字段单位并不统一：
                 weight 是**克**（2500→2.5kg，走 weightText 的 ÷1000）、
                 `physical critical hit` 是**普通百分比**（匕首 10→+10%）、
                 硬直是**平铺数值**（8/20/30/150，无后缀）。 */
            void RowTenth(string label, int raw)
            {
                if (raw == 0)
                    return;
                list.Add(new { label, value = raw / 10.0, add = 0, suffix = "%" });
            }
            RowTenth("攻击速度", AttackSpeed);
            RowTenth("施放速度", CastSpeed);
            RowTenth("移动速度", MoveSpeed);
            Row("硬直", HitRecovery, 0, "");
            Row("物理暴击", PhysicalCritical, AddPhysicalCritical, "%");
            Row("魔法暴击", MagicalCritical, AddMagicalCritical, "%");
            Row("火属性抗性", FireResistance, 0, "");
            Row("冰属性抗性", WaterResistance, 0, "");
            Row("光属性抗性", LightResistance, 0, "");
            Row("暗属性抗性", DarkResistance, 0, "");
            Row("抗魔值", AntiEvil, AddAntiEvil, "");
            return list;
        }

        public object ToJson()
        {
            return new
            {
                item_id = Id,
                kind = Kind,
                kind_label = IsEquipment ? "装备" : "堆叠",
                pvf_path = PvfPath,
                name = Name,
                icon_path = IconPath,
                icon_index = IconIndex,
                icon_url = IconIndex >= 0 && IconPath.Length > 0 ? ("/api/items/" + Id + "/icon") : null,
                rarity = Rarity,
                grade = Grade,
                durability = Durability,
                minimum_level = MinimumLevel,
                stack_limit = StackLimit,
                type_label = TypeLabel,
                attach_type = AttachType,
                description = Description,
                detail_description = DetailDescription,
                flavor_text = FlavorText,
                usable_job = UsableJob,
                sub_type = SubType,
                weight = Weight,
                price = Price,
                value = Value,
                cool_time = CoolTime,
                part_set_index = PartSetIndex,
                stats = BuildStats(),
                effects = Effects.ConvertAll(e => (object)new
                {
                    label = e.Label,
                    value = e.Value,
                    condition = e.Condition,
                }),
                booster_items = BoosterItems.ConvertAll(b => (object)new
                {
                    item_id = b.ItemId,
                    name = b.Name,
                    min_count = b.MinCount,
                    max_count = b.MaxCount,
                }),
                resolved = Resolved,
            };
        }
    }

    public sealed class ItemEffectEntry
    {
        public string Label = "";
        public string Value = "";
        public string Condition = "";
    }

    /// <summary>名称索引条目：名称 + 类型标签 + 品级（供搜索按类型/品级过滤，避免逐条读 PVF）。</summary>
    public sealed class NameEntry
    {
        public string Name;
        public string Type = "";    // [weapon] / [coat] / [etc] / [material] ...
        public int Rarity;          // 1普通 2高级 3稀有 4神器 5史诗 6传说；0=未标注
        public string Kind = "";    // equipment | stackable
        public int MinLevel;        // [minimum level]，0=未标注
        public string Sub = "";     // 武器子类目录名（katana / beamsword / ...），非武器为空
        public string Jobs = "";    // [usable job] 归一化后的职业键（| 分隔，小写）；空 = 全职业/未标注
    }

    /// <summary>礼盒（[booster info]）里的一项内容物。同一物品可能按不同数量出现，所以数量是个区间。</summary>
    public sealed class BoosterEntry
    {
        public long ItemId;
        public string Name = "";
        public int MinCount;
        public int MaxCount;
    }

    /// <summary>
    /// 物品目录：equipment/equipment.lst + stackable/stackable.lst 提供
    /// item_id → PVF 路径 的权威映射；名称/稀有度等按需读取单个 .equ / .stk 得到。
    /// 名称全量索引（用于按名搜索）可选构建，并缓存到 cache\item_names_v3.tsv
    /// （含 类型 / 品级 / 最低等级 / 二级分类键，共 7 列）。
    /// </summary>
    public sealed class ItemCatalog
    {
        private const string EquipmentList = "equipment/equipment.lst";
        private const string StackableList = "stackable/stackable.lst";
        private const string QuestList = "n_quest/quest.lst";
        private const string AppendageList = "appendage/appendage.lst";
        // .lst 里的路径都是相对各自根目录。
        private const string EquipmentPrefix = "equipment/";
        private const string StackablePrefix = "stackable/";
        private const string QuestPrefix = "n_quest/";
        private const string AppendagePrefix = "appendage/";

        private static readonly Regex LstPair = new(@"(\d+)\s+`([^`]+)`", RegexOptions.Compiled);
        private static readonly Regex NameSection = new(@"\[name\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex QuestGradeSection = new(@"\[grade\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex QuestJobChangeSection = new(@"\[job change quest\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex QuestLevelSection = new(@"\[level\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex QuestTypeSection = new(@"\[type\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RaritySection = new(@"\[rarity\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex GradeSection = new(@"\[grade\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DurabilitySection = new(@"\[durability\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex MinLevelSection = new(@"\[minimum level\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StackLimitSection = new(@"\[stack limit\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex EquipTypeSection = new(@"\[equipment type\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StackTypeSection = new(@"\[stackable type\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AttachTypeSection = new(@"\[attach type\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // Item icons are authoritative PVF references: [icon] `Item/...img` <frame>.
        // Keep field image separate; inventory/library UI uses [icon].
        private static readonly Regex IconSection = new(@"\[icon\]\s*`([^`]*)`\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // [basic explain] 是物品描述词条（90CN PVF 实测字段名）。
        // 值里常见两字符转义 \n，由 CleanDescription 还原成真换行。
        private static readonly Regex BasicExplainSection = new(@"\[basic explain\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // ---------------- 描述类字段（2026-09-14 实测） ----------------
        // 装备与堆叠用的字段名**不一样**：
        //   装备 → [basic explain] 主描述 + [detail explain] 详述
        //   堆叠 → [explain] 主描述        ← 实测 100 件堆叠里 0 件用 basic explain
        // 两者都可能带 [flavor text]（风味文字，游戏里是斜体单独一行，不该混进描述）。
        // 注意 `\[explain\]` 匹配不到 `[basic explain]` / `[detail explain]`——方括号必须紧跟字段名。
        private static readonly Regex ExplainSection = new(@"\[explain\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DetailExplainSection = new(@"\[detail explain\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex FlavorTextSection = new(@"\[flavor text\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // [usable job] 是 `[all]` 或一串 `` `[swordman]` `[fighter]` ... ``，先整段截出来再数职业。
        private static readonly Regex UsableJobSection = new(@"\[usable job\]\s*([\s\S]*?)\[/usable job\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex JobToken = new(@"`\[([^\]]+)\]`", RegexOptions.Compiled);

        // ---------------- 数值字段 ----------------
        // 同样靠「方括号紧跟字段名」避免误伤：[physical attack] 匹配不到 [add physical attack]，
        // [price] 匹配不到 [repair price]，[value] 匹配不到 [add value]。
        // 带 add 前缀的是「附加值」（强化/增幅带来的增量），可以是负数。
        // 双列字段（如 [equipment physical defense] 的 `804 768`）取第一列。
        private static readonly Regex PhysicalAttackSection = new(@"\[physical attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddPhysicalAttackSection = new(@"\[add physical attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex MagicalAttackSection = new(@"\[magical attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddMagicalAttackSection = new(@"\[add magical attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PhysicalDefenseSection = new(@"\[equipment physical defense\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddPhysicalDefenseSection = new(@"\[add equipment physical defense\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex MagicalDefenseSection = new(@"\[magical defense\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddMagicalDefenseSection = new(@"\[add magical defense\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AttackSpeedSection = new(@"\[attack speed\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CastSpeedSection = new(@"\[cast speed\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HitRecoverySection = new(@"\[hit recovery\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PhysicalCriticalSection = new(@"\[physical critical hit\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AntiEvilSection = new(@"\[anti evil\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddAntiEvilSection = new(@"\[add anti evil\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex WeightSection = new(@"\[weight\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PriceSection = new(@"\[price\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ValueSection = new(@"\[value\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CoolTimeSection = new(@"\[cool time\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PartSetIndexSection = new(@"\[part set index\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SubTypeSection = new(@"\[sub type\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex EquipmentPhysicalAttackSection = new(@"\[equipment physical attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddEquipmentPhysicalAttackSection = new(@"\[add equipment physical attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex EquipmentMagicalAttackSection = new(@"\[equipment magical attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddEquipmentMagicalAttackSection = new(@"\[add equipment magical attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SeparateAttackSection = new(@"\[separate attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddSeparateAttackSection = new(@"\[add separate attack\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StrengthSection = new(@"\[strength\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex IntelligenceSection = new(@"\[intelligence\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex VitalitySection = new(@"\[vitality\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SpiritSection = new(@"\[spirit\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HpMaxSection = new(@"\[hp max\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex MpMaxSection = new(@"\[mp max\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex MoveSpeedSection = new(@"\[move speed\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddPhysicalCriticalSection = new(@"\[add physical critical hit\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex MagicalCriticalSection = new(@"\[magical critical hit\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddMagicalCriticalSection = new(@"\[add magical critical hit\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex FireResistanceSection = new(@"\[fire resistance\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex WaterResistanceSection = new(@"\[water resistance\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LightResistanceSection = new(@"\[light resistance\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DarkResistanceSection = new(@"\[dark resistance\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // ---------------- 物品效果 ----------------
        private static readonly Regex ElementalPropertySection = new(@"\[elemental property\]([\s\S]*?)\[/elemental property\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SkillLevelupSection = new(@"\[skill levelup\]([\s\S]*?)\[/skill levelup\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SkillLevelupEntry = new(@"`\[([^\]]+)\]`\s+(\d+)\s+(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SkillDataUpSection = new(@"\[skill data up\]([\s\S]*?)\[/skill data up\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SkillDataUpEntry = new(@"`\[([^\]]+)\]`\s+(\d+)\s+`\[([^\]]+)\]`\s+`\[([^\]]+)\]`\s+(-?\d+)\s+`([^`]*)`\s+(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex HpRecoverySection = new(@"\[hp recovery\]\s*`([^`]*)`\s+(-?\d+)\s+(-?\d+)\s+`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex MpRecoverySection = new(@"\[mp recovery\]\s*`([^`]*)`\s+(-?\d+)\s+(-?\d+)\s+`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StatusRecoverySection = new(@"\[(active|except) status recovery\]\s*`([^`]*)`\s+(-?\d+)\s+`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StatChangeSection = new(@"\[stat change\]([\s\S]*?)\[/stat change\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StatChangeEntry = new(@"`([^`]*)`\s+(-?\d+)\s+`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StatChangeDurationSection = new(@"\[stat change duration\]\s*(-?\d+)\s+`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ConditionalEffectBlock = new(@"\[if\]([\s\S]*?)\[/if\]\s*\[then\]([\s\S]*?)\[/then\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AddAbsoluteDamageEffect = new(@"\[add absolute damage\]\s*`([^`]*)`\s+`([^`]*)`\s+(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex UniqueIncreaseDamageEffect = new(@"\[unique increase damage\]\s*(-?\d+)\s+`([^`]*)`\s+(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex UniqueIncreaseCriticalDamageEffect = new(@"\[unique increase critical damage\]\s*(-?\d+)\s+`([^`]*)`\s+(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ElementalWeaponEffect = new(@"\[elemental weapon\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex EffectProbabilitySection = new(@"\[probability\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex EffectDurationSection = new(@"\[equipment duration\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex EffectCooldownSection = new(@"\[cooltime\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex EffectTimeSection = new(@"\[time\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex EffectElementSection = new(@"\[element\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex EffectStatConditionSection = new(@"\[stat change\]\s*`([^`]*)`\s*`([^`]*)`\s*`([^`]*)`\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex StatByConditionEffect = new(@"\[stat by condition\]\s*`([^`]*)`\s*`([^`]*)`\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AppendageEffect = new(@"\[appendage\]\s*(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SpecifiedRemainSkillCooldownSection = new(@"\[specified remain skill cooltime change\]([\s\S]*?)\[/specified remain skill cooltime change\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TargetCaseSection = new(@"\[target case\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LevelConditionSection = new(@"\[level condition\]\s*`([^`]*)`\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CooldownConditionSection = new(@"\[cooltime condition\]\s*`([^`]*)`\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ChangeValueSection = new(@"\[change value\]\s*`([^`]*)`\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ThornEffect = new(@"\[thorn\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AppendageTypeSection = new(@"\[type\]\s*`([^`]*)`", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AppendageDurationSection = new(@"\[duration\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AppendageMaxOverlapSection = new(@"\[max overlap\]\s*(-?\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AppendageStringDataSection = new(@"\[string data\]([\s\S]*?)\[/string data\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AppendageFloatDataSection = new(@"\[float data\]([\s\S]*?)\[/float data\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex BacktickToken = new(@"`([^`]*)`", RegexOptions.Compiled);

        // ---------------- 礼盒内容 ----------------
        // [booster info] … [/booster info]，中间是若干 `数量 item_id 权重` 三元组。
        private static readonly Regex BoosterSection = new(@"\[booster info\]([\s\S]*?)\[/booster info\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex BoosterTriple = new(@"(\d+)\s+(\d+)\s+(\d+)", RegexOptions.Compiled);
        // 武器子类**只存在于 PVF 路径里**（[equipment type] 只到 [weapon]，光剑/太刀/巨剑的区别在目录名）：
        //   equipment/character/swordman/weapon/katana/kat_damaged.equ → katana
        private static readonly Regex WeaponDir = new(@"/weapon/([^/]+)/", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly object _lock = new();
        private PvfArchive _archive;
        private string _archivePath = "";
        private string _loadError;
        private long _nextSourceFreshnessCheckAt;

        private readonly Dictionary<long, string> _equipmentPaths = new();
        private readonly Dictionary<long, string> _stackablePaths = new();
        private readonly Dictionary<long, string> _questPaths = new();
        private readonly Dictionary<long, string> _questNames = new();
        private readonly Dictionary<long, string> _questCategories = new();
        private readonly Dictionary<long, int> _questMinLevels = new();
        private readonly Dictionary<long, string> _appendagePaths = new();
        private Dictionary<long, NameEntry> _names = new();

        // 名称索引构建状态
        private volatile bool _building;
        private volatile int _buildDone;
        private volatile int _buildTotal;
        private volatile string _buildError;
        private volatile string _buildPersistedPath;

        // 二级分类清单（一级分类 → 真实存在的二级键 + 件数），建好名称索引后算一次即缓存
        private readonly object _facetLock = new();
        private Dictionary<string, List<KeyValuePair<string, int>>> _facets;

        public bool Ready { get; private set; }
        public string LoadError => _loadError;
        public string PvfPath => _archivePath;

        /// <summary>已经打开的 PVF 归档（供经验表等其他读取方复用，避免重复读取 100MB 文件）。</summary>
        public PvfArchive Archive => _archive;
        public int EquipmentCount => _equipmentPaths.Count;
        public int StackableCount => _stackablePaths.Count;
        public int NameCount => _names.Count;
        public bool NameIndexReady { get; private set; }
        public bool NameIndexBuilding => _building;
        public int NameIndexDone => _buildDone;
        public int NameIndexTotal => _buildTotal;

        private static string CacheDir => Path.Combine(AppContext.BaseDirectory, "cache");
        // v3：每行 id \t 名称 \t 类型标签 \t 品级 \t kind \t 最低等级 \t 武器子类
        // v1(item_names.tsv) / v2(item_names_v2.tsv) 都不再读取 —— v3 多出的两列是
        // 道具库「等级区间」和「二级类型（光剑/太刀…）」筛选的依据，必须建索引时就算好。
        private static string CacheFile => Path.Combine(CacheDir, "item_names_v3.tsv");

        /// <summary>指向 PVF 并解析物品与任务 .lst。path 为空或解析失败时 Ready=false。</summary>
        public void EnsureLoaded(string pvfPath)
        {
            lock (_lock)
            {
                if (Ready &&
                    string.Equals(_archivePath, pvfPath, StringComparison.OrdinalIgnoreCase) &&
                    _archive != null)
                {
                    var now = Environment.TickCount64;
                    if (now < _nextSourceFreshnessCheckAt)
                        return;
                    _nextSourceFreshnessCheckAt = now + 1000;
                    if (_archive.IsSourceCurrent())
                        return;
                    Console.WriteLine("[ItemCatalog] Script.pvf changed on disk; reloading the live PVF archive.");
                }

                Ready = false;
                _loadError = null;
                _equipmentPaths.Clear();
                _stackablePaths.Clear();
                _questPaths.Clear();
                _questNames.Clear();
                _questCategories.Clear();
                _questMinLevels.Clear();
                _appendagePaths.Clear();
                if (_names.Count > 0)
                    _names = new Dictionary<long, NameEntry>();
                NameIndexReady = false;
                _archive = null;
                _nextSourceFreshnessCheckAt = Environment.TickCount64 + 1000;

                if (string.IsNullOrWhiteSpace(pvfPath))
                {
                    _loadError = "未设置 PVF 路径";
                    return;
                }
                if (!File.Exists(pvfPath))
                {
                    _loadError = "找不到 Script.pvf: " + pvfPath;
                    return;
                }

                try
                {
                    _archive = PvfArchive.Open(pvfPath);
                    _archivePath = pvfPath;
                    LoadList(EquipmentList, _equipmentPaths, EquipmentPrefix);
                    LoadList(StackableList, _stackablePaths, StackablePrefix);
                    LoadList(QuestList, _questPaths, QuestPrefix);
                    LoadList(AppendageList, _appendagePaths, AppendagePrefix);
                    Ready = _equipmentPaths.Count > 0 || _stackablePaths.Count > 0;
                    if (!Ready)
                        _loadError = "PVF 中未找到 equipment.lst / stackable.lst";
                    LoadNameCache(pvfPath);
                }
                catch (Exception ex)
                {
                    Ready = false;
                    _loadError = "PVF 解析失败: " + ex.GetBaseException().Message;
                }
            }
        }

        private void LoadList(string listPath, Dictionary<long, string> target, string folderPrefix)
        {
            var idx = _archive.Find(listPath);
            if (idx < 0)
                return;
            var text = _archive.ReadText(idx);
            foreach (Match m in LstPair.Matches(text))
            {
                if (!long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                    continue;
                var path = PvfArchive.NormalizePath(m.Groups[2].Value);
                if (path.Length == 0)
                    continue;
                if (!path.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
                    path = folderPrefix + path;
                target[id] = path;
            }
        }

        // ---------------- 名称缓存 ----------------

        private void LoadNameCache(string pvfPath)
        {
            try
            {
                if (!File.Exists(CacheFile))
                    return;
                var header = File.ReadLines(CacheFile).FirstOrDefault();
                if (!NameCacheMatchesPvf(header, pvfPath))
                    return;

                var map = new Dictionary<long, NameEntry>();
                foreach (var line in File.ReadLines(CacheFile).Skip(1))
                {
                    if (line.Length == 0)
                        continue;
                    var parts = line.Split('\t');
                    if (parts.Length < 2)
                        continue;
                    if (!long.TryParse(parts[0], out var id) || id <= 0)
                        continue;
                    var entry = new NameEntry { Name = parts[1] };
                    if (parts.Length >= 3)
                        entry.Type = parts[2];
                    if (parts.Length >= 4 && int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rar))
                        entry.Rarity = rar;
                    if (parts.Length >= 5)
                        entry.Kind = parts[4];
                    if (parts.Length >= 6 && int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minLv))
                        entry.MinLevel = minLv;
                    if (parts.Length >= 7)
                        entry.Sub = parts[6];
                    if (parts.Length >= 8)
                        entry.Jobs = parts[7];
                    map[id] = entry;
                }
                if (map.Count > 0 && !SubColumnMissing(map))
                {
                    _names = map;
                    _facets = null;   // 索引换了，二级分类缓存必须作废
                    NameIndexReady = true;
                    _buildDone = map.Count;
                    _buildTotal = map.Count;
                }
                else if (map.Count > 0)
                {
                    // 缓存列缺失 → 不采用，落到重建分支（重建完会覆盖它）
                    Console.WriteLine("[ItemCatalog] 名称缓存缺少 weapon_sub 列，丢弃并重建：" + CacheFile);
                }
            }
            catch
            {
                // 缓存读取失败不影响主流程
            }
        }

        private static bool NameCacheMatchesPvf(string header, string pvfPath)
        {
            if (string.IsNullOrWhiteSpace(header) || string.IsNullOrWhiteSpace(pvfPath))
                return false;

            const string hashPrefix = "#pvf5:sha256=";
            if (header.StartsWith(hashPrefix, StringComparison.Ordinal))
            {
                var expected = header[hashPrefix.Length..].Trim();
                if (expected.Length != 64)
                    return false;
                return string.Equals(expected, ComputePvfSha256(pvfPath), StringComparison.OrdinalIgnoreCase);
            }

            const string pathPrefix = "#pvf3:";
            return header.StartsWith(pathPrefix, StringComparison.Ordinal) &&
                string.Equals(header[pathPrefix.Length..].Trim(), pvfPath, StringComparison.OrdinalIgnoreCase);
        }

        private static string ComputePvfSha256(string pvfPath)
        {
            using var stream = new FileStream(pvfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        /// <summary>
        /// 缓存完整性校验：`#pvf3:` / `#pvf4:` 头部与列数都正确，但 weapon_sub **整列为空** —— 这是历史上
        /// `WeaponSubDir` 误用 `PvfEntry.Name`（只拿到文件名，匹配不到 `/weapon/&lt;子类&gt;/`）
        /// 那一版产出的缓存。它和好缓存**长得一模一样**（同头部、同列数、同行数），
        /// 所以会被静默接受，后果是武器二级筛选（光剑 / 太刀 …）**全部返回 0 结果且没有任何报错**
        /// —— 用户 2026-09-15 报的「二级筛选光剑、太刀等没有生效，筛选后没有结果」就是它。
        /// 判据：有 `[weapon]` 行，却一条非空 Sub 都没有 → 判定缓存失效，强制重建。
        /// </summary>
        private static bool SubColumnMissing(Dictionary<long, NameEntry> map)
        {
            var weapons = 0;
            foreach (var pair in map)
            {
                var entry = pair.Value;
                if (entry == null || !string.Equals(entry.Type, "[weapon]", StringComparison.Ordinal))
                    continue;
                weapons++;
                if (!string.IsNullOrEmpty(entry.Sub))
                    return false;   // 只要有一条带子类，就说明这一列是好的
            }
            return weapons > 0;      // 没有武器行 → 不判失效，避免无谓重建
        }

        /// <summary>按 id → 名称（未构建索引时返回 null）。</summary>
        public string ResolveNameFast(long id)
        {
            return _names.TryGetValue(id, out var entry) ? entry?.Name : null;
        }

        /// <summary>按 id → 品级；未知返回 -1。当前 90CN PVF 使用 0..6。</summary>
        public int ResolveRarityFast(long id)
        {
            return _names.TryGetValue(id, out var entry) && entry != null ? entry.Rarity : -1;
        }

        /// <summary>按 id → PVF 类型标签；未知返回空串。</summary>
        public string ResolveTypeFast(long id)
        {
            return _names.TryGetValue(id, out var entry) && entry != null ? entry.Type ?? "" : "";
        }

        /// <summary>
        /// 名称索引里出现过的职业键 + 计数（供「初始职业」下拉框）。
        /// 只统计 [usable job] 里有明确职业清单的条目；全职业条目不参与。
        /// </summary>
        public List<(string Key, int Count)> GetJobFacets()
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var pair in _names)
            {
                var entry = pair.Value;
                if (entry == null || entry.Jobs.Length == 0)
                    continue;
                foreach (var key in entry.Jobs.Split('|'))
                {
                    if (key.Length == 0) continue;
                    counts[key] = counts.TryGetValue(key, out var current) ? current + 1 : 1;
                }
            }
            return counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => (p.Key, p.Value)).ToList();
        }

        public IReadOnlyList<long> GetQuestIds()
        {
            lock (_lock)
                return _questPaths.Keys.OrderBy(x => x).ToArray();
        }

        /// <summary>
        /// 任务列表只认 n_quest/quest.lst。存在时按需读取对应 QST 的 [name] / [grade] /
        /// [job change quest] / [level]，并缓存名称、中文分类与最低可接取等级。
        /// </summary>
        public bool TryResolveQuest(long id, out string name, out string category, out int minimumLevel)
        {
            name = "";
            category = "";
            minimumLevel = 1;
            lock (_lock)
            {
                if (_archive == null || !_questPaths.TryGetValue(id, out var path))
                    return false;
                if (_questNames.TryGetValue(id, out var cachedName) &&
                    _questCategories.TryGetValue(id, out var cachedCategory) &&
                    _questMinLevels.TryGetValue(id, out var cachedMinLevel))
                {
                    name = cachedName;
                    category = cachedCategory;
                    minimumLevel = cachedMinLevel;
                    return true;
                }

                try
                {
                    var idx = _archive.Find(path);
                    if (idx >= 0)
                    {
                        var text = _archive.ReadText(idx);
                        var match = NameSection.Match(text);
                        if (match.Success)
                            name = match.Groups[1].Value.Trim();
                        category = ResolveQuestCategory(text);
                        var levelMatch = QuestLevelSection.Match(text);
                        if (levelMatch.Success &&
                            int.TryParse(levelMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLevel) &&
                            parsedLevel > 0)
                            minimumLevel = parsedLevel;
                    }
                }
                catch
                {
                    // quest.lst 是是否展示的权威白名单；单个 QST 解析失败时仍保留该任务。
                }

                if (string.IsNullOrWhiteSpace(name))
                    name = "任务 " + id.ToString(CultureInfo.InvariantCulture);
                if (string.IsNullOrWhiteSpace(category))
                    category = "其他";
                _questNames[id] = name;
                _questCategories[id] = category;
                _questMinLevels[id] = minimumLevel;
                return true;
            }
        }

        public bool TryResolveQuestMutation(
            long id,
            out string pvfPath,
            out string questType,
            out string stateGroup,
            out bool supported,
            out string reason)
        {
            pvfPath = "";
            questType = "";
            stateGroup = "";
            supported = false;
            reason = "";
            lock (_lock)
            {
                if (_archive == null || !_questPaths.TryGetValue(id, out var path))
                    return false;
                pvfPath = path;
                try
                {
                    var idx = _archive.Find(path);
                    if (idx < 0)
                    {
                        reason = "PVF 中找不到任务定义。";
                        return true;
                    }

                    var text = _archive.ReadText(idx);
                    var typeMatch = QuestTypeSection.Match(text);
                    questType = typeMatch.Success ? typeMatch.Groups[1].Value.Trim() : "";
                    if (questType.Length == 0)
                    {
                        reason = "任务缺少 PVF [type]，不开放直接接取。";
                        return true;
                    }

                    var gradeMatch = QuestGradeSection.Match(text);
                    var grade = gradeMatch.Success ? gradeMatch.Groups[1].Value.Trim().ToLowerInvariant() : "";
                    if (grade.Length >= 2 && grade[0] == '[' && grade[^1] == ']')
                        grade = grade[1..^1].Trim();
                    if (grade == "title" || grade == "account achievement")
                    {
                        reason = "称号/账号成就使用 progress 专用状态，不开放普通 Quest 接取/完成。";
                        return true;
                    }

                    var normalizedType = questType.Trim().ToLowerInvariant();
                    if (normalizedType.Length >= 2 && normalizedType[0] == '[' && normalizedType[^1] == ']')
                        normalizedType = normalizedType[1..^1].Trim();
                    stateGroup = normalizedType == "event" ? "state_event_quests" : "states";
                    supported = true;
                    return true;
                }
                catch (Exception ex)
                {
                    reason = "PVF 任务解析失败: " + ex.GetBaseException().Message;
                    return true;
                }
            }
        }

        private static string ResolveQuestCategory(string text)
        {
            var jobChange = 0;
            var jobMatch = QuestJobChangeSection.Match(text ?? "");
            if (jobMatch.Success)
                int.TryParse(jobMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out jobChange);

            switch (jobChange)
            {
                case 1: return "转职";
                case 2: return "一次觉醒";
                case 3: return "二次觉醒";
                case 10: return "宠物进化";
                case 20: return "副职业";
            }

            var gradeMatch = QuestGradeSection.Match(text ?? "");
            var grade = gradeMatch.Success ? gradeMatch.Groups[1].Value.Trim().ToLowerInvariant() : "";
            if (grade.Length >= 2 && grade[0] == '[' && grade[^1] == ']')
                grade = grade[1..^1].Trim();

            return grade switch
            {
                "epic" => "主线",
                "sub" => "普通",
                "side" => "外传",
                "achievement" => "成就",
                "account achievement" => "账号成就",
                "title" => "称号",
                "daily" or "daily mission" or "auto daily mission" or "special daily" => "每日",
                "normaly repeat" => "重复",
                "crack" => "镜像",
                "mission" => "使命",
                "realization" => "觉醒",
                "special" => "特殊",
                "hidden" => "隐藏",
                "urgent" => "紧急",
                "returnee" => "回归",
                "wedding" => "婚礼",
                "system" => "系统",
                "common unique" => "特殊",
                _ => "其他",
            };
        }

        // ---------------- 单条解析 ----------------

        public ItemInfo Resolve(long id)
        {
            var info = new ItemInfo { Id = id };
            if (_archive == null)
                return info;

            string path = null;
            var kind = "";
            if (_equipmentPaths.TryGetValue(id, out var equ))
            {
                path = equ;
                kind = "equipment";
            }
            else if (_stackablePaths.TryGetValue(id, out var stk))
            {
                path = stk;
                kind = "stackable";
            }
            info.Kind = kind;
            info.PvfPath = path ?? "";

            if (path == null)
                return info;

            var idx = _archive.Find(path);
            if (idx < 0)
                return info;

            string text;
            try
            {
                text = _archive.ReadText(idx);
            }
            catch
            {
                return info;
            }
            ParseItemText(text, kind, info);
            ParseBoosterItems(text, info);
            return info;
        }

        /// <summary>
        /// 解析礼盒内容（[booster info]）。实测结构：
        ///   [booster info] → [etc] → `数量 item_id 权重` 三元组若干 → [/etc] → [/booster info]
        /// 同一 item_id 会按不同数量重复出现（1/2/5/7 个…），所以合并成一个数量区间。
        /// 权重（万分比量级）不展示。
        /// </summary>
        private void ParseBoosterItems(string text, ItemInfo info)
        {
            var sec = BoosterSection.Match(text);
            if (!sec.Success)
                return;

            var byId = new Dictionary<long, BoosterEntry>();
            var order = new List<long>();
            foreach (Match m in BoosterTriple.Matches(sec.Groups[1].Value))
            {
                if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count <= 0)
                    continue;
                if (!long.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var itemId) || itemId <= 0)
                    continue;
                if (!byId.TryGetValue(itemId, out var entry))
                {
                    entry = new BoosterEntry
                    {
                        ItemId = itemId,
                        // 名称索引没建好时退回「物品 <id>」，前端点进去仍能看到详情
                        Name = ResolveNameFast(itemId) ?? ("物品 " + itemId),
                        MinCount = count,
                        MaxCount = count,
                    };
                    byId[itemId] = entry;
                    order.Add(itemId);
                }
                else
                {
                    if (count < entry.MinCount)
                        entry.MinCount = count;
                    if (count > entry.MaxCount)
                        entry.MaxCount = count;
                }
            }
            info.BoosterItems = order.ConvertAll(id => byId[id]);
        }

        private void ParseItemText(string text, string kind, ItemInfo info)
        {
            var name = NameSection.Match(text);
            if (name.Success)
                info.Name = name.Groups[1].Value.Trim();
            info.Rarity = MatchInt(RaritySection, text);
            info.Grade = MatchInt(GradeSection, text);
            info.Durability = MatchInt(DurabilitySection, text);
            info.MinimumLevel = MatchInt(MinLevelSection, text);
            info.StackLimit = MatchInt(StackLimitSection, text);

            var isEquip = string.Equals(kind, "equipment", StringComparison.Ordinal);

            var typeMatch = (isEquip ? EquipTypeSection : StackTypeSection).Match(text);
            if (typeMatch.Success)
                info.TypeLabel = typeMatch.Groups[1].Value.Trim();

            var attach = AttachTypeSection.Match(text);
            if (attach.Success)
                info.AttachType = attach.Groups[1].Value.Trim();

            var icon = IconSection.Match(text);
            if (icon.Success)
            {
                info.IconPath = icon.Groups[1].Value.Trim().Replace('\\', '/');
                if (!int.TryParse(icon.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out info.IconIndex))
                    info.IconIndex = -1;
            }

            // ---- 描述 ----
            // 装备优先 [basic explain]、退回 [detail explain]；堆叠用 [explain]。
            // 以前只认 [basic explain]，结果堆叠描述 100% 读不到（实测 100 件堆叠里 0 件用该字段）。
            var main = isEquip
                ? FirstMatch(text, BasicExplainSection, DetailExplainSection, ExplainSection)
                : FirstMatch(text, ExplainSection, BasicExplainSection);
            if (main != null)
                info.Description = CleanDescription(main);

            var detail = DetailExplainSection.Match(text);
            if (detail.Success)
            {
                var detailText = CleanDescription(detail.Groups[1].Value);
                // 详述常常只是主描述的加长版，内容一样就不重复显示
                if (detailText.Length > 0 && !string.Equals(detailText, info.Description, StringComparison.Ordinal))
                    info.DetailDescription = detailText;
            }

            var flavor = FlavorTextSection.Match(text);
            if (flavor.Success)
                info.FlavorText = CleanDescription(flavor.Groups[1].Value);

            // ---- 可装备职业 ----
            var job = UsableJobSection.Match(text);
            if (job.Success)
            {
                var tokens = JobToken.Matches(job.Groups[1].Value);
                if (tokens.Count == 1 && string.Equals(tokens[0].Groups[1].Value, "all", StringComparison.OrdinalIgnoreCase))
                    info.UsableJob = "全职业";
                else if (tokens.Count > 0)
                    info.UsableJob = tokens.Count + " 个职业";
            }

            // ---- 数值（游戏 tooltip 的「属性」区）----
            info.PhysicalAttack = MatchFirstInt(text, EquipmentPhysicalAttackSection, PhysicalAttackSection);
            info.AddPhysicalAttack = MatchFirstInt(text, AddEquipmentPhysicalAttackSection, AddPhysicalAttackSection);
            info.MagicalAttack = MatchFirstInt(text, EquipmentMagicalAttackSection, MagicalAttackSection);
            info.AddMagicalAttack = MatchFirstInt(text, AddEquipmentMagicalAttackSection, AddMagicalAttackSection);
            info.SeparateAttack = MatchInt(SeparateAttackSection, text);
            info.AddSeparateAttack = MatchInt(AddSeparateAttackSection, text);
            info.PhysicalDefense = MatchInt(PhysicalDefenseSection, text);
            info.AddPhysicalDefense = MatchInt(AddPhysicalDefenseSection, text);
            info.MagicalDefense = MatchInt(MagicalDefenseSection, text);
            info.AddMagicalDefense = MatchInt(AddMagicalDefenseSection, text);
            info.Strength = MatchInt(StrengthSection, text);
            info.Intelligence = MatchInt(IntelligenceSection, text);
            info.Vitality = MatchInt(VitalitySection, text);
            info.Spirit = MatchInt(SpiritSection, text);
            info.HpMax = MatchInt(HpMaxSection, text);
            info.MpMax = MatchInt(MpMaxSection, text);
            info.AttackSpeed = MatchInt(AttackSpeedSection, text);
            info.CastSpeed = MatchInt(CastSpeedSection, text);
            info.MoveSpeed = MatchInt(MoveSpeedSection, text);
            info.HitRecovery = MatchInt(HitRecoverySection, text);
            info.PhysicalCritical = MatchInt(PhysicalCriticalSection, text);
            info.AddPhysicalCritical = MatchInt(AddPhysicalCriticalSection, text);
            info.MagicalCritical = MatchInt(MagicalCriticalSection, text);
            info.AddMagicalCritical = MatchInt(AddMagicalCriticalSection, text);
            info.FireResistance = MatchInt(FireResistanceSection, text);
            info.WaterResistance = MatchInt(WaterResistanceSection, text);
            info.LightResistance = MatchInt(LightResistanceSection, text);
            info.DarkResistance = MatchInt(DarkResistanceSection, text);
            info.AntiEvil = MatchInt(AntiEvilSection, text);
            info.AddAntiEvil = MatchInt(AddAntiEvilSection, text);
            info.Weight = MatchInt(WeightSection, text);
            info.Price = MatchInt(PriceSection, text);
            info.Value = MatchInt(ValueSection, text);
            info.CoolTime = MatchInt(CoolTimeSection, text);
            info.PartSetIndex = MatchInt(PartSetIndexSection, text);
            info.SubType = MatchInt(SubTypeSection, text);

            ParseItemEffects(text, info);
            info.Resolved = info.Name.Length > 0;
        }

        /// <summary>按顺序取第一个命中的 section 的捕获组 1，全不中返回 null。</summary>
        private static string FirstMatch(string text, params Regex[] regexes)
        {
            foreach (var regex in regexes)
            {
                var m = regex.Match(text);
                if (m.Success)
                    return m.Groups[1].Value;
            }
            return null;
        }

        /// <summary>
        /// 规整 PVF 描述文本（实测 90CN PVF 的 [basic explain]）：
        ///   1. \n / \r\n 两字符转义还原成真换行
        ///   2. %% 还原成 %（PVF 里 % 必须写成 %%，实测 99 条含 % 的描述中 0 条出现单个 %）
        ///   3. 去掉每行首尾空白，把连续空行压成一个空行
        /// </summary>
        private static string CleanDescription(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "";
            var text = raw
                .Replace("\\r\\n", "\n")
                .Replace("\\n", "\n")
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Replace("%%", "%");
            var lines = text.Split('\n').Select(line => line.Trim()).ToList();
            var kept = new List<string>();
            foreach (var line in lines)
            {
                if (line.Length == 0 && kept.Count > 0 && kept[^1].Length == 0)
                    continue; // 连续空行只留一个
                kept.Add(line);
            }
            return string.Join("\n", kept).Trim();
        }

        private void ParseItemEffects(string text, ItemInfo info)
        {
            info.Effects.Clear();
            void Add(string label, string value, string condition = "")
            {
                label = (label ?? "").Trim();
                value = (value ?? "").Trim();
                condition = (condition ?? "").Trim();
                if (label.Length == 0 || value.Length == 0)
                    return;
                if (info.Effects.Any(x => string.Equals(x.Label, label, StringComparison.Ordinal) &&
                                          string.Equals(x.Value, value, StringComparison.Ordinal) &&
                                          string.Equals(x.Condition, condition, StringComparison.Ordinal)))
                    return;
                info.Effects.Add(new ItemEffectEntry { Label = label, Value = value, Condition = condition });
            }

            var elemental = ElementalPropertySection.Match(text);
            if (elemental.Success)
            {
                var elements = JobToken.Matches(elemental.Groups[1].Value)
                    .Cast<Match>()
                    .Select(x => ElementName(x.Groups[1].Value.Replace(" element", "", StringComparison.OrdinalIgnoreCase)))
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (elements.Count > 0)
                    Add("属性攻击", string.Join(" / ", elements) + "属性");
            }

            var skillLevel = SkillLevelupSection.Match(text);
            if (skillLevel.Success)
            {
                foreach (Match m in SkillLevelupEntry.Matches(skillLevel.Groups[1].Value))
                {
                    var level = ParseInt(m.Groups[3].Value);
                    Add("技能等级", $"{JobName(m.Groups[1].Value)} 技能ID {m.Groups[2].Value} {(level >= 0 ? "+" : "")}{level}级");
                }
            }

            var skillData = SkillDataUpSection.Match(text);
            if (skillData.Success)
            {
                foreach (Match m in SkillDataUpEntry.Matches(skillData.Groups[1].Value))
                {
                    var op = m.Groups[6].Value.Trim();
                    var value = ParseInt(m.Groups[7].Value);
                    var signed = (op == "+" && value >= 0 ? "+" : op) + value.ToString(CultureInfo.InvariantCulture);
                    Add("技能强化", $"{JobName(m.Groups[1].Value)} 技能ID {m.Groups[2].Value} · {m.Groups[4].Value}[{m.Groups[5].Value}] {signed}");
                }
            }

            AddRecovery(HpRecoverySection, text, "HP恢复", Add);
            AddRecovery(MpRecoverySection, text, "MP恢复", Add);

            foreach (Match m in StatusRecoverySection.Matches(text))
            {
                var status = StatusName(m.Groups[2].Value);
                var level = ParseInt(m.Groups[3].Value);
                Add("解除异常状态", level > 0 ? $"{status}（最高Lv{level}）" : status);
            }

            var statChange = StatChangeSection.Match(text);
            if (statChange.Success)
            {
                var parts = new List<string>();
                foreach (Match m in StatChangeEntry.Matches(statChange.Groups[1].Value))
                {
                    var op = m.Groups[1].Value.Trim();
                    var raw = ParseInt(m.Groups[2].Value);
                    var (name, valueText) = FormatStatChange(m.Groups[3].Value, raw);
                    if (name.Length == 0)
                        continue;
                    var prefix = op == "+" && raw >= 0 ? "+" : op;
                    parts.Add(name + " " + prefix + valueText);
                }
                if (parts.Count > 0)
                {
                    var duration = StatChangeDurationSection.Match(text);
                    var condition = duration.Success ? "持续" + FormatDuration(ParseInt(duration.Groups[1].Value)) : "";
                    Add("属性变化", string.Join("；", parts), condition);
                }
            }

            foreach (Match block in ConditionalEffectBlock.Matches(text))
            {
                var ifBody = block.Groups[1].Value;
                var thenBody = block.Groups[2].Value;
                var condition = BuildEffectCondition(ifBody, thenBody);

                var absolute = AddAbsoluteDamageEffect.Match(thenBody);
                if (absolute.Success)
                {
                    var unit = absolute.Groups[2].Value.Trim();
                    var value = ParseInt(absolute.Groups[3].Value);
                    Add("附加伤害", (value >= 0 ? "+" : "") + value.ToString(CultureInfo.InvariantCulture) + (unit == "%" ? "%" : unit), condition);
                }

                var increase = UniqueIncreaseDamageEffect.Match(thenBody);
                if (increase.Success)
                {
                    var value = ParseInt(increase.Groups[3].Value);
                    Add("伤害增加", (value >= 0 ? "+" : "") + value.ToString(CultureInfo.InvariantCulture) + "%", condition);
                }

                var critical = UniqueIncreaseCriticalDamageEffect.Match(thenBody);
                if (critical.Success)
                {
                    var value = ParseInt(critical.Groups[3].Value);
                    Add("暴击伤害", (value >= 0 ? "+" : "") + value.ToString(CultureInfo.InvariantCulture) + "%", condition);
                }

                var elementalWeapon = ElementalWeaponEffect.Match(thenBody);
                if (elementalWeapon.Success)
                    Add("属性赋予", ElementName(elementalWeapon.Groups[1].Value) + "属性攻击", condition);

                var conditionalStats = new List<string>();
                foreach (Match m in StatByConditionEffect.Matches(thenBody))
                {
                    var stat = EffectStatName(m.Groups[1].Value);
                    var unit = m.Groups[2].Value.Trim();
                    var value = ParseInt(m.Groups[3].Value);
                    if (stat.Length == 0)
                        continue;
                    conditionalStats.Add(stat + " " + (value >= 0 ? "+" : "") +
                                         value.ToString(CultureInfo.InvariantCulture) +
                                         (unit == "%" ? "%" : unit));
                }
                if (conditionalStats.Count > 0)
                    Add("条件属性", string.Join("；", conditionalStats), condition);

                var appendage = AppendageEffect.Match(thenBody);
                if (appendage.Success && long.TryParse(appendage.Groups[1].Value, out var appendageId))
                {
                    var appendageDetail = ResolveAppendageEffect(appendageId);
                    if (appendageDetail.Value.Length > 0)
                    {
                        var appendageCondition = MergeCondition(condition, appendageDetail.Condition);
                        Add(appendageDetail.Label.Length > 0 ? appendageDetail.Label : "触发增益",
                            appendageDetail.Value, appendageCondition);
                    }
                    else
                    {
                        Add("触发附加效果", "Appendage " + appendageId.ToString(CultureInfo.InvariantCulture), condition);
                    }
                }

                var cooldownChange = SpecifiedRemainSkillCooldownSection.Match(thenBody);
                if (cooldownChange.Success)
                {
                    var body = cooldownChange.Groups[1].Value;
                    var target = TargetCaseSection.Match(body);
                    var levelCondition = LevelConditionSection.Match(body);
                    var cooldownCondition = CooldownConditionSection.Match(body);
                    var change = ChangeValueSection.Match(body);
                    var valueText = "调整剩余冷却时间";
                    if (change.Success)
                    {
                        var unit = change.Groups[1].Value.Trim();
                        var changeValue = ParseInt(change.Groups[2].Value);
                        valueText = unit == "%" && changeValue <= -100
                            ? "冷却时间初始化"
                            : "剩余冷却 " + (changeValue >= 0 ? "+" : "") +
                              changeValue.ToString(CultureInfo.InvariantCulture) + (unit == "%" ? "%" : unit);
                    }
                    var details = new List<string>();
                    if (target.Success)
                        details.Add(TargetCaseName(target.Groups[1].Value));
                    if (levelCondition.Success)
                        details.Add("技能等级" + OperatorName(levelCondition.Groups[1].Value) + levelCondition.Groups[2].Value);
                    if (cooldownCondition.Success)
                        details.Add("剩余冷却" + OperatorName(cooldownCondition.Groups[1].Value) +
                                    FormatDuration(ParseInt(cooldownCondition.Groups[2].Value)));
                    Add("技能冷却", valueText, MergeCondition(condition, string.Join(" · ", details)));
                }

                var thorn = ThornEffect.Match(thenBody);
                if (thorn.Success)
                {
                    var value = ParseInt(thorn.Groups[1].Value);
                    Add("反伤", "返还所受伤害的 " + value.ToString(CultureInfo.InvariantCulture) + "%", condition);
                }
            }

            if (info.Effects.Count == 0 && !string.IsNullOrWhiteSpace(info.Description) &&
                Regex.IsMatch(info.Description, "使用|恢复|增加|提升|解除|附加|伤害|赋予|减少|获得|攻击时", RegexOptions.IgnoreCase))
                Add("效果说明", info.Description);
        }

        private ItemEffectEntry ResolveAppendageEffect(long appendageId)
        {
            var result = new ItemEffectEntry();
            if (_archive == null || !_appendagePaths.TryGetValue(appendageId, out var path))
                return result;
            try
            {
                var idx = _archive.Find(path);
                if (idx < 0)
                    return result;
                var text = _archive.ReadText(idx);
                var type = AppendageTypeSection.Match(text);
                if (!type.Success || !string.Equals(type.Groups[1].Value.Trim(), "change status", StringComparison.OrdinalIgnoreCase))
                    return result;

                var stringSection = AppendageStringDataSection.Match(text);
                var floatSection = AppendageFloatDataSection.Match(text);
                if (!stringSection.Success || !floatSection.Success)
                    return result;

                var names = BacktickToken.Matches(stringSection.Groups[1].Value)
                    .Cast<Match>().Select(x => x.Groups[1].Value.Trim()).ToList();
                var values = Regex.Matches(floatSection.Groups[1].Value, @"-?\d+(?:\.\d+)?")
                    .Cast<Match>()
                    .Select(x => double.TryParse(x.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0d)
                    .ToList();
                var parts = new List<string>();
                for (var i = 0; i < Math.Min(names.Count, values.Count); i++)
                {
                    var name = AppendageStatName(names[i]);
                    if (name.Length == 0)
                        continue;
                    var value = values[i];
                    var formatted = AppendageStatUsesTenthPercent(names[i])
                        ? (value / 10d).ToString("0.#", CultureInfo.InvariantCulture) + "%"
                        : value.ToString("0.##", CultureInfo.InvariantCulture);
                    parts.Add(name + " " + (value >= 0 ? "+" : "") + formatted);
                }
                if (parts.Count == 0)
                    return result;

                result.Label = "临时增益";
                result.Value = string.Join("；", parts);
                var conditions = new List<string>();
                var duration = AppendageDurationSection.Match(text);
                if (duration.Success && ParseInt(duration.Groups[1].Value) > 0)
                    conditions.Add("持续" + FormatDuration(ParseInt(duration.Groups[1].Value)));
                var overlap = AppendageMaxOverlapSection.Match(text);
                if (overlap.Success && ParseInt(overlap.Groups[1].Value) > 1)
                    conditions.Add("最多叠加" + overlap.Groups[1].Value + "次");
                result.Condition = string.Join(" · ", conditions);
                return result;
            }
            catch
            {
                return result;
            }
        }

        private static string AppendageStatName(string stat)
        {
            stat = (stat ?? "").Trim().ToLowerInvariant();
            return stat switch
            {
                "attack speed" => "攻击速度",
                "move speed" => "移动速度",
                "cast speed" => "施放速度",
                "physical attack" => "力量",
                "magical attack" => "智力",
                "physical defense" => "体力",
                "magical defense" => "精神",
                _ => stat,
            };
        }

        private static bool AppendageStatUsesTenthPercent(string stat)
        {
            stat = (stat ?? "").Trim().ToLowerInvariant();
            return stat == "attack speed" || stat == "move speed" || stat == "cast speed";
        }

        private static string EffectStatName(string stat)
        {
            stat = (stat ?? "").Trim().ToLowerInvariant();
            return stat switch
            {
                "equipment physical attack" => "物理攻击力",
                "equipment magical attack" => "魔法攻击力",
                "separate attack" => "独立攻击力",
                "physical attack" => "物理攻击力",
                "magical attack" => "魔法攻击力",
                "attack speed" => "攻击速度",
                "move speed" => "移动速度",
                "cast speed" => "施放速度",
                _ => stat,
            };
        }

        private static string TargetCaseName(string value)
        {
            value = (value ?? "").Trim().ToLowerInvariant();
            return value switch
            {
                "longest cool time skill" => "冷却时间最长的技能",
                _ => value,
            };
        }

        private static string OperatorName(string value)
        {
            value = (value ?? "").Trim();
            return value switch
            {
                ">=" => "≥",
                "<=" => "≤",
                ">" => ">",
                "<" => "<",
                "=" => "=",
                "==" => "=",
                _ => value,
            };
        }

        private static string MergeCondition(params string[] values)
        {
            var parts = new List<string>();
            foreach (var value in values)
            {
                foreach (var part in (value ?? "").Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!parts.Contains(part, StringComparer.Ordinal))
                        parts.Add(part);
                }
            }
            return string.Join(" · ", parts);
        }
        private static void AddRecovery(Regex regex, string text, string label, Action<string, string, string> add)
        {
            var m = regex.Match(text);
            if (!m.Success)
                return;
            var unit = m.Groups[1].Value.Trim();
            var amount = ParseInt(m.Groups[2].Value);
            var duration = ParseInt(m.Groups[3].Value);
            var value = amount.ToString(CultureInfo.InvariantCulture) + (unit == "%" ? "%" : unit);
            var condition = duration > 0 ? "恢复时间 " + FormatDuration(duration) : "";
            add(label, value, condition);
        }

        private static (string Name, string Value) FormatStatChange(string stat, int raw)
        {
            stat = (stat ?? "").Trim().ToLowerInvariant();
            return stat switch
            {
                "physical attack" => ("力量", raw.ToString(CultureInfo.InvariantCulture)),
                "magical attack" => ("智力", raw.ToString(CultureInfo.InvariantCulture)),
                "physical defense" => ("体力", raw.ToString(CultureInfo.InvariantCulture)),
                "magical defense" => ("精神", raw.ToString(CultureInfo.InvariantCulture)),
                "attack speed" => ("攻击速度", (raw / 10.0).ToString("0.#", CultureInfo.InvariantCulture) + "%"),
                "cast speed" => ("施放速度", (raw / 10.0).ToString("0.#", CultureInfo.InvariantCulture) + "%"),
                "move speed" => ("移动速度", (raw / 10.0).ToString("0.#", CultureInfo.InvariantCulture) + "%"),
                "physical critical hit" => ("物理暴击率", (raw / 10.0).ToString("0.#", CultureInfo.InvariantCulture) + "%"),
                "magical critical hit" => ("魔法暴击率", (raw / 10.0).ToString("0.#", CultureInfo.InvariantCulture) + "%"),
                _ => (stat.Length == 0 ? "" : stat, raw.ToString(CultureInfo.InvariantCulture)),
            };
        }

        private static string BuildEffectCondition(string ifBody, string thenBody)
        {
            var parts = new List<string>();
            ifBody ??= "";
            thenBody ??= "";

            if (Regex.IsMatch(ifBody, @"\[(event )?attack success\]", RegexOptions.IgnoreCase))
                parts.Add("攻击命中时");
            else if (Regex.IsMatch(ifBody, @"\[event use skill\]", RegexOptions.IgnoreCase))
                parts.Add("施放技能时");
            else if (Regex.IsMatch(ifBody, @"\[hit\]", RegexOptions.IgnoreCase))
                parts.Add("被攻击时");

            var statCondition = EffectStatConditionSection.Match(ifBody);
            if (statCondition.Success)
            {
                var stat = statCondition.Groups[1].Value.Trim().ToLowerInvariant() switch
                {
                    "hp" => "HP",
                    "mp" => "MP",
                    _ => statCondition.Groups[1].Value.Trim(),
                };
                var op = statCondition.Groups[2].Value.Trim();
                var unit = statCondition.Groups[3].Value.Trim();
                var value = statCondition.Groups[4].Value.Trim();
                if (stat == "HP" && op == ">" && unit == "%" && value == "0")
                    parts.Add("常驻");
                else
                    parts.Add(stat + OperatorName(op) + value + (unit == "%" ? "%" : unit));
            }

            var element = EffectElementSection.Match(ifBody);
            if (element.Success)
                parts.Add(ElementName(element.Groups[1].Value) + "属性条件");

            var time = EffectTimeSection.Match(ifBody);
            if (time.Success && !statCondition.Success)
                parts.Add("每" + FormatDuration(ParseInt(time.Groups[1].Value)));

            var cooldown = EffectCooldownSection.Match(ifBody);
            if (cooldown.Success)
                parts.Add("冷却" + FormatDuration(ParseInt(cooldown.Groups[1].Value)));

            var probability = EffectProbabilitySection.Match(thenBody);
            if (probability.Success)
                parts.Add("概率" + probability.Groups[1].Value + "%");

            var duration = EffectDurationSection.Match(thenBody);
            if (duration.Success && ParseInt(duration.Groups[1].Value) > 0)
                parts.Add("持续" + FormatDuration(ParseInt(duration.Groups[1].Value)));

            return string.Join(" · ", parts);
        }

        private static string FormatDuration(int milliseconds)
        {
            if (milliseconds <= 0)
                return "0秒";
            if (milliseconds % 60000 == 0)
                return (milliseconds / 60000).ToString(CultureInfo.InvariantCulture) + "分钟";
            if (milliseconds % 1000 == 0)
                return (milliseconds / 1000).ToString(CultureInfo.InvariantCulture) + "秒";
            return (milliseconds / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + "秒";
        }

        private static string ElementName(string value)
        {
            value = (value ?? "").Trim().Trim('[', ']').ToLowerInvariant();
            return value switch
            {
                "fire" => "火",
                "water" => "冰",
                "light" => "光",
                "dark" => "暗",
                _ => value,
            };
        }

        private static string StatusName(string value)
        {
            value = (value ?? "").Trim().ToLowerInvariant();
            return value switch
            {
                "freeze" => "冰冻",
                "poison" => "中毒",
                "stun" => "眩晕",
                "stone" => "石化",
                "blind" => "失明",
                "confuse" => "混乱",
                "bleeding" => "出血",
                "burn" => "灼伤",
                "mindcontrol" => "精神支配",
                _ => value,
            };
        }

        private static string JobName(string value)
        {
            value = (value ?? "").Trim().ToLowerInvariant();
            return value switch
            {
                "swordman" => "鬼剑士(男)",
                "demonic swordman" => "鬼剑士(女)",
                "at swordman" => "黑暗武士/男鬼剑系",
                "fighter" => "格斗家",
                "gunner" => "神枪手",
                "mage" => "魔法师",
                "priest" => "圣职者",
                "thief" => "暗夜使者",
                "knight" => "守护者",
                _ => value,
            };
        }

        private static int ParseInt(string value)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        }

        private static int MatchFirstInt(string text, params Regex[] regexes)
        {
            foreach (var regex in regexes)
            {
                var value = MatchInt(regex, text);
                if (regex.IsMatch(text))
                    return value;
            }
            return 0;
        }
        private static int MatchInt(Regex regex, string text)
        {
            var m = regex.Match(text);
            if (!m.Success)
                return 0;
            return int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : 0;
        }

        /// <summary>
        /// 从 PVF 路径取武器子类目录名（`…/weapon/katana/xxx.equ` → `katana`）。非武器返回空串。
        /// 90CN 的 [equipment type] 只到 [weapon]，光剑/太刀/巨剑的区别只在目录名上。
        /// </summary>
        private static string WeaponSubDir(string pvfPath)
        {
            if (string.IsNullOrEmpty(pvfPath))
                return "";
            var m = WeaponDir.Match(pvfPath);
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "";
        }

        // ---------------- 全量名称索引 ----------------

        public bool ReloadNameIndexCache()
        {
            lock (_lock)
            {
                if (_archive == null || string.IsNullOrWhiteSpace(_archivePath))
                    return false;
                LoadNameCache(_archivePath);
                return NameIndexReady;
            }
        }

        public void StartBuildNameIndex()
        {
            lock (_lock)
            {
                if (_building || _archive == null || NameIndexReady)
                    return;
                _building = true;
                _buildDone = 0;
                _buildError = null;
            }
            var thread = new System.Threading.Thread(BuildNameIndexWorker)
            {
                IsBackground = true,
                Name = "pvf-name-index",
            };
            thread.Start();
        }

        private void BuildNameIndexWorker()
        {
            try
            {
                var archive = _archive;
                var ids = new List<long>();
                var indexes = new List<int>();
                var kindOf = new Dictionary<int, string>();

                foreach (var pair in _equipmentPaths)
                {
                    var idx = archive.Find(pair.Value);
                    if (idx < 0)
                        continue;
                    ids.Add(pair.Key);
                    indexes.Add(idx);
                    kindOf[idx] = "equipment";
                }
                foreach (var pair in _stackablePaths)
                {
                    var idx = archive.Find(pair.Value);
                    if (idx < 0)
                        continue;
                    ids.Add(pair.Key);
                    indexes.Add(idx);
                    kindOf[idx] = "stackable";
                }

                _buildTotal = indexes.Count;
                var map = new Dictionary<long, NameEntry>(indexes.Count);

                // 按 chunk 分组批量读取：每个 chunk 只解压一次
                var order = Enumerable.Range(0, indexes.Count).ToList();
                order.Sort((a, b) => archive.Items[indexes[a]].Chunk.CompareTo(archive.Items[indexes[b]].Chunk));

                var pending = new List<int>();
                var pendingChunk = -1;
                foreach (var pos in order)
                {
                    var entry = archive.Items[indexes[pos]];
                    if (pending.Count > 0 && entry.Chunk != pendingChunk)
                    {
                        FlushBatch(archive, pending, indexes, ids, kindOf, map);
                        pending.Clear();
                    }
                    pendingChunk = entry.Chunk;
                    pending.Add(pos);
                }
                if (pending.Count > 0)
                    FlushBatch(archive, pending, indexes, ids, kindOf, map);

                _names = map;
                _facets = null;   // 索引换了，二级分类缓存必须作废
                NameIndexReady = map.Count > 0;
                PersistNameCache(archive.SourcePath, map);
            }
            catch (Exception ex)
            {
                _buildError = ex.GetBaseException().Message;
            }
            finally
            {
                _building = false;
            }
        }

        private void FlushBatch(
            PvfArchive archive,
            List<int> positions,
            List<int> indexes,
            List<long> ids,
            Dictionary<int, string> kindOf,
            Dictionary<long, NameEntry> map)
        {
            var raw = archive.ReadRawBatch(positions.Select(p => indexes[p]));
            foreach (var pos in positions)
            {
                var idx = indexes[pos];
                if (!raw.TryGetValue(idx, out var bytes))
                    continue;
                string text;
                try
                {
                    text = archive.DecodeText(bytes, archive.Items[idx].DataType);
                }
                catch
                {
                    continue;
                }
                var m = NameSection.Match(text);
                if (!m.Success)
                    continue;
                var name = m.Groups[1].Value.Trim();
                if (name.Length == 0)
                    continue;

                var kind = kindOf[idx];
                var typeM = (string.Equals(kind, "equipment", StringComparison.Ordinal)
                    ? EquipTypeSection
                    : StackTypeSection).Match(text);
                var typeLabel = typeM.Success ? typeM.Groups[1].Value.Trim() : "";
                var rarM = RaritySection.Match(text);
                // 品级直接用 PVF 的 [rarity] 原值（0 普通 … 5 传说，6 勇者）。
                // 天空套写的 2 就是「稀有」，无需特殊处理。
                var rarity = rarM.Success
                    && int.TryParse(rarM.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rar)
                    ? rar : 0;
                var jobM = UsableJobSection.Match(text);
                var jobs = "";
                if (jobM.Success)
                {
                    var tokens = JobToken.Matches(jobM.Groups[1].Value);
                    if (tokens.Count == 1 && string.Equals(tokens[0].Groups[1].Value.Trim(), "all", StringComparison.OrdinalIgnoreCase))
                        jobs = "";   // 全职业
                    else if (tokens.Count > 0)
                        jobs = string.Join("|", tokens.Cast<System.Text.RegularExpressions.Match>()
                            .Select(t => t.Groups[1].Value.Trim().ToLowerInvariant())                            .Where(t => t.Length > 0)
                            .Distinct());
                }
                var entry = new NameEntry
                {
                    Name = name,
                    Type = typeLabel,
                    Rarity = rarity,
                    Kind = kind ?? "",
                    MinLevel = MatchInt(MinLevelSection, text),
                    // 武器子类来自完整 PVF 路径；路径现在由压缩目录索引按需重建。
                    Sub = string.Equals(typeLabel, "[weapon]", StringComparison.OrdinalIgnoreCase)
                        ? WeaponSubDir(archive.GetPath(idx))
                        : "",
                    Jobs = jobs,
                };
                map[ids[pos]] = entry;
            }
            _buildDone += positions.Count;
        }

        private void PersistNameCache(string pvfPath, Dictionary<long, NameEntry> map)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                var tmp = CacheFile + ".tmp";
                var pvfSha256 = ComputePvfSha256(pvfPath);
                using (var writer = new StreamWriter(tmp, false, new UTF8Encoding(false)))
                {
                    writer.WriteLine("#pvf5:sha256=" + pvfSha256);
                    foreach (var pair in map.OrderBy(p => p.Key))
                    {
                        writer.Write(pair.Key.ToString(CultureInfo.InvariantCulture));
                        writer.Write('\t');
                    writer.WriteLine(string.Join('\t',
                        pair.Value.Name.Replace('\t', ' ').Replace('\n', ' '),
                        pair.Value.Type.Replace('\t', ' ').Replace('\n', ' '),
                        pair.Value.Rarity.ToString(CultureInfo.InvariantCulture),
                        pair.Value.Kind,
                        pair.Value.MinLevel.ToString(CultureInfo.InvariantCulture),
                        pair.Value.Sub,
                        pair.Value.Jobs ?? ""));
                    }
                }
                File.Copy(tmp, CacheFile, true);
                File.Delete(tmp);
                _buildPersistedPath = CacheFile;
            }
            catch
            {
                // 缓存写入失败不影响使用
            }
        }

        public string NameIndexError => _buildError;

        /// <summary>
        /// 按名称搜索（需要 v2 名称索引），支持类型 / 品级 / 装备或堆叠 过滤。
        /// keyword 为空且带了任一过滤条件时，相当于按条件浏览物品。
        /// kindFilter: equipment | stackable | null(不限)
        /// </summary>
        public List<ItemInfo> SearchByName(string keyword, int limit, string category = null, int rarity = -1,
            string kindFilter = null, string sub = null, int minLevel = 0, int maxLevel = 0)
        {
            return SearchByNamePage(keyword, 0, limit,
                string.IsNullOrEmpty(category) ? Array.Empty<string>() : new[] { category },
                rarity, kindFilter, sub, minLevel, maxLevel).Items;
        }

        public (List<ItemInfo> Items, int Total) SearchByNamePage(string keyword, int offset, int limit,
            IReadOnlyCollection<string> categories = null, int rarity = -1, string kindFilter = null,
            string sub = null, int minLevel = 0, int maxLevel = 0, string job = null)
        {
            var result = new List<ItemInfo>(Math.Max(0, limit));
            keyword = (keyword ?? "").Trim();
            offset = Math.Max(0, offset);
            limit = Math.Max(1, limit);
            if (_names.Count == 0)
                return (result, 0);

            var categorySet = categories == null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(categories.Where(x => !string.IsNullOrWhiteSpace(x) && x != "all"),
                    StringComparer.OrdinalIgnoreCase);
            var byName = keyword.Length > 0;
            var keywordIsItemId = long.TryParse(keyword, NumberStyles.Integer, CultureInfo.InvariantCulture, out var keywordItemId)
                && keywordItemId > 0;
            var byCategory = categorySet.Count > 0;
            var byRarity = rarity >= 0;
            var byKind = !string.IsNullOrEmpty(kindFilter) && kindFilter != "all";
            var bySub = !string.IsNullOrEmpty(sub) && sub != "all";
            var byLevel = minLevel > 0 || maxLevel > 0;
            var jobKey = (job ?? "").Trim().ToLowerInvariant();
            var byJob = jobKey.Length > 0 && jobKey != "all";
            if (!byName && !byCategory && !byRarity && !byKind && !bySub && !byLevel && !byJob)
                return (result, 0);

            var total = 0;
            foreach (var pair in _names)
            {
                var entry = pair.Value;
                if (entry == null || IsSyntheticPlaceholderName(entry.Name))
                    continue;
                if (byName
                    && (!keywordIsItemId || pair.Key != keywordItemId)
                    && entry.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (byRarity && entry.Rarity != rarity)
                    continue;
                if (byKind && !string.Equals(entry.Kind, kindFilter, StringComparison.Ordinal))
                    continue;
                if (byCategory && !categorySet.Any(category => MatchCategory(entry, category)))
                    continue;
                if (bySub && !string.Equals(SubKeyOf(entry), sub, StringComparison.OrdinalIgnoreCase))
                    continue;
                // Jobs 为空 = 全职业或未标注，始终命中；否则要求包含所选职业键。
                if (byJob && entry.Jobs.Length > 0
                    && !entry.Jobs.Split('|').Contains(jobKey, StringComparer.Ordinal))
                    continue;
                if (byLevel)
                {
                    var lv = entry.MinLevel > 0 ? entry.MinLevel : 1;
                    if (minLevel > 0 && lv < minLevel)
                        continue;
                    if (maxLevel > 0 && lv > maxLevel)
                        continue;
                }

                var isEquipment = _equipmentPaths.TryGetValue(pair.Key, out var equipmentPath);
                var isStackable = _stackablePaths.TryGetValue(pair.Key, out var stackablePath);
                if (!isEquipment && !isStackable)
                    continue;

                if (total >= offset && result.Count < limit)
                {
                    result.Add(new ItemInfo
                    {
                        Id = pair.Key,
                        Kind = isEquipment ? "equipment" : "stackable",
                        PvfPath = isEquipment ? equipmentPath : stackablePath,
                        Name = entry.Name,
                        TypeLabel = entry.Type,
                        Sub = entry.Sub,
                        Rarity = entry.Rarity,
                        Resolved = true,
                    });
                }
                total++;
            }
            return (result, total);
        }

        private static bool IsSyntheticPlaceholderName(string name)
        {
            var value = (name ?? "").Trim();
            const string prefix = "name_";
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || value.Length == prefix.Length)
                return false;
            for (var i = prefix.Length; i < value.Length; i++)
            {
                if (!char.IsDigit(value[i]))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// 二级分类键：武器用路径目录名（katana / beamsword…），其他用去掉方括号的 type
        /// （coat / wrist / support…）。前端「一级分类 → 二级下拉」就是按这个值过滤的。
        /// </summary>
        private static string SubKeyOf(NameEntry entry)
        {
            if (entry.Sub.Length > 0)
                return entry.Sub;
            var t = entry.Type ?? "";
            if (t.Length > 2 && t[0] == '[' && t[^1] == ']')
                return t[1..^1];
            return "";
        }

        /* =========================================================
           一级分类的判定谓词
           ---------------------------------------------------------
           ⚠️ 这些谓词是**唯一事实来源**：一级分类、二级 facets、other 的补集判定都走它们。
           以前 MatchCategory 里各 case 各写各的，结果规则互相漂移：
             · `avatar` / `creature` / `title` 三个分类**根本没写 case**，
               落到 `default: return true` → 选「装扮/宠物/称号」时**完全不过滤**，
               返回全部物品（前端看起来像「筛选没生效」）。
             · `consumable` 写成 `StartsWith("[waste]")` → 把 `[enchant waste]`(1808 件)、
               `[throw]`(134)、`[unlimited waste]`(222) 整片漏掉，因为它们的标签**不是**以
               `[waste]` 开头。实测这些正是前端二级下拉里会给出的选项 → 选中必然 0 结果。
             · `material` 写成 `StartsWith("[material]")` → 漏掉 `[material expert job]`(5850)，
               同理（`[material]` 与 `[material expert job]` 前缀不同）。
           ========================================================= */

        /// <summary>装备类型标签是否以 " avatar]" 结尾（[coat avatar] / [aurora avatar] …）。</summary>
        private static bool IsAvatar(NameEntry e) =>
            e.Kind == "equipment" && e.Type.EndsWith(" avatar]", StringComparison.Ordinal);

        /// <summary>宠物本体 `[creature]`。</summary>
        private static bool IsPet(NameEntry e) => e.Type == "[creature]";

        /// <summary>宠物装备 `[artifact red|blue|green]`。</summary>
        private static bool IsPetEquipment(NameEntry e) =>
            e.Type.StartsWith("[artifact", StringComparison.Ordinal);

        /// <summary>兼容旧的 creature 聚合分类：宠物本体 + 宠物装备。</summary>
        private static bool IsCreature(NameEntry e) => IsPet(e) || IsPetEquipment(e);

        /// <summary>称号 `[title name]`。</summary>
        private static bool IsTitle(NameEntry e) => e.Type == "[title name]";

        /// <summary>
        /// 消耗品：堆叠类里标签**含** "waste" —— `[waste]` / `[enchant waste]` /
        /// `[unlimited waste]` / `[waste instant item]`。用 Contains 而不是 StartsWith，
        /// 否则后三种全部漏掉（见上方注释）。
        /// </summary>
        private static bool IsConsumable(NameEntry e) =>
            e.Kind != "equipment" && e.Type.Contains("waste", StringComparison.Ordinal);

        /// <summary>
        /// 材料 / 道具：`[etc]` `[material]` `[material expert job]` `[recipe]` `[booster]`
        /// `[booster selection]` `[usable cera package]` 等。前缀一律**不带结尾的 `]`**，
        /// 才能同时命中 `[material]` 与 `[material expert job]`。
        /// </summary>
        private static bool IsMaterial(NameEntry e) =>
            e.Kind != "equipment"
            && (e.Type.StartsWith("[etc", StringComparison.Ordinal)
                || e.Type.StartsWith("[material", StringComparison.Ordinal)
                || e.Type.StartsWith("[recipe", StringComparison.Ordinal)
                || e.Type.StartsWith("[booster", StringComparison.Ordinal)
                || e.Type.StartsWith("[usable cera package", StringComparison.Ordinal));

        private static bool IsWeapon(NameEntry e) => e.Type == "[weapon]";

        private static bool IsArmor(NameEntry e) =>
            e.Type is "[coat]" or "[pants]" or "[shoulder]" or "[waist]" or "[shoes]";

        private static bool IsAccessory(NameEntry e) =>
            e.Type is "[wrist]" or "[amulet]" or "[ring]";

        private static bool IsSpecial(NameEntry e) =>
            e.Type is "[support]" or "[magic stone]" or "[earring]";

        /// <summary>
        /// 类型分类（前端下拉值 → 匹配规则）。标签为 90CN PVF 实测：
        /// 装备 [weapon]/[coat]/[pants]/[shoulder]/[waist](腰带)/[shoes]，
        /// 首饰 [wrist](手镯)/[amulet](项链)/[ring]，
        /// 特殊 [support]/[magic stone]/[earring]，
        /// 装扮 [xxx avatar]、宠物 [creature]+[artifact *]、称号 [title name]。
        /// </summary>
        private static bool MatchCategory(NameEntry entry, string category)
        {
            var isEquipment = entry.Kind == "equipment";
            switch (category)
            {
                // ---- 一级分类（道具库第一个下拉）----
                case "weapon": return IsWeapon(entry);
                case "armor": return IsArmor(entry);
                case "accessory": return IsAccessory(entry);
                case "special": return IsSpecial(entry);
                case "avatar": return IsAvatar(entry);
                case "pet": return IsPet(entry);
                case "pet-equipment": return IsPetEquipment(entry);
                // 宠物发放页的细分五类：宠物本体 / 宠物装备红蓝绿 / 宠物道具（[creature] 里的堆叠类）。
                case "pet-body": return IsPet(entry) && isEquipment;
                case "pet-prop": return IsPet(entry) && !isEquipment;
                case "pet-red": return entry.Type == "[artifact red]";
                case "pet-blue": return entry.Type == "[artifact blue]";
                case "pet-green": return entry.Type == "[artifact green]";
                case "creature": return IsCreature(entry); // legacy aggregate
                case "title": return IsTitle(entry);
                case "consumable": return IsConsumable(entry);
                case "material": return IsMaterial(entry);
                /* 「其他」= 以上都不属于。别写 `other-equip || other-stack` ——
                   那样每加一个新一级分类都要记得去改两个补集分支，很容易漏。 */
                case "other":
                    return !IsWeapon(entry) && !IsArmor(entry) && !IsAccessory(entry) && !IsSpecial(entry)
                        && !IsAvatar(entry) && !IsCreature(entry) && !IsTitle(entry)
                        && !IsConsumable(entry) && !IsMaterial(entry);

                // ---- 细分类型（二级下拉；旧的 chips 也还在用这些值）----
                case "coat": return entry.Type == "[coat]";
                case "pants": return entry.Type == "[pants]";
                case "shoulder": return entry.Type == "[shoulder]";
                case "belt": return entry.Type == "[waist]";
                case "shoes": return entry.Type == "[shoes]";
                case "other-equip":
                    return isEquipment && !IsWeapon(entry) && !IsArmor(entry) && !IsAccessory(entry)
                        && !IsSpecial(entry) && !IsAvatar(entry) && !IsCreature(entry) && !IsTitle(entry);
                case "other-stack":
                    return !isEquipment && !IsConsumable(entry) && !IsMaterial(entry) && !IsCreature(entry);
                default:
                    return true;
            }
        }

        /// <summary>一级分类键（顺序即前端下拉顺序）。</summary>
        public static readonly string[] CategoryKeys =
        {
            "weapon", "armor", "accessory", "special", "avatar", "pet", "pet-equipment",
            "title", "consumable", "material", "other",
        };

        /// <summary>
        /// 每个一级分类下**真实存在**的二级键 + 件数（按件数降序）。
        ///
        /// 为什么要这个接口：前端「二级下拉」的候选键以前是硬编码的，会跟 PVF 实际数据漂移 ——
        /// 实测 90CN 的 PVF 里根本不存在 `[shoulder avatar]`（装扮没有护肩部位）和 `[card]`，
        /// 前端却把它们列了出来，用户选中后必然「筛选后没有结果」。
        /// 改成由后端按真实数据生成，就不会再有死选项。
        ///
        /// 名称索引没建好时返回空表 —— 调用方应等 NameIndexReady 再取。
        /// </summary>
        public Dictionary<string, List<KeyValuePair<string, int>>> SubFacets()
        {
            if (_facets != null)
                return _facets;
            if (!NameIndexReady || _names.Count == 0)
                return new Dictionary<string, List<KeyValuePair<string, int>>>(StringComparer.Ordinal);

            lock (_facetLock)
            {
                if (_facets != null)
                    return _facets;

                var acc = new Dictionary<string, List<KeyValuePair<string, int>>>(StringComparer.Ordinal);
                foreach (var cat in CategoryKeys)
                {
                    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var pair in _names)
                    {
                        var entry = pair.Value;
                        if (entry == null || IsSyntheticPlaceholderName(entry.Name) || !MatchCategory(entry, cat))
                            continue;
                        var sub = SubKeyOf(entry);
                        if (sub.Length == 0)
                            continue;
                        counts.TryGetValue(sub, out var n);
                        counts[sub] = n + 1;
                    }
                    acc[cat] = counts
                        .OrderByDescending(kv => kv.Value)
                        .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                        .ToList();
                }
                _facets = acc;
                return _facets;
            }
        }

        public object Status()
        {
            return new
            {
                ready = Ready,
                error = _loadError,
                pvf_path = _archivePath,
                file_count = _archive?.FileCount ?? 0,
                equipment_count = _equipmentPaths.Count,
                stackable_count = _stackablePaths.Count,
                name_index_ready = NameIndexReady,
                name_index_building = _building,
                name_index_done = _buildDone,
                name_index_total = _buildTotal,
                name_index_error = _buildError,
                name_index_count = _names.Count,
                cache_file = CacheFile,
            };
        }
    }
}
