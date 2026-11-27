using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace GmTool90CN
{
    public sealed class CharacterPortraitService
    {
        private readonly GmConfig90 _config;
        private readonly ItemCatalog _catalog;
        private readonly NpkIconService _npk;
        private readonly object _profileSync = new();
        private readonly Dictionary<int, Profile> _dynamicProfiles = new();

        private sealed record LayerDef(
            int Z,
            string Npk,
            string Img,
            int? FrameIndex = null,
            int? PaletteIndex = null);

        private sealed record Profile(
            int Job,
            int StandFrame,
            string AnimationJob,
            string ResourcePath,
            string AvatarFilePrefix,
            string WeaponFilePrefix,
            string WeaponLayerPrefix,
            LayerDef[] BaseLayers);

        private static LayerDef L(
            int z,
            string npk,
            string img,
            int? frameIndex = null) =>
            new(z, npk, img, frameIndex);

        private static readonly Dictionary<int, Profile> Profiles = new()
        {
            [0] = new Profile(0, 90, "swordman", "swordman/equipment", "sm_", "", "",
                new[]
                {
                    L(1000,"sprite_character_swordman_equipment_avatar_skin.NPK","sprite/character/swordman/equipment/avatar/skin/sm_body0000.img"),
                    L(1400,"sprite_character_swordman_equipment_avatar_shoes.NPK","sprite/character/swordman/equipment/avatar/shoes/sm_shoes0000a.img"),
                    L(1500,"sprite_character_swordman_equipment_avatar_pants.NPK","sprite/character/swordman/equipment/avatar/pants/sm_pants0000a.img"),
                    L(1800,"sprite_character_swordman_equipment_avatar_coat.NPK","sprite/character/swordman/equipment/avatar/coat/sm_coat0000a.img"),
                    L(2000,"sprite_character_swordman_equipment_avatar_hair.NPK","sprite/character/swordman/equipment/avatar/hair/sm_hair0000a.img"),
                }),
            [11] = new Profile(11, 9, "at swordman", "swordman/atequipment", "sg_", "sg_", "at_",
                new[]
                {
                    L(400,"sprite_character_swordman_atequipment_avatar_hair.NPK","sprite/character/swordman/atequipment/avatar/hair/sg_hair0000d.img"),
                    L(500,"sprite_character_swordman_atequipment_avatar_coat.NPK","sprite/character/swordman/atequipment/avatar/coat/sg_coat0000d.img"),
                    L(900,"sprite_character_swordman_atequipment_avatar_coat.NPK","sprite/character/swordman/atequipment/avatar/coat/sg_coat0000b.img"),
                    L(1000,"sprite_character_swordman_atequipment_avatar_skin.NPK","sprite/character/swordman/atequipment/avatar/skin/sg_body0000.img"),
                    L(1150,"sprite_character_swordman_atequipment_avatar_pants.NPK","sprite/character/swordman/atequipment/avatar/pants/sg_pants0000d.img"),
                    L(1400,"sprite_character_swordman_atequipment_avatar_shoes.NPK","sprite/character/swordman/atequipment/avatar/shoes/sg_shoes0000a.img"),
                    L(1500,"sprite_character_swordman_atequipment_avatar_pants.NPK","sprite/character/swordman/atequipment/avatar/pants/sg_pants0000a.img"),
                    L(1800,"sprite_character_swordman_atequipment_avatar_coat.NPK","sprite/character/swordman/atequipment/avatar/coat/sg_coat0000a.img"),
                    L(2000,"sprite_character_swordman_atequipment_avatar_hair.NPK","sprite/character/swordman/atequipment/avatar/hair/sg_hair0000a.img"),
                    L(2300,"sprite_character_swordman_atequipment_avatar_coat.NPK","sprite/character/swordman/atequipment/avatar/coat/sg_coat0000c.img"),
                }),
            [13] = new Profile(13, 4, "demonic lancer", "demoniclancer/equipment", "dl_", "dl_", "",
                new[]
                {
                    L(900,"sprite_character_demoniclancer_equipment_avatar_coat.NPK","sprite/character/demoniclancer/equipment/avatar/coat/dl_coat0000b.img"),
                    L(1000,"sprite_character_demoniclancer_equipment_avatar_skin.NPK","sprite/character/demoniclancer/equipment/avatar/skin/dl_body0000.img"),
                    L(1300,"sprite_character_demoniclancer_equipment_avatar_pants.NPK","sprite/character/demoniclancer/equipment/avatar/pants/dl_pants0000b.img"),
                    L(1400,"sprite_character_demoniclancer_equipment_avatar_shoes.NPK","sprite/character/demoniclancer/equipment/avatar/shoes/dl_shoes0000a.img"),
                    L(1800,"sprite_character_demoniclancer_equipment_avatar_coat.NPK","sprite/character/demoniclancer/equipment/avatar/coat/dl_coat0000a.img"),
                    L(2000,"sprite_character_demoniclancer_equipment_avatar_hair.NPK","sprite/character/demoniclancer/equipment/avatar/hair/dl_hair0000a.img"),
                }),
            [14] = new Profile(14, 9, "at priest", "priest/atequipment", "pg_", "pg_", "at_",
                new[]
                {
                    L(800,"sprite_character_priest_atequipment_avatar_hair.NPK","sprite/character/priest/atequipment/avatar/hair/pg_hair0000b.img"),
                    L(900,"sprite_character_priest_atequipment_avatar_coat.NPK","sprite/character/priest/atequipment/avatar/coat/pg_coat0000b.img"),
                    L(1000,"sprite_character_priest_atequipment_avatar_skin.NPK","sprite/character/priest/atequipment/avatar/skin/pg_body0000.img"),
                    L(1150,"sprite_character_priest_atequipment_avatar_pants.NPK","sprite/character/priest/atequipment/avatar/pants/pg_pants0000d.img"),
                    L(1400,"sprite_character_priest_atequipment_avatar_shoes.NPK","sprite/character/priest/atequipment/avatar/shoes/pg_shoes0000a.img"),
                    L(1500,"sprite_character_priest_atequipment_avatar_pants.NPK","sprite/character/priest/atequipment/avatar/pants/pg_pants0000a.img"),
                    L(1800,"sprite_character_priest_atequipment_avatar_coat.NPK","sprite/character/priest/atequipment/avatar/coat/pg_coat0000a.img"),
                    L(2000,"sprite_character_priest_atequipment_avatar_hair.NPK","sprite/character/priest/atequipment/avatar/hair/pg_hair0000a.img"),
                    L(2300,"sprite_character_priest_atequipment_avatar_coat.NPK","sprite/character/priest/atequipment/avatar/coat/pg_coat0000c.img"),
                }),
        };

        public CharacterPortraitService(GmConfig90 config, ItemCatalog catalog, NpkIconService npk)
        {
            _config = config;
            _catalog = catalog;
            _npk = npk;
        }

        public bool TryRender(string characterId, int frameIndex, out CharacterPortraitResult result, IEnumerable<long> tryItemIds = null)
        {
            result = new CharacterPortraitResult { CharacterId = characterId ?? "" };
            try
            {
                characterId = (characterId ?? "").Trim();
                if (characterId.Length == 0)
                    throw new InvalidOperationException("character_id 不能为空");

                using var conn = OpenReadOnly();
                int job;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT job FROM dnf_characters WHERE character_id=@cid AND delete_flag=0";
                    cmd.Parameters.AddWithValue("@cid", characterId);
                    using var reader = cmd.ExecuteReader();
                    if (!reader.Read())
                        throw new InvalidOperationException("角色不存在: " + characterId);
                    var rawJob = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "";
                    if (!int.TryParse(rawJob, NumberStyles.Integer, CultureInfo.InvariantCulture, out job))
                        throw new InvalidOperationException("当前角色职业无法映射 NPK: " + rawJob);
                }

                if (!TryResolveProfile(job, out var profile, out var profileError))
                    throw new InvalidOperationException(profileError.Length > 0
                        ? profileError
                        : "无法从当前 PVF/NPK 推导职业纸娃娃: job=" + job);

                // Static portrait uses the actor's normal standing paper-doll frame.
                var effectiveFrame = frameIndex < 0 ? profile.StandFrame : frameIndex;

                var layers = new List<LayerDef>(profile.BaseLayers);
                long weaponItemId = 0;
                ItemInfo weapon = null;
                var wornAvatars = new List<(int Slot, ItemInfo PhysicalItem, ItemInfo RenderItem, long RenderItemId)>();
                using (var cmd = conn.CreateCommand())
                {
                    var hasEntryExtra = SqliteTableExists(conn, "dnf_equipment_entry_extra");
                    cmd.CommandText = hasEntryExtra
                        ? @"SELECT e.slot_index, e.item_id, x.extra_value
                            FROM dnf_equipment_entries e
                            LEFT JOIN dnf_equipment_entry_extra x
                              ON x.character_id=e.character_id
                             AND x.entry_key=e.entry_key
                             AND x.extra_key='clone_avatar_display_item_id'
                            WHERE e.character_id=@cid
                            ORDER BY e.slot_index"
                        : @"SELECT slot_index, item_id, NULL
                            FROM dnf_equipment_entries
                            WHERE character_id=@cid
                            ORDER BY slot_index";
                    cmd.Parameters.AddWithValue("@cid", characterId);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var slot = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                        var itemId = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                        var info = _catalog.Resolve(itemId);
                        if (info == null)
                            continue;

                        var renderItemId = itemId;
                        var renderItem = info;
                        if (!reader.IsDBNull(2))
                        {
                            var rawDisplayId = Convert.ToString(reader.GetValue(2), CultureInfo.InvariantCulture) ?? "";
                            if (long.TryParse(
                                    rawDisplayId,
                                    NumberStyles.Integer,
                                    CultureInfo.InvariantCulture,
                                    out var displayItemId) &&
                                displayItemId > 0 &&
                                displayItemId != itemId)
                            {
                                var candidate = _catalog.Resolve(displayItemId);
                                if (candidate != null &&
                                    candidate.TypeLabel.Contains("avatar]", StringComparison.OrdinalIgnoreCase))
                                {
                                    var candidateSlot = AvatarSlotForTypeLabel(candidate.TypeLabel);
                                    if (candidateSlot == slot ||
                                        string.Equals(
                                            candidate.TypeLabel,
                                            "[weapon avatar]",
                                            StringComparison.OrdinalIgnoreCase))
                                    {
                                        renderItemId = displayItemId;
                                        renderItem = candidate;
                                    }
                                }
                            }
                        }

                        if (string.Equals(info.TypeLabel, "[weapon]", StringComparison.OrdinalIgnoreCase))
                        {
                            weaponItemId = itemId;
                            weapon = info;
                            continue;
                        }

                        if (slot >= 0 && slot <= 11 &&
                            info.TypeLabel.Contains("avatar]", StringComparison.OrdinalIgnoreCase))
                            wornAvatars.Add((slot, info, renderItem, renderItemId));
                    }
                }

                var avatarRenderedItems = 0;
                var avatarLayerCount = 0;
                ItemInfo weaponAvatar = null;

                // 试穿覆盖（GM 工具）：tryItemIds 只在内存里替换同部位外观，不写库。
                // 逐件应用：武器 → 换武器；[weapon avatar] → 换武器装扮；其它 avatar → 按 PVF 类型推部位替换。
                // 同一件表里后应用的覆盖先应用的（按部位 RemoveAll + Add，天然同部位互斥）。
                foreach (var tryItemId in tryItemIds ?? Array.Empty<long>())
                {
                    if (tryItemId <= 0)
                        continue;
                    var tryItem = _catalog.Resolve(tryItemId);
                    if (tryItem == null)
                        continue;   // 物品不存在只跳过这件，别让整张预览挂掉
                    var tryLabel = tryItem.TypeLabel ?? "";
                    if (string.Equals(tryLabel, "[weapon]", StringComparison.OrdinalIgnoreCase))
                    {
                        weaponItemId = tryItemId;
                        weapon = tryItem;
                    }
                    else if (tryLabel.Contains("avatar]", StringComparison.OrdinalIgnoreCase))
                    {
                        var trySlot = string.Equals(tryLabel, "[weapon avatar]", StringComparison.OrdinalIgnoreCase)
                            ? 11
                            : AvatarSlotForTypeLabel(tryLabel);
                        if (trySlot < 0)
                            continue;   // 光环/宠物等纸娃娃不支持的类型，忽略
                        wornAvatars.RemoveAll(x => x.Slot == trySlot);
                        wornAvatars.Add((trySlot, tryItem, tryItem, tryItemId));
                    }
                    else
                    {
                        continue;   // 非时装/武器，忽略
                    }
                }

                foreach (var avatar in wornAvatars.OrderBy(x => x.Slot))
                {
                    if (string.Equals(
                            avatar.PhysicalItem?.TypeLabel,
                            "[weapon avatar]",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        weaponAvatar = avatar.RenderItem;
                        continue;
                    }

                    // Character-card preview intentionally keeps aura out of
                    // the paper-doll. Only ordinary 0..7 avatar parts plus the
                    // dedicated weapon-avatar slot participate in rendering.
                    if (avatar.Slot < 0 || avatar.Slot > 7)
                        continue;

                    // Clear/rare-clone avatars keep their own stats but borrow the
                    // appearance from clone_avatar_display_item_id. Mirror the
                    // server projection contract and render that borrowed item.
                    var avatarLayers = BuildAvatarLayers(profile, avatar.RenderItem, avatar.Slot).ToList();
                    if (avatarLayers.Count == 0)
                        continue;

                    var npkName = AvatarNpkName(profile, avatar.Slot);
                    layers.RemoveAll(x => string.Equals(x.Npk, npkName, StringComparison.OrdinalIgnoreCase));
                    layers.AddRange(avatarLayers);
                    avatarRenderedItems++;
                    avatarLayerCount += avatarLayers.Count;
                }

                var renderedWeaponAvatar = false;
                if (weaponAvatar != null)
                {
                    var weaponAvatarLayers = BuildWeaponAvatarLayers(
                        profile,
                        weaponAvatar).ToList();
                    if (weaponAvatarLayers.Count > 0)
                    {
                        layers.AddRange(weaponAvatarLayers);
                        avatarRenderedItems++;
                        avatarLayerCount += weaponAvatarLayers.Count;
                        renderedWeaponAvatar = true;
                    }
                }

                if (!renderedWeaponAvatar && weapon != null)
                    layers.AddRange(BuildWeaponLayers(profile, weapon));

                var ordered = layers
                    .OrderBy(x => x.Z)
                    .Select(x => new NpkCompositeLayer
                    {
                        NpkName = x.Npk,
                        ImgPath = x.Img,
                        FrameIndex = x.FrameIndex,
                        PaletteIndex = x.PaletteIndex,
                    })
                    .ToList();

                if (!_npk.TryRenderComposite(ordered, effectiveFrame, 4, out var composite))
                    throw new InvalidOperationException(composite.Error);

                result = new CharacterPortraitResult
                {
                    Success = true,
                    CharacterId = characterId,
                    Job = job,
                    FrameIndex = effectiveFrame,
                    WeaponItemId = weaponItemId,
                    AvatarItemCount = wornAvatars.Count,
                    AvatarRenderedItemCount = avatarRenderedItems,
                    AvatarLayerCount = avatarLayerCount,
                    LayerCount = ordered.Count,
                    PngPath = composite.PngPath,
                    Width = composite.Width,
                    Height = composite.Height,
                };
                return true;
            }
            catch (Exception ex)
            {
                result.Error = ex.GetBaseException().Message;
                return false;
            }
        }


        private bool TryResolveProfile(int job, out Profile profile, out string error)
        {
            error = "";
            if (Profiles.TryGetValue(job, out profile))
                return true;

            lock (_profileSync)
            {
                if (_dynamicProfiles.TryGetValue(job, out profile))
                    return true;
            }

            try
            {
                var archive = _catalog.Archive;
                if (archive == null)
                    throw new InvalidOperationException("PVF 尚未加载");

                var listIndex = archive.Find("character/character.lst");
                if (listIndex < 0)
                    throw new InvalidOperationException("PVF 缺少 character/character.lst");

                var listText = archive.ReadText(listIndex);
                var listMatch = Regex.Match(
                    listText ?? "",
                    @"(?:^|\s)" + Regex.Escape(job.ToString(CultureInfo.InvariantCulture)) +
                    @"\s+`([^`]+\.chr)`",
                    RegexOptions.IgnoreCase);
                if (!listMatch.Success)
                    throw new InvalidOperationException("character.lst 中找不到 job=" + job);

                var chrPath = "character/" + listMatch.Groups[1].Value.Replace('\\', '/').TrimStart('/');
                var chrIndex = archive.Find(chrPath);
                if (chrIndex < 0)
                    throw new InvalidOperationException("PVF 中找不到职业定义: " + chrPath);

                var chrText = archive.ReadText(chrIndex);
                var animationJob = ReadTaggedBacktickValue(chrText, "job");
                var bodyTemplate = ReadTaggedBacktickValue(chrText, "body image path");
                var waitingMotion = ReadTaggedBacktickValue(chrText, "waiting motion");
                if (animationJob.Length == 0 || bodyTemplate.Length == 0)
                    throw new InvalidOperationException("职业定义缺少 [job] 或 [body image path]: " + chrPath);

                var normalizedBody = bodyTemplate.Replace('\\', '/').Trim();
                var bodyMatch = Regex.Match(
                    normalizedBody,
                    @"^character/(.+?)/avatar/skin/([^/]+)$",
                    RegexOptions.IgnoreCase);
                if (!bodyMatch.Success)
                    throw new InvalidOperationException("无法解析职业 body image path: " + bodyTemplate);

                var resourcePath = bodyMatch.Groups[1].Value.ToLowerInvariant();
                var bodyFileTemplate = bodyMatch.Groups[2].Value;
                var bodyFile = Regex.Replace(
                    bodyFileTemplate,
                    @"%0?4d",
                    "0000",
                    RegexOptions.IgnoreCase);

                var prefixMatch = Regex.Match(
                    bodyFileTemplate,
                    @"^(.*?)body(?:%0?4d|\d{4})\.img$",
                    RegexOptions.IgnoreCase);
                var avatarPrefix = prefixMatch.Success ? prefixMatch.Groups[1].Value : "";

                var standFrame = 0;
                if (waitingMotion.Length > 0)
                {
                    var slash = chrPath.LastIndexOf('/');
                    var chrDir = slash >= 0 ? chrPath[..slash] : "character";
                    var aniPath = chrDir + "/" + waitingMotion.Replace('\\', '/').TrimStart('/');
                    var aniIndex = archive.Find(aniPath);
                    if (aniIndex >= 0)
                    {
                        var aniText = archive.ReadText(aniIndex);
                        var frameMatch = Regex.Match(
                            aniText ?? "",
                            @"\[IMAGE\]\s*`[^`]+`\s+(-?\d+)",
                            RegexOptions.IgnoreCase | RegexOptions.Singleline);
                        if (frameMatch.Success &&
                            int.TryParse(
                                frameMatch.Groups[1].Value,
                                NumberStyles.Integer,
                                CultureInfo.InvariantCulture,
                                out var parsedFrame) &&
                            parsedFrame >= 0)
                            standFrame = parsedFrame;
                    }
                }

                var seedProfile = new Profile(
                    job,
                    standFrame,
                    animationJob,
                    resourcePath,
                    avatarPrefix,
                    avatarPrefix,
                    "",
                    Array.Empty<LayerDef>());

                var etcLayers = BuildDefaultBaseLayersFromCharacterEtc(chrPath, seedProfile);
                var fallbackLayers = BuildDefaultBaseLayers(resourcePath, avatarPrefix, bodyFile);
                var baseLayers = MergeBaseLayersByPart(etcLayers, fallbackLayers);
                if (baseLayers.Length == 0)
                    throw new InvalidOperationException(
                        "NPK 中找不到职业基础纸娃娃资源: " + resourcePath);

                profile = seedProfile with { BaseLayers = baseLayers };

                lock (_profileSync)
                    _dynamicProfiles[job] = profile;
                return true;
            }
            catch (Exception ex)
            {
                profile = null;
                error = "职业纸娃娃自动推导失败 job=" + job + ": " + ex.GetBaseException().Message;
                return false;
            }
        }

        private LayerDef[] BuildDefaultBaseLayersFromCharacterEtc(
            string chrPath,
            Profile profile)
        {
            var archive = _catalog.Archive;
            if (archive == null || profile == null)
                return Array.Empty<LayerDef>();

            var chrName = Path.GetFileNameWithoutExtension(chrPath ?? "").Trim().ToLowerInvariant();
            if (chrName.Length == 0)
                return Array.Empty<LayerDef>();

            var etcPath = "character/characteretc/" + chrName + ".etc";
            var etcIndex = archive.Find(etcPath);
            if (etcIndex < 0)
                return Array.Empty<LayerDef>();

            var etcText = archive.ReadText(etcIndex);
            var ids = ReadDefaultEquipmentIds(etcText);
            if (ids.Count == 0)
                return Array.Empty<LayerDef>();

            var layers = new List<LayerDef>();
            foreach (var itemId in ids)
            {
                var item = _catalog.Resolve(itemId);
                if (item == null)
                    continue;

                var slot = AvatarSlotForTypeLabel(item.TypeLabel);
                if (slot < 0)
                    continue;

                if (slot == 8)
                {
                    var skin = BuildSkinLayer(profile, item);
                    if (skin != null)
                        layers.Add(skin);
                    continue;
                }

                layers.AddRange(BuildAvatarLayers(profile, item, slot));
            }

            return layers
                .GroupBy(
                    x => x.Z.ToString(CultureInfo.InvariantCulture) + "\0" + x.Npk + "\0" + x.Img,
                    StringComparer.OrdinalIgnoreCase)
                .Select(x => x.First())
                .OrderBy(x => x.Z)
                .ToArray();
        }

        private static LayerDef[] MergeBaseLayersByPart(
            IReadOnlyList<LayerDef> primary,
            IReadOnlyList<LayerDef> fallback)
        {
            var result = new List<LayerDef>();
            var seenParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddPrimary(LayerDef layer)
            {
                if (layer == null)
                    return;
                result.Add(layer);
                var part = BaseLayerPart(layer);
                if (part.Length > 0)
                    seenParts.Add(part);
            }

            foreach (var layer in primary ?? Array.Empty<LayerDef>())
                AddPrimary(layer);

            foreach (var layer in fallback ?? Array.Empty<LayerDef>())
            {
                if (layer == null)
                    continue;
                var part = BaseLayerPart(layer);
                if (part.Length > 0 && seenParts.Contains(part))
                    continue;
                result.Add(layer);
                if (part.Length > 0)
                    seenParts.Add(part);
            }

            return result
                .GroupBy(
                    x => x.Z.ToString(CultureInfo.InvariantCulture) + "\0" + x.Npk + "\0" + x.Img,
                    StringComparer.OrdinalIgnoreCase)
                .Select(x => x.First())
                .OrderBy(x => x.Z)
                .ToArray();
        }

        private static string BaseLayerPart(LayerDef layer)
        {
            var img = (layer?.Img ?? "").Replace('\\', '/').ToLowerInvariant();
            foreach (var part in new[] { "skin", "hair", "coat", "pants", "shoes", "cap", "face", "neck", "belt" })
            {
                if (img.Contains("/avatar/" + part + "/", StringComparison.Ordinal))
                    return part;
            }
            return "";
        }

        private static List<long> ReadDefaultEquipmentIds(string text)
        {
            var result = new List<long>();
            var match = Regex.Match(
                text ?? "",
                @"\[(equipment index|key value index)\]\s*`defaultEquipment`\s*(.*?)\[/\1\]",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!match.Success)
                return result;

            var values = Regex.Matches(match.Groups[2].Value, @"-?\d+")
                .Select(x => long.TryParse(
                    x.Value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var n) ? (long?)n : null)
                .Where(x => x.HasValue)
                .Select(x => x.Value)
                .ToArray();

            if (string.Equals(
                    match.Groups[1].Value,
                    "key value index",
                    StringComparison.OrdinalIgnoreCase))
            {
                // Modern characteretc files encode value/index pairs:
                // itemId slot, itemId slot, ...
                for (var i = 0; i + 1 < values.Length; i += 2)
                {
                    var itemId = values[i];
                    if (itemId > 0 && !result.Contains(itemId))
                        result.Add(itemId);
                }
            }
            else
            {
                // Legacy [equipment index] stores the item list directly.
                foreach (var itemId in values)
                {
                    if (itemId > 0 && !result.Contains(itemId))
                        result.Add(itemId);
                }
            }
            return result;
        }

        private static int AvatarSlotForTypeLabel(string typeLabel)
        {
            return (typeLabel ?? "").Trim().ToLowerInvariant() switch
            {
                "[hat avatar]" => 0,
                "[hair avatar]" => 1,
                "[face avatar]" => 2,
                "[coat avatar]" => 3,
                "[pants avatar]" => 4,
                "[shoes avatar]" => 5,
                "[breast avatar]" => 6,
                "[waist avatar]" => 7,
                "[skin avatar]" => 8,
                _ => -1,
            };
        }

        private LayerDef BuildSkinLayer(Profile profile, ItemInfo skin)
        {
            if (profile == null || skin == null ||
                string.IsNullOrWhiteSpace(skin.PvfPath) ||
                _catalog.Archive == null)
                return null;

            var idx = _catalog.Archive.Find(skin.PvfPath);
            if (idx < 0)
                return null;

            var text = _catalog.Archive.ReadText(idx);
            if (!TryReadAnimationVariationValues(
                    text,
                    profile.AnimationJob,
                    out var variationValues) ||
                variationValues.Length == 0)
                return null;

            // Skin PVFs use the final [variation] value as the concrete body
            // image number. Dark Knight's default skin, for example, is
            // [variation] 0 1000 -> sm_body1000.img.
            var skinVariation = variationValues[^1];
            if (skinVariation < 0)
                return null;

            var npkName =
                "sprite_character_" + profile.ResourcePath.Replace('/', '_') +
                "_avatar_skin.NPK";
            var file =
                profile.AvatarFilePrefix + "body" +
                skinVariation.ToString("0000", CultureInfo.InvariantCulture) +
                ".img";
            var img =
                "sprite/character/" + profile.ResourcePath +
                "/avatar/skin/" + file;

            if (!_npk.HasImg(npkName, img))
            {
                var suffix = "body" +
                             skinVariation.ToString("0000", CultureInfo.InvariantCulture) +
                             ".img";
                if (!_npk.TryFindImgBySuffix(
                        npkName,
                        "/avatar/skin/",
                        suffix,
                        out img))
                    return null;
            }

            return new LayerDef(1000, npkName, img);
        }

        private static bool TryReadAnimationVariationValues(
            string text,
            string targetJob,
            out int[] values)
        {
            values = Array.Empty<int>();
            var lines = (text ?? "").Replace("\r", "").Split('\n');
            var wanted = NormalizeJobTag(targetJob);

            for (var i = 0; i < lines.Length; i++)
            {
                if (!string.Equals(
                        lines[i].Trim(),
                        "[animation job]",
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                var tagLine = NextDataLine(lines, i + 1, out var tagIndex);
                if (tagLine == null || NormalizeJobTag(tagLine) != wanted)
                    continue;

                for (var j = tagIndex + 1; j < lines.Length; j++)
                {
                    var line = lines[j].Trim();
                    if (string.Equals(
                            line,
                            "[animation job]",
                            StringComparison.OrdinalIgnoreCase))
                        break;
                    if (!string.Equals(
                            line,
                            "[variation]",
                            StringComparison.OrdinalIgnoreCase))
                        continue;

                    var data = NextDataLine(lines, j + 1, out _);
                    if (data == null)
                        return false;

                    var parsed = Regex.Matches(data, @"-?\d+")
                        .Select(x => int.TryParse(
                            x.Value,
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var n)
                            ? (int?)n
                            : null)
                        .Where(x => x.HasValue)
                        .Select(x => x.Value)
                        .ToArray();
                    if (parsed.Length == 0)
                        return false;

                    values = parsed;
                    return true;
                }
            }

            return false;
        }

        private LayerDef[] BuildDefaultBaseLayers(
            string resourcePath,
            string avatarPrefix,
            string bodyFile)
        {
            var layers = new List<LayerDef>();
            AddDefaultBaseLayer(layers, resourcePath, "skin", bodyFile, 1000, "");
            AddDefaultBaseLayer(layers, resourcePath, "shoes", avatarPrefix + "shoes0000a.img", 1400, "0000a.img");
            AddDefaultBaseLayer(layers, resourcePath, "pants", avatarPrefix + "pants0000a.img", 1500, "0000a.img");
            AddDefaultBaseLayer(layers, resourcePath, "coat", avatarPrefix + "coat0000a.img", 1800, "0000a.img");
            AddDefaultBaseLayer(layers, resourcePath, "hair", avatarPrefix + "hair0000a.img", 2000, "0000a.img");
            return layers.ToArray();
        }

        private void AddDefaultBaseLayer(
            List<LayerDef> layers,
            string resourcePath,
            string part,
            string fileName,
            int z,
            string fallbackSuffix)
        {
            var npkName = "sprite_character_" + resourcePath.Replace('/', '_') +
                          "_avatar_" + part + ".NPK";
            var imgPath = "sprite/character/" + resourcePath + "/avatar/" +
                          part + "/" + fileName;
            if (_npk.HasImg(npkName, imgPath))
            {
                layers.Add(new LayerDef(z, npkName, imgPath));
                return;
            }

            if (fallbackSuffix.Length > 0 &&
                _npk.TryFindImgBySuffix(
                    npkName,
                    "/avatar/" + part + "/",
                    fallbackSuffix,
                    out var resolved))
                layers.Add(new LayerDef(z, npkName, resolved));
        }

        private static string ReadTaggedBacktickValue(string text, string tag)
        {
            var lines = (text ?? "").Replace("\r", "").Split('\n');
            var marker = "[" + tag + "]";
            for (var i = 0; i < lines.Length; i++)
            {
                if (!string.Equals(lines[i].Trim(), marker, StringComparison.OrdinalIgnoreCase))
                    continue;
                var data = NextDataLine(lines, i + 1, out _);
                if (data == null)
                    return "";
                var match = Regex.Match(data, @"`([^`]+)`");
                return match.Success ? match.Groups[1].Value.Trim() : data.Trim();
            }
            return "";
        }


        private IEnumerable<LayerDef> BuildAvatarLayers(Profile profile, ItemInfo avatar, int slot)
        {
            if (avatar == null || string.IsNullOrWhiteSpace(avatar.PvfPath) || _catalog.Archive == null)
                yield break;

            var part = AvatarPartForSlot(slot);
            if (part.Length == 0)
                yield break;

            var idx = _catalog.Archive.Find(avatar.PvfPath);
            if (idx < 0)
                yield break;

            var text = _catalog.Archive.ReadText(idx);
            if (!TryReadAnimationBlock(
                    text,
                    profile.AnimationJob,
                    out var variation,
                    out var paletteIndex,
                    out var layerDefs))
                yield break;

            var npkName = AvatarNpkName(profile, slot);
            foreach (var pair in layerDefs)
            {
                var key = (pair.Name ?? "").Trim();
                var match = Regex.Match(key, @"^(.*?)[_-]?([a-zA-Z])$");
                if (!match.Success)
                    continue;

                var core = match.Groups[1].Value.TrimEnd('_', '-');
                var suffix = match.Groups[2].Value.ToLowerInvariant();
                if (core.Length == 0)
                    continue;

                // Avatar PVF variation N maps to the NPK file family N*100:
                // variation 0 -> 0000, 1 -> 0100, 10 -> 1000, etc.
                var avatarVariation = checked(variation * 100);
                var file = profile.AvatarFilePrefix + core +
                           avatarVariation.ToString("0000", CultureInfo.InvariantCulture) +
                           suffix + ".img";
                var img = "sprite/character/" + profile.ResourcePath + "/avatar/" +
                          part + "/" + file;
                if (!_npk.HasImg(npkName, img))
                {
                    var suffixToken =
                        avatarVariation.ToString("0000", CultureInfo.InvariantCulture) +
                        suffix + ".img";
                    if (!_npk.TryFindImgBySuffix(
                            npkName,
                            "/avatar/" + part + "/",
                            suffixToken,
                            out img))
                        continue;
                }
                yield return new LayerDef(
                    pair.Z,
                    npkName,
                    img,
                    PaletteIndex: paletteIndex);
            }
        }

        private static string AvatarPartForSlot(int slot) => slot switch
        {
            0 => "cap",
            1 => "hair",
            2 => "face",
            3 => "coat",
            4 => "pants",
            5 => "shoes",
            6 => "neck",
            7 => "belt",
            8 => "skin",
            _ => "",
        };

        private static string AvatarNpkName(Profile profile, int slot)
        {
            var part = AvatarPartForSlot(slot);
            return part.Length == 0
                ? ""
                : "sprite_character_" + profile.ResourcePath.Replace('/', '_') +
                  "_avatar_" + part + ".NPK";
        }

        private IEnumerable<LayerDef> BuildWeaponLayers(
            Profile profile,
            ItemInfo weapon)
        {
            if (weapon == null || string.IsNullOrWhiteSpace(weapon.PvfPath) || _catalog.Archive == null)
                yield break;

            var normalizedPath = weapon.PvfPath.Replace('\\', '/');
            var match = Regex.Match(normalizedPath, @"/weapon/([^/]+)/", RegexOptions.IgnoreCase);
            if (!match.Success)
                yield break;
            var weaponDir = match.Groups[1].Value.ToLowerInvariant();

            var idx = _catalog.Archive.Find(weapon.PvfPath);
            if (idx < 0)
                yield break;
            var text = _catalog.Archive.ReadText(idx);
            if (!TryReadAnimationBlock(
                    text,
                    profile.AnimationJob,
                    out var variation,
                    out var paletteIndex,
                    out var layerDefs))
                yield break;

            foreach (var layer in BuildWeaponLayersFromDefinition(
                         profile,
                         weaponDir,
                         variation,
                         paletteIndex,
                         layerDefs))
                yield return layer;
        }

        private IEnumerable<LayerDef> BuildWeaponAvatarLayers(
            Profile profile,
            ItemInfo weaponAvatar)
        {
            if (weaponAvatar == null ||
                string.IsNullOrWhiteSpace(weaponAvatar.PvfPath) ||
                _catalog.Archive == null)
                yield break;

            var idx = _catalog.Archive.Find(weaponAvatar.PvfPath);
            if (idx < 0)
                yield break;

            var text = _catalog.Archive.ReadText(idx);
            if (!TryReadAnimationBlock(
                    text,
                    profile.AnimationJob,
                    out var variation,
                    out var paletteIndex,
                    out var layerDefs))
                yield break;

            var weaponDir = "";
            if (TryReadAnimationBacktickValue(
                    text,
                    profile.AnimationJob,
                    "expand path",
                    out var expandPath))
            {
                var match = Regex.Match(
                    expandPath.Replace('\\', '/'),
                    @"/weapon/([^/]+)/?",
                    RegexOptions.IgnoreCase);
                if (match.Success)
                    weaponDir = match.Groups[1].Value.ToLowerInvariant();
            }

            foreach (var layer in BuildWeaponLayersFromDefinition(
                         profile,
                         weaponDir,
                         variation,
                         paletteIndex,
                         layerDefs))
                yield return layer;
        }

        private IEnumerable<LayerDef> BuildWeaponLayersFromDefinition(
            Profile profile,
            string weaponDir,
            int variation,
            int paletteIndex,
            IReadOnlyList<(int Z, string Name)> layerDefs)
        {
            var resourceDir = ResolveWeaponResourceDir(profile, weaponDir, layerDefs);
            if (resourceDir.Length == 0)
                yield break;

            var renderVariation = checked(variation * 100);
            var npkName = "sprite_character_" + profile.ResourcePath.Replace('/','_') +
                          "_weapon_" + resourceDir + ".NPK";
            var variationToken =
                renderVariation.ToString("0000", CultureInfo.InvariantCulture);

            foreach (var pair in layerDefs)
            {
                var key = (pair.Name ?? "").Trim();
                if (key.Length == 0)
                    continue;

                var suffixes = WeaponLayerSuffixCandidates(profile, resourceDir, key).ToArray();
                if (suffixes.Length == 0)
                    continue;

                string img = "";
                var prefixes = new[] { profile.WeaponFilePrefix ?? "", "" }
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                foreach (var suffix in suffixes)
                {
                    foreach (var prefix in prefixes)
                    {
                        var file =
                            prefix + resourceDir + variationToken + suffix + ".img";
                        var candidate =
                            "sprite/character/" + profile.ResourcePath + "/weapon/" +
                            resourceDir + "/" + file;
                        if (!_npk.HasImg(npkName, candidate))
                            continue;
                        img = candidate;
                        break;
                    }
                    if (img.Length > 0)
                        break;
                }

                if (img.Length == 0)
                {
                    foreach (var suffix in suffixes)
                    {
                        var suffixToken = variationToken + suffix + ".img";
                        if (!_npk.TryFindImgBySuffix(
                                npkName,
                                "/weapon/" + resourceDir + "/",
                                suffixToken,
                                out img))
                            continue;
                        break;
                    }
                }

                if (img.Length == 0)
                    continue;

                yield return new LayerDef(
                    pair.Z,
                    npkName,
                    img,
                    PaletteIndex: paletteIndex);
            }
        }

        private static IEnumerable<string> WeaponLayerSuffixCandidates(
            Profile profile,
            string resourceDir,
            string key)
        {
            var candidates = new List<string>();

            void Add(string value)
            {
                value = (value ?? "").Trim().Trim('_', '-').ToLowerInvariant();
                if (value.Length == 0)
                    return;
                if (!candidates.Contains(value, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(value);
            }

            var normalized = (key ?? "").Trim().ToLowerInvariant();
            if (profile?.WeaponLayerPrefix?.Length > 0 &&
                normalized.StartsWith(
                    profile.WeaponLayerPrefix,
                    StringComparison.OrdinalIgnoreCase))
                normalized = normalized[profile.WeaponLayerPrefix.Length..];

            if (profile?.WeaponFilePrefix?.Length > 0 &&
                normalized.StartsWith(
                    profile.WeaponFilePrefix,
                    StringComparison.OrdinalIgnoreCase))
                normalized = normalized[profile.WeaponFilePrefix.Length..];

            var familyIndex = normalized.IndexOf(
                resourceDir ?? "",
                StringComparison.OrdinalIgnoreCase);
            if (familyIndex >= 0)
            {
                var suffixStart = familyIndex + (resourceDir ?? "").Length;
                if (suffixStart < normalized.Length)
                    Add(normalized[suffixStart..]);
            }

            var trailing = Regex.Match(normalized, @"([a-z]\d*)$");
            if (trailing.Success)
                Add(trailing.Groups[1].Value);

            if (normalized.Length > 0)
                Add(normalized[^1].ToString());

            return candidates;
        }

        private string ResolveWeaponResourceDir(
            Profile profile,
            string weaponDir,
            IReadOnlyList<(int Z, string Name)> layerDefs)
        {
            var candidates = new List<string>();

            void Add(string value)
            {
                value = (value ?? "").Trim().Trim('_', '-').ToLowerInvariant();
                if (value.Length == 0)
                    return;
                if (!candidates.Contains(value, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(value);
            }

            Add(weaponDir);

            foreach (var pair in layerDefs)
            {
                var key = (pair.Name ?? "").Trim();
                if (profile.WeaponLayerPrefix.Length > 0 &&
                    key.StartsWith(profile.WeaponLayerPrefix, StringComparison.OrdinalIgnoreCase))
                    key = key[profile.WeaponLayerPrefix.Length..];

                if (key.Length < 2)
                    continue;

                var core = key[..^1].Trim('_', '-');
                Add(core);

                if (core.StartsWith("at_", StringComparison.OrdinalIgnoreCase))
                    Add(core[3..]);

                var underscore = core.LastIndexOf('_');
                if (underscore >= 0 && underscore + 1 < core.Length)
                    Add(core[(underscore + 1)..]);
            }

            // Historical aliases remain as a last-resort compatibility path,
            // but normal resolution is driven by the actual current NPK set
            // and PVF layer family names above.
            Add(weaponDir switch
            {
                "hsword" => "lswd",
                "ssword" => "sswd",
                "beamsword" => "beamswd",
                "automatic" => "auto",
                "revolver" => "rev",
                "handcannon" => "hcan",
                _ => "",
            });

            var prefix = "sprite_character_" + profile.ResourcePath.Replace('/', '_') +
                         "_weapon_";
            foreach (var candidate in candidates)
            {
                if (_npk.HasNpk(prefix + candidate + ".NPK"))
                    return candidate;
            }

            return weaponDir;
        }

        private static bool TryReadAnimationBacktickValue(
            string text,
            string targetJob,
            string tag,
            out string value)
        {
            value = "";
            var lines = (text ?? "").Replace("\r", "").Split('\n');
            var wanted = NormalizeJobTag(targetJob);
            var marker = "[" + (tag ?? "").Trim() + "]";

            for (var i = 0; i < lines.Length; i++)
            {
                if (!string.Equals(
                        lines[i].Trim(),
                        "[animation job]",
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                var tagLine = NextDataLine(lines, i + 1, out var tagIndex);
                if (tagLine == null || NormalizeJobTag(tagLine) != wanted)
                    continue;

                for (var j = tagIndex + 1; j < lines.Length; j++)
                {
                    var line = lines[j].Trim();
                    if (string.Equals(
                            line,
                            "[animation job]",
                            StringComparison.OrdinalIgnoreCase))
                        break;

                    if (!string.Equals(
                            line,
                            marker,
                            StringComparison.OrdinalIgnoreCase))
                        continue;

                    var data = NextDataLine(lines, j + 1, out _);
                    if (data == null)
                        return false;

                    var match = Regex.Match(data, @"\x60([^\x60]+)\x60");
                    value = match.Success ? match.Groups[1].Value.Trim() : data.Trim();
                    return value.Length > 0;
                }
            }

            return false;
        }

        private static bool TryReadAnimationBlock(
            string text,
            string targetJob,
            out int variation,
            out int paletteIndex,
            out List<(int Z, string Name)> layers)
        {
            variation = 0;
            paletteIndex = 0;
            layers = new List<(int Z, string Name)>();
            var lines = (text ?? "").Replace("\r", "").Split('\n');
            var wanted = NormalizeJobTag(targetJob);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!string.Equals(lines[i].Trim(), "[animation job]", StringComparison.OrdinalIgnoreCase))
                    continue;
                var tagLine = NextDataLine(lines, i + 1, out var tagIndex);
                if (tagLine == null || NormalizeJobTag(tagLine) != wanted)
                    continue;

                for (var j = tagIndex + 1; j < lines.Length; j++)
                {
                    var line = lines[j].Trim();
                    if (string.Equals(line, "[animation job]", StringComparison.OrdinalIgnoreCase))
                        break;
                    if (string.Equals(line, "[variation]", StringComparison.OrdinalIgnoreCase))
                    {
                        var data = NextDataLine(lines, j + 1, out _);
                        if (data != null)
                        {
                            var values = Regex.Matches(data, @"-?\d+")
                                .Select(x => int.TryParse(
                                    x.Value,
                                    NumberStyles.Integer,
                                    CultureInfo.InvariantCulture,
                                    out var n) ? (int?)n : null)
                                .Where(x => x.HasValue)
                                .Select(x => x.Value)
                                .ToArray();
                            if (values.Length > 0)
                                variation = values[0];
                            if (values.Length > 1 && values[1] >= 0)
                                paletteIndex = values[1];
                        }
                    }
                    if (string.Equals(line, "[layer variation]", StringComparison.OrdinalIgnoreCase))
                    {
                        var data = NextDataLine(lines, j + 1, out _);
                        if (data == null)
                            continue;
                        var m = Regex.Match(data, @"^\s*(-?\d+)\s+\x60([^\x60]+)\x60");
                        if (m.Success &&
                            int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var z))
                            layers.Add((z, m.Groups[2].Value.Trim()));
                    }
                }
                return layers.Count > 0;
            }
            return false;
        }

        private static string NextDataLine(string[] lines, int start, out int index)
        {
            for (var i = start; i < lines.Length; i++)
            {
                var value = lines[i].Trim();
                if (value.Length == 0)
                    continue;
                index = i;
                return value;
            }
            index = -1;
            return null;
        }

        private static string NormalizeJobTag(string value)
        {
            var chars = (value ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray();
            return new string(chars);
        }

        private static bool SqliteTableExists(SqliteConnection conn, string table)
        {
            if (conn == null || string.IsNullOrWhiteSpace(table))
                return false;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name";
            cmd.Parameters.AddWithValue("@name", table);
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }

        private SqliteConnection OpenReadOnly()
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = _config.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();
            var conn = new SqliteConnection(cs);
            conn.Open();
            return conn;
        }
    }

    public sealed class CharacterPortraitResult
    {
        public bool Success { get; set; }
        public string CharacterId { get; set; } = "";
        public int Job { get; set; }
        public int FrameIndex { get; set; }
        public long WeaponItemId { get; set; }
        public int AvatarItemCount { get; set; }
        public int AvatarRenderedItemCount { get; set; }
        public int AvatarLayerCount { get; set; }
        public int LayerCount { get; set; }
        public string PngPath { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
        public string Error { get; set; } = "";
    }
}
