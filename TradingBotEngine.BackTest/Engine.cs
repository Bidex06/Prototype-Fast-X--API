using System.Globalization;
using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Backtest;

public class BacktestResult
{
    public int Trades { get; set; }
    public double WinRate { get; set; }
    public double AvgWin { get; set; }
    public double AvgLoss { get; set; }
    public double ProfitFactor { get; set; }
    public double ReturnPct { get; set; }
    public double MaxDrawdownPct { get; set; }
    public List<TradeRecord> TradeList { get; set; } = new();
}

public class TradeRecord
{
    public DateTime EntryTime { get; set; }
    public DateTime ExitTime { get; set; }
    public string Direction { get; set; } = "";
    public double EntryPrice { get; set; }
    public double ExitPrice { get; set; }
    public double PnL { get; set; }
    public string ExitReason { get; set; } = "";
    public string Module { get; set; } = "";
}

public static class Engine
{
    public static BacktestResult Run(
        List<Candle> candles,
        Dictionary<int, BacktestSignal> signals,
        string setting, 
        string mode, 
        double riskPct,
        double feePct,
        double slippagePct,
        DateTime simulationStartDate)
    {
        var result = new BacktestResult();
        double equity = 10000.0;
        double peakEquity = equity;
        double maxDrawdown = 0.0;

        var activeTrade = (TradeRecord?)null;
        bool inPosition = false;
        
        double stopDistPct = 0.0;
        double tpDistPct = 0.0;
        bool useSignalLevels = setting == "signal";

        if (!useSignalLevels)
        {
            var parts = setting.Split('/');
            stopDistPct = double.Parse(parts[0], CultureInfo.InvariantCulture) / 100.0;
            tpDistPct = double.Parse(parts[1], CultureInfo.InvariantCulture) / 100.0;
        }

        for (int i = 0; i < candles.Count - 1; i++)
        {
            var candle = candles[i];
            bool isAfterStart = candle.Timestamp >= simulationStartDate;

            // 1. Manage Open Position
            if (inPosition && activeTrade != null)
            {
                bool isLong = activeTrade.Direction == "BUY";
                double? exitPrice = null;
                string exitReason = "";

                if (isLong && candle.Low <= activeTrade.EntryPrice * (1 - stopDistPct))
                {
                    exitPrice = Math.Min(candle.Open, activeTrade.EntryPrice * (1 - stopDistPct));
                    exitReason = "SL";
                }
                else if (!isLong && candle.High >= activeTrade.EntryPrice * (1 + stopDistPct))
                {
                    exitPrice = Math.Max(candle.Open, activeTrade.EntryPrice * (1 + stopDistPct));
                    exitReason = "SL";
                }
                else if (isLong && candle.High >= activeTrade.EntryPrice * (1 + tpDistPct))
                {
                    exitPrice = Math.Max(candle.Open, activeTrade.EntryPrice * (1 + tpDistPct));
                    exitReason = "TP";
                }
                else if (!isLong && candle.Low <= activeTrade.EntryPrice * (1 - tpDistPct))
                {
                    exitPrice = Math.Min(candle.Open, activeTrade.EntryPrice * (1 - tpDistPct));
                    exitReason = "TP";
                }
                else if (signals.TryGetValue(i, out var sigAtI))
                {
                    if ((isLong && sigAtI.Action == "SELL") || (!isLong && sigAtI.Action == "BUY"))
                    {
                        exitPrice = candle.Close;
                        exitReason = "Opposite Signal";
                    }
                }

                if (exitPrice.HasValue)
                {
                    double finalExit = isLong ? exitPrice.Value * (1 - slippagePct) : exitPrice.Value * (1 + slippagePct);
                    
                    double riskAmount = equity * riskPct;
                    double entrySlipped = activeTrade.EntryPrice;
                    double stopPrice = isLong ? entrySlipped * (1 - stopDistPct) : entrySlipped * (1 + stopDistPct);
                    double actualQty = riskAmount / Math.Abs(entrySlipped - stopPrice);
                    
                    double maxQty = (equity * 0.995) / entrySlipped;
                    if (actualQty > maxQty) actualQty = maxQty;

                    double grossPnl = isLong ? (finalExit - entrySlipped) * actualQty : (entrySlipped - finalExit) * actualQty;
                    double feeCost = (entrySlipped * actualQty * feePct) + (finalExit * actualQty * feePct);
                    double netPnl = grossPnl - feeCost;

                    equity += netPnl;
                    
                    activeTrade.ExitTime = candle.Timestamp;
                    activeTrade.ExitPrice = finalExit;
                    activeTrade.PnL = netPnl;
                    activeTrade.ExitReason = exitReason;
                    
                    result.TradeList.Add(activeTrade);
                    inPosition = false;
                    activeTrade = null;

                    if (equity > peakEquity) peakEquity = equity;
                    double dd = (peakEquity - equity) / peakEquity;
                    if (dd > maxDrawdown) maxDrawdown = dd;

                    continue; 
                }
            }

            // 2. Check for signal at i (Entry at i + 1)
            if (!inPosition && isAfterStart && signals.TryGetValue(i, out var sig))
            {
                if (sig.Action != "BUY" && sig.Action != "SELL") continue;
                if (sig.Action == "SELL" && mode != "both") continue;

                if (useSignalLevels)
                {
                    if (!sig.StopLoss.HasValue || !sig.TakeProfit.HasValue) continue;

                    bool isLong = sig.Action == "BUY";
                    if (isLong && (sig.StopLoss.Value >= sig.Price || sig.TakeProfit.Value <= sig.Price)) continue;
                    if (!isLong && (sig.StopLoss.Value <= sig.Price || sig.TakeProfit.Value >= sig.Price)) continue;

                    double dist = Math.Abs(sig.Price - sig.StopLoss.Value);
                    if (dist <= 0) continue;
                    
                    stopDistPct = dist / sig.Price;
                    tpDistPct = Math.Abs(sig.TakeProfit.Value - sig.Price) / sig.Price;
                }

                inPosition = true;
                var entryCandle = candles[i + 1];
                bool isLongEntry = sig.Action == "BUY";
                double entryOpen = isLongEntry ? entryCandle.Open * (1 + slippagePct) : entryCandle.Open * (1 - slippagePct);
                
                activeTrade = new TradeRecord
                {
                    EntryTime = entryCandle.Timestamp,
                    Direction = sig.Action,
                    EntryPrice = entryOpen
                };
            }
        }

        // Compile Stats
        result.Trades = result.TradeList.Count;
        if (result.Trades > 0)
        {
            var wins = result.TradeList.Where(t => t.PnL > 0).ToList();
            var losses = result.TradeList.Where(t => t.PnL <= 0).ToList();

            result.WinRate = (double)wins.Count / result.Trades * 100.0;
            result.AvgWin = wins.Any() ? wins.Average(w => w.PnL) : 0;
            result.AvgLoss = losses.Any() ? Math.Abs(losses.Average(w => w.PnL)) : 0;

            double grossProfit = wins.Sum(w => w.PnL);
            double grossLoss = Math.Abs(losses.Sum(w => w.PnL));
            
            result.ProfitFactor = grossLoss > 0 ? grossProfit / grossLoss : grossProfit > 0 ? 999.0 : 0.0;
            result.ReturnPct = ((equity - 10000.0) / 10000.0) * 100.0;
            result.MaxDrawdownPct = maxDrawdown * 100.0;
        }

        return result;
    }
}   