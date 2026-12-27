using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Core;

/// <summary>
/// Small pure helpers for the "Trend4H" bot strategy, kept out of AutoTradeService so they can be tested on their own.
/// None of these throw.
/// </summary>
public static class TrendRules
{
    /// <summary>The value stored in TradingBot.Strategy when a bot should run the 4h hybrid (trend + squeeze breakout) strategy.</summary>
    public const string StrategyName = "Hybrid4H";

    /// <summary>Older name of the same strategy, still accepted.</summary>
    public const string LegacyStrategyName = "Trend4H";

    /// <summary>
    /// The "Steady" version: the Hybrid 4H signals, plus a third of the position is closed at +1R and the stop of the rest moves to breakeven.
    /// Works on futures only. Demo/testnet accounts always work; live accounts need the environment variable TRADING_ALLOW_STEADY_LIVE=true.
    /// </summary>
    public const string SteadyStrategyName = "Hybrid4HSteady";

    /// <summary>The only timeframe this strategy was tested on.</summary>
    public const string RequiredTimeframe = "4h";

    /// <summary>Candles to request from the exchange. The generator uses the last 360 closed ones.</summary>
    public const int CandleLimit = 400;

    public static bool IsTrendStrategy(string? strategy)
        => string.Equals((strategy ?? string.Empty).Trim(), StrategyName, StringComparison.OrdinalIgnoreCase) ||
           string.Equals((strategy ?? string.Empty).Trim(), LegacyStrategyName, StringComparison.OrdinalIgnoreCase) ||
           IsSteadyStrategy(strategy);   // Steady uses the same signals, stop and channel exit; it only adds the partial exit

    public static bool IsSteadyStrategy(string? strategy)
        => string.Equals((strategy ?? string.Empty).Trim(), SteadyStrategyName, StringComparison.OrdinalIgnoreCase);

    public static bool IsAllowedTimeframe(string? timeframe)
        => string.Equals((timeframe ?? string.Empty).Trim(), RequiredTimeframe, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Works out the stop-loss and take-profit for a Hybrid bot from what the client chose. Modes are the text of the RiskManagementMode enum: "Auto", "Manual", "None".
    /// Stop-loss: Manual with a percent above 0 uses that percent from the price; anything else uses the strategy's own stop (a stop is always set, because position size depends on it).
    /// Take-profit: Manual with a percent above 0 uses that percent; Auto and None both mean no fixed target (the tested behaviour).
    /// Returns false (and sets nothing usable) when the levels are not valid for the trade direction. Never throws.
    /// </summary>
    public static bool TryResolveLevels(
        string? action, decimal price, decimal? signalStop,
        string? stopMode, decimal? stopPercent, string? takeProfitMode, decimal? takeProfitPercent,
        out decimal? stopLoss, out decimal? takeProfit)
    {
        stopLoss = null;
        takeProfit = null;
        if (price <= 0m) return false;

        bool isBuy = string.Equals(action, "BUY", StringComparison.OrdinalIgnoreCase);
        bool isSell = string.Equals(action, "SELL", StringComparison.OrdinalIgnoreCase);
        if (!isBuy && !isSell) return false;

        bool manualStop = string.Equals(stopMode, "Manual", StringComparison.OrdinalIgnoreCase) && stopPercent is > 0m and < 100m;
        decimal? sl = manualStop
            ? (isBuy ? price * (1m - stopPercent!.Value / 100m) : price * (1m + stopPercent!.Value / 100m))
            : signalStop;
        if (!sl.HasValue || sl.Value <= 0m) return false;
        if (isBuy ? sl.Value >= price : sl.Value <= price) return false;

        decimal? tp = null;
        bool manualTp = string.Equals(takeProfitMode, "Manual", StringComparison.OrdinalIgnoreCase) && takeProfitPercent is > 0m;
        if (manualTp)
        {
            tp = isBuy ? price * (1m + takeProfitPercent!.Value / 100m) : price * (1m - takeProfitPercent!.Value / 100m);
            if (tp.Value <= 0m) return false;
            if (isBuy ? tp.Value <= price : tp.Value >= price) return false;
        }

        stopLoss = sl;
        takeProfit = tp;
        return true;
    }

    /// <summary>
    /// A trend signal is executable when it has a price and a stop on the correct side of it.
    /// It deliberately has NO take-profit: the trade is closed by the channel exit, not by a fixed target.
    /// </summary>
    public static bool IsValidSignal(TradingSignal? signal)
    {
        if (signal == null || string.IsNullOrWhiteSpace(signal.Action)) return false;
        if (signal.Price <= 0m) return false;
        if (!signal.StopLoss.HasValue || signal.StopLoss.Value <= 0m) return false;

        if (signal.Action.Equals("BUY", StringComparison.OrdinalIgnoreCase)) return signal.StopLoss.Value < signal.Price;
        if (signal.Action.Equals("SELL", StringComparison.OrdinalIgnoreCase)) return signal.StopLoss.Value > signal.Price;
        return false;
    }
}
