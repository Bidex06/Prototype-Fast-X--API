using System.Globalization;
using TradingBotEngine.Core;
using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Backtest;

public sealed class PortfolioOptions
{
    public double RiskPct { get; set; } = 0.01;
    public double FeePct { get; set; } = 0.0005;
    public double SlippagePct { get; set; } = 0.0002;
    public bool LongOnly { get; set; } = false;
    public DateTime StartDate { get; set; } = DateTime.MinValue;
    public PortfolioLimits Limits { get; set; } = new PortfolioLimits();
    public RegimeConfig Config { get; set; } = new RegimeConfig();
}

public sealed class PortfolioTrade
{
    public string Symbol { get; set; } = "";
    public string Timeframe { get; set; } = "";
    public TradeRecord Trade { get; set; } = new TradeRecord();
}

public sealed class PortfolioResult
{
    public List<PortfolioTrade> Trades { get; set; } = new();
    public int TradeCount { get; set; }
    public double WinRate { get; set; }
    public double ProfitFactor { get; set; }
    public double ReturnPct { get; set; }
    /// <summary>Measured on equity including open trades (marked at each candle close), so it is stricter than closed-trade drawdown.</summary>
    public double MaxDrawdownPct { get; set; }
    public int SignalsSkippedByLimits { get; set; }
}

/// <summary>
/// Many coins x many timeframes on ONE shared account. Events are processed in true time order.
/// Rules: one position per coin at a time (first signal wins; on ties the slower timeframe goes first);
/// signal at a candle close -> entry at the next open of that same timeframe; account limits from <see cref="PortfolioRiskGate"/>.
/// Positions still open at the end of the data are not counted.
/// </summary>
public static class PortfolioEngine
{
    private sealed class Pos
    {
        public string Symbol = "", Tf = "", Module = "";
        public bool IsLong;
        public double Entry, Stop, Qty, LastClose, RiskFrac, NotionalFrac;
        public double? Target;
        public int BarsHeld, EntryIndex;
        public DateTime EntryTime;
        public double InitialQty, InitialRisk, Realized;
        public bool PartialDone;
    }

    private sealed class Series
    {
        public string Symbol = "", Tf = "";
        public int TfMinutes;
        public List<Candle> C = new();
    }

    public static int TfMinutes(string tf)
    {
        if (string.IsNullOrWhiteSpace(tf) || tf.Length < 2) return int.MaxValue;
        if (!int.TryParse(tf.Substring(0, tf.Length - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n <= 0) return int.MaxValue;
        return char.ToLowerInvariant(tf[^1]) switch { 'm' => n, 'h' => n * 60, 'd' => n * 1440, 'w' => n * 10080, _ => int.MaxValue };
    }

    public static PortfolioResult Run(Dictionary<string, Dictionary<string, List<Candle>>> data, PortfolioOptions o)
    {
        var result = new PortfolioResult();
        var gen = new RegimeSignalGenerator(o.Config);
        int W = RegimeSignalGenerator.WindowSize;

        var series = new List<Series>();
        foreach (var (sym, byTf) in data)
            foreach (var (tf, candles) in byTf)
                if (candles != null && candles.Count > W + 1)
                    series.Add(new Series { Symbol = sym, Tf = tf, TfMinutes = TfMinutes(tf), C = candles });

        var events = new List<(DateTime T, int Tfm, string Sym, int S, int I)>();
        for (int s = 0; s < series.Count; s++)
            for (int i = W - 1; i < series[s].C.Count - 1; i++)
                events.Add((series[s].C[i].Timestamp, series[s].TfMinutes, series[s].Symbol, s, i));
        events = events.OrderBy(e => e.T).ThenByDescending(e => e.Tfm).ThenBy(e => e.Sym, StringComparer.Ordinal).ToList();

        double equity = 10000.0, peak = equity, maxDd = 0;
        var open = new Dictionary<string, Pos>(StringComparer.OrdinalIgnoreCase);

        void CloseAt(Pos p, double rawPrice, string reason, DateTime time)
        {
            double fill = p.IsLong ? rawPrice * (1 - o.SlippagePct) : rawPrice * (1 + o.SlippagePct);
            double gross = p.IsLong ? (fill - p.Entry) * p.Qty : (p.Entry - fill) * p.Qty;
            double fees = p.Entry * p.Qty * o.FeePct + fill * p.Qty * o.FeePct;
            double net = gross - fees;
            equity += net;
            double totalNet = net + p.Realized; // includes profit already taken by a partial exit
            result.Trades.Add(new PortfolioTrade
            {
                Symbol = p.Symbol,
                Timeframe = p.Tf,
                Trade = new TradeRecord
                {
                    EntryTime = p.EntryTime, ExitTime = time, Direction = p.IsLong ? "BUY" : "SELL",
                    EntryPrice = p.Entry, ExitPrice = fill, PnL = totalNet, ExitReason = reason, Module = p.Module
                }
            });
            open.Remove(p.Symbol);
        }

        // "Steady" version: close part of the position at +PartialTakeProfitR, then (optionally) move the stop to breakeven.
        void TryPartial(Pos p, Candle c)
        {
            var cfg = o.Config;
            if (p.PartialDone || !cfg.PartialTakeProfitR.HasValue) return;
            double tgt = p.IsLong ? p.Entry + cfg.PartialTakeProfitR.Value * p.InitialRisk
                                  : p.Entry - cfg.PartialTakeProfitR.Value * p.InitialRisk;
            bool hit = p.IsLong ? c.High >= tgt : c.Low <= tgt;
            if (!hit) return;

            double raw = p.IsLong ? Math.Max(c.Open, tgt) : Math.Min(c.Open, tgt);
            double fill = p.IsLong ? raw * (1 - o.SlippagePct) : raw * (1 + o.SlippagePct);
            double qtyPart = p.InitialQty * Math.Clamp(cfg.PartialFraction, 0.0, 1.0);
            if (qtyPart <= 0 || qtyPart >= p.Qty) return; // never closes the whole position here

            double gross = p.IsLong ? (fill - p.Entry) * qtyPart : (p.Entry - fill) * qtyPart;
            double fees = p.Entry * qtyPart * o.FeePct + fill * qtyPart * o.FeePct;
            double net = gross - fees;
            equity += net;
            p.Realized += net;
            p.Qty -= qtyPart;
            p.PartialDone = true;
            if (cfg.BreakevenAfterPartial) p.Stop = p.Entry;
        }

        foreach (var ev in events)
        {
            var sr = series[ev.S];
            var c = sr.C[ev.I];
            bool exited = false;
            open.TryGetValue(sr.Symbol, out var pos);
            bool mine = pos != null && pos.Tf == sr.Tf;

            // 1. this candle's stop / target for a position that belongs to this timeframe
            if (mine && pos!.EntryIndex < ev.I)
            {
                if (pos.IsLong)
                {
                    if (c.Low <= pos.Stop) { CloseAt(pos, Math.Min(c.Open, pos.Stop), "SL", c.Timestamp); exited = true; }
                    else if (pos.Target.HasValue && c.High >= pos.Target.Value) { CloseAt(pos, Math.Max(c.Open, pos.Target.Value), "TP", c.Timestamp); exited = true; }
                }
                else
                {
                    if (c.High >= pos.Stop) { CloseAt(pos, Math.Max(c.Open, pos.Stop), "SL", c.Timestamp); exited = true; }
                    else if (pos.Target.HasValue && c.Low <= pos.Target.Value) { CloseAt(pos, Math.Min(c.Open, pos.Target.Value), "TP", c.Timestamp); exited = true; }
                }
                if (!exited) { TryPartial(pos, c); pos.LastClose = c.Close; }
            }

            // 2. decisions at this candle's close; they execute at the next candle's open (= right now in time)
            var next = sr.C[ev.I + 1];
            if (mine && !exited && pos!.EntryIndex < ev.I)
            {
                pos.BarsHeld++;
                var win = sr.C.GetRange(ev.I - W + 1, W);
                string dir = pos.IsLong ? "BUY" : "SELL";
                if (gen.ShouldExit(dir, pos.Module, win)) CloseAt(pos, next.Open, "Channel Exit", c.Timestamp);
                else if (pos.Module == RegimeSignalGenerator.ModuleRange && pos.BarsHeld >= o.Config.RangeMaxHoldBars) CloseAt(pos, next.Open, "Time Exit", c.Timestamp);
            }
            else if (pos == null && !exited && c.Timestamp >= o.StartDate)
            {
                var win = sr.C.GetRange(ev.I - W + 1, W);
                var sig = gen.Generate(sr.Symbol, win);
                bool isBuy = sig.Action == "BUY", isSell = sig.Action == "SELL" && !o.LongOnly;
                if ((isBuy || isSell) && sig.StopLoss.HasValue && equity > 0)
                {
                    double entry = isBuy ? next.Open * (1 + o.SlippagePct) : next.Open * (1 - o.SlippagePct);
                    double stop = (double)sig.StopLoss.Value;
                    double dist = Math.Abs(entry - stop);
                    bool stopOk = isBuy ? stop < entry : stop > entry;
                    if (stopOk && dist > 0)
                    {
                        double qty = equity * o.RiskPct / dist;
                        double maxQty = equity * 0.995 / entry;
                        if (qty > maxQty) qty = maxQty;
                        double wantedNot = qty * entry / equity;
                        double wantedRisk = qty * dist / equity;

                        var info = open.Values.Select(p => new OpenPositionInfo { Symbol = p.Symbol, Timeframe = p.Tf, RiskFraction = p.RiskFrac, NotionalFraction = p.NotionalFrac }).ToList();
                        double allowed = PortfolioRiskGate.AllowedNotionalFraction(info, sr.Symbol, wantedRisk, wantedNot, o.Limits, out _);
                        if (allowed <= 0) { result.SignalsSkippedByLimits++; }
                        else
                        {
                            double scale = allowed / wantedNot;
                            qty *= scale;
                            open[sr.Symbol] = new Pos
                            {
                                Symbol = sr.Symbol, Tf = sr.Tf, Module = sig.Pattern ?? "", IsLong = isBuy,
                                Entry = entry, Stop = stop, Target = sig.TakeProfit.HasValue ? (double)sig.TakeProfit.Value : null,
                                Qty = qty, InitialQty = qty, InitialRisk = dist, LastClose = entry, RiskFrac = wantedRisk * scale, NotionalFrac = allowed,
                                BarsHeld = 0, EntryIndex = ev.I + 1, EntryTime = next.Timestamp
                            };
                        }
                    }
                }
            }

            // 3. drawdown on equity including open trades
            double mtm = equity;
            foreach (var p in open.Values) mtm += (p.IsLong ? p.LastClose - p.Entry : p.Entry - p.LastClose) * p.Qty;
            if (mtm > peak) peak = mtm;
            if (peak > 0) { double dd = (peak - mtm) / peak; if (dd > maxDd) maxDd = dd; }
        }

        result.TradeCount = result.Trades.Count;
        if (result.TradeCount > 0)
        {
            var wins = result.Trades.Where(t => t.Trade.PnL > 0).ToList();
            double gp = wins.Sum(t => t.Trade.PnL);
            double gl = Math.Abs(result.Trades.Where(t => t.Trade.PnL <= 0).Sum(t => t.Trade.PnL));
            result.WinRate = (double)wins.Count / result.TradeCount * 100.0;
            result.ProfitFactor = gl > 0 ? gp / gl : gp > 0 ? 999.0 : 0.0;
            result.ReturnPct = (equity - 10000.0) / 10000.0 * 100.0;
            result.MaxDrawdownPct = maxDd * 100.0;
        }
        return result;
    }
}

/// <summary>CLI front-end for --settings portfolio.</summary>
public static class PortfolioRunner
{
    public static async Task RunAsync(CliOptions opt, DateTime simulationStartDate, RegimeConfig? strategyConfig = null)
    {
        Console.WriteLine("=== PORTFOLIO MODE (all coins and timeframes share one account) ===");
        Console.WriteLine(strategyConfig != null && strategyConfig.PartialTakeProfitR.HasValue ? "Strategy: hybrid STEADY (takes part of the profit early, then breakeven stop)"
            : strategyConfig != null && !strategyConfig.EnableSqueezeBreakout ? "Strategy: trend breakout only"
            : strategyConfig != null && !strategyConfig.RequireMa200Side ? "Strategy: hybrid (trend breakout + squeeze breakout), no MA200 filter"
            : "Strategy: hybrid (trend breakout with MA200 direction filter + squeeze breakout)");
        var data = new Dictionary<string, Dictionary<string, List<Candle>>>(StringComparer.OrdinalIgnoreCase);
        int minWindow = RegimeSignalGenerator.WindowSize + 50;

        foreach (var sym in opt.Symbols)
        {
            foreach (var tf in opt.Timeframes)
            {
                if (PortfolioEngine.TfMinutes(tf) < 60)
                {
                    Console.WriteLine($"Skipping {sym} {tf}: timeframes under 1h lose money after fees in every test.");
                    continue;
                }
                var candles = await Data.GetCandlesAsync(sym, tf, opt.Days + 30, opt.Synthetic, opt.CacheDir);
                if (candles.Count < minWindow)
                {
                    Console.WriteLine($"Skipping {sym} {tf}: only {candles.Count} candles (need {minWindow}). Use more --days.");
                    continue;
                }
                if (!data.ContainsKey(sym)) data[sym] = new Dictionary<string, List<Candle>>();
                data[sym][tf] = candles;
            }
        }

        if (data.Count == 0) { Console.WriteLine("No usable data."); return; }

        bool longOnly = !opt.Modes.Any(m => m.Equals("both", StringComparison.OrdinalIgnoreCase));
        var po = new PortfolioOptions
        {
            RiskPct = opt.Risk / 100.0,
            FeePct = (longOnly ? opt.FeeSpot : opt.FeeFutures) / 100.0,
            SlippagePct = opt.Slippage / 100.0,
            LongOnly = longOnly,
            StartDate = simulationStartDate,
            Limits = new PortfolioLimits { MaxOpenPositions = opt.MaxOpen, MaxTotalRiskFraction = opt.MaxTotalRisk / 100.0 },
            Config = strategyConfig ?? new RegimeConfig()
        };

        var r = PortfolioEngine.Run(data, po);

        Console.WriteLine($"\nCoins: {data.Count} | Timeframes: {string.Join(",", opt.Timeframes)} | Max open: {opt.MaxOpen} | Max total risk: {opt.MaxTotalRisk}%");
        Console.WriteLine($"Trades: {r.TradeCount} | Win%: {r.WinRate:F1} | PF: {r.ProfitFactor:F2} | Return%: {r.ReturnPct:F1} | MaxDD% (incl. open trades): {r.MaxDrawdownPct:F1} | Signals skipped by limits: {r.SignalsSkippedByLimits}");

        Console.WriteLine("\n--- By timeframe ---");
        foreach (var g in r.Trades.GroupBy(t => t.Timeframe).OrderBy(g => PortfolioEngine.TfMinutes(g.Key)))
            Console.WriteLine(Line(g.Key, g.Select(x => x.Trade.PnL).ToList()));

        Console.WriteLine("\n--- By coin ---");
        foreach (var g in r.Trades.GroupBy(t => t.Symbol).OrderBy(g => g.Key))
            Console.WriteLine(Line(g.Key, g.Select(x => x.Trade.PnL).ToList()));

        Directory.CreateDirectory(opt.OutDir);
        using (var sw = new StreamWriter(Path.Combine(opt.OutDir, "portfolio-trades.csv")))
        {
            sw.WriteLine("Symbol,Timeframe,EntryTime,ExitTime,Direction,EntryPrice,ExitPrice,PnL,ExitReason,Module");
            foreach (var t in r.Trades)
                sw.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{t.Symbol},{t.Timeframe},{t.Trade.EntryTime:O},{t.Trade.ExitTime:O},{t.Trade.Direction},{t.Trade.EntryPrice:F4},{t.Trade.ExitPrice:F4},{t.Trade.PnL:F2},{t.Trade.ExitReason},{t.Trade.Module}"));
        }
        Console.WriteLine("\nSaved portfolio-trades.csv");
        Console.WriteLine(r.TradeCount >= 60 && r.ProfitFactor >= 1.2
            ? "-> Worth a closer look. Now test it on years of data before real money."
            : "-> No reliable edge in this run. Do not trade this with real money.");
    }

    private static string Line(string name, List<double> pnl)
    {
        double w = pnl.Where(x => x > 0).Sum();
        double l = Math.Abs(pnl.Where(x => x <= 0).Sum());
        double pf = l > 0 ? w / l : 0;
        double win = pnl.Count == 0 ? 0 : pnl.Count(x => x > 0) * 100.0 / pnl.Count;
        return string.Create(CultureInfo.InvariantCulture, $"{name,-10} trades={pnl.Count,4} win={win,5:F1}% PF={pf,5:F2} net={pnl.Sum(),9:F0}");
    }
}
