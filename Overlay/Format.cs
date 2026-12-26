using System;

namespace EssenceHelper;

/// <summary>How the overlay writes numbers.</summary>
internal static class Format
{
    public static string Price(double? price) => price is { } p ? Number(p, 2) : "?";

    public static string Exalted(double value) => Number(value, 2) + " ex";

    public static string SignedExalted(double value) => Signed(value) + " ex";

    public static string Signed(double value) => (value > 0 ? "+" : "") + Number(value, 2);

    public static string Percent(double chance) => $"{chance * 100:0.#}%";

    public static string Number(double number, int decimals)
    {
        if (double.IsNaN(number)) return "NaN";
        if (double.IsInfinity(number)) return number > 0 ? "inf" : "-inf";
        if (number == 0) return "0";
        if (Math.Abs(number) <= 1e-10) return "~0";
        if (Math.Abs(number) > (double)decimal.MaxValue) return number.ToString("0.##e+0");
        return Math.Round((decimal)number, decimals).ToString($"#,##0.{new string('#', decimals)}");
    }
}
