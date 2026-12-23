using StockRanker.Services;

var builder = WebApplication.CreateBuilder(args);

var ranker = builder.Configuration.GetSection("StockRanker").Get<RankerSettings>() ?? new RankerSettings();
var kite = builder.Configuration.GetSection("Kite").Get<KiteSettings>() ?? new KiteSettings();
builder.Services.AddSingleton(ranker);
builder.Services.AddSingleton(kite);
builder.Services.AddHttpClient("web", c =>
{
    c.Timeout = TimeSpan.FromSeconds(25);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) StockRanker/1.0");
});
builder.Services.AddSingleton<ConstituentsService>();
builder.Services.AddSingleton<YahooClient>();
builder.Services.AddSingleton<KiteClient>();
builder.Services.AddSingleton<NseSymbolService>();
builder.Services.AddSingleton<StockDataService>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.NumberHandling =
    System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals);

var app = builder.Build();
app.UseDefaultFiles();
// "no-cache" = the browser must check with the server before reusing its copy, so an updated page is never stale.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

// Ranked list. Weights can be overridden from the page: ?index=NIFTY50|SENSEX|ALL&pe=20&peg=20&roe=15&roce=15&de=15&growth=15
app.MapGet("/api/rankings", async (HttpRequest req, StockDataService data, RankerSettings settings, CancellationToken ct) =>
{
    string index = req.Query["index"].FirstOrDefault() ?? "NIFTY50";
    return Results.Ok(await data.GetRankingAsync(index, WeightsFrom(req, settings), ct));
});

// Search any NSE-listed stock by symbol or name: /api/search?q=irctc
app.MapGet("/api/search", async (HttpRequest req, NseSymbolService symbols, ILogger<Program> log, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(await symbols.SearchAsync(req.Query["q"].FirstOrDefault() ?? "", 10, ct));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        log.LogWarning(ex, "Search failed");
        return Results.Ok(Array.Empty<SymbolMatch>()); // the page then offers the typed text as a symbol
    }
});

// Any NSE stock, scored against the index stocks: /api/stock/IRCTC[?fresh=true&pe=20...]
app.MapGet("/api/stock/{symbol}", async (string symbol, HttpRequest req, StockDataService data, RankerSettings settings, CancellationToken ct) =>
{
    (RankedStock? stock, string? error) = await data.GetStockAsync(symbol, WeightsFrom(req, settings), req.Query["fresh"] == "true", ct);
    return stock is null ? Results.NotFound(new { error }) : Results.Ok(stock);
});

app.MapGet("/api/history/{symbol}", async (string symbol, StockDataService data, CancellationToken ct) =>
    Results.Ok(await data.GetHistoryAsync(symbol, ct)));

app.MapPost("/api/refresh", (HttpRequest req, StockDataService data) =>
{
    bool all = req.Query["all"] == "true";
    bool started = data.StartRefresh(onlyStale: !all);
    return Results.Ok(new { started, status = data.Status });
});

app.MapGet("/api/status", (StockDataService data, KiteClient kiteClient, RankerSettings settings) => Results.Ok(new
{
    refresh = data.Status,
    kiteConfigured = kiteClient.Configured,
    kiteCanLogin = kiteClient.CanLogin,
    demo = settings.IsDemo,
}));

// Kite sign-in (optional): set Kite:ApiKey and Kite:ApiSecret, set the app's redirect URL in the Kite developer console
// to http://localhost:5080/kite/callback, then open /kite/login.
app.MapGet("/kite/login", (KiteClient kiteClient) =>
    kiteClient.CanLogin ? Results.Redirect(kiteClient.LoginUrl) : Results.BadRequest("Set Kite:ApiKey and Kite:ApiSecret in appsettings.json first."));

app.MapGet("/kite/callback", async (HttpRequest req, KiteClient kiteClient, CancellationToken ct) =>
{
    string? requestToken = req.Query["request_token"];
    if (string.IsNullOrEmpty(requestToken)) return Results.BadRequest("No request_token in the redirect.");
    string? token = await kiteClient.CompleteLoginAsync(requestToken, ct);
    return token is null ? Results.Problem("Kite login failed; see the console.") : Results.Redirect("/?kite=ok");
});

if (ranker.RefreshOnStartup)
{
    app.Services.GetRequiredService<StockDataService>().StartRefresh(onlyStale: true);
}

app.Run();

static Weights WeightsFrom(HttpRequest req, RankerSettings settings)
{
    Weights w = settings.Weights;
    return new Weights
    {
        PE = Num(req, "pe") ?? w.PE,
        PEG = Num(req, "peg") ?? w.PEG,
        ROE = Num(req, "roe") ?? w.ROE,
        ROCE = Num(req, "roce") ?? w.ROCE,
        DebtToEquity = Num(req, "de") ?? w.DebtToEquity,
        EarningsGrowth = Num(req, "growth") ?? w.EarningsGrowth,
    };
}

static double? Num(HttpRequest req, string key) =>
    double.TryParse(req.Query[key], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && v >= 0 ? v : null;
