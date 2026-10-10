using UCS.Helpers.List;

namespace UCS.Packets.Messages.Server;

internal class IntelMessage : Message
{
	internal int IntelCount;

	internal int IntelCapacity;

	public IntelMessage(Device client)
		: base(client)
	{
		Identifier = 24352;
	}

	internal override void Encode()
	{
		Data.AddInt(IntelCount);
		Data.AddInt(IntelCapacity);
	}
}
