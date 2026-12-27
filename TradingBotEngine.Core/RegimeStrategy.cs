using System.Globalization;
using TradingBotEngine.Core.Models;

namespace TradingBotEngine.Core;

/// <summary>What kind of market the slower "context" chart says we are in.</summary>
public enum MarketRegime
{
    Unclear = 0,
    Trending = 1,
    Ranging = 2
}

/// <summary>All tunable numbers in one place. The defaults are the standard textbook values.</summary>
public sealed class RegimeConfig
{
    /// <summary>The context chart is built by merging this many primary candles into one (6 => 4h becomes 1d).</summary>
    public int ContextFactor { get; set; } = 6;

    /// <summary>Context ADX at or above this = Trending.</summary>
    public double TrendAdxMin { get; set; } = 25.0;

    /// <summary>Context ADX below this = Ranging. Between the two = Unclear (no new trades).</summary>
    public double RangeAdxMax { get; set; } = 20.0;

    /// <summary>Trend module: enter when price closes beyond the highest high / lowest low of this many candles.</summary>
    public int DonchianEntry { get; set; } = 40;

    /// <summary>Trend module: exit when price closes beyond the opposite extreme of this many candles.</summary>
    public int DonchianExit { get; set; } = 20;

    /// <summary>Trend module: stop distance in ATRs.</summary>
    public double TrendStopAtr { get; set; } = 3.0;

    /// <summary>Range module: stop distance in ATRs.</summary>
    public double RangeStopAtr { get; set; } = 2.0;

    /// <summary>Range module: buy only if RSI is below this.</summary>
    public double RangeRsiBuyBelow { get; set; } = 35.0;

    /// <summary>Range module: sell only if RSI is above this.</summary>
    public double RangeRsiSellAbove { get; set; } = 65.0;

    /// <summary>Range module: close the trade after this many candles if neither stop nor target was hit.</summary>
    public int RangeMaxHoldBars { get; set; } = 30;

    public bool EnableTrend { get; set; } = true;

    /// <summary>
    /// "Steady" version. When set (e.g. 1.0) the simulators close PartialFraction of a position once price has moved this many R in its favour
    /// (1R = the initial stop distance) and then move the stop on the rest to breakeven. Null = off (the normal Hybrid 4H).
    /// In backtests (20 coins, 4 years) 33% at +1R with a breakeven stop raised the win rate from about 35% to about 49% and cut the profit by about 40%.
    /// </summary>
    public double? PartialTakeProfitR { get; set; } = null;
    public double PartialFraction { get; set; } = 0.33;
    public bool BreakevenAfterPartial { get; set; } = true;

    /// <summary>
    /// ON by default. The TREND module only buys when price is above its 200-candle average and only sells when price is below it
    /// (the squeeze module is not filtered). Taken from the old "Default" strategy's one useful idea.
    /// In backtests (20 coins, 4 years, 4h) it raised the portfolio profit factor from 1.24 to 1.37 and the return from +138% to +215%
    /// at the same drawdown, and it helped at every MA period tried (100 to 300).
    /// </summary>
    public bool RequireMa200Side { get; set; } = true;
    public int Ma200Period { get; set; } = 200;

    /// <summary>
    /// ON by default (this is the "hybrid"). In a sideways market (context chart ADX below RangeAdxMax) the bot waits for a
    /// quiet "squeeze" (volatility among its lowest SqueezePercentile percent of the last SqueezeLookback candles) and
    /// trades the first strong break out of the range on above-normal volume.
    /// In backtests (20 coins, about 4 years, 4h) this was the only sideways idea that made money.
    /// </summary>
    public bool EnableSqueezeBreakout { get; set; } = true;
    public double SqueezePercentile { get; set; } = 20.0;
    public int SqueezeLookback { get; set; } = 120;
    public double SqueezeVolumeMultiple { get; set; } = 1.5;
    public int SqueezeEntryChannel { get; set; } = 20;
    public double SqueezeStopAtr { get; set; } = 2.0;

    /// <summary>
    /// OFF by default: in backtests (3 coins x 395 days and 8 other coins x 210 days, 1h and 4h, fees and slippage included)
    /// the mean-reversion module lost money every time (profit factor 0.70 to 0.93). Turn it on only if a longer test says otherwise.
    /// </summary>
    public bool EnableMeanReversion { get; set; } = false;

    /// <summary>
    /// OFF by default: when the trend module was only allowed to trade in "Trending" context it did not reliably do better
    /// (profit factor 0.98 to 1.21, versus 1.28 to 1.30 ungated on 4h). The regime is still reported on every signal.
    /// When true the trend module only trades while the context chart says Trending (and in its direction).
    /// </summary>
    public bool GateTrendByRegime { get; set; } = false;
}

public sealed class RegimeInfo
{
    public MarketRegime Regime { get; init; } = MarketRegime.Unclear;

    /// <summary>+1 context price above its EMA20, -1 below, 0 unknown.</summary>
    public int Direction { get; init; }

    public double ContextAdx { get; init; }
}

/// <summary>
/// Regime-switching signal generator. No external packages, no exceptions for bad input:
/// anything it cannot evaluate safely returns a HOLD signal with a reason.
/// Always looks at the LAST <see cref="WindowSize"/> candles only, so a live bot and the backtest
/// give identical answers for the same candles. Pass candles that are already CLOSED.
/// </summary>
public sealed class RegimeSignalGenerator
{
    public const int WindowSize = 360;
    public const string ModuleTrend = "TREND_BREAKOUT";
    public const string ModuleRange = "MEAN_REVERSION";
    public const string ModuleSqueeze = "SQUEEZE_BREAKOUT";

    private const int AtrPeriod = 14;
    private const int RsiPeriod = 14;
    private const int BbPeriod = 20;
    private const double BbWidth = 2.0;
    private const int AdxPeriod = 14;
    private const int ContextEmaPeriod = 20;
    private const int MinContextBars = 30;

    private readonly RegimeConfig _cfg;

    public RegimeSignalGenerator(RegimeConfig? config = null)
    {
        _cfg = config ?? new RegimeConfig();
    }

    public RegimeConfig Config => _cfg;

    /// <summary>Drop-in async version, same shape as SignalGenerator.GenerateSignal.</summary>
    public Task<TradingSignal> GenerateSignalAsync(string symbol, List<Candle> candles)
        => Task.FromResult(Generate(symbol, candles));

    // ------------------------------------------------------------------ public API

    public RegimeInfo Classify(IReadOnlyList<Candle>? candles)
    {
        if (!TryBuild(candles, out var s)) return new RegimeInfo();
        return ClassifyInternal(s);
    }

    public TradingSignal Generate(string symbol, IReadOnlyList<Candle>? candles)
    {
        var sym = (symbol ?? string.Empty).Trim().ToUpperInvariant();

        if (!TryBuild(candles, out var s))
        {
            double lastClose = 0;
            if (candles != null && candles.Count > 0 && candles[candles.Count - 1] != null)
                lastClose = candles[candles.Count - 1].Close;
            return Hold(sym, lastClose, $"HOLD: need at least {WindowSize} valid closed candles.", "Ranging", 0, 0, 0, 0);
        }

        int last = s.C.Length - 1;
        double price = s.C[last];
        double atr = Atr(s.H, s.L, s.C)[last];
        var info = ClassifyInternal(s);
        double rsi = Rsi(s.C)[last];
        Bollinger(s.C, last, out double bbMid, out double bbUp, out double bbLow);
        string trendLabel = info.Regime == MarketRegime.Trending ? (info.Direction > 0 ? "Uptrend" : "Downtrend") : "Ranging";

        if (!double.IsFinite(atr) || atr <= 0)
            return Hold(sym, price, "HOLD: volatility (ATR) not available.", trendLabel, rsi, bbLow, bbUp, info.ContextAdx);

        string? ma200Note = null;

        // ---------------------------------------------------------- TREND / BREAKOUT MODULE
        if (_cfg.EnableTrend && (!_cfg.GateTrendByRegime || info.Regime == MarketRegime.Trending))
        {
            int n = _cfg.DonchianEntry;
            double hh = double.MinValue, ll = double.MaxValue;
            for (int i = last - n; i < last; i++)
            {
                if (s.H[i] > hh) hh = s.H[i];
                if (s.L[i] < ll) ll = s.L[i];
            }

            bool longBreak = price > hh;
            bool shortBreak = price < ll;
            if (_cfg.GateTrendByRegime)
            {
                if (info.Direction <= 0) longBreak = false;
                if (info.Direction >= 0) shortBreak = false;
            }

            if (_cfg.RequireMa200Side && s.C.Length > _cfg.Ma200Period)
            {
                double ma200 = Mean(s.C, last, _cfg.Ma200Period);
                if (longBreak && !(price > ma200)) { longBreak = false; ma200Note = $"HOLD: price broke above the {n}-candle high, but it is below the {_cfg.Ma200Period}-candle average (MA200), so the bot does not buy."; }
                if (shortBreak && !(price < ma200)) { shortBreak = false; ma200Note = $"HOLD: price broke below the {n}-candle low, but it is above the {_cfg.Ma200Period}-candle average (MA200), so the bot does not sell."; }
            }

            if (longBreak)
                return Build(sym, "BUY", price, price - _cfg.TrendStopAtr * atr, null, ModuleTrend, 70m,
                    $"TREND BUY: closed above {n}-candle high. Context ADX {info.ContextAdx:F1}. Exit on {_cfg.DonchianExit}-candle low or stop.",
                    trendLabel, rsi, bbLow, bbUp, info.ContextAdx, atr);

            if (shortBreak)
                return Build(sym, "SELL", price, price + _cfg.TrendStopAtr * atr, null, ModuleTrend, 70m,
                    $"TREND SELL: closed below {n}-candle low. Context ADX {info.ContextAdx:F1}. Exit on {_cfg.DonchianExit}-candle high or stop.",
                    trendLabel, rsi, bbLow, bbUp, info.ContextAdx, atr);
        }

        // ---------------------------------------------------------- SQUEEZE BREAKOUT MODULE (sideways market)
        if (_cfg.EnableSqueezeBreakout && info.Regime == MarketRegime.Ranging &&
            last >= _cfg.SqueezeLookback + BbPeriod && IsSqueeze(s, last) && s.V[last] > _cfg.SqueezeVolumeMultiple * Mean(s.V, last, 20))
        {
            int n = _cfg.SqueezeEntryChannel;
            double hh = double.MinValue, ll = double.MaxValue;
            for (int i = last - n; i < last; i++)
            {
                if (s.H[i] > hh) hh = s.H[i];
                if (s.L[i] < ll) ll = s.L[i];
            }

            if (price > hh)
                return Build(sym, "BUY", price, price - _cfg.SqueezeStopAtr * atr, null, ModuleSqueeze, 65m,
                    $"SQUEEZE BUY: sideways market (context ADX {info.ContextAdx:F1}), volatility squeezed, price broke above the {n}-candle high on {s.V[last] / Mean(s.V, last, 20):F1}x normal volume. Exit on {_cfg.DonchianExit}-candle low or stop.",
                    trendLabel, rsi, bbLow, bbUp, info.ContextAdx, atr);

            if (price < ll)
                return Build(sym, "SELL", price, price + _cfg.SqueezeStopAtr * atr, null, ModuleSqueeze, 65m,
                    $"SQUEEZE SELL: sideways market (context ADX {info.ContextAdx:F1}), volatility squeezed, price broke below the {n}-candle low on {s.V[last] / Mean(s.V, last, 20):F1}x normal volume. Exit on {_cfg.DonchianExit}-candle high or stop.",
                    trendLabel, rsi, bbLow, bbUp, info.ContextAdx, atr);
        }

        // ---------------------------------------------------------- MEAN REVERSION MODULE
        if (_cfg.EnableMeanReversion && info.Regime == MarketRegime.Ranging)
        {
            if (price <= bbLow && rsi < _cfg.RangeRsiBuyBelow && bbMid > price)
                return Build(sym, "BUY", price, price - _cfg.RangeStopAtr * atr, bbMid, ModuleRange, 60m,
                    $"RANGE BUY: sideways market (context ADX {info.ContextAdx:F1}), price at lower band, RSI {rsi:F1}. Target: middle band.",
                    trendLabel, rsi, bbLow, bbUp, info.ContextAdx, atr);

            if (price >= bbUp && rsi > _cfg.RangeRsiSellAbove && bbMid < price)
                return Build(sym, "SELL", price, price + _cfg.RangeStopAtr * atr, bbMid, ModuleRange, 60m,
                    $"RANGE SELL: sideways market (context ADX {info.ContextAdx:F1}), price at upper band, RSI {rsi:F1}. Target: middle band.",
                    trendLabel, rsi, bbLow, bbUp, info.ContextAdx, atr);
        }

        if (ma200Note != null)
            return Hold(sym, price, ma200Note, trendLabel, rsi, bbLow, bbUp, info.ContextAdx);

        string why = info.Regime switch
        {
            MarketRegime.Trending => "HOLD: trending market, no breakout in the trend direction.",
            MarketRegime.Ranging => _cfg.EnableSqueezeBreakout
                ? "HOLD: sideways market. Waiting for a quiet squeeze to break out on strong volume."
                : "HOLD: sideways market, price not at a band extreme.",
            _ => "HOLD: market type unclear (context ADX between the two thresholds)."
        };
        return Hold(sym, price, why, trendLabel, rsi, bbLow, bbUp, info.ContextAdx);
    }

    /// <summary>
    /// Should an OPEN position be closed now (at the next open)? direction is "BUY" or "SELL";
    /// module is the Pattern of the signal that opened it. The hard stop is NOT handled here, the exchange stop order does that.
    /// Range trades also need a time stop: close after <see cref="RegimeConfig.RangeMaxHoldBars"/> candles.
    /// </summary>
    public bool ShouldExit(string direction, string module, IReadOnlyList<Candle>? candles)
    {
        if (module != ModuleTrend && module != ModuleSqueeze) return false;
        if (!TryBuild(candles, out var s)) return false;

        int last = s.C.Length - 1;
        int m = Math.Max(2, _cfg.DonchianExit);
        double price = s.C[last];

        if (string.Equals(direction, "BUY", StringComparison.OrdinalIgnoreCase))
        {
            double lo = double.MaxValue;
            for (int i = last - m; i < last; i++) if (s.L[i] < lo) lo = s.L[i];
            return price < lo;
        }
        if (string.Equals(direction, "SELL", StringComparison.OrdinalIgnoreCase))
        {
            double hi = double.MinValue;
            for (int i = last - m; i < last; i++) if (s.H[i] > hi) hi = s.H[i];
            return price > hi;
        }
        return false;
    }

    // ------------------------------------------------------------------ internals

    private sealed class Series
    {
        public double[] O = Array.Empty<double>();
        public double[] H = Array.Empty<double>();
        public double[] L = Array.Empty<double>();
        public double[] C = Array.Empty<double>();
        public double[] V = Array.Empty<double>();
    }

    private static bool TryBuild(IReadOnlyList<Candle>? candles, out Series s)
    {
        s = new Series();
        if (candles == null || candles.Count < WindowSize) return false;

        int start = candles.Count - WindowSize;
        var o = new double[WindowSize];
        var h = new double[WindowSize];
        var l = new double[WindowSize];
        var c = new double[WindowSize];
        var v = new double[WindowSize];

        for (int i = 0; i < WindowSize; i++)
        {
            var k = candles[start + i];
            if (k == null) return false;
            if (!double.IsFinite(k.Open) || !double.IsFinite(k.High) || !double.IsFinite(k.Low) || !double.IsFinite(k.Close)) return false;
            if (k.Open <= 0 || k.High <= 0 || k.Low <= 0 || k.Close <= 0) return false;
            if (k.High < k.Low) return false;
            if (!double.IsFinite(k.Volume) || k.Volume < 0) return false;
            o[i] = k.Open; h[i] = k.High; l[i] = k.Low; c[i] = k.Close; v[i] = k.Volume;
        }

        s = new Series { O = o, H = h, L = l, C = c, V = v };
        return true;
    }

    private RegimeInfo ClassifyInternal(Series s)
    {
        int f = Math.Max(2, _cfg.ContextFactor);
        int count = s.C.Length / f;
        if (count < MinContextBars) return new RegimeInfo();

        int start = s.C.Length - count * f; // merge from the newest candle backwards, so no half-built bar
        var ch = new double[count];
        var cl = new double[count];
        var cc = new double[count];
        for (int k = 0; k < count; k++)
        {
            int a = start + k * f;
            double hi = double.MinValue, lo = double.MaxValue;
            for (int j = a; j < a + f; j++)
            {
                if (s.H[j] > hi) hi = s.H[j];
                if (s.L[j] < lo) lo = s.L[j];
            }
            ch[k] = hi; cl[k] = lo; cc[k] = s.C[a + f - 1];
        }

        double adx = Adx(ch, cl, cc)[count - 1];
        double ema = Ema(cc, ContextEmaPeriod)[count - 1];
        if (!double.IsFinite(adx) || !double.IsFinite(ema)) return new RegimeInfo();

        int dir = cc[count - 1] > ema ? 1 : cc[count - 1] < ema ? -1 : 0;

        MarketRegime regime = MarketRegime.Unclear;
        if (adx >= _cfg.TrendAdxMin && dir != 0) regime = MarketRegime.Trending;
        else if (adx < _cfg.RangeAdxMax) regime = MarketRegime.Ranging;

        return new RegimeInfo { Regime = regime, Direction = dir, ContextAdx = adx };
    }

    private static TradingSignal Build(string sym, string action, double price, double stop, double? tp, string module,
        decimal confidence, string reason, string trend, double rsi, double bbLow, double bbUp, double ctxAdx, double atr)
    {
        return new TradingSignal
        {
            Symbol = sym,
            Action = action,
            Confidence = confidence,
            Reason = reason,
            Pattern = module,
            Rsi = D(rsi),
            Trend = trend,
            Support = D(bbLow),
            Resistance = D(bbUp),
            StopLoss = D(stop),
            TakeProfit = tp.HasValue ? D(tp.Value) : null,
            Price = D(price),
            Indicators = string.Create(CultureInfo.InvariantCulture, $"module={module};contextAdx={ctxAdx:F1};atr={atr:F6}"),
            GeneratedAt = DateTime.UtcNow
        };
    }

    private static TradingSignal Hold(string sym, double price, string reason, string trend, double rsi, double bbLow, double bbUp, double ctxAdx)
    {
        return new TradingSignal
        {
            Symbol = sym,
            Action = "HOLD",
            Confidence = 50m,
            Reason = reason,
            Pattern = "None",
            Rsi = D(rsi),
            Trend = trend,
            Support = D(bbLow),
            Resistance = D(bbUp),
            StopLoss = null,
            TakeProfit = null,
            Price = D(price),
            Indicators = string.Create(CultureInfo.InvariantCulture, $"contextAdx={ctxAdx:F1}"),
            GeneratedAt = DateTime.UtcNow
        };
    }

    /// <summary>Safe double to decimal: NaN / Infinity / out-of-range become 0 instead of throwing.</summary>
    private static decimal D(double x)
    {
        if (!double.IsFinite(x)) return 0m;
        if (Math.Abs(x) > 7.9e27) return 0m;
        return (decimal)x;
    }

    // ------------------------------------------------------------------ indicator math (Wilder smoothing)

    private static double Mean(double[] x, int index, int period)
    {
        double sum = 0;
        for (int i = index - period + 1; i <= index; i++) sum += x[i];
        return sum / period;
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

    private static double[] Ema(double[] x, int period)
    {
        var r = new double[x.Length];
        if (x.Length == 0) return r;
        double a = 2.0 / (period + 1);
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

    private static double[] Atr(double[] h, double[] l, double[] c) => Rma(TrueRange(h, l, c), AtrPeriod);

    private static double[] Adx(double[] h, double[] l, double[] c)
    {
        int n = h.Length;
        var pdm = new double[n];
        var mdm = new double[n];
        for (int i = 1; i < n; i++)
        {
            double up = h[i] - h[i - 1];
            double dn = l[i - 1] - l[i];
            pdm[i] = (up > dn && up > 0) ? up : 0;
            mdm[i] = (dn > up && dn > 0) ? dn : 0;
        }

        var atr = Rma(TrueRange(h, l, c), AdxPeriod);
        var sp = Rma(pdm, AdxPeriod);
        var sm = Rma(mdm, AdxPeriod);
        var dx = new double[n];
        for (int i = 0; i < n; i++)
        {
            if (atr[i] <= 0) { dx[i] = 0; continue; }
            double pdi = 100.0 * sp[i] / atr[i];
            double mdi = 100.0 * sm[i] / atr[i];
            double sum = pdi + mdi;
            dx[i] = sum <= 0 ? 0 : 100.0 * Math.Abs(pdi - mdi) / sum;
        }
        return Rma(dx, AdxPeriod);
    }

    private static double[] Rsi(double[] c)
    {
        int n = c.Length;
        var gain = new double[n];
        var loss = new double[n];
        for (int i = 1; i < n; i++)
        {
            double d = c[i] - c[i - 1];
            gain[i] = d > 0 ? d : 0;
            loss[i] = d < 0 ? -d : 0;
        }
        var ag = Rma(gain, RsiPeriod);
        var al = Rma(loss, RsiPeriod);
        var r = new double[n];
        for (int i = 0; i < n; i++)
        {
            if (al[i] <= 0) r[i] = ag[i] > 0 ? 100.0 : 50.0;
            else r[i] = 100.0 - 100.0 / (1.0 + ag[i] / al[i]);
        }
        return r;
    }

    /// <summary>True when the Bollinger width at the last candle is within the lowest SqueezePercentile percent of the last SqueezeLookback widths.</summary>
    private bool IsSqueeze(Series s, int last)
    {
        int lookback = _cfg.SqueezeLookback;
        var widths = new double[lookback];
        for (int k = 0; k < lookback; k++)
        {
            int idx = last - lookback + 1 + k;
            Bollinger(s.C, idx, out double mid, out double up, out double low);
            widths[k] = mid > 0 ? (up - low) / mid : double.NaN;
        }
        double current = widths[lookback - 1];
        if (!double.IsFinite(current)) return false;

        var sorted = widths.Where(double.IsFinite).OrderBy(x => x).ToArray();
        if (sorted.Length < 2) return false;
        double pos = (sorted.Length - 1) * Math.Clamp(_cfg.SqueezePercentile, 0.0, 100.0) / 100.0;
        int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
        double threshold = sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
        return current <= threshold;
    }

    private static void Bollinger(double[] c, int index, out double mid, out double upper, out double lower)
    {
        double sum = 0;
        for (int i = index - BbPeriod + 1; i <= index; i++) sum += c[i];
        mid = sum / BbPeriod;
        double var = 0;
        for (int i = index - BbPeriod + 1; i <= index; i++) var += (c[i] - mid) * (c[i] - mid);
        double sd = Math.Sqrt(var / BbPeriod);
        upper = mid + BbWidth * sd;
        lower = mid - BbWidth * sd;
    }
}
