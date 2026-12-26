using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;

namespace EssenceCorruption;

public class EssenceCorruptionSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new(true);

    [Submenu]
    [Menu("Overlay", "What is drawn on the essence label")]
    public OverlaySettings Overlay { get; set; } = new();

    [Submenu]
    [Menu("Outcome odds", "The game does not publish these. Both presets are community estimates, so check the break-even row on the panel.")]
    public OddsSettings Odds { get; set; } = new();

    [Submenu]
    [Menu("Atlas tree", "Bonuses that change how a corruption works")]
    public AtlasSettings Atlas { get; set; } = new();
}

[Submenu]
public class OverlaySettings
{
    [Menu("Show analysis panel", "Expected value and the verdict: exalt, corrupt, both or neither, above the label")]
    public ToggleNode ShowPanel { get; set; } = new(true);

    [Menu("Show essence prices", "Price next to each essence, and its price one tier higher")]
    public ToggleNode ShowPrices { get; set; } = new(true);

    [Menu("Text scale")]
    public RangeNode<float> TextScale { get; set; } = new(1.3f, 0.7f, 3f);

    [Menu("Minimum expected profit", "The verdict is CORRUPT only or EXALT only above this expected profit, orb cost included")]
    [MenuUnit("ex")]
    public RangeNode<float> MinProfit { get; set; } = new(0f, 0f, 100f);

    [Menu("Good color")] public ColorNode Good { get; set; } = new(Color.FromArgb(255, 60, 230, 90));
    [Menu("Bad color")] public ColorNode Bad { get; set; } = new(Color.FromArgb(255, 240, 80, 80));
    [Menu("Text color")] public ColorNode Text { get; set; } = new(Color.FromArgb(255, 225, 225, 225));
    [Menu("Background color")] public ColorNode Background { get; set; } = new(Color.FromArgb(225, 8, 8, 8));
}

[Submenu]
public class OddsSettings
{
    public const string Reference = "Estimate (upgrade ~13%)";
    public const string Community = "Community table (upgrade 1%)";
    public const string Custom = "Custom";

    [Menu("Preset", "Custom uses the sliders below")]
    public ListNode Preset { get; set; } = new() { Values = new List<string> { Reference, Community, Custom }, Value = Reference };

    [Menu("Custom: upgrade")] public RangeNode<float> Upgrade { get; set; } = new(14.5f, 0f, 100f);
    [Menu("Custom: add an essence")] public RangeNode<float> Add { get; set; } = new(25f, 0f, 100f);
    [Menu("Custom: reroll essences")] public RangeNode<float> Reroll { get; set; } = new(35f, 0f, 100f);
    [Menu("Custom: no change")] public RangeNode<float> Nothing { get; set; } = new(4f, 0f, 100f);
    [Menu("Custom: release monster")] public RangeNode<float> Release { get; set; } = new(35f, 0f, 100f);

    [Menu("Upgrade affects every essence", "Off: an upgrade raises one random essence. On: it raises all of them.")]
    public ToggleNode UpgradeAll { get; set; } = new(false);

    [Menu("Log real outcomes", "Appends the essences before and after each corruption to outcomes.jsonl in the plugin config folder")]
    public ToggleNode LogOutcomes { get; set; } = new(true);

    public OutcomeWeights Current() => Preset.Value switch
    {
        Community => new(1, 25, 35, 4, 35),
        Custom => new(Upgrade.Value, Add.Value, Reroll.Value, Nothing.Value, Release.Value),
        _ => new(14.5, 25, 35, 4, 35),
    };
}

[Submenu]
public class AtlasSettings
{
    public const string None = "None";
    public const string A = "1: always changes";
    public const string B = "2: 25% duplicate";
    public const string C = "3: extra corruption";
    public const string D = "4: kills on release";

    // Option on the atlas node -> stat group in Catalog.Families.
    public static readonly (string Option, string Group)[] DowsingOptions =
    {
        ("1: Body", "Life"), ("2: Mind", "Mana"), ("3: Enhancement", "Defences"), ("4: Abrasion", "Physical"),
        ("5: Flames, Insulation", "Fire"), ("6: Ice, Thawing", "Cold"), ("7: Electricity, Grounding", "Lightning"), ("8: Ruin", "Chaos"),
    };
    public static readonly (string Option, string Group)[] PatternsOptions =
    {
        ("1: Battle", "Attack"), ("2: Sorcery", "Caster"), ("3: Haste, Alacrity", "Speed"), ("4: Infinite", "Attribute"),
        ("5: Seeking", "Critical"), ("6: Opulence", "Rarity"), ("7: Command", "Ally"),
    };

    [Menu("Read atlas tree automatically", "On: the fields below show what was read from the game, also while the atlas is closed, and your edits are overwritten. Off: set them by hand, for example to compare options without respeccing.")]
    public ToggleNode AutoRead { get; set; } = new(true);

    [Menu("Corrupted Lattices")]
    public ListNode Lattices { get; set; } = new() { Values = new List<string> { None, A, B, C, D }, Value = None };

    [Menu("Extra corruption chance")]
    [MenuUnit("%")]
    public RangeNode<int> ExtraCorruption { get; set; } = new(0, 0, 100);

    [Menu("Exalted Orbs per monster", "How many Exalted Orbs your atlas tree lets you use on one imprisoned monster")]
    public RangeNode<int> ExaltLimit { get; set; } = new(0, 0, 3);

    [Menu("Perfect essence chance", "Chance that an added essence is Perfect instead of Greater. Read from the atlas bonus to higher tier essences; treating it as the full chance is an assumption.")]
    [MenuUnit("%")]
    public RangeNode<int> PerfectChance { get; set; } = new(0, 0, 100);

    [Menu("Essence Dowsing", "150% increased chance for this essence type")]
    public ListNode Dowsing { get; set; } = Options(DowsingOptions);

    [Menu("Crystalline Patterns", "150% increased chance for this essence type")]
    public ListNode Patterns { get; set; } = Options(PatternsOptions);

    private static ListNode Options((string Option, string Group)[] options) =>
        new() { Values = options.Select(o => o.Option).Prepend(None).ToList(), Value = None };
}
