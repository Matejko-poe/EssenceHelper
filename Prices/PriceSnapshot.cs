using System.Collections.Generic;
using System.Linq;

namespace EssenceHelper;

/// <summary>
/// The prices one evaluation of a monolith needs, copied so it can run in the background and be compared with later prices.
/// </summary>
internal sealed class PriceSnapshot : IEssencePrices
{
    private readonly Dictionary<Essence, double> _prices = new();
    private readonly Dictionary<int, IReadOnlyList<(Essence Essence, double Price)>> _tiers = new();

    public PriceSnapshot(IEssencePrices prices, IEnumerable<Essence> essences, CorruptionCosts costs)
    {
        Costs = costs;
        CorruptedPrices = prices.CorruptedPrices;
        for (var tier = CorruptionModel.LowestModelledTier; tier <= Essence.HighestTier; tier++)
            _tiers[tier] = prices.TierPrices(tier);

        foreach (var (essence, price) in _tiers.Values.SelectMany(t => t).Concat(CorruptedPrices))
            _prices[essence] = price;
        foreach (var essence in essences)
        {
            if (prices.Price(essence) is { } price)
                _prices[essence] = price;
        }
    }

    public CorruptionCosts Costs { get; }

    public IReadOnlyList<(Essence Essence, double Price)> CorruptedPrices { get; }

    public double? Price(Essence essence) => _prices.TryGetValue(essence, out var price) ? price : null;

    public IReadOnlyList<(Essence Essence, double Price)> TierPrices(int tier) => _tiers.GetValueOrDefault(tier, []);

    public bool SameAs(PriceSnapshot other)
        => Costs == other.Costs && _prices.Count == other._prices.Count
           && _prices.All(p => other._prices.TryGetValue(p.Key, out var price) && price == p.Value);
}
