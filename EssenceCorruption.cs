using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ExileCore2;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.PoEMemory.Models;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Nodes;
using Newtonsoft.Json;

namespace EssenceCorruption;

/// <summary>Prices the essences on an imprisoned monster and estimates whether a Vaal Orb on it pays off.</summary>
public class EssenceCorruption : BaseSettingsPlugin<EssenceCorruptionSettings>
{
    private const string MonolithPath = "Metadata/MiscellaneousObjects/Monolith";
    private const string VaalOrb = "Vaal Orb", VaalOrbPath = "Metadata/Items/Currency/CurrencyCorrupt";
    private const double ExaltCost = 1; // Ninja Price values are in Exalted Orbs
    private const int LatticesMinLevel = 75, PatternsMinLevel = 70;

    private static readonly Regex Markup = new("<<.*?>>", RegexOptions.Compiled);
    private static readonly Regex Hidden = new(@"(\d+) other Essence", RegexOptions.Compiled);

    private static readonly Dictionary<string, (GameStat Stat, bool Patterns)> GroupStats = new()
    {
        ["Life"] = (GameStat.MapEssenceLifeChancePct, false),
        ["Mana"] = (GameStat.MapEssenceManaChancePct, false),
        ["Defences"] = (GameStat.MapEssenceArmourEvasionEnergyShieldChancePct, false),
        ["Physical"] = (GameStat.MapEssencePhysicalChancePct, false),
        ["Fire"] = (GameStat.MapEssenceFireChancePct, false),
        ["Cold"] = (GameStat.MapEssenceColdChancePct, false),
        ["Lightning"] = (GameStat.MapEssenceLightningChancePct, false),
        ["Chaos"] = (GameStat.MapEssenceChaosChancePct, false),
        ["Attack"] = (GameStat.MapEssenceAttackChancePct, true),
        ["Caster"] = (GameStat.MapEssenceCasterChancePct, true),
        ["Speed"] = (GameStat.MapEssenceSpeedChancePct, true),
        ["Attribute"] = (GameStat.MapEssenceAttributeChancePct, true),
        ["Critical"] = (GameStat.MapEssenceCriticalChancePct, true),
        ["Rarity"] = (GameStat.MapEssenceRarityChancePct, true),
        ["Ally"] = (GameStat.MapEssenceAllyChancePct, true),
    };

    private sealed class Monolith
    {
        public uint Id;
        public Entity Entity = null!;
        public Element Label = null!;
        // Offsets are from the label's top left corner to the right end of the row, vertically centered.
        public List<(Vector2 Offset, EssenceDef Essence)> Rows = new();
        public Vector2 HiddenOffset;
        public int HiddenCount;
        public bool Corrupted;
        public int Exalted;
        public string Key = "";
        public volatile PlanResult[]? Plans;
    }

    private readonly SettingsMenu _menu = new();
    private readonly Dictionary<uint, Monolith> _monoliths = new();
    private readonly OutcomeTracker _tracker = new();
    private readonly Dictionary<uint, (Entity Entity, long Seen)> _known = new();
    private int? _vaalOrbs;

    private Func<BaseItemType, double>? _ninja;
    private BaseItemType?[]? _bases;
    private BaseItemType? _vaalBase;
    private double[] _prices = new double[Catalog.All.Length];
    private double _vaalCost;
    private string _priceNote = "waiting for Ninja Price";

    private double[] _familyWeights = Enumerable.Repeat(1.0, Catalog.Families.Length).ToArray();
    private string _lattices = AtlasSettings.None;
    private double _extraChance;
    private int _exaltLimit;
    private double _perfectChance;
    private string _atlasNote = "not read yet";
    private string _fault = "";
    private int _logged;
    private long _nextScan, _nextOrbCount, _nextPrices, _nextAtlas;

    public override bool Initialise()
    {
        _menu.Tab("Status", DrawStatus);
        return true;
    }

    public override void DrawSettings() => _menu.Draw(Settings);

    public override void AreaChange(AreaInstance area)
    {
        _monoliths.Clear();
        _tracker.Clear();
        _known.Clear();
        _nextAtlas = 0;
    }

    public override void Tick()
    {
        if (!GameController.InGame) return;
        long now = Environment.TickCount64;
        try
        {
            if (now >= _nextPrices) _nextPrices = now + (RefreshPrices() ? 30000 : 3000);
            if (now >= _nextAtlas) { _nextAtlas = now + 2000; RefreshAtlas(); }
            if (now < _nextScan) return;
            _nextScan = now + 50;
            Scan();
            TrackOutcomes(now);
            _fault = "";
        }
        catch (Exception e) { _fault = e.GetType().Name + ": " + e.Message; }
    }

    // ---- data ----

    private bool RefreshPrices()
    {
        _ninja ??= GameController.PluginBridge.GetMethod<Func<BaseItemType, double>>("NinjaPrice.GetBaseItemTypeValue");
        if (_ninja == null) { _priceNote = "Ninja Price plugin is not loaded"; return false; }
        if (_bases == null)
        {
            var byName = new Dictionary<string, BaseItemType>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in GameController.Files.BaseItemTypes.Contents.Values)
                if (!string.IsNullOrEmpty(b?.BaseName)) byName.TryAdd(b.BaseName, b);
            if (byName.Count == 0) { _priceNote = "game item list is not loaded yet"; return false; }
            _bases = Catalog.All.Select(e => byName.GetValueOrDefault(e.Name)).ToArray();
            _vaalBase = byName.GetValueOrDefault(VaalOrb);
        }
        _prices = _bases.Select(b => b == null ? 0 : _ninja(b)).ToArray();
        _vaalCost = _vaalBase == null ? 0 : _ninja(_vaalBase);
        int priced = _prices.Count(p => p > 0);
        _priceNote = $"{priced}/{_prices.Length} essences priced, Vaal Orb {Num(_vaalCost)} ex";
        return priced > 0 && _vaalCost > 0;
    }

    private void RefreshAtlas()
    {
        var manual = Settings.Atlas;
        if (!manual.AutoRead.Value)
        {
            _lattices = manual.Lattices.Value ?? AtlasSettings.None;
            _extraChance = manual.ExtraCorruption.Value / 100.0;
            _exaltLimit = manual.ExaltLimit.Value;
            _perfectChance = manual.PerfectChance.Value / 100.0;
            string? dowsing = AtlasSettings.DowsingOptions.FirstOrDefault(o => o.Option == manual.Dowsing.Value).Group;
            string? patterns = AtlasSettings.PatternsOptions.FirstOrDefault(o => o.Option == manual.Patterns.Value).Group;
            _familyWeights = Catalog.Families.Select(f => f.Group == dowsing || f.Group == patterns ? 2.5 : 1.0).ToArray();
            _atlasNote = "manual values from the Atlas tree tab";
            return;
        }
        var stats = GameController.IngameState.ServerData.AtlasStats;
        if (stats == null || stats.Count == 0) { _atlasNote = "atlas stats are not available"; return; }
        int Get(GameStat s) => stats.TryGetValue(s, out int v) ? v : 0;
        int level = GameController.Area.CurrentArea?.RealLevel ?? 0;

        _extraChance = Math.Clamp(Get(GameStat.MapEssencePctChanceDoubleCorrupted) / 100.0, 0, 1);
        _exaltLimit = Get(GameStat.MapExaltsCanBeAppliedToEssencesLimit);
        // The game calls Perfect "greater" internally: a monolith's has_greater state is only set with a Perfect essence.
        int perfect = Math.Clamp(Get(GameStat.MapEssenceGreaterEssencePct), 0, 100);
        _perfectChance = perfect / 100.0;
        if (manual.PerfectChance.Value != perfect) manual.PerfectChance.Value = perfect;
        string detected =
            Get(GameStat.MapEssenceCorruptionCannotReleaseMonsters) > 0 ? AtlasSettings.A :
            Get(GameStat.MapEssenceDuplicateMonsterIfCorruptedChancePct) > 0 ? AtlasSettings.B :
            Get(GameStat.MapEssenceAdditionalDoubleCorrupt) > 0 ? AtlasSettings.C :
            Get(GameStat.MapEssenceImmediateKillCorruptedRare) > 0 ? AtlasSettings.D : AtlasSettings.None;
        _lattices = level >= LatticesMinLevel ? detected : AtlasSettings.None;

        _familyWeights = Catalog.Families.Select(f =>
        {
            var (stat, patterns) = GroupStats[f.Group];
            return 1 + (patterns && level < PatternsMinLevel ? 0 : Get(stat)) / 100.0;
        }).ToArray();
        // Show what was read in the settings; turning auto-read off then starts from the real tree.
        string Picked((string Option, string Group)[] options) =>
            options.FirstOrDefault(o => Get(GroupStats[o.Group].Stat) > 0).Option ?? AtlasSettings.None;
        Show(manual.Lattices, detected);
        Show(manual.Dowsing, Picked(AtlasSettings.DowsingOptions));
        Show(manual.Patterns, Picked(AtlasSettings.PatternsOptions));
        int extra = Get(GameStat.MapEssencePctChanceDoubleCorrupted);
        if (manual.ExtraCorruption.Value != extra) manual.ExtraCorruption.Value = extra;
        if (manual.ExaltLimit.Value != _exaltLimit) manual.ExaltLimit.Value = _exaltLimit;

        var boosted = Catalog.Families.Where((_, i) => _familyWeights[i] > 1).Select(f => f.Name);
        _atlasNote = $"read from the game: Corrupted Lattices {detected}" + (_lattices != detected ? $" (inactive below area level {LatticesMinLevel})" : "")
            + $", extra corruption {Pct(_extraChance)}, Exalted Orbs per monster: {_exaltLimit}, boosted types: {string.Join(", ", boosted.DefaultIfEmpty("none"))}";
    }

    private static void Show(ListNode node, string value)
    {
        if (node.Value != value) node.Value = value;
    }

    private void Scan()
    {
        var seen = new HashSet<uint>();
        foreach (var label in GameController.IngameState.IngameUi.ItemsOnGroundLabelsVisible)
        {
            var entity = label?.ItemOnGround;
            if (entity?.Path == null || !entity.Path.StartsWith(MonolithPath, StringComparison.Ordinal)) continue;
            var root = label!.Label;
            if (root == null) continue;

            var origin = root.GetClientRect().TopLeft;
            Vector2 Offset(Element row) { var r = row.GetClientRect(); return new Vector2(r.Right, r.Center.Y) - origin; }
            var rows = new List<(Vector2, EssenceDef)>();
            var hiddenOffset = Vector2.Zero;
            int hidden = 0;
            foreach (var section in root.Children)
                foreach (var row in section.Children)
                {
                    var text = row.Text;
                    if (string.IsNullOrEmpty(text) || !row.IsVisibleLocal) continue;
                    if (Catalog.Find(Markup.Replace(text, "").Trim()) is { } essence) rows.Add((Offset(row), essence));
                    else if (Hidden.Match(text) is { Success: true } m) { hiddenOffset = Offset(row); hidden = int.Parse(m.Groups[1].Value); }
                }
            if (rows.Count == 0) continue;

            seen.Add(entity.Id);
            if (!_monoliths.TryGetValue(entity.Id, out var mono)) _monoliths[entity.Id] = mono = new Monolith { Id = entity.Id };
            mono.Entity = entity;
            mono.Label = root;
            mono.Rows = rows;
            mono.HiddenOffset = hiddenOffset;
            mono.HiddenCount = hidden;
            mono.Corrupted = State(entity, "is_corrupted") > 0;
            mono.Exalted = (int)State(entity, "exalted_count");
            Evaluate(mono);
        }
        foreach (var id in _monoliths.Keys.Where(k => !seen.Contains(k)).ToList()) _monoliths.Remove(id);
    }

    private static long State(Entity entity, string name) =>
        entity.GetComponent<StateMachine>()?.States?.FirstOrDefault(s => s.Name == name)?.Value ?? 0;

    private void Evaluate(Monolith mono)
    {
        if (mono.Corrupted) { mono.Plans = null; mono.Key = ""; return; }
        if (_vaalCost <= 0 || _prices.All(p => p <= 0)) return;

        var weights = Settings.Odds.Current();
        if (_lattices == AtlasSettings.A) weights = weights with { Nothing = 0, Release = 0 };
        if (weights.Total <= 0) { mono.Plans = null; mono.Key = ""; return; }

        var input = new SimInput(
            mono.Rows.Select(r => r.Essence.Index).ToArray(), _prices, _familyWeights, weights,
            _lattices == AtlasSettings.C ? 2 : 1, _extraChance,
            _lattices == AtlasSettings.B ? 0.25 : 0, Settings.Odds.UpgradeAll.Value, _vaalCost) { PerfectChance = _perfectChance };
        int exalts = Math.Max(0, _exaltLimit - mono.Exalted);
        string key = string.Join(";", exalts, string.Join(",", input.Essences), string.Join(",", _prices), string.Join(",", _familyWeights),
            weights, input.Corruptions, _extraChance, input.DuplicateChance, input.UpgradeAll, _vaalCost, _perfectChance);
        if (key == mono.Key) return;
        mono.Key = key;
        // Off the game thread: a full evaluation is a few hundred thousand simulated corruptions.
        Task.Run(() =>
        {
            var plans = Simulator.Compare(input, exalts, ExaltCost);
            if (mono.Key == key) mono.Plans = plans;
        });
    }

    // ---- outcome log ----

    private void TrackOutcomes(long now)
    {
        if (!Settings.Odds.LogOutcomes.Value) { _tracker.Clear(); _known.Clear(); return; }
        foreach (var mono in _monoliths.Values) _known[mono.Id] = (mono.Entity, now);
        if (_known.Count == 0) return;
        if (now >= _nextOrbCount) { _nextOrbCount = now + 200; _vaalOrbs = CountVaalOrbs(); }

        var sightings = new List<Sighting>();
        foreach (var (id, known) in _known.ToList())
        {
            _monoliths.TryGetValue(id, out var mono);
            if (mono == null && now - known.Seen > 15000) { _known.Remove(id); continue; }
            var e = known.Entity;
            if (!e.IsValid) continue;
            var grid = e.GridPos;
            sightings.Add(new(((int)grid.X, (int)grid.Y), mono == null ? null : Names(mono),
                mono?.Corrupted ?? State(e, "is_corrupted") > 0, e.IsOpened, mono?.Exalted ?? 0, e.DistancePlayer));
        }
        foreach (var o in _tracker.Update(now, sightings, _vaalOrbs)) Log(o);
    }

    private int? CountVaalOrbs()
    {
        var items = GameController.IngameState.ServerData.PlayerInventories?.FirstOrDefault()?.Inventory?.InventorySlotItems;
        return items?.Where(i => i?.Item?.Path == VaalOrbPath).Sum(i => i.Item.GetComponent<Stack>()?.Size ?? 0);
    }

    private void Log(Outcome o)
    {
        Directory.CreateDirectory(ConfigDirectory);
        File.AppendAllText(Path.Join(ConfigDirectory, "outcomes.jsonl"), JsonConvert.SerializeObject(new
        {
            time = DateTime.Now, orb = o.Orb, before = o.Before, after = o.After, gone = o.Gone, seenMs = o.SeenMs,
            lattices = _lattices, extraChance = _extraChance,
        }) + Environment.NewLine);
        _logged++;
    }

    private static string[] Names(Monolith m)
    {
        var names = m.Rows.Select(r => r.Essence.Name);
        return (m.HiddenCount > 0 ? names.Append($"+{m.HiddenCount} hidden") : names).ToArray();
    }

    // ---- drawing ----

    public override void Render()
    {
        if (!GameController.InGame || _monoliths.Count == 0) return;
        var ui = GameController.IngameState.IngameUi;
        if (ui.FullscreenPanels.Any(p => p.IsVisible) || ui.LargePanels.Any(p => p.IsVisible)) return;
        var window = GameController.Window.GetWindowRectangleTimeCache;
        using var scale = Graphics.SetTextScale(Settings.Overlay.TextScale.Value);
        foreach (var mono in _monoliths.Values)
        {
            var rect = mono.Label.GetClientRect();
            if (rect.Width <= 0 || rect.Right < 0 || rect.Bottom < 0 || rect.Left > window.Width || rect.Top > window.Height) continue;
            // One anchor on a whole pixel for everything: rounding each text on its own makes them shake against each other.
            var origin = new Vector2(MathF.Round(rect.Left), MathF.Round(rect.Top));
            if (Settings.Overlay.ShowPrices.Value) DrawPrices(mono, origin);
            if (Settings.Overlay.ShowPanel.Value) DrawPanel(mono, origin.X + MathF.Round(rect.Width / 2), origin.Y, window.Width);
        }
    }

    private void DrawPrices(Monolith mono, Vector2 origin)
    {
        foreach (var (offset, essence) in mono.Rows)
        {
            double price = _prices[essence.Index];
            string text = price > 0 ? Num(price) : "?";
            if (!mono.Corrupted && essence.Kind == EssenceKind.Regular && essence.Tier < Catalog.Perfect && _prices[essence.Index + 1] > 0)
                text += " -> " + Num(_prices[essence.Index + 1]);
            DrawBeside(origin + offset, text);
        }
        if (mono.HiddenCount > 0) DrawBeside(origin + mono.HiddenOffset, "?");
    }

    private void DrawBeside(Vector2 at, string text)
    {
        var size = Graphics.MeasureText(text);
        Graphics.DrawTextWithBackground(text, Rounded(at.X + 8, at.Y - size.Y / 2), Settings.Overlay.Text.Value, Settings.Overlay.Background.Value);
    }

    private void DrawPanel(Monolith mono, float centerX, float labelTop, float windowWidth)
    {
        Color text = Settings.Overlay.Text.Value, good = Settings.Overlay.Good.Value, bad = Settings.Overlay.Bad.Value;
        Color Sign(double v) => v >= 0 ? good : bad;
        var left = new List<(string Label, string Value, Color Color)>();
        var right = new List<(string Label, string Value, Color Color)>();
        string verdict;
        Color verdictColor;

        double current = mono.Rows.Sum(r => _prices[r.Essence.Index]);
        left.Add(("Current value", Num(current) + " ex", text));
        if (mono.Corrupted) { verdict = "ALREADY CORRUPTED"; verdictColor = text; }
        else if (mono.Plans is not { Length: > 0 } plans)
        {
            verdict = _vaalCost <= 0 ? "NO PRICES" : "CALCULATING";
            verdictColor = text;
        }
        else
        {
            var best = plans[0];
            bool worth = best.Result.Profit > Settings.Overlay.MinProfit.Value;
            // The upper rows always describe the best plan, also when even that one is not worth the orbs.
            var r = best.Result;
            left.Add(("Orb cost", Num(best.Cost) + " ex", text));
            left.Add(("Chance to profit", Pct(r.ProfitChance), good));
            left.Add(("Average win", Signed(r.AverageWin), good));
            right.Add(("Expected value", Num(r.Expected) + " ex", text));
            right.Add(("Expected profit", Signed(r.Profit), Sign(r.Profit)));
            right.Add(("Chance to lose", Pct(r.LoseChance), bad));
            right.Add(("Average loss", Signed(r.AverageLoss), bad));
            if (best.Plan != Plan.Exalt)
            {
                left.Add(("Chance to upgrade", Pct(r.UpgradeChance), text));
                left.Add(("Extra corruption", Pct(_extraChance), text));
                right.Add(("Upgrade odds used", $"{Pct(r.UpgradeShare)}, break-even {(r.BreakEvenShare is { } b ? Pct(b) : "never")}", text));
                right.Add(("Corrupted Lattices", _lattices, text));
            }
            if (plans.Length > 1)
            {
                double Of(Plan p) => plans.First(x => x.Plan == p).Result.Profit;
                (string, string, Color) Row(string name, Plan p) => (name, Signed(Of(p)), p == best.Plan ? good : text);
                left.Add(Row("Exalt + Vaal", Plan.ExaltThenCorrupt));
                right.Add(Row("Vaal only", Plan.Corrupt));
                right.Add(Row("Exalt only", Plan.Exalt));
            }
            verdict = !worth ? "LEAVE AS IS" : best.Plan switch
            {
                Plan.ExaltThenCorrupt => "1. EXALT   2. CORRUPT",
                Plan.Exalt => "EXALT, DO NOT CORRUPT",
                _ => "CORRUPT",
            };
            verdictColor = worth ? good : bad;
        }
        if (mono.HiddenCount > 0) verdict += $"  (+{mono.HiddenCount} hidden, not counted)";

        float line = Graphics.MeasureText("Ag").Y + 2, gap = line * 0.6f, pad = line * 0.5f;
        float W(IEnumerable<string> s) => s.Select(x => Graphics.MeasureText(x).X).DefaultIfEmpty(0).Max();
        float l1 = W(left.Select(x => x.Label)) + gap, l2 = W(left.Select(x => x.Value));
        float r1 = right.Count > 0 ? W(right.Select(x => x.Label)) + gap : 0, r2 = W(right.Select(x => x.Value));
        float middle = right.Count > 0 ? gap * 2 : 0;
        float width = Math.Max(l1 + l2 + middle + r1 + r2, Graphics.MeasureText(verdict).X) + pad * 2;
        int lines = Math.Max(left.Count, right.Count);
        float height = line * (lines + 1) + pad * 2.5f;
        // Above the label; at the top edge of the screen it slides over the label's title instead.
        var corner = Rounded(Math.Clamp(centerX - width / 2, 0, Math.Max(0, windowWidth - width)), Math.Max(0, labelTop - height - 4));
        float x = corner.X, y = corner.Y;

        Graphics.DrawBox(new Vector2(x, y), new Vector2(x + width, y + height), Settings.Overlay.Background.Value, 3);
        for (int i = 0; i < lines; i++)
        {
            float ty = y + pad + i * line;
            if (i < left.Count) DrawCell(left[i], x + pad, l1, ty);
            if (i < right.Count) DrawCell(right[i], x + pad + l1 + l2 + middle, r1, ty);
        }
        float vy = y + pad * 1.5f + lines * line;
        Graphics.DrawLine(new Vector2(x + pad, vy - pad * 0.25f), new Vector2(x + width - pad, vy - pad * 0.25f), 1, Color.FromArgb(120, text));
        Graphics.DrawText(verdict, new Vector2(x + (width - Graphics.MeasureText(verdict).X) / 2, vy), verdictColor);

        void DrawCell((string Label, string Value, Color Color) cell, float cx, float labelWidth, float cy)
        {
            Graphics.DrawText(cell.Label, new Vector2(cx, cy), Color.FromArgb(200, text));
            Graphics.DrawText(cell.Value, new Vector2(cx + labelWidth, cy), cell.Color);
        }
    }

    private static Vector2 Rounded(float x, float y) => new(MathF.Round(x), MathF.Round(y));

    private void DrawStatus()
    {
        ImGui.TextWrapped("Prices: " + _priceNote);
        ImGui.TextWrapped("Atlas: " + _atlasNote);
        ImGui.TextWrapped($"Imprisoned monsters on screen: {_monoliths.Count}");
        ImGui.TextWrapped($"Orbs logged this session: {_logged} (outcomes.jsonl in {ConfigDirectory}). Vaal Orbs in inventory: {_vaalOrbs?.ToString() ?? "not read"}");
        if (_fault != "") ImGui.TextColored(new Vector4(1f, 0.4f, 0.3f, 1f), "Last error: " + _fault);
        ImGui.Separator();
        ImGui.TextWrapped("Model: an upgrade raises Lesser > normal > Greater > Perfect > a random Hysteria, Delirium, Horror or Insanity. "
            + "An Exalted Orb adds one essence and only works before the corruption. A reroll keeps each essence's tier. A released monster still drops its essences but cannot be corrupted again. "
            + "Abyss and Breach essences are never changed. Outcome odds are estimates, not game data.");
    }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string Num(double v) => v >= 100 ? v.ToString("0", Inv) : v.ToString("0.##", Inv);
    private static string Signed(double v) => (v >= 0 ? "+" : "") + v.ToString("0.##", Inv) + " ex";
    private static string Pct(double v) => (v * 100).ToString("0.#", Inv) + "%";
}
