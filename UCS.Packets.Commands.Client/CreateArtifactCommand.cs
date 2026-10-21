using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

// 522 LogicCreateArtifactCommand — "Create" in the Sculptor.
// Wire: Int32 sculptorObjectId, Int32 artifactBuildingGlobalId, Int32 subtick.
//
// Client-simulated: execute (@0x2b0f92) -> addArtifactToProduction (@0x30154c):
// refuse while a timer exists (producing OR finished-and-waiting), start the
// BuildTimeS timer, initializeRandomIfNeeded, createRandomAttribute, take
// PiecesNeeded x PieceResource. The roll and its RNG state live in
// SculptorRandom; the server rolls the same statue from the same seed.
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

		SculptorRandom.ArtifactRow art = SculptorRandom.FindByBuilding(BuildingID);
		if (art == null)
		{
			Logger.Write($"[Sculptor] 522: no artifacts.csv item for building {BuildingID}");
			return;
		}

		var homeBase = Device.Player.homeBaseManager;
		// Tick timers to now first, so the fresh "t" isn't charged for time
		// that passed before this command.
		homeBase.ProcessHomeBase();
		JObject prod = SculptorRandom.FindProduction(homeBase.jsonObject);
		if (prod == null)
		{
			Logger.Write("[Sculptor] 522: sculptor or its artifact_prod not found");
			return;
		}
		if (prod["t"] != null)
		{
			Logger.Write($"[Sculptor] 522: sculptor still holds production id={prod.Value<int?>("id")} t={prod.Value<int?>("t")} — refused like the client");
			return;
		}

		var avatar = Device.Player.Avatar;
		int pieces = SculptorRandom.GetResource(avatar, art.PieceResource);
		if (pieces < art.PiecesNeeded)
		{
			Logger.Write($"[Sculptor] 522: not enough {art.PieceResource} ({pieces} < {art.PiecesNeeded})");
			return;
		}

		int clientSeconds = SculptorRandom.ClientSeconds(Device, CommandEndValue);
		int[] seeds = SculptorRandom.ReadSeeds(prod, clientSeconds);
		int[] counters = SculptorRandom.ReadCounters(prod);
		SculptorRandom.RollResult roll = SculptorRandom.Roll(art, seeds[art.Instance], counters,
			avatar.Resource_Resource3, avatar.Resource_Resource4);
		if (roll == null)
		{
			Logger.Write($"[Sculptor] 522: degenerate csv for {art.Name}, nothing created");
			return;
		}

		SculptorRandom.AddResource(avatar, art.PieceResource, -art.PiecesNeeded);
		// What the creation just consumed (the server deducts it itself here,
		// unlike the 502/501/508 commands where only the client pays).
		Logger.Write($"[Cost] CreateArtifact player {avatar.UserID} {art.Name}: {art.PiecesNeeded} x piece {art.PieceResource}");
		VictoryPointManager.PersistAvatar(avatar);

		prod.RemoveAll();
		prod["t"] = art.BuildTimeS;
		prod["id"] = BuildingID;
		prod["b"] = roll.Value;
		prod["a"] = roll.Bonus;
		SculptorRandom.WriteState(prod, seeds, counters);
		homeBase.SaveHomeBase();
		Device.SculptorTimerEndSubtick = CommandEndValue + art.BuildTimeS * 60;

		Logger.Write($"[Sculptor] player {avatar.UserID} created {art.Name}: bonus {SculptorRandom.BonusName(roll.Bonus)} " +
			$"(a={roll.Bonus}) {roll.Value}% (b={roll.Value}) from slot {roll.Slot} " +
			$"[roll1={roll.Roll1}, roll2={roll.Roll2}, seed r{art.Instance}={roll.Seed}]");

		// Live effect log — the rolled statue's effect as the client will show it.
		ArtifactEffectLog.Log(Device.Player.homeBaseManager, Device.Player.Avatar,
			"after CreateArtifact (522)");
	}
}
