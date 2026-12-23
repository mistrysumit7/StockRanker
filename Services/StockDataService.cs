using System.Collections.Concurrent;
using System.Text.Json;

namespace StockRanker.Services;

/// <summary>
/// Holds the fetched data: loads Data/cache.json at start, refreshes from Yahoo Finance in the background (a few stocks at a
/// time), saves after each stock, and serves rankings and price history.
/// </summary>
public sealed class StockDataService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly ConstituentsService _constituents;
    private readonly YahooClient _yahoo;
    private readonly KiteClient _kite;
    private readonly NseSymbolService _symbols;
    private readonly RankerSettings _settings;
    private readonly ILogger<StockDataService> _log;
    private readonly string _cacheFile;
    private readonly ConcurrentDictionary<string, RawStockData> _data = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PriceHistory> _history = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly object _refreshLock = new();
    private RefreshStatus _status = new();

    public StockDataService(
        ConstituentsService constituents, YahooClient yahoo, KiteClient kite, NseSymbolService symbols, RankerSettings settings,
        ILogger<StockDataService> log, IWebHostEnvironment env)
    {
        _symbols = symbols;
        _constituents = constituents;
        _yahoo = yahoo;
        _kite = kite;
        _settings = settings;
        _log = log;
        _cacheFile = Path.Combine(env.ContentRootPath, "Data", settings.IsDemo ? "demo-cache.json" : "cache.json");
        LoadCache();
    }

    public RefreshStatus Status
    {
        get { lock (_refreshLock) return Copy(_status); }
    }

    /// <summary>Every NIFTY 50 and SENSEX stock with its data: the universe all scores are relative to.</summary>
    private async Task<(List<(RawStockData Raw, List<string> Indices)> Inputs, string Note)> UniverseAsync(CancellationToken ct)
    {
        (List<Constituent> nifty, List<Constituent> sensex, string note) = await _constituents.GetAsync(ct);
        if (_settings.IsDemo)
        {
            foreach (Constituent c in nifty.Concat(sensex).DistinctBy(c => c.Symbol))
            {
                _data.TryAdd(c.Symbol, DemoData.Create(c));
            }
        }

        // Every stock of both indices is scored together, so a stock's score is the same whichever index is shown.
        var members = new Dictionary<string, (Constituent C, List<string> Indices)>(StringComparer.OrdinalIgnoreCase);
        foreach (Constituent c in nifty) Add(members, c, "NIFTY 50");
        foreach (Constituent c in sensex) Add(members, c, "SENSEX");

        var inputs = new List<(RawStockData, List<string>)>();
        foreach ((Constituent c, List<string> indices) in members.Values)
        {
            RawStockData raw = _data.TryGetValue(c.Symbol, out RawStockData? d)
                ? d
                : new RawStockData { Symbol = c.Symbol, Name = c.Name, Industry = c.Industry, Error = "Not fetched yet." };
            raw.Industry = c.Industry; // the index provider's industry is what peers are compared within
            inputs.Add((raw, indices));
        }

        return (inputs, note);
    }

    /// <summary>
    /// Any NSE stock: fetched from Yahoo if not cached (or stale, or <paramref name="fresh"/>), then scored exactly like the
    /// index stocks: against index stocks of the same industry and against all of them. Its rank says where it would
    /// stand among the NIFTY 50 + SENSEX stocks; it is not added to the index ranking.
    /// </summary>
    public async Task<(RankedStock? Stock, string? Error)> GetStockAsync(string symbol, Weights weights, bool fresh, CancellationToken ct)
    {
        symbol = symbol.Trim().ToUpperInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(symbol, "^[A-Z0-9&-]{1,20}$"))
        {
            return (null, "Not a valid NSE symbol.");
        }

        (List<(RawStockData Raw, List<string> Indices)> universe, _) = await UniverseAsync(ct);
        (RawStockData Raw, List<string> Indices) member = universe.FirstOrDefault(u => u.Raw.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        bool inIndex = member.Raw is not null;

        RawStockData? raw = _data.TryGetValue(symbol, out RawStockData? cached) ? cached : null;
        bool stale = raw is null || raw.Error is not null || fresh || DateTimeOffset.UtcNow - raw.FetchedAt > TimeSpan.FromHours(_settings.CacheHours);
        if (stale)
        {
            string name = member.Raw?.Name ?? await _symbols.NameOfAsync(symbol, ct) ?? symbol;
            var c = new Constituent(symbol, name, member.Raw?.Industry ?? "");
            RawStockData fetched = _settings.IsDemo ? DemoData.Create(c) : await _yahoo.GetStockAsync(c, ct);
            if (fetched.Price is null && fetched.TrailingPE is null && fetched.Annual.Count == 0)
            {
                if (raw is null)
                {
                    return (null, $"No data found for {symbol} on Yahoo Finance ({fetched.Error ?? "empty answer"}). Check the symbol.");
                }

                raw.Error = $"Latest fetch failed ({fetched.Error}); showing data from {raw.FetchedAt:dd MMM yyyy HH:mm} UTC.";
            }
            else
            {
                raw = fetched;
                _data[symbol] = raw;
                await SaveCacheAsync();
            }
        }

        if (raw is null)
        {
            return (null, $"No data for {symbol}.");
        }

        if (inIndex)
        {
            raw.Industry = member.Raw!.Industry;
        }
        else
        {
            raw.Industry = PeerIndustry(raw, universe.Select(u => u.Raw).ToList());
        }

        var inputs = universe.Where(u => !u.Raw.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)).ToList();
        inputs.Add((raw, inIndex ? member.Indices : new List<string>()));
        List<RankedStock> ranked = Scorer.Rank(inputs, weights, _settings.SectorWeight, _settings.MinPeersForSectorScore);
        RankedStock result = ranked.First(r => r.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        result.InIndex = inIndex;
        int peers = ranked.Count(r => r.Sector == result.Sector && r.Symbol != result.Symbol && r.Indices.Count > 0);
        result.RankContext = inIndex
            ? $"Rank {result.Rank} of {ranked.Count} NIFTY 50 + SENSEX stocks."
            : $"Not in NIFTY 50 / SENSEX. Would rank {result.Rank} of {ranked.Count} if added; compared with {peers} index peer{(peers == 1 ? "" : "s")} in {result.Sector}.";
        return (result, null);
    }

    /// <summary>
    /// The industry a non-index stock is compared within: the NSE industry of index stocks with the same Yahoo industry
    /// (e.g. "Banks - Regional" → Financial Services), else with the same Yahoo sector, else Yahoo's sector name.
    /// </summary>
    private static string PeerIndustry(RawStockData raw, List<RawStockData> universe)
    {
        string? Pick(Func<RawStockData, bool> same) => universe
            .Where(u => u.Symbol != raw.Symbol && same(u))
            .GroupBy(u => u.Industry).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();

        return (raw.YahooIndustry.Length > 0 ? Pick(u => u.YahooIndustry == raw.YahooIndustry) : null)
            ?? (raw.Sector.Length > 0 ? Pick(u => u.Sector == raw.Sector) : null)
            ?? (raw.Sector.Length > 0 ? raw.Sector : "Other");
    }

    public async Task<RankingResponse> GetRankingAsync(string index, Weights weights, CancellationToken ct)
    {
        (List<(RawStockData Raw, List<string> Indices)> inputs, string note) = await UniverseAsync(ct);

        List<RankedStock> ranked = Scorer.Rank(inputs, weights, _settings.SectorWeight, _settings.MinPeersForSectorScore);
        string wanted = index.ToUpperInvariant() switch
        {
            "SENSEX" => "SENSEX",
            "NIFTY50" or "NIFTY" or "NIFTY 50" => "NIFTY 50",
            _ => "",
        };

        List<RankedStock> shown = wanted.Length == 0 ? ranked : ranked.Where(r => r.Indices.Contains(wanted)).ToList();
        int rank = 1;
        foreach (RankedStock r in shown) r.Rank = rank++;

        List<DateTimeOffset> fetched = shown.Where(s => s.FetchedAt is not null && s.Error is null).Select(s => s.FetchedAt!.Value).ToList();
        return new RankingResponse
        {
            Index = wanted.Length == 0 ? "NIFTY 50 + SENSEX" : wanted,
            Demo = _settings.IsDemo,
            DataSource = _settings.IsDemo
                ? "DEMO DATA: made-up numbers for trying the page. Not real company figures."
                : "Yahoo Finance (quoteSummary: price, P/E, analyst growth estimates; fundamentals-timeseries: annual EPS, net income, EBIT, assets, liabilities, debt, equity). " +
                  (_kite.Configured ? "Price history: Zerodha Kite Connect." : "Price history: Yahoo Finance (Kite not configured)."),
            LastUpdated = fetched.Count > 0 ? fetched.Max() : null,
            OldestData = fetched.Count > 0 ? fetched.Min() : null,
            ConstituentsNote = note,
            Weights = weights,
            Stocks = shown,
            Refresh = Status,
        };
    }

    /// <summary>Starts a background refresh of every constituent (or only stale/missing ones). False if one is running.</summary>
    public bool StartRefresh(bool onlyStale)
    {
        lock (_refreshLock)
        {
            if (_status.Running) return false;
            _status = new RefreshStatus { Running = true, StartedAt = DateTimeOffset.UtcNow, Message = "Starting..." };
        }

        _ = Task.Run(() => RefreshAsync(onlyStale));
        return true;
    }

    private async Task RefreshAsync(bool onlyStale)
    {
        try
        {
            (List<Constituent> nifty, List<Constituent> sensex, _) = await _constituents.GetAsync(CancellationToken.None);
            List<Constituent> all = nifty.Concat(sensex).DistinctBy(c => c.Symbol, StringComparer.OrdinalIgnoreCase).ToList();
            TimeSpan maxAge = TimeSpan.FromHours(_settings.CacheHours);
            List<Constituent> todo = onlyStale
                ? all.Where(c => !_data.TryGetValue(c.Symbol, out RawStockData? d) || d.Error is not null ||
                                 DateTimeOffset.UtcNow - d.FetchedAt > maxAge).ToList()
                : all;

            lock (_refreshLock)
            {
                _status.Total = todo.Count;
                _status.Message = todo.Count == 0 ? "Everything is up to date." : $"Fetching {todo.Count} stocks...";
            }

            if (_settings.IsDemo)
            {
                foreach (Constituent c in todo) _data[c.Symbol] = DemoData.Create(c);
                lock (_refreshLock) _status.Done = todo.Count;
                return;
            }

            using var gate = new SemaphoreSlim(Math.Max(1, _settings.MaxConcurrentRequests));
            IEnumerable<Task> tasks = todo.Select(async c =>
            {
                await gate.WaitAsync();
                try
                {
                    lock (_refreshLock) _status.Current = c.Symbol;
                    RawStockData fresh = await _yahoo.GetStockAsync(c, CancellationToken.None);

                    // Keep the previous good data if this fetch got nothing usable.
                    if (fresh.TrailingPE is null && fresh.Annual.Count == 0 && _data.TryGetValue(c.Symbol, out RawStockData? old) && old.Error is null)
                    {
                        old.Error = $"Last refresh failed ({fresh.Error}); showing data from {old.FetchedAt:dd MMM yyyy HH:mm} UTC.";
                        lock (_refreshLock) _status.Failed++;
                    }
                    else
                    {
                        _data[c.Symbol] = fresh;
                        if (fresh.Error is not null) lock (_refreshLock) _status.Failed++;
                    }

                    lock (_refreshLock) _status.Done++;
                    await SaveCacheAsync();
                    await Task.Delay(_settings.DelayBetweenRequestsMs);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Refresh failed");
            lock (_refreshLock) _status.Message = $"Refresh failed: {ex.Message}";
        }
        finally
        {
            lock (_refreshLock)
            {
                _status.Running = false;
                _status.Current = null;
                _status.FinishedAt = DateTimeOffset.UtcNow;
                if (_status.Message?.StartsWith("Refresh failed") != true)
                {
                    int ok = _status.Done - _status.Failed;
                    _status.Message = _status.Total == 0 ? "Everything is up to date."
                        : _status.Failed == 0 ? $"Updated {_status.Done} stocks."
                        : ok == 0 ? $"Could not fetch data for any of the {_status.Failed} stocks. Check the internet connection, or Yahoo may be rate-limiting: try again in a few minutes."
                        : $"Updated {ok} of {_status.Done} stocks; {_status.Failed} failed (hover the ⚠ in the Data column).";
                }
            }

            _log.LogInformation("Refresh finished: {Message}", _status.Message);
        }
    }

    public async Task<PriceHistory> GetHistoryAsync(string symbol, CancellationToken ct)
    {
        if (_history.TryGetValue(symbol, out PriceHistory? cached) && DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromHours(6))
        {
            return cached;
        }

        PriceHistory history;
        if (_settings.IsDemo)
        {
            history = DemoData.History(symbol);
        }
        else
        {
            history = await _kite.GetHistoryAsync(symbol, ct);
            if (history.Candles.Count == 0)
            {
                PriceHistory yahoo = await _yahoo.GetHistoryAsync(symbol, ct);
                history = _kite.Configured && yahoo.Candles.Count > 0
                    ? yahoo with { Source = $"{yahoo.Source} (Kite: {history.Error})" }
                    : yahoo;
            }
        }

        if (history.Candles.Count > 0) _history[symbol] = history;
        return history;
    }

    private static void Add(Dictionary<string, (Constituent, List<string>)> members, Constituent c, string index)
    {
        if (members.TryGetValue(c.Symbol, out (Constituent C, List<string> Indices) existing))
        {
            existing.Indices.Add(index);
        }
        else
        {
            members[c.Symbol] = (c, new List<string> { index });
        }
    }

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(_cacheFile)) return;
            List<RawStockData>? items = JsonSerializer.Deserialize<List<RawStockData>>(File.ReadAllText(_cacheFile), Json);
            foreach (RawStockData item in items ?? new()) _data[item.Symbol] = item;
            _log.LogInformation("Loaded {Count} stocks from {File}.", _data.Count, _cacheFile);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _log.LogWarning("Could not read the cache ({Message}); starting empty.", ex.Message);
        }
    }

    private async Task SaveCacheAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            string temp = _cacheFile + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(_data.Values.OrderBy(d => d.Symbol).ToList(), Json));
            File.Move(temp, _cacheFile, overwrite: true);
        }
        catch (IOException ex)
        {
            _log.LogWarning("Could not save the cache: {Message}", ex.Message);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static RefreshStatus Copy(RefreshStatus s) => new()
    {
        Running = s.Running, Done = s.Done, Total = s.Total, Failed = s.Failed, Current = s.Current,
        StartedAt = s.StartedAt, FinishedAt = s.FinishedAt, Message = s.Message,
    };
}

/// <summary>Made-up but plausible numbers so the page can be tried without network access. Never mixed with real data.</summary>
public static class DemoData
{
    public const string SourceLabel = "DEMO DATA (made up)";

    private static readonly string[] DemoIndustries =
        { "Information Technology", "Consumer Services", "Capital Goods", "Healthcare", "Fast Moving Consumer Goods", "Automobile and Auto Components" };

    public static RawStockData Create(Constituent c)
    {
        var rnd = new Random(StableHash(c.Symbol));
        if (string.IsNullOrEmpty(c.Industry))
        {
            c = c with { Industry = DemoIndustries[Math.Abs(StableHash(c.Symbol)) % DemoIndustries.Length] };
        }
        bool financial = c.Industry == "Financial Services";
        double eps0 = 20 + rnd.NextDouble() * 80;
        double trend = -0.02 + rnd.NextDouble() * 0.25;
        bool volatileEarnings = rnd.NextDouble() < 0.15;
        var annual = new List<AnnualFigures>();
        double eps = eps0;
        double targetRoe = financial ? 0.08 + rnd.NextDouble() * 0.12 : 0.08 + rnd.NextDouble() * 0.25;
        double equity = eps0 * 1e9 / targetRoe;
        for (int i = 0; i < 5; i++)
        {
            double shock = volatileEarnings ? (rnd.NextDouble() - 0.5) * 1.4 : (rnd.NextDouble() - 0.5) * 0.12;
            eps = i == 0 ? eps0 : Math.Max(eps * (1 + trend + shock), volatileEarnings && rnd.NextDouble() < 0.3 ? -5 : 0.5);
            double shares = 1e9;
            double netIncome = eps * shares;
            equity = Math.Max(equity * 1.06, Math.Abs(netIncome) / (targetRoe * 1.3));
            double assets = equity * (financial ? 9 : 1.6 + rnd.NextDouble() * 0.8);
            annual.Add(new AnnualFigures
            {
                PeriodEnd = new DateOnly(2022 + i, 3, 31),
                DilutedEps = Math.Round(eps, 2),
                NetIncome = netIncome,
                Ebit = Math.Abs(netIncome) * (1.3 + rnd.NextDouble() * 0.3),
                TotalAssets = assets,
                CurrentLiabilities = assets * (0.15 + rnd.NextDouble() * 0.2),
                TotalDebt = financial ? assets * 0.7 : equity * rnd.NextDouble() * 1.2,
                Equity = equity,
            });
        }

        double lastEps = annual[^1].DilutedEps!.Value;
        double pe = 12 + rnd.NextDouble() * 60;
        return new RawStockData
        {
            Symbol = c.Symbol,
            Name = c.Name,
            Industry = c.Industry,
            YahooIndustry = financial ? (rnd.NextDouble() < 0.6 ? "Banks - Regional" : "Credit Services") : "",
            Sector = c.Industry,
            Price = lastEps > 0 ? Math.Round(lastEps * pe, 1) : 100 + rnd.Next(2000),
            MarketCap = (lastEps > 0 ? lastEps * pe : 500) * 1e9,
            TrailingEps = lastEps,
            TrailingPE = lastEps > 0 ? Math.Round(pe, 1) : null,
            ForecastGrowthLongTerm = rnd.NextDouble() < 0.6 ? Math.Round(0.04 + rnd.NextDouble() * 0.2, 3) : null,
            ForecastGrowthNextYear = Math.Round(rnd.NextDouble() * 0.25, 3),
            Annual = annual,
            Source = SourceLabel,
            FetchedAt = DateTimeOffset.UtcNow,
        };
    }

    public static PriceHistory History(string symbol)
    {
        var rnd = new Random(StableHash(symbol) ^ 7);
        var candles = new List<Candle>();
        double price = 500 + rnd.Next(3000);
        DateOnly day = DateOnly.FromDateTime(DateTime.Today).AddYears(-1);
        while (day <= DateOnly.FromDateTime(DateTime.Today))
        {
            if (day.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                price *= 1 + (rnd.NextDouble() - 0.48) * 0.03;
                candles.Add(new Candle(day, Math.Round(price, 2)));
            }

            day = day.AddDays(1);
        }

        return new PriceHistory(symbol, SourceLabel, DateTimeOffset.UtcNow, candles, null);
    }

    private static int StableHash(string s)
    {
        unchecked
        {
            int h = 17;
            foreach (char ch in s) h = h * 31 + ch;
            return h;
        }
    }
}
