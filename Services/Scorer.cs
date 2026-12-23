namespace StockRanker.Services;

/// <summary>
/// Scores every stock 0–100 on each metric by where it stands among its industry peers (NSE industry) and among all stocks,
/// then combines the metric scores with the weights. Metrics that are ruled out for a stock (PEG with negative or volatile
/// earnings, ROCE and debt for lenders) or missing have their weight shared among the others; "coverage" says how much of
/// the intended weight had real data behind it.
/// </summary>
public static class Scorer
{
    public const double HighPriority = 65;
    public const double WorthALook = 50;
    public const double MinCoverage = 0.6;

    private sealed record MetricDef(string Key, string Label, bool LowerIsBetter, Func<Weights, double> Weight);

    private static readonly MetricDef[] Defs =
    {
        new("PE", "P/E", true, w => w.PE),
        new("PEG", "PEG", true, w => w.PEG),
        new("ROE", "ROE", false, w => w.ROE),
        new("ROCE", "ROCE", false, w => w.ROCE),
        new("DebtToEquity", "Debt / Equity", true, w => w.DebtToEquity),
        new("EarningsGrowth", "Earnings growth (3–5 yr)", false, w => w.EarningsGrowth),
    };

    private sealed class Row
    {
        public required RawStockData Raw;
        public required Analyzer.Result A;
        public required List<string> Indices;
        public readonly Dictionary<string, double?> Values = new();
        public readonly Dictionary<string, string?> Notes = new();
        public readonly HashSet<string> NotApplicable = new();
        public readonly HashSet<string> ForcedZero = new();
        public readonly Dictionary<string, double> WeightFactor = new(); // e.g. 0.5 for an indicative (1-year) PEG
    }

    public static List<RankedStock> Rank(
        IEnumerable<(RawStockData Raw, List<string> Indices)> stocks, Weights weights, double sectorWeight, int minPeers)
    {
        List<Row> rows = stocks.Select(s => Build(s.Raw, s.Indices)).ToList();

        var ranked = new List<RankedStock>();
        foreach (Row row in rows)
        {
            RankedStock rs = ToRanked(row);
            double weightTotal = 0, weightApplicable = 0, weightUsed = 0, sum = 0;

            foreach (MetricDef def in Defs)
            {
                double w = Math.Max(0, def.Weight(weights)) * row.WeightFactor.GetValueOrDefault(def.Key, 1.0);
                weightTotal += w;
                double? value = row.Values[def.Key];
                var metric = new MetricScore
                {
                    Key = def.Key,
                    Label = def.Label,
                    Value = value,
                    Display = Format(def.Key, value),
                    LowerIsBetter = def.LowerIsBetter,
                    Note = row.Notes.GetValueOrDefault(def.Key),
                };

                List<Row> peers = rows.Where(o => o.Raw.Industry == row.Raw.Industry && Eligible(o, def.Key)).ToList();
                metric.SectorMedian = Median(peers.Select(p => p.Values[def.Key]!.Value));

                if (row.NotApplicable.Contains(def.Key))
                {
                    metric.Score = null; // ruled out by design: weight goes to the other metrics
                }
                else
                {
                    weightApplicable += w;
                    if (row.ForcedZero.Contains(def.Key))
                    {
                        metric.Score = 0;
                    }
                    else if (value is double v)
                    {
                        List<double> universe = rows.Where(o => Eligible(o, def.Key)).Select(o => o.Values[def.Key]!.Value).ToList();
                        double score = Percentile(v, universe, def.LowerIsBetter);
                        if (peers.Count >= minPeers)
                        {
                            double sectorScore = Percentile(v, peers.Select(p => p.Values[def.Key]!.Value).ToList(), def.LowerIsBetter);
                            score = sectorWeight * sectorScore + (1 - sectorWeight) * score;
                        }

                        // PEG also has absolute meaning (the usual bands), so half its score comes from the band it is in:
                        // a PEG of 2.5 must not look good just because its peers are even dearer.
                        if (def.Key == "PEG")
                        {
                            score = 0.5 * score + 0.5 * BandScore(v);
                            metric.Note = AppendNote(metric.Note, "Score: half from the PEG band, half from the comparison with peers.");
                        }

                        if (def.Key == "EarningsGrowth" && row.A.Volatile)
                        {
                            score *= 0.5;
                            metric.Note = AppendNote(metric.Note, "Score halved: earnings are volatile.");
                        }

                        metric.Score = Math.Round(score, 1);
                    }
                }

                if (metric.Score is double s)
                {
                    metric.WeightUsed = w;
                    weightUsed += w;
                    sum += w * s;
                }

                rs.Metrics.Add(metric);
            }

            rs.Coverage = weightApplicable > 0 ? Math.Round(weightUsed / weightApplicable, 2) : 0;
            rs.Score = weightUsed > 0 ? Math.Round(sum / weightUsed, 1) : null;
            foreach (MetricScore m in rs.Metrics.Where(m => m.WeightUsed > 0))
            {
                m.WeightUsed = Math.Round(m.WeightUsed / weightUsed * 100, 1); // share of this stock's score, in %
            }

            rs.Tier = rs.Score is null || rs.Coverage < MinCoverage ? "Insufficient data"
                : rs.Score >= HighPriority ? "High priority"
                : rs.Score >= WorthALook ? "Worth a look"
                : "Lower priority";

            foreach (MetricScore m in rs.Metrics.Where(m => m.Score is not null))
            {
                if (m.Score >= 75) rs.Strengths.Add($"{m.Label} {m.Display} (better than most peers)");
                else if (m.Score <= 25) rs.Concerns.Add($"{m.Label} {m.Display} (weaker than most peers)");
            }

            if (rs.Coverage < MinCoverage)
            {
                rs.Concerns.Add($"Only {rs.Coverage * 100:0}% of the score has data behind it: ranked last until the data is complete.");
            }

            ranked.Add(rs);
        }

        int rank = 1;
        foreach (RankedStock rs in ranked
                     .OrderBy(r => r.Tier == "Insufficient data" ? 1 : 0)
                     .ThenByDescending(r => r.Score ?? -1)
                     .ThenBy(r => r.Symbol))
        {
            rs.Rank = rank++;
        }

        return ranked.OrderBy(r => r.Rank).ToList();
    }

    private static Row Build(RawStockData raw, List<string> indices)
    {
        Analyzer.Result a = Analyzer.Analyze(raw);
        var row = new Row { Raw = raw, A = a, Indices = indices };

        row.Values["PE"] = a.PE;
        row.Notes["PE"] = a.PeNote;
        if (a.PE is null && a.NegativeEarnings) row.ForcedZero.Add("PE"); // a loss is the worst valuation, not a missing one

        row.Values["PEG"] = a.Peg;
        row.Notes["PEG"] = a.Peg is null
            ? a.PegNote
            : $"P/E {a.PE:0.0} ÷ growth {a.PegGrowth * 100:0.0} = {a.Peg:0.00} ({a.PegBand}). Growth from {a.PegBasis}." +
              (a.PegNote is null ? "" : " " + a.PegNote);
        if (a.Peg is null || a.PegQuality == "Reference only")
        {
            row.NotApplicable.Add("PEG"); // no PEG-based conclusion with negative or volatile earnings
        }
        else if (a.PegQuality == "Indicative")
        {
            row.WeightFactor["PEG"] = 0.5;
        }

        row.Values["ROE"] = a.Roe is double roe ? roe * 100 : null;
        row.Values["ROCE"] = a.Roce is double roce ? roce * 100 : null;
        row.Notes["ROCE"] = a.RoceNote;
        row.Values["DebtToEquity"] = a.DebtToEquity;
        row.Notes["DebtToEquity"] = a.DebtNote;
        if (a.IsFinancial)
        {
            row.NotApplicable.Add("ROCE");
            row.NotApplicable.Add("DebtToEquity");
        }
        else if (a.DebtNote == "Negative shareholders' equity.")
        {
            row.ForcedZero.Add("DebtToEquity");
        }

        row.Values["EarningsGrowth"] = a.GrowthUsed is double g ? g * 100 : null;
        row.Notes["EarningsGrowth"] = a.GrowthUsed is null ? "No 3–5 year growth figure." : $"Basis: {a.GrowthBasis}.";
        return row;
    }

    private static bool Eligible(Row row, string key) =>
        row.Values[key] is not null && !row.NotApplicable.Contains(key) && !row.ForcedZero.Contains(key);

    /// <summary>Score for the PEG band: below 0.5 = 100, 0.5–1 = 85, 1–1.5 = 65, 1.5–2 = 40, above 2 = 15.</summary>
    public static double BandScore(double peg) => peg switch
    {
        < 0.5 => 100,
        < 1.0 => 85,
        < 1.5 => 65,
        <= 2.0 => 40,
        _ => 15,
    };

    /// <summary>Mid-rank percentile of value within values, as 0–100 where 100 is best.</summary>
    public static double Percentile(double value, IReadOnlyCollection<double> values, bool lowerIsBetter)
    {
        int n = values.Count;
        if (n <= 1) return 50;
        int below = values.Count(v => v < value);
        int equal = values.Count(v => v == value);
        double p = (below + 0.5 * Math.Max(equal - 1, 0)) / (n - 1); // 0 = lowest, 1 = highest
        p = Math.Clamp(p, 0, 1);
        return 100 * (lowerIsBetter ? 1 - p : p);
    }

    private static double? Median(IEnumerable<double> values)
    {
        List<double> sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return null;
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static RankedStock ToRanked(Row row)
    {
        Analyzer.Result a = row.A;
        RawStockData d = row.Raw;
        return new RankedStock
        {
            Symbol = d.Symbol,
            Name = d.Name,
            Sector = d.Industry,
            Industry = string.IsNullOrEmpty(d.YahooIndustry) ? d.Sector : d.YahooIndustry,
            Indices = row.Indices,
            Price = d.Price,
            MarketCapCr = d.MarketCap is double mc ? Math.Round(mc / 1e7, 0) : null,
            PE = Round(a.PE, 1),
            TrailingEps = Round(d.TrailingEps, 2),
            PEG = Round(a.Peg, 2),
            PegBasis = a.Peg is null ? a.PegNote ?? "" : a.PegBasis,
            PegGrowth = a.PegGrowth is double pg ? Math.Round(pg * 100, 1) : null,
            PegQuality = a.PegQuality,
            PegBand = a.PegBand,
            PegNote = a.PegNote,
            ROE = a.Roe is double roe ? Math.Round(roe * 100, 1) : null,
            ROCE = a.Roce is double roce ? Math.Round(roce * 100, 1) : null,
            DebtToEquity = Round(a.DebtToEquity, 2),
            HistoricalEpsCagr = a.HistoricalCagr is double h ? Math.Round(h * 100, 1) : null,
            HistoricalYears = a.HistoricalYears,
            ForecastGrowth = a.Forecast is double f ? Math.Round(f * 100, 1) : null,
            ForecastNextYear = a.ForecastNextYear is double fn ? Math.Round(fn * 100, 1) : null,
            GrowthUsed = a.GrowthUsed is double g ? Math.Round(g * 100, 1) : null,
            EarningsVolatile = a.Volatile,
            IsFinancial = a.IsFinancial,
            Flags = a.Flags.ToList(),
            Annual = d.Annual,
            Source = d.Source,
            FetchedAt = d.FetchedAt == default ? null : d.FetchedAt,
            Error = d.Error,
        };
    }

    private static string Format(string key, double? v) => v is not double x ? "–" : key switch
    {
        "PE" => $"{x:0.0}",
        "PEG" => $"{x:0.00}",
        "DebtToEquity" => $"{x:0.00}",
        _ => $"{x:0.0}%",
    };

    private static double? Round(double? v, int digits) => v is double x ? Math.Round(x, digits) : null;

    private static string AppendNote(string? note, string extra) => string.IsNullOrEmpty(note) ? extra : $"{note} {extra}";
}
