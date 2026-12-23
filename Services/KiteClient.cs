using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace StockRanker.Services;

/// <summary>
/// Zerodha Kite Connect REST calls (no SDK needed): the NSE instruments list, daily historical candles, and the login
/// (request_token to access_token). Historical data needs the PAID Kite Connect plan; with the free Personal plan Kite
/// answers "permission" errors and the app falls back to Yahoo Finance prices.
/// </summary>
public sealed class KiteClient
{
    private const string Root = "https://api.kite.trade";
    private readonly HttpClient _http;
    private readonly KiteSettings _settings;
    private readonly ILogger<KiteClient> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, long>? _tokens;
    private string _accessToken;
    private readonly string _tokenFile;

    public KiteClient(IHttpClientFactory http, KiteSettings settings, ILogger<KiteClient> log, IWebHostEnvironment env)
    {
        _http = http.CreateClient("web");
        _settings = settings;
        _log = log;
        _tokenFile = Path.Combine(env.ContentRootPath, "Data", "kite-token.txt");
        _accessToken = settings.AccessToken;

        // A token saved by /kite/callback today is reused after a restart (Kite tokens expire every morning).
        if (string.IsNullOrWhiteSpace(_accessToken) && File.Exists(_tokenFile) &&
            File.GetLastWriteTime(_tokenFile).Date == DateTime.Today)
        {
            _accessToken = File.ReadAllText(_tokenFile).Trim();
        }
    }

    public bool Configured => !string.IsNullOrWhiteSpace(_settings.ApiKey) && !string.IsNullOrWhiteSpace(_accessToken);
    public bool CanLogin => !string.IsNullOrWhiteSpace(_settings.ApiKey) && !string.IsNullOrWhiteSpace(_settings.ApiSecret);
    public string LoginUrl => $"https://kite.zerodha.com/connect/login?v=3&api_key={Uri.EscapeDataString(_settings.ApiKey)}";

    /// <summary>Exchanges the request_token from Kite's redirect for today's access token (and saves it for restarts).</summary>
    public async Task<string?> CompleteLoginAsync(string requestToken, CancellationToken ct)
    {
        string checksum = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(_settings.ApiKey + requestToken + _settings.ApiSecret))).ToLowerInvariant();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Root}/session/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["api_key"] = _settings.ApiKey,
                ["request_token"] = requestToken,
                ["checksum"] = checksum,
            }),
        };
        request.Headers.Add("X-Kite-Version", "3");
        using HttpResponseMessage response = await _http.SendAsync(request, ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        string? token = JsonNode.Parse(body)?["data"]?["access_token"]?.ToString();
        if (!response.IsSuccessStatusCode || string.IsNullOrEmpty(token))
        {
            _log.LogWarning("Kite login failed: {Body}", body.Length > 200 ? body[..200] : body);
            return null;
        }

        _accessToken = token;
        Directory.CreateDirectory(Path.GetDirectoryName(_tokenFile)!);
        await File.WriteAllTextAsync(_tokenFile, token, ct);
        _tokens = null;
        return token;
    }

    /// <summary>Daily closes for the last year from Kite. Error set when Kite is not set up or refuses.</summary>
    public async Task<PriceHistory> GetHistoryAsync(string nseSymbol, CancellationToken ct)
    {
        const string source = "Zerodha Kite Connect (historical candles)";
        if (!Configured)
        {
            return new PriceHistory(nseSymbol, source, DateTimeOffset.UtcNow, new(), "Kite not configured");
        }

        try
        {
            long? token = await GetInstrumentTokenAsync(nseSymbol, ct);
            if (token is null)
            {
                return new PriceHistory(nseSymbol, source, DateTimeOffset.UtcNow, new(), "symbol not in Kite's NSE instruments");
            }

            DateOnly to = DateOnly.FromDateTime(DateTime.Today);
            DateOnly from = to.AddYears(-1);
            using HttpRequestMessage request = Authorized(HttpMethod.Get,
                $"{Root}/instruments/historical/{token}/day?from={from:yyyy-MM-dd}+09:15:00&to={to:yyyy-MM-dd}+15:30:00");
            using HttpResponseMessage response = await _http.SendAsync(request, ct);
            string body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                string? message = JsonNode.Parse(body)?["message"]?.ToString();
                return new PriceHistory(nseSymbol, source, DateTimeOffset.UtcNow, new(), $"Kite HTTP {(int)response.StatusCode}: {message}");
            }

            var candles = new List<Candle>();
            foreach (JsonNode? row in JsonNode.Parse(body)?["data"]?["candles"]?.AsArray() ?? new JsonArray())
            {
                // Each candle: [ "2026-01-02T00:00:00+0530", open, high, low, close, volume ]. The date is the first 10 characters.
                string? stamp = row is JsonArray a && a.Count >= 5 ? a[0]?.ToString() : null;
                if (stamp is { Length: >= 10 } &&
                    DateOnly.TryParseExact(stamp[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
                {
                    candles.Add(new Candle(day, row![4]!.GetValue<double>()));
                }
            }

            return new PriceHistory(nseSymbol, source, DateTimeOffset.UtcNow, candles, candles.Count == 0 ? "no candles" : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or FormatException)
        {
            return new PriceHistory(nseSymbol, source, DateTimeOffset.UtcNow, new(), ex.Message);
        }
    }

    private async Task<long?> GetInstrumentTokenAsync(string symbol, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_tokens is null)
            {
                using HttpRequestMessage request = Authorized(HttpMethod.Get, $"{Root}/instruments/NSE");
                using HttpResponseMessage response = await _http.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                string csv = await response.Content.ReadAsStringAsync(ct);

                // instrument_token,exchange_token,tradingsymbol,name,last_price,expiry,strike,tick_size,lot_size,instrument_type,segment,exchange
                var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in csv.Split('\n').Skip(1))
                {
                    string[] cells = line.Split(',');
                    if (cells.Length > 9 && cells[9].Trim() == "EQ" && long.TryParse(cells[0], out long tok))
                    {
                        map.TryAdd(cells[2].Trim(), tok);
                    }
                }

                _tokens = map;
            }

            return _tokens.TryGetValue(symbol, out long token) ? token : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private HttpRequestMessage Authorized(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Kite-Version", "3");
        request.Headers.Authorization = new AuthenticationHeaderValue("token", $"{_settings.ApiKey}:{_accessToken}");
        return request;
    }
}
