using TradingBotEngine.Backtest;

var options = Cli.Parse(args);

Console.WriteLine("=== FAST X BACKTEST TOOL ===");
Console.WriteLine($"Symbols: {string.Join(", ", options.Symbols)}");
Console.WriteLine($"Timeframes: {string.Join(", ", options.Timeframes)}");
Console.WriteLine($"Settings: {string.Join(", ", options.Settings)}");
Console.WriteLine($"Modes: {string.Join(", ", options.Modes)}");
Console.WriteLine($"Days: {options.Days}");
Console.WriteLine($"Risk: {options.Risk}% | Slippage: {options.Slippage}%");
Console.WriteLine();

Directory.CreateDirectory(options.OutDir);
var summaryResults = new List<(string Symbol, string Tf, string Setting, string Mode, BacktestResult Res)>();
var allTrades = new List<(string Symbol, string Tf, string Setting, string Mode, TradeRecord Trade)>();

var simulationStartDate = DateTime.UtcNow.AddDays(-options.Days);

foreach (var symbol in options.Symbols)
{
    foreach (var tf in options.Timeframes)
    {
        Console.WriteLine($"Fetching data for {symbol} {tf}...");
        // Add 30 days to allow for the 200-candle warmup requirement
        var candles = await Data.GetCandlesAsync(symbol, tf, options.Days + 30, options.Synthetic, options.CacheDir);
        
        var candles15m = tf == "15m" ? candles : await Data.GetCandlesAsync(symbol, "15m", options.Days + 30, options.Synthetic, options.CacheDir);
        var candles1h = tf == "1h" ? candles : await Data.GetCandlesAsync(symbol, "1h", options.Days + 30, options.Synthetic, options.CacheDir);

        if (candles.Count < 200)
        {
            Console.WriteLine($"❌ Not enough candle data for {symbol} {tf}. Skipping.");
            continue;
        }

        Console.WriteLine($"Generating signals for {symbol} {tf} ({candles.Count} candles)...");
        var signals = Signals.Generate(symbol, candles, candles15m, candles1h);

        foreach (var setting in options.Settings)
        {
            foreach (var mode in options.Modes)
            {
                double fee = (mode == "long" ? options.FeeSpot : options.FeeFutures) / 100.0;
                double slippage = options.Slippage / 100.0;
                double risk = options.Risk / 100.0;

                var res = Engine.Run(candles, signals, setting, mode, risk, fee, slippage, simulationStartDate);
                summaryResults.Add((symbol, tf, setting, mode, res));
                
                foreach (var t in res.TradeList)
                    allTrades.Add((symbol, tf, setting, mode, t));
            }
        }
    }
}

// --- REPORTING ---
Console.WriteLine("\n=== RESULTS BY RUN ===\n");
Console.WriteLine($"{"Symbol",-10} | {"TF",-4} | {"Setting",-10} | {"Mode",-6} | {"Trades",-6} | {"Win%",-6} | {"AvgWin",-8} | {"AvgLoss",-8} | {"PF",-5} | {"Return%",-8} | {"MaxDD%",-6}");
Console.WriteLine(new string('-', 110));

foreach (var r in summaryResults.OrderByDescending(x => x.Res.ProfitFactor))
{
    var res = r.Res;
    Console.WriteLine($"{r.Symbol,-10} | {r.Tf,-4} | {r.Setting,-10} | {r.Mode,-6} | {res.Trades,-6} | {res.WinRate,-6:F1} | {res.AvgWin,-8:F2} | {res.AvgLoss,-8:F2} | {res.ProfitFactor,-5:F2} | {res.ReturnPct,-8:F1} | {res.MaxDrawdownPct,-6:F1}");
}

// Summary Table
Console.WriteLine("\n=== AGGREGATED BY TIMEFRAME / SETTING / MODE (Best First) ===\n");
var aggregated = summaryResults
    .GroupBy(x => new { x.Tf, x.Setting, x.Mode })
    .Select(g => new
    {
        Tf = g.Key.Tf,
        Setting = g.Key.Setting,
        Mode = g.Key.Mode,
        Trades = g.Sum(x => x.Res.Trades),
        AvgPF = g.Average(x => x.Res.ProfitFactor),
        ProfitableCoins = g.Count(x => x.Res.ReturnPct > 0),
        TotalCoins = g.Count()
    })
    .OrderByDescending(x => x.AvgPF)
    .ToList();

Console.WriteLine($"{"TF",-4} | {"Setting",-10} | {"Mode",-6} | {"TotalTrades",-11} | {"Avg PF",-6} | {"Coins Profitable",-16}");
Console.WriteLine(new string('-', 75));
foreach (var a in aggregated)
{
    Console.WriteLine($"{a.Tf,-4} | {a.Setting,-10} | {a.Mode,-6} | {a.Trades,-11} | {a.AvgPF,-6:F2} | {a.ProfitableCoins}/{a.TotalCoins}");
}

// Evaluate Edge
var best = aggregated.FirstOrDefault();
if (best != null && best.Trades >= 30 && best.AvgPF >= 1.2 && best.ProfitableCoins >= (best.TotalCoins / 2.0))
{
    Console.WriteLine($"\n-> Worth a closer look: {best.Tf} | {best.Setting} | {best.Mode}");
}
else
{
    Console.WriteLine("\n-> No reliable edge. Do not trade this with real money.");
}

// Save CSVs
Console.WriteLine("\nSaving CSVs...");
using (var sw = new StreamWriter(Path.Combine(options.OutDir, "summary.csv")))
{
    sw.WriteLine("Symbol,Timeframe,Setting,Mode,Trades,WinRate,AvgWin,AvgLoss,ProfitFactor,ReturnPct,MaxDrawdownPct");
    foreach (var r in summaryResults)
        sw.WriteLine($"{r.Symbol},{r.Tf},{r.Setting},{r.Mode},{r.Res.Trades},{r.Res.WinRate:F1},{r.Res.AvgWin:F2},{r.Res.AvgLoss:F2},{r.Res.ProfitFactor:F2},{r.Res.ReturnPct:F1},{r.Res.MaxDrawdownPct:F1}");
}

using (var sw = new StreamWriter(Path.Combine(options.OutDir, "trades.csv")))
{
    sw.WriteLine("Symbol,Timeframe,Setting,Mode,EntryTime,ExitTime,Direction,EntryPrice,ExitPrice,PnL,ExitReason");
    foreach (var t in allTrades)
        sw.WriteLine($"{t.Symbol},{t.Tf},{t.Setting},{t.Mode},{t.Trade.EntryTime:O},{t.Trade.ExitTime:O},{t.Trade.Direction},{t.Trade.EntryPrice:F4},{t.Trade.ExitPrice:F4},{t.Trade.PnL:F2},{t.Trade.ExitReason}");
}

Console.WriteLine("Done."); 