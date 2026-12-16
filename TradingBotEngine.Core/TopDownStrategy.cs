using System.Globalization;
using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Core;

/// <summary>Tunable numbers for the top-down strategy. Defaults implement the written rules exactly.</summary>
public sealed class TopDownConfig
{
    /// <summary>true: 1h AND 4h must agree on the direction. false: the 4h chart alone decides.</summary>
    public bool RequireBothHigherTimeframes { get; set; } = true;

    /// <summary>true: also require "broken resistance became support" (long) / "broken support became resistance" (short).</summary>
    public bool RequireSupportResistanceFlip { get; set; } = true;

    public double RsiLongMin { get; set; } = 50.0;
    public double RsiShortMax { get; set; } = 50.0;

    /// <summary>Stop distance in ATRs of the trading chart.</summary>
    public double StopAtr { get; set; } = 1.5;

    /// <summary>Target distance in ATRs of the trading chart (3.0 with a 1.5 stop = 2:1 reward to risk).</summary>
    public double TargetAtr { get; set; } = 3.0;
}

/// <summary>
/// Top-down signal generator. The 1h and 4h charts decide the market type and direction; the trading chart
/// (e.g. 30m) times the entry. Every call returns a signal whose Reason explains the decision, including what it
/// is still waiting for when the answer is HOLD. No external packages. Bad or missing data never throws: it returns HOLD.
/// Pass CLOSED candles only, oldest first.
/// </summary>
public sealed class TopDownSignalGenerator
{
    public const int EntryWindow = 250;   // closed candles needed on the trading chart
    public const int HigherWindow = 100;  // closed candles used on each of the 1h and 4h charts
    private const int MinHigherCandles = 60;

    public const string MarketTrending = "Trending";
    public const string MarketBreakout = "Breakout";
    public const string MarketSupportResistance = "Support/Resistance";
    public const string MarketRanging = "Ranging";
    public const string SetupName = "TREND_SR_RETEST";

    private readonly TopDownConfig _cfg;

    public TopDownSignalGenerator(TopDownConfig? config = null)
    {
        _cfg = config ?? new TopDownConfig();
    }

    public TopDownConfig Config => _cfg;

    public Task<TradingSignal> GenerateSignalAsync(string symbol, List<Candle> entry, List<Candle> oneHour, List<Candle> fourHour)
        => Task.FromResult(Generate(symbol, entry, oneHour, fourHour));

    public TradingSignal Generate(string symbol, IReadOnlyList<Candle>? entry, IReadOnlyList<Candle>? oneHour, IReadOnlyList<Candle>? fourHour)
    {
        var sym = (symbol ?? string.Empty).Trim().ToUpperInvariant();

        if (!TryExtract(entry, EntryWindow, out var e))
        {
            double lastClose = 0;
            if (entry != null && entry.Count > 0 && entry[entry.Count - 1] != null) lastClose = entry[entry.Count - 1].Close;
            return Hold(sym, lastClose, $"HOLD: need at least {EntryWindow} valid closed candles on the trading chart.", MarketRanging, "Ranging", 0, 0, 0);
        }

        double price = e.C[e.C.Length - 1];

        if (!TryDirection(oneHour, out int d1) || !TryDirection(fourHour, out int d4))
            return Hold(sym, price, $"HOLD: need at least {MinHigherCandles} valid closed candles on both the 1h and 4h charts.", MarketRanging, "Ranging", 0, 0, 0);

        int dir = _cfg.RequireBothHigherTimeframes ? (d1 == d4 ? d1 : 0) : d4;

        int L = e.C.Length - 1;
        double atr = Rma(TrueRange(e.H, e.L, e.C), 14)[L];
        double rsi = Rsi(e.C)[L];
        Levels(e, out double resistance, out double support);

        if (dir == 0)
        {
            string why;
            if (!_cfg.RequireBothHigherTimeframes) why = "the 4h chart shows no clear trend";
            else if (d1 == 0 && d4 == 0) why = "neither the 1h nor the 4h chart shows a clear trend";
            else if (d1 == 0) why = $"the 4h chart is {Dir(d4)} but the 1h chart shows no clear trend";
            else if (d4 == 0) why = $"the 1h chart is {Dir(d1)} but the 4h chart shows no clear trend";
            else why = $"the 1h chart is {Dir(d1)} but the 4h chart is {Dir(d4)}, they disagree";
            return Hold(sym, price, $"HOLD (Ranging Market): {why}.", MarketRanging, "Ranging", rsi, support, resistance);
        }

        if (!double.IsFinite(atr) || atr <= 0)
            return Hold(sym, price, "HOLD: volatility (ATR) not available.", MarketTrending, dir > 0 ? "Uptrend" : "Downtrend", rsi, support, resistance);

        bool up = dir > 0;
        double ma50 = Sma(e.C, L, 50);
        double low5 = double.MaxValue, high5 = double.MinValue;
        for (int i = L - 4; i <= L; i++) { if (e.L[i] < low5) low5 = e.L[i]; if (e.H[i] > high5) high5 = e.H[i]; }

        bool rsiOk = up ? rsi > _cfg.RsiLongMin : rsi < _cfg.RsiShortMax;
        bool retestOk = up ? (price > ma50 && low5 <= ma50 * 1.005) : (price < ma50 && high5 >= ma50 * 0.995);
        bool rejectionOk = false, volumeOk = false;
        for (int k = L - 2; k <= L; k++)
        {
            Rejection(e, k, out bool bull, out bool bear);
            if (up ? bull : bear) rejectionOk = true;
            if (e.V[k] > Mean(e.V, k, 20)) volumeOk = true;
        }

        double closeMax10 = double.MinValue, closeMin10 = double.MaxValue;
        for (int i = L - 9; i <= L; i++) { if (e.C[i] > closeMax10) closeMax10 = e.C[i]; if (e.C[i] < closeMin10) closeMin10 = e.C[i]; }
        bool flipOk = up
            ? (closeMax10 > resistance && low5 <= resistance * 1.005 && price > resistance)
            : (closeMin10 < support && high5 >= support * 0.995 && price < support);

        var missing = new List<string>();
        if (!rsiOk) missing.Add(up ? $"RSI above {_cfg.RsiLongMin:F0} (now {rsi:F1})" : $"RSI below {_cfg.RsiShortMax:F0} (now {rsi:F1})");
        if (!retestOk) missing.Add(up ? "a pullback to MA50 that bounces back up" : "a rally to MA50 that gets rejected back down");
        if (!rejectionOk) missing.Add(up ? "a bullish rejection candle" : "a bearish rejection candle");
        if (!volumeOk) missing.Add("a volume spike");
        if (_cfg.RequireSupportResistanceFlip && !flipOk)
            missing.Add(up ? "a broken resistance that is retested as support" : "a broken support that is retested as resistance");

        string trend = up ? "Uptrend" : "Downtrend";

        if (missing.Count == 0)
        {
            double stop = up ? price - _cfg.StopAtr * atr : price + _cfg.StopAtr * atr;
            double target = up ? price + _cfg.TargetAtr * atr : price - _cfg.TargetAtr * atr;
            string checks = up
                ? $"RSI {rsi:F1}, MA50 pullback bounced, bullish rejection candle, volume spike"
                : $"RSI {rsi:F1}, MA50 rally rejected, bearish rejection candle, volume spike";
            if (_cfg.RequireSupportResistanceFlip)
                checks += up ? ", broken resistance now acting as support" : ", broken support now acting as resistance";
            return Build(sym, up ? "BUY" : "SELL", price, stop, target, 70m,
                $"{(up ? "BUY" : "SELL")}: {trend} on 1h and 4h. {checks}.",
                trend, rsi, support, resistance, SetupName);
        }

        // Not a trade yet: say what kind of market this is and what is still missing.
        string market = MarketTrending;
        bool brokeOut = up ? price > resistance : price < support;
        bool atLevel = up ? low5 <= support * 1.005 : high5 >= resistance * 0.995;
        if (brokeOut) market = MarketBreakout;
        else if (atLevel) market = MarketSupportResistance;

        return Hold(sym, price,
            $"HOLD: {trend} on 1h and 4h ({market}). Waiting for: {string.Join("; ", missing)}.",
            market, trend, rsi, support, resistance);
    }

    // ------------------------------------------------------------------ helpers

    private static string Dir(int d) => d > 0 ? "up" : d < 0 ? "down" : "flat";

    private sealed class Bars
    {
        public double[] O = Array.Empty<double>();
        public double[] H = Array.Empty<double>();
        public double[] L = Array.Empty<double>();
        public double[] C = Array.Empty<double>();
        public double[] V = Array.Empty<double>();
    }

    private static bool TryExtract(IReadOnlyList<Candle>? src, int need, out Bars b)
    {
        b = new Bars();
        if (src == null || src.Count < need) return false;

        int start = src.Count - need;
        var o = new double[need]; var h = new double[need]; var l = new double[need]; var c = new double[need]; var v = new double[need];
        for (int i = 0; i < need; i++)
        {
            var k = src[start + i];
            if (k == null) return false;
            if (!double.IsFinite(k.Open) || !double.IsFinite(k.High) || !double.IsFinite(k.Low) || !double.IsFinite(k.Close) || !double.IsFinite(k.Volume)) return false;
            if (k.Open <= 0 || k.High <= 0 || k.Low <= 0 || k.Close <= 0 || k.Volume < 0 || k.High < k.Low) return false;
            o[i] = k.Open; h[i] = k.High; l[i] = k.Low; c[i] = k.Close; v[i] = k.Volume;
        }
        b = new Bars { O = o, H = h, L = l, C = c, V = v };
        return true;
    }

    /// <summary>+1 if the chart is in a clear uptrend, -1 clear downtrend, 0 otherwise. Uses MA50 and higher-high/higher-low structure.</summary>
    private static bool TryDirection(IReadOnlyList<Candle>? candles, out int dir)
    {
        dir = 0;
        if (!TryExtract(candles, MinHigherCandles, out var b)) return false;

        int L = b.C.Length - 1;
        double ma = Sma(b.C, L, 50);
        double recentHigh = Mean(b.H, L, 5);
        double recentLow = Mean(b.L, L, 5);
        double prevHigh = 0, prevLow = 0;
        for (int i = L - 19; i <= L - 5; i++) { prevHigh += b.H[i]; prevLow += b.L[i]; }
        prevHigh /= 15.0; prevLow /= 15.0;

        bool upStructure = recentHigh > prevHigh && recentLow > prevLow;
        bool downStructure = recentHigh < prevHigh && recentLow < prevLow;
        double price = b.C[L];

        if (price > ma && upStructure) dir = 1;
        else if (price < ma && downStructure) dir = -1;
        return true;
    }

    /// <summary>Older swing levels: highest high / lowest low of the 50 candles that ended 10 candles ago.</summary>
    private static void Levels(Bars e, out double resistance, out double support)
    {
        int L = e.C.Length - 1;
        resistance = double.MinValue; support = double.MaxValue;
        for (int i = L - 59; i <= L - 10; i++)
        {
            if (e.H[i] > resistance) resistance = e.H[i];
            if (e.L[i] < support) support = e.L[i];
        }
    }

    private static void Rejection(Bars e, int k, out bool bullish, out bool bearish)
    {
        double body = Math.Abs(e.O[k] - e.C[k]);
        double range = e.H[k] - e.L[k];
        double upper = e.H[k] - Math.Max(e.O[k], e.C[k]);
        double lower = Math.Min(e.O[k], e.C[k]) - e.L[k];
        bullish = range > 0 && lower > body * 2 && upper < body * 0.5 && e.C[k] > e.L[k] + range * 0.6;
        bearish = range > 0 && upper > body * 2 && lower < body * 0.5 && e.C[k] < e.L[k] + range * 0.4;
    }

    private static double Sma(double[] x, int index, int period) => Mean(x, index, period);

    private static double Mean(double[] x, int index, int period)
    {
        double s = 0;
        for (int i = index - period + 1; i <= index; i++) s += x[i];
        return s / period;
    }

    private static double[] Rma(double[] x, int period)
    {
        var r = new double[x.Length];
        if (x.Length == 0) return r;
        double a = 1.0 / period;
        r[0] = x[0];
        for (int i = 1; i < x.Length; i++) r[i] = r[i - 1] + (x[i] - r[i - 1]) * a;
        return r;
    }

    private static double[] TrueRange(double[] h, double[] l, double[] c)
    {
        var tr = new double[h.Length];
        for (int i = 0; i < h.Length; i++)
        {
            double r = h[i] - l[i];
            if (i > 0)
            {
                r = Math.Max(r, Math.Abs(h[i] - c[i - 1]));
                r = Math.Max(r, Math.Abs(l[i] - c[i - 1]));
            }
            tr[i] = r;
        }
        return tr;
    }

    private static double[] Rsi(double[] c)
    {
        int n = c.Length;
        var gain = new double[n]; var loss = new double[n];
        for (int i = 1; i < n; i++)
        {
            double d = c[i] - c[i - 1];
            gain[i] = d > 0 ? d : 0;
            loss[i] = d < 0 ? -d : 0;
        }
        var ag = Rma(gain, 14); var al = Rma(loss, 14);
        var r = new double[n];
        for (int i = 0; i < n; i++)
            r[i] = al[i] <= 0 ? (ag[i] > 0 ? 100.0 : 50.0) : 100.0 - 100.0 / (1.0 + ag[i] / al[i]);
        return r;
    }

    private static decimal D(double x)
    {
        if (!double.IsFinite(x)) return 0m;
        if (Math.Abs(x) > 7.9e27) return 0m;
        return (decimal)x;
    }

    private static TradingSignal Build(string sym, string action, double price, double stop, double target, decimal confidence,
        string reason, string trend, double rsi, double support, double resistance, string setup)
    {
        return new TradingSignal
        {
            Symbol = sym, Action = action, Confidence = confidence, Reason = reason, Pattern = setup, Rsi = D(rsi), Trend = trend,
            Support = D(support), Resistance = D(resistance), StopLoss = D(stop), TakeProfit = D(target), Price = D(price),
            Indicators = string.Create(CultureInfo.InvariantCulture, $"setup={setup}"),
            GeneratedAt = DateTime.UtcNow
        };
    }

    private static TradingSignal Hold(string sym, double price, string reason, string marketType, string trend, double rsi, double support, double resistance)
    {
        return new TradingSignal
        {
            Symbol = sym, Action = "HOLD", Confidence = 50m, Reason = reason, Pattern = marketType, Rsi = D(rsi), Trend = trend,
            Support = D(support), Resistance = D(resistance), StopLoss = null, TakeProfit = null, Price = D(price),
            Indicators = string.Create(CultureInfo.InvariantCulture, $"marketType={marketType}"),
            GeneratedAt = DateTime.UtcNow
        };
    }
}
