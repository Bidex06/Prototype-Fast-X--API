using TradingBotEngine.Core;
using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Backtest;

public record BacktestSignal(DateTime Time, string Action, double Price, double? StopLoss, double? TakeProfit);

public static class Signals
{
    public static Dictionary<int, BacktestSignal> Generate(
        string symbol, 
        List<Candle> primaryCandles, 
        List<Candle> candles15m, 
        List<Candle> candles1h)
    {
        var results = new Dictionary<int, BacktestSignal>();
        var indicatorCalc = new IndicatorCalculator();
        var signalGen = new SignalGenerator();

        int idx15m = 0;
        int idx1h = 0;

        for (int i = 200; i < primaryCandles.Count; i++)
        {
            var currentCandle = primaryCandles[i];
            var currentTime = currentCandle.Timestamp;

            // Take exactly up to current candle (index i)
            var slice = primaryCandles.Take(i + 1).TakeLast(250).ToList();
            
            // Advance HTF pointers safely using CloseTime (no lookahead)
            while (idx15m + 1 < candles15m.Count && candles15m[idx15m + 1].Timestamp <= currentTime) idx15m++;
            while (idx1h + 1 < candles1h.Count && candles1h[idx1h + 1].Timestamp <= currentTime) idx1h++;

            var bias15m = CalculateMacroBias(candles15m, idx15m);
            var bias1h = CalculateMacroBias(candles1h, idx1h);

            var indicators = indicatorCalc.CalculateIndicators(slice).GetAwaiter().GetResult();
            var signal = signalGen.GenerateSignal(symbol, slice, indicators, bias15m, bias1h).GetAwaiter().GetResult();

            results[i] = new BacktestSignal(
                currentTime,
                signal.Action,
                (double)signal.Price, 
                signal.StopLoss.HasValue ? (double)signal.StopLoss.Value : null,
                signal.TakeProfit.HasValue ? (double)signal.TakeProfit.Value : null
            );
        }
        return results;
    }

    private static string CalculateMacroBias(List<Candle> candles, int index)
    {
        if (index < 50) return "Neutral";

        var closes = candles.Skip(index - 49).Take(50).Select(c => c.Close).ToList();
        var sma50 = closes.Average();
        var currentPrice = closes.Last();

        if (currentPrice > sma50 * 1.01) return "Uptrend";
        if (currentPrice < sma50 * 0.99) return "Downtrend";
        return "Neutral";
    }
} 