using TradingBotEngine.Core;
using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Backtest;

/// <summary>Builds BacktestSignals for the top-down strategy so the normal Engine can run them (setting "signal").</summary>
public static class TopDownSignals
{
    public static Dictionary<int, BacktestSignal> Generate(
        string symbol,
        List<Candle> entry,
        List<Candle> oneHour,
        List<Candle> fourHour,
        TopDownConfig? config = null)
    {
        var results = new Dictionary<int, BacktestSignal>();
        var gen = new TopDownSignalGenerator(config);
        int i1 = -1, i4 = -1;

        for (int i = TopDownSignalGenerator.EntryWindow - 1; i < entry.Count; i++)
        {
            var t = entry[i].Timestamp;
            // only higher-timeframe candles that had already CLOSED when this candle closed (no look-ahead)
            while (i1 + 1 < oneHour.Count && oneHour[i1 + 1].Timestamp <= t) i1++;
            while (i4 + 1 < fourHour.Count && fourHour[i4 + 1].Timestamp <= t) i4++;
            if (i1 < 0 || i4 < 0) continue;

            var we = entry.GetRange(i - TopDownSignalGenerator.EntryWindow + 1, TopDownSignalGenerator.EntryWindow);
            int s1 = Math.Max(0, i1 - TopDownSignalGenerator.HigherWindow + 1);
            int s4 = Math.Max(0, i4 - TopDownSignalGenerator.HigherWindow + 1);
            var w1 = oneHour.GetRange(s1, i1 - s1 + 1);
            var w4 = fourHour.GetRange(s4, i4 - s4 + 1);

            var sig = gen.Generate(symbol, we, w1, w4);
            if (sig.Action != "BUY" && sig.Action != "SELL") continue; // HOLDs are not needed by the engine

            results[i] = new BacktestSignal(
                t, sig.Action, (double)sig.Price,
                sig.StopLoss.HasValue ? (double)sig.StopLoss.Value : null,
                sig.TakeProfit.HasValue ? (double)sig.TakeProfit.Value : null);
        }
        return results;
    }
}
