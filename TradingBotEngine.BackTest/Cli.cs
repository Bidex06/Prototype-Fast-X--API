using System.Globalization;

namespace TradingBotEngine.Backtest;

public class CliOptions
{
    public List<string> Symbols { get; set; } = new() { "SOLUSDT", "ETHUSDT", "BNBUSDT", "BTCUSDT" };
    public List<string> Timeframes { get; set; } = new() { "5m", "15m", "1h" };
    public List<string> Settings { get; set; } = new() { "0.5/1.5", "1/3", "2/4", "signal" };
    public List<string> Modes { get; set; } = new() { "long", "both" };
    public int Days { get; set; } = 180;
    public double Risk { get; set; } = 1.0;
    public double FeeSpot { get; set; } = 0.10;
    public double FeeFutures { get; set; } = 0.05;
    public double Slippage { get; set; } = 0.02;
    public string OutDir { get; set; } = "backtest-results";
    public string CacheDir { get; set; } = "backtest-data";
    public bool Synthetic { get; set; } = false;
    public int MaxOpen { get; set; } = 5;
    public double MaxTotalRisk { get; set; } = 5.0;
}

public static class Cli
{
    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();
        
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string GetValue() => i + 1 < args.Length ? args[++i] : "";

            switch (arg)
            {
                case "--symbols": options.Symbols = GetValue().Split(',').Select(s => s.Trim()).ToList(); break;
                case "--timeframes": options.Timeframes = GetValue().Split(',').Select(s => s.Trim()).ToList(); break;
                case "--settings": options.Settings = GetValue().Split(',').Select(s => s.Trim()).ToList(); break;
                case "--modes": options.Modes = GetValue().Split(',').Select(s => s.Trim()).ToList(); break;
                case "--days": options.Days = int.Parse(GetValue(), CultureInfo.InvariantCulture); break;
                case "--risk": options.Risk = double.Parse(GetValue(), CultureInfo.InvariantCulture); break;
                case "--fee": 
                    var fee = double.Parse(GetValue(), CultureInfo.InvariantCulture);
                    options.FeeSpot = fee; 
                    options.FeeFutures = fee / 2.0; 
                    break;
                case "--slippage": options.Slippage = double.Parse(GetValue(), CultureInfo.InvariantCulture); break;
                case "--out": options.OutDir = GetValue(); break;
                case "--cache": options.CacheDir = GetValue(); break;
                case "--synthetic": options.Synthetic = true; break;
                case "--maxopen": options.MaxOpen = int.Parse(GetValue(), CultureInfo.InvariantCulture); break;
                case "--maxrisk": options.MaxTotalRisk = double.Parse(GetValue(), CultureInfo.InvariantCulture); break;
                case "--help":
                    Console.WriteLine("Options: --symbols --timeframes --settings --modes --days --risk --fee --slippage --out --cache --synthetic --maxopen --maxrisk");
                    Environment.Exit(0);
                    break;
            }
        }

        return options;
    }
} 