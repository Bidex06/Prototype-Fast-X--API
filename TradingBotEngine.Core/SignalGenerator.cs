using System.Globalization;
using System.Text.Json;
using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Core   
{
    public class SignalGenerator
    {
        public Task<TradingSignal> GenerateSignal(
            string symbol,
            List<Candle> candles,
            Dictionary<string, object> indicators,
            string htf1Bias = "Neutral",
            string htf2Bias = "Neutral")
        {
            if (candles == null || candles.Count == 0)
                throw new ArgumentException("No candles provided.", nameof(candles));

            var currentPrice = (decimal)candles[^1].Close;
            var signal = new TradingSignal
            {
                Symbol = symbol.Trim().ToUpperInvariant(),
                GeneratedAt = DateTime.UtcNow,
                Price = currentPrice,
                Action = "HOLD",
                Confidence = 50,
                Reason = "Analyzing...",
                Pattern = "None",
                Trend = "Ranging"
            };

            TryGetDecimal(indicators, "RSI", out var rsi);
            TryGetDecimal(indicators, "MA200", out var ma200);
            TryGetDecimal(indicators, "ATR", out var atr);
            TryGetDecimal(indicators, "BBUpper", out var bbUpper);
            TryGetDecimal(indicators, "BBLower", out var bbLower);
            TryGetDecimal(indicators, "BBMiddle", out var bbMiddle);

            signal.Rsi = rsi;
            signal.Support = bbLower;
            signal.Resistance = bbUpper;
            signal.Trend = currentPrice > ma200 ? "Uptrend" : "Downtrend";

            // Calculate dynamic stops based on market volatility
            var stopDistance = atr * 1.5m;
            if (stopDistance == 0) stopDistance = currentPrice * 0.02m; // fallback

            // ==========================================
            // BUY LOGIC (Works in Uptrends & Sideways)
            // ==========================================
            // 1. Price is above the 200 MA (Macro Trend is UP)
            // 2. Price dips to the Lower Bollinger Band
            // 3. RSI is Oversold (< 40)
            if (currentPrice > ma200 && currentPrice <= bbLower * 1.005m && rsi < 40)
            {
                signal.Action = "BUY";
                signal.StopLoss = currentPrice - stopDistance;
                signal.TakeProfit = bbMiddle > currentPrice ? bbMiddle : currentPrice + (stopDistance * 2); 
                signal.Confidence = 85;
                signal.Reason = $"HYBRID BUY: Macro Uptrend, Price at Lower Bollinger Band, RSI({rsi:F1}) Oversold.";
            }
            // ==========================================
            // SELL LOGIC (Works in Downtrends & Sideways)
            // ==========================================
            // 1. Price is below the 200 MA (Macro Trend is DOWN)
            // 2. Price rallies to the Upper Bollinger Band
            // 3. RSI is Overbought (> 60)
            else if (currentPrice < ma200 && currentPrice >= bbUpper * 0.995m && rsi > 60)
            {
                signal.Action = "SELL";
                signal.StopLoss = currentPrice + stopDistance;
                signal.TakeProfit = bbMiddle < currentPrice ? bbMiddle : currentPrice - (stopDistance * 2);
                signal.Confidence = 85;
                signal.Reason = $"HYBRID SELL: Macro Downtrend, Price at Upper Bollinger Band, RSI({rsi:F1}) Overbought.";
            }
            else
            {
                signal.Action = "HOLD";
                signal.Confidence = 50;
                signal.Reason = $"HOLD: Price not at Bollinger Bands or RSI not extreme. RSI: {rsi:F1}.";
            }

            return Task.FromResult(signal);
        }

        private static void TryGetDecimal(Dictionary<string, object> dict, string key, out decimal value)
        {
            value = 0m;
            if (dict.TryGetValue(key, out var obj) && obj != null)
            {
                try { value = Convert.ToDecimal(obj, CultureInfo.InvariantCulture); } catch { }
            }
        }
    }
}       