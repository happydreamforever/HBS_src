using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

// 523 LogicSpeedUpCreateArtifactCommand (@0x2b5524) — "finish now" on the
// statue being sculpted. Wire: Int32 sculptorObjectId, Int32 subtick
// (decode @0x2b5606).
// execute: cost = getSpeedUpCostCreateArtifacts(remainingSeconds, BuildTimeS)
// (@0x2b5584), needs the diamonds, useDiamonds(cost), speedUp() restarts the
// timer at 0 — the statue then waits in the sculptor (t = 0). The RNG is not
// touched. Before this handler 523 was dropped: no diamonds were charged and
// the server kept the old countdown.
internal class SpeedUpCreateArtifactCommand : Command
{
	internal int SculptorIndex;

	internal int CommandEndValue;

	public SpeedUpCreateArtifactCommand(Reader Reader, Device Device, int ID)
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
		var homeBase = Device.Player.homeBaseManager;
		homeBase.ProcessHomeBase();
		JObject prod = SculptorRandom.FindProduction(homeBase.jsonObject);
		if (prod?["t"] == null || prod["id"] == null)
		{
			Logger.Write("[Sculptor] 523: nothing in production — refused like the client");
			return;
		}
		SculptorRandom.ArtifactRow art = SculptorRandom.FindByBuilding(prod.Value<int>("id"));
		if (art == null)
		{
			Logger.Write($"[Sculptor] 523: no artifacts.csv item for building {prod.Value<int>("id")}");
			return;
		}

		// LogicTimer::getRemainingSeconds (@0x2f8f16): ceil((end - now) / 60)
		// subticks, 0 when done. The end subtick is pinned at the 522 or at the
		// 24101 that reloaded the level; the ticked JSON "t" is the fallback.
		int remaining;
		if (Device.SculptorTimerEndSubtick >= 0)
		{
			int left = Device.SculptorTimerEndSubtick - CommandEndValue;
			remaining = left < 1 ? 0 : (left + 59) / 60;
		}
		else
		{
			remaining = prod.Value<int>("t");
		}

		var avatar = Device.Player.Avatar;
		int cost = GamePlayUtil.getSpeedUpCostCreateArtifacts(remaining, art.BuildTimeS);
		if (avatar.Resource_Diamonds < cost)
		{
			Logger.Write($"[Sculptor] 523: {cost} diamonds needed, {avatar.Resource_Diamonds} held — refused like the client");
			return;
		}
		avatar.Resource_Diamonds -= cost;
		prod["t"] = 0;
		Device.SculptorTimerEndSubtick = CommandEndValue;
		homeBase.SaveHomeBase();
		VictoryPointManager.PersistAvatar(avatar);
		PlayerSaveMysqlMirror.Save(Device.Player);
		Logger.Write($"[Sculptor] player {avatar.UserID} sped up {art.Name}: {remaining}s left, -{cost} diamonds");
	}
}
