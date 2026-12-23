using System.Text;

namespace StockRanker.Services;

/// <summary>
/// NIFTY 50 and SENSEX members.
///
/// NIFTY 50: downloaded from niftyindices.com (ind_nifty50list.csv) when DownloadNifty50List is on; otherwise, or if the
/// download fails, the bundled list below is used. SENSEX: BSE publishes no simple file, so the list is bundled.
///
/// Both indices are reviewed twice a year (NIFTY 50 changes usually take effect in March and September, SENSEX in June and
/// December). When they change, edit the lists below (and the AsOf dates).
/// </summary>
public sealed class ConstituentsService
{
    public const string Nifty50AsOf = "30 Sep 2026";  // BSE replaced Wipro
    public const string SensexAsOf = "21 Dec 2026";   // Shriram Finance replaced Trent
    private const string Nifty50Url = "https://www.niftyindices.com/IndexConstituent/ind_nifty50list.csv";

    // Symbol, company name, NSE industry (the industry is what stocks are compared within).
    private static readonly Constituent[] BundledNifty50 =
    {
        new("ADANIENT", "Adani Enterprises", "Metals & Mining"),
        new("ADANIPORTS", "Adani Ports and Special Economic Zone", "Services"),
        new("APOLLOHOSP", "Apollo Hospitals Enterprise", "Healthcare"),
        new("ASIANPAINT", "Asian Paints", "Consumer Durables"),
        new("AXISBANK", "Axis Bank", "Financial Services"),
        new("BAJAJ-AUTO", "Bajaj Auto", "Automobile and Auto Components"),
        new("BAJFINANCE", "Bajaj Finance", "Financial Services"),
        new("BAJAJFINSV", "Bajaj Finserv", "Financial Services"),
        new("BEL", "Bharat Electronics", "Capital Goods"),
        new("BHARTIARTL", "Bharti Airtel", "Telecommunication"),
        new("BSE", "BSE", "Financial Services"),
        new("CIPLA", "Cipla", "Healthcare"),
        new("COALINDIA", "Coal India", "Oil Gas & Consumable Fuels"),
        new("DRREDDY", "Dr. Reddy's Laboratories", "Healthcare"),
        new("EICHERMOT", "Eicher Motors", "Automobile and Auto Components"),
        new("ETERNAL", "Eternal", "Consumer Services"),
        new("GRASIM", "Grasim Industries", "Construction Materials"),
        new("HCLTECH", "HCL Technologies", "Information Technology"),
        new("HDFCBANK", "HDFC Bank", "Financial Services"),
        new("HDFCLIFE", "HDFC Life Insurance Company", "Financial Services"),
        new("HINDALCO", "Hindalco Industries", "Metals & Mining"),
        new("HINDUNILVR", "Hindustan Unilever", "Fast Moving Consumer Goods"),
        new("ICICIBANK", "ICICI Bank", "Financial Services"),
        new("INDIGO", "InterGlobe Aviation", "Services"),
        new("INFY", "Infosys", "Information Technology"),
        new("ITC", "ITC", "Fast Moving Consumer Goods"),
        new("JIOFIN", "Jio Financial Services", "Financial Services"),
        new("JSWSTEEL", "JSW Steel", "Metals & Mining"),
        new("KOTAKBANK", "Kotak Mahindra Bank", "Financial Services"),
        new("LT", "Larsen & Toubro", "Construction"),
        new("M&M", "Mahindra & Mahindra", "Automobile and Auto Components"),
        new("MARUTI", "Maruti Suzuki India", "Automobile and Auto Components"),
        new("MAXHEALTH", "Max Healthcare Institute", "Healthcare"),
        new("NESTLEIND", "Nestle India", "Fast Moving Consumer Goods"),
        new("NTPC", "NTPC", "Power"),
        new("ONGC", "Oil & Natural Gas Corporation", "Oil Gas & Consumable Fuels"),
        new("POWERGRID", "Power Grid Corporation of India", "Power"),
        new("RELIANCE", "Reliance Industries", "Oil Gas & Consumable Fuels"),
        new("SBILIFE", "SBI Life Insurance Company", "Financial Services"),
        new("SBIN", "State Bank of India", "Financial Services"),
        new("SHRIRAMFIN", "Shriram Finance", "Financial Services"),
        new("SUNPHARMA", "Sun Pharmaceutical Industries", "Healthcare"),
        new("TATACONSUM", "Tata Consumer Products", "Fast Moving Consumer Goods"),
        new("TMPV", "Tata Motors Passenger Vehicles", "Automobile and Auto Components"),
        new("TATASTEEL", "Tata Steel", "Metals & Mining"),
        new("TCS", "Tata Consultancy Services", "Information Technology"),
        new("TECHM", "Tech Mahindra", "Information Technology"),
        new("TITAN", "Titan Company", "Consumer Durables"),
        new("TRENT", "Trent", "Consumer Services"),
        new("ULTRACEMCO", "UltraTech Cement", "Construction Materials"),
    };

    // NSE symbols of the 30 SENSEX stocks.
    private static readonly string[] SensexSymbols =
    {
        "ADANIPORTS", "ASIANPAINT", "AXISBANK", "BAJFINANCE", "BAJAJFINSV", "BEL", "BHARTIARTL", "ETERNAL", "HCLTECH",
        "HDFCBANK", "HINDUNILVR", "ICICIBANK", "INDIGO", "INFY", "ITC", "KOTAKBANK", "LT", "M&M", "MARUTI", "NTPC",
        "POWERGRID", "RELIANCE", "SBIN", "SHRIRAMFIN", "SUNPHARMA", "TATASTEEL", "TCS", "TECHM", "TITAN", "ULTRACEMCO",
    };

    private readonly IHttpClientFactory _http;
    private readonly RankerSettings _settings;
    private readonly ILogger<ConstituentsService> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<Constituent>? _nifty;
    private string _niftyNote = "";

    public ConstituentsService(IHttpClientFactory http, RankerSettings settings, ILogger<ConstituentsService> log)
    {
        _http = http;
        _settings = settings;
        _log = log;
    }

    public static IReadOnlyList<Constituent> BundledNifty => BundledNifty50;

    public async Task<(List<Constituent> Nifty50, List<Constituent> Sensex, string Note)> GetAsync(CancellationToken ct = default)
    {
        List<Constituent> nifty = await GetNifty50Async(ct);

        // SENSEX names and industries come from the NIFTY list where the stock is in both (all 30 are today).
        Dictionary<string, Constituent> known = nifty.Concat(BundledNifty50)
            .GroupBy(c => c.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        List<Constituent> sensex = SensexSymbols
            .Select(s => known.TryGetValue(s, out Constituent? c) ? c : new Constituent(s, s, "Other"))
            .ToList();

        string note = $"{_niftyNote} SENSEX: bundled list, effective {SensexAsOf}.";
        return (nifty, sensex, note);
    }

    private async Task<List<Constituent>> GetNifty50Async(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_nifty is not null)
            {
                return _nifty;
            }

            if (_settings.DownloadNifty50List && !_settings.IsDemo)
            {
                try
                {
                    HttpClient client = _http.CreateClient("web");
                    string csv = await client.GetStringAsync(Nifty50Url, ct);
                    List<Constituent> parsed = ParseNiftyCsv(csv);
                    if (parsed.Count >= 45)
                    {
                        _nifty = parsed;
                        _niftyNote = $"NIFTY 50: {parsed.Count} stocks from niftyindices.com (downloaded {DateTimeOffset.Now:dd MMM yyyy HH:mm}).";
                        return _nifty;
                    }

                    _log.LogWarning("NIFTY 50 list from niftyindices.com had only {Count} rows; using the bundled list.", parsed.Count);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    _log.LogWarning("Could not download the NIFTY 50 list ({Message}); using the bundled list.", ex.Message);
                }
            }

            _nifty = BundledNifty50.ToList();
            _niftyNote = $"NIFTY 50: bundled list, effective {Nifty50AsOf}.";
            return _nifty;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Columns: Company Name, Industry, Symbol, Series, ISIN Code.</summary>
    public static List<Constituent> ParseNiftyCsv(string csv)
    {
        var result = new List<Constituent>();
        string[] lines = csv.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2)
        {
            return result;
        }

        List<string> header = SplitCsv(lines[0]).Select(h => h.Trim().ToLowerInvariant()).ToList();
        int name = header.FindIndex(h => h.StartsWith("company"));
        int industry = header.FindIndex(h => h.StartsWith("industry"));
        int symbol = header.FindIndex(h => h == "symbol");
        if (name < 0 || industry < 0 || symbol < 0)
        {
            return result;
        }

        foreach (string line in lines.Skip(1))
        {
            List<string> cells = SplitCsv(line);
            if (cells.Count <= Math.Max(name, Math.Max(industry, symbol)))
            {
                continue;
            }

            string sym = cells[symbol].Trim();
            if (sym.Length > 0)
            {
                result.Add(new Constituent(sym, CleanName(cells[name]), cells[industry].Trim()));
            }
        }

        return result;
    }

    private static string CleanName(string name) =>
        name.Trim().Replace(" Ltd.", "", StringComparison.OrdinalIgnoreCase).Replace(" Limited", "", StringComparison.OrdinalIgnoreCase).Trim();

    private static List<string> SplitCsv(string line)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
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
