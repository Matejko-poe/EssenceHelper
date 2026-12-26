using System;
using System.Collections.Generic;
using System.Linq;

namespace EssenceCorruption;

public enum EssenceKind { Regular, Corrupted, Special }

public sealed record EssenceDef(int Index, string Name, EssenceKind Kind, int Family, int Tier);

/// <summary>All essences the model knows. Regular ones are indexed family * 4 + tier.</summary>
public static class Catalog
{
    public const int Greater = 2, Perfect = 3;
    private static readonly string[] TierPrefix = { "Lesser ", "", "Greater ", "Perfect " };

    // Family -> atlas stat group. The groups follow the options of Essence Dowsing and Crystalline Patterns.
    public static readonly (string Name, string Group)[] Families =
    {
        ("the Body", "Life"), ("the Mind", "Mana"), ("Enhancement", "Defences"), ("Abrasion", "Physical"),
        ("Flames", "Fire"), ("Insulation", "Fire"), ("Ice", "Cold"), ("Thawing", "Cold"),
        ("Electricity", "Lightning"), ("Grounding", "Lightning"), ("Ruin", "Chaos"), ("Battle", "Attack"),
        ("Sorcery", "Caster"), ("Haste", "Speed"), ("Alacrity", "Speed"), ("the Infinite", "Attribute"),
        ("Seeking", "Critical"), ("Opulence", "Rarity"), ("Command", "Ally"),
    };
    private static readonly string[] CorruptedNames =
        { "Essence of Hysteria", "Essence of Delirium", "Essence of Horror", "Essence of Insanity" };
    private static readonly string[] SpecialNames = { "Essence of the Abyss", "Essence of the Breach", "Essence of the Sanguar", "Bloodbound Essence" };

    public static readonly EssenceDef[] All = Build();
    public static readonly int[] Corrupted = All.Where(e => e.Kind == EssenceKind.Corrupted).Select(e => e.Index).ToArray();
    private static readonly Dictionary<string, EssenceDef> ByName =
        All.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);

    public static EssenceDef? Find(string name) => ByName.GetValueOrDefault(name);

    private static EssenceDef[] Build()
    {
        var list = new List<EssenceDef>();
        for (int f = 0; f < Families.Length; f++)
            for (int t = 0; t < 4; t++)
                list.Add(new(list.Count, $"{TierPrefix[t]}Essence of {Families[f].Name}", EssenceKind.Regular, f, t));
        foreach (var n in CorruptedNames) list.Add(new(list.Count, n, EssenceKind.Corrupted, -1, -1));
        foreach (var n in SpecialNames) list.Add(new(list.Count, n, EssenceKind.Special, -1, -1));
        return list.ToArray();
    }
}

/// <summary>Relative weights of one corruption's outcomes. They do not have to add up to 100.</summary>
public sealed record OutcomeWeights(double Upgrade, double Add, double Reroll, double Nothing, double Release)
{
    public double Total => Upgrade + Add + Reroll + Nothing + Release;
    public double UpgradeShare => Total > 0 ? Upgrade / Total : 0;

    /// <summary>The same odds when a corruption always changes the essences. Either the released and unchanged share goes
    /// to add and reroll in equal parts and upgrades stay as rare as before, or all three grow in proportion.</summary>
    public OutcomeWeights AlwaysChanges(bool upgradeStays)
    {
        double half = upgradeStays ? (Nothing + Release) / 2 : 0;
        return this with { Add = Add + half, Reroll = Reroll + half, Nothing = 0, Release = 0 };
    }
}

public sealed record SimInput(
    int[] Essences, double[] Prices, double[] FamilyWeights, OutcomeWeights Weights,
    int Corruptions, double ExtraCorruptionChance, double DuplicateChance, double ExtraUpgradeChance, double Cost)
{
    // ExtraUpgradeChance: an upgrade raises one random essence, and each other one too with this chance.
    /// <summary>Exalted Orbs used before the corruption; each adds one essence.</summary>
    public int Exalts { get; init; }
    /// <summary>Chance that an added essence is Perfect instead of Greater.</summary>
    public double PerfectChance { get; init; }
    /// <summary>Profit without the Vaal Orb: what the break-even share is measured against.</summary>
    public double Baseline { get; init; }
}

public sealed record SimResult(
    double Current, double Expected, double Profit, double ProfitChance, double LoseChance,
    double AverageWin, double AverageLoss, double UpgradeChance, double UpgradeShare, double? BreakEvenShare);

public enum Plan { Corrupt, Exalt, ExaltThenCorrupt }

public sealed record PlanResult(Plan Plan, double Cost, SimResult Result);

public enum RiskMode { ExpectedValue, ProfitChance, LimitLoss }

/// <summary>When a plan is worth the orbs. The chance and loss limits only apply to plans that use a Vaal Orb.</summary>
public sealed record RiskRules(RiskMode Mode, double MinProfit, double MinProfitChance, double MaxAverageLoss)
{
    /// <summary>The best plan that passes, or the best one overall with the reason why it does not.</summary>
    public (PlanResult Plan, string? Reason) Pick(PlanResult[] plans)
    {
        foreach (var p in plans) if (Reject(p) == null) return (p, null);
        return (plans[0], Reject(plans[0]));
    }

    private string? Reject(PlanResult p)
    {
        if (p.Result.Profit <= MinProfit) return "expected profit too low";
        if (p.Plan == Plan.Exalt) return null;
        if (Mode == RiskMode.ProfitChance && p.Result.ProfitChance < MinProfitChance) return "chance to profit too low";
        if (Mode == RiskMode.LimitLoss && -p.Result.AverageLoss > MaxAverageLoss) return "average loss too high";
        return null;
    }
}

public static class Simulator
{
    /// <summary>Every available plan, best expected profit first. <paramref name="corrupt"/> describes one Vaal Orb on the
    /// monster as it is now.</summary>
    public static PlanResult[] Compare(SimInput corrupt, int exalts, double exaltCost)
    {
        var plans = new List<PlanResult> { new(Plan.Corrupt, corrupt.Cost, Evaluate(corrupt)) };
        if (exalts > 0)
        {
            double cost = exalts * exaltCost;
            var only = Run(corrupt with { Corruptions = 0, ExtraCorruptionChance = 0, DuplicateChance = 0, Exalts = exalts, Cost = cost }, Runs);
            var both = corrupt with { Exalts = exalts, Cost = corrupt.Cost + cost, Baseline = only.Profit };
            plans.Add(new(Plan.Exalt, cost, only));
            plans.Add(new(Plan.ExaltThenCorrupt, both.Cost, Evaluate(both)));
        }
        return plans.OrderByDescending(p => p.Result.Profit).ToArray();
    }

    private const int Runs = 20000, SearchRuns = 10000, Seed = 7919;

    public static SimResult Evaluate(SimInput input)
    {
        var r = Run(input, Runs);
        return r with { UpgradeShare = input.Weights.UpgradeShare, BreakEvenShare = BreakEven(input) };
    }

    /// <summary>Upgrade share per corruption at which the Vaal Orb pays for itself. 0 = it does without upgrades,
    /// null = it does not even when almost every corruption upgrades.</summary>
    private static double? BreakEven(SimInput input)
    {
        double rest = input.Weights.Total - input.Weights.Upgrade;
        if (rest <= 0) return null;
        double Profit(double share) =>
            Run(input with { Weights = input.Weights with { Upgrade = share / (1 - share) * rest } }, SearchRuns).Profit - input.Baseline;
        if (Profit(0) >= 0) return 0;
        double lo = 0, hi = 0.99;
        if (Profit(hi) < 0) return null;
        for (int i = 0; i < 9; i++)
        {
            double mid = (lo + hi) / 2;
            if (Profit(mid) >= 0) hi = mid; else lo = mid;
        }
        return (lo + hi) / 2;
    }

    private static SimResult Run(SimInput input, int runs)
    {
        double current = input.Essences.Sum(i => input.Prices[i]);
        double sum = 0, win = 0, loss = 0;
        int wins = 0, losses = 0, upgrades = 0;
        var rng = new Random(Seed);
        var held = new List<int>(16);
        for (int n = 0; n < runs; n++)
        {
            held.Clear();
            held.AddRange(input.Essences);
            for (int x = 0; x < input.Exalts; x++) Add(held, input, rng);
            bool upgraded = false;
            int steps = input.Corruptions + (rng.NextDouble() < input.ExtraCorruptionChance ? 1 : 0);
            for (int s = 0; s < steps; s++)
                if (!Corrupt(held, input, rng, ref upgraded)) break;

            double value = 0;
            foreach (int i in held) value += input.Prices[i];
            if (rng.NextDouble() < input.DuplicateChance) value *= 2;
            sum += value;
            if (upgraded) upgrades++;
            double profit = value - current - input.Cost;
            if (profit > 0) { wins++; win += profit; } else { losses++; loss += profit; }
        }
        double expected = sum / runs;
        return new(current, expected, expected - current - input.Cost, (double)wins / runs, (double)losses / runs,
            wins > 0 ? win / wins : 0, losses > 0 ? loss / losses : 0, (double)upgrades / runs, 0, null);
    }

    // Returns false when the monster was released: nothing is left to corrupt a second time.
    private static bool Corrupt(List<int> held, SimInput input, Random rng, ref bool upgraded)
    {
        var w = input.Weights;
        double roll = rng.NextDouble() * w.Total;
        if ((roll -= w.Upgrade) < 0) { upgraded |= Upgrade(held, input.ExtraUpgradeChance, rng); return true; }
        if ((roll -= w.Add) < 0) { Add(held, input, rng); return true; }
        if ((roll -= w.Reroll) < 0) { Reroll(held, input.FamilyWeights, rng); return true; }
        return (roll -= w.Nothing) < 0;
    }

    private static bool Upgrade(List<int> held, double others, Random rng)
    {
        int regular = 0;
        foreach (int i in held) if (Catalog.All[i].Kind == EssenceKind.Regular) regular++;
        if (regular == 0) return false;
        int pick = rng.Next(regular);
        for (int k = 0; k < held.Count; k++)
        {
            var e = Catalog.All[held[k]];
            if (e.Kind != EssenceKind.Regular) continue;
            if (pick == 0 || others > 0 && rng.NextDouble() < others)
                held[k] = e.Tier < Catalog.Perfect ? e.Index + 1 : Catalog.Corrupted[rng.Next(Catalog.Corrupted.Length)];
            pick--;
        }
        return true;
    }

    // Seen in game: an Exalted Orb added a Perfect essence to three Greater ones, so from Greater up the tier is rolled.
    // None of 16 logged additions repeated a type already on the monster.
    // Below that (low level areas) the new essence takes the tier of a random one already on the monster.
    private static void Add(List<int> held, SimInput input, Random rng)
    {
        int tier = Catalog.Greater, seen = 0;
        ulong used = 0;
        foreach (int i in held)
        {
            var e = Catalog.All[i];
            if (e.Kind != EssenceKind.Regular) continue;
            used |= 1UL << e.Family;
            if (rng.Next(++seen) == 0) tier = e.Tier;
        }
        if (tier >= Catalog.Greater) tier = rng.NextDouble() < input.PerfectChance ? Catalog.Perfect : Catalog.Greater;
        if (PickFamily(input.FamilyWeights, used, rng) is var f and >= 0) held.Add(f * 4 + tier);
    }

    // Seen in game: a reroll left a Greater and a Perfect Essence of Sorcery together, so each type is drawn on its own.
    // Corrupted and special essences count as Perfect here, as in zyeesi's EssenceHelper.
    private static void Reroll(List<int> held, double[] weights, Random rng)
    {
        for (int k = 0; k < held.Count; k++)
        {
            var e = Catalog.All[held[k]];
            if (PickFamily(weights, 0, rng) is var f and >= 0) held[k] = f * 4 + (e.Kind == EssenceKind.Regular ? e.Tier : Catalog.Perfect);
        }
    }

    private static int PickFamily(double[] weights, ulong used, Random rng)
    {
        double total = 0;
        for (int f = 0; f < weights.Length; f++) if ((used >> f & 1) == 0) total += weights[f];
        double roll = rng.NextDouble() * total;
        for (int f = 0; f < weights.Length; f++)
            if ((used >> f & 1) == 0 && (roll -= weights[f]) < 0) return f;
        return -1;
    }
}
