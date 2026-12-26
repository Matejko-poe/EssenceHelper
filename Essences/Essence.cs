using System;
using System.Collections.Generic;
using System.Linq;

namespace EssenceHelper;

public enum EssenceKind
{
    /// <summary>Has a tier ladder: Lesser, normal, Greater, Perfect.</summary>
    Regular,

    /// <summary>What upgrading a Perfect essence gives (Delirium, Horror, Hysteria, Insanity).</summary>
    Corrupted,

    /// <summary>Found only on special monoliths (the Abyss, the Breach, the Sanguar, Bloodbound Essence).</summary>
    Special,
}

/// <summary>
/// One essence. "Perfect Essence of Ice" is Name "Ice", Tier 4, TierName "Perfect". Corrupted and special essences have no
/// tier ladder and count as Perfect: a Reroll turns them into a Perfect essence and an Upgrade never picks them.
/// </summary>
public sealed record Essence(string Name, int Tier, EssenceKind Kind)
{
    public const string Prefix = "Essence of ";

    public const int Lesser = 1, Normal = 2, Greater = 3, Perfect = 4;
    public const int HighestTier = Perfect;

    private static readonly string[] TierNames = ["", "Lesser", "", "Greater", "Perfect"];

    public static readonly string[] CorruptedNames = ["Delirium", "Horror", "Hysteria", "Insanity"];
    public static readonly string[] SpecialNames = ["the Abyss", "the Breach", "the Sanguar"];

    /// <summary>Special essences not named "Essence of ...": Name is the whole base name.</summary>
    public static readonly string[] SpecialFullNames = ["Bloodbound Essence"];

    public static IEnumerable<Essence> AllCorrupted => CorruptedNames.Select(n => new Essence(n, Perfect, EssenceKind.Corrupted));

    public static Essence Regular(string name, int tier) => new(name, tier, EssenceKind.Regular);

    /// <summary>"Lesser", "Greater", "Perfect"; empty for the normal tier and for corrupted and special essences.</summary>
    public string TierName => IsRegular ? TierNameOf(Tier) : "";

    public static string TierNameOf(int tier) => tier >= 0 && tier < TierNames.Length ? TierNames[tier] : "";

    public bool IsRegular => Kind == EssenceKind.Regular;

    /// <summary>The item's base name, as the game and the price source spell it: "Perfect Essence of Ice".</summary>
    public string BaseName => SpecialFullNames.Contains(Name) ? Name : TierName.Length > 0 ? $"{TierName} {Prefix}{Name}" : Prefix + Name;

    /// <summary>"Perfect Ice", "Hysteria".</summary>
    public string ShortName => TierName.Length > 0 ? $"{TierName} {Name}" : Name;

    public Essence WithTier(int tier) => this with { Tier = tier };

    public override string ToString() => BaseName;

    public static bool TryParse(string baseName, out Essence essence)
    {
        essence = null;
        if (SpecialFullNames.Contains(baseName))
        {
            essence = new Essence(baseName, Perfect, EssenceKind.Special);
            return true;
        }

        var index = baseName?.IndexOf(Prefix, StringComparison.Ordinal) ?? -1;
        if (index < 0)
            return false;

        var tierName = baseName[..index].Trim();
        var name = baseName[(index + Prefix.Length)..].Trim();
        if (name.Length == 0)
            return false;

        if (CorruptedNames.Contains(name) || SpecialNames.Contains(name))
        {
            if (tierName.Length > 0)
                return false;
            essence = new Essence(name, Perfect, CorruptedNames.Contains(name) ? EssenceKind.Corrupted : EssenceKind.Special);
            return true;
        }

        var tier = tierName.Length == 0 ? Normal : Array.IndexOf(TierNames, tierName);
        if (tier < 0)
            return false;

        essence = Regular(name, tier);
        return true;
    }

    /// <summary>Every name parsed, or null if any is not an essence.</summary>
    public static Essence[] ParseAll(IEnumerable<string> baseNames)
    {
        var result = new List<Essence>();
        foreach (var name in baseNames)
        {
            if (!TryParse(name, out var essence))
                return null;
            result.Add(essence);
        }

        return result.ToArray();
    }
}
