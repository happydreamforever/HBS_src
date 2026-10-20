using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets;
using UCS.Packets.Commands.Client;
using UCS.Packets.Messages.Client;

// Production assembly + real CSV/save formats; never touch a running player's saves.
string root = Directory.GetCurrentDirectory();
string temp = Path.Combine(Path.GetTempPath(), "pvp-loot-" + Guid.NewGuid());
foreach (string folder in new[] { "Config", "Logs", "Saves/pp", "Saves/level", "Gamefiles/csv" })
    Directory.CreateDirectory(Path.Combine(temp, folder));
foreach (string file in Directory.GetFiles(Path.Combine(root, "Gamefiles/csv")))
    File.Copy(file, Path.Combine(temp, "Gamefiles/csv", Path.GetFileName(file)));
var template = JObject.Parse(File.ReadAllText(Path.Combine(root, "Gamefiles/starting_pp.json")));
Directory.SetCurrentDirectory(temp);
ConfigurationManager.AppSettings = new Dictionary<string, string> { ["LogLevel"] = "0", ["MaxOnlinePlayers"] = "200" };
new CSVManager();
int checks = 0;
void Check(bool ok, string why) { if (!ok) throw new Exception(why); checks++; }
long Now() => TimeManager.getLocalTimeStamp();
JObject Home(params JObject[] buildings) => new() { ["buildings"] = new JArray(buildings), ["obstacles"] = new JArray(), ["hbLastSave"] = Now(), ["preserved"] = "home marker" };
JObject Producer(int resource = 1, int? timer = 0, long? stamp = null) {
    var b = new JObject { ["data"] = 1000000 + resource, ["lvl"] = 0, ["x"] = resource, ["y"] = 0 };
    if (timer.HasValue) b["res_time"] = timer;
    if (stamp.HasValue) b["res_stamp_ms"] = stamp.Value * 1000;
    return b;
}
void Offline(long id, JObject home, params int[] resources) {
    var pp = (JObject)template.DeepClone(); pp["PlayerID"] = id; pp["PlayerName"] = "Loot fixture";
    pp["HQLevel"] = 1; pp["preserved"] = "avatar marker";
    for (int r = 1; r <= 4; r++) pp["Resources"][new[] { "", "Gold", "Wood", "Stone", "Iron" }[r]] = resources.Length >= r ? resources[r-1] : 0;
    File.WriteAllText($"Saves/pp/{id}.json", pp.ToString()); File.WriteAllText($"Saves/level/{id}.json", home.ToString());
}
JObject SavedHome(long id) => JObject.Parse(File.ReadAllText($"Saves/level/{id}.json"));
int SavedGold(long id) => JObject.Parse(File.ReadAllText($"Saves/pp/{id}.json"))["Resources"].Value<int>("Gold");
Device Client(long id, JObject home = null, int gold = 0) {
    home ??= Home(); Offline(id, home, gold);
    var manager = (HomeBaseManager)RuntimeHelpers.GetUninitializedObject(typeof(HomeBaseManager));
    manager.jsonObject = home; manager.UserID = id; manager.HomeBaseFilePath = $"Saves/level/{id}.json";
    var avatar = new ClientAvatar { homeBaseManager = manager }; avatar.LoadFromJSONHBSimple(id, "fixture");
    avatar.Cap_Resource1 = avatar.Cap_Resource2 = avatar.Cap_Resource3 = avatar.Cap_Resource4 = 1000000;
    manager.Avatar = avatar;
    var level = new Level { Avatar = avatar, homeBaseManager = manager };
    var device = (Device)RuntimeHelpers.GetUninitializedObject(typeof(Device));
    device.Player = level; level.Client = device; device.PlayerState = State.LOGGED;
    return device;
}
void Arm(Device d, long defender) {
    d.ClearPendingBattle(); d.PendingBattleTargetId = defender; d.PendingBattleBonusEligible = true; d.PlayerState = State.IN_BATTLE;
}
byte[] Words(params int[] words) {
    var result = new byte[words.Length*4];
    for (int i=0;i<words.Length;i++) BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(i*4), words[i]);
    return result;
}
void Return(Device d, int? won = 1) {
    int[] words = new int[24]; words[0] = BattleBonusLoot.Marker; words[1] = 512; words[2] = won ?? 0; words[3] = 1000;
    byte[] payload = won.HasValue ? new byte[] { 0 }.Concat(Words(words)).ToArray() : new byte[] { 0 };
    var message = new GoHomeMessage(d, new Reader(payload)); message.Decode();
    lock (ResourcesManager.GetPlayerLock(d.Player.Avatar.UserID)) message.Process();
}
int Stock(JObject home, int r = 1) => ResourceProduction.Read(home, Now()).Where(s => s.Resource == r).Sum(s => s.Count);
var attacker = Client(800001);
var defenderHome = Home(Producer(1), Producer(2), Producer(3), Producer(4));
Offline(800002, defenderHome);
int[] quote = PvpTileLoot.ForOpponent(800001, 800002, false);
Check(quote.SequenceEqual(new[] { 0,100,100,100,100 }), "zero-wallet full producers absent from map loot");
// Verify the actual map-node wire, including bundle ordering and unchanged following fields.
var bytes = new List<byte>();
typeof(PlayerMapState).GetMethod("EncodePvpTargetNode", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
    new object[] { bytes, 2, 3, 800001L, 800002L, false, MapNodeType.PlayerBase });
var node = new Reader(bytes.ToArray()); Check(node.ReadInt32() == 2 && node.ReadInt32() == 3, "map prefix shifted");
node.ReadString();
for (int r=0;r<5;r++) Check(node.ReadInt32() == quote[r], "map resource bundle shifted or stale");
Check(node.ReadInt32() == (int)MapNodeType.PlayerBase && node.ReadInt32() == 3, "loot changed map-node framing");
Arm(attacker,800002); Return(attacker);
Check(attacker.Player.Avatar.Resource_Resource1 == 100 && attacker.Player.Avatar.Resource_Resource4 == 100, "native confirmed PvP Return did not pay production");
Check(SavedGold(800002)==0 && Stock(SavedHome(800002))==400, "offline defender's uncollected stock was not persisted");
Check(SavedGold(800001)==100 && attacker.PendingBattleTargetId==0, "attacker payout not saved or pending battle not consumed");
var reduced = SavedHome(800002);
Check(reduced["preserved"]!.Value<string>() == "home marker" && JObject.Parse(File.ReadAllText("Saves/pp/800002.json"))["preserved"]!.Value<string>() == "avatar marker", "offline raid discarded unrelated save fields");
Check(reduced["buildings"]![0]!.Value<long>("res_pin") == reduced["buildings"]![0]!.Value<long>("res_time")*60 &&
    reduced["buildings"]![0]!.Value<long>("res_stamp_ms") >= (Now()-2)*1000, "producer pins still point at pre-raid stock");
Return(attacker); Check(SavedGold(800001)==100 && Stock(SavedHome(800002))==400, "duplicate Return paid twice");

// Load the defender from its raided saves, then execute the real collection wire.
var defender = Client(800003, (JObject)reduced.DeepClone());
var collect = new CollectResourcesCommand(new Reader(Words(500000000, 153)), defender, 506); collect.Decode(); collect.Process();
Check(defender.Player.Avatar.Resource_Resource1==400 && Stock(defender.Player.homeBaseManager.jsonObject)==0, "collection restored stolen stock or did not consume producer");
Check(SavedGold(800003)==400 && Stock(SavedHome(800003))==0, "collection did not persist both wallet and producer");
collect.Process(); Check(SavedGold(800003)==400, "repeat collection minted resources");

// Quote must not freeze settlement; live holders must also be changed in memory.
var live = Client(800004, Home(Producer()), 1000);
ResourcesManager.m_vInMemoryLevels[live.Player.Avatar.UserID] = live.Player;
Check(PvpTileLoot.ForOpponent(800001,800004,false)[1]==300, "mixed wallet/producer quote wrong");
live.Player.Avatar.Resource_Resource1=0;
Arm(attacker,800004); Return(attacker);
Check(SavedGold(800001)==200 && live.Player.Avatar.Resource_Resource1==0 && Stock(live.Player.homeBaseManager.jsonObject)==400, "settlement reused stale wallet quote or ignored live producer");
File.WriteAllText("Saves/level/800004.json", live.Player.homeBaseManager.jsonObject.ToString());
Check(Stock(SavedHome(800004))==400, "later live save restored producer losses");
Check(PvpTileLoot.ForOpponent(800001,800004,false)[1]==80, "post-raid quote cache retained old stock");

// Already-held resources have the same rate as uncollected resources.
Offline(800005, Home(Producer()),1000);
Arm(attacker,800005); Return(attacker);
Check(SavedGold(800005)==800 && Stock(SavedHome(800005))==400 && SavedGold(800001)==500, "20% mixed-pool debit/credit incorrect");
var allCollected = Client(800006,Home(Producer()),1000);
Check(PvpTileLoot.Collect(allCollected,500000000)==500, "ordinary collection failed");
Check(allCollected.Player.Avatar.Resource_Resource1==1500 && Stock(allCollected.Player.homeBaseManager.jsonObject)==0, "collection did not conserve resources");
ResourcesManager.m_vInMemoryLevels[800006]=allCollected.Player;
Check(PvpTileLoot.ForOpponent(800001,800006,false)[1]==300, "collecting changed total lootable wealth");

// Native timer direction, missing field, elapsed offline production, independent anchors.
long now = Now();
Check(Stock(Home(Producer(timer:null)))==0, "missing timer means empty, not full");
Check(Stock(Home(Producer(timer:15000)))==0, "empty countdown was interpreted as stored quantity");
Check(Stock(Home(Producer(timer:12000,stamp:now-3000)))==200, "per-building offline elapsed time lost");
var legacy=Home(Producer(timer:15000)); legacy["hbLastSave"]=now-3000;
Check(Stock(legacy)==100,"legacy hbLastSave fallback lost offline production");
Check(Stock(Home(Producer(timer:15000,stamp:now+600)))==0,"clock rollback minted resources");
Check(Stock(Home(Producer(timer:-30)))==500 && Stock(Home(Producer(timer:int.MaxValue)))==0,"producer timer not clamped");
var advance = Home(Producer(timer:12000,stamp:now-3000));
ResourceProduction.Advance(advance,now);
ResourceProduction.Advance(advance,now);
Check(Stock(advance)==200,"repeated home processing applied offline time twice");
var manager2=(HomeBaseManager)RuntimeHelpers.GetUninitializedObject(typeof(HomeBaseManager)); manager2.jsonObject=legacy;
manager2.ProcessHomeBase(); manager2.ProcessHomeBase();
Check(Stock(legacy)==100 && legacy["buildings"]![0]!["res_stamp_ms"]!=null,"OwnHome processing reset production anchor");
var boosted=Home(Producer(),new JObject{["data"]=1000056,["artifact"]=new JObject{["a"]=11,["b"]=50,["t"]=60}});
Check(Stock(boosted)==1000,"placed production boost not applied to producer capacity");
Offline(800007, Home(Producer(),Producer()),0);
Check(PvpTileLoot.ForOpponent(800001,800007,false)[1]==200,"multiple producers not aggregated");

Offline(800022,Home(Producer(timer:14910)),4);
Check(PvpTileLoot.ForOpponent(800001,800022,false)[1]==1,"small wallet/producer remainders were rounded separately");
var smallRaider=Client(800023); Arm(smallRaider,800022); Return(smallRaider);
Check(SavedGold(800022)==4 && Stock(SavedHome(800022))==2 && SavedGold(800023)==1,"small mixed pool did not conserve the one-resource transfer");

// Full wallet only collects what fits, leaving the rest in the producer.
var capped=Client(800008,Home(Producer()),499); capped.Player.Avatar.Cap_Resource1=500;
Check(PvpTileLoot.Collect(capped,500000000)==1 && capped.Player.Avatar.Resource_Resource1==500 && Stock(capped.Player.homeBaseManager.jsonObject)==499,"partial collection lost excess stock");
Check(PvpTileLoot.Collect(capped,500000000)==0 && Stock(capped.Player.homeBaseManager.jsonObject)==499,"full storage consumed producer stock");
Check(PvpTileLoot.Collect(capped,0)==0 && PvpTileLoot.Collect(capped,int.MaxValue)==0 && PvpTileLoot.Collect(capped,500000100)==0,"invalid building id collected resources");
capped.PlayerState=State.IN_BATTLE; Check(PvpTileLoot.Collect(capped,500000000)==0,"battle commands collected home resources");
attacker.Player.Avatar.Cap_Resource1=510;
Offline(800009,Home(Producer())); Arm(attacker,800009); Return(attacker);
Check(SavedGold(800001)==510 && Stock(SavedHome(800009))==400,"raid storage cap or full holder debit changed");
attacker.Player.Avatar.Cap_Resource1=1000000;

// No payout for losses, bool-only scouting, self, NPC, or operation paths.
Offline(800010,Home(Producer()));
Arm(attacker,800010); Return(attacker,0);
Check(SavedGold(800001)==510 && Stock(SavedHome(800010))==500,"loss stole resources");
Arm(attacker,800010); attacker.PendingBattleBonusEligible=false; Return(attacker,null);
Check(SavedGold(800001)==510 && Stock(SavedHome(800010))==500,"scout stole resources");
Check(PvpTileLoot.ForOpponent(800010,800010,false)[1]==0 && PvpTileLoot.ForOpponent(800001,800010,true)[1]==0,"self/destroyed tile has loot");
foreach(string flag in new[]{"PendingBattleIsNpc","PendingBattleIsCoop","PendingBattleIsHammermanDefence"}) {
    Arm(attacker,800010); typeof(Device).GetField(flag,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(attacker,true);
    Check(PvpTileLoot.Transfer(attacker).All(x=>x==0),"non-PvP settlement entered transfer");
}

// Reciprocal packet returns each start under their own owner lock. Neither may
// block trying to enter the other's lock; deferred settlement must happen once.
var a=Client(800011,Home(Producer())); var b=Client(800012,Home(Producer()));
ResourcesManager.m_vInMemoryLevels[800011]=a.Player; ResourcesManager.m_vInMemoryLevels[800012]=b.Player;
Arm(a,800012); Arm(b,800011);
using(var barrier=new Barrier(2)) {
    Task Packet(Device d) => Task.Run(()=> { lock(ResourcesManager.GetPlayerLock(d.Player.Avatar.UserID)) {
        barrier.SignalAndWait(TimeSpan.FromSeconds(5)); Return(d); Return(d);
    }});
    Check(Task.WaitAll(new[]{Packet(a),Packet(b)},TimeSpan.FromSeconds(10)),"reciprocal PvP packet returns deadlocked");
}
Check(SpinWait.SpinUntil(()=>a.PendingBattleTargetId==0 && b.PendingBattleTargetId==0,TimeSpan.FromSeconds(10)),"deferred settlement did not finish");
Check(Stock(a.Player.homeBaseManager.jsonObject)==400 && Stock(b.Player.homeBaseManager.jsonObject)==400,"concurrent duplicate returns stole twice");
Check(a.Player.Avatar.Resource_Resource1+b.Player.Avatar.Resource_Resource1==200,"concurrent transfer lost/minted wallet resources");

// The obsolete 14116 path must not bypass source accounting or pay twice.
Offline(800020,Home(Producer())); Arm(attacker,800020);
int beforeLegacy=attacker.Player.Avatar.Resource_Resource1;
var legacyResult=new AttackResultMessage(attacker,new Reader(Words(3,100,int.MaxValue,int.MaxValue,int.MaxValue,int.MaxValue)));
legacyResult.Decode(); legacyResult.Process();
Check(attacker.Player.Avatar.Resource_Resource1==beforeLegacy && Stock(SavedHome(800020))==500,"legacy client-supplied loot bypassed defender debit");
Return(attacker);
int afterLegacy=attacker.Player.Avatar.Resource_Resource1;
legacyResult.Process();
Check(afterLegacy==beforeLegacy+100 && attacker.Player.Avatar.Resource_Resource1==afterLegacy,"legacy result paid again after native settlement");
Offline(800021,Home(Producer(timer:15000,stamp:Now())));
Check(PvpTileLoot.ForOpponent(800001,800021,false)[1]==0,"empty producer has loot");
var growing=SavedHome(800021); growing["buildings"]![0]!["res_stamp_ms"]=(Now()-15000)*1000;
File.WriteAllText("Saves/level/800021.json",growing.ToString());
Check(PvpTileLoot.ForOpponent(800001,800021,false)[1]==100,"cached zero hid newly produced stock");

// Two attackers and collection all use the holder's lock. The final wealth must
// match one valid serial ordering; no duplicate mint or negative producer stock.
var holder=Client(800013,Home(Producer())); var raider1=Client(800014); var raider2=Client(800015);
ResourcesManager.m_vInMemoryLevels[800013]=holder.Player; Arm(raider1,800013); Arm(raider2,800013);
Check(Task.WaitAll(new[]{Task.Run(()=>Return(raider1)),Task.Run(()=>Return(raider2)),Task.Run(()=>PvpTileLoot.Collect(holder,500000000))},TimeSpan.FromSeconds(10)),"raid/collection contention stalled");
Check(SpinWait.SpinUntil(()=>raider1.PendingBattleTargetId==0 && raider2.PendingBattleTargetId==0,TimeSpan.FromSeconds(10)),"contended raids did not finish");
int wealth=holder.Player.Avatar.Resource_Resource1+Stock(holder.Player.homeBaseManager.jsonObject)+raider1.Player.Avatar.Resource_Resource1+raider2.Player.Avatar.Resource_Resource1;
Check(wealth==500 && holder.Player.Avatar.Resource_Resource1>=0,"concurrent raid/collection did not conserve wealth");
// Independent oracle: committed outputs from ARM libg, not a second copy of
// the C# accounting formula. Includes odd rates, boundary seconds and rounding.
var vectors=JArray.Parse(File.ReadAllText(Path.Combine(root,"tests/PvpLoot.Tests/native-production-vectors.json")));
foreach(JObject v in vectors) {
    var stock=new ResourceProduction.Stock { Building=new JObject(), Rate=v.Value<int>("rate"),
        Capacity=v.Value<int>("capacity"), Remaining=v.Value<int>("remaining") };
    Check(stock.Count==v.Value<int>("before"),"producer count disagrees with native ARM");
    stock.Decrease(v.Value<int>("amount"),Now());
    Check(stock.Remaining==v.Value<int>("after_timer") && stock.Count==v.Value<int>("after"),"producer debit disagrees with native ARM");
}
Console.WriteLine($"PASS: {checks} production PvP loot checks (temporary saves: {temp})");
