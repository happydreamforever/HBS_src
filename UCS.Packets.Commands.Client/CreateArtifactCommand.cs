using System;
using System.IO;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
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
//   1000013 Rare Artifact     1000040 Rare Ice      1000043 Rare Fire     1000046 Rare Dark
//   1000014 Epic Artifact     1000041 Epic Ice      1000044 Epic Fire     1000047 Epic Dark
internal class CreateArtifactCommand : Command
{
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

        // Deduct pieces
        SetPieceCount(avatar, def.PieceResource, current - def.PiecesNeeded);

        // Save avatar profile (piece counts live there, not in homebase JSON)
        File.WriteAllText($"Saves/pp/{avatar.UserID}.json", avatar.SaveTOJSONHBVer);

        // Pick random bonus type and value
        var rng = new Random();
        int[] eligibleBonusTypes = GetEligibleBonusTypes(def.ArtifactType);
        int bonusType = eligibleBonusTypes[rng.Next(eligibleBonusTypes.Length)];
        int bonusValue = PickBoostValue(def.Tier, rng);

        // Preserve existing r0–r11 seeds (they persist across productions; only seed fresh
        // ones if the sculptor was placed without them — BuyBuildingCommand bug workaround).
        long nowTs = TimeManager.getLocalTimeStamp();
        var r = new int[12];
        for (int i = 0; i < 12; i++)
        {
            string key = $"r{i}";
            r[i] = (artProd[key] != null)
                ? artProd.Value<int>(key)
                : (int)(nowTs + 8 * i);
        }

        // Pre-roll c0–c35: 3 values per bonus-type per tier (Common=c[0..11],
        // Rare=c[12..23], Epic=c[24..35]).  Use the corresponding r* seed.
        var c = new int[36];
        for (int i = 0; i < 36; i++)
            c[i] = Math.Abs(r[i % 12]) % 100 + 1;

        // Rewrite artifact_prod in-place, preserving object reference
        var prod = (JObject)artProd;
        prod.RemoveAll();
        prod["t"] = def.BuildTimeS;
        prod["id"] = BuildingID;
        prod["b"] = bonusValue;
        prod["a"] = bonusType;
        for (int i = 0; i < 12; i++) prod[$"r{i}"] = r[i];
        for (int i = 0; i < 36; i++) prod[$"c{i}"] = c[i];

        Logger.WriteDebug($"CreateArtifactCommand: started {def.Name} a={bonusType} b={bonusValue} t={def.BuildTimeS}");

        // Live effect log — the rolled statue's effect as the client will show it.
        ArtifactEffectLog.Log(Device.Player.homeBaseManager, Device.Player.Avatar,
            "after CreateArtifact (522)");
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

    // Bonus type indices 0-11 (artifact_bonuses.csv rows, 0-based).
    // ArtifactType column in artifact_bonuses filters which element can receive each bonus.
    //   ArtifactType=1 → Standard, =2 → Ice, =3 → Fire, =4 → Dark
    private static int[] GetEligibleBonusTypes(int artifactType)
    {
        switch (artifactType)
        {
            case 1:  return new[] { 0, 1, 2, 3, 11 };  // Gold, Wood, Stone, Metal, AllResources
            case 2:  return new[] { 5, 7 };             // BuildingHP, BuildingDamage
            case 3:  return new[] { 4, 6 };             // TroopHP, TroopDamage
            case 4:  return new[] { 8, 9, 10 };         // GunshipEnergy, Loot, ArtifactDrop
            default: return new[] { 0 };
        }
    }

    // BoostPercentage options from artifacts.csv (weighted, but we sample uniformly here).
    private static int[] BoostValuesForTier(int tier)
    {
        switch (tier)
        {
            case 0:  return new[] { 3, 4, 5 };
            case 1:  return new[] { 6, 7, 8, 9, 10 };
            case 2:  return new[] { 12, 14, 16, 18, 20, 21, 22, 23, 24, 25 };
            default: return new[] { 3 };
        }
    }

    private static int PickBoostValue(int tier, Random rng)
    {
        int[] vals = BoostValuesForTier(tier);
        return vals[rng.Next(vals.Length)];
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
