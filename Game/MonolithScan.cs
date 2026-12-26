using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ExileCore2.PoEMemory.Models;
using ExileCore2.Shared.Interfaces;

namespace EssenceHelper;

/// <summary>
/// The memory offsets the plugin reads from a monolith, and the searches behind the two Debug scan buttons, which find
/// them again after a game patch moves them.
/// </summary>
internal static class MonolithScan
{
    // Monolith component: std::vector (begin, end, capacity) of 16-byte dat references (row, file) into
    // Data/Balance/Essences.dat, in label order. An Essences row starts with its BaseItemType reference (row, file) into
    // BaseItemTypes.dat. Dat rows are packed, so these row addresses aren't 8-aligned.
    public const int EssenceListOffset = 0xC8;

    // Monolith component: uint32 entity id of the sealed monster. It survives a Vaal and the release (the released
    // monster is the same entity). The uint32 before it reads 0x101 while sealed, 0x104 once released.
    public const int SealedMonsterIdOffset = 0x104;

    // How far into each component the searches look.
    private const int SearchBytes = 0x400;
    private const int BlockBytes = 0x100;

    /// <summary>The monolith's essences from memory, hidden ones included; null if the list can't be read.</summary>
    public static List<BaseItemType> ReadEssences(IMemory memory, IReadOnlyDictionary<long, BaseItemType> items, long component,
        int offset = EssenceListOffset)
    {
        if (!IsPointer(component) || Read(memory, component + offset, 16) is not { Length: 16 } vector)
            return null;

        var begin = BitConverter.ToInt64(vector, 0);
        var end = BitConverter.ToInt64(vector, 8);
        if (begin <= 0x10000 || end < begin || end - begin > 32 * 16 || (end - begin) % 16 != 0)
            return null;

        var result = new List<BaseItemType>();
        if (end == begin)
            return result;

        var entries = Read(memory, begin, (int)(end - begin));
        if (entries == null)
            return null;

        for (var i = 0; i < entries.Length; i += 16)
        {
            var row = BitConverter.ToInt64(entries, i);
            if (row <= 0x10000 || Read(memory, row, 8) is not { } bit)
                return null;
            if (!items.TryGetValue(BitConverter.ToInt64(bit, 0), out var item))
                return null;
            result.Add(item);
        }

        return result;
    }

    public static uint ReadSealedMonsterId(IMemory memory, long component, int offset = SealedMonsterIdOffset)
        => IsPointer(component) && Read(memory, component + offset, 8) is { } bytes ? BitConverter.ToUInt32(bytes, 0) : 0;

    /// <summary>Every 8-aligned offset in the block that reads as a non-empty list of essences.</summary>
    public static List<(int Offset, List<BaseItemType> Essences)> FindEssenceLists(IMemory memory,
        IReadOnlyDictionary<long, BaseItemType> items, long block)
    {
        var found = new List<(int, List<BaseItemType>)>();
        for (var offset = 0; offset + 16 <= SearchBytes; offset += 8)
        {
            if (ReadEssences(memory, items, block, offset) is { Count: > 0 } list &&
                list.All(i => i.BaseName?.Contains("Essence", StringComparison.Ordinal) == true))
                found.Add((offset, list));
        }

        return found;
    }

    /// <summary>Every 4-aligned offset in the block holding the value.</summary>
    public static List<int> FindValue(IMemory memory, long block, uint value)
    {
        var found = new List<int>();
        var bytes = IsPointer(block) ? Read(memory, block, SearchBytes) : null;
        for (var offset = 0; bytes != null && offset + 4 <= bytes.Length; offset += 4)
        {
            if (BitConverter.ToUInt32(bytes, offset) == value)
                found.Add(offset);
        }

        return found;
    }

    /// <summary>
    /// Last resort when a value isn't in any component: follows aligned pointers from root (breadth first) and reports
    /// every 8-byte value found in targets64 and every 4-byte value (4-aligned) found in targets32, with the path of
    /// offsets that leads to it, e.g. "Monolith +0x38 -> +0x8 +0xEC = Monster id". Much of what it finds goes through
    /// shared structures (the entity list, spatial lookups); a short path is the one to trust.
    /// </summary>
    public static void FindLinks(StringBuilder sb, IMemory memory, string rootName, long root, int maxDepth,
        IReadOnlyDictionary<long, string> targets64, IReadOnlyDictionary<uint, string> targets32, int maxBlocks = 20000)
    {
        sb.AppendLine($"-- {rootName} @ {root:X}: first 0x{SearchBytes:X} bytes, {maxDepth} pointers deep");
        if (!IsPointer(root))
        {
            sb.AppendLine("  (no address)");
            return;
        }

        var visited = new HashSet<long>();
        var queue = new Queue<(long Address, int Size, int Depth, string Path)>();
        queue.Enqueue((root, SearchBytes, 0, rootName));
        int blocks = 0, hits = 0;
        while (queue.Count > 0 && blocks < maxBlocks && hits < 300)
        {
            var (address, size, depth, path) = queue.Dequeue();
            if (!visited.Add(address))
                continue;

            blocks++;
            var bytes = Read(memory, address, size);
            if (bytes == null)
                continue;

            for (var offset = 0; offset + 4 <= bytes.Length; offset += 4)
            {
                if (targets32.TryGetValue(BitConverter.ToUInt32(bytes, offset), out var name32))
                {
                    sb.AppendLine($"  {path} +0x{offset:X} = {name32} (4 bytes)");
                    hits++;
                }

                if (offset % 8 != 0 || offset + 8 > bytes.Length)
                    continue;

                var value = BitConverter.ToInt64(bytes, offset);
                if (targets64.TryGetValue(value, out var name64))
                {
                    sb.AppendLine($"  {path} +0x{offset:X} = {name64}");
                    hits++;
                    continue;
                }

                if (depth < maxDepth && IsPointer(value))
                    queue.Enqueue((value, BlockBytes, depth + 1, $"{path} +0x{offset:X} ->"));
            }
        }

        sb.AppendLine($"  {hits} hits, {blocks} blocks read" +
                      (queue.Count > 0 ? " (stopped at the block or hit limit)" : ""));
    }

    /// <summary>Raw view of a block: offset, then each 8-byte value in hex.</summary>
    public static void Dump(StringBuilder sb, IMemory memory, string name, long address, int size)
    {
        sb.AppendLine($"-- {name} @ {address:X}, raw 0x{size:X} bytes");
        var bytes = IsPointer(address) ? Read(memory, address, size) : null;
        if (bytes == null)
        {
            sb.AppendLine("  (unreadable)");
            return;
        }

        for (var row = 0; row < bytes.Length; row += 16)
        {
            sb.Append($"  +0x{row:X3}:");
            for (var offset = row; offset < row + 16 && offset + 8 <= bytes.Length; offset += 8)
                sb.Append($" {BitConverter.ToInt64(bytes, offset):X16}");
            sb.AppendLine();
        }
    }

    internal static bool IsPointer(long value) => value > 0x10000 && value < 0x7FFF_FFFF_FFFF && (value & 7) == 0;

    internal static byte[] Read(IMemory memory, long address, int size)
    {
        try
        {
            var bytes = memory.ReadBytes(address, size);
            return bytes is { Length: >= 8 } ? bytes : null;
        }
        catch
        {
            return null;
        }
    }
}
