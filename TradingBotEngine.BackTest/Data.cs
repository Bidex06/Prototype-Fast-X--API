using System.Globalization;
using System.Text.Json;
using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Backtest;

public static class Data
{
    private static readonly HttpClient _http = new HttpClient();

    public static async Task<List<Candle>> GetCandlesAsync(string symbol, string interval, int days, bool synthetic, string cacheDir)
    {
        if (synthetic) return GenerateSyntheticData(days, interval);

        Directory.CreateDirectory(cacheDir);
        var cacheFile = Path.Combine(cacheDir, $"{symbol}_{interval}_{days}d.csv");

        if (File.Exists(cacheFile))
        {
            var cached = LoadFromCsv(cacheFile);
            if (cached.Count > 0) return cached;
        }

        var candles = new List<Candle>();
        var endTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var startTime = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
        
        long currentEnd = endTime;
        Console.WriteLine($"Downloading {symbol} {interval} for {days} days...");

        try
        {
            while (currentEnd > startTime)
            {
                var url = $"https://data-api.binance.vision/api/v3/klines?symbol={symbol}&interval={interval}&limit=1000&endTime={currentEnd}";
                var res = await _http.GetStringAsync(url);
                using var doc = JsonDocument.Parse(res);
                var root = doc.RootElement;

                if (root.GetArrayLength() == 0) break;

                var batch = new List<Candle>();
                foreach (var k in root.EnumerateArray())
                {
                    var closeTime = k[6].GetInt64();
                    batch.Add(new Candle
                    {
                        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(closeTime).UtcDateTime,
                        Open = double.Parse(k[1].GetString()!, CultureInfo.InvariantCulture),
                        High = double.Parse(k[2].GetString()!, CultureInfo.InvariantCulture),
                        Low = double.Parse(k[3].GetString()!, CultureInfo.InvariantCulture),
                        Close = double.Parse(k[4].GetString()!, CultureInfo.InvariantCulture),
                        Volume = double.Parse(k[5].GetString()!, CultureInfo.InvariantCulture)
                    });
                }

                candles.InsertRange(0, batch);
                currentEnd = root[0][0].GetInt64() - 1;
                await Task.Delay(100); // Rate limit
            }

            var cutoff = DateTime.UtcNow.AddDays(-days);
            candles = candles.Where(c => c.Timestamp >= cutoff).OrderBy(c => c.Timestamp).ToList();

            SaveToCsv(cacheFile, candles);
            return candles;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\n❌ Failed to download data: {ex.Message}");
            return new List<Candle>();
        }
    }

    private static void SaveToCsv(string path, List<Candle> candles)
    {
        using var writer = new StreamWriter(path);
        writer.WriteLine("Timestamp,Open,High,Low,Close,Volume");
        foreach (var c in candles)
            writer.WriteLine($"{c.Timestamp:O},{c.Open.ToString(CultureInfo.InvariantCulture)},{c.High.ToString(CultureInfo.InvariantCulture)},{c.Low.ToString(CultureInfo.InvariantCulture)},{c.Close.ToString(CultureInfo.InvariantCulture)},{c.Volume.ToString(CultureInfo.InvariantCulture)}");
    }

    private static List<Candle> LoadFromCsv(string path)
    {
        var list = new List<Candle>();
        using var reader = new StreamReader(path);
        reader.ReadLine(); // header
        while (!reader.EndOfStream)
        {
            var parts = reader.ReadLine()!.Split(',');
            list.Add(new Candle
            {
                Timestamp = DateTime.Parse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                Open = double.Parse(parts[1], CultureInfo.InvariantCulture),
                High = double.Parse(parts[2], CultureInfo.InvariantCulture),
                Low = double.Parse(parts[3], CultureInfo.InvariantCulture),
                Close = double.Parse(parts[4], CultureInfo.InvariantCulture),
                Volume = double.Parse(parts[5], CultureInfo.InvariantCulture)
            });
        }
        return list;
    }

    private static List<Candle> GenerateSyntheticData(int days, string interval)
    {
        var list = new List<Candle>();
        var time = DateTime.UtcNow.AddDays(-days);
        var random = new Random(42);
        double price = 100.0;
        
        int minutes = interval switch { "5m" => 5, "15m" => 15, "1h" => 60, _ => 60 };
        int totalCandles = (days * 24 * 60) / minutes;

        for (int i = 0; i < totalCandles; i++)
        {
            var open = price;
            var change = (random.NextDouble() - 0.50) * 0.02; 
            var close = price * (1 + change);
            
            if (close < 10) close = 10;
            if (close > 10000) close = 10000;

            var high = Math.Max(open, close) * (1 + random.NextDouble() * 0.005);
            var low = Math.Min(open, close) * (1 - random.NextDouble() * 0.005);
            var vol = random.Next(100, 1000);

            list.Add(new Candle
            {
                Timestamp = time.AddMinutes(minutes), // Use close time to match Binance
                Open = Math.Round(open, 4),
                High = Math.Round(high, 4),
                Low = Math.Round(low, 4),
                Close = Math.Round(close, 4),
                Volume = vol
            });

            price = close;
            time = time.AddMinutes(minutes);
        }
        return list;
    }
} 