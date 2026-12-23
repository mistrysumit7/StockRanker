using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace StockRanker.Services;

/// <summary>
/// Yahoo Finance's public (unofficial, undocumented) JSON endpoints:
///   * quoteSummary (price, valuation, analyst growth estimates, sector): needs a cookie from fc.yahoo.com and a "crumb";
///   * fundamentals-timeseries (annual EPS, net income, EBIT, assets, current liabilities, debt, equity);
///   * chart (daily prices, the fallback for price history).
/// Yahoo can change or rate-limit these at any time; every call here fails softly with an error message.
/// </summary>
public sealed class YahooClient
{
    private const string Host = "https://query2.finance.yahoo.com";
    private static readonly string[] AnnualTypes =
    {
        "annualDilutedEPS", "annualBasicEPS", "annualNetIncome", "annualNetIncomeCommonStockholders", "annualEBIT",
        "annualTotalAssets", "annualCurrentLiabilities", "annualTotalDebt", "annualStockholdersEquity",
        "annualCommonStockEquity",
    };

    private readonly HttpClient _http;
    private readonly ILogger<YahooClient> _log;
    private readonly SemaphoreSlim _crumbGate = new(1, 1);
    private string? _crumb;
    private DateTimeOffset _crumbAt;

    public YahooClient(ILogger<YahooClient> log)
        : this(log, new SocketsHttpHandler
        {
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
    {
    }

    /// <summary>For tests: a handler that answers instead of Yahoo.</summary>
    internal YahooClient(ILogger<YahooClient> log, HttpMessageHandler handler)
    {
        _log = log;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
    }

    public static string ToYahooSymbol(string nseSymbol) => nseSymbol.Trim().ToUpperInvariant() + ".NS";

    /// <summary>Fetches everything the ranking needs for one NSE symbol. Never throws: problems go into Error.</summary>
    public async Task<RawStockData> GetStockAsync(Constituent stock, CancellationToken ct)
    {
        var data = new RawStockData
        {
            Symbol = stock.Symbol,
            Name = stock.Name,
            Industry = stock.Industry,
            Source = "Yahoo Finance (quoteSummary + fundamentals-timeseries)",
            FetchedAt = DateTimeOffset.UtcNow,
        };

        var errors = new List<string>();
        string ySym = ToYahooSymbol(stock.Symbol);

        try
        {
            await FillSummaryAsync(ySym, data, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or FormatException)
        {
            errors.Add($"quote summary: {ex.Message}");
        }

        try
        {
            data.Annual = await GetAnnualAsync(ySym, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or FormatException)
        {
            errors.Add($"annual statements: {ex.Message}");
        }

        data.Error = errors.Count == 0 ? null : string.Join("; ", errors);
        return data;
    }

    private async Task FillSummaryAsync(string ySym, RawStockData data, CancellationToken ct)
    {
        const string modules = "price,summaryDetail,defaultKeyStatistics,financialData,assetProfile,earningsTrend";
        JsonNode? root = null;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            string crumb = await GetCrumbAsync(forceNew: attempt > 1, ct);
            string url = $"{Host}/v10/finance/quoteSummary/{Uri.EscapeDataString(ySym)}?modules={modules}&crumb={Uri.EscapeDataString(crumb)}";
            using HttpResponseMessage response = await _http.GetAsync(url, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
            {
                continue; // crumb expired: get a new one and try once more
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new HttpRequestException("rate limited by Yahoo (HTTP 429); try Refresh again later");
            }

            string body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {Short(body)}");
            }

            root = JsonNode.Parse(body);
            break;
        }

        JsonNode? result = root?["quoteSummary"]?["result"]?[0];
        if (result is null)
        {
            string? err = root?["quoteSummary"]?["error"]?["description"]?.ToString();
            throw new InvalidOperationException(err ?? "no result");
        }

        JsonNode? price = result["price"];
        JsonNode? detail = result["summaryDetail"];
        JsonNode? stats = result["defaultKeyStatistics"];
        JsonNode? fin = result["financialData"];
        JsonNode? profile = result["assetProfile"];

        string? longName = price?["longName"]?.ToString() ?? price?["shortName"]?.ToString();
        if (!string.IsNullOrWhiteSpace(longName))
        {
            data.Name = longName.Replace(" Limited", "").Replace(" Ltd.", "").Trim();
        }

        data.Currency = price?["currency"]?.ToString() ?? "INR";
        data.Price = Raw(price?["regularMarketPrice"]) ?? Raw(fin?["currentPrice"]);
        data.MarketCap = Raw(price?["marketCap"]) ?? Raw(detail?["marketCap"]);
        data.TrailingPE = Raw(detail?["trailingPE"]);
        data.ForwardPE = Raw(detail?["forwardPE"]) ?? Raw(stats?["forwardPE"]);
        data.TrailingEps = Raw(stats?["trailingEps"]);
        data.ForwardEps = Raw(stats?["forwardEps"]);
        data.YahooPeg = Raw(stats?["pegRatio"]);
        data.YahooRoe = Raw(fin?["returnOnEquity"]);
        data.YahooDebtToEquity = Raw(fin?["debtToEquity"]);
        data.AnalystCount = (int?)Raw(fin?["numberOfAnalystOpinions"]);
        data.Sector = profile?["sector"]?.ToString() ?? "";
        string? yIndustry = profile?["industry"]?.ToString();
        if (!string.IsNullOrWhiteSpace(yIndustry))
        {
            data.YahooIndustry = yIndustry;
        }

        if (result["earningsTrend"]?["trend"] is JsonArray trend)
        {
            foreach (JsonNode? period in trend)
            {
                string? p = period?["period"]?.ToString();
                double? growth = Raw(period?["growth"]);
                if (p == "+5y") data.ForecastGrowthLongTerm = growth;
                else if (p == "+1y") data.ForecastGrowthNextYear = growth;
            }
        }
    }

    /// <summary>Annual statement lines for the last 5–6 financial years (Yahoo usually returns 4).</summary>
    private async Task<List<AnnualFigures>> GetAnnualAsync(string ySym, CancellationToken ct)
    {
        long to = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long from = DateTimeOffset.UtcNow.AddYears(-7).ToUnixTimeSeconds();
        string url = $"{Host}/ws/fundamentals-timeseries/v1/finance/timeseries/{Uri.EscapeDataString(ySym)}" +
                     $"?type={string.Join(',', AnnualTypes)}&period1={from}&period2={to}&merge=false";
        using HttpResponseMessage response = await _http.GetAsync(url, ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {Short(body)}");
        }

        var byDate = new SortedDictionary<DateOnly, AnnualFigures>();
        JsonArray? series = JsonNode.Parse(body)?["timeseries"]?["result"]?.AsArray();
        foreach (JsonNode? item in series ?? new JsonArray())
        {
            string? type = item?["meta"]?["type"]?[0]?.ToString();
            if (type is null || item?[type] is not JsonArray points)
            {
                continue;
            }

            foreach (JsonNode? point in points)
            {
                if (point is null ||
                    !DateOnly.TryParse(point["asOfDate"]?.ToString(), CultureInfo.InvariantCulture, out DateOnly date))
                {
                    continue;
                }

                double? value = Raw(point["reportedValue"]);
                if (value is null)
                {
                    continue;
                }

                if (!byDate.TryGetValue(date, out AnnualFigures? year))
                {
                    year = new AnnualFigures { PeriodEnd = date };
                    byDate[date] = year;
                }

                switch (type)
                {
                    case "annualDilutedEPS": year.DilutedEps = value; break;
                    case "annualBasicEPS": year.DilutedEps ??= value; break;
                    case "annualNetIncomeCommonStockholders": year.NetIncome = value; break;
                    case "annualNetIncome": year.NetIncome ??= value; break;
                    case "annualEBIT": year.Ebit = value; break;
                    case "annualTotalAssets": year.TotalAssets = value; break;
                    case "annualCurrentLiabilities": year.CurrentLiabilities = value; break;
                    case "annualTotalDebt": year.TotalDebt = value; break;
                    case "annualStockholdersEquity": year.Equity = value; break;
                    case "annualCommonStockEquity": year.Equity ??= value; break;
                }
            }
        }

        return byDate.Values.ToList();
    }

    /// <summary>Daily closes for the last year (the fallback when Kite is not set up).</summary>
    public async Task<PriceHistory> GetHistoryAsync(string nseSymbol, CancellationToken ct)
    {
        string ySym = ToYahooSymbol(nseSymbol);
        try
        {
            string url = $"{Host}/v8/finance/chart/{Uri.EscapeDataString(ySym)}?range=1y&interval=1d";
            using HttpResponseMessage response = await _http.GetAsync(url, ct);
            string body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return new PriceHistory(nseSymbol, "Yahoo Finance chart", DateTimeOffset.UtcNow, new(), $"HTTP {(int)response.StatusCode}");
            }

            JsonNode? result = JsonNode.Parse(body)?["chart"]?["result"]?[0];
            JsonArray? stamps = result?["timestamp"]?.AsArray();
            JsonArray? closes = result?["indicators"]?["quote"]?[0]?["close"]?.AsArray();
            var candles = new List<Candle>();
            if (stamps is not null && closes is not null)
            {
                TimeZoneInfo ist = Ist();
                for (int i = 0; i < Math.Min(stamps.Count, closes.Count); i++)
                {
                    double? close = Raw(closes[i]);
                    if (close is null || stamps[i] is null) continue;
                    DateTimeOffset when = DateTimeOffset.FromUnixTimeSeconds(stamps[i]!.GetValue<long>());
                    candles.Add(new Candle(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(when, ist).DateTime), Math.Round(close.Value, 2)));
                }
            }

            return new PriceHistory(nseSymbol, "Yahoo Finance chart", DateTimeOffset.UtcNow, candles, candles.Count == 0 ? "no prices" : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or FormatException)
        {
            return new PriceHistory(nseSymbol, "Yahoo Finance chart", DateTimeOffset.UtcNow, new(), ex.Message);
        }
    }

    private async Task<string> GetCrumbAsync(bool forceNew, CancellationToken ct)
    {
        await _crumbGate.WaitAsync(ct);
        try
        {
            if (!forceNew && _crumb is not null && DateTimeOffset.UtcNow - _crumbAt < TimeSpan.FromHours(6))
            {
                return _crumb;
            }

            // Visiting fc.yahoo.com sets the session cookie (the page itself answers 404, which is expected).
            try
            {
                using HttpResponseMessage _ = await _http.GetAsync("https://fc.yahoo.com", ct);
            }
            catch (HttpRequestException)
            {
                // The cookie usually arrives anyway; the crumb request below tells.
            }

            // The crumb endpoint wants a plain request (no "Accept: application/json").
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Host}/v1/test/getcrumb");
            using HttpResponseMessage response = await _http.SendAsync(request, ct);
            string crumb = (await response.Content.ReadAsStringAsync(ct)).Trim();
            if (!response.IsSuccessStatusCode || crumb.Length == 0 || crumb.Contains('<') || crumb.Contains('{'))
            {
                throw new HttpRequestException($"could not get a Yahoo crumb (HTTP {(int)response.StatusCode})");
            }

            _crumb = crumb;
            _crumbAt = DateTimeOffset.UtcNow;
            _log.LogInformation("Yahoo session ready.");
            return crumb;
        }
        finally
        {
            _crumbGate.Release();
        }
    }

    /// <summary>Yahoo values come as {"raw": 1.2, "fmt": "1.2"} or as plain numbers.</summary>
    private static double? Raw(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonObject obj)
        {
            return obj["raw"] is JsonValue raw && raw.TryGetValue(out double d) && double.IsFinite(d) ? d : null;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue(out double d) && double.IsFinite(d)) return d;
            if (value.TryGetValue(out string? s) &&
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) && double.IsFinite(p)) return p;
        }

        return null;
    }

    private static string Short(string body) => body.Length > 160 ? body[..160] + "..." : body;

    internal static TimeZoneInfo Ist()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
    }
}
