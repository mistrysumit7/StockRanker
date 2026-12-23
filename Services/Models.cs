namespace StockRanker.Services;

/// <summary>One index member. Symbol is the NSE trading symbol (every SENSEX stock is also listed on NSE).</summary>
public sealed record Constituent(string Symbol, string Name, string Industry);

/// <summary>Settings from the "StockRanker" section of appsettings.json.</summary>
public sealed class RankerSettings
{
    public string DataSource { get; set; } = "Yahoo";
    public double CacheHours { get; set; } = 12;
    public bool RefreshOnStartup { get; set; } = true;
    public int MaxConcurrentRequests { get; set; } = 3;
    public int DelayBetweenRequestsMs { get; set; } = 400;
    public bool DownloadNifty50List { get; set; } = true;
    public Weights Weights { get; set; } = new();
    public double SectorWeight { get; set; } = 0.6;
    public int MinPeersForSectorScore { get; set; } = 3;

    public bool IsDemo => string.Equals(DataSource, "Demo", StringComparison.OrdinalIgnoreCase);
}

public sealed class Weights
{
    public double PE { get; set; } = 20;
    public double PEG { get; set; } = 20;
    public double ROE { get; set; } = 15;
    public double ROCE { get; set; } = 15;
    public double DebtToEquity { get; set; } = 15;
    public double EarningsGrowth { get; set; } = 15;
}

public sealed class KiteSettings
{
    public string ApiKey { get; set; } = "";
    public string ApiSecret { get; set; } = "";
    public string AccessToken { get; set; } = "";
}

/// <summary>One financial year's figures from the annual statements (values in rupees, EPS in rupees per share).</summary>
public sealed class AnnualFigures
{
    public DateOnly PeriodEnd { get; set; }
    public double? DilutedEps { get; set; }
    public double? NetIncome { get; set; }
    public double? Ebit { get; set; }
    public double? TotalAssets { get; set; }
    public double? CurrentLiabilities { get; set; }
    public double? TotalDebt { get; set; }
    public double? Equity { get; set; }
}

/// <summary>Everything fetched for one stock, as stored in the cache.</summary>
public sealed class RawStockData
{
    public string Symbol { get; set; } = "";
    public string Name { get; set; } = "";
    public string Sector { get; set; } = "";
    public string Industry { get; set; } = "";       // NSE industry: stocks are compared within it
    public string YahooIndustry { get; set; } = "";  // finer, e.g. "Banks - Regional"; used to spot lenders and insurers
    public string Currency { get; set; } = "INR";

    public double? Price { get; set; }
    public double? MarketCap { get; set; }
    public double? TrailingPE { get; set; }
    public double? ForwardPE { get; set; }
    public double? TrailingEps { get; set; }
    public double? ForwardEps { get; set; }

    /// <summary>Yahoo's own figures, used only where the annual statements are missing.</summary>
    public double? YahooRoe { get; set; }          // fraction, 0.18 = 18 %
    public double? YahooDebtToEquity { get; set; } // percent, 35 = 0.35
    public double? YahooPeg { get; set; }          // for reference only; not used in the score

    /// <summary>Analyst growth estimates (fractions). Long-term = Yahoo "+5y" (per-year growth over the next 5 years).</summary>
    public double? ForecastGrowthLongTerm { get; set; }
    public double? ForecastGrowthNextYear { get; set; }
    public int? AnalystCount { get; set; }

    public List<AnnualFigures> Annual { get; set; } = new();

    public string Source { get; set; } = "";
    public DateTimeOffset FetchedAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>A price candle for the chart.</summary>
public sealed record Candle(DateOnly Date, double Close);

public sealed record PriceHistory(string Symbol, string Source, DateTimeOffset FetchedAt, List<Candle> Candles, string? Error);

/// <summary>Per-metric result shown in the page: the value, its 0–100 score (null = left out) and a note.</summary>
public sealed class MetricScore
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public double? Value { get; set; }
    public string Display { get; set; } = "–";
    public double? Score { get; set; }
    public double? SectorMedian { get; set; }
    public double WeightUsed { get; set; }
    public string? Note { get; set; }
    public bool LowerIsBetter { get; set; }
}

/// <summary>A ranked stock as returned to the page.</summary>
public sealed class RankedStock
{
    public int Rank { get; set; }
    public bool InIndex { get; set; } = true;
    public string? RankContext { get; set; }    // for a searched stock: where it would stand among the index stocks
    public string Symbol { get; set; } = "";
    public string Name { get; set; } = "";
    public string Sector { get; set; } = "";
    public string Industry { get; set; } = "";
    public List<string> Indices { get; set; } = new();
    public double? Price { get; set; }
    public double? MarketCapCr { get; set; }

    public double? PE { get; set; }
    public double? TrailingEps { get; set; }
    public double? PEG { get; set; }
    public string PegBasis { get; set; } = "";
    public double? PegGrowth { get; set; }          // growth (%) that P/E was divided by
    public string PegQuality { get; set; } = "";    // Reliable | Indicative | Reference only
    public string PegBand { get; set; } = "";
    public string? PegNote { get; set; }
    public double? ROE { get; set; }
    public double? ROCE { get; set; }
    public double? DebtToEquity { get; set; }
    public double? HistoricalEpsCagr { get; set; }
    public int HistoricalYears { get; set; }
    public double? ForecastGrowth { get; set; }
    public double? ForecastNextYear { get; set; }
    public double? GrowthUsed { get; set; }
    public bool EarningsVolatile { get; set; }
    public bool IsFinancial { get; set; }

    public double? Score { get; set; }
    public double Coverage { get; set; }
    public string Tier { get; set; } = "";
    public List<MetricScore> Metrics { get; set; } = new();
    public List<string> Flags { get; set; } = new();
    public List<string> Strengths { get; set; } = new();
    public List<string> Concerns { get; set; } = new();
    public List<AnnualFigures> Annual { get; set; } = new();

    public string Source { get; set; } = "";
    public DateTimeOffset? FetchedAt { get; set; }
    public string? Error { get; set; }
}

public sealed class RankingResponse
{
    public string Index { get; set; } = "";
    public bool Demo { get; set; }
    public string DataSource { get; set; } = "";
    public DateTimeOffset? LastUpdated { get; set; }
    public DateTimeOffset? OldestData { get; set; }
    public string ConstituentsNote { get; set; } = "";
    public Weights Weights { get; set; } = new();
    public List<RankedStock> Stocks { get; set; } = new();
    public RefreshStatus Refresh { get; set; } = new();
}

public sealed class RefreshStatus
{
    public bool Running { get; set; }
    public int Done { get; set; }
    public int Total { get; set; }
    public int Failed { get; set; }
    public string? Current { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Message { get; set; }
}
