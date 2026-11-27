using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace GmTool90CN
{
    /// <summary>
    /// 115 版（DFO 115 单机服）GM 工具界面的移植适配层，服务于 /v3/ 页面。
    ///
    /// 为什么是"移植界面"而不是"直接编译原版"：
    ///   1. 原版 cmd/gmtool 的存储层只认 SQLite / PostgreSQL（go.mod 里没有 MySQL 驱动，
    ///      存档是 local.json 指向的 *.db 单文件），本机服务端是 MySQL 8.4 的 dnf_* 表；
    ///   2. 原版物品目录要求 115 版 PVF 布局（list/(r)equipment.lst 等），
    ///      本机 90CN 的 Script.pvf 里没有该文件，实测报
    ///      "pvf file not found: list/(r)equipment.lst"。
    ///   所以原版可以编译（实测产出 23 MB exe），但无法连本机数据。
    ///
    /// 本文件只做一件事：把 115 前端使用的 /api/* 契约，映射到本工具已验证的
    /// GmService90 / ItemCatalog / ExpTableProvider 调用上。写入路径与 /v2 完全一致，
    /// 因此发点券、发金币、发物品、改等级的行为与既有页面没有第二套实现。
    /// </summary>
    public static class V3Endpoints
    {
        private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// 90CN PVF 的品级序号语义（0 起，共 7 档）：
        /// 0 普通 · 1 高级 · 2 稀有 · 3 神器 · 4 史诗 · 5 勇者 · 6 传说。
        /// 颜色按游戏实际：神器粉、史诗金黄、勇者棕、传说橙红。
        /// </summary>
        private static readonly string[] RarityLabels =
        {
            "普通", "高级", "稀有", "神器", "史诗", "勇者", "传说",
        };

        /// <summary>一级分类的中文名（与 /v2 的 items.js 保持同一套叫法）。</summary>
        private static readonly (string Key, string Label)[] CategoryLabels =
        {
            ("weapon", "武器"), ("armor", "防具"), ("accessory", "首饰"), ("special", "特殊装备"),
            ("title", "称号"), ("avatar", "装扮"), ("pet", "宠物"), ("pet-equipment", "宠物装备"),
            ("consumable", "消耗品"), ("material", "材料"), ("other", "其他"),
        };

        public static void Map(WebApplication app, GmConfig90 config, ItemCatalog catalog,
            ExpTableProvider expTable, GmService90 service, NpkIconService iconService,
            CharacterPortraitService portraitService)
        {
            var professions = new ProfessionCatalog90(catalog);
            var skillMeta = new SkillMetaCatalog90(catalog);
            var auditPath = ResolveAuditPath(config);

            // ---------- 账号 / 角色 ----------

            app.MapGet("/api/v3/overview", () =>
            {
                var accounts = new List<object>();
                foreach (var row in Parse(service.ListAccounts()).RootElement.GetProperty("accounts").EnumerateArray())
                {
                    var id = Str(row, "account_id");
                    var loginName = Str(row, "username");
                    var representative = Str(row, "represent_name");
                    accounts.Add(new
                    {
                        id,
                        // 账号栏显示登录账号名（dnf_login_accounts.username），不是代表角色名。
                        username = loginName.Length > 0 ? loginName : representative,
                        represent_name = representative,
                        cera = Num(row, "cera"),
                        character_count = Num(row, "character_count"),
                    });
                }

                return Results.Json(new
                {
                    success = true,
                    accounts,
                    items = IndexedItems(catalog),
                    grade_cap = EffectiveLevelCap(config, expTable),
                    // 桌面版直接显示真实 MySQL 目标，而不是那个 dnf90.db 占位文件路径。
                    engine = "MySQL " + MySqlCompat.MySqlTarget.Current.Database,
                    root = MySqlCompat.MySqlTarget.Current.Endpoint,
                    pvf = config.PvfPath,
                    operator_name = "gm-tool",
                });
            });

            app.MapGet("/api/v3/characters", (string account) =>
            {
                var document = Parse(service.ListCharacters(account));
                var characters = new List<object>();
                foreach (var row in document.RootElement.GetProperty("characters").EnumerateArray())
                {
                    var job = Num(row, "job");
                    var growType = Num(row, "grow_type");
                    characters.Add(new
                    {
                        id = Str(row, "character_id"),
                        name = Str(row, "name"),
                        className = ClassName(professions, job, growType),
                        profession = growType,
                        job,
                        level = Num(row, "level"),
                        experience = Num(row, "exp"),
                        gold = Num(row, "gold"),
                    });
                }

                return Results.Json(new
                {
                    success = true,
                    characters,
                    cera = AccountCera(service, account),
                });
            });

            app.MapGet("/api/v3/character", (string id) =>
            {
                var row = FindCharacter(service, id);
                if (row == null)
                    return Results.Json(new { success = false, error = "角色不存在: " + id }, statusCode: 404);

                var character = row.Value;
                var job = Num(character, "job");
                var growType = Num(character, "grow_type");
                var bag = new List<object>();
                foreach (var item in Parse(service.ListItems(id, true)).RootElement.GetProperty("items").EnumerateArray())
                {
                    var segment = Str(item, "slot_segment");
                    bag.Add(new
                    {
                        slot = Str(item, "entry_key"),
                        collection = Str(item, "collection"),
                        template = Num(item, "item_id"),
                        name = Str(item, "name"),
                        count = Num(item, "count"),
                        worn = segment == "穿戴中",
                        segment,
                        type_label = Str(item, "type_label"),
                        rarity = Num(item, "rarity"),
                    });
                }

                var account = Str(character, "account_id");
                return Results.Json(new
                {
                    success = true,
                    character = new
                    {
                        id = Str(character, "character_id"),
                        name = Str(character, "name"),
                        className = ClassName(professions, job, growType),
                        profession = growType,
                        job,
                        slot = Num(character, "slot"),
                        level = Num(character, "level"),
                        experience = Num(character, "exp"),
                        gold = Num(character, "gold"),
                        // 额外装备栏位图：0x01 辅助装备 / 0x02 魔法石 / 0x10 耳环
                        ex_equip_slot = Num(character, "ex_equip_slot_stat"),
                    },
                    account,
                    cera = AccountCera(service, account),
                    summary = new
                    {
                        level = Num(character, "level"),
                        experience = Num(character, "exp"),
                        skill_points = new[] { Num(character, "total_sp"), Num(character, "remaining_sp") },
                        technique_points = new[] { Num(character, "total_tp"), Num(character, "remaining_tp") },
                        synced_level = Num(character, "synced_level"),
                        fatigue = Num(character, "fatigue"),
                        fatigue_limit = Num(character, "fatigue_limit"),
                        revive_coin = Num(character, "revive_coin"),
                        level_cap = EffectiveLevelCap(config, expTable),
                    },
                    bag,
                });
            });

            // ---------- 穿戴 / 时装（纸娃娃分槽数据） ----------
            // 与 v2 /api/v2/characters/visuals 同一判据：dnf_equipment_entries 里
            // slot 0..11 且 PVF 类型是 [avatar] 的算「已穿时装」，其余算「装备」。
            app.MapGet("/api/v3/character-visual", (string id) =>
            {
                id = (id ?? "").Trim();
                if (id.Length == 0)
                    return Results.Json(new { success = false, error = "缺少角色 id" }, statusCode: 400);

                var wear = new List<object>();
                var avatars = new List<object>();
                var characterId = id;
                using (var conn = OpenReadOnly(config))
                {
                    try
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = @"SELECT character_id, entry_key, slot_index, item_id
FROM dnf_equipment_entries
WHERE character_id = @cid
ORDER BY slot_index;";
                        cmd.Parameters.AddWithValue("@cid", characterId);
                        using var reader = cmd.ExecuteReader();
                        while (reader.Read())
                        {
                            var slotIndex = Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture);
                            var itemId = Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture);
                            var typeLabel = catalog.ResolveTypeFast(itemId) ?? "";
                            var typeKey = StripBrackets(typeLabel);
                            var resolved = catalog.Ready ? catalog.Resolve(itemId) : default;
                            var name = resolved.Resolved ? resolved.Name : "";
                            var rarity = resolved.Resolved ? resolved.Rarity : 0;
                            var row = new
                            {
                                slot_index = slotIndex,
                                entry_key = Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture) ?? "",
                                item_id = itemId,
                                name,
                                rarity,
                                type_label = typeLabel,
                                type_key = typeKey,
                                slot_label = SubLabel(typeKey),
                                icon_url = "/api/v3/items/" + itemId + "/icon",
                            };
                            var isAvatar = slotIndex >= 0 && slotIndex <= 11 &&
                                           typeLabel.Contains("avatar]", StringComparison.OrdinalIgnoreCase);
                            if (isAvatar) avatars.Add(row); else wear.Add(row);
                        }
                    }
                    catch (SqliteException)
                    {
                        // 旧 schema 没有穿戴表时返回空列表，不影响其他面板。
                    }
                }

                return Results.Json(new
                {
                    success = true,
                    character_id = characterId,
                    wear,
                    avatars,
                    note = "已穿装扮来自 actor-worn 槽位 0..11；背包里的时装是未穿戴部分。",
                });
            });
            // ---------- 物品目录 ----------

            app.MapGet("/api/v3/types", () =>
            {
                var facets = catalog.SubFacets();
                var types = new List<object>();
                foreach (var (key, label) in CategoryLabels)
                {
                    facets.TryGetValue(key, out var children);
                    var childList = children ?? new List<KeyValuePair<string, int>>();
                    types.Add(new
                    {
                        key,
                        label,
                        count = childList.Sum(x => x.Value),
                        children = childList.Select(x => new { key = x.Key, label = SubLabel(x.Key), count = x.Value }).ToList(),
                    });
                }

                return Results.Json(new { success = true, ready = catalog.NameIndexReady, types });
            });

            app.MapGet("/api/v3/filters", () =>
            {
                var facets = catalog.SubFacets();
                var equipmentCategories = new[] { "weapon", "armor", "accessory", "special" };
                var slots = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var category in equipmentCategories)
                {
                    if (!facets.TryGetValue(category, out var children))
                        continue;
                    foreach (var pair in children)
                    {
                        slots.TryGetValue(pair.Key, out var current);
                        slots[pair.Key] = current + pair.Value;
                    }
                }

                var bands = new[]
                {
                    (Min: 1, Max: 15), (Min: 16, Max: 30), (Min: 31, Max: 45), (Min: 46, Max: 60),
                    (Min: 61, Max: 75), (Min: 76, Max: 90), (Min: 91, Max: 105), (Min: 106, Max: 130),
                };

                return Results.Json(new
                {
                    success = true,
                    ready = catalog.NameIndexReady,
                    equipment = slots.Values.Sum(),
                    slot_covered = slots.Values.Sum(),
                    slots = slots.OrderByDescending(x => x.Value)
                        .Select(x => new { key = x.Key, label = SubLabel(x.Key), count = x.Value }).ToList(),
                    levels = bands.Select(b => new
                    {
                        min = b.Min,
                        max = b.Max,
                        label = b.Min + "-" + b.Max,
                    }).ToList(),
                    // 0 就是「普通」，7 档全给（之前把 0 当未标注剔掉，导致整行错位）。
                    rarities = RarityLabels.Select((label, index) => new
                    {
                        key = index.ToString(CultureInfo.InvariantCulture),
                        label,
                    }).ToList(),
                    rarity_source = "PVF 的 [rarity] 字段（0 普通 … 5 勇者，6 传说）",
                });
            });

            // 「初始职业」下拉框数据源：名称索引里 [usable job] 出现过的职业键。
            app.MapGet("/api/v3/jobs", () =>
            {
                var jobs = catalog.GetJobFacets()
                    .Select(f => new { key = f.Key, label = JobLabel(f.Key), count = f.Count })
                    .ToList();
                return Results.Json(new { success = true, jobs });
            });

            app.MapGet("/api/v3/items", (string q, string type, string slot, string level_min, string level_max,
                string rarity, int? limit, int? offset, string types, string job) =>
            {
                var rarityValue = -1;
                if (!string.IsNullOrWhiteSpace(rarity))
                {
                    if (!int.TryParse(rarity, NumberStyles.Integer, CultureInfo.InvariantCulture, out rarityValue)
                        || rarityValue < 0 || rarityValue >= RarityLabels.Length)
                    {
                        return Results.Json(new { success = false, error = "rarity 只能是品级序号 0~6 或留空" }, statusCode: 400);
                    }
                }

                // 空字符串按未填处理（int? 绑定会把 level_min= 解析成 400）。
                var minimum = int.TryParse(level_min, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMin) ? parsedMin : 0;
                var maximum = int.TryParse(level_max, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMax) ? parsedMax : 0;
                if (minimum > 0 && maximum > 0 && minimum > maximum)
                    return Results.Json(new { success = false, error = "level_min 不能大于 level_max" }, statusCode: 400);

                var take = Math.Clamp(limit ?? 60, 1, 200);
                var skip = Math.Max(0, offset ?? 0);
                // 页签预设的多类型（如 装备=weapon,armor,accessory,special）优先于单个 type。
                var categories = !string.IsNullOrWhiteSpace(types)
                    ? types.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : string.IsNullOrWhiteSpace(type) || type == "all"
                        ? Array.Empty<string>()
                        : new[] { type };

                var page = catalog.SearchByNamePage(q ?? "", skip, take, categories, rarityValue,
                    null, string.IsNullOrWhiteSpace(slot) || slot == "all" ? null : slot, minimum, maximum,
                    string.IsNullOrWhiteSpace(job) || job == "all" ? null : job);

                // SearchByNamePage 只填了搜索需要的字段（id/名称/类型/品级）。
                // 展示与筛选还要最低等级、品级值、堆叠上限，因此对命中的这 60 条按需解析单条 PVF。
                var items = new List<object>();
                foreach (var hit in page.Items)
                {
                    var info = catalog.Ready ? catalog.Resolve(hit.Id) : hit;
                    // 二级分类（太刀/上衣/光环…）只在名称索引里，单条 Resolve 不带，用命中项补。
                    var slotKey = !string.IsNullOrEmpty(hit.Sub) ? hit.Sub : StripBrackets(hit.TypeLabel);
                    items.Add(new
                    {
                        id = info.Id,
                        name = info.Name,
                        name_en = (string)null,
                        level = info.MinimumLevel,
                        rarity = info.Rarity,
                        rarity_label = RarityLabels[Math.Clamp(info.Rarity, 0, RarityLabels.Length - 1)],
                        grade = info.Grade,
                        slot = slotKey,
                        slot_label = SubLabel(slotKey),
                        type_label = info.TypeLabel,
                        kind = info.Kind,
                        kind_label = info.IsEquipment ? "装备" : "堆叠",
                        stack_limit = info.StackLimit,
                        // 有图标（PVF 里带 icon 路径且 NPK 已加载）才给 URL，避免死链接。
                        icon_url = info.IconIndex >= 0 && info.IconPath.Length > 0 && iconService.Ready
                            ? "/api/v3/items/" + info.Id + "/icon"
                            : null,
                        grantable = true,
                    });
                }

                return Results.Json(new
                {
                    success = true,
                    items,
                    count = items.Count,
                    total = page.Total,
                    offset = skip,
                    limit = take,
                    name_index_ready = catalog.NameIndexReady,
                });
            });

            // ---------- 写入 ----------

            app.MapPost("/api/v3/grant", (V3GrantRequest body) =>
            {
                body ??= new V3GrantRequest();
                var account = (body.Account ?? "").Trim();
                var character = (body.Character ?? "").Trim();
                var reason = (body.Reason ?? "").Trim();
                if (reason.Length == 0)
                    reason = "GM 工具发放";
                if (account.Length == 0)
                    return Results.Json(new { success = false, error = "缺少账号" }, statusCode: 400);

                var hasItems = (body.Items ?? new List<V3GrantItem>())
                    .Any(x => x != null && x.Template > 0 && x.Amount > 0);
                if (body.Cera == 0 && body.Gold == 0 && !hasItems)
                    return Results.Json(new { success = false, error = "没有可发放的内容" }, statusCode: 400);
                if ((body.Gold != 0 || hasItems) && character.Length == 0)
                    return Results.Json(new { success = false, error = "金币和物品必须指定角色" }, statusCode: 400);

                var receipt = new List<object>();
                if (body.Cera != 0)
                    receipt.Add(new { kind = "cera", result = service.AdjustCera(account, body.Cera, null) });
                if (body.Gold != 0)
                    receipt.Add(new { kind = "gold", result = service.AdjustGold(character, body.Gold, null) });
                foreach (var item in body.Items ?? new List<V3GrantItem>())
                {
                    if (item == null || item.Template <= 0 || item.Amount <= 0)
                        continue;
                    receipt.Add(new
                    {
                        kind = "item",
                        template = item.Template,
                        amount = item.Amount,
                        upgrade = item.Upgrade ?? 0,
                        amplify = item.Amplify ?? 0,
                        result = service.GrantItem(new GrantItemRequest
                        {
                            CharacterId = character,
                            ItemId = item.Template,
                            Count = item.Amount,
                            UpgradeLevel = item.Upgrade,
                            AmplifyType = item.Amplify,
                            ForgeLevel = item.Forge,
                        }),
                    });
                }

                AppendAudit(auditPath, new
                {
                    at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    account,
                    character,
                    reason,
                    gold = body.Gold,
                    cera = body.Cera,
                    items = (body.Items ?? new List<V3GrantItem>()).Where(x => x != null && x.Template > 0)
                        .Select(x => new
                        {
                            template = x.Template,
                            amount = x.Amount,
                            upgrade = x.Upgrade ?? 0,
                            amplify = x.Amplify ?? 0,
                            forge = x.Forge ?? 0,
                        }).ToList(),
                });

                return Results.Json(new
                {
                    success = true,
                    applied = true,
                    message = "发放成功。",
                    receipt,
                    note = "游戏内角色如果正在线上，需要重新选择角色（或小退再进）才能看到新的金币/点券/物品。",
                });
            });

            app.MapPost("/api/v3/level", (V3LevelRequest body) =>
            {
                body ??= new V3LevelRequest();
                var level = body.Level;
                if (level < 1)
                    return Results.Json(new { success = false, error = "等级必须大于 0" }, statusCode: 400);
                var cap = EffectiveLevelCap(config, expTable);
                if (cap > 0 && level > cap)
                    return Results.Json(new { success = false, error = $"等级上限是 {cap}，不能设为 {level}（config.ini 的 level_cap 可调）" }, statusCode: 400);
                var result = service.SetLevel(body.Character, level);
                AppendAudit(auditPath, new
                {
                    at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    account = body.Account ?? "",
                    character = body.Character ?? "",
                    reason = string.IsNullOrWhiteSpace(body.Reason) ? "GM 调整等级" : body.Reason,
                    level,
                });
                return Results.Json(new { success = true, applied = true, message = "等级已调整。", result });
            });

            app.MapPost("/api/v3/sp", (V3SpRequest body) =>
            {
                body ??= new V3SpRequest();
                var result = service.SetSpTp(body.Character, body.Sp, body.Tp);
                return Results.Json(new { success = true, applied = true, message = "技能点已写入。", result });
            });

            // ---------- 角色进阶：转职 / 觉醒、额外装备栏 ----------

            // PVF 的 character/character.lst + *.chr 解析结果：job / 转职分支 / 觉醒阶段全表。
            // grow_type 编码与服端一致：低 4 位 = 转职分支，高 4 位 = 觉醒阶段。
            app.MapGet("/api/v3/professions", () =>
            {
                try
                {
                    return Results.Json(professions.Snapshot());
                }
                catch (Exception ex)
                {
                    return Results.Json(
                        new { success = false, error = ex.GetBaseException().Message },
                        statusCode: 500);
                }
            });

            app.MapPost("/api/v3/advance", (V3AdvanceRequest body) =>
            {
                body ??= new V3AdvanceRequest();
                var character = (body.Character ?? "").Trim();
                if (character.Length == 0)
                    return Results.Json(new { success = false, error = "缺少角色" }, statusCode: 400);

                // 先按 PVF 校验：不支持的 job/branch/awakening 组合会写出一个客户端渲染不了的职业，
                // 表现是角色进图后职业动画缺失，所以这里必须硬拦。
                if (!professions.IsSupported(body.Job, body.GrowType, out var className, out var supportError))
                    return Results.Json(new { success = false, error = supportError }, statusCode: 400);

                // 自动学习技能：PVF character/*.chr 里写死了各分支 / 觉醒阶段的免费授技，
                // 服务端靠 profession.ApplySkillTransition 在任务转职时落库；GM 工具直接改库
                // 会绕过它，表现为觉醒后一觉主动技能在技能树里学不了。这里把同一套授技补上。
                var grants = professions.GrantsFor(body.Job, body.GrowType, out var grantError);
                if (grants.Count == 0)
                    return Results.Json(
                        new { success = false, error = "读取 PVF 授技表失败：" + grantError },
                        statusCode: 400);

                var result = service.SetProfession(
                    character, body.Job, body.GrowType, grants,
                    (skillId, characterLevel) => skillMeta.FixedLevel(body.Job, skillId, characterLevel));
                AppendAudit(auditPath, new
                {
                    at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    account = body.Account ?? "",
                    character,
                    reason = "GM 转职 / 觉醒（含授技初始化）",
                    job = body.Job,
                    grow_type = body.GrowType,
                    granted = grants.Count,
                });
                return Results.Json(new
                {
                    success = true,
                    applied = true,
                    message = "职业已改为 " + className + "，自动学习技能已按 PVF 对齐（本职业共 " + grants.Count + " 个）。",
                    class_name = className,
                    result,
                    skill_sync = result.GetType().GetProperty("skill_sync")?.GetValue(result),
                    note = "一觉 / 二觉的主动与被动技能在 PVF 里是自动学习的，已直接写入技能表；" +
                        "角色如果正在线上，需要重新选择角色（或小退再进）才生效。",
                });
            });

            // 手动补授：给历史上用旧版 GM 工具觉醒过的角色补一觉技能。
            // 只增不减，不删已学技能、不动剩余 SP/TP。
            app.MapPost("/api/v3/skills/sync", (V3CharacterRequest body) =>
            {
                body ??= new V3CharacterRequest();
                var character = (body.Character ?? "").Trim();
                if (character.Length == 0)
                    return Results.Json(new { success = false, error = "缺少角色" }, statusCode: 400);

                var row = FindCharacter(service, character);
                if (row == null)
                    return Results.Json(new { success = false, error = "角色不存在: " + character }, statusCode: 404);

                var job = (int)Num(row.Value, "job");
                var growType = (int)Num(row.Value, "grow_type");
                var grants = professions.GrantsFor(job, growType, out var grantError);
                if (grants.Count == 0)
                    return Results.Json(
                        new { success = false, error = "读取 PVF 授技表失败：" + grantError },
                        statusCode: 400);

                var result = service.SyncCurrentSkills(
                    character, grants,
                    (skillId, characterLevel) => skillMeta.FixedLevel(job, skillId, characterLevel));
                AppendAudit(auditPath, new
                {
                    at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    account = body.Account ?? "",
                    character,
                    reason = "GM 补授职业自动技能",
                    job,
                    grow_type = growType,
                    granted = grants.Count,
                });
                return Results.Json(new
                {
                    success = true,
                    applied = true,
                    message = "已按当前职业补授 " + grants.Count + " 个自动学习技能。",
                    result,
                    note = "只补不改：已学技能等级取高，不会删除或降级，也不消耗 SP。",
                });
            });

            app.MapPost("/api/v3/ex-slots", (V3ExSlotRequest body) =>
            {
                body ??= new V3ExSlotRequest();
                var character = (body.Character ?? "").Trim();
                if (character.Length == 0)
                    return Results.Json(new { success = false, error = "缺少角色" }, statusCode: 400);

                var slot = (body.Slot ?? "").Trim().ToLowerInvariant();
                var mask = slot switch
                {
                    "support" => 0x01,
                    "magic_stone" => 0x02,
                    "earring" => 0x10,
                    "all" => 0x01 | 0x02 | 0x10,
                    _ => 0,
                };
                if (mask == 0)
                    return Results.Json(
                        new { success = false, error = "slot 只能是 support / magic_stone / earring / all" },
                        statusCode: 400);

                var result = service.UnlockExEquipSlots(character, mask);
                return Results.Json(new
                {
                    success = true,
                    applied = true,
                    message = "装备栏已开启。",
                    result,
                    note = "角色如果正在线上，需要重新选择角色（或小退再进）才会看到新栏位。",
                });
            });

            app.MapPost("/api/v3/bag-delete", (V3BagRefRequest body) =>
            {
                body ??= new V3BagRefRequest();
                var character = (body.Character ?? "").Trim();
                if (character.Length == 0)
                    return Results.Json(new { success = false, error = "缺少角色" }, statusCode: 400);
                if (string.IsNullOrWhiteSpace(body.EntryKey))
                    return Results.Json(new { success = false, error = "缺少 entry_key" }, statusCode: 400);
                var result = service.DeleteInventoryItem(character, new InventoryRef
                {
                    Collection = body.Collection ?? "",
                    EntryKey = body.EntryKey,
                });
                return Results.Json(new { success = true, applied = true, message = "已删除该条目。", result });
            });

            app.MapPost("/api/v3/bag-clear", (V3CharacterRequest body) =>
            {
                body ??= new V3CharacterRequest();
                var character = (body.Character ?? "").Trim();
                if (character.Length == 0)
                    return Results.Json(new { success = false, error = "缺少角色" }, statusCode: 400);
                var result = service.ClearInventory(character);
                return Results.Json(new { success = true, applied = true, message = "背包已清空。", result });
            });

            // ---------- 物品图标（NPK 解码，与主工具同一实现） ----------

            app.MapGet("/api/v3/items/{id:long}/icon", (long id) =>
            {
                var info = catalog.Resolve(id);
                if (!info.Resolved)
                    return Results.NotFound(new { success = false, error = "物品不存在: " + id });
                if (!iconService.TryRender(info, out var icon))
                    return Results.NotFound(new
                    {
                        success = false,
                        error = icon.Error,
                        item_id = id,
                        icon_path = info.IconPath,
                        icon_index = info.IconIndex,
                    });
                return Results.File(icon.PngPath, "image/png");
            });

            // ---------- 单件物品详情（试穿清单 / 悬浮提示用） ----------

            app.MapGet("/api/v3/items/{id:long}", (long id) =>
            {
                var info = catalog.Resolve(id);
                if (!info.Resolved)
                    return Results.NotFound(new { success = false, error = "物品不存在: " + id });
                var slotKey = !string.IsNullOrEmpty(info.Sub) ? info.Sub : StripBrackets(info.TypeLabel);
                return Results.Json(new
                {
                    success = true,
                    id = info.Id,
                    name = info.Name,
                    kind = info.Kind,
                    kind_label = info.IsEquipment ? "装备" : "堆叠",
                    rarity = info.Rarity,
                    rarity_label = RarityLabels[Math.Clamp(info.Rarity, 0, RarityLabels.Length - 1)],
                    type_label = info.TypeLabel,
                    type_label_cn = SubLabel(StripBrackets(info.TypeLabel)),
                    slot_label = SubLabel(slotKey),
                    level = info.MinimumLevel,
                    grade = info.Grade,
                    durability = info.Durability,
                    stack_limit = info.StackLimit,
                    weight = info.Weight,
                    price = info.Price,
                    usable_job = info.UsableJob,
                    attach_type = info.AttachType,
                    description = info.Description,
                    detail_description = info.DetailDescription,
                    flavor_text = info.FlavorText,
                    stats = info.BuildStats(),
                    effects = info.Effects.ConvertAll(e => (object)new
                    {
                        label = e.Label,
                        value = e.Value,
                        condition = e.Condition,
                    }),
                    booster_items = info.BoosterItems.ConvertAll(b => (object)new
                    {
                        item_id = b.ItemId,
                        name = b.Name,
                        min_count = b.MinCount,
                        max_count = b.MaxCount,
                    }),
                    icon_url = info.IconIndex >= 0 && info.IconPath.Length > 0 && iconService.Ready
                        ? "/api/v3/items/" + info.Id + "/icon"
                        : null,
                });
            });

            // ---------- 角色外观（纸娃娃合成：武器 + 时装 + 肤色） ----------

            // try_item：试穿，支持逗号分隔多件（如 try_item=101500864,102300123）。
            // 只把物品在内存里叠进纸娃娃，不写库。
            app.MapGet("/api/v3/characters/{id}/portrait", (string id, int? frame, string try_item) =>
            {
                if (!portraitService.TryRender(id, frame ?? -1, out var portrait, ParseTryItems(try_item)))
                    return Results.NotFound(new { success = false, error = portrait.Error, character_id = id });
                return Results.File(portrait.PngPath, "image/png");
            });

            app.MapGet("/api/v3/characters/{id}/portrait-meta", (string id, int? frame, string try_item) =>
            {
                if (!portraitService.TryRender(id, frame ?? -1, out var portrait, ParseTryItems(try_item)))
                    return Results.NotFound(new { success = false, error = portrait.Error, character_id = id });
                return Results.Json(new
                {
                    success = true,
                    character_id = portrait.CharacterId,
                    job = portrait.Job,
                    frame_index = portrait.FrameIndex,
                    weapon_item_id = portrait.WeaponItemId,
                    avatar_items = portrait.AvatarItemCount,
                    avatar_rendered_items = portrait.AvatarRenderedItemCount,
                    avatar_layers = portrait.AvatarLayerCount,
                    layer_count = portrait.LayerCount,
                    width = portrait.Width,
                    height = portrait.Height,
                });
            });

            // ---------- 设置（NPK / PVF / 服务端连接） ----------

            app.MapGet("/api/v3/settings", () => Results.Json(SettingsPayload(config, catalog, iconService)));

            // 「浏览…」：网页弹不出系统对话框，回到 WinForms 线程开原生窗口。
            app.MapGet("/api/v3/settings/pick", (string kind, string hint) =>
            {
                if (!NativePicker.Available)
                    return Results.Json(new
                    {
                        success = false,
                        error = "当前运行方式不支持系统文件对话框，请在桌面版里点「浏览…」，或直接把路径粘进输入框。",
                    }, statusCode: 400);

                var kindKey = (kind ?? "").Trim().ToLowerInvariant();
                switch (kindKey)
                {
                    case "pvf":
                        {
                            var picked = NativePicker.PickFile("选择物品索引用的 Script.pvf",
                                "PVF 文件 (*.pvf)|*.pvf|所有文件 (*.*)|*.*", hint ?? config.PvfPath);
                            if (picked.Length == 0)
                                return Results.Json(new { success = false, error = "已取消选择" }, statusCode: 400);
                            return Results.Json(new { success = true, path = picked, kind = kindKey });
                        }
                    case "npk":
                    case "folder":
                        {
                            var picked = NativePicker.PickFolder("选择客户端 ImagePacks2 文件夹", hint ?? config.NpkPath);
                            if (picked.Length == 0)
                                return Results.Json(new { success = false, error = "已取消选择" }, statusCode: 400);
                            return Results.Json(new { success = true, path = picked, kind = kindKey });
                        }
                    default:
                        return Results.Json(new { success = false, error = "未知的 kind: " + kindKey }, statusCode: 400);
                }
            });

            // 本地 PVF：不从服务端取，直接指定一个 Script.pvf 用来建物品索引。
            app.MapPost("/api/v3/settings/pvf", (V3PvfRequest body) =>
            {
                body ??= new V3PvfRequest();
                var path = (body.Path ?? "").Trim().Trim('"');
                if (path.Length == 0)
                    return Results.Json(new { success = false, error = "请填写 Script.pvf 的完整路径" }, statusCode: 400);
                if (!File.Exists(path))
                    return Results.Json(new { success = false, error = "找不到文件：" + path }, statusCode: 400);
                if (!path.EndsWith(".pvf", StringComparison.OrdinalIgnoreCase))
                    return Results.Json(new { success = false, error = "这不是 .pvf 文件：" + Path.GetFileName(path) }, statusCode: 400);

                config.SetPvfPath(path);
                config.Save();

                // 换档要真读一遍：成功就顺带把经验表也换成新档的，等级上限才不会错位。
                catalog.EnsureLoaded(config.PvfPath);
                if (catalog.Ready)
                    expTable.EnsureLoaded(catalog.Archive, out _);

                var cacheHit = catalog.Ready && catalog.ReloadNameIndexCache();
                var payload = SettingsPayload(config, catalog, iconService);
                payload["needs_build"] = catalog.Ready && !catalog.NameIndexReady && !catalog.NameIndexBuilding;
                payload["message"] = !catalog.Ready
                    ? "PVF 已保存，但解析失败：" + (catalog.LoadError ?? "未知原因")
                    : cacheHit
                        ? "PVF 已切换，名称索引直接命中本地缓存。"
                        : "PVF 已切换（装备 " + catalog.EquipmentCount + " / 堆叠 " + catalog.StackableCount +
                          "）。名称索引需要按新档重建，点「构建物品索引」开始（约 1–3 分钟）。";
                return Results.Json(payload);
            });

            app.MapPost("/api/v3/settings/npk", (V3NpkRequest body) =>
            {
                body ??= new V3NpkRequest();
                var path = (body.Path ?? "").Trim().Trim('"');
                if (path.Length == 0)
                    return Results.Json(new { success = false, error = "请填写 NPK 所在文件夹路径" }, statusCode: 400);
                if (!Directory.Exists(path))
                    return Results.Json(new { success = false, error = "目录不存在: " + path }, statusCode: 400);

                config.SetNpkPath(path);
                iconService.Configure(config.NpkPath);
                config.Save();

                return Results.Json(new
                {
                    success = true,
                    npk_path = config.NpkPath,
                    npk_ready = iconService.Ready,
                    npk_error = iconService.Error,
                    message = iconService.Ready
                        ? "NPK 目录已更新并加载成功。"
                        : "目录已保存，但 NPK 加载失败：" + iconService.Error,
                });
            });

            // 服务端连接：把目标库指到外网 / 云服务器上的 MySQL。
            app.MapPost("/api/v3/settings/server/test", (V3ServerRequest body) =>
            {
                var cs = BuildMySqlConnection(body, out var fieldError);
                if (cs.Length == 0)
                    return Results.Json(new { success = false, error = fieldError }, statusCode: 400);

                var ok = MySqlCompat.MySqlTarget.TryProbe(cs, out var message, out var version);
                return Results.Json(new
                {
                    success = ok,
                    error = ok ? null : message,
                    message,
                    server_version = version,
                }, statusCode: ok ? 200 : 400);
            });

            app.MapPost("/api/v3/settings/server", (V3ServerRequest body) =>
            {
                body ??= new V3ServerRequest();
                var cs = BuildMySqlConnection(body, out var fieldError);
                if (cs.Length == 0)
                    return Results.Json(new { success = false, error = fieldError }, statusCode: 400);

                // test=true（默认）：先连一次，连不上就不落盘，避免把工具存成一个连不上的状态。
                var shouldTest = body.Test ?? true;
                var probeOk = true;
                var probeMessage = "";
                var serverVersion = "";
                if (shouldTest)
                {
                    probeOk = MySqlCompat.MySqlTarget.TryProbe(cs, out probeMessage, out serverVersion);
                    if (!probeOk)
                        return Results.Json(new
                        {
                            success = false,
                            error = probeMessage + "（未保存。确认能连上再点「保存并应用」，或点「仅保存」。）",
                        }, statusCode: 400);
                }

                config.SetMySqlConnection(cs);
                config.Save();
                MySqlCompat.MySqlTarget.Reload();

                var applied = MySqlCompat.MySqlTarget.TryProbe(cs, out var appliedMessage, out var appliedVersion);

                return Results.Json(new
                {
                    success = true,
                    applied,
                    message = applied
                        ? "已切换到新的服务端：" + appliedMessage
                        : "连接串已保存，但实际连接失败：" + appliedMessage,
                    server_version = appliedVersion,
                    server = ServerPayload(config),
                });
            });

            // 清空自定义连接串，回到「服务端 instance.json / 本机 3306」自动探测。
            app.MapPost("/api/v3/settings/server/reset", () =>
            {
                config.SetMySqlConnection("");
                config.Save();
                MySqlCompat.MySqlTarget.Reload();
                return Results.Json(new
                {
                    success = true,
                    message = "已清空自定义连接，恢复为自动探测本机服务端。",
                    server = ServerPayload(config),
                });
            });

            app.MapGet("/api/v3/history", (string account) =>
            {
                var rows = ReadAudit(auditPath, account, 100);
                return Results.Json(new { success = true, history = rows });
            });
        }

        // ---------- 内部辅助 ----------

        private static JsonDocument Parse(object payload) =>
            JsonDocument.Parse(JsonSerializer.Serialize(payload, JsonOpts));

        private static string Str(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var value))
                return "";
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.ToString(),
                _ => "",
            };
        }

        private static long Num(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var value))
                return 0;
            return value.ValueKind switch
            {
                JsonValueKind.Number => value.TryGetInt64(out var number) ? number : 0,
                JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
                _ => 0,
            };
        }

        private static string ClassName(ProfessionCatalog90 professions, long job, long growType)
        {
            try
            {
                if (professions.IsSupported((int)job, growType, out var name, out _) && name.Length > 0)
                    return name;
            }
            catch
            {
                // PVF 未就绪或该职业不在当前档里：退化成编号，不阻断列表。
            }

            return "职业 " + job.ToString(CultureInfo.InvariantCulture);
        }

        private static int IndexedItems(ItemCatalog catalog)
        {
            try
            {
                var status = Parse(catalog.Status()).RootElement;
                return status.TryGetProperty("name_index_count", out var value) && value.TryGetInt32(out var count)
                    ? count
                    : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static JsonElement? FindCharacter(GmService90 service, string characterId)
        {
            var document = Parse(service.ListCharacters(""));
            foreach (var row in document.RootElement.GetProperty("characters").EnumerateArray())
            {
                if (Str(row, "character_id") == characterId)
                    return row.Clone();
            }

            return null;
        }

        /// <summary>
        /// 界面上「等级上限」的实际取值。config.ini 的 level_cap（90CN = 90）优先；
        /// 若为 0 则退回 PVF 经验表的最大等级。PVF 表比版本上限高时不向上取（避免写 100）。
        /// </summary>
        private static int EffectiveLevelCap(GmConfig90 config, ExpTableProvider expTable)
        {
            var pvfMax = expTable.Ready ? expTable.MaxLevel : 0;
            if (config.LevelCap > 0)
                return pvfMax > 0 ? Math.Min(config.LevelCap, pvfMax) : config.LevelCap;
            return pvfMax;
        }

        /// <summary>只读短连接，读穿戴表用（与 CharacterPortraitService 同一套探测逻辑）。</summary>
        private static SqliteConnection OpenReadOnly(GmConfig90 config)
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = config.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();
            var conn = new SqliteConnection(cs);
            conn.Open();
            return conn;
        }

        /// <summary>设置页需要的全部状态：NPK / PVF / 服务端连接。</summary>
        private static Dictionary<string, object> SettingsPayload(GmConfig90 config, ItemCatalog catalog,
            NpkIconService iconService)
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["success"] = true,
                ["config_path"] = config.ConfigPath,
                ["npk_path"] = config.NpkPath,
                ["npk_ready"] = iconService.Ready,
                ["npk_error"] = iconService.Error,
                ["pvf_path"] = config.PvfPath,
                ["pvf_ready"] = catalog.Ready,
                ["pvf_error"] = catalog.LoadError,
                ["pvf_files"] = catalog.Archive?.FileCount ?? 0,
                ["pvf_equipment"] = catalog.EquipmentCount,
                ["pvf_stackable"] = catalog.StackableCount,
                ["pvf_name_ready"] = catalog.NameIndexReady,
                ["pvf_name_building"] = catalog.NameIndexBuilding,
                ["pvf_name_done"] = catalog.NameIndexDone,
                ["pvf_name_total"] = catalog.NameIndexTotal,
                ["pvf_name_count"] = catalog.NameCount,
                ["pvf_cache_file"] = Path.Combine(AppContext.BaseDirectory, "cache", "item_names_v3.tsv"),
                ["server"] = ServerPayload(config),
            };
        }

        /// <summary>当前实际生效的 MySQL 目标（含它是从哪来的：config.ini / instance.json / 兜底）。</summary>
        private static Dictionary<string, object> ServerPayload(GmConfig90 config)
        {
            var target = MySqlCompat.MySqlTarget.Current;
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["host"] = target.Host,
                ["port"] = target.Port,
                ["database"] = target.Database,
                ["user"] = target.User,
                ["password"] = target.Password,
                ["source"] = target.Source,
                ["custom_connection"] = config.MySqlConnection,
            };
        }

        /// <summary>表单字段 → MySQL 连接串。返回空串表示字段不全，error 里是人话。</summary>
        private static string BuildMySqlConnection(V3ServerRequest body, out string error)
        {
            error = "";
            if (body == null)
            {
                error = "请求体为空";
                return "";
            }

            var host = (body.Host ?? "").Trim();
            var database = (body.Database ?? "").Trim();
            var user = (body.User ?? "").Trim();
            var password = body.Password ?? "";
            var port = body.Port ?? 3306;

            if (host.Length == 0) { error = "请填写主机地址（IP 或域名）"; return ""; }
            if (database.Length == 0) { error = "请填写数据库名（通常是 dnf_local）"; return ""; }
            if (user.Length == 0) { error = "请填写数据库账号"; return ""; }
            if (port <= 0 || port > 65535) { error = "端口要在 1–65535 之间"; return ""; }
            if (password.IndexOf(';') >= 0)
            {
                error = "密码里不能包含分号（; ）——连接串按分号分段。请改用不含分号的密码。";
                return "";
            }

            return "Server=" + host +
                   ";Port=" + port.ToString(CultureInfo.InvariantCulture) +
                   ";Database=" + database +
                   ";User ID=" + user +
                   ";Password=" + password + ";";
        }

        private static long AccountCera(GmService90 service, string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId))
                return 0;
            foreach (var row in Parse(service.ListAccounts()).RootElement.GetProperty("accounts").EnumerateArray())
            {
                if (Str(row, "account_id") == accountId)
                    return Num(row, "cera");
            }

            return 0;
        }

        /// <summary>二级键 → 中文名（和 /v2 items.js 的 SUB_LABELS 同一套；缺失时原样显示）。</summary>
        private static string SubLabel(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return "";
            var category = CategoryLabels.FirstOrDefault(x =>
                string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
            if (category.Label != null)
                return category.Label;
            return SubLabels.TryGetValue(key, out var label) ? label : key;
        }

        /// <summary>解析 try_item 参数："101500864,102300123" → id 列表（非法段忽略）。</summary>
        private static IEnumerable<long> ParseTryItems(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return Array.Empty<long>();
            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(x => long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0)
                .Select(x => long.Parse(x, CultureInfo.InvariantCulture))
                .Distinct()
                .Take(24);   // 纸娃娃最多 12 个可换部位，留点余量
        }

        /// <summary>职业 PVF 键 → 中文显示名（未收录的原样返回）。</summary>
        private static string JobLabel(string key)
        {
            return (key ?? "").Trim().ToLowerInvariant() switch
            {
                "swordman" => "鬼剑士(男)",
                "demonic swordman" => "鬼剑士(女)",
                "at swordman" => "黑暗武士",
                "fighter" => "格斗家(女)",
                "at fighter" => "格斗家(男)",
                "gunner" => "神枪手(男)",
                "at gunner" => "神枪手(女)",
                "mage" => "魔法师(女)",
                "at mage" => "魔法师(男)",
                "creator mage" => "缔造者",
                "priest" => "圣职者(男)",
                "at priest" => "圣职者(女)",
                "thief" => "暗夜使者",
                "knight" => "守护者(骑士)",
                "demonic lancer" => "魔枪士",
                "gun blader" => "枪剑士",
                "" => "全职业",
                _ => key,
            };
        }

        /// <summary>"[katana]" / "[coat avatar]" → "katana" / "coat avatar"；无方括号时原样返回。</summary>
        private static string StripBrackets(string typeLabel)
        {
            var value = (typeLabel ?? "").Trim();
            if (value.Length > 2 && value[0] == '[' && value[^1] == ']')
                value = value[1..^1];
            return value;
        }

        private static readonly Dictionary<string, string> SubLabels = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ssword"] = "短剑", ["katana"] = "太刀", ["club"] = "钝器", ["hsword"] = "巨剑",
            ["beamsword"] = "光剑", ["knuckle"] = "手套", ["gauntlet"] = "臂铠", ["claw"] = "爪",
            ["tonfa"] = "东方棍", ["boxglove"] = "拳套", ["revolver"] = "左轮枪", ["musket"] = "步枪",
            ["bowgun"] = "手弩", ["hcannon"] = "手炮", ["automatic"] = "自动手枪", ["spear"] = "矛",
            ["pole"] = "棍棒", ["rod"] = "魔杖", ["staff"] = "法杖", ["broom"] = "扫把",
            ["cross"] = "十字架", ["rosary"] = "念珠", ["axe"] = "战斧", ["totem"] = "图腾",
            ["scythe"] = "镰刀", ["dagger"] = "匕首", ["twinsword"] = "双剑", ["wand"] = "权杖",
            ["chakraweapon"] = "苦无", ["pike"] = "长枪", ["halberd"] = "战戟", ["beamspear"] = "光枪",
            ["javelin"] = "暗矛", ["lblade"] = "长刀", ["mswd"] = "重剑", ["sblade"] = "小太刀",
            ["coreswd"] = "源力剑", ["coat"] = "上衣", ["pants"] = "下装", ["shoulder"] = "头肩",
            ["waist"] = "腰带", ["shoes"] = "鞋", ["wrist"] = "手镯", ["amulet"] = "项链",
            ["ring"] = "戒指", ["support"] = "辅助装备", ["magic stone"] = "魔法石", ["earring"] = "耳环",
            ["hat avatar"] = "帽子", ["hair avatar"] = "头部", ["face avatar"] = "脸部",
            ["breast avatar"] = "胸部", ["coat avatar"] = "上衣(装扮)", ["pants avatar"] = "下装(装扮)",
            ["waist avatar"] = "腰部", ["shoes avatar"] = "鞋(装扮)", ["skin avatar"] = "皮肤",
            ["weapon avatar"] = "武器装扮", ["aurora avatar"] = "光环", ["creature"] = "宠物",
            ["artifact red"] = "红色宠物装备", ["artifact blue"] = "蓝色宠物装备",
            ["artifact green"] = "绿色宠物装备", ["title name"] = "称号",
            // 消耗品 / 材料 / 其它：按 PVF 的 [attach type] 原词给中文，缺一个就会在
            // 类型树上显示成英文键（实测 90CN 档里有 63 个这样的二级键）。
            ["waste"] = "消耗品", ["enchant waste"] = "附魔材料", ["unlimited waste"] = "无限消耗品",
            ["waste instant item"] = "即时消耗品", ["recipe"] = "设计图", ["booster"] = "礼盒",
            ["booster selection"] = "自选礼盒", ["booster random"] = "随机礼盒", ["etc"] = "其它材料",
            ["usable cera package"] = "点券礼包", ["material expert job"] = "副职业材料",
            ["material instant item"] = "即时材料", ["upgradable legacy"] = "可升级装备(旧)",
            ["avatar emblem"] = "装扮徽章", ["quest"] = "任务品", ["cera package"] = "点券礼包(旧)",
            ["expert town potion"] = "专家城镇药剂", ["town and dungeon"] = "城镇/副本道具",
            ["disguise"] = "变身道具", ["throw"] = "投掷道具", ["couple room item"] = "情侣房道具",
            ["dye"] = "染色剂", ["cera booster"] = "点券增幅", ["auto enchant"] = "自动附魔",
            ["coupon"] = "兑换券", ["flag gem"] = "徽章宝石", ["flag"] = "徽章",
            ["random reward item"] = "随机奖励", ["contract"] = "契约", ["set"] = "套装",
            ["teleport potion"] = "传送药剂", ["gold kaleido"] = "黄金万花筒",
            ["name tag"] = "名称标签", ["support weapon"] = "辅助武器",
            ["monster tarot card"] = "怪物塔罗牌", ["quest receive"] = "任务领取券",
            ["random upgradable legacy"] = "随机可升级装备(旧)", ["auto use special buff"] = "自动使用增益",
            ["unlimited town and dungeon"] = "无限城镇/副本道具", ["upgrade limit cube"] = "强化限制方块",
            ["item upgrad buff usual upgrade"] = "强化增益(普通)", ["charm"] = "护符",
            ["avatar gift"] = "装扮礼盒", ["only effect"] = "纯特效道具", ["virtual"] = "虚拟物品",
            ["legacy"] = "旧版道具", ["multi upgradable legacy"] = "多重可升级装备(旧)",
            ["roulette buff"] = "轮盘增益", ["scale effect"] = "比例特效",
            ["global effect"] = "全局特效", ["item upgrad buff amplify upgrade"] = "增幅增益",
            ["quiz item"] = "答题道具", ["stackable legacy"] = "旧版堆叠道具",
            ["equipment effect"] = "装备特效", ["feed"] = "饲料", ["npc teleport potion"] = "NPC 传送药剂",
            ["apc legacy"] = "APC 道具(旧)", ["random disguise"] = "随机变身",
            ["random goblin upgradable legacy"] = "随机哥布林装备(旧)",
            ["random ss upgradable legacy"] = "随机史诗装备(旧)", ["stackable"] = "堆叠道具",
        };

        private static string ResolveAuditPath(GmConfig90 config)
        {
            var directory = "";
            try
            {
                directory = Path.GetDirectoryName(config.ConfigPath) ?? "";
            }
            catch
            {
                // 配置路径不可解析时退回当前目录。
            }

            if (directory.Length == 0)
                directory = Directory.GetCurrentDirectory();
            return Path.Combine(directory, "v3-grant-history.jsonl");
        }

        private static void AppendAudit(string path, object entry)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                File.AppendAllText(path, JsonSerializer.Serialize(entry, JsonOpts) + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // 审计写失败不能影响已经落库的发放，静默忽略。
            }
        }

        private static List<JsonElement> ReadAudit(string path, string account, int take)
        {
            var rows = new List<JsonElement>();
            try
            {
                if (!File.Exists(path))
                    return rows;
                var lines = File.ReadAllLines(path, Encoding.UTF8);
                for (var index = lines.Length - 1; index >= 0 && rows.Count < take; index--)
                {
                    var line = lines[index].Trim();
                    if (line.Length == 0)
                        continue;
                    JsonDocument document;
                    try
                    {
                        document = JsonDocument.Parse(line);
                    }
                    catch
                    {
                        continue;
                    }

                    var root = document.RootElement;
                    if (!string.IsNullOrWhiteSpace(account)
                        && !string.Equals(root.TryGetProperty("account", out var a) ? a.GetString() : "",
                            account, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    rows.Add(root.Clone());
                }
            }
            catch
            {
                // 审计文件损坏时返回空列表。
            }

            return rows;
        }
    }

    public sealed class V3GrantRequest
    {
        public string Account { get; set; }
        public string Character { get; set; }
        public long Gold { get; set; }
        public long Cera { get; set; }
        public string Reason { get; set; }
        public List<V3GrantItem> Items { get; set; }
    }

    public sealed class V3GrantItem
    {
        public long Template { get; set; }
        public int Amount { get; set; }
        /// <summary>强化 / 增幅等级 0-31（两者共用装备行 raw+0x0A 的低 5 位）。</summary>
        public int? Upgrade { get; set; }
        /// <summary>增幅属性：0=无 1=体力 2=精神 3=力量 4=智力。仅 Upgrade&gt;0 时有意义。</summary>
        public int? Amplify { get; set; }
        /// <summary>武器锻造等级 0-8（独立于强化，仅武器）。</summary>
        public int? Forge { get; set; }
    }

    public sealed class V3LevelRequest
    {
        public string Account { get; set; }
        public string Character { get; set; }
        public int Level { get; set; }
        public string Reason { get; set; }
    }

    public sealed class V3SpRequest
    {
        public string Character { get; set; }
        public long? Sp { get; set; }
        public long? Tp { get; set; }
    }

    public class V3CharacterRequest
    {
        public string Character { get; set; }
        public string Account { get; set; }
    }

    /// <summary>转职 / 觉醒提交体：grow_type = 觉醒阶段&lt;&lt;4 | 转职分支。</summary>
    public sealed class V3AdvanceRequest : V3CharacterRequest
    {
        public int Job { get; set; }
        public int GrowType { get; set; }
    }

    /// <summary>开启额外装备栏提交体：slot = support / magic_stone / earring / all。</summary>
    public sealed class V3ExSlotRequest : V3CharacterRequest
    {
        public string Slot { get; set; }
    }

    public sealed class V3BagRefRequest : V3CharacterRequest
    {
        public string Collection { get; set; }
        // 前端与库内统一用 entry_key（0:9 这种）；不加注解会被 camelCase 绑成 entryKey，
        // 表现为永远报「缺少 entry_key」。
        [JsonPropertyName("entry_key")]
        public string EntryKey { get; set; }
    }

    public sealed class V3NpkRequest
    {
        public string Path { get; set; }
    }

    /// <summary>设置页「本地 PVF」提交体。</summary>
    public sealed class V3PvfRequest
    {
        public string Path { get; set; }
    }

    /// <summary>设置页「服务端连接」提交体；test=false 表示只保存不先试连。</summary>
    public sealed class V3ServerRequest
    {
        public string Host { get; set; }
        public int? Port { get; set; }
        public string Database { get; set; }
        public string User { get; set; }
        public string Password { get; set; }
        public bool? Test { get; set; }
    }
}
