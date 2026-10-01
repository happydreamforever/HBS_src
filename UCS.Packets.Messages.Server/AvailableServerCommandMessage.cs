using UCS.Helpers.List;

namespace UCS.Packets.Messages.Server;

internal class AvailableServerCommandMessage : Message
{
	internal Command server_command;

	internal bool ForceExecute;

	public AvailableServerCommandMessage(Device client)
		: base(client)
	{
		Identifier = 24111;
	}

	// Client order (AvailableServerCommandMessage::decode @0x31d37d calls
	// LogicCommandManager::decodeCommand @0x2afbd8): readInt = the COMMAND ID
	// (createCommand(id) builds the LogicCommand subclass), then that command's
	// own decode (its fields, then LogicServerCommand::decode @0x3003e1 = the
	// server-command id != -1, then LogicCommand::decode @0x2af861 = the
	// execute subtick), then ONE bool = forceExecute. The old [payload][id]
	// order made the client read the payload's first int as the command id —
	// sabotage sent BaseIndex=1, so the client built a LogicJoinAllianceCommand
	// (id 1), fed it [seed][subtick] as alliance fields and force-executed it
	// on the live level → null deref, SIGSEGV on GLThread. (Join-alliance only
	// ever worked by luck: its payload starts with the alliance id LONG, and
	// alliance id 1's low word IS command id 1.) The trailing bool is
	// bit-packed on the client (@0x39ec34), but it is the LAST field, so a
	// full byte here is safe.
	internal override void Encode()
	{
		Data.AddInt(server_command.Identifier);
		server_command.Encode();
		Data.AddRange(server_command.Data);
		Data.AddBool(ForceExecute);
	}
}
