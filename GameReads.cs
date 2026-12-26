using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ExileCore2;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;

namespace EssenceCorruption;

/// <summary>What the HUD has no property for. The offsets come from zyeesi's EssenceHelper, with permission; a game patch can
/// move them, so everything here returns null instead of a wrong value where that can be told.</summary>
internal sealed class GameReads(GameController game)
{
    // Monolith component: vector of 16-byte (row, file) references into Essences.dat, in label order; a row starts with the
    // address of its base item type. Then the entity id of the imprisoned monster, which stays the same after the release.
    private const int EssenceList = 0xC8, MonsterIdOffset = 0x104;

    // A passive on the Atlas Masters panel: its state and data row. The row holds its id and the stats it grants.
    private const int PassiveState = 0x500, PassiveRow = 0x508;
    private const int NotLoaded = 0, Allocated = 4, MaxPanelChildren = 32;

    private static readonly Regex MasterPassive = new(@"^[A-Za-z]+Keystone\d+$", RegexOptions.Compiled);
    private static readonly Regex ModTier = new("^Monster(Lesser|Greater|Perfect)Essence", RegexOptions.Compiled);

    /// <summary>Every essence of the monolith, also those behind "...and N other Essences".</summary>
    public EssenceDef[]? Essences(Entity monolith)
    {
        if (Component(monolith) is not { } address || Read(address + EssenceList, 16) is not { } vector) return null;
        long begin = BitConverter.ToInt64(vector, 0), size = BitConverter.ToInt64(vector, 8) - begin;
        if (size is <= 0 or > 32 * 16 || size % 16 != 0 || Read(begin, (int)size) is not { } entries) return null;
        var items = game.Files.BaseItemTypes.ContentsAddr;
        var result = new EssenceDef[size / 16];
        for (int i = 0; i < result.Length; i++)
        {
            if (Read(BitConverter.ToInt64(entries, i * 16), 8) is not { } row) return null;
            if (!items.TryGetValue(BitConverter.ToInt64(row, 0), out var item) || Catalog.Find(item.BaseName ?? "") is not { } essence) return null;
            result[i] = essence;
        }
        return result;
    }

    public uint MonsterId(Entity monolith) =>
        Component(monolith) is { } address && Read(address + MonsterIdOffset, 4) is { } b ? BitConverter.ToUInt32(b, 0) : 0;

    public static Entity? Monster(uint id) =>
        id != 0 && EntityListWrapper.GetEntityById(id) is { Type: EntityType.Monster } e ? e : null;

    /// <summary>True while the monster is imprisoned, false once released, null when it cannot be told.</summary>
    public static bool? Imprisoned(Entity? monster) =>
        monster?.Stats is { } stats && stats.TryGetValue(GameStat.MonsterInsideMonolith, out int v) ? v != 0 : null;

    /// <summary>The essences a released monster carries: one modifier each. Null until all of them can be read.</summary>
    public static EssenceDef[]? Carried(Entity monster)
    {
        var mods = monster.GetComponent<ObjectMagicProperties>()?.ExplicitModData?.Where(m => m?.Group == "EssenceDaemon").ToList();
        if (mods is not { Count: > 0 }) return null;
        var essences = mods.Select(m => Catalog.Find(
            (ModTier.Match(m.RawName ?? "") is { Success: true } t ? t.Groups[1].Value + " " : "") + m.DisplayName)).ToArray();
        return essences.Contains(null) ? null : essences.OfType<EssenceDef>().ToArray();
    }

    /// <summary>Stats of the allocated Atlas Masters passives, which the game leaves out of AtlasStats. Null until the Atlas and
    /// its Masters panel have been opened once since the game started.</summary>
    public Dictionary<GameStat, int>? MasterStats()
    {
        if (MasterRows() is not { } rows) return null;
        var sum = new Dictionary<GameStat, int>();
        bool any = false;
        foreach (var element in Children(rows).SelectMany(Children))
        {
            // The panel also holds the passives of the masters that are not chosen, hidden.
            if (Passive(element) is not { } p || !element.IsVisibleLocal) continue;
            if (p.State == NotLoaded) return null;
            any = true;
            if (p.State != Allocated) continue;
            foreach (var (stat, value) in Stats(p.Row)) sum[stat] = sum.GetValueOrDefault(stat) + value;
        }
        return any ? sum : null;
    }

    private Element? MasterRows()
    {
        var tree = game.IngameState.IngameUi.AtlasTreePanel;
        for (int i = 0; i < (tree?.ChildCount ?? 0); i++)
            foreach (var rows in Children(tree!.GetChildAtIndex(i)))
                if (Passive(Children(Children(rows).FirstOrDefault()).FirstOrDefault()) != null) return rows;
        return null;
    }

    // Elements with more children hold the atlas tree itself, not the panel.
    private static IEnumerable<Element> Children(Element? e)
    {
        if (e == null || e.ChildCount is <= 0 or > MaxPanelChildren) yield break;
        for (int i = 0; i < e.ChildCount; i++) if (e.GetChildAtIndex(i) is { } child) yield return child;
    }

    private (int State, byte[] Row)? Passive(Element? e)
    {
        if (e == null || Read(e.Address + PassiveState, PassiveRow - PassiveState + 8) is not { } fields) return null;
        if (Read(BitConverter.ToInt64(fields, PassiveRow - PassiveState), 0x48) is not { } row) return null;
        if (Read(BitConverter.ToInt64(row, 0), 64) is not { } text) return null;
        var id = new string(Encoding.Unicode.GetString(text).TakeWhile(c => c is > ' ' and <= '~').ToArray());
        return MasterPassive.IsMatch(id) ? (BitConverter.ToInt32(fields, 0), row) : null;
    }

    private IEnumerable<(GameStat, int)> Stats(byte[] row)
    {
        long count = BitConverter.ToInt64(row, 0x28);
        if (count is <= 0 or > 16 || BitConverter.ToInt64(row, 0x38) != count) yield break;
        if (Read(BitConverter.ToInt64(row, 0x30), (int)count * 16) is not { } stats) yield break;
        if (Read(BitConverter.ToInt64(row, 0x40), (int)count * 4) is not { } values) yield break;
        for (int i = 0; i < count; i++)
            if (game.Files.Stats.GetStatByAddress(BitConverter.ToInt64(stats, i * 16)) is { } stat)
                yield return (stat.MatchingStat, BitConverter.ToInt32(values, i * 4));
    }

    private static long? Component(Entity monolith) => monolith.GetComponent<Monolith>()?.Address is { } a and > 0x10000 ? a : null;

    private byte[]? Read(long address, int size)
    {
        if (address is <= 0x10000 or >= 0x7FFF_FFFF_FFFF) return null;
        try { return game.Memory.ReadBytes(address, size) is { } b && b.Length == size ? b : null; }
        catch { return null; }
    }
}
