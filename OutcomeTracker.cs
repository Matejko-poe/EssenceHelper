using System;
using System.Collections.Generic;
using System.Linq;

namespace EssenceCorruption;

/// <summary>What one scan saw of an imprisoned monster. Names is null when its label is not on screen; Carried is what the
/// monster holds once it is released.</summary>
public sealed record Sighting((int X, int Y) Key, string[]? Names, bool Corrupted, bool Opened, int Exalted, float Distance, string[]? Carried = null);

/// <summary>After is null when the essences could not be read any more. SeenMs is how long the
/// corrupted label was visible; a short time means the monster was released right away.</summary>
public sealed record Outcome(string Orb, string[] Before, string[]? After, bool Gone, long SeenMs);

/// <summary>Turns scans into orb outcomes. A corruption can free the monster at once, before any scan sees the corrupted
/// monolith, so a Vaal Orb leaving the inventory counts as evidence too. Monsters are matched by position, because the game
/// may replace the monolith's entity.</summary>
public sealed class OutcomeTracker
{
    private const long SettleMs = 1500, OrbWindowMs = 5000, CarriedMs = 3000, ForgetMs = 10000;
    private const float OrbRange = 150;

    private sealed class Watch
    {
        public string[] Before = Array.Empty<string>();
        public string[]? After;
        public int Exalted;
        public float Distance;
        public long CorruptedAt = -1, LastCorrupted, OrbAt = -1, LabelSeen;
    }

    private readonly Dictionary<(int, int), Watch> _watches = new();
    private int? _orbs;

    public void Clear() { _watches.Clear(); _orbs = null; }

    /// <param name="sightings">Monoliths with a label, plus those without one whose entity can still be read.</param>
    /// <param name="vaalOrbs">Vaal Orbs in the inventory, or null when it could not be read.</param>
    public List<Outcome> Update(long now, IReadOnlyList<Sighting> sightings, int? vaalOrbs)
    {
        var outcomes = new List<Outcome>();
        if (vaalOrbs is { } count)
        {
            if (_orbs - count == 1 && _watches.Values.Where(w => w.CorruptedAt < 0 && w.OrbAt < 0 && w.Distance <= OrbRange)
                    .MinBy(w => w.Distance) is { } target) target.OrbAt = now;
            _orbs = count;
        }

        var byKey = sightings.GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.OrderBy(s => s.Names == null).First());
        foreach (var s in byKey.Values)
        {
            _watches.TryGetValue(s.Key, out var w);
            if (s.Corrupted)
            {
                if (w == null) continue; // corrupted before the plugin saw it: nothing to compare with
                if (w.CorruptedAt < 0) w.CorruptedAt = now;
                if (s.Names == null) continue;
                w.After = s.Names;
                w.LastCorrupted = w.LabelSeen = now;
            }
            else if (s.Names != null)
            {
                if (w != null)
                {
                    w.LabelSeen = now;
                    w.Distance = s.Distance;
                    if (w.OrbAt >= 0 && now - w.OrbAt < OrbWindowMs) continue;
                    if (w.Exalted < s.Exalted)
                    {
                        if (s.Names.SequenceEqual(w.Before)) continue; // the label has not caught up yet
                        outcomes.Add(new("exalt", w.Before, s.Names, false, 0));
                    }
                }
                _watches[s.Key] = new Watch { Before = s.Names, Exalted = s.Exalted, Distance = s.Distance, LabelSeen = now };
            }
        }

        foreach (var (key, w) in _watches.ToList())
        {
            var s = byKey.GetValueOrDefault(key);
            bool label = s?.Names != null;
            var carried = label ? null : s?.Carried;
            // A released monster can take a moment to show its essences.
            bool waiting = !label && carried == null && now - w.LabelSeen < CarriedMs;
            if (w.CorruptedAt >= 0)
            {
                if (waiting || label && now - w.CorruptedAt < SettleMs) continue;
                outcomes.Add(new("corrupt", w.Before, carried ?? w.After, !label, w.After == null ? 0 : w.LastCorrupted - w.CorruptedAt));
                _watches.Remove(key);
            }
            else if (!label && w.OrbAt >= 0)
            {
                if (waiting) continue;
                // The label can also be gone because a panel covers it while the orb went into an item.
                if (carried != null || s == null || s.Opened) outcomes.Add(new("corrupt", w.Before, carried, true, 0));
                _watches.Remove(key);
            }
            else if (!label && now - w.LabelSeen > ForgetMs) _watches.Remove(key);
        }
        return outcomes;
    }
}
