using System.Collections.Generic;
using System.Linq;

namespace EssenceHelper;

public interface IEssencePrices
{
    double? Price(Essence essence);

    /// <summary>Every regular essence of the tier that has a price.</summary>
    IReadOnlyList<(Essence Essence, double Price)> TierPrices(int tier);

    /// <summary>Every corrupted essence that has a price.</summary>
    IReadOnlyList<(Essence Essence, double Price)> CorruptedPrices { get; }
}

/// <summary>Where an essence of unknown type comes from.</summary>
public enum PoolSource
{
    /// <summary>A Reroll, an Add or an Exalted Orb: any type of the tier, picked with the type weights.</summary>
    Random,

    /// <summary>An Upgrade of a Perfect essence: any corrupted essence, each equally likely.</summary>
    Corrupted,
}

/// <summary>The essences an essence of unknown type can turn out to be, each with its price and chance.</summary>
public sealed class EssencePool
{
    internal EssencePool(int index, PoolSource source, int tier, IReadOnlyList<(Essence Essence, double Price, double Chance)> picks)
    {
        Index = index;
        Source = source;
        Tier = tier;
        Picks = picks;
        Mean = picks.Sum(p => p.Price * p.Chance);
    }

    internal int Index { get; }

    public PoolSource Source { get; }

    /// <summary>The tier of every essence in the pool; corrupted essences count as Perfect.</summary>
    public int Tier { get; }

    /// <summary>An empty pool counts as one essence worth 0.</summary>
    public IReadOnlyList<(Essence Essence, double Price, double Chance)> Picks { get; }

    /// <summary>Average price: sum of price x chance.</summary>
    public double Mean { get; }

    public bool EachEquallyLikely => Picks.All(p => System.Math.Abs(p.Chance - Picks[0].Chance) < 1e-12);

    /// <summary>"random Perfect", "corrupted".</summary>
    public string Name => Source == PoolSource.Random ? $"random {Essence.TierNameOf(Tier)}" : "corrupted";
}

/// <summary>The pools of one evaluation, made from the prices the first time each is needed.</summary>
public sealed class EssencePools(IEssencePrices prices, AddedEssenceOdds odds)
{
    private readonly Dictionary<(PoolSource, int), EssencePool> _pools = new();
    private readonly List<EssencePool> _all = [];

    /// <summary>Every pool made so far, in the order they were made.</summary>
    public IReadOnlyList<EssencePool> All => _all;

    public EssencePool Random(int tier) => Get(PoolSource.Random, tier);

    public EssencePool Corrupted => Get(PoolSource.Corrupted, Essence.Perfect);

    public EssencePool Get(PoolSource source, int tier)
    {
        if (_pools.TryGetValue((source, tier), out var pool))
            return pool;

        var weighted = source == PoolSource.Corrupted
            ? prices.CorruptedPrices.Select(x => (x.Essence, x.Price, Weight: 1.0)).ToList()
            : prices.TierPrices(tier).Select(x => (x.Essence, x.Price, Weight: odds.TypeWeight(x.Essence))).ToList();

        var total = weighted.Sum(x => x.Weight);
        IReadOnlyList<(Essence, double, double)> picks = total > 0
            ? weighted.Select(x => (x.Essence, x.Price, x.Weight / total)).ToList()
            : [(null, 0.0, 1.0)];

        pool = new EssencePool(_all.Count, source, tier, picks);
        _pools[(source, tier)] = pool;
        _all.Add(pool);
        return pool;
    }
}

/// <summary>How many essences of unknown type come from each pool: 4 bits per pool, by pool index.</summary>
internal readonly record struct PoolCounts(long Bits)
{
    private const int BitsPerPool = 4;
    private const long Mask = (1L << BitsPerPool) - 1;

    public bool IsEmpty => Bits == 0;

    public int this[int poolIndex] => (int)((Bits >> (BitsPerPool * poolIndex)) & Mask);

    public PoolCounts With(EssencePool pool) => new(Bits + (1L << (BitsPerPool * pool.Index)));

    public PoolCounts Without(int poolIndex) => new(Bits - (1L << (BitsPerPool * poolIndex)));

    /// <summary>The lowest pool index with an essence in it.</summary>
    public int First()
    {
        var i = 0;
        while (this[i] == 0)
            i++;
        return i;
    }
}
