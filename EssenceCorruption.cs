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
    private const string ExaltedOrbPath = "Metadata/Items/Currency/CurrencyAddModToRare";
    private const double ExaltCost = 1; // Ninja Price values are in Exalted Orbs
    private const int LatticesMinLevel = 75, PatternsMinLevel = 70, DesertBiome = 6, FaridunCityBiome = 8, DoryaniChance = 13;
    private const double BasePerfectChance = 0.2;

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
        /// <summary>All essences: from game memory, or only the label's rows while Unread is above 0.</summary>
        public EssenceDef[] Essences = Array.Empty<EssenceDef>();
        public EssenceDef[] Hidden = Array.Empty<EssenceDef>();
        public int Unread;
        public bool Corrupted;
        public int Exalted;
        public bool NoExaltOnYou;
        public uint MonsterId;
        public string Key = "";
        public volatile PlanResult[]? Plans;
    }

    private readonly SettingsMenu _menu = new();
    private readonly Dictionary<uint, Monolith> _monoliths = new();
    private readonly OutcomeTracker _tracker = new();
    private readonly Dictionary<uint, (Entity Entity, long Seen, (int, int) Key, uint MonsterId)> _known = new();
    private readonly HashSet<uint> _watchedMonsters = new();
    private readonly Dictionary<uint, EssenceDef[]> _carried = new();
    private readonly List<(string Name, EssenceDef[] Essences)> _released = new();
    private GameReads _reads = null!;
    private bool _memoryChecked;
    private int? _vaalOrbs, _exaltedOrbs;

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
        _reads = new GameReads(GameController);
        // A preset saved by an older version may not exist any more.
        if (!Settings.Odds.Preset.Values.Contains(Settings.Odds.Preset.Value)) Settings.Odds.Preset.Value = OddsSettings.Tested;
        _menu.Tab("Status", DrawStatus);
        GameController.PluginBridge.SaveMethod("EssenceCorruption.Report", (Func<string>)Report);
        return true;
    }

    public override void DrawSettings() => _menu.Draw(Settings);

    public override void AreaChange(AreaInstance area)
    {
        _monoliths.Clear();
        _tracker.Clear();
        _known.Clear();
        _watchedMonsters.Clear();
        _carried.Clear();
        _released.Clear();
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
            if (now >= _nextOrbCount && (_monoliths.Count > 0 || _known.Count > 0)) { _nextOrbCount = now + 200; CountOrbs(); }
            Scan();
            FindReleased();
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
            _extraChance = Math.Min(1, (manual.ExtraCorruption.Value + (manual.Doryani.Value ? DoryaniChance : 0)) / 100.0);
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
        var masters = _reads.MasterStats();
        int Get(GameStat s) => (stats.TryGetValue(s, out int v) ? v : 0) + (masters?.GetValueOrDefault(s) ?? 0);
        int level = GameController.Area.CurrentArea?.RealLevel ?? 0;

        int doryani = masters?.GetValueOrDefault(GameStat.MapEssencePctChanceDoubleCorrupted) ?? (manual.Doryani.Value ? DoryaniChance : 0);
        if (masters != null && manual.Doryani.Value != doryani > 0) manual.Doryani.Value = doryani > 0;
        int extra = stats.TryGetValue(GameStat.MapEssencePctChanceDoubleCorrupted, out int e) ? e : 0;
        if (manual.ExtraCorruption.Value != extra) manual.ExtraCorruption.Value = extra;
        _extraChance = Math.Clamp((extra + doryani) / 100.0, 0, 1);
        _exaltLimit = Get(GameStat.MapExaltsCanBeAppliedToEssencesLimit);
        // The game calls Perfect "greater" internally: a monolith's has_greater state is only set with a Perfect essence.
        var map = GameController.IngameState.Data.MapStatsVisible;
        int biome = map != null && map.TryGetValue(GameStat.MapHasBiome, out int b) ? b : 0;
        bool desert = biome == DesertBiome || biome == FaridunCityBiome && Get(GameStat.MapCityFaridunAlsoCountAsDesert) > 0;
        int more = (level >= PatternsMinLevel ? Get(GameStat.MapEssenceGreaterEssencePct) : 0) + (desert ? Get(GameStat.MapDesertEssenceGreaterEssencePct) : 0);
        _perfectChance = Math.Clamp(BasePerfectChance * (1 + more / 100.0), 0, 1);
        int perfect = (int)Math.Round(_perfectChance * 100);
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
        if (manual.ExaltLimit.Value != _exaltLimit) manual.ExaltLimit.Value = _exaltLimit;

        var boosted = Catalog.Families.Where((_, i) => _familyWeights[i] > 1).Select(f => f.Name);
        _atlasNote = $"read from the game: Corrupted Lattices {detected}" + (_lattices != detected ? $" (inactive below area level {LatticesMinLevel})" : "")
            + $", extra corruption {Pct(_extraChance)}, added essence is Perfect {Pct(_perfectChance)}{(desert ? " (Desert)" : "")}, Exalted Orbs per monster: {_exaltLimit}, boosted types: {string.Join(", ", boosted.DefaultIfEmpty("none"))}"
            + (masters == null ? ". Doryani's Science not read yet: open the Atlas and its Masters panel once" : "");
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
            uint monsterId = _reads.MonsterId(entity);
            if (GameReads.Imprisoned(GameReads.Monster(monsterId)) == false) continue; // released: nothing left to decide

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
            var labelled = rows.Select(r => r.Item2).ToArray();
            var all = _reads.Essences(entity);
            // Trusted once the list has matched a label: after a game patch the memory layout may be different.
            _memoryChecked |= all != null && all.Length == rows.Count + hidden && labelled.All(all.Contains);
            if (!_memoryChecked) all = null;
            mono.Essences = all ?? labelled;
            mono.Unread = all == null ? hidden : 0;
            var rest = mono.Essences.ToList();
            foreach (var shown in labelled) rest.Remove(shown);
            mono.Hidden = hidden > 0 ? rest.ToArray() : Array.Empty<EssenceDef>();
            mono.MonsterId = monsterId;
            if (monsterId != 0) _watchedMonsters.Add(monsterId);
            mono.Corrupted = State(entity, "is_corrupted") > 0;
            mono.Exalted = (int)State(entity, "exalted_count");
            Evaluate(mono);
        }
        foreach (var id in _monoliths.Keys.Where(k => !seen.Contains(k)).ToList()) _monoliths.Remove(id);
    }

    private void FindReleased()
    {
        _released.Clear();
        foreach (var id in _watchedMonsters.ToList())
        {
            var monster = GameReads.Monster(id);
            if (monster == null || GameReads.Imprisoned(monster) == true) continue;
            if (!_carried.TryGetValue(id, out var essences))
            {
                if (GameReads.Carried(monster) is not { } read) continue;
                _carried[id] = essences = read;
            }
            if (monster.IsAlive) _released.Add((string.IsNullOrEmpty(monster.RenderName) ? "Released monster" : monster.RenderName, essences));
            else _watchedMonsters.Remove(id);
        }
    }

    private static long State(Entity entity, string name) =>
        entity.GetComponent<StateMachine>()?.States?.FirstOrDefault(s => s.Name == name)?.Value ?? 0;

    private void Evaluate(Monolith mono)
    {
        if (mono.Corrupted) { mono.Plans = null; mono.Key = ""; return; }
        if (_vaalCost <= 0 || _prices.All(p => p <= 0)) return;

        var weights = Settings.Odds.Current(_lattices == AtlasSettings.A);
        if (weights.Total <= 0) { mono.Plans = null; mono.Key = ""; return; }

        var input = new SimInput(
            mono.Essences.Select(x => x.Index).ToArray(), _prices, _familyWeights, weights,
            _lattices == AtlasSettings.C ? 2 : 1, _extraChance,
            _lattices == AtlasSettings.B ? 0.25 : 0, Settings.Odds.ExtraUpgrade(), _vaalCost) { PerfectChance = _perfectChance };
        int exalts = Math.Max(0, _exaltLimit - mono.Exalted), usable = exalts;
        if (Settings.Advice.NeedExalt.Value && _exaltedOrbs is { } carried) usable = Math.Min(exalts, carried);
        mono.NoExaltOnYou = exalts > 0 && usable == 0;
        exalts = usable;
        string key = string.Join(";", exalts, string.Join(",", input.Essences), string.Join(",", _prices), string.Join(",", _familyWeights),
            weights, input.Corruptions, _extraChance, input.DuplicateChance, input.ExtraUpgradeChance, _vaalCost, _perfectChance);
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
        foreach (var mono in _monoliths.Values)
            _known[mono.Id] = (mono.Entity, now, ((int)mono.Entity.GridPos.X, (int)mono.Entity.GridPos.Y), mono.MonsterId);
        if (_known.Count == 0) return;

        var sightings = new List<Sighting>();
        foreach (var (id, known) in _known.ToList())
        {
            _monoliths.TryGetValue(id, out var mono);
            if (mono == null && now - known.Seen > 15000) { _known.Remove(id); continue; }
            var e = known.Entity;
            var carried = _carried.GetValueOrDefault(known.MonsterId)?.Select(x => x.Name).ToArray();
            sightings.Add(e.IsValid
                ? new(known.Key, mono == null ? null : Names(mono), mono?.Corrupted ?? State(e, "is_corrupted") > 0, e.IsOpened, mono?.Exalted ?? 0, e.DistancePlayer, carried)
                : new(known.Key, null, false, true, 0, float.MaxValue, carried));
        }
        foreach (var o in _tracker.Update(now, sightings, _vaalOrbs)) Log(o);
    }

    private void CountOrbs()
    {
        var items = GameController.IngameState.ServerData.PlayerInventories?.FirstOrDefault()?.Inventory?.InventorySlotItems;
        int? Count(string path) => items?.Where(i => i?.Item?.Path == path).Sum(i => i.Item.GetComponent<Stack>()?.Size ?? 0);
        _vaalOrbs = Count(VaalOrbPath);
        _exaltedOrbs = Count(ExaltedOrbPath);
    }

    private void Log(Outcome o)
    {
        Directory.CreateDirectory(ConfigDirectory);
        File.AppendAllText(Path.Join(ConfigDirectory, "outcomes.jsonl"), JsonConvert.SerializeObject(new
        {
            time = DateTime.Now, orb = o.Orb, before = o.Before, after = o.After, gone = o.Gone, seenMs = o.SeenMs,
            lattices = _lattices, extraChance = _extraChance,
            perfectChance = _perfectChance, areaLevel = GameController.Area.CurrentArea?.RealLevel ?? 0,
        }) + Environment.NewLine);
        _logged++;
    }

    private static string[] Names(Monolith m)
    {
        var names = m.Essences.Select(e => e.Name);
        return (m.Unread > 0 ? names.Append($"+{m.Unread} hidden") : names).ToArray();
    }

    // ---- drawing ----

    public override void Render()
    {
        if (!GameController.InGame || _monoliths.Count == 0 && _released.Count == 0) return;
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
        if (Settings.Overlay.ShowReleased.Value) DrawReleased(window.Width);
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
        if (mono.Unread > 0) DrawBeside(origin + mono.HiddenOffset, "?");
        float line = Graphics.MeasureText("Ag").Y;
        for (int i = 0; i < mono.Hidden.Length; i++)
            DrawBeside(origin + mono.HiddenOffset + new Vector2(0, i * line), $"{Short(mono.Hidden[i])}  {Price(mono.Hidden[i])}");
    }

    private void DrawReleased(float windowWidth)
    {
        float line = Graphics.MeasureText("Ag").Y + 2, pad = line * 0.5f, y = line * 3;
        foreach (var (name, essences) in _released)
        {
            var title = $"{name}: {Num(essences.Sum(e => _prices[e.Index]))} ex";
            float nameWidth = essences.Max(e => Graphics.MeasureText(Short(e)).X) + line, width = nameWidth + essences.Max(e => Graphics.MeasureText(Price(e)).X);
            width = Math.Max(width, Graphics.MeasureText(title).X) + pad * 2;
            var corner = Rounded((windowWidth - width) / 2, y);
            float height = line * (essences.Length + 1) + pad * 2;
            Graphics.DrawBox(corner, corner + new Vector2(width, height), Settings.Overlay.Background.Value, 3);
            Graphics.DrawText(title, corner + new Vector2(pad, pad), Settings.Overlay.Good.Value);
            for (int i = 0; i < essences.Length; i++)
            {
                var at = corner + new Vector2(pad, pad + line * (i + 1));
                Graphics.DrawText(Short(essences[i]), at, Settings.Overlay.Text.Value);
                Graphics.DrawText(Price(essences[i]), at + new Vector2(nameWidth, 0), Settings.Overlay.Text.Value);
            }
            y += height + pad;
        }
    }

    private static string Short(EssenceDef e) => e.Name.Replace("Essence of ", "");
    private string Price(EssenceDef e) => _prices[e.Index] > 0 ? Num(_prices[e.Index]) : "?";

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

        double current = mono.Essences.Sum(e => _prices[e.Index]);
        left.Add(("Current value", Num(current) + " ex", text));
        if (mono.Corrupted) { verdict = "ALREADY CORRUPTED"; verdictColor = text; }
        else if (mono.Plans is not { Length: > 0 } plans)
        {
            verdict = _vaalCost <= 0 ? "NO PRICES" : "CALCULATING";
            verdictColor = text;
        }
        else
        {
            // The upper rows describe the advised plan, or the best one when none is worth the orbs.
            var (best, reason) = Settings.Advice.Rules().Pick(plans);
            bool worth = reason == null;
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
            if (mono.NoExaltOnYou) right.Add(("Exalted Orbs", "none on you", bad));
            verdict = !worth ? "LEAVE AS IS: " + reason : best.Plan switch
            {
                Plan.ExaltThenCorrupt => "1. EXALT   2. CORRUPT",
                Plan.Exalt => "EXALT, DO NOT CORRUPT",
                _ => "CORRUPT",
            };
            verdictColor = worth ? good : bad;
        }
        if (mono.Unread > 0) verdict += $"  (+{mono.Unread} hidden, not counted)";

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
        ImGui.TextWrapped("Essence list from game memory: " + (_memoryChecked ? "matches the label, in use" : "not confirmed yet, using the label only"));
        if (_fault != "") ImGui.TextColored(new Vector4(1f, 0.4f, 0.3f, 1f), "Last error: " + _fault);
        ImGui.Separator();
        ImGui.TextWrapped("Model: an upgrade raises Lesser > normal > Greater > Perfect > a random Hysteria, Delirium, Horror or Insanity. "
            + "An Exalted Orb adds one essence and only works before the corruption. A reroll keeps each essence's tier, except that Corrupted, Abyss, Breach, Sanguar and Bloodbound essences become Perfect ones. A released monster still drops its essences but cannot be corrupted again. "
            + "An upgrade never changes those. Outcome odds are estimates, not game data.");
    }

    /// <summary>What the plugin sees right now, as JSON, for checking it from outside after a game patch.</summary>
    private string Report() => JsonConvert.SerializeObject(new
    {
        memoryList = _memoryChecked, atlas = _atlasNote, lattices = _lattices, extra = _extraChance, perfect = _perfectChance,
        vaalOrbs = _vaalOrbs, exaltedOrbs = _exaltedOrbs, prices = _priceNote, fault = _fault,
        mastersRead = _reads.MasterStats()?.ToDictionary(s => s.Key.ToString(), s => s.Value),
        monoliths = _monoliths.Values.ToList().Select(m => new
        {
            m.Id, m.MonsterId, imprisoned = GameReads.Imprisoned(GameReads.Monster(m.MonsterId)), m.Corrupted, m.Exalted, m.Unread,
            label = m.Rows.Select(r => r.Essence.Name), memory = _reads.Essences(m.Entity)?.Select(x => x.Name), hidden = m.Hidden.Select(x => x.Name),
            plans = m.Plans?.Select(p => $"{p.Plan} {Signed(p.Result.Profit)}, profit {Pct(p.Result.ProfitChance)}"),
        }),
        released = _released.ToList().Select(r => new { r.Name, essences = r.Essences.Select(x => x.Name) }),
    });

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string Num(double v) => v >= 100 ? v.ToString("0", Inv) : v.ToString("0.##", Inv);
    private static string Signed(double v) => (v >= 0 ? "+" : "") + v.ToString("0.##", Inv) + " ex";
    private static string Pct(double v) => (v * 100).ToString("0.#", Inv) + "%";
}
