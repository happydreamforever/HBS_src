using System.Text.Json.Nodes;

namespace HBS.Distributed.Domain;

// Trusted server catalog for the opt-in distributed command protocol. This is
// intentionally not the legacy client's CSV/packet simulation.
public sealed class DomainCatalog
{
    public Dictionary<string, long> StartingResources { get; init; } = new() { ["gold"] = 1000, ["wood"] = 1000 };
    public Dictionary<string, int> StartingArmy { get; init; } = new() { ["rifleman"] = 4 };
    public Dictionary<string, int> UnitPower { get; init; } = new() { ["rifleman"] = 10 };
    public Dictionary<string, List<UpgradeRule>> Buildings { get; init; } = new()
    {
        ["hq"] = new()
        {
            new() { Gold = 100, Wood = 100, DurationSeconds = 60, Defense = 20 },
            new() { Gold = 200, Wood = 200, DurationSeconds = 120, Defense = 40 },
            new() { Gold = 400, Wood = 400, DurationSeconds = 240, Defense = 60 }
        }
    };
    public long AttackGoldCost { get; init; } = 10;
    public long VictoryGold { get; init; } = 20;
    public long DefenderGoldLoss { get; init; } = 10;
    public int VictoryPoints { get; init; } = 5;
    public int MaxAllianceMembers { get; init; } = 50;
    public int BattleLifetimeSeconds { get; init; } = 300;

    public void Validate()
    {
        if (StartingResources.Count is < 1 or > 32 || StartingArmy.Count is < 1 or > 32 || Buildings.Count is < 1 or > 128
            || MaxAllianceMembers is < 1 or > 100 || BattleLifetimeSeconds is < 10 or > 3600
            || AttackGoldCost < 0 || VictoryGold < 0 || DefenderGoldLoss < 0 || VictoryPoints < 0)
            throw new ArgumentException("Invalid server domain catalog");
        foreach (var pair in StartingResources)
            if (pair.Key.Length is < 1 or > 32 || pair.Value is < 0 or > 1000000000000) throw new ArgumentException("Invalid starting resources");
        foreach (var pair in StartingArmy)
            if (pair.Value is < 0 or > 10000 || !UnitPower.TryGetValue(pair.Key, out int power) || power is < 1 or > 1000000)
                throw new ArgumentException("Invalid army catalog");
        foreach (var rules in Buildings.Values)
        {
            if (rules.Count is < 1 or > 100) throw new ArgumentException("Invalid building progression");
            foreach (var rule in rules)
                if (rule.Gold < 0 || rule.Wood < 0 || rule.DurationSeconds is < 1 or > 31536000 || rule.Defense is < 1 or > 100000000)
                    throw new ArgumentException("Invalid upgrade rule");
        }
    }
}

public sealed class UpgradeRule
{
    public long Gold { get; init; }
    public long Wood { get; init; }
    public int DurationSeconds { get; init; }
    public int Defense { get; init; }
}
