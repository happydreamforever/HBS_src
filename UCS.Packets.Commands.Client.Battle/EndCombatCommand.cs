using System.IO;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic;
using UCS.Logic.Enums;
using UCS.Logic.Manager;
using UCS.Packets.Commands.Server;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Commands.Client.Battle;

internal class EndCombatCommand : Command
{
	public EndCombatCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		ExecuteSubTick = Reader.ReadInt32();
	}

	internal override void Process()
	{
		if (Device.PendingOutpostLevelId != 0)
			CaptureOutpost();
	}

	private void CaptureOutpost()
	{
		long playerId  = Device.Player.Avatar.UserID;
		int  levelId   = Device.PendingOutpostLevelId;
		string npcName = Device.PendingOutpostNpcName;

		// Release from any previous owner.
		long prevOwner = OutpostManager.GetOwner(levelId);
		if (prevOwner > 0 && prevOwner != playerId)
			OutpostManager.Release(levelId);

		// Copy the original NPC layout as the player's starting defense if not already saved.
		string savePath = OutpostManager.GetSavePath(playerId, levelId);
		if (!File.Exists(savePath))
		{
			string srcPath = "Gamefiles/" + Device.PendingOutpostLevelFile;
			if (File.Exists(srcPath))
				File.Copy(srcPath, savePath);
		}

		// Record ownership.
		OutpostManager.Capture(levelId, npcName, Device.PendingOutpostLevelFile,
			Device.PendingOutpostRes, Device.PendingOutpostProduction, playerId);

		// Award production resources (OutpostRes: 1=Wood, 2=Stone, 3=Iron).
		int prod = Device.PendingOutpostProduction;
		switch (Device.PendingOutpostRes)
		{
			case 1: Device.Player.Avatar.Resource_Resource2 += prod; break; // Wood
			case 2: Device.Player.Avatar.Resource_Resource3 += prod; break; // Stone
			case 3: Device.Player.Avatar.Resource_Resource4 += prod; break; // Iron
		}

		// Tell the client map to show this tile as PlayerOutpost.
		Device.SendServerCommand(new AddMapTileCommand(Device)
		{
			TileIndex    = levelId,
			PlayerID     = playerId,
			TileName     = npcName,
			NodeType     = (int)MapNodeType.PlayerOutpost,
			Param_17     = -2,
			Param_18     = -1,
			TileLevel    = 1,
			Param_22     = -1,
			VictoryPoint = 0
		});

		Logger.Write($"[Outpost] Player {playerId} captured {npcName} (tile {levelId}), +" +
		             $"{prod} res{Device.PendingOutpostRes}");

		// control_outposts ("Control <n> resource bases") is a STATE, not a
		// counter: the client's buildingDestroyed outpost case (@0x2a3dc6)
		// writes getPlayerMap()->getOutpostCount() straight into the progress.
		// Re-sync from the db on every capture so all three tiers show the
		// live count.
		int owned = OutpostManager.GetOwnedCount(playerId);
		Achievements.SetGroup(Device.Player.Avatar, "control_outposts", owned, "outpost captured");
		VictoryPointManager.PersistAvatar(Device.Player.Avatar);

		// Clear pending state.
		Device.PendingOutpostLevelId    = 0;
		Device.PendingOutpostNpcName    = null;
		Device.PendingOutpostLevelFile  = null;
		Device.PendingOutpostRes        = 0;
		Device.PendingOutpostProduction = 0;
	}
}
