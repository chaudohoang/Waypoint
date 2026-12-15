using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Waypoint.Pob;

/// <summary>
/// Pure-C# offline SQLite reader, backup helper, and transactional build applier for LocalExile saves.
/// Supports both relational (<c>data/characters.db</c> + <c>data/auth.db</c>) and legacy JSON (<c>data/saves.db</c>) layouts.
/// All connections use <c>Pooling=false</c> so database files are never kept locked.
/// </summary>
public static class PobSaveApplier
{
    static readonly string[] ClassNames = ["Scion", "Marauder", "Ranger", "Witch", "Duelist", "Templar", "Shadow"];
    static readonly JsonSerializerOptions JsonOpts = new();

    /// <summary>
    /// Lists all accounts and their characters from the LocalExile save database in <paramref name="repoRoot"/>.
    /// Read-only and safe to call even if Python is not installed.
    /// </summary>
    public static IReadOnlyList<PobAccountInfo> ListAccountsAndCharacters(string repoRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        var (mainDb, authDb) = LocateDatabases(repoRoot);
        if (mainDb is null || !File.Exists(mainDb))
            return [];

        var ascendancyNames = LoadAscendancyDisplayNames(repoRoot);

        using var conn = Open(mainDb, readOnly: true);
        bool split = AttachAuthIfNeeded(conn, authDb);
        string authSchema = split ? "auth" : "main";

        var accounts = new List<(string Id, string Name, List<PobCharacterInfo> Chars)>();
        var byAccountId = new Dictionary<string, (string Id, string Name, List<PobCharacterInfo> Chars)>(StringComparer.OrdinalIgnoreCase);

        if (!TableExists(conn, authSchema, "accounts") || !TableExists(conn, "main", "account_characters"))
            return [];

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT id, name FROM {Quote(authSchema)}.accounts ORDER BY name COLLATE NOCASE, id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string id = r.GetString(0);
                string name = r.GetString(1);
                var entry = (id, name, new List<PobCharacterInfo>());
                accounts.Add(entry);
                byAccountId[id] = entry;
            }
        }

        if (IsRelational(conn))
        {
            var acCols = GetColumns(conn, "main", "account_characters");
            bool hasHcDeath = acCols.Contains("hardcore_death_league");
            bool hasAscTable = TableExists(conn, "main", "character_ascendancies");

            var savesByName = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            using (var sCmd = conn.CreateCommand())
            {
                sCmd.CommandText = "SELECT id, name FROM character_saves WHERE deleted_utc IS NULL";
                using var sr = sCmd.ExecuteReader();
                while (sr.Read()) savesByName[sr.GetString(1)] = sr.GetInt64(0);
            }

            var ascBySave = new Dictionary<long, string>();
            if (hasAscTable)
            {
                using var aCmd = conn.CreateCommand();
                aCmd.CommandText = "SELECT save, ascendancy FROM character_ascendancies WHERE ascendancy IS NOT NULL";
                using var ar = aCmd.ExecuteReader();
                while (ar.Read()) ascBySave[ar.GetInt64(0)] = ar.GetString(1);
            }

            string hcExpr = hasHcDeath ? "hardcore_death_league" : "NULL";
            using var cCmd = conn.CreateCommand();
            cCmd.CommandText = $"SELECT id, account_id, name, class, level, league, {hcExpr} FROM account_characters ORDER BY created_utc, id";
            using var cr = cCmd.ExecuteReader();
            while (cr.Read())
            {
                string charId = cr.GetString(0);
                string accId = cr.GetString(1);
                if (!byAccountId.TryGetValue(accId, out var owner)) continue;
                string charName = cr.GetString(2);
                int classIndex = checked((int)cr.GetInt64(3));
                int level = checked((int)cr.GetInt64(4));
                string league = cr.GetString(5);
                bool hcDead = !cr.IsDBNull(6) && !string.IsNullOrEmpty(cr.GetString(6));
                bool hasSave = savesByName.TryGetValue(charName, out long saveId);
                string ascId = hasSave && ascBySave.TryGetValue(saveId, out var a) ? a : "";
                string ascDisplay = ascId.Length > 0 && ascendancyNames.TryGetValue(ascId, out var dn) ? dn : ascId;
                string className = classIndex >= 0 && classIndex < ClassNames.Length ? ClassNames[classIndex] : classIndex.ToString(CultureInfo.InvariantCulture);

                owner.Chars.Add(new PobCharacterInfo(
                    charId, accId, owner.Name, charName, level, className, ascDisplay, league, hcDead, hasSave));
            }
        }
        else
        {
            var savesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (TableExists(conn, "main", "characters"))
            {
                using var sCmd = conn.CreateCommand();
                sCmd.CommandText = "SELECT name, save FROM characters";
                using var sr = sCmd.ExecuteReader();
                while (sr.Read()) savesByName[sr.GetString(0)] = sr.GetString(1);
            }

            using var cCmd = conn.CreateCommand();
            cCmd.CommandText = "SELECT id, account_id, name, character FROM account_characters ORDER BY created_utc, id";
            using var cr = cCmd.ExecuteReader();
            while (cr.Read())
            {
                string charId = cr.GetString(0);
                string accId = cr.GetString(1);
                if (!byAccountId.TryGetValue(accId, out var owner)) continue;
                string charName = cr.GetString(2);
                using var doc = JsonDocument.Parse(cr.GetString(3));
                var root = doc.RootElement;
                int classIndex = root.TryGetProperty("Class", out var cls) && cls.TryGetInt32(out int ci) ? ci : 0;
                int level = root.TryGetProperty("Level", out var lvl) && lvl.TryGetInt32(out int lv) ? lv : 1;
                string league = root.TryGetProperty("League", out var lg) ? lg.GetString() ?? "" : "";
                bool hcDead = root.TryGetProperty("HardcoreDeath", out var hc) && hc.ValueKind == JsonValueKind.Object;
                bool hasSave = savesByName.TryGetValue(charName, out string? saveJson);
                string ascId = "";
                if (hasSave && !string.IsNullOrEmpty(saveJson))
                {
                    try
                    {
                        using var sdoc = JsonDocument.Parse(saveJson);
                        if (sdoc.RootElement.TryGetProperty("MainAscendancy", out var ma) && ma.ValueKind == JsonValueKind.Object
                            && ma.TryGetProperty("Selection", out var sel) && sel.ValueKind == JsonValueKind.Object
                            && sel.TryGetProperty("Id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                            ascId = idEl.GetString() ?? "";
                    }
                    catch (JsonException) { }
                }
                string ascDisplay = ascId.Length > 0 && ascendancyNames.TryGetValue(ascId, out var dn) ? dn : ascId;
                string className = classIndex >= 0 && classIndex < ClassNames.Length ? ClassNames[classIndex] : classIndex.ToString(CultureInfo.InvariantCulture);

                owner.Chars.Add(new PobCharacterInfo(
                    charId, accId, owner.Name, charName, level, className, ascDisplay, league, hcDead, hasSave));
            }
        }

        return [.. accounts.Select(a => new PobAccountInfo(a.Id, a.Name, a.Chars))];
    }

    /// <summary>
    /// Creates a consistent SQLite backup of <c>characters.db</c> + <c>auth.db</c> (or legacy <c>saves.db</c>)
    /// in <paramref name="backupDir"/> using <see cref="SqliteConnection.BackupDatabase(SqliteConnection)"/>.
    /// </summary>
    public static PobBackupResult CreateSqliteBackup(string repoRoot, string backupDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDir);

        var (mainDb, authDb) = LocateDatabases(repoRoot);
        if (mainDb is null || !File.Exists(mainDb))
            throw new FileNotFoundException("No LocalExile save database (data/characters.db or data/saves.db) was found to back up.");

        Directory.CreateDirectory(backupDir);
        var backedUp = new List<string>();

        void BackupOne(string sourcePath)
        {
            string destPath = Path.Combine(backupDir, Path.GetFileName(sourcePath));
            using (var source = Open(sourcePath, readOnly: true))
            using (var dest = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = destPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString()))
            {
                dest.Open();
                source.BackupDatabase(dest);
            }

            // Verify backup integrity.
            using var verify = Open(destPath, readOnly: true);
            VerifyIntegrity(verify);
            backedUp.Add(destPath);
        }

        BackupOne(mainDb);
        if (authDb is not null && File.Exists(authDb))
            BackupOne(authDb);

        return new PobBackupResult(backupDir, backedUp);
    }

    /// <summary>
    /// Validates a LocalExile character name (3-23 characters: letters, digits, underscores, or hyphens).
    /// </summary>
    public static bool IsValidCharacterName(string? name, out string? error)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Enter a character name.";
            return false;
        }
        string trimmed = name.Trim();
        if (trimmed.Length < 3 || trimmed.Length > 23)
        {
            error = "Character name must be between 3 and 23 characters.";
            return false;
        }
        if (!trimmed.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-'))
        {
            error = "Character name may only contain letters, digits, underscores (_), or hyphens (-).";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>
    /// Lists available leagues from the LocalExile <c>Leagues/</c> folder (putting Standard first and excluding Void),
    /// merged with leagues found on existing characters.
    /// </summary>
    public static IReadOnlyList<string> ListLeagues(string repoRoot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();

        void Add(string? league)
        {
            if (string.IsNullOrWhiteSpace(league)) return;
            string trimmed = league.Trim();
            if (string.Equals(trimmed, "Void", StringComparison.OrdinalIgnoreCase)) return;
            if (seen.Add(trimmed)) ordered.Add(trimmed);
        }

        Add("Standard");

        string leaguesDir = Path.Combine(repoRoot, "Leagues");
        if (Directory.Exists(leaguesDir))
        {
            foreach (string dir in Directory.GetDirectories(leaguesDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                Add(Path.GetFileName(dir));
        }

        try
        {
            foreach (var acc in ListAccountsAndCharacters(repoRoot))
                foreach (var ch in acc.Characters)
                    Add(ch.League);
        }
        catch
        {
            // Ignore read errors here; Standard + Leagues/ folder are still available.
        }

        return ordered;
    }

    /// <summary>
    /// Creates a brand-new character on <paramref name="accountName"/> and applies <paramref name="build"/>
    /// in a single atomic SQLite transaction (supporting both relational and legacy JSON save databases).
    /// </summary>
    public static PobApplyResult CreateAndApply(
        string repoRoot,
        string accountName,
        string newCharacterName,
        string league,
        PobPreparedBuild build)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        ArgumentNullException.ThrowIfNull(build);

        if (!IsValidCharacterName(newCharacterName, out string? nameError))
            throw new ArgumentException(nameError, nameof(newCharacterName));

        string charName = newCharacterName.Trim();
        string targetLeague = string.IsNullOrWhiteSpace(league) ? "Standard" : league.Trim();

        var (mainDb, authDb) = LocateDatabases(repoRoot);
        if (mainDb is null || !File.Exists(mainDb))
            throw new FileNotFoundException("No LocalExile save database (data/characters.db or data/saves.db) was found.");

        using var conn = Open(mainDb, readOnly: false);
        bool split = AttachAuthIfNeeded(conn, authDb);
        string authSchema = split ? "auth" : "main";
        bool relational = IsRelational(conn);

        using (var fk = conn.CreateCommand())
        {
            fk.CommandText = "PRAGMA foreign_keys = ON";
            fk.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        try
        {
            string? accountId;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"SELECT id FROM {Quote(authSchema)}.accounts WHERE name = $name COLLATE NOCASE";
                cmd.Parameters.AddWithValue("$name", accountName.Trim());
                accountId = cmd.ExecuteScalar() as string;
            }
            if (string.IsNullOrEmpty(accountId))
                throw new InvalidDataException($"Account '{accountName}' was not found.");

            // Check name collision across all accounts and live saves.
            using (var existsCmd = conn.CreateCommand())
            {
                existsCmd.Transaction = tx;
                existsCmd.CommandText = "SELECT 1 FROM account_characters WHERE name = $name COLLATE NOCASE";
                existsCmd.Parameters.AddWithValue("$name", charName);
                if (existsCmd.ExecuteScalar() is not null)
                    throw new InvalidDataException($"A character named '{charName}' already exists. Choose a different name or switch to Overwrite existing character.");
            }
            if (relational)
            {
                using var saveExists = conn.CreateCommand();
                saveExists.Transaction = tx;
                saveExists.CommandText = "SELECT 1 FROM character_saves WHERE name = $name COLLATE NOCASE AND deleted_utc IS NULL";
                saveExists.Parameters.AddWithValue("$name", charName);
                if (saveExists.ExecuteScalar() is not null)
                    throw new InvalidDataException($"A live save named '{charName}' already exists. Choose a different name.");
            }

            string charId = Guid.NewGuid().ToString();
            string now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            string startArea = build.Level > 1 ? "1_1_town" : "1_1_1";
            string? lastTown = build.Level > 1 ? "1_1_town" : null;

            if (relational)
            {
                var acCols = GetColumns(conn, "main", "account_characters");
                var insertCols = new List<(string Col, object Val)>
                {
                    ("id", charId),
                    ("account_id", accountId),
                    ("name", charName),
                    ("class", (long)build.Class),
                    ("level", (long)build.Level),
                    ("league", targetLeague),
                };
                if (acCols.Contains("area_id")) insertCols.Add(("area_id", startArea));
                if (acCols.Contains("created_utc")) insertCols.Add(("created_utc", now));
                if (acCols.Contains("last_played_utc")) insertCols.Add(("last_played_utc", now));
                if (acCols.Contains("last_town")) insertCols.Add(("last_town", (object?)lastTown ?? DBNull.Value));
                if (acCols.Contains("portrait")) insertCols.Add(("portrait", 0L));
                if (acCols.Contains("portrait_frame")) insertCols.Add(("portrait_frame", 0L));

                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = $"INSERT INTO account_characters ({string.Join(", ", insertCols.Select(c => Quote(c.Col)))}) " +
                    $"VALUES ({string.Join(", ", insertCols.Select((_, i) => $"$p{i}"))})";
                for (int i = 0; i < insertCols.Count; i++)
                    ins.Parameters.AddWithValue($"$p{i}", insertCols[i].Val);
                ins.ExecuteNonQuery();
            }
            else
            {
                var recordObj = new JsonObject
                {
                    ["Id"] = charId,
                    ["AccountId"] = accountId,
                    ["Name"] = charName,
                    ["Class"] = (int)build.Class,
                    ["Level"] = build.Level,
                    ["League"] = targetLeague,
                    ["AreaId"] = startArea,
                    ["CreatedUtc"] = now,
                    ["LastPlayedUtc"] = now,
                    ["LastTown"] = lastTown,
                    ["Portrait"] = 0,
                    ["PortraitFrame"] = 0,
                };
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO account_characters (id, account_id, name, created_utc, character) VALUES ($id, $acc, $name, $utc, $json)";
                ins.Parameters.AddWithValue("$id", charId);
                ins.Parameters.AddWithValue("$acc", accountId);
                ins.Parameters.AddWithValue("$name", charName);
                ins.Parameters.AddWithValue("$utc", now);
                ins.Parameters.AddWithValue("$json", recordObj.ToJsonString());
                ins.ExecuteNonQuery();
            }

            string backupKey = relational
                ? ApplyRelational(conn, tx, accountId, charName, build, seedTownWaypoint: build.Level > 1)
                : ApplyLegacyJson(conn, tx, accountId, charName, build, seedTownWaypoint: build.Level > 1);

            VerifyIntegrity(conn, tx);
            if (relational) VerifyForeignKeys(conn, tx);

            tx.Commit();
            return new PobApplyResult(
                Ok: true,
                Message: $"Created character '{charName}' ({targetLeague}) on account '{accountName.Trim()}' with {build.Summary}.",
                BackupKey: backupKey,
                DatabasePath: mainDb,
                IsRelational: relational,
                ImbuesLeftOut: ImbuesLeftOut(conn, relational, build));
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Transactionally applies a prepared PoB build to an existing character offline.
    /// Preserves <c>MainInventory</c> (row 0), non-replaced inventories, waypoints, quests, gold, atlas, and cosmetics.
    /// Writes a pre-import backup snapshot into <c>meta</c> and runs <c>PRAGMA integrity_check</c> before committing.
    /// </summary>
    public static PobApplyResult Apply(
        string repoRoot,
        string accountName,
        string characterName,
        PobPreparedBuild build)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        ArgumentException.ThrowIfNullOrWhiteSpace(characterName);
        ArgumentNullException.ThrowIfNull(build);

        var (mainDb, authDb) = LocateDatabases(repoRoot);
        if (mainDb is null || !File.Exists(mainDb))
            throw new FileNotFoundException("No LocalExile save database (data/characters.db or data/saves.db) was found.");

        using var conn = Open(mainDb, readOnly: false);
        bool split = AttachAuthIfNeeded(conn, authDb);
        string authSchema = split ? "auth" : "main";
        bool relational = IsRelational(conn);

        using (var fk = conn.CreateCommand())
        {
            fk.CommandText = "PRAGMA foreign_keys = ON";
            fk.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        try
        {
            // 1. Verify account exists.
            string? accountId;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"SELECT id FROM {Quote(authSchema)}.accounts WHERE name = $name COLLATE NOCASE";
                cmd.Parameters.AddWithValue("$name", accountName.Trim());
                accountId = cmd.ExecuteScalar() as string;
            }
            if (string.IsNullOrEmpty(accountId))
                throw new InvalidDataException($"Account '{accountName}' was not found.");

            string backupKey;
            if (relational)
                backupKey = ApplyRelational(conn, tx, accountId, characterName.Trim(), build);
            else
                backupKey = ApplyLegacyJson(conn, tx, accountId, characterName.Trim(), build);

            // 2. Verify database integrity & foreign keys before commit.
            VerifyIntegrity(conn, tx);
            if (relational) VerifyForeignKeys(conn, tx);

            tx.Commit();
            return new PobApplyResult(
                Ok: true,
                Message: $"Imported {build.Summary} onto '{characterName.Trim()}' (account '{accountName.Trim()}').",
                BackupKey: backupKey,
                DatabasePath: mainDb,
                IsRelational: relational,
                ImbuesLeftOut: ImbuesLeftOut(conn, relational, build));
        }
        catch
        {
            try { tx.Rollback(); } catch { }
            throw;
        }
    }

    static string ApplyRelational(
        SqliteConnection conn,
        SqliteTransaction tx,
        string accountId,
        string characterName,
        PobPreparedBuild build,
        bool seedTownWaypoint = false)
    {
        var acCols = GetColumns(conn, "main", "account_characters");
        bool hasHcDeath = acCols.Contains("hardcore_death_league");

        string? charId = null;
        string? actualName = null;
        long oldClass = 0, oldLevel = 1;
        string oldLeague = "";
        bool hcDead = false;

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            string hcExpr = hasHcDeath ? "hardcore_death_league" : "NULL";
            cmd.CommandText = $"SELECT id, name, class, level, league, {hcExpr} FROM account_characters " +
                "WHERE account_id = $acc AND name = $name COLLATE NOCASE";
            cmd.Parameters.AddWithValue("$acc", accountId);
            cmd.Parameters.AddWithValue("$name", characterName);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                charId = r.GetString(0);
                actualName = r.GetString(1);
                oldClass = r.GetInt64(2);
                oldLevel = r.GetInt64(3);
                oldLeague = r.GetString(4);
                hcDead = !r.IsDBNull(5) && !string.IsNullOrEmpty(r.GetString(5));
            }
        }

        if (charId is null || actualName is null)
            throw new InvalidDataException($"Character '{characterName}' was not found on this account.");
        if (hcDead)
            throw new InvalidDataException($"Character '{actualName}' is permanently dead in Hardcore and cannot be overwritten.");

        // Locate existing live character_saves row (if any).
        long? existingSaveId = null;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT id FROM character_saves WHERE name = $name COLLATE NOCASE AND deleted_utc IS NULL";
            cmd.Parameters.AddWithValue("$name", actualName);
            if (cmd.ExecuteScalar() is long found) existingSaveId = found;
        }

        // Write pre-import backup to meta (same key convention as LocalExile CharacterBuildImports.Apply).
        Guid parsedCharId = Guid.TryParse(charId, out var g) ? g : Guid.NewGuid();
        string backupKey = $"character-build-backup/{parsedCharId:N}/{Guid.NewGuid():N}";
        var backupPayload = SnapshotRelationalBackup(conn, tx, charId, accountId, actualName, oldClass, oldLevel, oldLeague, existingSaveId);
        WriteMeta(conn, tx, backupKey, backupPayload);

        // Create character_saves row if missing.
        long saveId;
        if (existingSaveId is long existing)
        {
            saveId = existing;
        }
        else
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO character_saves (name, has_inventories) VALUES ($name, 1) RETURNING id";
            ins.Parameters.AddWithValue("$name", actualName);
            saveId = (long)ins.ExecuteScalar()!;
        }

        // Update only build-owned columns on character_saves, probing schema dynamically.
        var csCols = GetColumns(conn, "main", "character_saves");
        var updates = new List<(string Column, object Value)>();

        void SetCol(string col, object? val)
        {
            if (csCols.Contains(col))
                updates.Add((col, val ?? DBNull.Value));
        }

        SetCol("has_inventories", 1L);
        SetCol("experience", (long)build.Experience);
        SetCol("passives", JsonSerializer.Serialize(build.Passives, JsonOpts));
        SetCol("extra_passive_points", (long)build.ExtraPassivePoints);
        SetCol("cluster_passives", build.ClusterPassives is { Count: > 0 } ? JsonSerializer.Serialize(build.ClusterPassives, JsonOpts) : null);
        SetCol("descendancy", build.Descendancy is byte d ? (long)d : null);
        SetCol("descendancy_nodes", build.DescendancyNodes is { Count: > 0 } ? JsonSerializer.Serialize(build.DescendancyNodes, JsonOpts) : null);
        SetCol("pantheon_major", build.PantheonMajor);
        SetCol("pantheon_minor", build.PantheonMinor);
        if (seedTownWaypoint)
            SetCol("waypoints", "[\"1_1_town\"]");

        // Clear stale session state (exact parity with CharacterBuildImports.Merge).
        SetCol("active_auras", null);
        SetCol("petrified_blood", null);
        SetCol("stance", null);
        SetCol("life", null);
        SetCol("mana", null);
        SetCol("vitals_character", null);
        SetCol("vitals_session", null);
        SetCol("vitals_retired", null);
        SetCol("attack_in_place_slots", null);
        SetCol("skill_bar_mask52", null);

        using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = $"UPDATE character_saves SET {string.Join(", ", updates.Select((u, i) => $"{Quote(u.Column)} = $p{i}"))} WHERE id = $id";
            upd.Parameters.AddWithValue("$id", saveId);
            for (int i = 0; i < updates.Count; i++)
                upd.Parameters.AddWithValue($"$p{i}", updates[i].Value);
            upd.ExecuteNonQuery();
        }

        // Replace build-owned child tables (skill bar, masteries, tattoos, keystones, tutorials, ascendancy).
        if (TableExists(conn, "main", "character_skill_bar"))
        {
            Exec(conn, tx, "DELETE FROM character_skill_bar WHERE save = $s", ("$s", saveId));
            foreach (var (slot, skill) in build.SkillBar)
                Exec(conn, tx, "INSERT INTO character_skill_bar (save, slot, skill) VALUES ($s, $k, $v)",
                    ("$s", saveId), ("$k", (long)slot), ("$v", skill));
        }

        if (TableExists(conn, "main", "character_masteries"))
        {
            Exec(conn, tx, "DELETE FROM character_masteries WHERE save = $s", ("$s", saveId));
            foreach (var (node, effect) in build.MasteryEffects)
                Exec(conn, tx, "INSERT INTO character_masteries (save, node, effect) VALUES ($s, $k, $v)",
                    ("$s", saveId), ("$k", (long)node), ("$v", (long)effect));
        }

        if (TableExists(conn, "main", "character_tattoos"))
        {
            Exec(conn, tx, "DELETE FROM character_tattoos WHERE save = $s", ("$s", saveId));
            foreach (var (node, tattoo) in build.Tattoos ?? new Dictionary<ushort, string>())
                Exec(conn, tx, "INSERT INTO character_tattoos (save, node, tattoo) VALUES ($s, $k, $v)",
                    ("$s", saveId), ("$k", (long)node), ("$v", tattoo));
        }

        if (TableExists(conn, "main", "character_tattoo_keystones"))
        {
            Exec(conn, tx, "DELETE FROM character_tattoo_keystones WHERE save = $s", ("$s", saveId));
            foreach (var (node, keystone) in build.TattooKeystones ?? new Dictionary<ushort, ushort>())
                Exec(conn, tx, "INSERT INTO character_tattoo_keystones (save, node, keystone) VALUES ($s, $k, $v)",
                    ("$s", saveId), ("$k", (long)node), ("$v", (long)keystone));
        }

        if (TableExists(conn, "main", "character_tutorials"))
            Exec(conn, tx, "DELETE FROM character_tutorials WHERE save = $s", ("$s", saveId));

        if (TableExists(conn, "main", "character_ascendancies"))
        {
            Exec(conn, tx, "DELETE FROM character_ascendancies WHERE save = $s", ("$s", saveId));
            if (build.HasAscendancyProgress)
            {
                Exec(conn, tx,
                    "INSERT INTO character_ascendancies (save, family, ascendancy, revision, selection_unknown, nodes, awards, unknown) " +
                    "VALUES ($s, $f, $a, $r, NULL, $n, $w, NULL)",
                    ("$s", saveId),
                    ("$f", build.AscendancyId is not null ? (object)"Normal" : DBNull.Value),
                    ("$a", build.AscendancyId is not null ? (object)build.AscendancyId : DBNull.Value),
                    ("$r", build.AscendancyId is not null ? (object)build.AscendancyRevision : DBNull.Value),
                    ("$n", JsonSerializer.Serialize(build.AscendancyNodes, JsonOpts)),
                    ("$w", JsonSerializer.Serialize(build.AscendancyAwards, JsonOpts)));
            }
        }

        if (TableExists(conn, "main", "character_module_data"))
        {
            // Preserve all unrelated module data; drop stale golems and update PoB/import keys.
            Exec(conn, tx,
                "DELETE FROM character_module_data WHERE save = $s AND key IN ('Game.Golems', 'Game.ImportedPassiveExtra', 'Game.ImportedBanditChoice', 'pob.source')",
                ("$s", saveId));
            Exec(conn, tx, "INSERT INTO character_module_data (save, key, value) VALUES ($s, $k, $v)",
                ("$s", saveId), ("$k", "Game.ImportedPassiveExtra"), ("$v", build.ExtraPassivePoints.ToString(CultureInfo.InvariantCulture)));
            Exec(conn, tx, "INSERT INTO character_module_data (save, key, value) VALUES ($s, $k, $v)",
                ("$s", saveId), ("$k", "pob.source"), ("$v", build.SourceCode));
            if (!string.IsNullOrWhiteSpace(build.Bandit))
                Exec(conn, tx, "INSERT INTO character_module_data (save, key, value) VALUES ($s, $k, $v)",
                    ("$s", saveId), ("$k", "Game.ImportedBanditChoice"), ("$v", build.Bandit));
        }

        // Replace ONLY replaced inventories + clear start_weapon/tutorial items. Preserve row 0 (MainInventory) and all others!
        bool hasSkinTransfers = TableExists(conn, "main", "item_skin_transfers");
        string replacedList = string.Join(",", PlayerInventories.Replaced);

        DeleteItemsWhere(conn, tx, hasSkinTransfers, "character = $s AND inventory IS NULL AND role IN ('start_weapon', 'tutorial_skill', 'tutorial_support')", saveId);
        DeleteItemsWhere(conn, tx, hasSkinTransfers, $"character = $s AND inventory IN ({replacedList})", saveId);

        if (TableExists(conn, "main", "character_inventories"))
            Exec(conn, tx, $"DELETE FROM character_inventories WHERE save = $s AND inventory IN ({replacedList})", ("$s", saveId));

        uint nextPlacement = 0;
        using (var maxCmd = conn.CreateCommand())
        {
            maxCmd.Transaction = tx;
            maxCmd.CommandText = $"SELECT COALESCE(MAX(placement), 0) FROM items WHERE character = $s AND inventory IS NOT NULL AND inventory NOT IN ({replacedList})";
            maxCmd.Parameters.AddWithValue("$s", saveId);
            nextPlacement = Convert.ToUInt32(maxCmd.ExecuteScalar());
        }

        var itemColumns = GetColumns(conn, "main", "items");
        foreach (byte row in PlayerInventories.Replaced)
        {
            if (!build.Inventories.TryGetValue(row, out var placements) || placements.Count == 0)
                continue;
            if (TableExists(conn, "main", "character_inventories"))
                Exec(conn, tx, "INSERT OR IGNORE INTO character_inventories (save, inventory) VALUES ($s, $inv)",
                    ("$s", saveId), ("$inv", (long)row));

            for (int ord = 0; ord < placements.Count; ord++)
            {
                var p = placements[ord];
                InsertRelationalItemTree(conn, tx, itemColumns, saveId, row, "placed", parentId: null, ord,
                    placementId: checked(++nextPlacement), x: p.X, y: p.Y, p.Item);
            }
        }

        // Update character class & level in account_characters.
        Exec(conn, tx, "UPDATE account_characters SET class = $cls, level = $lvl WHERE id = $id",
            ("$cls", (long)build.Class), ("$lvl", (long)build.Level), ("$id", charId));

        return backupKey;
    }

    static void DeleteItemsWhere(SqliteConnection conn, SqliteTransaction tx, bool hasSkinTransfers, string whereClause, long saveId)
    {
        if (hasSkinTransfers)
            Exec(conn, tx, $"DELETE FROM item_skin_transfers WHERE target IN (SELECT id FROM items WHERE {whereClause})", ("$s", saveId));
        if (TableExists(conn, "main", "item_mods"))
            Exec(conn, tx, $"DELETE FROM item_mods WHERE item IN (SELECT id FROM items WHERE {whereClause})", ("$s", saveId));
        // Clear self-referencing parent links before deleting rows so FK constraints never fail regardless of row order.
        Exec(conn, tx, $"UPDATE items SET parent = NULL WHERE {whereClause}", ("$s", saveId));
        Exec(conn, tx, $"DELETE FROM items WHERE {whereClause}", ("$s", saveId));
    }

    static long InsertRelationalItemTree(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> existingCols,
        long saveId,
        byte inventory,
        string role,
        long? parentId,
        int ord,
        uint? placementId,
        byte? x,
        byte? y,
        PobSavedItem item)
    {
        var fields = new List<(string Column, object Value)>
        {
            ("character", saveId),
            ("inventory", (long)inventory),
            ("role", role),
            ("parent", parentId is long p ? p : DBNull.Value),
            ("ord", (long)ord),
            ("placement", placementId is uint pl ? (long)pl : DBNull.Value),
            ("x", x is byte xv ? (long)xv : DBNull.Value),
            ("y", y is byte yv ? (long)yv : DBNull.Value),
            ("type", (long)item.Type),
            ("item_level", (long)item.ItemLevel),
            ("quality", (long)item.Quality),
            ("charges", (long)item.Charges),
            ("stack_size", (long)item.StackSize),
            ("sockets", item.Sockets is not null ? JsonSerializer.Serialize(item.Sockets.Select(s => s.Colour).ToList(), JsonOpts) : DBNull.Value),
            ("links", item.Links is not null ? JsonSerializer.Serialize(item.Links, JsonOpts) : DBNull.Value),
            ("gem_experience", (long)item.GemExperience),
            ("rarity", (long)item.Rarity),
            ("identified", item.Identified ? 1L : 0L),
            ("has_mods", item.Mods is not null ? 1L : 0L),
            ("name", item.Name is not null ? JsonSerializer.Serialize(item.Name, JsonOpts) : DBNull.Value),
            ("gem_variant", (long)item.GemVariant),
            ("support_gem_index", (long)item.SupportGemIndex),
            ("corrupted", item.Corrupted ? 1L : 0L),
            ("fractured", (long)item.Fractured),
            ("mirrored", item.Mirrored ? 1L : 0L),
            ("gem_flags", (long)item.GemFlags),
            ("visual", item.Visual is ushort v ? (long)v : DBNull.Value),
            ("defence_base_roll", (long)item.DefenceBaseRoll),
            ("influences", (long)item.Influences),
            ("split", item.Split ? 1L : 0L),
            ("synthesised", item.Synthesised ? 1L : 0L),
            ("foreseeing", 0L),
            ("foresee_seed", 0L),
            ("alternate_quality_type", item.AlternateQualityType is byte aqt ? (long)aqt : DBNull.Value),
            ("vestigial", item.Vestigial ? 1L : 0L),
            ("memory_strands", (long)item.MemoryStrands),
            ("intangibility", (long)item.Intangibility),
            ("required_level", item.RequiredLevel is int rl ? (long)rl : DBNull.Value),
            ("relic_style", item.RelicStyle is byte rs ? (long)rs : DBNull.Value),
            ("foulborn", item.Foulborn ? 1L : 0L),
            ("mercenary_locked", 0L),
        };

        var active = fields.Where(f => existingCols.Contains(f.Column)).ToList();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO items ({string.Join(", ", active.Select(f => Quote(f.Column)))}) " +
            $"VALUES ({string.Join(", ", active.Select((_, i) => $"$p{i}"))}) RETURNING id";
        for (int i = 0; i < active.Count; i++)
            cmd.Parameters.AddWithValue($"$p{i}", active[i].Value);
        long itemId = (long)cmd.ExecuteScalar()!;

        if (item.Mods is not null && TableExists(conn, "main", "item_mods"))
        {
            using var modCmd = conn.CreateCommand();
            modCmd.Transaction = tx;
            modCmd.CommandText = "INSERT INTO item_mods (item, ord, mod, section, stat_values) VALUES ($item, $ord, $mod, $section, $values)";
            var pItem = modCmd.Parameters.Add("$item", SqliteType.Integer); pItem.Value = itemId;
            var pOrd = modCmd.Parameters.Add("$ord", SqliteType.Integer);
            var pMod = modCmd.Parameters.Add("$mod", SqliteType.Text);
            var pSec = modCmd.Parameters.Add("$section", SqliteType.Integer);
            var pVal = modCmd.Parameters.Add("$values", SqliteType.Text);
            for (int i = 0; i < item.Mods.Count; i++)
            {
                var m = item.Mods[i];
                pOrd.Value = (long)i;
                pMod.Value = m.Id;
                pSec.Value = (long)m.Section;
                pVal.Value = JsonSerializer.Serialize(m.Values, JsonOpts);
                modCmd.ExecuteNonQuery();
            }
        }

        if (item.Sockets is not null)
        {
            for (int i = 0; i < item.Sockets.Count; i++)
                if (item.Sockets[i].Gem is { } gem)
                    InsertRelationalItemTree(conn, tx, existingCols, saveId, inventory, "socketed", itemId, i, null, null, null, gem);
        }

        if (item.OriginalItem is { } original)
            InsertRelationalItemTree(conn, tx, existingCols, saveId, inventory, "original", itemId, 0, null, null, null, original);

        return itemId;
    }

    static string ApplyLegacyJson(
        SqliteConnection conn,
        SqliteTransaction tx,
        string accountId,
        string characterName,
        PobPreparedBuild build,
        bool seedTownWaypoint = false)
    {
        string? charId = null;
        string? actualName = null;
        string? charJson = null;

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT id, name, character FROM account_characters WHERE account_id = $acc AND name = $name COLLATE NOCASE";
            cmd.Parameters.AddWithValue("$acc", accountId);
            cmd.Parameters.AddWithValue("$name", characterName);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                charId = r.GetString(0);
                actualName = r.GetString(1);
                charJson = r.GetString(2);
            }
        }

        if (charId is null || actualName is null || charJson is null)
            throw new InvalidDataException($"Character '{characterName}' was not found on this account.");

        var recordNode = JsonNode.Parse(charJson)?.AsObject()
            ?? throw new InvalidDataException($"Character '{actualName}' has unreadable JSON metadata.");
        if (recordNode["HardcoreDeath"] is JsonObject)
            throw new InvalidDataException($"Character '{actualName}' is permanently dead in Hardcore and cannot be overwritten.");

        string? existingSaveJson = null;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT save FROM characters WHERE name = $name COLLATE NOCASE";
            cmd.Parameters.AddWithValue("$name", actualName);
            existingSaveJson = cmd.ExecuteScalar() as string;
        }

        Guid parsedCharId = Guid.TryParse(charId, out var g) ? g : Guid.NewGuid();
        string backupKey = $"character-build-backup/{parsedCharId:N}/{Guid.NewGuid():N}";
        var backupObj = new JsonObject
        {
            ["Record"] = recordNode.DeepClone(),
            ["Save"] = existingSaveJson is not null ? JsonNode.Parse(existingSaveJson) : null,
        };
        WriteMeta(conn, tx, backupKey, backupObj.ToJsonString());

        var save = existingSaveJson is not null
            ? JsonNode.Parse(existingSaveJson)?.AsObject() ?? new JsonObject()
            : new JsonObject();

        // Preserve non-replaced inventories (including row 0 MainInventory).
        var replacedKeys = PlayerInventories.Replaced.Select(r => r.ToString(CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
        var mergedInventories = new JsonObject();
        uint nextId = 0;

        if (save["Inventories"] is JsonObject existingInv)
        {
            foreach (var prop in existingInv)
            {
                if (replacedKeys.Contains(prop.Key)) continue;
                var clone = prop.Value?.DeepClone();
                mergedInventories[prop.Key] = clone;
                if (clone is JsonArray arr)
                    foreach (var el in arr)
                        if (el is JsonObject po && po["Id"]?.GetValue<uint>() is uint pid && pid > nextId)
                            nextId = pid;
            }
        }

        foreach (byte row in PlayerInventories.Replaced)
        {
            if (!build.Inventories.TryGetValue(row, out var placements) || placements.Count == 0)
                continue;
            var arr = new JsonArray();
            foreach (var p in placements)
            {
                var updated = p with { Id = checked(++nextId) };
                arr.Add(JsonSerializer.SerializeToNode(updated, JsonOpts));
            }
            mergedInventories[row.ToString(CultureInfo.InvariantCulture)] = arr;
        }

        save["Inventories"] = mergedInventories;
        save["SkillBar"] = JsonSerializer.SerializeToNode(build.SkillBar.ToDictionary(k => k.Key.ToString(CultureInfo.InvariantCulture), k => k.Value), JsonOpts);
        save["Experience"] = build.Experience;
        save["Passives"] = JsonSerializer.SerializeToNode(build.Passives, JsonOpts);
        save["MasteryEffects"] = build.MasteryEffects.Count > 0
            ? JsonSerializer.SerializeToNode(build.MasteryEffects.ToDictionary(k => k.Key.ToString(CultureInfo.InvariantCulture), k => k.Value), JsonOpts) : null;
        save["Tattoos"] = build.Tattoos is { Count: > 0 }
            ? JsonSerializer.SerializeToNode(build.Tattoos.ToDictionary(k => k.Key.ToString(CultureInfo.InvariantCulture), k => k.Value), JsonOpts) : null;
        save["TattooKeystones"] = build.TattooKeystones is { Count: > 0 }
            ? JsonSerializer.SerializeToNode(build.TattooKeystones.ToDictionary(k => k.Key.ToString(CultureInfo.InvariantCulture), k => k.Value), JsonOpts) : null;
        save["ExtraPassivePoints"] = build.ExtraPassivePoints;
        save["ClusterPassives"] = build.ClusterPassives is { Count: > 0 }
            ? JsonSerializer.SerializeToNode(build.ClusterPassives, JsonOpts) : null;

        if (build.HasAscendancyProgress)
        {
            save["MainAscendancy"] = new JsonObject
            {
                ["Selection"] = build.AscendancyId is not null
                    ? new JsonObject { ["Family"] = 0, ["Id"] = build.AscendancyId, ["Revision"] = build.AscendancyRevision }
                    : null,
                ["Nodes"] = JsonSerializer.SerializeToNode(build.AscendancyNodes, JsonOpts),
                ["Awards"] = JsonSerializer.SerializeToNode(build.AscendancyAwards, JsonOpts),
            };
        }
        else
        {
            save["MainAscendancy"] = null;
        }

        save["Descendancy"] = build.Descendancy is byte d ? JsonValue.Create(d) : null;
        save["DescendancyNodes"] = build.DescendancyNodes is { Count: > 0 }
            ? JsonSerializer.SerializeToNode(build.DescendancyNodes, JsonOpts) : null;
        save["PantheonMajor"] = build.PantheonMajor;
        save["PantheonMinor"] = build.PantheonMinor;
        if (seedTownWaypoint && save["Waypoints"] is null)
            save["Waypoints"] = new JsonArray("1_1_town");

        // Clear stale session vitals/auras/tutorial.
        foreach (string field in new[] { "ActiveAuras", "PetrifiedBlood", "Stance", "Life", "Mana", "VitalsOwner", "Tutorial", "StartWeapon", "AttackInPlaceSlots", "SkillBarMask52" })
            save[field] = null;

        // Merge ModuleData preserving non-golem keys.
        var moduleData = save["ModuleData"] is JsonObject existingMod ? existingMod.DeepClone().AsObject() : new JsonObject();
        moduleData.Remove("Game.Golems");
        moduleData.Remove("Game.ImportedBanditChoice");
        moduleData["Game.ImportedPassiveExtra"] = build.ExtraPassivePoints.ToString(CultureInfo.InvariantCulture);
        moduleData["pob.source"] = build.SourceCode;
        if (!string.IsNullOrWhiteSpace(build.Bandit))
            moduleData["Game.ImportedBanditChoice"] = build.Bandit;
        save["ModuleData"] = moduleData;

        Exec(conn, tx, "INSERT OR REPLACE INTO characters (name, save) VALUES ($name, $save)",
            ("$name", actualName), ("$save", save.ToJsonString()));

        recordNode["Class"] = (int)build.Class;
        recordNode["Level"] = build.Level;
        Exec(conn, tx, "UPDATE account_characters SET character = $json WHERE id = $id",
            ("$json", recordNode.ToJsonString()), ("$id", charId));

        return backupKey;
    }

    static string SnapshotRelationalBackup(
        SqliteConnection conn,
        SqliteTransaction tx,
        string charId,
        string accountId,
        string name,
        long cls,
        long level,
        string league,
        long? saveId)
    {
        var snapshot = new JsonObject
        {
            ["Record"] = new JsonObject
            {
                ["Id"] = charId,
                ["AccountId"] = accountId,
                ["Name"] = name,
                ["Class"] = cls,
                ["Level"] = level,
                ["League"] = league,
            },
        };

        if (saveId is long sid)
        {
            var saveObj = new JsonObject();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT * FROM character_saves WHERE id = $id";
                cmd.Parameters.AddWithValue("$id", sid);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    for (int i = 0; i < r.FieldCount; i++)
                    {
                        string col = r.GetName(i);
                        saveObj[col] = r.IsDBNull(i) ? null : JsonValue.Create(r.GetValue(i));
                    }
                }
            }
            snapshot["SaveRow"] = saveObj;
        }
        return snapshot.ToJsonString();
    }

    static void WriteMeta(SqliteConnection conn, SqliteTransaction tx, string key, string value)
    {
        if (!TableExists(conn, "main", "meta")) return;
        Exec(conn, tx, "INSERT OR REPLACE INTO meta (key, value) VALUES ($k, $v)", ("$k", key), ("$v", value));
    }

    static void VerifyIntegrity(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA integrity_check";
        string? result = cmd.ExecuteScalar() as string;
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SQLite integrity check failed: '{result ?? "null"}'. Transaction rolled back.");
    }

    static void VerifyForeignKeys(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA foreign_key_check";
        using var r = cmd.ExecuteReader();
        if (r.Read())
            throw new InvalidDataException($"SQLite foreign key violation in table '{r.GetString(0)}'. Transaction rolled back.");
    }

    static (string? MainDb, string? AuthDb) LocateDatabases(string repoRoot)
    {
        string dataDir = Path.Combine(Path.GetFullPath(repoRoot), "data");
        string charsDb = Path.Combine(dataDir, "characters.db");
        string authDb = Path.Combine(dataDir, "auth.db");
        string savesDb = Path.Combine(dataDir, "saves.db");
        if (File.Exists(charsDb))
            return (charsDb, File.Exists(authDb) ? authDb : null);
        if (File.Exists(savesDb))
            return (savesDb, null);
        return (null, null);
    }

    static SqliteConnection Open(string path, bool readOnly)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 10,
        }.ToString());
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 10000";
        pragma.ExecuteNonQuery();
        return conn;
    }

    static bool AttachAuthIfNeeded(SqliteConnection conn, string? authDb)
    {
        if (TableExists(conn, "main", "accounts")) return false;
        if (authDb is null || !File.Exists(authDb)) return false;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "ATTACH DATABASE $path AS auth";
        cmd.Parameters.AddWithValue("$path", Path.GetFullPath(authDb));
        cmd.ExecuteNonQuery();
        return true;
    }

    static bool IsRelational(SqliteConnection conn)
    {
        if (!TableExists(conn, "main", "character_saves") || !TableExists(conn, "main", "account_characters"))
            return false;
        var cols = GetColumns(conn, "main", "account_characters");
        return !cols.Contains("character") && cols.Contains("league");
    }

    static bool TableExists(SqliteConnection conn, string schema, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {Quote(schema)}.sqlite_master WHERE type = 'table' AND name = $name";
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Imbued supports the save could not keep: a checkout whose Gateway has not yet run the update that adds
    /// <c>items.support_gem_index</c> writes the gems without them.
    /// </summary>
    static int ImbuesLeftOut(SqliteConnection conn, bool relational, PobPreparedBuild build)
    {
        if (!relational || GetColumns(conn, "main", "items").Contains("support_gem_index"))
            return 0;
        static int Count(PobSavedItem item) =>
            (item.SupportGemIndex > 0 ? 1 : 0)
            + (item.Sockets?.Sum(s => s.Gem is { } gem ? Count(gem) : 0) ?? 0);
        return build.Inventories.Values.Sum(placements => placements.Sum(p => Count(p.Item)));
    }

    static HashSet<string> GetColumns(SqliteConnection conn, string schema, string table)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA {Quote(schema)}.table_info({Quote(table)})";
        using var r = cmd.ExecuteReader();
        while (r.Read()) cols.Add(r.GetString(1));
        return cols;
    }

    static void Exec(SqliteConnection conn, SqliteTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    static Dictionary<string, string> LoadAscendancyDisplayNames(string repoRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string clientDb = Path.Combine(Path.GetFullPath(repoRoot), "data", "client.db");
        if (!File.Exists(clientDb)) return map;
        try
        {
            using var conn = Open(clientDb, readOnly: true);
            if (!TableExists(conn, "main", "Ascendancy")) return map;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, Name FROM Ascendancy";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (!r.IsDBNull(0) && !r.IsDBNull(1))
                    map[r.GetString(0)] = r.GetString(1);
        }
        catch (SqliteException) { }
        return map;
    }

    static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
