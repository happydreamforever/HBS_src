using System.IO;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Commands.Client;

internal class AttackPlayerCommand : Command
{
	internal long TargetPlayerID;

	public AttackPlayerCommand(Reader Reader, Device Device, int ID)
		: base(Reader, Device, ID)
	{
	}

	internal override void Decode()
	{
		ExecuteSubTick = Reader.ReadInt32();
		TargetPlayerID = Reader.ReadInt64();
	}

	internal override void Process()
	{
		Logger.Write($"[AttackPlayer] target={TargetPlayerID} attacker={Device.Player.Avatar.UserID}");
		// A target with no save must NOT reach EnemyHomeDataMessage: its test
		// scaffold zeroes the id, loads player 0's save and ships a garbage
		// battle the client crashes on while loading (the round-3 device crash:
		// a misparsed sabotage echo "attacked" {serverCmdId=123, subtick=1318}).
		if (!File.Exists($"Saves/pp/{TargetPlayerID}.json"))
		{
			Logger.Write($"[AttackPlayer] target={TargetPlayerID} has no save; not sending 24107");
			return;
		}
		new EnemyHomeDataMessage(Device)
		{
			EnemyPlayerID = TargetPlayerID
		}.Send();
	}
}
