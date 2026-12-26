using System.Collections.Generic;
using System.Drawing;
using System.Text.RegularExpressions;
using ExileCore2.PoEMemory;
using RectangleF = ExileCore2.Shared.RectangleF;

namespace EssenceHelper;

/// <summary>
/// What a monolith's ground label shows: one line per essence (at most 4), then "...and N other Essences" for the rest.
/// </summary>
internal sealed class MonolithLabel
{
    private static readonly Regex HiddenEssencesLine = new(@"^\.\.\.and (\d+) other Essences?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public RectangleF TitleRect { get; private init; }

    /// <summary>The essence lines, in label order.</summary>
    public List<(Essence Essence, RectangleF Rect)> Lines { get; } = [];

    /// <summary>The "...and N other Essences" line, if the label has one, and N.</summary>
    public RectangleF? HiddenLine { get; private set; }

    public int HiddenCount { get; private set; }

    /// <summary>The colour the label draws essence names in, if it can be read.</summary>
    public Color? NameColor { get; private set; }

    /// <summary>The label's essence lines; null for a label that isn't showing its content.</summary>
    public static MonolithLabel Read(Element label)
    {
        if (label is not { IsVisible: true } || Child(label, 1) is not { ChildCount: > 0 } content)
            return null;

        var result = new MonolithLabel { TitleRect = Child(label, 0)?.GetClientRectCache ?? label.GetClientRectCache };
        var stack = new Stack<Element>();
        stack.Push(content);
        while (stack.Count > 0)
        {
            var element = stack.Pop();
            var text = element.TextNoTags?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                if (HiddenEssencesLine.Match(text) is { Success: true } match)
                {
                    result.HiddenLine = element.GetClientRectCache;
                    result.HiddenCount = int.Parse(match.Groups[1].Value);
                }
                else if (Essence.TryParse(text, out var essence))
                {
                    // The label's other lines, like "The monster is imprisoned by powerful Essences.", don't parse.
                    result.Lines.Add((essence, element.GetClientRectCache));
                    result.NameColor ??= TextColor(element);
                }
            }

            for (var i = (int)element.ChildCount - 1; i >= 0; i--)
            {
                if (element.GetChildAtIndex(i) is { } child)
                    stack.Push(child);
            }
        }

        return result;
    }

    private static Element Child(Element element, int index)
        => element != null && index >= 0 && index < element.ChildCount ? element.GetChildAtIndex(index) : null;

    private static Color? TextColor(Element element)
    {
        try
        {
            var color = element.TextColor;
            return color.A > 0 ? color : null;
        }
        catch
        {
            return null;
        }
    }
}
