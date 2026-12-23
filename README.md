# Stock Research Ranker (NIFTY 50 & SENSEX)

A one-page ASP.NET Core web app that ranks NIFTY 50 and SENSEX stocks on P/E, PEG, ROE, ROCE, debt-to-equity and
3–5 year earnings growth. Each stock is compared with its industry peers, and the app shows which stocks deserve
research first.

> This is a screening tool, not investment advice. Free data can be late, incomplete or wrong: check figures against
> annual reports before acting on them.

## Run it

Requires the .NET 9 SDK. No NuGet packages are used.

```bash
cd StockRanker
dotnet run
```

Open <http://localhost:5080>. On first start the app fetches data for all ~50 stocks in the background (about a
minute). The table fills in as data arrives. After that, data is cached in `Data/cache.json`, and only stocks older
than `CacheHours` (12) are fetched again.

* **Refresh data** re-fetches stale or failed stocks. **Shift+click** re-fetches every stock.
* **Search any NSE stock:** type a symbol or company name in the search box. It suggests matches from NSE's full
  equity list, and the same text also filters the index table.
  * Pick a stock, or press Enter, and its data is fetched from Yahoo.
  * It is scored exactly like the index stocks: against index stocks of the same industry and against all of them.
  * It then appears under **Searched stocks** with the same columns, plus the full detail panel. **≈42** means it
    would rank 42nd if it were in the list.
  * Searched stocks are remembered in your browser. Remove one with ×, and use **⟳ Fetch latest** in the detail panel to
    update one.
* **Try it offline:** set `"DataSource": "Demo"` in `appsettings.json`. Every number is then made up, and the page says
  so in a banner.
* **Change the port:** edit `"Urls"` in `appsettings.json`.

## Data sources

| What | Where from | Notes |
|---|---|---|
| All NSE symbols (for search) | NSE `EQUITY_L.csv` (nsearchives.nseindia.com), saved in `Data/nse-equities.csv` for 7 days | Falls back to Yahoo Finance search if NSE refuses |
| NIFTY 50 members | niftyindices.com `ind_nifty50list.csv`, downloaded at start | Falls back to the bundled list (effective 30 Sep 2026) |
| SENSEX members | Bundled list in `Services/Constituents.cs` (effective 21 Dec 2026) | BSE has no simple download. Edit it after each June/December review |
| Price, P/E, EPS, analyst growth estimates, sector | Yahoo Finance `quoteSummary` | Unofficial and free. Needs a session cookie and "crumb", which the app handles |
| Annual EPS, net profit, EBIT, total assets, current liabilities, debt, equity | Yahoo Finance `fundamentals-timeseries` | Usually 4 financial years; used for ROE, ROCE, D/E and EPS CAGR |
| 1-year price history (chart) | Zerodha Kite Connect if set up, otherwise Yahoo Finance `chart` | See below |

The page shows the data source and the last-updated time (IST) at the top. Each stock's detail panel shows its own
fetch time. Yahoo's endpoints are undocumented and can change or rate-limit (HTTP 429) without notice. When a fetch
fails, the previous good data is kept and a ⚠ appears in the Data column.

### Zerodha Kite (optional)

Kite has no fundamentals (P/E, ROE and so on), only prices, so it is used for the price history only. Historical
candles need the **paid Kite Connect plan (₹500/month)**. The free Personal plan has no market data, and without Kite the
app uses Yahoo prices.

1. In `appsettings.json` set `Kite:ApiKey` and `Kite:ApiSecret`.
2. In the Kite developer console set the app's redirect URL to `http://localhost:5080/kite/callback`.
3. Open <http://localhost:5080/kite/login> once a day. The day's access token is saved in `Data/kite-token.txt`.
   Or paste today's token into `Kite:AccessToken` instead.

## How the ranking works

1. **Metrics**
   * **P/E**: price ÷ trailing 12-month EPS. A loss-making stock scores 0 here.
   * **PEG**: P/E ÷ growth, using the rules below.
   * **ROE**: net profit ÷ average equity, from the latest two years.
   * **ROCE**: EBIT ÷ (total assets − current liabilities).
   * **Debt/Equity**: total debt ÷ shareholders' equity.
   * **EPS growth**: 3–5 year growth, using the same rules as PEG.
2. **PEG = P/E ÷ annual EPS growth**, with growth as a percentage number (20% growth means 20).
   * **Which growth figure:**
     * **3–5 year growth (preferred):** the EPS CAGR over the last 4–6 years and the analysts' "+5y" estimate are
       compared, and the **lower** is used. This PEG is marked **Reliable**.
     * **1-year figure (fallback):** used only when no 3–5 year figure exists. The order is: the analysts' next-year
       estimate, then forward EPS against trailing EPS, then last year's EPS growth. This PEG is marked **Indicative**
       (shown as ≈) and counts at half weight in the score.
   * **Negative or volatile earnings:** the PEG is still calculated and shown, but for **reference only**. It is left
     out of the score.
   * **Growth of 2% or less (or negative):** no PEG. The page shows the reason.
   * **Bands:**
     * below 0.5: potentially undervalued
     * 0.5–1.0: attractive valuation
     * 1.0–1.5: reasonably valued
     * 1.5–2.0: relatively expensive
     * above 2.0: potentially overvalued
   * **PEG score:** half comes from the band and half from the comparison with peers.
   * A latest-year EPS jump above 40% that is more than twice the trend is flagged as exceptional.
3. **Peer comparison:** each metric is scored 0–100 by percentile. 60% of that comes from the stock's NSE industry and
   40% from all index stocks. Industries with fewer than 3 stocks use all stocks only.
4. **Banks, NBFCs and insurers:** ROCE and D/E are left out for them.
5. **Overall score:** the weighted average of the metric scores that are available. Weights default to
   20/20/15/15/15/15 and can be changed on the page. Missing or ruled-out metrics share their weight among the others.
6. **Priority:**
   * 65 and above: High priority.
   * 50 to 65: Worth a look.
   * Below 50: Lower priority.
   * Under 60% data coverage: Insufficient data, listed last.

All thresholds are constants at the top of `Services/Analyzer.cs` and `Services/Scorer.cs`.

## API

| Endpoint | Purpose |
|---|---|
| `GET /api/rankings?index=NIFTY50\|SENSEX\|ALL&pe=20&peg=20&roe=15&roce=15&de=15&growth=15` | Ranked list with every metric, score, flag and annual figure |
| `GET /api/search?q=irctc` | Up to 10 NSE stocks matching a symbol or name |
| `GET /api/stock/{symbol}[?fresh=true&pe=20...]` | Any NSE stock with every metric, scored against the index stocks |
| `GET /api/history/{symbol}` | 1-year daily closes (Kite or Yahoo) |
| `POST /api/refresh[?all=true]` | Start a background refresh |
| `GET /api/status` | Refresh progress, Kite status |

## Files

```
Program.cs                    endpoints, startup refresh
Services/Constituents.cs      NIFTY 50 download + bundled NIFTY 50 / SENSEX lists
Services/NseSymbols.cs        NSE equity list and stock search
Services/YahooClient.cs       Yahoo Finance (crumb, quoteSummary, fundamentals-timeseries, chart)
Services/KiteClient.cs        Kite Connect (instruments, historical candles, login)
Services/Analyzer.cs          metrics and PEG rules
Services/Scorer.cs            industry-relative scoring, weights, tiers
Services/StockDataService.cs  cache, background refresh, demo data
wwwroot/                      the page (index.html, app.css, app.js)
```
