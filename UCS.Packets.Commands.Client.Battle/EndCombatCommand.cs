using System.IO;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Enums;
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

		// Tell the client map to show this tile as the player's OWN outpost:
		// node type 5 (HomeOutpost). PlayerActionMenu (libg ctor 0x252454) gives
		// ONLY types 0 and 5 the "Go here" button (TID_GO_TO_BASE_BUTTON, arm at
		// 0x2527f4/0x25282e); the old type 2 (PlayerOutpost) rendered an ENEMY
		// outpost with Scout/Attack. Param_17 lands in node+0x44, the same slot
		// the npc_outpost resource law uses, so it carries the producing
		// resource (1=wood, 2=stone, 3=iron) instead of the -2 "find new
		// opponent" marker (type 5 has no rematch arm at all).
		Device.SendServerCommand(new AddMapTileCommand(Device)
		{
			TileIndex    = levelId,
			PlayerID     = playerId,
			TileName     = npcName,
			NodeType     = (int)MapNodeType.HomeOutpost,
			Param_17     = Device.PendingOutpostRes,
			Param_18     = -1,
			TileLevel    = 1,
			Param_22     = -1,
			VictoryPoint = 0
		});

		Logger.Write($"[Outpost] Player {playerId} captured {npcName} (tile {levelId}) - map node type 5 " +
		             $"(HomeOutpost, 'Go here'), res{Device.PendingOutpostRes}, +{prod}");

		// Clear pending state.
		Device.PendingOutpostLevelId    = 0;
		Device.PendingOutpostNpcName    = null;
		Device.PendingOutpostLevelFile  = null;
		Device.PendingOutpostRes        = 0;
		Device.PendingOutpostProduction = 0;
	}
}
