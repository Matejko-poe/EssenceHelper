using System;
using System.Linq;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.Shared.Enums;

namespace EssenceHelper;

/// <summary>
/// The player's main inventory, read from the server data, so it doesn't need the inventory panel to be open. Counts are
/// kept for RefreshMs.
/// </summary>
internal sealed class PlayerInventory(GameController game)
{
    public const string ExaltedOrbPath = "Metadata/Items/Currency/CurrencyAddModToRare";

    private const long RefreshMs = 250;

    private int _exaltedOrbs;
    private long? _readAt;

    /// <summary>Exalted Orbs in the main inventory, over all stacks; 0 when it can't be read.</summary>
    public int ExaltedOrbs
    {
        get
        {
            var now = Environment.TickCount64;
            if (_readAt is not { } at || now - at >= RefreshMs)
            {
                _exaltedOrbs = Count(ExaltedOrbPath);
                _readAt = now;
            }

            return _exaltedOrbs;
        }
    }

    // The whole path: the Greater and Perfect Exalted Orbs' paths can start with the same text.
    private int Count(string path)
    {
        try
        {
            return game.IngameState?.ServerData?.PlayerInventories?
                .FirstOrDefault(i => i?.TypeId == InventoryNameE.MainInventory1)?.Inventory?.Items?
                .Where(item => item?.Path == path)
                .Sum(item => item.GetComponent<Stack>()?.Size ?? 1) ?? 0;
        }
        catch
        {
            return 0;
        }
    }
}
