using Newtonsoft.Json.Linq;
using UCS.Core;
using UCS.Core.Network;
using UCS.Helpers.Binary;
using UCS.Logic.Clan.StreamEntry.Entries;
using UCS.Packets.Messages.Server;

namespace UCS.Packets.Messages.Client;

internal class ChatToAllianceStream : Message
{
	internal string ChatMessage;

	public ChatToAllianceStream(Device device, Reader reader)
		: base(device, reader)
	{
	}

	internal override void Decode()
	{
		ChatMessage = Reader.ReadString();
	}

	internal override void Process()
	{
		if (string.IsNullOrEmpty(ChatMessage))
			return;
		if (ChatMessage[0] == '/')
		{
			new HB_CheatMessage(Device)
			{
				ChatMessage = ChatMessage
			}.Send();
			return;
		}
		ChatStreamEntry chatStreamEntry = new ChatStreamEntry();
		chatStreamEntry.SenderID = Device.Player.Avatar.UserID;
		chatStreamEntry.SenderName = Device.Player.Avatar.AvatarName;
		chatStreamEntry.SenderLevel = Device.Player.Avatar.AvatarLevel;
		chatStreamEntry.SenderRole = Device.Player.Avatar.AllianceRole;
		chatStreamEntry.ChatMessage = ChatMessage;
		long authoritativeAllianceId = AllianceStreamMessage.AppendStoredEntry(chatStreamEntry.SaveToJObject);
        ResourcesManager.SendAllianceStreamEntryToAllianceMembers(authoritativeAllianceId != 0 ? authoritativeAllianceId : Device.Player.Avatar.AllianceId, chatStreamEntry);
	}
}
