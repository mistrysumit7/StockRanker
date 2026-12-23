namespace StockRanker.Services;

/// <summary>
/// Turns one stock's raw data into the five metrics, applying the PEG rules:
///   * growth is measured over a consistent 3–5 year span (EPS CAGR from the annual statements, and the analysts' long-term
///     "+5y" per-year estimate); a single exceptional year is never used on its own, and is flagged;
///   * the forecast is compared with the historical growth, and the more conservative of the two is used for PEG;
///   * PEG is not computed (so it plays no part in the score) when earnings are negative or volatile, or growth is too low
///     for the ratio to mean anything;
///   * the comparison with industry peers happens later, in <see cref="Scorer"/>.
/// </summary>
public static class Analyzer
{
    public const double MinGrowthForPeg = 0.02;        // below 2 % a year, P/E ÷ growth explodes and says nothing
    public const double VolatileStdDev = 0.35;          // std-dev of yearly EPS growth above 35 points = volatile
    public const double VolatileMaxYearMove = 0.80;     // any single year up or down by more than 80 % = volatile
    public const double SpikeGrowth = 0.40;             // latest year above 40 % and more than twice the trend = one-off

    private static readonly string[] LenderWords = { "bank", "credit", "insurance", "mortgage", "financial conglomerate", "asset management" };

    public sealed class Result
    {
        public double? PE;
        public string? PeNote;
        public double? Peg;
        public double? PegGrowth;          // the growth figure P/E was divided by (fraction)
        public string PegBasis = "";       // where that growth figure came from
        public string PegQuality = "";     // Reliable | Indicative | Reference only | "" (not calculated)
        public string PegBand = "";        // Potentially undervalued ... Potentially overvalued
        public string? PegNote;
        public double? Roe;
        public double? Roce;
        public string? RoceNote;
        public double? DebtToEquity;
        public string? DebtNote;
        public double? HistoricalCagr;
        public int HistoricalYears;
        public double? LatestYearGrowth;
        public double? Forecast;
        public double? ForecastNextYear;
        public double? GrowthUsed;
        public string GrowthBasis = "";
        public bool Volatile;
        public bool NegativeEarnings;
        public bool IsFinancial;
        public List<string> Flags = new();
    }

    public static bool IsLenderOrInsurer(RawStockData d)
    {
        string yi = d.YahooIndustry.ToLowerInvariant();
        if (yi.Length > 0)
        {
            return LenderWords.Any(yi.Contains);
        }

        return d.Industry.Equals("Financial Services", StringComparison.OrdinalIgnoreCase);
    }

    public static Result Analyze(RawStockData d)
    {
        var r = new Result { IsFinancial = IsLenderOrInsurer(d) };
        List<AnnualFigures> years = d.Annual.OrderBy(a => a.PeriodEnd).ToList();
        AnnualFigures? last = years.LastOrDefault();
        AnnualFigures? prev = years.Count >= 2 ? years[^2] : null;

        // ---- Earnings history (EPS) -------------------------------------------------------------------------------------
        List<double> eps = years.Where(y => y.DilutedEps is not null).Select(y => y.DilutedEps!.Value).TakeLast(6).ToList();
        if (eps.Count >= 2)
        {
            r.NegativeEarnings = eps.Any(e => e <= 0);
            var yearly = new List<double>();
            for (int i = 1; i < eps.Count; i++)
            {
                if (eps[i - 1] > 0) yearly.Add(eps[i] / eps[i - 1] - 1);
            }

            if (yearly.Count > 0)
            {
                r.LatestYearGrowth = yearly[^1];
            }

            double stdDev = yearly.Count >= 2 ? StdDev(yearly) : 0;
            r.Volatile = r.NegativeEarnings || yearly.Any(g => Math.Abs(g) > VolatileMaxYearMove) || stdDev > VolatileStdDev;

            // 3–5 year CAGR: needs at least 4 yearly EPS figures (3 years of growth), at most 6 (5 years).
            if (eps.Count >= 4 && eps[0] > 0 && eps[^1] > 0)
            {
                r.HistoricalYears = eps.Count - 1;
                r.HistoricalCagr = Math.Pow(eps[^1] / eps[0], 1.0 / r.HistoricalYears) - 1;
            }
            else if (eps.Count < 4)
            {
                r.Flags.Add($"Only {eps.Count} years of EPS available: no 3–5 year growth rate.");
            }

            if (r.Volatile)
            {
                r.Flags.Add(r.NegativeEarnings
                    ? "Loss in at least one recent year: PEG shown for reference only, not used in the score."
                    : $"Earnings are volatile (yearly EPS growth swings, std-dev {Pct(stdDev, 0)}): PEG shown for reference only, not used in the score.");
            }

            if (r.LatestYearGrowth is double latest && latest > SpikeGrowth &&
                (r.HistoricalCagr is null || latest > 2 * Math.Max(r.HistoricalCagr.Value, 0.01)))
            {
                r.Flags.Add($"Latest year EPS jumped {Pct(latest, 0)}, well above the multi-year trend: treated as exceptional, not used for growth.");
            }
        }
        else
        {
            r.Flags.Add("No annual EPS history available.");
        }

        // ---- P/E ------------------------------------------------------------------------------------------------------
        if (d.TrailingEps is <= 0)
        {
            r.NegativeEarnings = true;
            r.PeNote = "Loss-making over the last 12 months (negative EPS): P/E not meaningful.";
        }
        else if (d.TrailingPE is > 0)
        {
            r.PE = d.TrailingPE;
        }
        else if (d.Price is > 0 && d.TrailingEps is > 0)
        {
            r.PE = d.Price / d.TrailingEps;
        }
        else
        {
            r.PeNote = "P/E not available.";
        }

        // ---- Growth: forecast vs history; the conservative one is used ----------------------------------------------------
        r.Forecast = d.ForecastGrowthLongTerm;
        r.ForecastNextYear = d.ForecastGrowthNextYear;
        if (r.Forecast is double f && r.HistoricalCagr is double h)
        {
            r.GrowthUsed = Math.Min(f, h);
            r.GrowthBasis = f <= h ? "analyst 5-yr forecast (below history)" : $"{r.HistoricalYears}-yr historical EPS CAGR (below forecast)";
            if (f > h + 0.05 && f > h * 1.5)
                r.Flags.Add($"Analysts expect {Pct(f, 0)}/yr, far above the {Pct(h, 0)}/yr achieved over {r.HistoricalYears} years: the lower figure is used.");
            else if (h > 0 && f < h * 0.5)
                r.Flags.Add($"Analysts expect growth to slow to {Pct(f, 0)}/yr from {Pct(h, 0)}/yr historically.");
        }
        else if (r.HistoricalCagr is double hOnly)
        {
            r.GrowthUsed = hOnly;
            r.GrowthBasis = $"{r.HistoricalYears}-yr historical EPS CAGR (no long-term analyst forecast)";
        }
        else if (r.Forecast is double fOnly)
        {
            r.GrowthUsed = fOnly;
            r.GrowthBasis = "analyst 5-yr forecast (not enough history to compare)";
            r.Flags.Add("Growth rests on the analyst forecast alone; it could not be checked against 3–5 years of history.");
        }

        // ---- PEG = P/E ÷ annual EPS growth (as a percentage number: 20 % growth -> 20) ------------------------------------
        // The growth figure, in order of preference:
        //   1. 3–5 year growth (the lower of history and the analysts' 5-year estimate)  -> Reliable
        //   2. analysts' next-year EPS growth estimate                                  -> Indicative (1 year only)
        //   3. forward EPS vs last 12 months' EPS                                       -> Indicative (1 year only)
        //   4. last financial year's EPS growth                                         -> Indicative (1 year only)
        // Indicative PEG counts at half weight in the score. With negative or volatile earnings the PEG is still calculated
        // and shown, but only for reference: it plays no part in the score.
        bool stable = !r.NegativeEarnings && !r.Volatile;
        double? fwdGrowth = d.ForwardEps is > 0 && d.TrailingEps is > 0 ? d.ForwardEps / d.TrailingEps - 1 : null;
        (double Growth, string Basis, bool MultiYear)? pick = null;
        double? tooLow = null;

        if (r.GrowthUsed is double g35)
        {
            if (g35 >= MinGrowthForPeg) pick = (g35, r.GrowthBasis, true);
            else tooLow = g35; // a real 3–5 year figure says growth is negligible: a 1-year estimate must not override it
        }
        else
        {
            foreach ((double? g, string basis) in new[]
                     {
                         (r.ForecastNextYear, "analysts' next-year EPS growth estimate (1 year)"),
                         (fwdGrowth, "forward EPS vs last 12 months' EPS (1 year)"),
                         (r.LatestYearGrowth, "last financial year's EPS growth (1 year)"),
                     })
            {
                if (g is not double v) continue;
                if (v >= MinGrowthForPeg) { pick = (v, basis, false); break; }
                tooLow ??= v;
            }
        }

        if (r.PE is null)
        {
            r.PegNote = r.NegativeEarnings
                ? "Loss-making (negative EPS): P/E, and so PEG, cannot be calculated."
                : "No P/E available, so PEG cannot be calculated.";
        }
        else if (pick is { } p)
        {
            r.Peg = r.PE / (p.Growth * 100);
            r.PegGrowth = p.Growth;
            r.PegBasis = p.Basis;
            r.PegBand = Band(r.Peg.Value);
            if (!stable)
            {
                r.PegQuality = "Reference only";
                r.PegNote = r.NegativeEarnings
                    ? "Shown for reference only: a loss in a recent year makes PEG unreliable, so it is not used in the score."
                    : "Shown for reference only: earnings are volatile, so PEG is not used in the score.";
            }
            else if (p.MultiYear)
            {
                r.PegQuality = "Reliable";
            }
            else
            {
                r.PegQuality = "Indicative";
                r.PegNote = "Based on a 1-year growth figure (no 3–5 year growth available): counts at half weight in the score.";
            }
        }
        else if (tooLow is double low)
        {
            r.PegNote = $"EPS growth is {Pct(low, 1)} a year: at 2 % or less (or negative), P/E ÷ growth gives no meaningful PEG.";
        }
        else
        {
            r.PegNote = "No EPS growth figure available (no EPS history or analyst estimate from the data source), so PEG cannot be calculated.";
        }

        // ---- ROE -------------------------------------------------------------------------------------------------------
        if (last?.NetIncome is double ni && last.Equity is double eq && eq > 0)
        {
            double avgEquity = prev?.Equity is double pe && pe > 0 ? (eq + pe) / 2 : eq;
            r.Roe = ni / avgEquity;
        }
        else if (d.YahooRoe is double yroe)
        {
            r.Roe = yroe;
        }

        // ---- ROCE and debt (not meaningful for banks, NBFCs and insurers) -----------------------------------------------
        if (r.IsFinancial)
        {
            r.RoceNote = "Not used for lenders and insurers (borrowing is their raw material).";
            r.DebtNote = r.RoceNote;
        }
        else
        {
            if (last?.Ebit is double ebit && last.TotalAssets is double ta && last.CurrentLiabilities is double cl && ta - cl > 0)
            {
                r.Roce = ebit / (ta - cl);
            }
            else
            {
                r.RoceNote = "EBIT or balance-sheet figures not available.";
            }

            if (last?.Equity is double eq2 && eq2 <= 0)
            {
                r.DebtNote = "Negative shareholders' equity.";
            }
            else if (last?.Equity is double eq3 && last.TotalDebt is double debt)
            {
                r.DebtToEquity = debt / eq3;
            }
            else if (last?.Equity is double && last.TotalDebt is null)
            {
                r.DebtToEquity = 0; // no debt line reported
                r.DebtNote = "No debt reported.";
            }
            else if (d.YahooDebtToEquity is double yde)
            {
                r.DebtToEquity = yde / 100;
            }
        }

        return r;
    }

    /// <summary>The usual screening bands for PEG (guidelines, not valuation rules).</summary>
    public static string Band(double peg) => peg switch
    {
        < 0.5 => "Potentially undervalued",
        < 1.0 => "Attractive valuation",
        < 1.5 => "Reasonably valued",
        <= 2.0 => "Relatively expensive",
        _ => "Potentially overvalued",
    };

    /// <summary>0.197 → "19.7%" (no space, whatever the server's culture).</summary>
    private static string Pct(double? fraction, int decimals) =>
        fraction is double f ? (f * 100).ToString(decimals == 0 ? "0" : "0.0", System.Globalization.CultureInfo.InvariantCulture) + "%" : "–";

    private static double StdDev(List<double> values)
    {
        double mean = values.Average();
        return Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1));
    }
}
