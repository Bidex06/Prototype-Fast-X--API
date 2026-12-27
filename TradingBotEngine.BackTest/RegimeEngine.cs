using TradingBotEngine.Core;
using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Backtest;

/// <summary>
/// Backtest for the regime strategy. Needed because the classic Engine only knows fixed stop / fixed target,
/// while the trend module exits on a channel break (no fixed target).
/// Rules: signal at candle close -> entry at NEXT candle open (+slippage); stop checked before target when both
/// are touched in one candle; gaps fill at the open; channel / time exits fill at the next open.
/// Positions still open at the end of the data are not counted (same as Engine.Run).
/// </summary>
public static class RegimeEngine
{
    private sealed class Position
    {
        public bool IsLong;
        public string Module = "";
        public double Entry;
        public double Stop;
        public double? Target;
        public double Qty;
        public int BarsHeld;
        public DateTime EntryTime;
        public double InitialQty, InitialRisk, Realized;
        public bool PartialDone;
    }

    public static BacktestResult Run(
        string symbol,
        List<Candle> candles,
        string mode,
        double riskPct,
        double feePct,
        double slippagePct,
        DateTime simulationStartDate,
        RegimeConfig? config = null)
    {
        var result = new BacktestResult();
        var cfg = config ?? new RegimeConfig();
        var gen = new RegimeSignalGenerator(cfg);

        double equity = 10000.0;
        double peak = equity;
        double maxDd = 0.0;

        int n = candles.Count;
        int window = RegimeSignalGenerator.WindowSize;
        bool longOnly = !string.Equals(mode, "both", StringComparison.OrdinalIgnoreCase);

        Position? pos = null;
        string? pendingExit = null;
        TradingSignal? pendingEntry = null;

        void Close(double rawPrice, string reason, DateTime time)
        {
            if (pos == null) return;
            double fill = pos.IsLong ? rawPrice * (1 - slippagePct) : rawPrice * (1 + slippagePct);
            double gross = pos.IsLong ? (fill - pos.Entry) * pos.Qty : (pos.Entry - fill) * pos.Qty;
            double fees = (pos.Entry * pos.Qty * feePct) + (fill * pos.Qty * feePct);
            double net = gross - fees;
            equity += net;
            double totalNet = net + pos.Realized; // includes profit already taken by a partial exit

            result.TradeList.Add(new TradeRecord
            {
                EntryTime = pos.EntryTime,
                ExitTime = time,
                Direction = pos.IsLong ? "BUY" : "SELL",
                EntryPrice = pos.Entry,
                ExitPrice = fill,
                PnL = totalNet,
                ExitReason = reason,
                Module = pos.Module
            });

            pos = null;
            if (equity > peak) peak = equity;
            double dd = peak > 0 ? (peak - equity) / peak : 0;
            if (dd > maxDd) maxDd = dd;
        }

        // "Steady" version: close part of the position at +PartialTakeProfitR, then (optionally) move the stop to breakeven.
        void TryPartial(Candle c)
        {
            if (pos == null || pos.PartialDone || !cfg.PartialTakeProfitR.HasValue) return;
            double tgt = pos.IsLong ? pos.Entry + cfg.PartialTakeProfitR.Value * pos.InitialRisk
                                    : pos.Entry - cfg.PartialTakeProfitR.Value * pos.InitialRisk;
            bool hit = pos.IsLong ? c.High >= tgt : c.Low <= tgt;
            if (!hit) return;

            double raw = pos.IsLong ? Math.Max(c.Open, tgt) : Math.Min(c.Open, tgt);
            double fill = pos.IsLong ? raw * (1 - slippagePct) : raw * (1 + slippagePct);
            double qtyPart = pos.InitialQty * Math.Clamp(cfg.PartialFraction, 0.0, 1.0);
            if (qtyPart <= 0 || qtyPart >= pos.Qty) return; // never closes the whole position here

            double gross = pos.IsLong ? (fill - pos.Entry) * qtyPart : (pos.Entry - fill) * qtyPart;
            double fees = pos.Entry * qtyPart * feePct + fill * qtyPart * feePct;
            double net = gross - fees;
            equity += net;
            pos.Realized += net;
            pos.Qty -= qtyPart;
            pos.PartialDone = true;
            if (cfg.BreakevenAfterPartial) pos.Stop = pos.Entry;
            if (equity > peak) peak = equity;
        }

        for (int i = 0; i < n; i++)
        {
            var c = candles[i];
            bool exitedThisBar = false;

            // 1. exit decided at the previous close executes at this open
            if (pos != null && pendingExit != null)
            {
                Close(c.Open, pendingExit, c.Timestamp);
                exitedThisBar = true;
            }
            pendingExit = null;

            // 2. entry decided at the previous close executes at this open
            if (pos == null && pendingEntry != null && pendingEntry.StopLoss.HasValue)
            {
                bool isLong = pendingEntry.Action == "BUY";
                double entry = isLong ? c.Open * (1 + slippagePct) : c.Open * (1 - slippagePct);
                double stop = (double)pendingEntry.StopLoss.Value;
                double dist = Math.Abs(entry - stop);
                bool stopOk = isLong ? stop < entry : stop > entry; // price gapped through the stop => skip

                if (stopOk && dist > 0 && equity > 0)
                {
                    double qty = (equity * riskPct) / dist;
                    double maxQty = (equity * 0.995) / entry;
                    if (qty > maxQty) qty = maxQty;

                    if (qty > 0)
                    {
                        pos = new Position
                        {
                            IsLong = isLong,
                            Module = pendingEntry.Pattern ?? "",
                            Entry = entry,
                            Stop = stop,
                            Target = pendingEntry.TakeProfit.HasValue ? (double)pendingEntry.TakeProfit.Value : null,
                            Qty = qty,
                            InitialQty = qty,
                            InitialRisk = dist,
                            BarsHeld = 0,
                            EntryTime = c.Timestamp
                        };
                    }
                }
            }
            pendingEntry = null;

            // 3. manage stop / target inside this candle
            if (pos != null)
            {
                if (pos.IsLong)
                {
                    if (c.Low <= pos.Stop) { Close(Math.Min(c.Open, pos.Stop), "SL", c.Timestamp); exitedThisBar = true; }
                    else if (pos.Target.HasValue && c.High >= pos.Target.Value) { Close(Math.Max(c.Open, pos.Target.Value), "TP", c.Timestamp); exitedThisBar = true; }
                }
                else
                {
                    if (c.High >= pos.Stop) { Close(Math.Max(c.Open, pos.Stop), "SL", c.Timestamp); exitedThisBar = true; }
                    else if (pos.Target.HasValue && c.Low <= pos.Target.Value) { Close(Math.Min(c.Open, pos.Target.Value), "TP", c.Timestamp); exitedThisBar = true; }
                }
                if (!exitedThisBar) TryPartial(c);
            }

            // 4. decisions at this candle's close (executed at the next open)
            if (i < window - 1 || i >= n - 1) continue;

            if (pos != null)
            {
                pos.BarsHeld++;
                var win = candles.GetRange(i - window + 1, window);
                string dir = pos.IsLong ? "BUY" : "SELL";

                if (gen.ShouldExit(dir, pos.Module, win)) pendingExit = "Channel Exit";
                else if (pos.Module == RegimeSignalGenerator.ModuleRange && pos.BarsHeld >= cfg.RangeMaxHoldBars) pendingExit = "Time Exit";
            }
            else if (!exitedThisBar && c.Timestamp >= simulationStartDate)
            {
                var win = candles.GetRange(i - window + 1, window);
                var sig = gen.Generate(symbol, win);
                if (sig.Action == "BUY" || (sig.Action == "SELL" && !longOnly))
                    pendingEntry = sig;
            }
        }

        // stats (same formulas as Engine.Run)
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
            result.MaxDrawdownPct = maxDd * 100.0;
        }

        return result;
    }
}
