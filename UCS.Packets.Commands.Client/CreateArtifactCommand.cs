using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Files;
using UCS.Helpers.Binary;
using UCS.Logic.Manager;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Commands.Client;

// Client sends command 522 when the player taps "Create" on an artifact type in the Sculptor.
// Wire: Int32 sculptorObjectId, Int32 artifactBuildingGlobalId, Int32 subTick
//
// artifactBuildingGlobalId uses the client's named-row indexing scheme (only named CSV rows
// count, continuation level-rows are skipped). Known IDs:
//   1000012 Common Artifact   1000039 Common Ice   1000042 Common Fire   1000045 Common Dark
//   1000013 Rare Artifact     1000040 Rare Ice     1000043 Rare Fire     1000046 Rare Dark
//   1000014 Epic Artifact     1000041 Epic Ice     1000044 Epic Fire     1000047 Epic Dark
//
// BOTH sides run this command locally (client-simulated), so the client rolls its own
// bonus while this server rolled another — device showed "Gold Production 13%" while the
// save said a=0 b=6. The roll below is an exact mirror of the client's
// LogicArtifactProductionComponent::createRandomAttribute (libg 30.125 @0x30173c):
//   1. rng = the artifact type's own LogicRandom. The slot is LogicData::getInstanceID()
//      of the matched artifacts.csv row = its PHYSICAL data-row index (continuation rows
//      count): Common=0, Rare=3, Epic=8, Epic Dark=62 in the stock csv — NOT the
//      named-group ordinal. createRandomAttribute indexes randoms[getInstanceID]
//      (@0x301796) and the array is sized to the whole table (72 rows) by
//      initializeRandomIfNeeded, which appends missing entries seeded
//      serverSeconds + 8*(append ordinal). Seeds persist as artifact_prod r0-r71;
//      the client's load() reads r0, r1, ... until the first missing key (@0x301f69),
//      so ALL 72 keys must exist or the client falls back to its own clock.
//   2. three warm-up rand(100) (discarded)
//   3. slot roll: total = Σ BoostProbability, roll1 = rand(total), scan i = count-1..0
//      acc += prob[i]; first i with roll1 < acc wins (descending = rarest checked first)
//   4. bonus roll: candidates = artifact_bonuses rows whose ArtifactType == the artifact's
//      (BoostStone excluded when the player holds 0 stone, BoostMetal with 0 iron —
//      LogicAvatar::getResourceCount gate @0x3018be), weight w = max(1, maxC+1-c[idx])
//      with idx = bonusTablePhysicalRows * tier + bonusRow.getInstanceID() (@0x3019ae);
//      c0-c35 are the anti-duplicate counters removed statues increment; descending
//      weighted scan picks a = bonus row
//   5. value roll: percentages around the slot (sb=0 → P[0]..P[1]; last → P[sb-1]..P[sb];
//      middle → P[sb-1]..P[sb+1], skipping P[sb]) scaled by the bonus's BoostMultiplier/100,
//      b = max(1, loScaled + rand(max(1, hiScaled-loScaled+1)))
//   6. the rng state is restored after the roll — the seeds stay untouched
// Validated against device rolls: Rare gold 13% and Epic stone 38% / iron 33% are all
// slot-1 draws of this exact sequence ([12,16] and [30,40] scaled intervals).
internal class CreateArtifactCommand : Command
{
    // The client's per-sculptor LogicRandom array spans the whole artifacts.csv table
    // (initializeRandomIfNeeded sizes it to LogicDataTable::getItemCount()), so the save
    // carries one seed per PHYSICAL csv row — 72 in the stock file (74 lines − 2 headers).
    private const int SeedCount = 72;

    internal int CommandEndValue;
    internal int BuildingID;
    internal int SculptorIndex;

    public CreateArtifactCommand(Reader Reader, Device Device, int ID)
        : base(Reader, Device, ID)
    {
    }

    internal override void Decode()
    {
        SculptorIndex = Reader.ReadInt32();
        BuildingID = Reader.ReadInt32();
        CommandEndValue = Reader.ReadInt32();
    }

    internal override void Process()
    {
        Logger.WriteDebug($"SculptorIndex -> {SculptorIndex}");
        Logger.WriteDebug($"BuildingID -> {BuildingID}");
        Logger.WriteDebug($"CommandEndValue -> {CommandEndValue}");

        if (!TryGetArtifactDef(BuildingID, out ArtifactDef def))
        {
            Logger.WriteDebug($"CreateArtifactCommand: unknown BuildingID {BuildingID}");
            return;
        }

        JObject jsonObject = Device.Player.homeBaseManager.jsonObject;
        JArray buildings = (JArray)jsonObject["buildings"];

        // Find sculptor (there is normally only one; SculptorIndex is a game-object ID but
        // we match by building type since the server doesn't maintain a game-object index).
        JToken sculptor = null;
        for (int i = 0; i < buildings.Count; i++)
        {
            if (buildings[i].Value<int>("data") == 1000011)
            {
                sculptor = buildings[i];
                break;
            }
        }
        if (sculptor == null)
        {
            Logger.WriteDebug("CreateArtifactCommand: sculptor building not found");
            return;
        }

        JToken artProd = sculptor["artifact_prod"];
        if (artProd == null)
        {
            Logger.WriteDebug("CreateArtifactCommand: sculptor has no artifact_prod");
            return;
        }

        // Already producing — t present and > 0
        if (artProd["t"] != null && artProd.Value<int>("t") > 0)
        {
            Logger.WriteDebug("CreateArtifactCommand: sculptor already producing");
            return;
        }

        // Check resources
        var avatar = Device.Player.Avatar;
        int current = GetPieceCount(avatar, def.PieceResource);
        if (current < def.PiecesNeeded)
        {
            Logger.WriteDebug($"CreateArtifactCommand: not enough {def.PieceResource} ({current} < {def.PiecesNeeded})");
            return;
        }

        // Resolve the roll inputs from the csv tables exactly like the client's
        // getArtifactData does: the artifacts.csv row whose NAME equals the buildings.csv
        // row name. Its PHYSICAL row index (Row._start) is LogicData::getInstanceID —
        // the LogicRandom slot and the r{i} key index (Common=0, Rare=3, Epic=8).
        ArtifactRollInput input = ResolveRollInput(def);
        if (input == null)
        {
            Logger.WriteDebug($"CreateArtifactCommand: no artifacts.csv group named '{def.Name}'");
            return;
        }

        // Read the persisted per-sculptor state BEFORE rewriting it. r0-r71 = the LogicRandom
        // seeds (one per artifacts.csv physical row — the client's array spans the whole
        // table); c0-c35 = the anti-duplicate counters the client bumps in iterateRandoms
        // when a statue is removed. Both pass through unchanged.
        long nowTs = TimeManager.getLocalTimeStamp();
        var r = new int[SeedCount];
        int savedSeeds = 0;
        for (int i = 0; i < SeedCount; i++)
        {
            string key = $"r{i}";
            if (artProd[key] == null)
            {
                break;
            }
            r[i] = artProd.Value<int>(key);
            savedSeeds = i + 1;
        }
        // initializeRandomIfNeeded (@0x3016ac) appends missing LogicRandoms one at a time,
        // seeding each with serverSeconds + 8*(appended ordinal). For a fresh sculptor that
        // is serverSeconds + 8*i; for a partially-saved array the base shifts by savedSeeds.
        // The fill must cover ALL 72 slots: the client's load() stops at the first missing
        // r-key, and a row ≥ savedSeeds would otherwise read a client-clock seed (rows
        // 12+ are the Ice/Fire/Dark artifacts) or index past its loaded array.
        for (int i = savedSeeds; i < SeedCount; i++)
        {
            r[i] = (int)nowTs + 8 * (i - savedSeeds);
        }

        // 3 tiers × physical bonus rows (36 with the stock 12-row artifact_bonuses.csv).
        // Touch BonusRows first: the getter fills _bonusPhysicalRows from the table.
        _ = BonusRows;
        var c = new int[_bonusPhysicalRows * 3];
        for (int i = 0; i < c.Length; i++)
        {
            string key = $"c{i}";
            if (artProd[key] != null)
            {
                c[i] = artProd.Value<int>(key);
            }
        }

        // Roll exactly what the device will roll.
        int bonusType = RollArtifact(input, r[input.Ordinal], c, avatar.Resource_Resource3, avatar.Resource_Resource4,
            out int slot, out int roll1, out int roll2, out int bonusValue);

        if (bonusType < 0)
        {
            Logger.WriteDebug("CreateArtifactCommand: roll failed (empty probability table)");
            return;
        }

        // Deduct pieces
        SetPieceCount(avatar, def.PieceResource, current - def.PiecesNeeded);

        // Save avatar profile (piece counts live there, not in homebase JSON)
        File.WriteAllText($"Saves/pp/{avatar.UserID}.json", avatar.SaveTOJSONHBVer);

        // Rewrite artifact_prod in-place, preserving object reference. The seeds and the
        // c counters go back untouched (createRandomAttribute restores the rng state when
        // it finishes) — and ALL 72 r-keys are written so the client's leading-consecutive
        // load never falls back to its own clock.
        var prod = (JObject)artProd;
        prod.RemoveAll();
        prod["t"] = def.BuildTimeS;
        prod["id"] = BuildingID;
        prod["b"] = bonusValue;
        prod["a"] = bonusType;
        for (int i = 0; i < SeedCount; i++) prod[$"r{i}"] = r[i];
        for (int i = 0; i < c.Length; i++) prod[$"c{i}"] = c[i];

        Logger.Write($"[Sculptor] player {avatar.UserID} created {def.Name}: bonus {BonusName(bonusType)} " +
            $"(a={bonusType}) {bonusValue}% (b={bonusValue}) from slot {slot} " +
            $"[roll1={roll1}, roll2={roll2}, seed r{input.Ordinal}={r[input.Ordinal]}]");
    }

    // ── The mirrored client roll ─────────────────────────────────────────────

    // Roll inputs for one artifact type, straight from artifacts.csv.
    private sealed class ArtifactRollInput
    {
        public string Name;
        public int Ordinal;           // PHYSICAL artifacts.csv row (Row._start) = the client's
                                      // LogicData::getInstanceID = randoms slot / r-key index
        public int[] BoostPercentage;    // one value per csv continuation row
        public int[] BoostProbability;   // same length
        public int Tier;              // 0=Common 1=Rare 2=Epic
        public int ArtifactType;      // 1=Standard 2=Ice 3=Fire 4=Dark
    }

    private sealed class BonusRow
    {
        public string Name;
        public int Multiplier;        // BoostMultiplier
        public int ArtifactType;
        public int PhysicalRow;       // artifact_bonuses.csv physical row = getInstanceID
    }

    private static Table _artifactsTable;
    private static Table _bonusesTable;
    private static BonusRow[] _bonusRows;
    private static int _bonusPhysicalRows;

    private static Table ArtifactsTable =>
        _artifactsTable ?? (_artifactsTable = new Table("Gamefiles/csv/artifacts.csv"));

    private static BonusRow[] BonusRows
    {
        get
        {
            if (_bonusRows != null)
            {
                return _bonusRows;
            }
            _bonusesTable = new Table("Gamefiles/csv/artifact_bonuses.csv");
            var rows = new List<BonusRow>();
            for (int i = 0; i < _bonusesTable.GetRowCount(); i++)
            {
                Row row = _bonusesTable.GetRowAt(i);
                var bonus = new BonusRow
                {
                    Name = row.Name,
                    Multiplier = ParseInt(_bonusesTable.Columns["BoostMultiplier"]._data[row._start]),
                    ArtifactType = ParseInt(_bonusesTable.Columns["ArtifactType"]._data[row._start]),
                    PhysicalRow = row._start,
                };
                rows.Add(bonus);
            }
            // The client's mla multiplier is LogicDataTable::getItemCount() of the BONUSES
            // table = its physical row count (the loader records it as the last row's _end).
            _bonusPhysicalRows = _bonusesTable.GetRowAt(_bonusesTable.GetRowCount() - 1)._end;
            _bonusRows = rows.ToArray();
            return _bonusRows;
        }
    }

    private static ArtifactRollInput ResolveRollInput(ArtifactDef def)
    {
        Table table;
        try
        {
            table = ArtifactsTable;
        }
        catch (Exception ex)
        {
            Logger.WriteDebug($"CreateArtifactCommand: artifacts.csv unreadable: {ex.Message}");
            return null;
        }
        for (int i = 0; i < table.GetRowCount(); i++)
        {
            Row row = table.GetRowAt(i);
            if (!row.Name.Equals(def.Name, StringComparison.Ordinal))
            {
                continue;
            }
            var pctCol = table.Columns["BoostPercentage"]._data;
            var probCol = table.Columns["BoostProbability"]._data;
            var pct = new List<int>();
            var prob = new List<int>();
            int lastPct = 0;
            int lastProb = 0;
            for (int j = row._start; j < row._end; j++)
            {
                if (pctCol[j] != string.Empty)
                {
                    lastPct = ParseInt(pctCol[j]);
                }
                if (probCol[j] != string.Empty)
                {
                    lastProb = ParseInt(probCol[j]);
                }
                pct.Add(lastPct);
                prob.Add(lastProb);
            }
            if (row._start >= SeedCount)
            {
                // The seed array holds one LogicRandom per physical csv row; a csv bigger
                // than SeedCount would index past it.
                Logger.WriteDebug($"CreateArtifactCommand: artifacts.csv physical row {row._start} out of seed range");
                return null;
            }
            Logger.WriteDebug($"CreateArtifactCommand: '{def.Name}' -> physical row {row._start} (randoms slot / r-key)");
            return new ArtifactRollInput
            {
                Name = row.Name,
                Ordinal = row._start,
                BoostPercentage = pct.ToArray(),
                BoostProbability = prob.ToArray(),
                Tier = def.Tier,
                ArtifactType = def.ArtifactType,
            };
        }
        return null;
    }

    // Exact mirror of createRandomAttribute (@0x30173c). Returns the bonus ordinal
    // (artifact_bonuses.csv row) or -1 when the probability table is degenerate; the
    // rolled percentage comes back in bonusValue.
    private static int RollArtifact(ArtifactRollInput input, int seed, int[] c, int stoneCount, int ironCount,
        out int slot, out int roll1, out int roll2, out int bonusValue)
    {
        slot = -1;
        roll1 = -1;
        roll2 = -1;
        bonusValue = 0;
        var rng = new LogicRandom(seed);

        // Three warm-up draws, results discarded (@0x3017a4).
        rng.Rand(100);
        rng.Rand(100);
        rng.Rand(100);

        // Phase 1 — percentage slot (@0x3017b0-0x30188a).
        int[] prob = input.BoostProbability;
        int total = 0;
        for (int i = 0; i < prob.Length; i++)
        {
            total += prob[i];
        }
        if (prob.Length < 1 || total < 1)
        {
            return -1;
        }
        roll1 = rng.Rand(total);
        int acc = 0;
        slot = -1;
        for (int i = prob.Length - 1; i >= 0; i--)
        {
            acc += prob[i];
            if (roll1 < acc)
            {
                slot = i;
                break;
            }
        }
        if (slot < 0)
        {
            return -1; // client asserts here
        }

        // Phase 2 — bonus pick (@0x3018be-0x301ae4). Candidates = artifact_bonuses rows of
        // this artifact's element, minus BoostStone/BoostMetal when stone/iron is 0.
        var candidates = new List<int>();
        BonusRow[] bonuses = BonusRows;
        for (int j = 0; j < bonuses.Length; j++)
        {
            if (bonuses[j].ArtifactType != input.ArtifactType)
            {
                continue;
            }
            if (stoneCount <= 0 && bonuses[j].Name.Equals("BoostStone", StringComparison.Ordinal))
            {
                continue;
            }
            if (ironCount <= 0 && bonuses[j].Name.Equals("BoostMetal", StringComparison.Ordinal))
            {
                continue;
            }
            candidates.Add(j);
        }
        if (candidates.Count < 1)
        {
            return -1;
        }
        // c layout = bonusTablePhysicalRows * tier + bonusRow.getInstanceID() — the client's
        // mla @0x3019ae (itemCount × tier + instanceID); getInstanceID = the physical row.
        int tierBase = _bonusPhysicalRows * input.Tier;
        int maxC = 0;
        for (int k = 0; k < candidates.Count; k++)
        {
            int v = c[tierBase + bonuses[candidates[k]].PhysicalRow];
            if (v > maxC)
            {
                maxC = v;
            }
        }
        var weights = new int[candidates.Count];
        int total2 = 0;
        for (int k = 0; k < candidates.Count; k++)
        {
            weights[k] = Math.Max(1, maxC + 1 - c[tierBase + bonuses[candidates[k]].PhysicalRow]);
            total2 += weights[k];
        }
        roll2 = rng.Rand(total2);
        acc = 0;
        int pick = -1;
        for (int k = candidates.Count - 1; k >= 0; k--)
        {
            acc += weights[k];
            if (roll2 < acc)
            {
                pick = k;
                break;
            }
        }
        if (pick < 0)
        {
            return -1; // client asserts here
        }
        int bonus = candidates[pick];
        int multiplier = bonuses[bonus].Multiplier;

        // Phase 3 — value roll (@0x301b48-0x301cb2). Neighbour percentages around the slot,
        // scaled by the bonus multiplier, uniform inside the scaled interval.
        int[] pct = input.BoostPercentage;
        int lo;
        int hi;
        if (slot == 0)
        {
            lo = pct[0];
            hi = pct[1];
        }
        else if (slot == pct.Length - 1)
        {
            lo = pct[slot - 1];
            hi = pct[slot];
        }
        else
        {
            lo = pct[slot - 1];
            hi = pct[slot + 1];
        }
        int loScaled = lo * multiplier / 100;
        int hiScaled = hi * multiplier / 100;
        int bound = Math.Max(1, hiScaled - loScaled + 1);
        bonusValue = Math.Max(1, loScaled + rng.Rand(bound));

        // The client restores the rng state here (setState(entrySeed) @0x301cb6) — the roll
        // is state-transparent, so r{input.Ordinal} goes back to the save untouched.
        rng.SetState(seed);
        return bonus;
    }

    private static string BonusName(int ordinal)
    {
        BonusRow[] bonuses = BonusRows;
        if (ordinal >= 0 && ordinal < bonuses.Length)
        {
            return bonuses[ordinal].Name;
        }
        return $"bonus{ordinal}";
    }

    private static int ParseInt(string cell) =>
        int.TryParse((cell ?? string.Empty).Trim(), out int value) ? value : 0;

    // ── The client's LogicRandom (@0x3a3a38-0x3a3b52) ────────────────────────

    private sealed class LogicRandom
    {
        private int _state;

        internal LogicRandom(int seed)
        {
            _state = seed;
        }

        internal void SetState(int state)
        {
            _state = state;
        }

        // next(state) @0x3a3ac0: 0 maps to -1 first (xorshift fixed point), then
        // x ^= x << 13; x ^= x >> 17 (ASR — arithmetic, C# int >> matches); x ^= x << 5.
        private int Next()
        {
            int x = _state == 0 ? -1 : _state;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _state = x;
            return x;
        }

        // rand(bound) @0x3a3af2: bound < 1 returns 0 WITHOUT advancing the state;
        // otherwise x = next(), state = x, return |x| % bound (the negative branch is
        // rsbs + idivmod, i.e. (-x) % bound — reproduces INT_MIN exactly, like the client).
        internal int Rand(int bound)
        {
            if (bound < 1)
            {
                return 0;
            }
            int x = Next();
            return x < 0 ? -x % bound : x % bound;
        }
    }

    // ── Artifact type table (BuildingID → definition) ────────────────────────

    private struct ArtifactDef
    {
        public string Name;
        public string PieceResource;
        public int PiecesNeeded;
        public int BuildTimeS;
        public int ArtifactType;  // 1=Standard 2=Ice 3=Fire 4=Dark
        public int Tier;          // 0=Common 1=Rare 2=Epic
        public ArtifactDef(string name, string pieceRes, int needed, int buildTime, int type, int tier)
        { Name=name; PieceResource=pieceRes; PiecesNeeded=needed; BuildTimeS=buildTime; ArtifactType=type; Tier=tier; }
    }

    private static bool TryGetArtifactDef(int buildingId, out ArtifactDef def)
    {
        switch (buildingId)
        {
            // Standard
            case 1000012: def = new ArtifactDef("Common Artifact",     "CommonPiece",     7, 10,    1, 0); return true;
            case 1000013: def = new ArtifactDef("Rare Artifact",       "RarePiece",       7, 3600,  1, 1); return true;
            case 1000014: def = new ArtifactDef("Epic Artifact",       "EpicPiece",       7, 36000, 1, 2); return true;
            // Ice
            case 1000039: def = new ArtifactDef("Common Artifact Ice", "CommonPieceIce",  7, 10,    2, 0); return true;
            case 1000040: def = new ArtifactDef("Rare Artifact Ice",   "RarePieceIce",    7, 3600,  2, 1); return true;
            case 1000041: def = new ArtifactDef("Epic Artifact Ice",   "EpicPieceIce",    7, 36000, 2, 2); return true;
            // Fire
            case 1000042: def = new ArtifactDef("Common Artifact Fire","CommonPieceFire", 7, 10,    3, 0); return true;
            case 1000043: def = new ArtifactDef("Rare Artifact Fire",  "RarePieceFire",   7, 3600,  3, 1); return true;
            case 1000044: def = new ArtifactDef("Epic Artifact Fire",  "EpicPieceFire",   7, 36000, 3, 2); return true;
            // Dark
            case 1000045: def = new ArtifactDef("Common Artifact Dark","CommonPieceDark", 7, 10,    4, 0); return true;
            case 1000046: def = new ArtifactDef("Rare Artifact Dark",  "RarePieceDark",   7, 3600,  4, 1); return true;
            case 1000047: def = new ArtifactDef("Epic Artifact Dark",  "EpicPieceDark",   7, 36000, 4, 2); return true;
            default:      def = default; return false;
        }
    }

    // ── Resource helpers (reads/writes ClientAvatar.Resource_* by name) ───────

    private static int GetPieceCount(Logic.ClientAvatar avatar, string pieceResource) =>
        pieceResource switch
        {
            "CommonPiece"     => avatar.Resource_CommonPiece,
            "RarePiece"       => avatar.Resource_RarePiece,
            "EpicPiece"       => avatar.Resource_EpicPiece,
            "CommonPieceIce"  => avatar.Resource_CommonPieceIce,
            "RarePieceIce"    => avatar.Resource_RarePieceIce,
            "EpicPieceIce"    => avatar.Resource_EpicPieceIce,
            "CommonPieceFire" => avatar.Resource_CommonPieceFire,
            "RarePieceFire"   => avatar.Resource_RarePieceFire,
            "EpicPieceFire"   => avatar.Resource_EpicPieceFire,
            "CommonPieceDark" => avatar.Resource_CommonPieceDark,
            "RarePieceDark"   => avatar.Resource_RarePieceDark,
            "EpicPieceDark"   => avatar.Resource_EpicPieceDark,
            _ => 0
        };

    private static void SetPieceCount(Logic.ClientAvatar avatar, string pieceResource, int value)
    {
        switch (pieceResource)
        {
            case "CommonPiece":     avatar.Resource_CommonPiece     = value; break;
            case "RarePiece":       avatar.Resource_RarePiece       = value; break;
            case "EpicPiece":       avatar.Resource_EpicPiece       = value; break;
            case "CommonPieceIce":  avatar.Resource_CommonPieceIce  = value; break;
            case "RarePieceIce":    avatar.Resource_RarePieceIce    = value; break;
            case "EpicPieceIce":    avatar.Resource_EpicPieceIce    = value; break;
            case "CommonPieceFire": avatar.Resource_CommonPieceFire = value; break;
            case "RarePieceFire":   avatar.Resource_RarePieceFire   = value; break;
            case "EpicPieceFire":   avatar.Resource_EpicPieceFire   = value; break;
            case "CommonPieceDark": avatar.Resource_CommonPieceDark = value; break;
            case "RarePieceDark":   avatar.Resource_RarePieceDark   = value; break;
            case "EpicPieceDark":   avatar.Resource_EpicPieceDark   = value; break;
        }
    }
}
