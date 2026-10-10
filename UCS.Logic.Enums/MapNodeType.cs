namespace UCS.Logic.Enums;

public enum MapNodeType
{
	Home,
	PlayerBase,
	PlayerOutpost,
	Npc,
	NpcOutpost,
	HomeOutpost,
	Treasure,
	Liberated,

	// 8: every unique_npc* node (Dr. T / Hammerman / Gearheart boss bases) —
	// libg LogicRegionData::getNodeTypeFromString (0x2d2c44) maps the
	// "unique_npc" name prefix to this value. Renamed from BossBase: the
	// client has no "boss_base" node name, 8 is the unique_npc type.
	UniqueNpc,
	Liberated2,
	TreasureEmpty,
	Node0B,
	Deepsea,
	Node0D,
	Node0E,
	DefenseEvent,
	MegabaseEvent,
	Node11
}
