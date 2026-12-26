using System.Collections.Generic;
using System.Linq;
using System.Text;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.Shared.Enums;
using Entity = ExileCore2.PoEMemory.MemoryObjects.Entity;
using Vector2 = System.Numerics.Vector2;

namespace EssenceHelper;

/// <summary>
/// Debug -> Scan offsets: one block per monolith, a section per memory offset the plugin reads, using the game's
/// and the HUD's own field names. Each section ends with OK, CHANGED &lt;offset&gt;, MOVED &lt;component&gt; &lt;offset&gt;
/// or NOT FOUND. Then the area, Atlas stats and Atlas Masters passives the plugin uses.
/// </summary>
internal sealed class OffsetScan(GameController game)
{
    private readonly StringBuilder _sb = new();

    public string Text => _sb.Length > 0 ? _sb.ToString() : "No essence monolith label on screen.\n";

    /// <param name="labelNames">The essence names on its label; empty when it has no label on screen.</param>
    /// <param name="essences">Its essences as the plugin read them.</param>
    public void AddMonolith(EssenceMonolith monolith, IReadOnlyList<string> labelNames, IReadOnlyList<Essence> essences, bool onScreen)
    {
        var corrupted = monolith.State(EssenceMonolith.IsCorruptedState);

        // Without its label, a monolith is only worth listing for its released monster, and only if that is loaded.
        if (!onScreen && (corrupted == null || monolith.SealedMonster == null))
            return;

        _sb.AppendLine($"=== Monolith {monolith.Id}{(onScreen ? "" : " (released)")}");
        foreach (var state in EssenceMonolith.StateNames)
            _sb.AppendLine($"{state}: {monolith.State(state)?.ToString() ?? "?"}");
        _sb.AppendLine($"BaseName: {string.Join(" | ", essences)}");
        _sb.AppendLine();
        if (onScreen)
            EssenceListOffset(monolith, labelNames);
        SealedMonsterOffset(monolith, essences);
        _sb.AppendLine();
    }

    // MonolithScan.EssenceListOffset: every component is searched for a vector of essences; the one matching
    // num_essences and the label is the list.
    private void EssenceListOffset(EssenceMonolith monolith, IReadOnlyList<string> labelNames)
    {
        var memory = game.Memory;
        var items = game.Files.BaseItemTypes.ContentsAddr;
        var expected = monolith.NumEssences;
        _sb.AppendLine("[Essence list]");
        _sb.AppendLine($"MonolithScan.EssenceListOffset = Monolith +0x{MonolithScan.EssenceListOffset:X}");
        _sb.AppendLine($"{EssenceMonolith.NumEssencesState}: {expected?.ToString() ?? "?"}");

        bool Fits(List<ExileCore2.PoEMemory.Models.BaseItemType> list)
        {
            var names = list.Select(i => i.BaseName).ToList();
            return (expected == null || names.Count == expected) && labelNames.All(names.Remove);
        }

        var component = monolith.Component;
        var inUse = MonolithScan.ReadEssences(memory, items, component?.Address ?? 0);
        _sb.AppendLine($"BaseName: {(inUse == null ? "?" : string.Join(" | ", inUse.Select(i => i.BaseName)))}");
        if (inUse != null && Fits(inUse))
        {
            _sb.AppendLine("OK");
            _sb.AppendLine();
            return;
        }

        var found = (monolith.Entity.CacheComp ?? [])
            .SelectMany(c => MonolithScan.FindEssenceLists(memory, items, c.Value).Select(f => (Component: c.Key, f.Offset, f.Essences)))
            .ToList();
        foreach (var (name, offset, essences) in found)
            _sb.AppendLine($"{name} +0x{offset:X}: {string.Join(" | ", essences.Select(i => i.BaseName))}");

        var matches = found.Where(f => Fits(f.Essences)).ToList();
        if (matches.FirstOrDefault(f => f.Component == nameof(ExileCore2.PoEMemory.Components.Monolith)) is { Component: not null } moved)
            _sb.AppendLine($"CHANGED 0x{moved.Offset:X}");
        else if (matches.Count > 0)
            _sb.AppendLine($"MOVED {matches[0].Component} +0x{matches[0].Offset:X}");
        else
        {
            _sb.AppendLine("NOT FOUND");
            MonolithScan.Dump(_sb, memory, "Monolith", component?.Address ?? 0, 0x200);
        }

        _sb.AppendLine();
    }

    // MonolithScan.SealedMonsterIdOffset: checked against the monster standing on the monolith (nearest with
    // MonsterInsideMonolith 1); if the offset misses, every component is searched for that monster's Id.
    private void SealedMonsterOffset(EssenceMonolith monolith, IReadOnlyList<Essence> essences)
    {
        var memory = game.Memory;
        var at = monolith.Entity.GridPos;
        var onMonolith = (game.EntityListWrapper?.Entities ?? [])
            .Select(EssenceMonster.From)
            .Where(m => m?.InsideMonolith == true && Vector2.Distance(m.Entity.GridPos, at) <= 15)
            .MinBy(m => Vector2.Distance(m.Entity.GridPos, at));

        var linked = monolith.SealedMonster;

        // Nothing to show or check: the offset's monster isn't loaded and none stands on the monolith.
        if (linked == null && onMonolith == null)
            return;

        _sb.AppendLine("[Sealed monster]");
        _sb.AppendLine($"MonolithScan.SealedMonsterIdOffset = Monolith +0x{MonolithScan.SealedMonsterIdOffset:X}");

        var idInUse = monolith.SealedMonsterId;
        if (linked == null)
            _sb.AppendLine($"Id: {idInUse} (not loaded)");
        else
        {
            Describe(linked);

            // Released: the offset still points at it, and its essence mods should be the monolith's essences.
            if (linked.InsideMonolith == false)
            {
                var carried = linked.EssenceNames;
                _sb.AppendLine($"BaseName: {(carried == null ? "?" : string.Join(" | ", carried))}");
                var same = carried is { Length: > 0 } &&
                           (essences.Count == 0 || linked.Essences is { } e && CorruptionTracker.SameEssences(e, essences));
                _sb.AppendLine(same ? "OK" : "MISMATCH");
                return;
            }
        }

        if (onMonolith == null)
        {
            _sb.AppendLine("NOT CHECKED (no MonsterInsideMonolith: 1 monster on the monolith)");
            return;
        }

        if (idInUse == onMonolith.Id)
        {
            _sb.AppendLine("OK");
            return;
        }

        _sb.AppendLine("Monster on the monolith:");
        Describe(onMonolith);
        var found = (monolith.Entity.CacheComp ?? [])
            .SelectMany(c => MonolithScan.FindValue(memory, c.Value, onMonolith.Id).Select(offset => (Component: c.Key, Offset: offset)))
            .ToList();
        foreach (var (name, offset) in found)
            _sb.AppendLine($"{name} +0x{offset:X}: {onMonolith.Id}");

        if (found.FirstOrDefault(f => f.Component == nameof(ExileCore2.PoEMemory.Components.Monolith)) is { Component: not null } moved)
            _sb.AppendLine($"CHANGED 0x{moved.Offset:X}");
        else if (found.Count > 0)
            _sb.AppendLine($"MOVED {found[0].Component} +0x{found[0].Offset:X}");
        else
        {
            _sb.AppendLine("NOT FOUND");
            var addresses = new Dictionary<long, string> { [onMonolith.Entity.Address] = "Monster entity" };
            var ids = new Dictionary<uint, string> { [onMonolith.Id] = "Monster Id" };
            MonolithScan.FindLinks(_sb, memory, "Monolith entity", monolith.Entity.Address, 2, addresses, ids);
            foreach (var (name, address) in monolith.Entity.CacheComp ?? [])
                MonolithScan.FindLinks(_sb, memory, $"Monolith {name}", address, 2, addresses, ids);
        }
    }

    private void Describe(EssenceMonster monster)
    {
        _sb.AppendLine($"Id: {monster.Id}");
        _sb.AppendLine($"RenderName: {monster.Entity.RenderName}");
        _sb.AppendLine($"Path: {monster.Entity.Path}");
        _sb.AppendLine($"MonsterInsideMonolith: {monster.InsideMonolithText}");
    }

    /// <summary>The area, then the Atlas stats and Atlas Masters passives the plugin uses, raw. Stats at 0 are left out.</summary>
    public void AddAtlas(AtlasSetup atlas)
    {
        var area = game.Area?.CurrentArea;
        var atlasStats = game.IngameState?.ServerData?.AtlasStats;
        _sb.AppendLine("=== Atlas");
        _sb.AppendLine($"WorldArea.Id: {area?.Area?.Id ?? "?"}");
        _sb.AppendLine($"RealLevel: {area?.RealLevel.ToString() ?? "?"}");
        _sb.AppendLine($"{AtlasPassives.BiomeStat}: {atlas.BiomeText ?? "?"}");
        _sb.AppendLine($"AtlasStats.Count: {atlasStats?.Count.ToString() ?? "?"}");
        foreach (var stat in AtlasPassives.AtlasStats)
        {
            if (atlasStats != null && atlasStats.TryGetValue(stat, out var value) && value != 0)
                _sb.AppendLine($"{stat}: {value}");
        }

        _sb.AppendLine();
        AddAtlasMasters();
    }

    // Allocated or not, the passives granting a stat the plugin uses.
    private void AddAtlasMasters()
    {
        _sb.AppendLine("=== Atlas Masters");
        var used = AtlasPassives.AtlasStats.ToHashSet();
        var found = false;
        foreach (var passive in new AtlasMasters(game).ReadAll())
        {
            var stats = passive.Stats.Where(s => used.Contains(s.Stat)).ToList();
            if (stats.Count == 0)
                continue;
            found = true;
            _sb.AppendLine($"{passive.Id}: State {passive.State} | IsVisibleLocal {passive.Shown} | " +
                           string.Join(", ", stats.Select(s => $"{s.Stat} {s.Value}")));
        }

        if (!found)
            _sb.AppendLine("NOT FOUND");
        _sb.AppendLine();
    }
}
