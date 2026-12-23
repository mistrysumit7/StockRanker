using System.Text.Json.Nodes;

namespace StockRanker.Services;

/// <summary>A search hit: NSE symbol and company name, and whether it is in NIFTY 50 / SENSEX.</summary>
public sealed record SymbolMatch(string Symbol, string Name, bool InIndex);

/// <summary>
/// Every stock listed on NSE, for the search box. The list is NSE's own equity file (EQUITY_L.csv: symbol, company name,
/// series ...), saved in Data/nse-equities.csv and downloaded again after 7 days. If NSE's file cannot be fetched, the
/// search falls back to Yahoo Finance's search (NSE results only).
/// </summary>
public sealed class NseSymbolService
{
    private const string EquityListUrl = "https://nsearchives.nseindia.com/content/equities/EQUITY_L.csv";

    private readonly IHttpClientFactory _http;
    private readonly ConstituentsService _constituents;
    private readonly RankerSettings _settings;
    private readonly ILogger<NseSymbolService> _log;
    private readonly string _file;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<(string Symbol, string Name)>? _all;
    private DateTimeOffset _lastAttempt;

    // NSE's servers often refuse requests without the cookies a browser gets from www.nseindia.com, so this client keeps
    // cookies and looks like a browser.
    private static readonly HttpClient Nse = CreateNseClient();

    private static HttpClient CreateNseClient()
    {
        var handler = new SocketsHttpHandler
        {
            CookieContainer = new System.Net.CookieContainer(),
            UseCookies = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        return client;
    }

    public NseSymbolService(
        IHttpClientFactory http, ConstituentsService constituents, RankerSettings settings,
        ILogger<NseSymbolService> log, IWebHostEnvironment env)
    {
        _http = http;
        _constituents = constituents;
        _settings = settings;
        _log = log;
        _file = Path.Combine(env.ContentRootPath, "Data", "nse-equities.csv");
    }

    public async Task<List<SymbolMatch>> SearchAsync(string query, int max, CancellationToken ct)
    {
        string q = query.Trim().ToUpperInvariant();
        if (q.Length == 0) return new();

        (List<Constituent> nifty, List<Constituent> sensex, _) = await _constituents.GetAsync(ct);
        var inIndex = new HashSet<string>(nifty.Concat(sensex).Select(c => c.Symbol), StringComparer.OrdinalIgnoreCase);

        List<(string Symbol, string Name)> all = await GetAllAsync(ct);
        if (all.Count == 0)
        {
            // No NSE list: index stocks first, then Yahoo's search.
            all = nifty.Concat(sensex).DistinctBy(c => c.Symbol).Select(c => (c.Symbol, c.Name)).ToList();
            List<SymbolMatch> local = Rank(all, q, inIndex, max);
            if (_settings.IsDemo)
            {
                // Demo mode has no symbol list: let any symbol-like text through, so the search can be tried offline.
                if (local.Count < max && System.Text.RegularExpressions.Regex.IsMatch(q, "^[A-Z0-9&-]{2,20}$") && local.All(m => m.Symbol != q))
                    local.Add(new SymbolMatch(q, $"{q} (demo)", false));
                return local;
            }

            if (local.Count >= max) return local;
            List<SymbolMatch> yahoo = await YahooSearchAsync(query, max, inIndex, ct);
            return local.Concat(yahoo).DistinctBy(m => m.Symbol).Take(max).ToList();
        }

        return Rank(all, q, inIndex, max);
    }

    /// <summary>The company name for a symbol, or null if NSE's list does not have it (or could not be loaded).</summary>
    public async Task<string?> NameOfAsync(string symbol, CancellationToken ct)
    {
        List<(string Symbol, string Name)> all = await GetAllAsync(ct);
        return all.FirstOrDefault(s => s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)).Name;
    }

    /// <summary>Exact symbol first, then symbols starting with the text, then names containing every word typed.</summary>
    private static List<SymbolMatch> Rank(List<(string Symbol, string Name)> all, string q, HashSet<string> inIndex, int max)
    {
        string[] words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return all
            .Select(s => (s, score:
                s.Symbol.Equals(q, StringComparison.OrdinalIgnoreCase) ? 0 :
                s.Symbol.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1 :
                s.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 2 :
                words.All(w => s.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || s.Symbol.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 3 :
                -1))
            .Where(x => x.score >= 0)
            .OrderBy(x => x.score).ThenBy(x => inIndex.Contains(x.s.Symbol) ? 0 : 1).ThenBy(x => x.s.Symbol.Length).ThenBy(x => x.s.Symbol)
            .Take(max)
            .Select(x => new SymbolMatch(x.s.Symbol, x.s.Name, inIndex.Contains(x.s.Symbol)))
            .ToList();
    }

    private async Task<List<(string Symbol, string Name)>> GetAllAsync(CancellationToken ct)
    {
        if (_settings.IsDemo) return new();
        await _gate.WaitAsync(ct);
        try
        {
            if (_all is { Count: > 0 }) return _all;

            // Saved copy less than 7 days old: use it.
            if (File.Exists(_file) && DateTime.Now - File.GetLastWriteTime(_file) < TimeSpan.FromDays(7))
            {
                _all = Parse(await File.ReadAllTextAsync(_file, ct));
                if (_all.Count > 0) return _all;
            }

            // Do not hammer NSE when it refuses: try again after 10 minutes at the earliest.
            if (DateTimeOffset.UtcNow - _lastAttempt < TimeSpan.FromMinutes(10))
            {
                return _all ?? await ReadOldCopyAsync(ct);
            }

            _lastAttempt = DateTimeOffset.UtcNow;
            try
            {
                string? csv = await DownloadEquityListAsync(ct);
                if (csv is null)
                {
                    _log.LogWarning("NSE refused the equity list download; using the saved copy or Yahoo search.");
                    return await ReadOldCopyAsync(ct);
                }

                List<(string Symbol, string Name)> parsed = Parse(csv);
                if (parsed.Count > 500)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    await File.WriteAllTextAsync(_file, csv, ct);
                    _all = parsed;
                    _log.LogInformation("NSE equity list: {Count} stocks.", parsed.Count);
                    return _all;
                }

                _log.LogWarning("NSE equity list looked wrong ({Count} rows); using the saved copy or Yahoo search.", parsed.Count);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _log.LogWarning("Could not download NSE's equity list ({Message}); using the saved copy or Yahoo search.", ex.Message);
            }

            return await ReadOldCopyAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Downloads EQUITY_L.csv; if NSE refuses, visits www.nseindia.com for its cookies and tries once more.</summary>
    private static async Task<string?> DownloadEquityListAsync(CancellationToken ct)
    {
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            if (attempt == 2)
            {
                using var home = new HttpRequestMessage(HttpMethod.Get, "https://www.nseindia.com/");
                home.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,*/*");
                using HttpResponseMessage _ = await Nse.SendAsync(home, ct);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, EquityListUrl);
            request.Headers.Referrer = new Uri("https://www.nseindia.com/market-data/securities-available-for-trading");
            request.Headers.Accept.ParseAdd("text/csv,text/plain,*/*");
            using HttpResponseMessage response = await Nse.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsStringAsync(ct);
            }
        }

        return null;
    }

    private async Task<List<(string Symbol, string Name)>> ReadOldCopyAsync(CancellationToken ct)
    {
        if (!File.Exists(_file)) return new();
        _all = Parse(await File.ReadAllTextAsync(_file, ct)); // an old list is better than none
        return _all;
    }

    /// <summary>EQUITY_L.csv: SYMBOL,NAME OF COMPANY, SERIES, DATE OF LISTING, ... Only ordinary shares (series EQ, BE, BZ).</summary>
    public static List<(string Symbol, string Name)> Parse(string csv)
    {
        var result = new List<(string, string)>();
        string[] lines = csv.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return result;

        List<string> header = SplitCsv(lines[0]).Select(h => h.Trim().ToUpperInvariant()).ToList();
        int sym = header.IndexOf("SYMBOL");
        int name = header.FindIndex(h => h.StartsWith("NAME"));
        int series = header.IndexOf("SERIES");
        if (sym < 0 || name < 0) return result;

        foreach (string line in lines.Skip(1))
        {
            List<string> cells = SplitCsv(line);
            if (cells.Count <= Math.Max(sym, name)) continue;
            string s = series >= 0 && cells.Count > series ? cells[series].Trim() : "EQ";
            if (s is not ("EQ" or "BE" or "BZ")) continue;
            string symbol = cells[sym].Trim();
            if (symbol.Length == 0) continue;
            string company = cells[name].Trim().Replace(" Limited", "").Replace(" LIMITED", "").Replace(" Ltd.", "").Trim();
            result.Add((symbol, company));
        }

        return result;
    }

    private async Task<List<SymbolMatch>> YahooSearchAsync(string query, int max, HashSet<string> inIndex, CancellationToken ct)
    {
        try
        {
            HttpClient client = _http.CreateClient("web");
            string url = $"https://query2.finance.yahoo.com/v1/finance/search?q={Uri.EscapeDataString(query)}&quotesCount={max * 2}&newsCount=0&listsCount=0";
            JsonNode? root = JsonNode.Parse(await client.GetStringAsync(url, ct));
            var matches = new List<SymbolMatch>();
            foreach (JsonNode? quote in root?["quotes"]?.AsArray() ?? new JsonArray())
            {
                string? ySym = quote?["symbol"]?.ToString();
                string? type = quote?["quoteType"]?.ToString();
                if (ySym is null || !ySym.EndsWith(".NS", StringComparison.OrdinalIgnoreCase) || type is not ("EQUITY" or null)) continue;
                string symbol = ySym[..^3];
                string name = quote?["longname"]?.ToString() ?? quote?["shortname"]?.ToString() ?? symbol;
                matches.Add(new SymbolMatch(symbol, name.Replace(" Limited", "").Trim(), inIndex.Contains(symbol)));
                if (matches.Count >= max) break;
            }

            return matches;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            _log.LogWarning("Yahoo search failed: {Message}", ex.Message);
            return new();
        }
    }

    private static List<string> SplitCsv(string line)
    {
        var cells = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false;
        foreach (char ch in line)
        {
            if (ch == '"') quoted = !quoted;
            else if (ch == ',' && !quoted) { cells.Add(current.ToString()); current.Clear(); }
            else current.Append(ch);
        }

        cells.Add(current.ToString());
        return cells;
    }
}
