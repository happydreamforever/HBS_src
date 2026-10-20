using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Files.CSV_Logic;
using UCS.Helpers;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets;
using UCS.Packets.Messages.Client;
using UCS.Packets.Messages.Server;

// Real server, tables, packet encoders and saves; transport is omitted. All
// mutable configuration and accounts are confined to this temporary directory.
string root=Directory.GetCurrentDirectory(),temp=Path.Combine(Path.GetTempPath(),"boss-rewards-"+Guid.NewGuid());
foreach(string folder in new[]{"Config","Logs","Saves/pp","Saves/level","Gamefiles/csv","Gamefiles/level/bossfight","Gamefiles/level/generate"})
    Directory.CreateDirectory(Path.Combine(temp,folder));
foreach(string folder in new[]{"Config","Gamefiles/csv","Gamefiles/level/bossfight"})
    foreach(string file in Directory.GetFiles(Path.Combine(root,folder))) File.Copy(file,Path.Combine(temp,folder,Path.GetFileName(file)));
foreach(string name in new[]{"small_b_dummy","enemybase_dummy","harbor_empty"})
    File.Copy(Path.Combine(root,"Gamefiles/level/generate",name+".json"),Path.Combine(temp,"Gamefiles/level/generate",name+".json"));
var ppTemplate=JObject.Parse(File.ReadAllText(Path.Combine(root,"Gamefiles/starting_pp.json")));
var homeTemplate=JObject.Parse(File.ReadAllText(Path.Combine(root,"Gamefiles/level/starting_home.json")));
var vectors=JArray.Parse(File.ReadAllText(Path.Combine(root,"tests/BossRewards.Tests/native-boss-rewards.json")));
Directory.SetCurrentDirectory(temp);
ConfigurationManager.Initialize(); ConfigurationManager.AppSettings["LogLevel"]="0";
new CSVManager();
int checks=0;
void Check(bool condition,string message) { if(!condition) throw new Exception(message);checks++; }
byte[] Words(params int[] words) {
    byte[] bytes=new byte[words.Length*4];
    for(int i=0;i<words.Length;i++) BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(i*4),words[i]);
    return bytes;
}
Device Client(long id) {
    var pp=(JObject)ppTemplate.DeepClone(); pp["PlayerID"]=id;pp["PlayerName"]="Boss fixture";pp["HQLevel"]=21;pp["Level"]=55;
    pp["DrTStage"]=1;pp["GearheartStage"]=1;
    foreach(string name in new[]{"Gold","Wood","Stone","Iron"}) pp["Resources"]![name]=0;
    File.WriteAllText($"Saves/pp/{id}.json",pp.ToString());
    var home=(HomeBaseManager)RuntimeHelpers.GetUninitializedObject(typeof(HomeBaseManager));home.jsonObject=(JObject)homeTemplate.DeepClone();
    home.UserID=id;home.HomeBaseFilePath=$"Saves/level/{id}.json";
    var avatar=new ClientAvatar {homeBaseManager=home};avatar.LoadFromJSONHBSimple(id,"fixture");home.Avatar=avatar;
    avatar.Resource_Resource1=avatar.Resource_Resource2=avatar.Resource_Resource3=avatar.Resource_Resource4=0;
    avatar.Cap_Resource1=avatar.Cap_Resource2=avatar.Cap_Resource3=avatar.Cap_Resource4=int.MaxValue;
    var d=(Device)RuntimeHelpers.GetUninitializedObject(typeof(Device));d.Player=new Level {Avatar=avatar,homeBaseManager=home,Client=d};d.PlayerState=State.LOGGED;
    File.WriteAllText($"Saves/level/{id}.json",home.jsonObject.ToString());return d;
}
int[] Resources(Device d)=>new[]{0,d.Player.Avatar.Resource_Resource1,d.Player.Avatar.Resource_Resource2,d.Player.Avatar.Resource_Resource3,d.Player.Avatar.Resource_Resource4};
void Zero(Device d) {d.Player.Avatar.Resource_Resource1=d.Player.Avatar.Resource_Resource2=d.Player.Avatar.Resource_Resource3=d.Player.Avatar.Resource_Resource4=0;}
void Return(Device d,int tile,int? won=1,int stones=0) {
    int[] words=new int[24];words[0]=BattleBonusLoot.Marker;words[1]=tile;words[2]=won??0;words[3]=1000;words[7]=stones;
    byte[] payload=won.HasValue?new byte[]{0}.Concat(Words(words)).ToArray():new byte[]{0};
    var message=new GoHomeMessage(d,new Reader(payload));message.Decode();message.Process();
}
NpcDataMessage Start(Device d,int tile,bool scout=false) {
    var m=new NpcDataMessage(d){LevelID=tile,ScoutMode=scout};m.Encode();return m;
}
int ReadInt(byte[] bytes,int index)=>BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(index));
int[] NodeLoot(Device d,int tile) {
    int region=tile>>8,index=tile&255;
    var bytes=new List<byte>();
    var state=d.Player.Avatar.EnsurePlayerMapState();
    typeof(PlayerMapState).GetMethod("EncodeNode",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(state,
        new object[]{bytes,region,index,(Regions)CSVManager.Tables.DataTables[38].Datas[region],d.Player.Avatar.UserID,-1,
            false,1,d.Player.Avatar.UserID==100026,d.Player.Avatar.DrTStage,d.Player.Avatar.UserID==100026,1,0});
    var reader=new Reader(bytes.ToArray());Check(reader.ReadInt32()==region&&reader.ReadInt32()==index,"map node coordinates shifted");reader.ReadString();
    return Enumerable.Range(0,5).Select(_=>reader.ReadInt32()).ToArray();
}
Npcs Npc(string name)=>CSVManager.Tables.DataTables[17].Datas.Cast<Npcs>().First(n=>n.Name==name);
foreach(JObject v in vectors) {
    var npc=Npc(v.Value<string>("npc")!);
    int[] expected=v["result"]!.Values<int>().ToArray();
    int[] actual=v.Value<int>("node_type")==3?BossBaseRewards.EventLoot(npc,v.Value<string>("event")!,v.Value<int>("stage")):BossBaseRewards.ParseLoot(npc.Loot);
    Check(actual.SequenceEqual(expected),"boss base calculation disagrees with ARM snapshot");
    foreach(var boost in ((JObject)v["boosted"]!).Properties())
        Check(BossBaseRewards.ApplyBoost(actual,int.Parse(boost.Name)).SequenceEqual(boost.Value.Values<int>()),"Resource Reward bonus/rounding disagrees with ARM client");
}
var player=Client(900001);var kkk=Client(100026);
// Every actual unique boss on the map, not only hard-coded Dr. T tile IDs.
var bossTiles=new List<int>();
for(int r=0;r<CSVManager.Tables.DataTables[38].Datas.Count;r++) {
    var region=(Regions)CSVManager.Tables.DataTables[38].Datas[r];
    for(int n=0;n<(region.Nodes?.Length??0);n++) if(region.Nodes[n]?.StartsWith("unique_npc_")==true) bossTiles.Add((r<<8)|n);
}
Check(bossTiles.Count>=8,"boss test omitted fixed islands");
foreach(int tile in bossTiles) {
    Zero(player);
    var definition=BossBaseRewards.ForTile(900001,tile,1)!;
    Check(definition!=null&&!definition.DrTEvent,"fixed boss was not resolved");
    Check(NodeLoot(player,tile).SequenceEqual(definition.Loot),"displayed boss bundle differs from native CSV reward");
    var message=Start(player,tile);
    Check(player.PendingBossBattle!=null&&player.PendingBattleBonusEligible,"24133 failed to arm boss reward/return report");
    int endBytes=TestValueManager.ReadJToken(JObject.Parse(File.ReadAllText("Config/test_values.json"))["NpcDataMessage_end"]).Count;
    Check(ReadInt(message.Data.ToArray(),message.Data.Count-endBytes-25)==definition.Npc.GetGlobalID(),"24133 used mismatched event/dummy NPC row for fixed boss");
    int stonesBefore=player.Player.Avatar.Resource_CommonPiece;
    Return(player,tile,stones:1);
    Check(player.Player.Avatar.Resource_CommonPiece==stonesBefore+1,"native boss bonus inventory was dropped or rerolled");
    Check(Resources(player).SequenceEqual(definition.Loot),"native confirmed boss victory did not pay exact material reward");
    var saved=JObject.Parse(File.ReadAllText("Saves/pp/900001.json"));
    Check(saved["Resources"]!.Value<int>("Gold")==definition.Loot[1]&&saved["Resources"]!.Value<int>("Iron")==definition.Loot[4],"boss payout missing from persistent avatar");
    Check(player.PendingBossBattle==null&&player.PlayerState==State.LOGGED,"boss pending snapshot not consumed");
    Return(player,tile);Check(Resources(player).SequenceEqual(definition.Loot),"duplicate Return paid boss reward twice");
}
// Current server event node is type 3 / -(progress+3) for kkk's tropical island.
int drt=ClientAvatar.DrTTropicalTile;
for(int stage=1;stage<=7;stage++) {
    Zero(kkk);kkk.Player.Avatar.DrTStage=stage;
    var definition=BossBaseRewards.ForTile(100026,drt,stage)!;
    Check(definition.DrTEvent&&NodeLoot(kkk,drt).SequenceEqual(definition.Loot),"event map quote lost stage multiplier");
    Start(kkk,drt);Return(kkk,drt);
    Check(Resources(kkk).SequenceEqual(definition.Loot),"Dr. T payout used ordinary NPC loot or wrong progress");
    int next=stage==7?1:stage+1;
    Check(kkk.Player.Avatar.DrTStage==next&&JObject.Parse(File.ReadAllText("Saves/pp/100026.json")).Value<int>("DrTStage")==next,"native win did not advance/persist event stage once");
}
int settledStage=kkk.Player.Avatar.DrTStage;int[] settledResources=Resources(kkk);
Return(kkk,drt);Check(kkk.Player.Avatar.DrTStage==settledStage&&Resources(kkk).SequenceEqual(settledResources),"duplicate event Return advanced or paid another stage");
Check(BossBaseRewards.ForTile(100026,ClientAvatar.DrTVolcanoTile,3)!.Npc.Name=="Boss fight 2","inactive volcano island was incorrectly treated as active tropical event");
// Capture boost and stage at battle load, then change home state before Return.
var statue=new JObject { ["data"]=1000047,["lvl"]=0,["x"]=2,["y"]=2,["artifact"]=new JObject{["a"]=9,["b"]=43,["t"]=60} };
((JArray)kkk.Player.homeBaseManager.jsonObject["buildings"]!).Add(statue);
kkk.Player.Avatar.DrTStage=1;Zero(kkk);Start(kkk,drt);
int[] captured=(int[])kkk.PendingBossBattle!.Loot.Clone();
Check(captured.SequenceEqual(new[]{0,83700,55800,37200,18600}),"powder-boosted Resource Reward statue not captured");
statue["artifact"]!["b"]=0;kkk.Player.Avatar.DrTStage=6;
Return(kkk,drt);
Check(Resources(kkk).SequenceEqual(captured)&&kkk.Player.Avatar.DrTStage==6,"settlement recalculated from changed stage/statues");
((JArray)kkk.Player.homeBaseManager.jsonObject["buildings"]!).Remove(statue);
// Caps, failure outcomes, mismatched targets, fresh scout and invalidated sessions.
kkk.Player.Avatar.DrTStage=2;kkk.Player.Avatar.Cap_Resource1=50;Zero(kkk);Start(kkk,drt);Return(kkk,drt);
Check(kkk.Player.Avatar.Resource_Resource1==50,"boss reward ignored storage cap");kkk.Player.Avatar.Cap_Resource1=int.MaxValue;
Zero(kkk);kkk.Player.Avatar.Resource_Resource1=150;kkk.Player.Avatar.Cap_Resource1=100;
Start(kkk,drt);Return(kkk,drt);
Check(kkk.Player.Avatar.Resource_Resource1==150,"boss victory reduced an already-over-cap wallet");kkk.Player.Avatar.Cap_Resource1=int.MaxValue;
foreach(int? outcome in new int?[]{0,null}) {
    Zero(kkk);kkk.Player.Avatar.DrTStage=2;Start(kkk,drt);Return(kkk,drt,outcome);
    Check(Resources(kkk).All(x=>x==0)&&kkk.Player.Avatar.DrTStage==2,"loss/abort granted boss loot or progress");
}
Zero(kkk);Start(kkk,drt);Return(kkk,drt+1);
Check(Resources(kkk).All(x=>x==0),"wrong-tile result claimed boss loot");
kkk.PlayerState=State.LOGGED;Start(kkk,drt,scout:true);
Check(kkk.PendingBossBattle==null&&!kkk.PendingBattleBonusEligible,"scout armed a reward");Return(kkk,drt);
Check(Resources(kkk).All(x=>x==0),"scout claimed victory loot");
Start(kkk,drt);kkk.ClearPendingBattle();Return(kkk,drt);
Check(Resources(kkk).All(x=>x==0),"stale result survived new pending-state reset");
foreach(string flag in new[]{"PendingBattleIsCoop","PendingBattleIsHammermanDefence"}) {
    Start(kkk,drt);typeof(Device).GetField(flag,BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(kkk,true);
    BossBaseRewards.CreditVictory(kkk);Check(Resources(kkk).All(x=>x==0),"non-NPC mode entered boss reward credit");kkk.ClearPendingBattle();
}
Zero(kkk);kkk.Player.Avatar.DrTStage=1;Start(kkk,drt);
var forged=new AttackResultMessage(kkk,new Reader(Words(3,100,int.MaxValue,int.MaxValue,int.MaxValue,int.MaxValue)));
forged.Decode();forged.Process();Check(Resources(kkk).All(x=>x==0),"legacy resource fields bypassed boss reward snapshot");
Return(kkk,drt);Check(kkk.Player.Avatar.Resource_Resource1==45000,"ignored legacy report consumed legitimate native reward");
forged.Process();Check(kkk.Player.Avatar.Resource_Resource1==45000,"legacy packet paid again after native return");
Zero(kkk);kkk.Player.Avatar.Cap_Resource3=0;Start(kkk,drt);Return(kkk,drt);
Check(kkk.Player.Avatar.Resource_Resource3==0,"zero-capacity locked resource was credited");
kkk.Player.Avatar.Cap_Resource3=int.MaxValue;
foreach(int tile in new[]{-1,0,512,int.MaxValue}) Check(BossBaseRewards.ForTile(100026,tile,1)==null,"ordinary/invalid tile resolved as boss");
Check(BossBaseRewards.ParseLoot("bad,input").All(x=>x==0)&&BossBaseRewards.ParseLoot("0,1,-2,3,4").All(x=>x==0),"malformed CSV reward became spendable");
Console.WriteLine($"PASS: {checks} production boss reward checks; temporary saves: {temp}");
