using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace GmTool90CN
{
    /// <summary>
    /// DNF90 (90CN) GM 操作层。直连用户选定的 dnf90.db（SQLite）。
    ///
    /// 关键存储逻辑（与 90cn go-server 保持一致）：
    /// - 点卷(cera)：账号共享余额存 dnf_account_metadata，entry_key='account_cera'，值为字符串数字。
    ///   同一数值会**自动**一起写进旧账号表 dnf_legacy_accounts.cera（同事务），不需要额外开关。
    /// - 等级：dnf_characters.level 为服务端权威列；同时必须写 exp
    ///   （累计经验 = ExpTable[level-2]，见 ExpTableProvider）。
    ///   服务端在选角时按 skillcmd.synchronizePointLedger 自动同步 SP/TP
    ///   （synced_level 与 level 不一致就重算，且 synced_level > level 时从基线整表重建），
    ///   所以调级不需要也不能去动技能表。
    /// - 金币：dnf_characters.gold。
    /// - 背包：dnf_inventory_items（主键 character_id + collection_name + entry_key），
    ///   entry_key = "{listType}:{slot}"，raw_entry 为 0x77 字节 ItemCore。
    ///   布局与 90cn cmd/scratch/grantlevel90loadout/main.go 完全一致。
    /// - 复活币：不是独立表，而是**主列表的固定钱包槽位**（默认 0:1）里的一条 item_id=1
    ///   （stackable/coin.stk）堆叠，余额 = item_count，并在 extra 里镜像
    ///   amount_or_count / count / value_a / instance_value。
    ///   权威实现在 go-server internal/modules/dnf/revivecoin/wallet.go。
    /// - 主背包(listType=0)槽位分段（go-server inventory.sortSegment）：
    ///   0-2 货币 / 3-8 快捷栏 / 9-64 装备 / 65-120 消耗品 / 121-176 材料 / 177-232 任务品 / 233-288 副职业材料。
    /// </summary>
    public sealed class GmService90
    {
        public const string CeraMetadataKey = "account_cera";
        public const byte MainListType = 0;

        /// <summary>ItemCore 单条长度，服务端 inventory.currentItemListEntrySize。</summary>
        public const int ItemRowSize = 0x77;

        /// <summary>装备品级拉满用的 quality seed，服务端 grantlevel90loadout.topQualitySeed。</summary>
        public const uint TopQualitySeed = 999999998;

        private const byte AmplifyBaseValue = 7;

        // ---------- 复活币（go-server internal/modules/dnf/revivecoin）----------

        /// <summary>钱包堆叠的 item_id，对应 PVF stackable/coin.stk。</summary>
        public const long ReviveCoinWalletItemId = 1;

        /// <summary>钱包槽位默认值（主列表 listType=0 的第 1 格）。</summary>
        public const int ReviveCoinWalletSlot = 1;

        /// <summary>历史遗留的「一枚币」消耗品，对应 stackable/cash/coin_general.stk，服务端会折算进钱包。</summary>
        public const long ReviveCoinConsumableItemId = 42;

        private const string ReviveCoinWalletPvfPath = "stackable/coin.stk";
        private const string ReviveCoinConsumablePvfPath = "stackable/cash/coin_general.stk";

        /// <summary>穿戴中装备在前端的 collection 标识（数据实际落在 dnf_equipment_entries）。</summary>
        private const string WearCollection = "wear";

        /// <summary>ListItems 给穿戴条目的 entry_key 前缀，删除时会被剥掉。</summary>
        private const string WearKeyPrefix = "wear:";

        /// <summary>
        /// 邮件散在 5 张表里，全部以 character_id 作收件人维度。删除顺序：子表先于主表。
        /// 旧 schema 缺表时由 TableExists 跳过。
        /// </summary>
        private static readonly string[] MailTables =
        {
            "dnf_mail_attachment_extra",
            "dnf_mail_attachments",
            "dnf_mail_metadata",
            "dnf_mails",
            "dnf_mailboxes",
        };

        /// <summary>
        /// 取某角色复活币余额的 SQL 片段（以 c.character_id 为输入），按服务端默认槽位 0:1 / item_id=1。
        /// 若某角色在 dnf_setting_values 里改过钱包槽位，会由 ApplyReviveCoinOverrides 另行修正。
        /// </summary>
        private const string ReviveCoinBalanceSql = @"
       COALESCE((SELECT i.item_count FROM dnf_inventory_items i
                 WHERE i.character_id = c.character_id AND i.collection_name = 'slots'
                   AND i.entry_key = '0:1' AND i.item_id = 1), 0)";



        private readonly GmConfig90 _config;
        private readonly ItemCatalog _catalog;
        private readonly ExpTableProvider _expTable;

        public GmService90(GmConfig90 config, ItemCatalog catalog, ExpTableProvider expTable)
        {
            _config = config;
            _catalog = catalog;
            _expTable = expTable;
        }

        private string DbPath => _config.DatabasePath;

        private SqliteConnection Open()
        {
            _config.SyncRunningServerDatabase();
            if (string.IsNullOrWhiteSpace(DbPath))
                throw new InvalidOperationException("尚未设置数据库路径，请先在顶部选择 dnf90.db。");
            if (!File.Exists(DbPath))
                throw new InvalidOperationException($"找不到数据库: {DbPath}");
            // Pooling=False：连接池会让连接常驻进程，关窗口强杀时 SQLite 来不及走
            // 「最后一个连接关闭 → checkpoint → 删除 WAL」的正常流程，-wal / -shm
            // 就会一直留在数据库旁边。本地工具操作频率很低，每次真正开关连接的开销
            // 可以忽略，换来的是空闲时数据库目录干干净净。
            var conn = new SqliteConnection($"Data Source={DbPath};Mode=ReadWrite;Pooling=False");
            conn.Open();
            return conn;
        }

        // ================= 数据库路径切换 =================

        /// <summary>校验一个候选数据库是否像 90CN 库（必须含 dnf_accounts / dnf_characters）。</summary>
        public static (bool ok, string error, long accounts, long characters) InspectDatabase(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return (false, "路径为空", 0, 0);
            path = path.Trim();
            if (!File.Exists(path))
                return (false, "文件不存在: " + path, 0, 0);
            try
            {
                // 同样不池化：只读连接也会持有 -shm，池化会让它常驻到进程结束
                using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('dnf_accounts','dnf_characters')";
                var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                        found.Add(reader.GetString(0));
                }
                if (!found.Contains("dnf_accounts") || !found.Contains("dnf_characters"))
                    return (false, "不是 90CN 数据库（缺少 dnf_accounts / dnf_characters 表）", 0, 0);

                long accounts = 0, characters = 0;
                using (var count = conn.CreateCommand())
                {
                    count.CommandText =
                        "SELECT (SELECT COUNT(*) FROM dnf_accounts), (SELECT COUNT(*) FROM dnf_characters)";
                    using var reader = count.ExecuteReader();
                    if (reader.Read())
                    {
                        accounts = Convert.ToInt64(reader.GetValue(0));
                        characters = Convert.ToInt64(reader.GetValue(1));
                    }
                }
                return (true, null, accounts, characters);
            }
            catch (Exception ex)
            {
                return (false, "打开数据库失败: " + ex.GetBaseException().Message, 0, 0);
            }
        }

        public object SwitchDatabase(string path)
        {
            var (ok, error, accounts, characters) = InspectDatabase(path);
            if (!ok)
                throw new InvalidOperationException(error);

            var previous = DbPath;
            _config.SetDatabasePath(path);
            _config.Save();

            return new
            {
                success = true,
                previous,
                database = _config.DatabasePath,
                accountCount = accounts,
                characterCount = characters,
                message = "已切换数据库（设置已写入 config.ini）",
            };
        }

        // ================= 状态 =================

        public object GetStatus()
        {
            _config.SyncRunningServerDatabase();
            var exists = !string.IsNullOrWhiteSpace(DbPath) && File.Exists(DbPath);
            long accountCount = 0, characterCount = 0, itemCount = 0;
            string error = null;
            if (exists)
            {
                try
                {
                    using var conn = Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
SELECT (SELECT COUNT(*) FROM dnf_accounts),
       (SELECT COUNT(*) FROM dnf_characters WHERE delete_flag = 0),
       (SELECT COUNT(*) FROM dnf_inventory_items)";
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                    {
                        accountCount = Convert.ToInt64(reader.GetValue(0));
                        characterCount = Convert.ToInt64(reader.GetValue(1));
                        itemCount = Convert.ToInt64(reader.GetValue(2));
                    }
                }
                catch (Exception ex)
                {
                    error = ex.GetBaseException().Message;
                }
            }
            return new
            {
                success = true,
                database = DbPath,
                databaseExists = exists,
                accountCount,
                characterCount,
                itemCount,
                error,
                pvfPath = _config.PvfPath,
                pvfReady = _catalog.Ready,
                pvfError = _catalog.LoadError,
                nameIndexReady = _catalog.NameIndexReady,
                expTableReady = _expTable.Ready,
                expTableError = _expTable.Error,
                recentDatabases = _config.RecentDatabases,
            };
        }

        // ================= 账号 =================

        public object ListAccounts()
        {
            var result = new List<Dictionary<string, object>>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT a.account_id,
       COALESCE(a.state, ''),
       COALESCE(a.represent_account_name, ''),
       (SELECT COUNT(*) FROM dnf_characters c WHERE c.account_id = a.account_id AND c.delete_flag = 0),
       COALESCE((SELECT m.entry_value FROM dnf_account_metadata m
                 WHERE m.account_id = a.account_id AND m.entry_key = 'account_cera'), '0')
FROM dnf_accounts a
ORDER BY a.account_id;";
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    result.Add(new Dictionary<string, object>
                    {
                        ["account_id"] = reader.GetString(0),
                        ["state"] = reader.GetString(1),
                        // represent_account_name 是「代表角色名」，不是登录账号，别拿它当账号显示。
                        ["represent_name"] = reader.GetString(2),
                        ["character_count"] = Convert.ToInt64(reader.GetValue(3)),
                        ["cera"] = ParseLongText(reader, 4),
                    });
                }
            }

            // 真正的登录账号名在 dnf_login_accounts.username（客户端 --username 登录用的那个）。
            // 老库可能没这张表，缺了不影响其他字段。
            var loginNames = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using var loginCmd = conn.CreateCommand();
                loginCmd.CommandText = "SELECT account_id, username FROM dnf_login_accounts;";
                using var loginReader = loginCmd.ExecuteReader();
                while (loginReader.Read())
                {
                    if (!loginReader.IsDBNull(0) && !loginReader.IsDBNull(1))
                        loginNames[loginReader.GetString(0)] = loginReader.GetString(1);
                }
            }
            catch
            {
                // 没有 dnf_login_accounts 时退回账号 id。
            }

            foreach (var row in result)
            {
                var accountId = (string)row["account_id"];
                row["username"] = loginNames.TryGetValue(accountId, out var name) && name.Length > 0
                    ? name
                    : (string)row["represent_name"];
            }

            return new { success = true, accounts = result };
        }

        /// <summary>
        /// 调整账号点卷。amount 为增量（可为负），value 为直接覆写，二者只传其一。
        /// 点卷是账号共享余额，写在 dnf_account_metadata.account_cera；
        /// 同时把同一数值同步到 dnf_legacy_accounts.cera —— 两处一起改，不需要额外开关。
        /// </summary>
        public object AdjustCera(string accountId, long? amount, long? value)
        {
            accountId = (accountId ?? "").Trim();
            if (accountId.Length == 0)
                throw new InvalidOperationException("account_id 不能为空");
            if (amount == null && value == null)
                throw new InvalidOperationException("amount（增量）与 value（覆写）必须传一个");
            if (amount != null && value != null)
                throw new InvalidOperationException("amount 与 value 不能同时传");

            using var conn = Open();
            using (var existsCmd = conn.CreateCommand())
            {
                existsCmd.CommandText = "SELECT COUNT(*) FROM dnf_accounts WHERE account_id = @aid";
                existsCmd.Parameters.AddWithValue("@aid", accountId);
                if (Convert.ToInt64(existsCmd.ExecuteScalar()) == 0)
                    throw new InvalidOperationException($"账号不存在: {accountId}");
            }

            long before;
            using (var readCmd = conn.CreateCommand())
            {
                readCmd.CommandText =
                    "SELECT entry_value FROM dnf_account_metadata WHERE account_id = @aid AND entry_key = @key";
                readCmd.Parameters.AddWithValue("@aid", accountId);
                readCmd.Parameters.AddWithValue("@key", CeraMetadataKey);
                var raw = readCmd.ExecuteScalar() as string;
                before = long.TryParse(raw, out var parsed) ? parsed : 0;
            }

            var after = value ?? before + amount.Value;
            if (after < 0)
                after = 0;

            long legacyRows;
            using (var tx = conn.BeginTransaction())
            {
                using (var upsert = conn.CreateCommand())
                {
                    upsert.Transaction = tx;
                    upsert.CommandText = @"
INSERT INTO dnf_account_metadata (account_id, entry_key, entry_value)
VALUES (@aid, @key, @value)
ON CONFLICT(account_id, entry_key)
DO UPDATE SET entry_value = excluded.entry_value;";
                    upsert.Parameters.AddWithValue("@aid", accountId);
                    upsert.Parameters.AddWithValue("@key", CeraMetadataKey);
                    upsert.Parameters.AddWithValue("@value", after.ToString(CultureInfo.InvariantCulture));
                    upsert.ExecuteNonQuery();
                }
                TouchAccount(conn, tx, accountId);
                legacyRows = SyncLegacyCera(conn, tx, after);
                tx.Commit();
            }

            return new
            {
                success = true,
                account_id = accountId,
                before,
                after,
                legacy_rows = legacyRows,
                legacy_synced = legacyRows > 0,
            };
        }

        private static void TouchAccount(SqliteConnection conn, SqliteTransaction tx, string accountId)
        {
            using var touch = conn.CreateCommand();
            touch.Transaction = tx;
            touch.CommandText = "UPDATE dnf_accounts SET updated_at = @now WHERE account_id = @aid";
            touch.Parameters.AddWithValue("@now", NowText());
            touch.Parameters.AddWithValue("@aid", accountId);
            touch.ExecuteNonQuery();
        }

        /// <summary>
        /// 把点卷同步进旧账号表 dnf_legacy_accounts.cera —— 与 account_cera 同值、同事务一起改。
        /// 返回被更新的行数；该表不存在（旧 schema）时返回 0，不影响主流程。
        /// </summary>
        private static long SyncLegacyCera(SqliteConnection conn, SqliteTransaction tx, long cera)
        {
            try
            {
                using var update = conn.CreateCommand();
                update.Transaction = tx;
                update.CommandText = "UPDATE dnf_legacy_accounts SET cera = @cera";
                update.Parameters.AddWithValue("@cera", cera);
                return update.ExecuteNonQuery();
            }
            catch (SqliteException)
            {
                return 0;
            }
        }

        // ================= 角色 =================

        public object ListCharacters(string accountId)
        {
            var result = new List<Dictionary<string, object>>();
            using var conn = Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
SELECT c.character_id, c.account_id, c.slot, c.name, c.job, c.grow_type,
       c.level, c.exp, c.gold, c.fatigue, c.fatigue_limit,
       COALESCE(s.total_sp, 0), COALESCE(s.remaining_sp, 0),
       COALESCE(s.total_tp, 0), COALESCE(s.remaining_tp, 0),
       COALESCE(s.synced_level, 0)," + ReviveCoinBalanceSql + @",
       COALESCE(c.ex_equip_slot_stat, 0)
FROM dnf_characters c
LEFT JOIN dnf_skills s ON s.character_id = c.character_id
WHERE (@aid = '' OR c.account_id = @aid) AND c.delete_flag = 0
ORDER BY c.account_id, c.slot, CAST(c.character_id AS INTEGER);";
                cmd.Parameters.AddWithValue("@aid", (accountId ?? "").Trim());
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new Dictionary<string, object>
                    {
                        ["character_id"] = reader.GetString(0),
                        ["account_id"] = reader.GetString(1),
                        ["slot"] = Convert.ToInt64(reader.GetValue(2)),
                        ["name"] = reader.GetString(3),
                        ["job"] = reader.IsDBNull(4) ? "" : reader.GetValue(4).ToString(),
                        ["grow_type"] = Convert.ToInt64(reader.GetValue(5)),
                        ["level"] = Convert.ToInt64(reader.GetValue(6)),
                        ["exp"] = Convert.ToInt64(reader.GetValue(7)),
                        ["gold"] = Convert.ToInt64(reader.GetValue(8)),
                        ["fatigue"] = Convert.ToInt64(reader.GetValue(9)),
                        ["fatigue_limit"] = Convert.ToInt64(reader.GetValue(10)),
                        ["total_sp"] = Convert.ToInt64(reader.GetValue(11)),
                        ["remaining_sp"] = Convert.ToInt64(reader.GetValue(12)),
                        ["total_tp"] = Convert.ToInt64(reader.GetValue(13)),
                        ["remaining_tp"] = Convert.ToInt64(reader.GetValue(14)),
                        ["synced_level"] = Convert.ToInt64(reader.GetValue(15)),
                        ["revive_coin"] = Convert.ToInt64(reader.GetValue(16)),
                        ["ex_equip_slot_stat"] = Convert.ToInt64(reader.GetValue(17)),
                    });
                }
            }
            ApplyReviveCoinOverrides(conn, result);
            return new { success = true, characters = result };
        }

        /// <summary>
        /// 修正按角色覆盖过钱包槽位（dnf_setting_values.revive_coin_wallet_slot / revive_coin_item_id）
        /// 的角色余额。缺省槽位就是 0:1，通常不会有覆盖，这里只做兜底；读不到设置表时静默跳过。
        /// </summary>
        private static void ApplyReviveCoinOverrides(SqliteConnection conn, List<Dictionary<string, object>> characters)
        {
            if (characters.Count == 0)
                return;
            var overrides = new Dictionary<string, (int Slot, long ItemId)>(StringComparer.Ordinal);
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT s.scope, s.entry_key, s.entry_value
FROM dnf_setting_values s
WHERE s.scope LIKE 'character:%:container_state'
  AND s.entry_key IN ('revive_coin_wallet_slot', 'revive_coin_item_id');";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var scope = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    var key = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    if (!long.TryParse(reader.IsDBNull(2) ? "" : reader.GetString(2),
                            NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                        continue;
                    var parts = scope.Split(':');
                    if (parts.Length < 3)
                        continue;
                    var cid = parts[1];
                    overrides.TryGetValue(cid, out var current);
                    if (current.Slot == 0)
                        current = (ReviveCoinWalletSlot, ReviveCoinWalletItemId);
                    if (key == "revive_coin_wallet_slot")
                        current.Slot = (int)value;
                    else
                        current.ItemId = value;
                    overrides[cid] = current;
                }
            }
            catch (SqliteException)
            {
                return; // 旧 schema 无设置表，用默认槽位即可
            }

            foreach (var entry in overrides)
            {
                if (entry.Value.Slot == ReviveCoinWalletSlot && entry.Value.ItemId == ReviveCoinWalletItemId)
                    continue;
                var target = characters.FirstOrDefault(c =>
                    c.TryGetValue("character_id", out var id) && (id as string) == entry.Key);
                if (target == null)
                    continue;
                using var read = conn.CreateCommand();
                read.CommandText = @"
SELECT COALESCE((SELECT i.item_count FROM dnf_inventory_items i
                 WHERE i.character_id = @cid AND i.collection_name = 'slots'
                   AND i.entry_key = @key AND i.item_id = @item), 0);";
                read.Parameters.AddWithValue("@cid", entry.Key);
                read.Parameters.AddWithValue("@key", ItemKey(MainListType, entry.Value.Slot));
                read.Parameters.AddWithValue("@item", entry.Value.ItemId);
                target["revive_coin"] = Convert.ToInt64(read.ExecuteScalar() ?? 0L);
            }
        }

        /// <summary>
        /// 调整等级。对齐 S4A21GmTool 的 SetLevel：等级与累计经验一起写。
        /// （90CN 服务端选角时会自己按 level 重算 SP/TP，不动技能表是正确的做法。）
        /// </summary>
        public object SetLevel(string characterId, int level)
        {
            characterId = (characterId ?? "").Trim();
            if (characterId.Length == 0)
                throw new InvalidOperationException("character_id 不能为空");
            var maxLevel = _expTable.Ready ? _expTable.MaxLevel : 100;
            if (level < 1 || level > Math.Max(maxLevel, 100))
                throw new InvalidOperationException($"等级必须在 1-{Math.Max(maxLevel, 100)} 之间");

            long exp;
            bool clamped;
            string expSource;
            if (_expTable.Ready)
            {
                exp = _expTable.ExpForLevel(level, out clamped);
                expSource = "PVF character/ExpTable.tbl";
            }
            else
            {
                exp = 0;
                clamped = false;
                expSource = "经验表未加载，exp 置 0（等级仍会生效）";
            }

            using var conn = Open();
            int beforeLevel;
            long beforeExp;
            using (var read = conn.CreateCommand())
            {
                read.CommandText = "SELECT level, exp FROM dnf_characters WHERE character_id = @cid AND delete_flag = 0";
                read.Parameters.AddWithValue("@cid", characterId);
                using var reader = read.ExecuteReader();
                if (!reader.Read())
                    throw new InvalidOperationException($"角色不存在: {characterId}");
                beforeLevel = Convert.ToInt32(reader.GetValue(0));
                beforeExp = Convert.ToInt64(reader.GetValue(1));
            }

            using (var tx = conn.BeginTransaction())
            {
                using (var update = conn.CreateCommand())
                {
                    update.Transaction = tx;
                    update.CommandText = @"
UPDATE dnf_characters
SET level = @level, exp = @exp, updated_at = @now
WHERE character_id = @cid";
                    update.Parameters.AddWithValue("@level", level);
                    update.Parameters.AddWithValue("@exp", exp);
                    update.Parameters.AddWithValue("@now", NowText());
                    update.Parameters.AddWithValue("@cid", characterId);
                    update.ExecuteNonQuery();
                }

                // 等级下调时，同步把技能点账本的 synced_level 拉回合法范围，
                // 让服务端下次选角走「从基线整表重建」分支（否则会按旧等级留着多余 SP/TP）。
                using (var sync = conn.CreateCommand())
                {
                    sync.Transaction = tx;
                    sync.CommandText = @"
UPDATE dnf_skills
SET synced_level = CASE
        WHEN synced_level > @level OR synced_level <= 0 THEN 0
        ELSE synced_level END,
    updated_at = @now
WHERE character_id = @cid AND synced_level > @level";
                    sync.Parameters.AddWithValue("@level", level);
                    sync.Parameters.AddWithValue("@now", NowText());
                    sync.Parameters.AddWithValue("@cid", characterId);
                    sync.ExecuteNonQuery();
                }

                tx.Commit();
            }

            return new
            {
                success = true,
                character_id = characterId,
                before_level = beforeLevel,
                level,
                before_exp = beforeExp,
                exp,
                exp_source = expSource,
                exp_clamped = clamped,
            };
        }

        /// <summary>
        /// 转职 / 觉醒：写 dnf_characters.job 与 grow_type，并按 PVF 授技表初始化技能。
        /// grow_type 的编码与服务端一致：低 4 位 = 转职分支，高 4 位 = 觉醒阶段
        /// （见 go-server 的 DecodeCharacterGrowType / character_grow_type.go）。
        ///
        /// 技能初始化的原因：PVF 的 character/*.chr 里写死了「自动学习」的授技
        /// （[initial value]/[skill]、[growtype N]/[skill]、[awakening S]/[awakening skill]）。
        /// 服务端走任务转职时会调 profession.ApplySkillTransition 落库；
        /// GM 工具直接改库绕过了那段逻辑，于是觉醒后一觉主动/被动技能在技能树里是「没学会」，
        /// 客户端也就学不动。这里补上同一套规则：
        ///   · 同分支提升觉醒阶段 → 只增不减（对齐 KindAwakening）：已有技能等级取 max，缺的补上；
        ///   · 换分支 / 降阶段 / 换职业 → 按授技表整表重建（对齐 KindClassChange），
        ///     同时把剩余 SP/TP 恢复成总点数，并清掉指向已不存在技能的快捷栏槽位。
        /// </summary>
        public object SetProfession(string characterId, int job, int growType,
            IReadOnlyList<GrantSkill90> grants, Func<int, int, int> fixedLevel)
        {
            characterId = (characterId ?? "").Trim();
            if (characterId.Length == 0)
                throw new InvalidOperationException("character_id 不能为空");
            if (job < 0 || job > 255)
                throw new InvalidOperationException("职业编码必须在 0-255 之间");
            if (growType < 0 || growType > 255)
                throw new InvalidOperationException("grow_type 必须在 0-255 之间");

            using var conn = Open();
            int beforeJob;
            long beforeGrow;
            int characterLevel;
            using (var read = conn.CreateCommand())
            {
                read.CommandText = @"
SELECT job, grow_type, level FROM dnf_characters
WHERE character_id = @cid AND delete_flag = 0";
                read.Parameters.AddWithValue("@cid", characterId);
                using var reader = read.ExecuteReader();
                if (!reader.Read())
                    throw new InvalidOperationException($"角色不存在: {characterId}");
                var jobText = reader.IsDBNull(0) ? "0" : reader.GetValue(0).ToString();
                if (!int.TryParse(jobText, NumberStyles.Integer, CultureInfo.InvariantCulture, out beforeJob))
                    beforeJob = 0;
                beforeGrow = reader.IsDBNull(1) ? 0 : Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                characterLevel = reader.IsDBNull(2) ? 1 : Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture);
            }

            var beforeBranch = (int)beforeGrow & 0x0f;
            var beforeStage = ((int)beforeGrow >> 4) & 0x0f;
            var newBranch = growType & 0x0f;
            var newStage = (growType >> 4) & 0x0f;
            // 同职业、同分支、觉醒阶段只升不降 ⇒ 只补授，不重建技能表。
            var awakeningOnly = beforeJob == job && beforeBranch == newBranch && newStage > beforeStage;
            // 完全没变化（重复点「应用」）不要动技能表，避免把玩家已加的技能当成转职重建。
            var unchanged = beforeJob == job && beforeGrow == growType;

            object skillSync = null;
            using (var tx = conn.BeginTransaction())
            {
                using (var update = conn.CreateCommand())
                {
                    update.Transaction = tx;
                    update.CommandText = @"
UPDATE dnf_characters
SET job = @job, grow_type = @grow, updated_at = @now
WHERE character_id = @cid AND delete_flag = 0";
                    update.Parameters.AddWithValue("@job", job);
                    update.Parameters.AddWithValue("@grow", growType);
                    update.Parameters.AddWithValue("@now", NowText());
                    update.Parameters.AddWithValue("@cid", characterId);
                    if (update.ExecuteNonQuery() == 0)
                        throw new InvalidOperationException($"角色不存在: {characterId}");
                }

                if (!unchanged && grants != null && grants.Count > 0)
                {
                    skillSync = SyncSkillGrants(
                        conn, tx, characterId, job, characterLevel, grants, fixedLevel,
                        replaceAll: !awakeningOnly);
                }

                tx.Commit();
            }

            return new
            {
                success = true,
                character_id = characterId,
                before_job = beforeJob,
                before_grow_type = beforeGrow,
                job,
                grow_type = growType,
                branch = growType & 0x0f,
                awakening = (growType >> 4) & 0x0f,
                skill_sync = skillSync,
            };
        }

        /// <summary>
        /// 只「补授」当前职业的免费技能，不删任何已学技能、不动剩余 SP/TP。
        /// 用于修复历史角色：GM 工具早期版本觉醒后没有重建授技，技能树里缺一觉技能。
        /// </summary>
        public object SyncCurrentSkills(string characterId, IReadOnlyList<GrantSkill90> grants,
            Func<int, int, int> fixedLevel)
        {
            characterId = (characterId ?? "").Trim();
            if (characterId.Length == 0)
                throw new InvalidOperationException("character_id 不能为空");
            if (grants == null || grants.Count == 0)
                throw new InvalidOperationException("当前职业没有可补授的技能");

            using var conn = Open();
            int job;
            int level;
            long grow;
            using (var read = conn.CreateCommand())
            {
                read.CommandText = @"
SELECT job, grow_type, level FROM dnf_characters
WHERE character_id = @cid AND delete_flag = 0";
                read.Parameters.AddWithValue("@cid", characterId);
                using var reader = read.ExecuteReader();
                if (!reader.Read())
                    throw new InvalidOperationException($"角色不存在: {characterId}");
                var jobText = reader.IsDBNull(0) ? "0" : reader.GetValue(0).ToString();
                if (!int.TryParse(jobText, NumberStyles.Integer, CultureInfo.InvariantCulture, out job))
                    job = 0;
                grow = reader.IsDBNull(1) ? 0 : Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                level = reader.IsDBNull(2) ? 1 : Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture);
            }

            using var tx = conn.BeginTransaction();
            var sync = SyncSkillGrants(conn, tx, characterId, job, level, grants, fixedLevel, replaceAll: false);
            tx.Commit();

            return new
            {
                success = true,
                character_id = characterId,
                job,
                grow_type = grow,
                branch = (int)grow & 0x0f,
                awakening = ((int)grow >> 4) & 0x0f,
                skill_sync = sync,
            };
        }

        /// <summary>
        /// 按授技表写 dnf_skill_states（技能等级表）。
        /// replaceAll = true 时先清空该角色所有已学技能再按授技表重建（转职语义）；
        /// false 时只做「有则取高、无则补」（觉醒语义）。
        /// </summary>
        private static object SyncSkillGrants(SqliteConnection conn, SqliteTransaction tx,
            string characterId, int job, int characterLevel, IReadOnlyList<GrantSkill90> grants,
            Func<int, int, int> fixedLevel, bool replaceAll)
        {
            var target = new List<GrantSkill90>();
            foreach (var grant in grants)
            {
                var level = grant.Level;
                var fixedLv = fixedLevel?.Invoke(grant.SkillId, characterLevel) ?? 0;
                if (fixedLv > level)
                    level = fixedLv;
                target.Add(new GrantSkill90 { SkillId = grant.SkillId, Level = level });
            }

            var added = new List<object>();
            var now = NowText();

            if (replaceAll)
            {
                using var clear = conn.CreateCommand();
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM dnf_skill_states WHERE character_id = @cid";
                clear.Parameters.AddWithValue("@cid", characterId);
                clear.ExecuteNonQuery();
            }

            foreach (var grant in target)
            {
                int currentLevel = 0;
                bool exists = false;
                using (var read = conn.CreateCommand())
                {
                    read.Transaction = tx;
                    read.CommandText = @"
SELECT skill_level FROM dnf_skill_states
WHERE character_id = @cid AND skill_id = @sid";
                    read.Parameters.AddWithValue("@cid", characterId);
                    read.Parameters.AddWithValue("@sid", grant.SkillId);
                    using var reader = read.ExecuteReader();
                    if (reader.Read())
                    {
                        exists = true;
                        currentLevel = reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                    }
                }

                if (exists)
                {
                    if (currentLevel >= grant.Level)
                        continue;
                    using var update = conn.CreateCommand();
                    update.Transaction = tx;
                    update.CommandText = @"
UPDATE dnf_skill_states
SET skill_level = @level, enabled = 1
WHERE character_id = @cid AND skill_id = @sid";
                    update.Parameters.AddWithValue("@level", grant.Level);
                    update.Parameters.AddWithValue("@cid", characterId);
                    update.Parameters.AddWithValue("@sid", grant.SkillId);
                    update.ExecuteNonQuery();
                }
                else
                {
                    using var insert = conn.CreateCommand();
                    insert.Transaction = tx;
                    insert.CommandText = @"
INSERT INTO dnf_skill_states (character_id, skill_id, skill_level, enabled)
VALUES (@cid, @sid, @level, 1)";
                    insert.Parameters.AddWithValue("@cid", characterId);
                    insert.Parameters.AddWithValue("@sid", grant.SkillId);
                    insert.Parameters.AddWithValue("@level", grant.Level);
                    insert.ExecuteNonQuery();
                }

                added.Add(new
                {
                    skill_id = grant.SkillId,
                    level = grant.Level,
                    before = currentLevel,
                });
            }

            if (replaceAll)
            {
                // 与服务端 KindClassChange 一致：转职后剩余 SP / TP 回到总点数。
                using (var ensure = conn.CreateCommand())
                {
                    ensure.Transaction = tx;
                    ensure.CommandText = "SELECT COUNT(*) FROM dnf_skills WHERE character_id = @cid";
                    ensure.Parameters.AddWithValue("@cid", characterId);
                    if (Convert.ToInt64(ensure.ExecuteScalar()) == 0)
                    {
                        using var insert = conn.CreateCommand();
                        insert.Transaction = tx;
                        insert.CommandText = @"
INSERT INTO dnf_skills (character_id, total_sp, remaining_sp, total_tp, remaining_tp, synced_level, updated_at)
VALUES (@cid, 0, 0, 0, 0, 1, @now)";
                        insert.Parameters.AddWithValue("@cid", characterId);
                        insert.Parameters.AddWithValue("@now", now);
                        insert.ExecuteNonQuery();
                    }
                }

                using (var points = conn.CreateCommand())
                {
                    points.Transaction = tx;
                    points.CommandText = @"
UPDATE dnf_skills
SET remaining_sp = total_sp, remaining_tp = total_tp, updated_at = @now
WHERE character_id = @cid";
                    points.Parameters.AddWithValue("@now", now);
                    points.Parameters.AddWithValue("@cid", characterId);
                    points.ExecuteNonQuery();
                }

                // 快捷栏里指向已不存在技能的槽位会被客户端画成空格子，直接清掉。
                var keep = target.Select(x => x.SkillId).Distinct().ToList();
                using var layout = conn.CreateCommand();
                layout.Transaction = tx;
                if (keep.Count == 0)
                {
                    layout.CommandText = "DELETE FROM dnf_skill_layouts WHERE character_id = @cid";
                    layout.Parameters.AddWithValue("@cid", characterId);
                }
                else
                {
                    var names = new List<string>();
                    for (var i = 0; i < keep.Count; i++)
                    {
                        names.Add("@s" + i);
                        layout.Parameters.AddWithValue("@s" + i, keep[i]);
                    }
                    layout.CommandText = "DELETE FROM dnf_skill_layouts WHERE character_id = @cid AND skill_id NOT IN (" +
                        string.Join(",", names) + ")";
                    layout.Parameters.AddWithValue("@cid", characterId);
                }
                layout.ExecuteNonQuery();
            }

            return new
            {
                mode = replaceAll ? "rebuild" : "grant",
                granted = target.Count,
                changed = added.Count,
                added,
                skill_points_reset = replaceAll,
            };
        }

        /// <summary>
        /// 开启额外装备栏：dnf_characters.ex_equip_slot_stat |= mask（只做位或，不清已有标记）。
        /// 位定义与服务端 quest/catalog.go 一致：
        /// 0x01 辅助装备栏、0x02 魔法石栏、0x10 耳环栏，0x13 = 全部三项。
        /// </summary>
        public object UnlockExEquipSlots(string characterId, int mask)
        {
            characterId = (characterId ?? "").Trim();
            if (characterId.Length == 0)
                throw new InvalidOperationException("character_id 不能为空");
            const int allowed = 0x01 | 0x02 | 0x10;
            if (mask == 0 || (mask & ~allowed) != 0)
                throw new InvalidOperationException($"非法的装备栏位掩码: {mask}（只支持 0x01/0x02/0x10）");

            using var conn = Open();
            int before;
            using (var read = conn.CreateCommand())
            {
                read.CommandText = @"
SELECT ex_equip_slot_stat FROM dnf_characters
WHERE character_id = @cid AND delete_flag = 0";
                read.Parameters.AddWithValue("@cid", characterId);
                using var reader = read.ExecuteReader();
                if (!reader.Read())
                    throw new InvalidOperationException($"角色不存在: {characterId}");
                before = reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            }

            using (var tx = conn.BeginTransaction())
            {
                using (var update = conn.CreateCommand())
                {
                    update.Transaction = tx;
                    update.CommandText = @"
UPDATE dnf_characters
SET ex_equip_slot_stat = ex_equip_slot_stat | @mask, updated_at = @now
WHERE character_id = @cid AND delete_flag = 0";
                    update.Parameters.AddWithValue("@mask", mask);
                    update.Parameters.AddWithValue("@now", NowText());
                    update.Parameters.AddWithValue("@cid", characterId);
                    if (update.ExecuteNonQuery() == 0)
                        throw new InvalidOperationException($"角色不存在: {characterId}");
                }

                tx.Commit();
            }

            var after = before | mask;
            return new
            {
                success = true,
                character_id = characterId,
                mask,
                before,
                after,
                added = mask & ~before,
                support = (after & 0x01) != 0,
                magic_stone = (after & 0x02) != 0,
                earring = (after & 0x10) != 0,
            };
        }

        /// <summary>全部角色统一调级。</summary>
        public object SetLevelAll(int level, string accountId)
        {
            var maxLevel = _expTable.Ready ? _expTable.MaxLevel : 100;
            if (level < 1 || level > Math.Max(maxLevel, 100))
                throw new InvalidOperationException($"等级必须在 1-{Math.Max(maxLevel, 100)} 之间");

            long exp = 0;
            bool clamped = false;
            if (_expTable.Ready)
                exp = _expTable.ExpForLevel(level, out clamped);

            accountId = (accountId ?? "").Trim();
            using var conn = Open();
            var changed = new List<object>();
            using (var select = conn.CreateCommand())
            {
                select.CommandText = @"
SELECT character_id, name, level, exp FROM dnf_characters
WHERE delete_flag = 0 AND (@aid = '' OR account_id = @aid)
ORDER BY account_id, slot, CAST(character_id AS INTEGER);";
                select.Parameters.AddWithValue("@aid", accountId);
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    var cid = reader.GetString(0);
                    var name = reader.GetString(1);
                    var old = Convert.ToInt32(reader.GetValue(2));
                    var oldExp = Convert.ToInt64(reader.GetValue(3));
                    if (old != level || oldExp != exp)
                        changed.Add(new { character_id = cid, name, before = old, after = level, before_exp = oldExp, exp });
                }
            }

            using (var tx = conn.BeginTransaction())
            {
                using (var update = conn.CreateCommand())
                {
                    update.Transaction = tx;
                    update.CommandText = @"
UPDATE dnf_characters
SET level = @level, exp = @exp, updated_at = @now
WHERE delete_flag = 0 AND (@aid = '' OR account_id = @aid)";
                    update.Parameters.AddWithValue("@level", level);
                    update.Parameters.AddWithValue("@exp", exp);
                    update.Parameters.AddWithValue("@now", NowText());
                    update.Parameters.AddWithValue("@aid", accountId);
                    update.ExecuteNonQuery();
                }
                using (var sync = conn.CreateCommand())
                {
                    sync.Transaction = tx;
                    sync.CommandText = @"
UPDATE dnf_skills SET synced_level = 0, updated_at = @now
WHERE synced_level > @level
  AND character_id IN (SELECT character_id FROM dnf_characters WHERE @aid = '' OR account_id = @aid)";
                    sync.Parameters.AddWithValue("@level", level);
                    sync.Parameters.AddWithValue("@now", NowText());
                    sync.Parameters.AddWithValue("@aid", accountId);
                    sync.ExecuteNonQuery();
                }
                tx.Commit();
            }

            return new { success = true, level, exp, exp_clamped = clamped, changed };
        }

        /// <summary>
        /// 按角色列表批量调级，整批一个事务。
        /// 角色矩阵里只填了「同一个目标等级」时走这里 —— 否则 342 个角色要发 342 次请求。
        /// 语义与 SetLevel 对齐：写 level / exp，并把技能账本 synced_level 拉回合法范围。
        /// </summary>
        public object SetLevelBatch(List<string> characterIds, int level)
        {
            var ids = (characterIds ?? new List<string>())
                .Select(x => (x ?? "").Trim())
                .Where(x => x.Length > 0)
                .Distinct()
                .ToList();
            if (ids.Count == 0)
                return new { success = false, error = "没有指定角色" };

            var maxLevel = _expTable.Ready ? _expTable.MaxLevel : 100;
            if (level < 1 || level > Math.Max(maxLevel, 100))
                throw new InvalidOperationException($"等级必须在 1-{Math.Max(maxLevel, 100)} 之间");

            long exp = 0;
            bool clamped = false;
            if (_expTable.Ready)
                exp = _expTable.ExpForLevel(level, out clamped);

            using var conn = Open();
            using var tx = conn.BeginTransaction();
            var okCount = 0;
            var skipped = new List<string>();

            foreach (var cid in ids)
            {
                using (var update = conn.CreateCommand())
                {
                    update.Transaction = tx;
                    update.CommandText = @"
UPDATE dnf_characters
SET level = @level, exp = @exp, updated_at = @now
WHERE character_id = @cid AND delete_flag = 0;";
                    update.Parameters.AddWithValue("@level", level);
                    update.Parameters.AddWithValue("@exp", exp);
                    update.Parameters.AddWithValue("@now", NowText());
                    update.Parameters.AddWithValue("@cid", cid);
                    if (update.ExecuteNonQuery() == 0)
                    {
                        skipped.Add(cid);
                        continue;
                    }
                }

                // 等级下调时把技能点账本的 synced_level 拉回合法范围（与 SetLevel 一致）
                using (var sync = conn.CreateCommand())
                {
                    sync.Transaction = tx;
                    sync.CommandText = @"
UPDATE dnf_skills
SET synced_level = CASE
        WHEN synced_level > @level OR synced_level <= 0 THEN 0
        ELSE synced_level END,
    updated_at = @now
WHERE character_id = @cid AND synced_level > @level";
                    sync.Parameters.AddWithValue("@level", level);
                    sync.Parameters.AddWithValue("@now", NowText());
                    sync.Parameters.AddWithValue("@cid", cid);
                    sync.ExecuteNonQuery();
                }
                okCount++;
            }
            tx.Commit();

            return new
            {
                success = skipped.Count == 0,
                level,
                exp,
                exp_clamped = clamped,
                total = ids.Count,
                ok = okCount,
                failed = skipped.Count,
                skipped,
            };
        }

        public object AdjustGold(string characterId, long? amount, long? value)
        {
            characterId = (characterId ?? "").Trim();
            if (amount == null && value == null)
                throw new InvalidOperationException("amount（增量）与 value（覆写）必须传一个");
            if (amount != null && value != null)
                throw new InvalidOperationException("amount 与 value 不能同时传");

            using var conn = Open();
            long before;
            using (var read = conn.CreateCommand())
            {
                read.CommandText = "SELECT gold FROM dnf_characters WHERE character_id = @cid AND delete_flag = 0";
                read.Parameters.AddWithValue("@cid", characterId);
                var raw = read.ExecuteScalar();
                if (raw == null)
                    throw new InvalidOperationException($"角色不存在: {characterId}");
                before = Convert.ToInt64(raw);
            }
            var after = value ?? before + amount.Value;
            if (after < 0)
                after = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE dnf_characters SET gold = @gold, updated_at = @now WHERE character_id = @cid";
                cmd.Parameters.AddWithValue("@gold", after);
                cmd.Parameters.AddWithValue("@now", NowText());
                cmd.Parameters.AddWithValue("@cid", characterId);
                cmd.ExecuteNonQuery();
            }
            return new { success = true, character_id = characterId, before, after };
        }

        public object SetSpTp(string characterId, long? sp, long? tp)
        {
            characterId = (characterId ?? "").Trim();
            if (sp == null && tp == null)
                throw new InvalidOperationException("sp 与 tp 至少传一个");
            if (sp != null && sp < 0)
                throw new InvalidOperationException("sp 不能为负");
            if (tp != null && tp < 0)
                throw new InvalidOperationException("tp 不能为负");

            using var conn = Open();
            using (var ensure = conn.CreateCommand())
            {
                ensure.CommandText = "SELECT COUNT(*) FROM dnf_skills WHERE character_id = @cid";
                ensure.Parameters.AddWithValue("@cid", characterId);
                if (Convert.ToInt64(ensure.ExecuteScalar()) == 0)
                {
                    using var insert = conn.CreateCommand();
                    insert.CommandText = @"
INSERT INTO dnf_skills (character_id, total_sp, remaining_sp, total_tp, remaining_tp, synced_level, updated_at)
VALUES (@cid, 0, 0, 0, 0, 1, @now)";
                    insert.Parameters.AddWithValue("@cid", characterId);
                    insert.Parameters.AddWithValue("@now", NowText());
                    insert.ExecuteNonQuery();
                }
            }
            long beforeSp = 0, beforeTp = 0;
            using (var read = conn.CreateCommand())
            {
                read.CommandText = "SELECT remaining_sp, remaining_tp FROM dnf_skills WHERE character_id = @cid";
                read.Parameters.AddWithValue("@cid", characterId);
                using var reader = read.ExecuteReader();
                if (reader.Read())
                {
                    beforeSp = Convert.ToInt64(reader.GetValue(0));
                    beforeTp = Convert.ToInt64(reader.GetValue(1));
                }
            }
            var afterSp = sp ?? beforeSp;
            var afterTp = tp ?? beforeTp;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
UPDATE dnf_skills
SET remaining_sp = @sp, remaining_tp = @tp,
    total_sp = MAX(total_sp, @sp), total_tp = MAX(total_tp, @tp),
    updated_at = @now
WHERE character_id = @cid";
                cmd.Parameters.AddWithValue("@sp", afterSp);
                cmd.Parameters.AddWithValue("@tp", afterTp);
                cmd.Parameters.AddWithValue("@now", NowText());
                cmd.Parameters.AddWithValue("@cid", characterId);
                cmd.ExecuteNonQuery();
            }
            return new
            {
                success = true,
                character_id = characterId,
                before_sp = beforeSp,
                after_sp = afterSp,
                before_tp = beforeTp,
                after_tp = afterTp,
            };
        }

        // ================= 背包（读） =================

        public object ListItems(string characterId, bool resolveNames)
        {
            characterId = (characterId ?? "").Trim();
            var result = new List<Dictionary<string, object>>();
            using var conn = Open();
            using (var check = conn.CreateCommand())
            {
                check.CommandText = "SELECT COUNT(*) FROM dnf_characters WHERE character_id = @cid AND delete_flag = 0";
                check.Parameters.AddWithValue("@cid", characterId);
                if (Convert.ToInt64(check.ExecuteScalar()) == 0)
                    throw new InvalidOperationException($"角色不存在: {characterId}");
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT i.collection_name, i.entry_key, i.item_id, i.item_count, i.bind_flag, i.expire_at,
       COALESCE((SELECT e.extra_value FROM dnf_inventory_item_extra e
                 WHERE e.character_id = i.character_id AND e.collection_name = i.collection_name
                   AND e.entry_key = i.entry_key AND e.extra_key = 'item_name'), ''),
       COALESCE((SELECT e.extra_value FROM dnf_inventory_item_extra e
                 WHERE e.character_id = i.character_id AND e.collection_name = i.collection_name
                   AND e.entry_key = i.entry_key AND e.extra_key = 'item_kind'), '')
FROM dnf_inventory_items i
WHERE i.character_id = @cid
ORDER BY i.collection_name, CAST(substr(i.entry_key, instr(i.entry_key, ':') + 1) AS INTEGER);";
            cmd.Parameters.AddWithValue("@cid", characterId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var collection = reader.IsDBNull(0) ? "" : reader.GetString(0);
                var entryKey = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var itemId = Convert.ToInt64(reader.GetValue(2));
                var storedName = reader.IsDBNull(6) ? "" : reader.GetString(6);
                var kind = reader.IsDBNull(7) ? "" : reader.GetString(7);
                var rarity = _catalog.ResolveRarityFast(itemId);
                var typeLabel = _catalog.ResolveTypeFast(itemId);

                var name = storedName;
                if (name.Length == 0 && resolveNames && _catalog.Ready)
                {
                    // 背包 UI 请求 names=true 时，名称是展示字段而不是可选元数据。
                    // 先走 O(1) 名称索引；极少数缓存未命中时再解析单条 PVF，
                    // 不允许因为已有 item_kind 就把名称留空并退化成 Item ID。
                    name = _catalog.ResolveNameFast(itemId) ?? _catalog.Resolve(itemId).Name;
                }

                var listType = ParseListType(entryKey);
                var slot = ParseSlot(entryKey);
                var slotSegment = typeLabel.Contains("avatar]", StringComparison.OrdinalIgnoreCase)
                    ? "装扮"
                    : SegmentLabel(listType, slot);
                result.Add(new Dictionary<string, object>
                {
                    ["collection"] = collection,
                    ["entry_key"] = entryKey,
                    ["list_type"] = listType,
                    ["slot"] = slot,
                    ["item_id"] = itemId,
                    ["count"] = Convert.ToInt64(reader.GetValue(3)),
                    ["bind"] = Convert.ToInt64(reader.GetValue(4)),
                    ["expire_at"] = reader.IsDBNull(5) ? null : reader.GetValue(5).ToString(),
                    ["name"] = name,
                    ["kind"] = kind,
                    ["rarity"] = rarity,
                    ["type_label"] = typeLabel,
                    ["slot_segment"] = slotSegment,
                });
            }

            // 已穿戴装备存在独立表 dnf_equipment_entries（背包表里没有它们），
            // 不合并进来的话「背包」页看不到身上穿的装备。表不存在时静默跳过。
            // 用独立连接，避免与上面尚未释放的 reader 冲突。
            try
            {
                using var wearConn = Open();
                using var wear = wearConn.CreateCommand();
                wear.CommandText = @"
SELECT w.entry_key, w.slot_index, w.item_id, w.bind_flag, w.expire_at,
       COALESCE((SELECT e.extra_value FROM dnf_equipment_entry_extra e
                 WHERE e.character_id = w.character_id AND e.entry_key = w.entry_key
                   AND e.extra_key = 'item_name'), '')
FROM dnf_equipment_entries w
WHERE w.character_id = @cid
ORDER BY w.slot_index;";
                wear.Parameters.AddWithValue("@cid", characterId);
                using var wr = wear.ExecuteReader();
                while (wr.Read())
                {
                    var wearKey = wr.IsDBNull(0) ? "" : wr.GetString(0);
                    var slotIndex = wr.IsDBNull(1) ? 0 : Convert.ToInt32(wr.GetValue(1));
                    var wearItemId = Convert.ToInt64(wr.GetValue(2));
                    var storedName = wr.IsDBNull(5) ? "" : wr.GetString(5);
                    var rarity = _catalog.ResolveRarityFast(wearItemId);
                    var typeLabel = _catalog.ResolveTypeFast(wearItemId);

                    var name = storedName;
                    // 已穿戴装备数量很少，角色“装备”页必须始终显示真实名称。
                    // 即使调用方为了背包性能传 names=false，也优先走 O(1) 名称索引；
                    // 索引没有命中时再单条解析 PVF，避免前端退化成 "Item 100322469"。
                    if (name.Length == 0 && _catalog.Ready)
                        name = _catalog.ResolveNameFast(wearItemId) ?? _catalog.Resolve(wearItemId).Name;

                    result.Add(new Dictionary<string, object>
                    {
                        ["collection"] = "wear",
                        ["entry_key"] = "wear:" + wearKey,
                        ["list_type"] = MainListType,
                        ["slot"] = slotIndex,
                        ["item_id"] = wearItemId,
                        ["count"] = 1L,
                        ["bind"] = Convert.ToInt64(wr.GetValue(3)),
                        ["expire_at"] = wr.IsDBNull(4) ? null : wr.GetValue(4).ToString(),
                        ["name"] = name,
                        ["kind"] = "equipment",
                        ["rarity"] = rarity,
                        ["type_label"] = typeLabel,
                        ["slot_segment"] = "穿戴中",
                    });
                }
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                // 旧版 schema 无该表，忽略
            }

            return new { success = true, character_id = characterId, items = result };
        }

        // ================= 复活币 =================

        /// <summary>复活币扫描到的一行（主列表内）。</summary>
        private sealed class WalletRow
        {
            public string EntryKey;
            public long ItemId;
            public long Count;
            public string PvfPath;
            public bool IsLegacyConsumable;
        }

        /// <summary>
        /// 调整角色复活币。
        ///
        /// 权威模型见 go-server internal/modules/dnf/revivecoin/wallet.go：
        /// - 复活币没有独立表，它就是**主列表固定钱包槽位**（默认 0:1）上的一条 item_id=1
        ///   （stackable/coin.stk）堆叠；余额写在 dnf_inventory_items.item_count，
        ///   并在 dnf_inventory_item_extra 里镜像 amount_or_count / count / value_a / instance_value。
        /// - item_id=42 且 pvf_path=stackable/cash/coin_general.stk 的历史「一枚币」消耗品，
        ///   服务端发放时会折算进钱包；这里同样先折算再调整（对齐 MigrateLegacy）。
        /// - 钱包槽位若被别的物品占着，服务端报 slot conflict 而不是覆盖，这里同样拒绝。
        /// </summary>
        public object AdjustReviveCoin(string characterId, long? amount, long? value)
        {
            characterId = (characterId ?? "").Trim();
            if (characterId.Length == 0)
                throw new InvalidOperationException("character_id 不能为空");
            if (amount == null && value == null)
                throw new InvalidOperationException("amount（增量）与 value（覆写）必须传一个");
            if (amount != null && value != null)
                throw new InvalidOperationException("amount 与 value 不能同时传");
            if (value != null && value < 0)
                throw new InvalidOperationException("复活币数量不能为负");

            using var conn = Open();

            using (var check = conn.CreateCommand())
            {
                check.CommandText = "SELECT COUNT(*) FROM dnf_characters WHERE character_id = @cid AND delete_flag = 0";
                check.Parameters.AddWithValue("@cid", characterId);
                if (Convert.ToInt64(check.ExecuteScalar()) == 0)
                    throw new InvalidOperationException($"角色不存在: {characterId}");
            }

            var (slot, walletItemId) = ResolveReviveCoinWallet(conn, characterId);
            var walletKey = ItemKey(MainListType, slot);

            var rows = ScanMainListRows(conn, characterId);
            var occupied = rows.FirstOrDefault(r => r.EntryKey == walletKey);
            if (occupied != null && occupied.ItemId != walletItemId && !occupied.IsLegacyConsumable)
                throw new InvalidOperationException(
                    $"钱包槽位 {walletKey} 被其它物品占着（item_id={occupied.ItemId}），服务端也会拒绝；" +
                    "请先在「背包」页把这个物品处理掉再改复活币。");

            var sources = rows
                .Where(r => r.ItemId == walletItemId || r.IsLegacyConsumable)
                .ToList();

            long consolidatedBefore = 0;
            foreach (var row in sources)
                consolidatedBefore += row.Count;

            var walletBefore = occupied != null && occupied.ItemId == walletItemId ? occupied.Count : 0;
            var after = value ?? consolidatedBefore + amount.Value;
            if (after < 0)
                after = 0;

            var removed = sources.Count(r => r.EntryKey != walletKey);
            var convertedRows = sources.Count(r => r.IsLegacyConsumable);
            long convertedUnits = 0;
            foreach (var row in sources.Where(r => r.IsLegacyConsumable))
                convertedUnits += row.Count;

            using (var tx = conn.BeginTransaction())
            {
                foreach (var row in sources)
                {
                    if (row.EntryKey == walletKey)
                        continue; // 目标槽位复用/改写，不删
                    DeleteSlotsRow(conn, tx, characterId, row.EntryKey);
                }
                UpsertReviveCoinWallet(conn, tx, characterId, walletKey, walletItemId, after);
                TouchInventory(conn, tx, characterId);
                tx.Commit();
            }

            return new
            {
                success = true,
                character_id = characterId,
                wallet_key = walletKey,
                wallet_item_id = walletItemId,
                wallet_before = walletBefore,
                consolidated_before = consolidatedBefore,
                after,
                removed_rows = removed,
                converted_consumable_rows = convertedRows,
                converted_consumable_units = convertedUnits,
            };
        }

        /// <summary>
        /// 取该角色的钱包槽位与钱包物品 ID。允许按角色覆盖，写在 dnf_setting_values 的
        /// scope='character:&lt;cid&gt;:container_state' 的 revive_coin_wallet_slot / revive_coin_item_id，
        /// 与服务端 initial_defaults 一致；缺省 0:1 / item_id=1。读不到设置表时用默认值。
        /// </summary>
        private static (int Slot, long ItemId) ResolveReviveCoinWallet(SqliteConnection conn, string characterId)
        {
            var slot = ReviveCoinWalletSlot;
            var itemId = ReviveCoinWalletItemId;
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT entry_key, entry_value FROM dnf_setting_values
WHERE scope = @scope AND entry_key IN ('revive_coin_wallet_slot', 'revive_coin_item_id');";
                cmd.Parameters.AddWithValue("@scope", "character:" + characterId + ":container_state");
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var key = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    if (!long.TryParse(reader.IsDBNull(1) ? "" : reader.GetString(1),
                            NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                        continue;
                    if (key == "revive_coin_wallet_slot" && parsed >= 0 && parsed <= short.MaxValue)
                        slot = (int)parsed;
                    else if (key == "revive_coin_item_id" && parsed > 0)
                        itemId = parsed;
                }
            }
            catch (SqliteException)
            {
                // 旧 schema 无设置表；默认值就是服务端默认值
            }
            return (slot, itemId);
        }

        /// <summary>把主列表（collection_name='slots'）所有行读出来，顺带带上 pvf_path 供历史消耗品判定。</summary>
        private static List<WalletRow> ScanMainListRows(SqliteConnection conn, string characterId)
        {
            var rows = new List<WalletRow>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT i.entry_key, i.item_id, i.item_count,
       COALESCE((SELECT e.extra_value FROM dnf_inventory_item_extra e
                 WHERE e.character_id = i.character_id AND e.collection_name = i.collection_name
                   AND e.entry_key = i.entry_key AND e.extra_key = 'pvf_path'), '')
FROM dnf_inventory_items i
WHERE i.character_id = @cid AND i.collection_name = 'slots';";
            cmd.Parameters.AddWithValue("@cid", characterId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.IsDBNull(0) ? "" : reader.GetString(0);
                if (ParseListType(key) != MainListType)
                    continue;
                var itemId = Convert.ToInt64(reader.GetValue(1));
                var count = Convert.ToInt64(reader.GetValue(2));
                var path = NormalizePvfPath(reader.IsDBNull(3) ? "" : reader.GetString(3));
                rows.Add(new WalletRow
                {
                    EntryKey = key,
                    ItemId = itemId,
                    Count = count < 0 ? 0 : count,
                    PvfPath = path,
                    IsLegacyConsumable = itemId == ReviveCoinConsumableItemId && path == ReviveCoinConsumablePvfPath,
                });
            }
            return rows;
        }

        private static string NormalizePvfPath(string value)
        {
            return (value ?? "").Replace('\\', '/').Trim().ToLowerInvariant();
        }

        /// <summary>删掉主列表某一行（含它的 extra 行）。</summary>
        private static void DeleteSlotsRow(SqliteConnection conn, SqliteTransaction tx, string characterId, string entryKey)
        {
            DeleteRow(conn, tx, "dnf_inventory_items", characterId, entryKey, "slots", "dnf_inventory_item_extra");
        }

        /// <summary>
        /// 写钱包行。字段组合对齐 go wallet.go 的 walletStack：
        /// item_count = 余额，extra 里 amount_or_count / count / value_a / instance_value 都等于余额
        /// （服务端 walletCountMetadataMatches 会校验这三个键，不一致就会自行重写）。
        /// 已存在的行只改 item_id / item_count，保留 bind_flag、expire_at、raw_entry 等原值。
        /// </summary>
        private static void UpsertReviveCoinWallet(
            SqliteConnection conn,
            SqliteTransaction tx,
            string characterId,
            string walletKey,
            long walletItemId,
            long total)
        {
            using (var upsert = conn.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = @"
INSERT INTO dnf_inventory_items
    (character_id, collection_name, entry_key, item_id, item_count, bind_flag, expire_at, raw_entry)
VALUES (@cid, 'slots', @key, @item, @count, 0, NULL, NULL)
ON CONFLICT(character_id, collection_name, entry_key)
DO UPDATE SET item_id = excluded.item_id, item_count = excluded.item_count;";
                upsert.Parameters.AddWithValue("@cid", characterId);
                upsert.Parameters.AddWithValue("@key", walletKey);
                upsert.Parameters.AddWithValue("@item", walletItemId);
                upsert.Parameters.AddWithValue("@count", total);
                upsert.ExecuteNonQuery();
            }

            var text = total.ToString(CultureInfo.InvariantCulture);
            var extra = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["source"] = "revive_coin_wallet_gmtool",
                ["item_kind"] = "stackable",
                ["pvf_path"] = ReviveCoinWalletPvfPath,
                ["stackable_type"] = "[etc]",
                ["revive_coin_wallet"] = "1",
                ["amount_or_count"] = text,
                ["count"] = text,
                ["value_a"] = text,
                ["instance_value"] = text,
                ["durability"] = "0",
                ["marker_16"] = "0",
            };
            foreach (var pair in extra)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
INSERT INTO dnf_inventory_item_extra (character_id, collection_name, entry_key, extra_key, extra_value)
VALUES (@cid, 'slots', @key, @k, @v)
ON CONFLICT(character_id, collection_name, entry_key, extra_key)
DO UPDATE SET extra_value = excluded.extra_value;";
                cmd.Parameters.AddWithValue("@cid", characterId);
                cmd.Parameters.AddWithValue("@key", walletKey);
                cmd.Parameters.AddWithValue("@k", pair.Key);
                cmd.Parameters.AddWithValue("@v", pair.Value);
                cmd.ExecuteNonQuery();
            }
        }

        // ================= 道具发放 =================

        public object GrantItem(GrantItemRequest req)
        {
            if (req == null)
                throw new InvalidOperationException("请求体为空");

            var plan = BuildGrantPlan(req, out var conn);
            using (conn)
            {
                using (var tx = conn.BeginTransaction())
                {
                    foreach (var placement in plan.Placements)
                    {
                        if (placement.Merge)
                            UpdateStack(conn, tx, plan.CharacterId, plan, placement);
                        else
                            InsertItem(conn, tx, plan.CharacterId, plan, placement);
                    }
                    if (req.UnlockEquipSlots && plan.Item.IsEquipment)
                        UnlockExtraEquipSlots(conn, tx, plan.CharacterId);
                    TouchInventory(conn, tx, plan.CharacterId);
                    tx.Commit();
                }

                return new
                {
                    success = true,
                    character_id = plan.CharacterId,
                    item = plan.Item.ToJson(),
                    list_type = plan.ListType,
                    equipment_options = plan.Item.IsEquipment ? new
                    {
                        upgrade_level = plan.UpgradeLevel,
                        amplify_type = plan.AmplifyType,
                        forge_level = plan.ForgeLevel,
                    } : null,
                    granted = plan.Placements.Sum(p => p.Delta),
                    placements = plan.Placements.Select(p => new
                    {
                        slot = p.Slot,
                        entry_key = p.EntryKey,
                        count = p.Count,
                        delta = p.Delta,
                        merge = p.Merge,
                    }).ToList(),
                    warnings = plan.Warnings,
                };
            }
        }

        /// <summary>
        /// 批量发放：逐条走 GrantItem。每条各自开事务、各自重扫槽位，前一单写入的结果对后一单可见
        /// （同一堆叠品第二单会自动合并进已有堆叠）。单条失败不影响其余条目，逐条回报结果。
        /// </summary>
        public object GrantItemsBatch(List<GrantItemRequest> reqs)
        {
            if (reqs == null || reqs.Count == 0)
                throw new InvalidOperationException("发放清单为空");
            if (reqs.Count > 100)
                throw new InvalidOperationException("单次批量条目过多（上限 100）");

            var results = new List<object>();
            var okCount = 0;
            var grantedTotal = 0L;
            foreach (var req in reqs)
            {
                try
                {
                    var r = GrantItem(req);
                    results.Add(new { success = true, result = r });
                    okCount++;
                    grantedTotal += ReadGranted(r);
                }
                catch (Exception ex)
                {
                    results.Add(new
                    {
                        success = false,
                        item_id = req?.ItemId ?? 0,
                        error = ex.Message,
                    });
                }
            }

            return new
            {
                success = okCount == reqs.Count,
                total = reqs.Count,
                ok = okCount,
                failed = reqs.Count - okCount,
                granted_total = grantedTotal,
                results = results,
            };
        }

        /// <summary>从 GrantItem 的匿名返回值里取 granted（预览结果没有该字段，按 0 处理）。</summary>
        private static long ReadGranted(object grantResult)
        {
            var value = grantResult?.GetType().GetProperty("granted")?.GetValue(grantResult);
            return value == null ? 0 : Convert.ToInt64(value);
        }

        /// <summary>
        /// 解锁额外装备槽位（dnf_characters.ex_equip_slot_stat |= 0x13），
        /// 与 90cn grantlevel90loadout 的 extraSlotMask 行为一致。
        /// 只做位或，不会清掉已有标记。默认关闭。
        /// </summary>
        private static void UnlockExtraEquipSlots(SqliteConnection conn, SqliteTransaction tx, string characterId)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
UPDATE dnf_characters
SET ex_equip_slot_stat = ex_equip_slot_stat | 0x13, updated_at = @now
WHERE character_id = @cid";
            cmd.Parameters.AddWithValue("@now", NowText());
            cmd.Parameters.AddWithValue("@cid", characterId);
            cmd.ExecuteNonQuery();
        }

        private sealed class GrantPlacement
        {
            public int Slot;
            public string EntryKey;
            /// <summary>写入该槽后的总数（新建时等于发放量）。</summary>
            public long Count;
            /// <summary>本次真正新增的数量（合并进已有堆叠时为差值）。</summary>
            public long Delta;
            public bool Merge;
            public byte[] Raw;
        }

        private sealed class GrantPlan
        {
            public string CharacterId;
            public ItemInfo Item;
            public int ListType;
            public int UpgradeLevel;
            public int AmplifyType;
            public int ForgeLevel;
            public int Durability;
            public int BindFlag;
            public List<GrantPlacement> Placements = new();
            public List<string> Warnings = new();
        }

        private GrantPlan BuildGrantPlan(GrantItemRequest req, out SqliteConnection conn)
        {
            conn = null;
            var characterId = (req.CharacterId ?? "").Trim();
            if (characterId.Length == 0)
                throw new InvalidOperationException("character_id 不能为空");
            if (req.ItemId <= 0)
                throw new InvalidOperationException("item_id 无效");
            var count = req.Count <= 0 ? 1 : req.Count;
            if (count > 999999)
                throw new InvalidOperationException("单次发放数量过大（上限 999999）");

            // 先解析物品，才能按类型决定落到哪个容器（主背包 / 时装 / 宠物）
            ItemInfo item = null;
            if (_catalog.Ready)
                item = _catalog.Resolve(req.ItemId);
            if (item == null || !item.Resolved)
            {
                var hint = _catalog.Ready
                    ? "PVF 中找不到该物品（已查 equipment.lst / stackable.lst）"
                    : "PVF 未加载：" + (_catalog.LoadError ?? "未设置路径");
                throw new InvalidOperationException($"物品 {req.ItemId} 无法解析：{hint}");
            }

            var listType = req.ListType ?? AutoListType(item);
            if (listType < 0 || listType > 255)
                throw new InvalidOperationException("list_type 非法");

            var plan = new GrantPlan { CharacterId = characterId, ListType = listType };
            plan.Item = item;

            var upgradeLevel = req.UpgradeLevel ?? 0;
            if (upgradeLevel < 0 || upgradeLevel > 31)
                throw new InvalidOperationException("强化/增幅等级必须在 0-31 之间");
            var amplifyType = req.AmplifyType ?? 0;
            if (amplifyType != 0 && (amplifyType < 1 || amplifyType > 4))
                throw new InvalidOperationException("增幅属性非法：0=无 1=体力 2=精神 3=力量 4=智力");

            var forgeLevel = req.ForgeLevel ?? 0;
            if (forgeLevel < 0 || forgeLevel > 8)
                throw new InvalidOperationException("锻造等级必须在 0-8 之间");
            if ((upgradeLevel != 0 || amplifyType != 0 || forgeLevel != 0) && !IsUpgradableType(item.TypeLabel))
                throw new InvalidOperationException(
                    $"只有武器 / 防具 / 首饰 / 辅助装备 / 魔法石 / 耳环可以设置强化或增幅（该物品是 {item.TypeLabel}）");
            if (amplifyType != 0 && upgradeLevel == 0)
                throw new InvalidOperationException("请先设置增幅等级（0-31），再选择增幅属性");
            if (forgeLevel != 0 && !string.Equals(item.TypeLabel, "[weapon]", StringComparison.Ordinal))
                throw new InvalidOperationException("只有武器可以设置锻造等级");

            var durability = req.Durability ?? item.Durability;
            if (durability < 0 || durability > 65535)
                throw new InvalidOperationException("耐久度超出范围");
            var bindFlag = req.BindFlag ?? 0;
            if (bindFlag != 0 && bindFlag != 1)
                throw new InvalidOperationException("bind_flag 只能是 0 或 1");

            plan.UpgradeLevel = upgradeLevel;
            plan.AmplifyType = amplifyType;
            plan.ForgeLevel = forgeLevel;
            plan.Durability = durability;
            plan.BindFlag = bindFlag;

            SqliteConnection opened = null;
            try
            {
                opened = Open();

                using (var check = opened.CreateCommand())
                {
                    check.CommandText = "SELECT COUNT(*) FROM dnf_characters WHERE character_id = @cid AND delete_flag = 0";
                    check.Parameters.AddWithValue("@cid", characterId);
                    if (Convert.ToInt64(check.ExecuteScalar()) == 0)
                        throw new InvalidOperationException($"角色不存在: {characterId}");
                }

                var occupied = LoadOccupiedSlots(opened, characterId);
                var merge = req.Merge ?? !item.IsEquipment;
                var stackLimit = item.StackLimit > 0 ? item.StackLimit : 999999;

                if (req.Slot != null)
                {
                    // 用户指定槽位
                    var slot = req.Slot.Value;
                    if (slot < 0 || slot > 364)
                        throw new InvalidOperationException("槽位必须在 0-364 之间");
                    var key = ItemKey(listType, slot);
                    var existing = FindStack(opened, characterId, listType, key);
                    if (existing != null && existing.ItemId != req.ItemId)
                        throw new InvalidOperationException($"槽位 {key} 已被其他物品占用（item_id={existing.ItemId}）");
                    if (existing != null && !merge)
                        throw new InvalidOperationException($"槽位 {key} 已存在该物品，取消合并勾选后请换一个槽位");

                    if (existing != null)
                    {
                        var total = existing.Count + count;
                        if (total > stackLimit)
                            throw new InvalidOperationException($"合并后数量 {total} 超过堆叠上限 {stackLimit}");
                        plan.Placements.Add(new GrantPlacement
                        {
                            Slot = slot,
                            EntryKey = key,
                            Count = total,
                            Delta = count,
                            Merge = true,
                            Raw = BuildRaw(listType, slot, item, total, upgradeLevel, durability, amplifyType, forgeLevel),
                        });
                    }
                    else
                    {
                        plan.Placements.Add(new GrantPlacement
                        {
                            Slot = slot,
                            EntryKey = key,
                            Count = count,
                            Delta = count,
                            Merge = false,
                            Raw = BuildRaw(listType, slot, item, count, upgradeLevel, durability, amplifyType, forgeLevel),
                        });
                    }
                    conn = opened;
                    return plan;
                }

                long remaining = count;

                if (merge)
                {
                    // 先填满已有同类堆叠
                    foreach (var stack in FindExistingStacks(opened, characterId, listType, req.ItemId))
                    {
                        if (remaining <= 0)
                            break;
                        if (stack.Count >= stackLimit)
                            continue;
                        var room = stackLimit - stack.Count;
                        var put = Math.Min(room, remaining);
                        if (put <= 0)
                            continue;
                        var total = stack.Count + put;
                        plan.Placements.Add(new GrantPlacement
                        {
                            Slot = stack.Slot,
                            EntryKey = stack.EntryKey,
                            Count = total,
                            Delta = put,
                            Merge = true,
                            Raw = BuildRaw(listType, stack.Slot, item, total, upgradeLevel, durability, amplifyType, forgeLevel),
                        });
                        remaining -= put;
                    }
                }

                var perSlot = item.IsEquipment ? 1L : stackLimit;
                while (remaining > 0)
                {
                    var put = item.IsEquipment ? 1L : Math.Min(perSlot, remaining);
                    var slot = FindFreeSlot(occupied, listType, item);
                    if (slot < 0)
                        throw new InvalidOperationException(NoSlotMessage(listType, item));
                    var key = ItemKey(listType, slot);
                    occupied.Add(key);
                    plan.Placements.Add(new GrantPlacement
                    {
                        Slot = slot,
                        EntryKey = key,
                        Count = put,
                        Delta = put,
                        Merge = false,
                        Raw = BuildRaw(listType, slot, item, put, upgradeLevel, durability, amplifyType, forgeLevel),
                    });
                    remaining -= put;
                }

                if (item.IsEquipment && count > 1)
                    plan.Warnings.Add($"装备不可堆叠，已按 {count} 件分别占用 {count} 个槽位。");
                if (item.IsEquipment && upgradeLevel == 0 && amplifyType == 0
                    && item.TypeLabel.Length > 0 && !IsUpgradableType(item.TypeLabel))
                    plan.Warnings.Add($"该部位 {item.TypeLabel} 通常不能强化/增幅，已按 +0 白装写入。");

                conn = opened;
                return plan;
            }
            catch
            {
                opened?.Dispose();
                conn = null;
                throw;
            }
        }

        /// <summary>
        /// 可强化 / 增幅的部位白名单：武器、防具五件、首饰三件、特殊三件（辅助装备 / 魔法石 / 耳环）。
        /// 时装（[xxx avatar]）、宠物、宠物装备、称号不在其中 —— 这些即使 Kind=equipment 也不写强化位。
        /// </summary>
        private static bool IsUpgradableType(string typeLabel)
        {
            var value = typeLabel.Trim().ToLowerInvariant();
            return value is "[weapon]" or "[coat]" or "[pants]" or "[shoulder]" or "[waist]" or "[shoes]"
                or "[wrist]" or "[amulet]" or "[ring]"
                or "[support]" or "[magic stone]" or "[earring]";
        }

        private sealed class StackRow
        {
            public int Slot;
            public string EntryKey;
            public long ItemId;
            public long Count;
        }

        private static HashSet<string> LoadOccupiedSlots(SqliteConnection conn, string characterId)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT entry_key FROM dnf_inventory_items WHERE character_id = @cid AND collection_name = 'slots'";
            cmd.Parameters.AddWithValue("@cid", characterId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                    set.Add(reader.GetString(0));
            }
            return set;
        }

        private static StackRow FindStack(SqliteConnection conn, string characterId, int listType, string entryKey)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT item_id, item_count FROM dnf_inventory_items
WHERE character_id = @cid AND collection_name = 'slots' AND entry_key = @key";
            cmd.Parameters.AddWithValue("@cid", characterId);
            cmd.Parameters.AddWithValue("@key", entryKey);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;
            return new StackRow
            {
                Slot = ParseSlot(entryKey),
                EntryKey = entryKey,
                ItemId = Convert.ToInt64(reader.GetValue(0)),
                Count = Convert.ToInt64(reader.GetValue(1)),
            };
        }

        private static List<StackRow> FindExistingStacks(SqliteConnection conn, string characterId, int listType, long itemId)
        {
            var rows = new List<StackRow>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT entry_key, item_count FROM dnf_inventory_items
WHERE character_id = @cid AND collection_name = 'slots' AND item_id = @item
  AND entry_key LIKE @prefix";
            cmd.Parameters.AddWithValue("@cid", characterId);
            cmd.Parameters.AddWithValue("@item", itemId);
            cmd.Parameters.AddWithValue("@prefix", listType + ":%");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.IsDBNull(0) ? "" : reader.GetString(0);
                if (ParseListType(key) != listType)
                    continue;
                rows.Add(new StackRow
                {
                    Slot = ParseSlot(key),
                    EntryKey = key,
                    ItemId = itemId,
                    Count = Convert.ToInt64(reader.GetValue(1)),
                });
            }
            rows.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            return rows;
        }

        /// <summary>
        /// 自动选槽：先试「该物品类型对应的分区」，满了再按分区表顺序回退。
        /// 分区定义见 <see cref="AllSegments"/>，物品类型判定见 <see cref="PreferredSegment"/>。
        /// </summary>
        private static int FindFreeSlot(HashSet<string> occupied, int listType, ItemInfo item)
        {
            foreach (var (start, end) in SlotSegments(listType, item))
            {
                for (var slot = start; slot <= end; slot++)
                {
                    if (!occupied.Contains(ItemKey(listType, slot)))
                        return slot;
                }
            }
            return -1;
        }

        private static IEnumerable<(int Start, int End)> SlotSegments(int listType, ItemInfo item)
        {
            var all = AllSegments(listType);
            if (all.Count == 0)
            {
                yield return (0, 120);
                yield break;
            }
            var preferred = PreferredSegment(listType, item);
            if (preferred.HasValue)
                yield return preferred.Value;
            // 首选区满了再按顺序回退，保持「总有一个能放下」的行为
            foreach (var seg in all)
            {
                if (!preferred.HasValue || seg != preferred.Value)
                    yield return seg;
            }
        }

        /// <summary>
        /// 各容器的分区表，与 go-server `inventory.sortSegment`（owner.go:2504）逐条对齐：
        ///   主背包(0)  装备 9-64 / 消耗品 65-120 / 材料 121-176 / 任务 177-232 / 副职业 233-288 / 徽章 289-344
        ///   时装(1)    0-209        个人仓库(2) 0-151        公会勋章(38) 0-61
        ///   宠物(7)    宠物 0-139 / 宠物装备 140-188 / 宠物饲料 189-238
        /// 289-344 不在 sortSegment 里，但服务端库里徽章确实落在 0:289~0:292，故保留为最低优先级兜底。
        /// </summary>
        private static List<(int Start, int End)> AllSegments(int listType)
        {
            switch (listType)
            {
                case 0:
                    return new List<(int, int)> { (9, 64), (65, 120), (121, 176), (177, 232), (233, 288), (289, 344) };
                case 1:
                    return new List<(int, int)> { (0, 209) };
                case 2:
                    return new List<(int, int)> { (0, 151) };
                case 7:
                    return new List<(int, int)> { (0, 139), (140, 188), (189, 238) };
                case 38:
                    return new List<(int, int)> { (0, 61) };
                default:
                    return new List<(int, int)>();
            }
        }

        /// <summary>
        /// 物品的首选分区。类型判定有两条硬证据来源：
        /// ① go-server 的分区表（装备 9-64 / 消耗品 65-120 / 材料 121-176 / 任务 177-232 / 副职业 233-288）；
        /// ② 服务端库 runtime/data/dnf90.db 里真实玩家的摆放：`[material]` 全在 121-136、
        ///    `[quest]` 全在 177-183、`[waste]`/`[booster]`/`[throw]` 全在 65-113、
        ///    徽章 `[avatar emblem]` 在 289-292、时装在 list_type=1、宠物/宠物装备/饲料在 list_type=7。
        /// 以前所有堆叠都从 65 开始找，于是材料、设计图、礼盒在游戏里全挤进「消耗品」页签。
        /// </summary>
        private static (int Start, int End)? PreferredSegment(int listType, ItemInfo item)
        {
            var type = (item == null ? "" : item.TypeLabel ?? "").Trim().ToLowerInvariant();
            if (listType == MainListType)
            {
                if (item != null && item.IsEquipment)
                    return (9, 64);
                if (type.Length == 0)
                    return (65, 120);
                if (type.StartsWith("[material", StringComparison.Ordinal))   // [material] / [material expert job] / [material instant item]
                    return (121, 176);
                if (type.StartsWith("[recipe", StringComparison.Ordinal))     // 设计图
                    return (121, 176);
                if (type.Contains("legacy"))                                 // [upgradable legacy] 等传承箱
                    return (121, 176);
                if (type == "[set]" || type == "[monster tarot card]" || type == "[avatar gift]")
                    return (121, 176);
                if (type.StartsWith("[quest", StringComparison.Ordinal))      // [quest] / [quest receive]
                    return (177, 232);
                if (type.StartsWith("[avatar emblem", StringComparison.Ordinal))
                    return (289, 344);
                return (65, 120);                                            // [waste]* / [booster]* / [cera]* / [etc] / [throw] …
            }
            if (listType == 7)
            {
                if (item != null && item.IsEquipment)
                    return type.StartsWith("[artifact", StringComparison.Ordinal) ? (140, 188) : (0, 139);
                return (189, 238);                                           // 宠物饲料等
            }
            return null;
        }

        /// <summary>
        /// 按物品类型决定发放容器（list_type）。以前一律塞主背包，于是装扮也进了装备区。
        /// 判定依据是 PVF 的类型标签，已用 go-server 源码与真实库双重验证：
        ///   装备 `[coat avatar]` / `[weapon avatar]` / `[aurora avatar]` …  → 时装容器（1）
        ///   装备 `[artifact blue]` / `[creature]`                          → 宠物容器（7）0-139 / 140-188
        ///   堆叠 `[feed]`（宠物饲料）                                       → 宠物容器（7）189-238
        ///   其余（含称号 [title name]）                                     → 主背包（0）
        /// 前端可以显式传 list_type 覆盖这里。
        /// </summary>
        public static int AutoListType(ItemInfo item)
        {
            if (item == null)
                return MainListType;
            var type = (item.TypeLabel ?? "").Trim().ToLowerInvariant();

            // ⚠️ 宠物饲料是**堆叠类**，必须在「非装备一律回主背包」之前判掉，
            // 否则它永远到不了下面那段装备判定，只会落进主背包消耗品区 65-120。
            // go-server `isCurrentCeraShopPetConsumable` 明确按 `[feed]` 这个类型标签判定，
            // 注释写明「this is a type rule rather than an item-id/name exception」；
            // 目标段是 list 7 的宠物消耗品 189-238（magic_box_pvf.go / cera_shop_purchase.go）。
            if (type == "[feed]")
                return 7;

            if (!item.IsEquipment)
                return MainListType;
            if (type.EndsWith(" avatar]", StringComparison.Ordinal))
                return 1;
            if (type.StartsWith("[artifact", StringComparison.Ordinal) || type == "[creature]")
                return 7;
            return MainListType;
        }

        /// <summary>选不到空槽时的报错文案，按目标容器给出准确提示。</summary>
        private static string NoSlotMessage(int listType, ItemInfo item)
        {
            if (listType == MainListType)
                return item != null && item.IsEquipment
                    ? "主背包装备区（9-64）没有空槽位"
                    : "主背包没有空槽位（消耗品 65-120 / 材料 121-176 / 任务品 177-232 / 副职业 233-288 均已满）";
            if (listType == 1)
                return "时装栏（list_type=1，0-209）没有空槽位";
            if (listType == 7)
                return "宠物栏（list_type=7，宠物 0-139 / 宠物装备 140-188 / 宠物饲料 189-238）没有空槽位";
            if (listType == 2)
                return "个人仓库（list_type=2，0-151）没有空槽位";
            return $"容器 list_type={listType} 没有空槽位";
        }

        private static string ItemKey(int listType, int slot)
        {
            return listType.ToString(CultureInfo.InvariantCulture) + ":" + slot.ToString(CultureInfo.InvariantCulture);
        }

        public static int ParseListType(string entryKey)
        {
            if (string.IsNullOrEmpty(entryKey))
                return -1;
            var colon = entryKey.IndexOf(':');
            if (colon <= 0)
                return -1;
            return int.TryParse(entryKey[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : -1;
        }

        public static int ParseSlot(string entryKey)
        {
            if (string.IsNullOrEmpty(entryKey))
                return -1;
            var colon = entryKey.IndexOf(':');
            if (colon < 0 || colon + 1 >= entryKey.Length)
                return -1;
            return int.TryParse(entryKey[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : -1;
        }

        public static string SegmentLabel(int listType, int slot)
        {
            if (listType != MainListType)
                return ListTypeLabel(listType);
            if (slot <= 2) return "货币";
            if (slot <= 8) return "快捷栏";
            if (slot <= 64) return "装备";
            if (slot <= 120) return "消耗品";
            if (slot <= 176) return "材料";
            if (slot <= 232) return "任务品";
            if (slot <= 288) return "副职业材料";
            if (slot <= 353) return "其他";
            if (slot <= 359) return "账号晶块";
            if (slot <= 364) return "灵魂仓库";
            return "其他";
        }

        public static string ListTypeLabel(int listType)
        {
            switch (listType)
            {
                case 0: return "主背包";
                case 1: return "装扮";
                case 2: return "个人仓库";
                case 3: return "穿戴";
                case 7: return "宠物";
                case 12: return "账号金库";
                case 17: return "外观栏";
                case 38: return "公会勋章";
                default: return "列表" + listType;
            }
        }

        /// <summary>
        /// 构造 0x77 字节 ItemCore，布局与 90cn
        /// cmd/scratch/grantlevel90loadout/main.go 的 buildRaw 一致。
        /// </summary>
        public static byte[] BuildRaw(int listType, int slot, ItemInfo item, long count, int upgradeLevel, int durability, int amplifyType, int forgeLevel)
        {
            var raw = new byte[ItemRowSize];
            WriteU16(raw, 0x00, (ushort)slot);
            WriteU32(raw, 0x02, (uint)item.Id);

            uint amount;
            if (listType == MainListType && item.IsEquipment)
                amount = TopQualitySeed;            // 装备品级拉满
            else
                amount = (uint)Math.Min(count, uint.MaxValue);
            WriteU32(raw, 0x06, amount);

            raw[0x0A] = (byte)(upgradeLevel & 0x1F);
            WriteU16(raw, 0x0B, (ushort)Math.Clamp(durability, 0, 65535));

            if (!item.IsEquipment)
                WriteU32(raw, 0x0E, (uint)item.Id);

            if (amplifyType > 0)
            {
                raw[0x13] = (byte)amplifyType;
                WriteU16(raw, 0x14, AmplifyBaseValue);
            }

            // 90CN current 0x77 row preserves raw+0x27..+0x37 as one fixed equipment block.
            // Aligning the classic ItemSlot tail after the current row's +2-byte prefix expansion
            // places separate-upgrade / forging at raw+0x35. The server forwards this block intact.
            if (item.IsEquipment && string.Equals(item.TypeLabel, "[weapon]", StringComparison.Ordinal))
                raw[0x35] = (byte)Math.Clamp(forgeLevel, 0, 8);
            return raw;
        }

        private static void WriteU16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        private static void WriteU32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
            buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
            buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static void InsertItem(
            SqliteConnection conn,
            SqliteTransaction tx,
            string characterId,
            GrantPlan plan,
            GrantPlacement placement)
        {
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = @"
INSERT INTO dnf_inventory_items
    (character_id, collection_name, entry_key, item_id, item_count, bind_flag, expire_at, raw_entry)
VALUES (@cid, 'slots', @key, @item, @count, @bind, NULL, @raw)";
                insert.Parameters.AddWithValue("@cid", characterId);
                insert.Parameters.AddWithValue("@key", placement.EntryKey);
                insert.Parameters.AddWithValue("@item", plan.Item.Id);
                insert.Parameters.AddWithValue("@count", placement.Count);
                insert.Parameters.AddWithValue("@bind", plan.BindFlag);
                insert.Parameters.AddWithValue("@raw", placement.Raw);
                insert.ExecuteNonQuery();
            }
            WriteExtras(conn, tx, characterId, placement, plan);
        }

        private static void UpdateStack(
            SqliteConnection conn,
            SqliteTransaction tx,
            string characterId,
            GrantPlan plan,
            GrantPlacement placement)
        {
            using (var update = conn.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = @"
UPDATE dnf_inventory_items
SET item_count = @count, raw_entry = @raw
WHERE character_id = @cid AND collection_name = 'slots' AND entry_key = @key";
                update.Parameters.AddWithValue("@count", placement.Count);
                update.Parameters.AddWithValue("@raw", placement.Raw);
                update.Parameters.AddWithValue("@cid", characterId);
                update.Parameters.AddWithValue("@key", placement.EntryKey);
                update.ExecuteNonQuery();
            }
            WriteExtras(conn, tx, characterId, placement, plan);
        }

        /// <summary>
        /// 元数据键值对齐 grantlevel90loadout.itemExtra：
        /// 装备写 durability / max_durability / quality_seed（+ 强化 / 增幅键），
        /// 堆叠写 amount / amount_or_count / count / value_a。
        /// 一律 upsert，避免合并堆叠时留下过期数值。
        /// </summary>
        private static void WriteExtras(
            SqliteConnection conn,
            SqliteTransaction tx,
            string characterId,
            GrantPlacement placement,
            GrantPlan plan)
        {
            var item = plan.Item;
            var extra = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["source"] = "GmTool90CN",
                ["item_name"] = item.Name,
                ["item_kind"] = item.Kind,
                ["pvf_path"] = item.PvfPath,
            };
            if (item.TypeLabel.Length > 0)
                extra[item.IsEquipment ? "equipment_type" : "stackable_type"] = item.TypeLabel;

            if (item.IsEquipment)
            {
                var durability = plan.Durability.ToString(CultureInfo.InvariantCulture);
                extra["durability"] = durability;
                extra["max_durability"] = durability;
                if (plan.ListType == MainListType)
                    extra["quality_seed"] = TopQualitySeed.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                var text = placement.Count.ToString(CultureInfo.InvariantCulture);
                extra["amount"] = text;
                extra["amount_or_count"] = text;
                extra["count"] = text;
                extra["value_a"] = item.Id.ToString(CultureInfo.InvariantCulture);
            }

            if (item.IsEquipment && plan.UpgradeLevel != 0)
            {
                var text = plan.UpgradeLevel.ToString(CultureInfo.InvariantCulture);
                extra["ext_data0"] = text;
                extra["packed_flag_byte"] = text;
                extra["reinforce"] = text;
                extra["upgrade_level"] = text;
            }

            if (item.IsEquipment && plan.AmplifyType != 0)
            {
                var typeValue = plan.AmplifyType.ToString(CultureInfo.InvariantCulture);
                var baseValue = AmplifyBaseValue.ToString(CultureInfo.InvariantCulture);
                foreach (var key in new[] { "amplify_type", "amplification_type", "byte_13", "value_13", "value_c" })
                    extra[key] = typeValue;
                foreach (var key in new[] { "amplify_value", "amplification_value", "marker_16", "marker16", "value_d" })
                    extra[key] = baseValue;
            }

            if (item.IsEquipment && string.Equals(item.TypeLabel, "[weapon]", StringComparison.Ordinal) && plan.ForgeLevel != 0)
            {
                var forge = plan.ForgeLevel.ToString(CultureInfo.InvariantCulture);
                foreach (var key in new[] { "forge_level", "separate_upgrade", "separate_upgrade_level", "byte_35" })
                    extra[key] = forge;
            }

            foreach (var pair in extra)
            {
                using var upsert = conn.CreateCommand();
                upsert.Transaction = tx;
                upsert.CommandText = @"
INSERT INTO dnf_inventory_item_extra (character_id, collection_name, entry_key, extra_key, extra_value)
VALUES (@cid, 'slots', @key, @k, @v)
ON CONFLICT(character_id, collection_name, entry_key, extra_key)
DO UPDATE SET extra_value = excluded.extra_value;";
                upsert.Parameters.AddWithValue("@cid", characterId);
                upsert.Parameters.AddWithValue("@key", placement.EntryKey);
                upsert.Parameters.AddWithValue("@k", pair.Key);
                upsert.Parameters.AddWithValue("@v", pair.Value);
                upsert.ExecuteNonQuery();
            }
        }

        private static void TouchInventory(SqliteConnection conn, SqliteTransaction tx, string characterId)
        {
            using (var upsert = conn.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = @"
INSERT INTO dnf_inventories (character_id, updated_at) VALUES (@cid, @now)
ON CONFLICT(character_id) DO UPDATE SET updated_at = excluded.updated_at;";
                upsert.Parameters.AddWithValue("@cid", characterId);
                upsert.Parameters.AddWithValue("@now", NowText());
                upsert.ExecuteNonQuery();
            }
        }

        // ================= 背包 / 穿戴条目删除 =================

        /// <summary>
        /// 删除单个背包/穿戴条目。
        /// 背包条目落 dnf_inventory_items；穿戴条目落 dnf_equipment_entries。
        /// </summary>
        public object DeleteInventoryItem(string characterId, InventoryRef item)
        {
            characterId = (characterId ?? "").Trim();
            item ??= new InventoryRef();

            using var conn = Open();
            EnsureCharacterExists(conn, characterId);

            var collection = (item.Collection ?? "").Trim();
            var entryKey = (item.EntryKey ?? "").Trim();
            if (entryKey.Length == 0)
                throw new InvalidOperationException("条目缺少 entry_key");

            var isWear = string.Equals(collection, WearCollection, StringComparison.OrdinalIgnoreCase);
            if (isWear && entryKey.StartsWith(WearKeyPrefix, StringComparison.OrdinalIgnoreCase))
                entryKey = entryKey.Substring(WearKeyPrefix.Length);
            if (!isWear && string.Equals(collection, "slots", StringComparison.OrdinalIgnoreCase))
            {
                var listType = ParseListType(entryKey);
                var slot = ParseSlot(entryKey);
                if (listType == 0 && slot >= 0 && slot <= 2)
                    throw new InvalidOperationException("固定钱包槽位 0:0~0:2 受保护，不能直接删除");
            }

            using var tx = conn.BeginTransaction();
            var removed = isWear
                ? DeleteRow(conn, tx, "dnf_equipment_entries", characterId, entryKey, null, "dnf_equipment_entry_extra")
                : DeleteRow(conn, tx, "dnf_inventory_items", characterId, entryKey, collection, "dnf_inventory_item_extra");
            if (removed != 1)
                throw new InvalidOperationException("条目不存在（可能已被删除）");

            tx.Commit();
            return new
            {
                success = true,
                character_id = characterId,
                collection,
                entry_key = entryKey,
                deleted = true,
            };
        }

        /// <summary>
        /// 清空角色背包。只处理 collection_name='slots'，不碰穿戴装备；
        /// 固定钱包槽位 listType=0 / slot 0..2 永久保留。
        /// </summary>
        public object ClearInventory(string characterId)
        {
            characterId = (characterId ?? "").Trim();
            using var conn = Open();
            EnsureCharacterExists(conn, characterId);

            var targets = new List<(string EntryKey, long Count)>();
            using (var read = conn.CreateCommand())
            {
                read.CommandText = @"
SELECT entry_key, item_count
FROM dnf_inventory_items
WHERE character_id=@cid AND collection_name='slots'
ORDER BY entry_key;";
                read.Parameters.AddWithValue("@cid", characterId);
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    var entryKey = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    var listType = ParseListType(entryKey);
                    var slot = ParseSlot(entryKey);
                    if (listType == 0 && slot >= 0 && slot <= 2)
                        continue;
                    targets.Add((entryKey, Math.Max(0L, Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture))));
                }
            }

            using var tx = conn.BeginTransaction();
            var deleted = 0;
            long quantity = 0;
            foreach (var target in targets)
            {
                var removed = DeleteRow(conn, tx, "dnf_inventory_items", characterId, target.EntryKey, "slots", "dnf_inventory_item_extra");
                if (removed == 1)
                {
                    deleted++;
                    quantity += target.Count;
                }
            }
            tx.Commit();

            return new
            {
                success = true,
                character_id = characterId,
                deleted_slots = deleted,
                deleted_quantity = quantity,
                protected_slots = 3,
            };
        }

        private static void EnsureCharacterExists(SqliteConnection conn, string characterId)
        {
            if (string.IsNullOrWhiteSpace(characterId))
                throw new InvalidOperationException("character_id 不能为空");
            using var check = conn.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM dnf_characters WHERE character_id=@cid AND delete_flag=0";
            check.Parameters.AddWithValue("@cid", characterId);
            if (Convert.ToInt64(check.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) == 0)
                throw new InvalidOperationException("角色不存在: " + characterId);
        }

        /// <summary>
        /// 删一行主表，连带它的 extra 行。collection 传 null 表示该表没有 collection_name 列
        /// （dnf_equipment_entries / dnf_equipment_entry_extra 就是这种）。返回主表实际删除行数。
        /// </summary>
        private static int DeleteRow(
            SqliteConnection conn, SqliteTransaction tx,
            string mainTable, string characterId, string entryKey, string collection,
            string extraTable)
        {
            var byCollection = collection != null;
            var tail = byCollection ? " AND collection_name = @col" : "";

            using (var delExtra = conn.CreateCommand())
            {
                delExtra.Transaction = tx;
                delExtra.CommandText = $"DELETE FROM {extraTable} WHERE character_id = @cid AND entry_key = @key{tail}";
                delExtra.Parameters.AddWithValue("@cid", characterId);
                delExtra.Parameters.AddWithValue("@key", entryKey);
                if (byCollection) delExtra.Parameters.AddWithValue("@col", collection);
                delExtra.ExecuteNonQuery();
            }

            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM {mainTable} WHERE character_id = @cid AND entry_key = @key{tail}";
            del.Parameters.AddWithValue("@cid", characterId);
            del.Parameters.AddWithValue("@key", entryKey);
            if (byCollection) del.Parameters.AddWithValue("@col", collection);
            return del.ExecuteNonQuery();
        }

        // ================= 邮件 =================

        /// <summary>
        /// 清空邮箱。characterId 为空 = 清所有角色（含已删角色的孤儿邮件）。
        /// 邮件散在 MailTables 那 5 张表里，全部以 character_id 作收件人维度，逐表 DELETE。
        /// 服务端本身用 dnf_mails.deleted_flag 做软删除，这里是硬删除（GM 清理语义）。
        /// 缺表的旧 schema 会跳过该表而不是整体失败。
        /// </summary>
        public object ClearMail(string characterId)
        {
            var all = string.IsNullOrWhiteSpace(characterId);
            using var conn = Open();

            if (!all)
            {
                characterId = characterId.Trim();
                using var check = conn.CreateCommand();
                check.CommandText = "SELECT COUNT(*) FROM dnf_characters WHERE character_id = @cid AND delete_flag = 0";
                check.Parameters.AddWithValue("@cid", characterId);
                if (Convert.ToInt64(check.ExecuteScalar()) == 0)
                    throw new InvalidOperationException($"角色不存在: {characterId}");
            }

            // 先探明哪些表存在，再开事务（TableExists 不进事务，避免命令与事务状态纠缠）。
            var existing = MailTables.Where(t => TableExists(conn, t)).ToList();

            using var tx = conn.BeginTransaction();
            var deleted = 0L;
            var tables = new List<Dictionary<string, object>>();
            foreach (var table in existing)
            {
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = all ? $"DELETE FROM {table}" : $"DELETE FROM {table} WHERE character_id = @cid";
                if (!all) del.Parameters.AddWithValue("@cid", characterId);
                var n = del.ExecuteNonQuery();
                deleted += n;
                tables.Add(new Dictionary<string, object> { ["table"] = table, ["deleted"] = n });
            }
            tx.Commit();

            return new
            {
                success = true,
                scope = all ? "all" : "character",
                character_id = all ? null : characterId,
                deleted,
                tables,
            };
        }

        private static bool TableExists(SqliteConnection conn, string table)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @n";
            cmd.Parameters.AddWithValue("@n", table);
            return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
        }

        // ================= 工具 =================

        /// <summary>与 go 服务端一致的时间文本格式（例如 2026-09-11 08:47:44.0065229 +0000 UTC）。</summary>
        private static string NowText()
        {
            return DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture) + " +0000 UTC";
        }

        private static long ParseLongText(SqliteDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal))
                return 0;
            var value = reader.GetValue(ordinal);
            if (value is long l)
                return l;
            return long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;
        }
    }

    /// <summary>发放道具请求（前端字段 camelCase）。</summary>
    public sealed class GrantItemRequest
    {
        public string CharacterId { get; set; }
        public long ItemId { get; set; }
        public int Count { get; set; } = 1;
        public int? ListType { get; set; }
        public int? Slot { get; set; }
        public int? UpgradeLevel { get; set; }
        public int? AmplifyType { get; set; }
        public int? ForgeLevel { get; set; }
        public int? Durability { get; set; }
        public int? BindFlag { get; set; }
        public bool? Merge { get; set; }
        public bool UnlockEquipSlots { get; set; }
    }

    /// <summary>
    /// 删除条目的定位项：collection_name + entry_key 唯一定位一行。
    /// 穿戴中装备传 collection = "wear"（entry_key 带不带 "wear:" 前缀都能识别）。
    /// </summary>
    public sealed class InventoryRef
    {
        [JsonPropertyName("collection")]
        public string Collection { get; set; }

        /// <summary>
        /// 必须显式标 snake_case：ListItems 的输出和前端内部都用 entry_key，
        /// 而 Minimal API 默认的 camelCase 策略只认 entryKey —— 不加这个注解会静默丢字段，
        /// 表现为「条目缺少 entry_key」。
        /// </summary>
        [JsonPropertyName("entry_key")]
        public string EntryKey { get; set; }
    }
}
