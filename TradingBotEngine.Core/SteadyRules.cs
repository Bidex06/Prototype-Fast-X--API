using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TradingBotEngine.Core;

/// <summary>What the live bot has done so far on a "Hybrid4HSteady" trade. Stored as one small tag inside Trade.Notes, so no database change is needed.</summary>
public sealed class SteadyState
{
    /// <summary>The partial exit has been handled (done, or skipped because the position was too small to split).</summary>
    public bool PartialDone { get; init; }

    /// <summary>The stop of the remaining position has been moved to breakeven.</summary>
    public bool StopMoved { get; init; }

    /// <summary>Quantity closed by the partial exit (0 when it was skipped).</summary>
    public decimal PartialQty { get; init; }

    /// <summary>Estimated profit of the partial exit (gross, at the price seen when the target was reached).</summary>
    public decimal PartialPnl { get; init; }

    public string? PartialOrderId { get; init; }
}

/// <summary>
/// Pure helpers for the live "Steady" strategy (take a third of the trade at +1R, then move the stop to breakeven).
/// Nothing here talks to an exchange or a database, so all of it can be tested on its own. None of it throws.
/// Settings come from environment variables (all optional):
///   TRADING_ALLOW_STEADY_LIVE=true        let Steady bots trade on LIVE (real-money) accounts. Demo/testnet accounts always work.
///   TRADING_STEADY_PARTIAL_R=1.0          take the partial profit at this many R (use 0.1 on a demo account to test it quickly)
///   TRADING_STEADY_PARTIAL_FRACTION=0.33  share of the position to close
/// </summary>
public static class SteadyRules
{
    private static readonly Regex TokenPattern = new(@"\[STEADY ([^\]]*)\]", RegexOptions.Compiled);

    public static double PartialR => ReadDouble("TRADING_STEADY_PARTIAL_R", 1.0, 0.05, 5.0);

    public static decimal PartialFraction => (decimal)ReadDouble("TRADING_STEADY_PARTIAL_FRACTION", 0.33, 0.05, 0.9);

    public static bool AllowLive
    {
        get
        {
            var v = (Environment.GetEnvironmentVariable("TRADING_ALLOW_STEADY_LIVE") ?? string.Empty).Trim();
            return v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1";
        }
    }

    private static double ReadDouble(string name, double fallback, double min, double max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v)) return fallback;
        return Math.Min(max, Math.Max(min, v));
    }

    public static SteadyState Parse(string? notes)
    {
        if (string.IsNullOrEmpty(notes)) return new SteadyState();
        var match = TokenPattern.Match(notes);
        if (!match.Success) return new SteadyState();

        bool done = false, moved = false;
        decimal qty = 0m, pnl = 0m;
        string? orderId = null;

        foreach (var part in match.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part.Substring(0, eq).Trim();
            var value = part.Substring(eq + 1).Trim();

            switch (key)
            {
                case "done": done = value == "1"; break;
                case "moved": moved = value == "1"; break;
                case "qty": decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out qty); break;
                case "pnl": decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out pnl); break;
                case "oid": orderId = value.Length > 0 ? value : null; break;
            }
        }

        return new SteadyState { PartialDone = done, StopMoved = moved, PartialQty = qty, PartialPnl = pnl, PartialOrderId = orderId };
    }

    /// <summary>Puts the state into the notes text, replacing an older tag if there is one and keeping any other text.</summary>
    public static string Write(string? notes, SteadyState state)
    {
        var sb = new StringBuilder("[STEADY ");
        sb.Append("done=").Append(state.PartialDone ? '1' : '0');
        sb.Append(";moved=").Append(state.StopMoved ? '1' : '0');
        sb.Append(";qty=").Append(state.PartialQty.ToString(CultureInfo.InvariantCulture));
        sb.Append(";pnl=").Append(state.PartialPnl.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(state.PartialOrderId))
        {
            var safe = state.PartialOrderId.Replace(';', '_').Replace(']', '_').Replace('[', '_').Replace('=', '_');
            sb.Append(";oid=").Append(safe);
        }
        sb.Append(']');
        var token = sb.ToString();

        if (string.IsNullOrEmpty(notes)) return token;
        if (TokenPattern.IsMatch(notes)) return TokenPattern.Replace(notes, token.Replace("$", "$$"), 1);
        return notes + " " + token;
    }

    public static bool HasPartial(string? notes)
    {
        var s = Parse(notes);
        return s.PartialDone && s.PartialQty > 0m;
    }

    /// <summary>The quantity still open after any partial exit. Equals the full quantity for every trade that has no partial.</summary>
    public static decimal RemainingQuantity(decimal quantity, string? notes)
    {
        var s = Parse(notes);
        return s.PartialDone && s.PartialQty > 0m && s.PartialQty < quantity ? quantity - s.PartialQty : quantity;
    }

    /// <summary>Total profit of a trade: the remaining quantity at the exit price plus the profit already taken by the partial exit.</summary>
    public static decimal TotalPnl(bool isLong, decimal entry, decimal exit, decimal quantity, string? notes)
    {
        var s = Parse(notes);
        var difference = isLong ? exit - entry : entry - exit;
        var remaining = RemainingQuantity(quantity, notes);
        var partial = s.PartialDone && s.PartialQty > 0m ? s.PartialPnl : 0m;
        return difference * remaining + partial;
    }

    /// <summary>The price where the partial exit triggers: entry plus (long) or minus (short) rMultiple times the stop distance.</summary>
    public static decimal TargetPrice(bool isLong, decimal entry, decimal stop, double rMultiple)
    {
        var risk = Math.Abs(entry - stop);
        var distance = risk * (decimal)rMultiple;
        return isLong ? entry + distance : entry - distance;
    }

    public static bool TargetTouched(bool isLong, decimal target, decimal high, decimal low)
        => isLong ? high >= target : low <= target;

    public static decimal RoundDownToStep(decimal value, decimal step)
        => step <= 0m ? value : Math.Floor(value / step) * step;
}
