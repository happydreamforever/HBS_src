using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;

// Run from the server repository after building HBS.csproj in Release.
// All mutable state goes to a temporary directory; real Saves/Config are untouched.
string root = Directory.GetCurrentDirectory();
string export = args.Length == 2 && args[0] == "--export" ? Path.GetFullPath(args[1]) : null;
string temp = Path.Combine(Path.GetTempPath(), "hammerman-packet-" + Guid.NewGuid());
Directory.CreateDirectory(Path.Combine(temp, "Config"));
Directory.CreateDirectory(Path.Combine(temp, "Logs"));
Directory.CreateDirectory(Path.Combine(temp, "Saves", "level"));
Directory.CreateDirectory(Path.Combine(temp, "Saves", "pp"));
Directory.CreateDirectory(Path.Combine(temp, "Gamefiles", "csv"));
foreach (string file in Directory.GetFiles(Path.Combine(root, "Gamefiles", "csv")))
    File.Copy(file, Path.Combine(temp, "Gamefiles", "csv", Path.GetFileName(file)));
File.Copy(Path.Combine(root, "Config", "server.properties"), Path.Combine(temp, "Config", "server.properties"));
var pp = JObject.Parse(File.ReadAllText(Path.Combine(root, "Gamefiles", "starting_pp.json")));
pp["PlayerID"] = 100026; pp["PlayerName"] = "Packet fixture"; pp["HQLevel"] = 25;
pp["Level"] = 55; pp["Exp"] = 0;
File.WriteAllText(Path.Combine(temp, "Saves", "pp", "100026.json"), pp.ToString());
string homeJson = File.ReadAllText(Path.Combine(root, "Gamefiles", "level", "starting_home.json"));
Directory.SetCurrentDirectory(temp);
var asm = Assembly.Load("HBS");
const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
Type Type(string name) => asm.GetType(name, true);
object Call(object obj, string name, params object[] values) => obj.GetType().GetMethod(name, flags).Invoke(obj, values);
void Set(object obj, string name, object value)
{
    if (obj.GetType().GetField(name, flags) is { } field) field.SetValue(obj, value);
    else obj.GetType().GetProperty(name, flags).SetValue(obj, value);
}
object Get(object obj, string name) => obj.GetType().GetField(name, flags)?.GetValue(obj)
    ?? obj.GetType().GetProperty(name, flags).GetValue(obj);
object Empty(string name) => RuntimeHelpers.GetUninitializedObject(Type(name));
Type("UCS.Helpers.ConfigurationManager").GetMethod("Initialize").Invoke(null, null);
Activator.CreateInstance(Type("UCS.Core.CSVManager"), true);
var home = Empty("UCS.Logic.Manager.HomeBaseManager");
Set(home, "jsonObject", JObject.Parse(homeJson));
var avatar = Activator.CreateInstance(Type("UCS.Logic.ClientAvatar"), true);
Set(avatar, "homeBaseManager", home);
Call(avatar, "LoadFromJSONHBSimple", 100026L, "fixture");
Set(home, "Avatar", avatar);
var visit = Activator.CreateInstance(Type("UCS.Logic.Manager.TraderVisit"), true);
Set(visit, "Start", 1L); Set(visit, "End", 2147483647L); Set(visit, "OfferSet", 3); Set(visit, "HqLevel", 25);
Set(avatar, "Trader", visit);
var level = Empty("UCS.Logic.Level"); Set(level, "Avatar", avatar);
var device = Empty("UCS.Packets.Device"); Set(device, "Player", level);
var config = JObject.Parse(File.ReadAllText(Path.Combine(root, "Config", "test_values.json")));
// The historical ClientAvatar_end duplicates the map's 38-byte trailer.
var legacy = new JArray(-1, false, 337, 6, 23, 7170, 1, 1492423204, 151200, 999, "BYTE:3");
int checks = 0;
for (int stage = 1; stage <= 7; stage++)
{
    Set(avatar, "HammermanStage", stage);
    object fleet = Type("UCS.Logic.Manager.HammermanArmyPredictor").GetMethod("ComputeFleet", flags).Invoke(null, new object[] { stage });
    byte[] baselineOwner = null, baselineVisitor = null;
    foreach (string shape in new[] { "clean", "legacy" })
    {
        config["ClientAvatar_end"] = shape == "clean" ? new JArray() : legacy.DeepClone();
        File.WriteAllText("Config/test_values.json", config.ToString());
        byte[] owner = (byte[])Call(avatar, "EncodeHammermanBattleAvatar", new object[] { null });
        byte[] visitor = (byte[])Call(avatar, "EncodeHammermanBattleAvatar", fleet);
        if (shape == "clean") { baselineOwner = owner; baselineVisitor = visitor; }
        else
        {
            if (!owner.SequenceEqual(baselineOwner) || !visitor.SequenceEqual(baselineVisitor))
                throw new Exception($"Stage {stage}: runtime ClientAvatar_end changed the native avatar boundary");
            checks += 2;
        }
        object packet = Activator.CreateInstance(Type("UCS.Packets.Messages.Server.HammermanDefendHomeDataMessage"), flags, null, new[] { device }, null);
        Set(packet, "Fleet", fleet); Call(packet, "Encode");
        byte[] wire = ((List<byte>)Get(packet, "Data")).ToArray();
        int marker = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(wire.AsSpan(wire.Length - 16));
        if (marker != (0x484d4400 | stage)) throw new Exception("Defence marker missing from real production packet");
        checks++;
        if (export != null)
        {
            string dir = Path.Combine(export, $"{shape}-{stage}"); Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "packet.bin"), wire);
            File.WriteAllBytes(Path.Combine(dir, "owner.bin"), owner);
            File.WriteAllBytes(Path.Combine(dir, "visitor.bin"), visitor);
        }
    }
}
Directory.SetCurrentDirectory(root);
Console.WriteLine($"PASS: {checks} production avatar/packet checks, all 7 waves, clean and legacy runtime configs");
