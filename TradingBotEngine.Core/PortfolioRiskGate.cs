namespace TradingBotEngine.Core;

/// <summary>Account-level limits shared by every coin and timeframe the bot trades.</summary>
public sealed class PortfolioLimits
{
    /// <summary>Most positions open at once across all coins and timeframes.</summary>
    public int MaxOpenPositions { get; set; } = 5;

    /// <summary>Sum of the money-at-risk (to the stop) of all open positions, as a fraction of equity (0.05 = 5%).</summary>
    public double MaxTotalRiskFraction { get; set; } = 0.05;

    /// <summary>Sum of position sizes as a fraction of equity (1.0 = no leverage overall).</summary>
    public double MaxTotalNotionalFraction { get; set; } = 1.0;
}

public sealed class OpenPositionInfo
{
    public string Symbol { get; init; } = "";
    public string Timeframe { get; init; } = "";
    /// <summary>Money at risk to the stop, as a fraction of equity when it was opened.</summary>
    public double RiskFraction { get; init; }
    /// <summary>Position size as a fraction of equity when it was opened.</summary>
    public double NotionalFraction { get; init; }
}

/// <summary>
/// One shared decision point for "may I open this trade?". The backtest and a live bot should both call it,
/// so they behave the same. Never throws: bad input just means "not allowed".
/// </summary>
public static class PortfolioRiskGate
{
    /// <summary>
    /// Returns the position size (fraction of equity) that may be opened, between 0 and wantedNotionalFraction.
    /// 0 means do not open. If the result is smaller than wanted, scale the quantity down by the same ratio.
    /// </summary>
    public static double AllowedNotionalFraction(
        IReadOnlyList<OpenPositionInfo>? open,
        string symbol,
        double wantedRiskFraction,
        double wantedNotionalFraction,
        PortfolioLimits? limits,
        out string reason)
    {
        var lim = limits ?? new PortfolioLimits();
        reason = "";

        if (!double.IsFinite(wantedRiskFraction) || !double.IsFinite(wantedNotionalFraction) ||
            wantedRiskFraction <= 0 || wantedNotionalFraction <= 0)
        {
            reason = "invalid size";
            return 0;
        }

        int count = 0;
        double risk = 0, notional = 0;
        if (open != null)
        {
            foreach (var p in open)
            {
                if (p == null) continue;
                if (string.Equals(p.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                {
                    reason = "already in a position on this coin";
                    return 0;
                }
                count++;
                risk += p.RiskFraction;
                notional += p.NotionalFraction;
            }
        }

        if (count >= lim.MaxOpenPositions) { reason = "max open positions reached"; return 0; }
        if (risk + wantedRiskFraction > lim.MaxTotalRiskFraction + 1e-12) { reason = "max total risk reached"; return 0; }

        double room = lim.MaxTotalNotionalFraction - notional;
        if (room <= 0) { reason = "max total exposure reached"; return 0; }

        double allowed = Math.Min(wantedNotionalFraction, room);
        if (allowed < wantedNotionalFraction * 0.25) { reason = "not enough exposure room left"; return 0; }
        return allowed;
    }
}
