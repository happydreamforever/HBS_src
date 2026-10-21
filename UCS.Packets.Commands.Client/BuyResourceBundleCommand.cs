using System;
using System.IO;
using UCS.Helpers.Binary;
using UCS.Logic.Manager;

namespace UCS.Packets.Commands.Client;

// 594: optional embedded resource-costing command, then the wrapper subtick.
// Both inner and outer commands have their own trailing subtick. Native
// 0x2ad15d prices deficits against the FULL requested bundle before executing
// the embedded command, which then pays its normal cost.
internal class BuyResourceBundleCommand : Command
{
    internal Command Embedded;

    public BuyResourceBundleCommand(Reader reader, Device device, int id) : base(reader, device, id) { }

    internal override void Decode()
    {
        bool hasCommand = Reader.ReadBoolean();
        if (hasCommand)
        {
            int type = Reader.ReadInt32();
            if (Depth >= MaxEmbeddedDepth || !CommandFactory.Commands.TryGetValue(type, out Type commandType))
                throw new InvalidDataException("Invalid embedded resource-costing command " + type);
            Embedded = Activator.CreateInstance(commandType, Reader, Device, type) as Command;
            Embedded.Depth = Depth + 1;
            Embedded.Decode();
        }
        ExecuteSubTick = Reader.ReadInt32();
    }

    internal override void Process()
    {
        // Only building purchases/upgrades are supported by this settlement.
        // Decode other known inner commands fully to keep the turn aligned.
        if (Embedded is UpgradeBuildingCommand upgrade)
        {
            if (upgrade.ExecuteSubTick > ExecuteSubTick) return;
            upgrade.BuyMissingResources = true;
            upgrade.Process();
        }
        else if (Embedded is BuyBuildingCommand buy)
        {
            if (buy.ExecuteSubTick > ExecuteSubTick) return;
            buy.BuyMissingResources = true;
            buy.Process();
        }
        else BuildingConstruction.Reject(Device, "594 requires a supported building purchase or upgrade");
    }
}
