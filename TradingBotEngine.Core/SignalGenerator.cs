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
            if (candles == null || candles.Count < 2)
                throw new ArgumentException("Not enough candles provided.", nameof(candles));

            // Detect Timeframe
            var timeDiff = candles[^1].Timestamp - candles[^2].Timestamp;
            bool isLowerTimeframe = timeDiff.TotalMinutes <= 30;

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
            TryGetDecimal(indicators, "MA50", out var ma50);
            TryGetDecimal(indicators, "MA200", out var ma200);
            TryGetDecimal(indicators, "Support", out var support);
            TryGetDecimal(indicators, "Resistance", out var resistance);

            TryGetBool(indicators, "BullishRejection", out var bullishRejection);
            TryGetBool(indicators, "BearishRejection", out var bearishRejection);
            TryGetBool(indicators, "IsUptrend", out var isUptrend);
            TryGetBool(indicators, "IsDowntrend", out var isDowntrend);

            signal.Trend = isUptrend ? "Uptrend" : isDowntrend ? "Downtrend" : "Ranging";
            signal.Rsi = rsi;
            signal.Support = support;
            signal.Resistance = resistance;

            if (isLowerTimeframe)
            {
                // ==========================================
                // 15m SCALPER MODE (For Action Junkies)
                // ==========================================
                if (rsi > 55 && currentPrice > ma50 && isUptrend && bullishRejection)
                {
                    signal.Action = "BUY";
                    signal.StopLoss = currentPrice * 0.99m; 
                    signal.TakeProfit = currentPrice * 1.02m;
                    signal.Confidence = 75;
                    signal.Reason = $"15m SCALP BUY: Momentum breakout.";
                }
                else if (rsi < 45 && currentPrice < ma50 && isDowntrend && bearishRejection)
                {
                    signal.Action = "SELL";
                    signal.StopLoss = currentPrice * 1.01m; 
                    signal.TakeProfit = currentPrice * 0.98m;
                    signal.Confidence = 75;
                    signal.Reason = $"15m SCALP SELL: Momentum breakdown.";
                }
            }
            else
            {
                // ==========================================
                // 1h SWING MODE (Mean Reversion - Proven Winner)
                // ==========================================
                if (rsi < 40 && currentPrice <= support * 1.01m && bullishRejection && htf1Bias != "Downtrend")
                {
                    signal.Action = "BUY";
                    signal.StopLoss = support * 0.99m; 
                    var target = ma50 > currentPrice ? ma50 : resistance;
                    signal.TakeProfit = target > currentPrice ? target : currentPrice * 1.03m; 
                    signal.Confidence = 80;
                    signal.Reason = $"1h SWING BUY: RSI Oversold, near Support, Bullish Rejection.";
                }
                else if (rsi > 60 && currentPrice >= resistance * 0.99m && bearishRejection && htf1Bias != "Uptrend")
                {
                    signal.Action = "SELL";
                    signal.StopLoss = resistance * 1.01m;
                    var target = ma50 < currentPrice ? ma50 : support;
                    signal.TakeProfit = target < currentPrice ? target : currentPrice * 0.97m;
                    signal.Confidence = 80;
                    signal.Reason = $"1h SWING SELL: RSI Overbought, near Resistance, Bearish Rejection.";
                }
            }

            if (signal.Action == "HOLD")
            {
                signal.Reason = isLowerTimeframe 
                    ? $"15m SCALP HOLD: RSI({rsi:F1}), No momentum breakout." 
                    : $"1h SWING HOLD: RSI({rsi:F1}), waiting for extremes (RSI < 40 or > 60).";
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

        private static void TryGetBool(Dictionary<string, object> dict, string key, out bool value)
        {
            value = false;
            if (dict.TryGetValue(key, out var obj) && obj != null)
            {
                try { value = Convert.ToBoolean(obj, CultureInfo.InvariantCulture); } catch { }
            }
        }
    }
}  