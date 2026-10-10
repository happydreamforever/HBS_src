using Newtonsoft.Json.Linq;
using UCS.Helpers.Binary;
using UCS.Packets;

namespace UCS.Core
{
    internal static class Logger
    {
        internal static void Write(string s) { }
        internal static void WriteWarning(string s) { }
        internal static void WriteDebug(string s) { }
    }
}
namespace UCS.Files.CSV_Logic { internal class ExperienceLevels { internal int AttackCost = 8800; } }
namespace UCS.Logic.Enums { internal enum State { DISCONNECTED, LOGGED, IN_BATTLE } }
namespace UCS.Logic
{
    internal class ClientAvatar
    {
        internal const int HammermanEventSeed = 522;
        internal const long HammermanTestPlayerId = 100026;
        internal const int HammermanEventIndex = 7;
        internal long UserID = 42;
        internal int AvatarLevel = 37, HammermanStage = 1, HammermanPendingStage;
        internal bool HammermanPendingWins, HammermanEventCompleted;
        internal int Resource_Resource1 = 1000000, Resource_Resource2 = 600, Resource_Resource3 = 700, Resource_Resource4 = 800;
        internal int Resource_ProtoPart1, Resource_ProtoPart2, Resource_ProtoPart3, Resource_ProtoPart4;
        internal int Cap_Resource1, Cap_Resource2, Cap_Resource3, Cap_Resource4;
        internal string Layout = "layout/playerbase.level";
        internal Home homeBaseManager = new();
        internal void CalculateAvatarExp() { }
        internal void refreshTrapLevel() { }
        internal byte[] EncodeHammermanBattleAvatar(Manager.HammermanArmyPredictor.Fleet fleet = null) =>
            BitConverter.GetBytes(Resource_Resource1); // observes the snapshot's balance
        internal void AdvanceHammermanStage()
        {
            if (HammermanStage < 7) HammermanStage++;
            else HammermanEventCompleted = true;
        }
    }
    internal class Home
    {
        internal JObject jsonObject = new() { ["buildings"] = new JArray(), ["resource_ships"] = new JArray(), ["name"] = "Home with spaces" };
        internal void ProcessHomeBase() { }
    }
    internal class Player { internal ClientAvatar Avatar = new(); internal void Tick() { } }
    internal static class NpcTileLoot
    {
        internal static int[] ForTile(long tile) => new int[5];
        internal static string Describe(int[] loot) => "";
    }
}
namespace UCS.Logic.Manager
{
    internal static class CSVManager
    {
        internal static Table Tables = new();
        internal class Table { internal object GetWithGlobalID(int id) => new UCS.Files.CSV_Logic.ExperienceLevels(); }
    }
    internal static class HammermanArmyPredictor
    {
        internal class Fleet { internal int BoatCount = 32; }
        internal static Fleet ComputeFleet(int stage) => new();
        internal static void LogFleet(int stage, long id) { }
    }
    internal static class ClientTimeManager { internal static int GetClientUnixTime(long id) => 1789387200; }
    internal static class ActivityReplayManager { internal static void SendTestEntriesAfterClientLoad(Device d) { } }
    internal static class VictoryPointManager { internal static void PersistAvatar(UCS.Logic.ClientAvatar avatar) { } }
    internal sealed class CoopClientLogicRandom
    {
        private int state;
        internal CoopClientLogicRandom(int seed) { state = seed; }
        internal int Rand(int max)
        {
            unchecked { if (state == 0) state = -1; state ^= state << 13; state ^= state >> 17; state ^= state << 5; }
            return (state >= 0 ? state : unchecked(-state)) % max;
        }
    }
}
namespace UCS.Helpers.List
{
    internal static class Binary
    {
        internal static void AddInt(this List<byte> b, int n) => b.AddRange(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(n)));
        internal static void AddLong(this List<byte> b, long n) => b.AddRange(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(n)));
        internal static void AddString(this List<byte> b, string s) { b.AddInt(s.Length); b.AddRange(System.Text.Encoding.UTF8.GetBytes(s)); }
        internal static void AddCompressed(this List<byte> b, string s) => b.AddString(s);
    }
}
namespace UCS.Packets
{
    internal class Device
    {
        internal UCS.Logic.Player Player = new();
        internal UCS.Logic.Enums.State PlayerState;
        internal int PendingOutpostLevelId, PendingOutpostRes, PendingOutpostProduction;
        internal string PendingOutpostNpcName, PendingOutpostLevelFile;
        internal long PendingBattleTargetId;
        internal bool PendingBattleIsHammermanDefence, PendingBattleIsNpc;
        internal bool FirstExecuteCommandsProcessed;
        internal int PendingHammermanActionCount, PendingHammermanLastTick;
        internal List<JObject> PendingHammermanActions;
        internal List<Message> Sent = new();
        internal void ClearPendingBattle()
        {
            PendingBattleTargetId = 0; PendingBattleIsNpc = PendingBattleIsHammermanDefence = false;
            PendingHammermanActionCount = PendingHammermanLastTick = 0; PendingHammermanActions = null;
        }
    }
    internal static class CommandFactory
    {
        internal static Dictionary<int, Type> Commands = new()
        {
            [604] = typeof(Commands.Client.Battle.CastSpellCommand),
            [605] = typeof(Commands.Client.Battle.DeployLandingShipCommand)
        };
    }
    internal class Message
    {
        internal Device Device;
        internal Reader Reader;
        internal int Identifier;
        internal List<byte> Data = new();
        internal Message(Device d) { Device = d; }
        internal Message(Device d, Reader r) { Device = d; Reader = r; }
        internal virtual void Encode() { }
        internal virtual void Decode() { }
        internal virtual void Process() { }
    }
}
namespace UCS.Core.Network
{
    internal static class ReadyNotifier { internal static void SignalReady() { } }
    internal static class Processor
    {
        internal static void Send(this Message m) { m.Encode(); m.Device.Sent.Add(m); }
    }
}
namespace UCS.Packets.Messages.Server
{
    internal class HomeBattleReplayFailedMessage : Message { internal int Reason; internal HomeBattleReplayFailedMessage(Device d) : base(d) { Identifier = 24116; } }
    internal class OwnHomeDataMessage : Message { internal OwnHomeDataMessage(Device d) : base(d) { Identifier = 24101; } }
    internal class AvatarStreamMessage : Message { internal AvatarStreamMessage(Device d) : base(d) { } }
    internal class CanProceedMessage : Message { internal CanProceedMessage(Device d) : base(d) { Identifier = 24117; } }
}
