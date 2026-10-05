using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

// 537 LogicCancelArtifactProductionCommand (@0x2ae0c4) — cancel the statue
// being sculpted. Wire: Int32 sculptorObjectId, Int32 subtick (decode @0x2ae176).
// execute: refund PiecesNeeded x PieceResource, then artifactRemoved(false):
// production cleared, the RNG is NOT stepped (only true runs iterateRandoms).
// Before this handler 537 was dropped and the server kept the production,
// refusing the player's next 522.
internal class CancelArtifactProductionCommand : Command
{
	internal int SculptorIndex;

	internal int CommandEndValue;

	public CancelArtifactProductionCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		SculptorIndex = Reader.ReadInt32();
		CommandEndValue = Reader.ReadInt32();
	}

	internal override void Process()
	{
		JObject prod = SculptorRandom.FindProduction(Device.Player.homeBaseManager.jsonObject);
		if (prod?["id"] == null)
		{
			Logger.Write("[Sculptor] 537: nothing in production — refused like the client");
			return;
		}
		SculptorRandom.ArtifactRow art = SculptorRandom.FindByBuilding(prod.Value<int>("id"));
		var avatar = Device.Player.Avatar;
		if (art != null)
		{
			SculptorRandom.AddResource(avatar, art.PieceResource, art.PiecesNeeded);
		}
		prod.Remove("a");
		prod.Remove("b");
		prod.Remove("t");
		prod.Remove("id");
		Device.SculptorTimerEndSubtick = -1;
		Device.Player.homeBaseManager.SaveHomeBase();
		VictoryPointManager.PersistAvatar(avatar);
		Logger.Write($"[Sculptor] player {avatar.UserID} cancelled {art?.Name ?? "statue"}: +{art?.PiecesNeeded ?? 0} {art?.PieceResource} refunded, RNG unchanged");
	}
}
