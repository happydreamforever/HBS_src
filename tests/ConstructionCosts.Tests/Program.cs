using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;

// Exercises the production assembly, native fixtures, actual command decoding,
// wallet mutations and disk persistence. All mutable files use a temp directory.
string root = Directory.GetCurrentDirectory();
string temp = Path.Combine(Path.GetTempPath(), "construction-cost-" + Guid.NewGuid());
foreach (string sub in new[] { "Config", "Logs", "Saves/level", "Saves/pp", "Gamefiles/csv" })
    Directory.CreateDirectory(Path.Combine(temp, sub));
foreach (string file in Directory.GetFiles(Path.Combine(root, "Gamefiles/csv")))
    File.Copy(file, Path.Combine(temp, "Gamefiles/csv", Path.GetFileName(file)));
File.Copy(Path.Combine(root, "Config/server.properties"), Path.Combine(temp, "Config/server.properties"));
string config = Path.Combine(temp, "Config/server.properties");
string properties = File.ReadAllText(config);
properties = System.Text.RegularExpressions.Regex.Replace(properties, @"(?m)^MysqlConnectionString=.*$", "MysqlConnectionString=disabled-for-construction-tests");
File.WriteAllText(config, properties);
var pp = JObject.Parse(File.ReadAllText(Path.Combine(root, "Gamefiles/starting_pp.json")));
pp["PlayerID"] = 100026; pp["PlayerName"] = "Construction fixture"; pp["HQLevel"] = 25;
pp["Level"] = 55; pp["Exp"] = 0;
File.WriteAllText(Path.Combine(temp, "Saves/pp/100026.json"), pp.ToString());
string homeTemplate = File.ReadAllText(Path.Combine(root, "Gamefiles/level/starting_home.json"));
JObject native = JObject.Parse(File.ReadAllText(Path.Combine(root, "tests/ConstructionCosts.Tests/native-construction-costs.json")));
Directory.SetCurrentDirectory(temp);
var asm = Assembly.Load("HBS");
const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
Type Type(string name) => asm.GetType(name, true)!;
object Call(object obj, string method, params object[] args) => obj.GetType().GetMethod(method, flags)!.Invoke(obj, args)!;
object Static(string type, string method, params object[] args) => Type(type).GetMethod(method, flags)!.Invoke(null, args)!;
object Get(object obj, string name) => obj.GetType().GetField(name, flags) is {} field ? field.GetValue(obj)! : obj.GetType().GetProperty(name, flags)!.GetValue(obj)!;
void Set(object obj, string name, object value)
{
    if (obj.GetType().GetField(name, flags) is {} field) field.SetValue(obj, value);
    else obj.GetType().GetProperty(name, flags)!.SetValue(obj, value);
}
object Empty(string name) => RuntimeHelpers.GetUninitializedObject(Type(name));
Type("UCS.Helpers.ConfigurationManager").GetMethod("Initialize")!.Invoke(null, null);
Activator.CreateInstance(Type("UCS.Core.CSVManager"), true);
Activator.CreateInstance(Type("UCS.Packets.CommandFactory"), true);
var home = Empty("UCS.Logic.Manager.HomeBaseManager");
Set(home, "jsonObject", JObject.Parse(homeTemplate));
Set(home, "HomeBaseFilePath", "Saves/level/100026.json"); Set(home, "UserID", 100026L);
var avatar = Activator.CreateInstance(Type("UCS.Logic.ClientAvatar"), true)!;
Set(avatar, "homeBaseManager", home); Call(avatar, "LoadFromJSONHBSimple", 100026L, "fixture"); Set(home, "Avatar", avatar);
var level = Empty("UCS.Logic.Level"); Set(level, "Avatar", avatar); Set(level, "homeBaseManager", home);
var device = Empty("UCS.Packets.Device"); Set(device, "Player", level);
int checks = 0;
void Check(bool ok, string why) { if (!ok) throw new Exception(why); checks++; }
int Balance(int r) => (int)Get(avatar, r == 0 ? "Resource_Diamonds" : "Resource_Resource" + r);
JObject Home() => (JObject)Get(home, "jsonObject");
JArray Buildings() => (JArray)Home()["buildings"]!;
void Reset(int current = 0, int diamonds = 10000, int[]? wallet = null, int? timer = null)
{
    JObject h = JObject.Parse(homeTemplate);
    var cannon = new JObject { ["data"] = 1000026, ["lvl"] = current, ["x"] = 23, ["y"] = 39 };
    if (timer.HasValue) cannon["const_t"] = timer.Value;
    h["buildings"] = new JArray(cannon); h["obstacles"] = new JArray();
    h["hbLastSave"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    Set(home, "jsonObject", h);
    Set(avatar, "Resource_Diamonds", diamonds);
    for (int r = 1; r <= 4; r++) Set(avatar, "Resource_Resource" + r, wallet?[r] ?? 1000000);
    Set(avatar, "AvatarExp", 0);
    Set(device, "PlayerState", Enum.Parse(Type("UCS.Logic.Enums.State"), "LOGGED"));
    Static("UCS.Logic.Manager.BuildingConstruction", "ResetClock", device);
}
List<byte> Words(params int[] words)
{
    var bytes = new List<byte>();
    foreach (int x in words) bytes.AddRange(new[] { (byte)(x >> 24), (byte)(x >> 16), (byte)(x >> 8), (byte)x });
    return bytes;
}
byte[] Upgrade(int id, bool instant, int tick) => Words(id).Concat(new byte[] { instant ? (byte)1 : (byte)0 }).Concat(Words(tick)).ToArray();
byte[] Buy(bool instant, int tick) => Words(23, 39, 1000026).Concat(new byte[] { instant ? (byte)1 : (byte)0 }).Concat(Words(-1, tick)).ToArray();
byte[] Wrap(int type, byte[] inner, int tick) => new byte[] { 1 }.Concat(Words(type)).Concat(inner).Concat(Words(tick)).ToArray();
void Command(int id, byte[] payload)
{
    var dictionary = (System.Collections.IDictionary)Type("UCS.Packets.CommandFactory").GetField("Commands", flags)!.GetValue(null)!;
    using var reader = new UCS.Helpers.Binary.Reader(payload.Concat(Words(0x12345678)).ToArray());
    object command = Activator.CreateInstance((Type)dictionary[id]!, flags, null, new object[] { reader, device, id }, null)!;
    Call(command, "Decode");
    if (native["codecs"] != null)
        foreach (JObject v in native["codecs"]!.Where(v => v!.Value<int>("type") == id &&
            v.Value<string>("payload") == Convert.ToHexString(payload).ToLowerInvariant()))
            Check((int)Get(command, "ExecuteSubTick") == v.Value<int>("tick"), "native command timestamp mismatch");
    Check(reader.BaseStream.Position == payload.Length && reader.ReadInt32() == 0x12345678, "command stream shifted: " + id);
    Call(command, "Process");
}
int ResourcePrice(int r, int missing, int required) => native["resources"]!.First(v =>
    v!.Value<int>("resource") == r && v.Value<int>("missing") == missing && v.Value<int>("required") == required)!.Value<int>("diamonds");

// Actual ARM pricing vectors, including zero time, multipliers, rounding,
// thresholds at 100000 and 10000000, tiny deficits and resource types.
object globals = Type("UCS.Core.CSVManager").GetField("Tables", flags)!.GetValue(null)!;
object mult = Call(globals, "GetGlobalsWithName", "DIAMOND_COST_MULTIPLIER_UPGRADE_BUILDINGS");
foreach (JObject v in native["speedup"]!)
{
    Set(mult, "NumberValue", v.Value<int>("multiplier"));
    int actual = (int)Static("UCS.Logic.GamePlayUtil", "getSpeedUpCostUpgradeBuildings", v.Value<int>("remaining"), v.Value<int>("total"));
    Check(actual == v.Value<int>("diamonds"), "ARM speedup mismatch: " + v);
}
Set(mult, "NumberValue", 100);
foreach (JObject v in native["resources"]!)
{
    int actual = (int)Static("UCS.Logic.GamePlayUtil", "getResourceDiamondCost", v.Value<int>("resource"), v.Value<int>("missing"), v.Value<int>("required"), 0);
    Check(actual == v.Value<int>("diamonds"), "ARM resource price mismatch: " + v);
}
foreach (JObject v in native["upgrades"]!)
{
    int seconds = v.Value<int>("seconds");
    int current = seconds == 8100 ? 0 : seconds == 9900 ? 1 : 2;
    Reset(current, v.Value<int>("diamonds_before"), v["wallet_before"]!.Values<int>().ToArray());
    Command(502, Upgrade(500000000, v.Value<bool>("instant"), 4154));
    Check(Balance(0) == v.Value<int>("diamonds_after"), "ARM execute diamond mismatch: " + v);
    for (int r = 1; r <= 4; r++) Check(Balance(r) == v["wallet_after"]![r]!.Value<int>(), "ARM execute material mismatch: " + v);
    Check(Buildings()[0]!.Value<int>("lvl") == current + (v.Value<bool>("accepted") ? 1 : 0), "ARM execute level mismatch: " + v);
    Check((Buildings()[0]!["const_t"] != null) == v.Value<bool>("started"), "ARM execute timer mismatch: " + v);
}

// Exact reported Cannon sequence: normal placement, 504, then instant 502s.
Reset(diamonds: 1000); Home()["buildings"] = new JArray();
Command(500, Buy(false, 2000));
Check(Balance(2) == 1000000 - 11600 && Balance(3) == 1000000 - 2030, "placement did not spend resources");
Check((int)Get(avatar, "AvatarExp") == 0, "construction granted XP before completion");
Command(504, Words(500000000, 2078).ToArray());
Check(Balance(0) == 958 && Buildings()[0]!["const_t"] == null, "reported 42-diamond speedup failed");
Check((int)Get(avatar, "AvatarExp") == 14, "fresh construction XP not credited once");
foreach (var test in new[] { (4154, 92), (5406, 116), (6779, 156) })
{
    int before = Balance(0); Command(502, Upgrade(500000000, true, test.Item1));
    Check(Balance(0) == before - test.Item2, "reported Cannon instant total mismatch");
    Check(Balance(2) == 988400 && Balance(3) == 997970, "instant upgrade consumed stored materials");
}
Check(Balance(0) == 594 && Buildings()[0]!.Value<int>("lvl") == 3, "Cannon sequence final state mismatch");
var saved = JObject.Parse(File.ReadAllText("Saves/pp/100026.json"));
Check(saved["Resources"]!.Value<int>("Diamond") == 594, "diamond deduction disappeared from save");
Check(JObject.Parse(File.ReadAllText("Saves/level/100026.json")) ["buildings"]![0]!.Value<int>("lvl") == 3, "completed level disappeared from save");
int finalExp = (int)Get(avatar, "AvatarExp");
Command(502, Upgrade(500000000, true, 6779)); Command(504, Words(500000000, 7000).ToArray());
Check(Balance(0) == 594 && (int)Get(avatar, "AvatarExp") == finalExp, "replayed command charged or credited twice");

// Shortage wrapper: use required bundle as denominator; debit the normal
// resources after buying only deficits. No top-up resources remain as a gift.
Reset(diamonds: 1000, wallet: new[] { 0, 0, 8800, 1547, 0 });
int expected = ResourcePrice(3000002, 4400, 13200) + ResourcePrice(3000003, 773, 2320);
Command(594, Wrap(502, Upgrade(500000000, false, 100), 100));
Check(Balance(0) == 1000 - expected && Balance(2) == 0 && Balance(3) == 0, "partial shortage price or material spend wrong");
Check(Buildings()[0]!.Value<int>("const_t") == 8100, "594 failed to start the next-level timer");
foreach (int diamonds in new[] { 0, 45, 46 })
{
    Reset(diamonds: diamonds, wallet: new int[5]);
    Command(594, Wrap(502, Upgrade(500000000, false, 100), 100));
    bool accepted = diamonds >= 46;
    Check(Balance(0) == diamonds - (accepted ? 46 : 0), "zero-wallet topup affordability wrong");
    Check(Buildings()[0]!.Value<int>("lvl") == (accepted ? 1 : 0), "failed topup modified building");
    Check(Balance(2) == 0 && Balance(3) == 0, "zero-wallet topup granted free resources");
}
Reset(diamonds: 41, wallet: new int[5]); Home()["buildings"] = new JArray();
Command(594, Wrap(500, Buy(false, 100), 100));
Check(Buildings().Count == 1 && Balance(0) == 0 && Balance(2) == 0 && Balance(3) == 0, "594 placement with no resources failed");
Reset(diamonds: 1000, wallet: new int[5]); Home()["buildings"] = new JArray();
Command(500, Buy(false, 100)); Check(Buildings().Count == 0 && Balance(0) == 1000, "unfunded direct placement accepted");
Reset(diamonds: 83, wallet: new int[5]); Home()["buildings"] = new JArray();
Command(500, Buy(true, 100));
Check(Balance(0) == 0 && Buildings()[0]!["const_t"] == null, "instant placement should cost full bundle 41 + time 42");

// A partly elapsed timer uses ceil(full-price * remaining/full-time).
Reset(diamonds: 21, timer: 7200);
Command(504, Words(500000000, 216000).ToArray());
Check(Balance(0) == 0 && Buildings()[0]!["const_t"] == null, "half-finished timer should cost 21 diamonds");
Reset(diamonds: 20, timer: 7200);
Command(504, Words(500000000, 216000).ToArray());
Check(Balance(0) == 20 && Buildings()[0]!.Value<int>("const_t") == 7200, "unaffordable speedup mutated state");
Reset(diamonds: 0, timer: 7200); Command(504, Words(500000000, 432000).ToArray());
Check(Balance(0) == 0 && Buildings()[0]!["const_t"] == null, "expired timer charged diamonds");
Reset(timer: 7200); Command(502, Upgrade(500000000, true, 100));
Check(Balance(0) == 10000 && Buildings()[0]!.Value<int>("lvl") == 0, "busy building upgraded twice");

// Statues alter production/reward/combat, not building costs. Their powder
// state must neither discount nor inflate these purchases.
foreach (int effect in Enumerable.Range(0, 12))
foreach (int powder in new[] { -1, 0, 3600 })
{
    Reset(diamonds: 92, wallet: new int[5]);
    Buildings().Add(new JObject { ["data"] = 1000014, ["lvl"] = 0, ["x"] = 42, ["y"] = 11,
        ["artifact"] = new JObject { ["a"] = effect, ["b"] = 99, ["t"] = powder, ["s"] = -1 } });
    Command(502, Upgrade(500000000, true, 4154));
    Check(Balance(0) == 0 && Balance(2) == 0 && Balance(3) == 0, "statue changed construction price");
}

// Malformed targets, negative ticks, removed objects, max level, stale session.
foreach (int id in new[] { int.MinValue, -1, 499999999, 500000001, int.MaxValue })
{
    Reset(); Command(502, Upgrade(id, true, 100)); Command(504, Words(id, 100).ToArray());
    Check(Balance(0) == 10000 && Buildings()[0]!.Value<int>("lvl") == 0, "invalid object charged");
}
Reset(); Buildings()[0]!["lvl"] = 21; Command(502, Upgrade(500000000, true, 100));
Check(Balance(0) == 10000 && Buildings()[0]!.Value<int>("lvl") == 21, "max-level upgrade charged");
Reset(); Command(502, Upgrade(500000000, true, -1)); Check(Balance(0) == 10000, "negative tick accepted");
Reset(); Buildings()[0]!["hb_del"] = true; Command(502, Upgrade(500000000, true, 100)); Check(Balance(0) == 10000, "removed building charged");
Reset(); Set(device, "PlayerState", Enum.Parse(Type("UCS.Logic.Enums.State"), "IN_BATTLE"));
Command(502, Upgrade(500000000, true, 100)); Check(Balance(0) == 10000, "battle session constructed at home");
Reset(); Command(594, Wrap(502, Upgrade(500000000, false, 101), 100)); Check(Balance(0) == 10000, "invalid wrapper timestamps mutated wallet");
Reset(); Command(594, new byte[] { 0 }.Concat(Words(100)).ToArray()); Check(Balance(0) == 10000, "empty wrapper mutated wallet");

// Native bundle parsing also permits a single gold value and five values
// starting with premium currency. Verify the actual debit path, not a label.
object cannonData = Static("UCS.Logic.Manager.BuildingConstruction", "Definition", 1000026);
string[] costs = (string[])Get(cannonData, "BuildCost");
string originalCost = costs[1];
costs[1] = "123";
Reset(wallet: new[] { 0, 122, 1000, 1000, 1000 });
Command(502, Upgrade(500000000, false, 100));
Check(Balance(1) == 122 && Balance(2) == 1000 && Buildings()[0]!.Value<int>("lvl") == 0, "single-cell gold shortage used wood instead");
Reset(wallet: new[] { 0, 123, 1000, 1000, 1000 });
Command(502, Upgrade(500000000, false, 100));
Check(Balance(1) == 0 && Balance(2) == 1000 && Balance(0) == 10000, "single-cell cost should debit only gold");
costs[1] = "7,123,456,789,12";
Reset(diamonds: 7, wallet: new[] { 0, 123, 456, 789, 12 });
Command(502, Upgrade(500000000, false, 100));
Check(Enumerable.Range(0, 5).All(r => Balance(r) == 0), "five-cell premium/material bundle shifted");
Reset(diamonds: 6, wallet: new[] { 0, 123, 456, 789, 12 });
Command(502, Upgrade(500000000, false, 100));
Check(Balance(0) == 6 && Balance(1) == 123 && Buildings()[0]!.Value<int>("lvl") == 0, "premium shortfall partially debited resources");
costs[1] = originalCost;
Reset(diamonds: 92, wallet: Enumerable.Repeat(int.MaxValue, 5).ToArray());
Command(502, Upgrade(500000000, true, 100));
Check(Balance(0) == 0 && Enumerable.Range(1, 4).All(r => Balance(r) == int.MaxValue), "large-wallet instant purchase overflowed or spent materials");
Reset(wallet: new[] { 0, 0, -1, 0, 0 });
Command(502, Upgrade(500000000, true, 100));
Check(Balance(0) == 10000 && Buildings()[0]!.Value<int>("lvl") == 0, "invalid negative resource balance was accepted");

// A real home packet resets the client clock. Test the same hook it calls,
// preserving a reloaded countdown without carrying old session timestamps.
Reset(diamonds: 42, timer: 7200);
Command(504, Words(500000000, 120).ToArray());
Home()["buildings"]![0]!["const_t"] = 3600;
Static("UCS.Logic.Manager.BuildingConstruction", "ResetClock", device);
Set(avatar, "Resource_Diamonds", 42);
Command(504, Words(500000000, 60).ToArray());
Check(Balance(0) == 21, "reloaded timer retained the previous session clock");

Directory.SetCurrentDirectory(root);
Console.WriteLine($"ConstructionCosts: {checks} checks passed; fixtures: {temp}");
