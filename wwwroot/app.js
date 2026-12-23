"use strict";

// ---- State --------------------------------------------------------------------------------------------------------------
// The server's defaults (appsettings.json) replace these after the first load; the page remembers your own changes.
let DEFAULT_WEIGHTS = { pe: 20, peg: 20, roe: 15, roce: 15, de: 15, growth: 15 };
const WEIGHT_LABELS = { pe: "P/E", peg: "PEG", roe: "ROE", roce: "ROCE", de: "Debt / Equity", growth: "EPS growth (3–5 yr)" };
const SORT_KEYS = { Rank: "rank", Name: "name", Score: "score", PE: "pe", PEG: "peg", ROE: "roe", ROCE: "roce",
  DebtToEquity: "debtToEquity", GrowthUsed: "growthUsed", Coverage: "coverage" };

const state = {
  index: localStorage.getItem("sr.index") || "NIFTY50",
  weights: loadWeights(),
  data: null,
  sortKey: "rank",
  sortAsc: true,
  selected: null,
  polling: null,
  searched: loadSearched(),   // symbols found with the search box, newest first
  searchedData: {},           // symbol -> analysed stock
};

function loadSearched() {
  try { return JSON.parse(localStorage.getItem("sr.searched") || "[]"); } catch { return []; }
}

function saveSearched() { localStorage.setItem("sr.searched", JSON.stringify(state.searched)); }

const $ = (id) => document.getElementById(id);
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const nf1 = new Intl.NumberFormat("en-IN", { maximumFractionDigits: 1, minimumFractionDigits: 1 });
const nf2 = new Intl.NumberFormat("en-IN", { maximumFractionDigits: 2, minimumFractionDigits: 2 });
const nf0 = new Intl.NumberFormat("en-IN", { maximumFractionDigits: 0 });

function loadWeights() {
  try { const w = JSON.parse(localStorage.getItem("sr.weights") || "null"); return w ? { ...DEFAULT_WEIGHTS, ...w } : null; }
  catch { return null; }
}

function fmtTime(iso) {
  if (!iso) return "–";
  const d = new Date(iso);
  return d.toLocaleString("en-IN", { timeZone: "Asia/Kolkata", day: "2-digit", month: "short", year: "numeric", hour: "2-digit", minute: "2-digit" }) + " IST";
}

function tierClass(tier) {
  return { "High priority": "high", "Worth a look": "look", "Lower priority": "low" }[tier] || "na";
}

// ---- Loading ------------------------------------------------------------------------------------------------------------
async function load() {
  const q = new URLSearchParams({ index: state.index, ...(state.weights || {}) });
  const res = await fetch(`/api/rankings?${q}`);
  if (!res.ok) { $("rows").innerHTML = `<tr><td colspan="10" class="empty">Could not load the ranking (HTTP ${res.status}).</td></tr>`; return; }
  state.data = await res.json();
  if (!state.weights) {
    const w = state.data.weights;
    DEFAULT_WEIGHTS = { pe: w.pe, peg: w.peg, roe: w.roe, roce: w.roce, de: w.debtToEquity, growth: w.earningsGrowth };
    state.weights = { ...DEFAULT_WEIGHTS };
    renderWeights();
  }
  renderMeta();
  renderFilters();
  renderCards();
  renderRows();
  renderRefresh(state.data.refresh);
  loadSearchedStocks();
  if (state.selected) {
    const s = findStock(state.selected);
    if (s) openDrawer(s, false);
  }
}

function renderMeta() {
  const d = state.data;
  $("demoBanner").hidden = !d.demo;
  $("sourceText").textContent = d.dataSource;
  $("updatedText").textContent = d.lastUpdated
    ? `${fmtTime(d.lastUpdated)}${d.oldestData && d.oldestData !== d.lastUpdated ? ` (oldest stock: ${fmtTime(d.oldestData)})` : ""}`
    : "Not fetched yet. Click Refresh data.";
  $("constText").textContent = d.constituentsNote;
}

function renderFilters() {
  const sel = $("sectorFilter");
  const current = sel.value;
  const sectors = [...new Set(state.data.stocks.map((s) => s.sector).filter(Boolean))].sort();
  sel.innerHTML = `<option value="">All industries</option>` + sectors.map((s) => `<option${s === current ? " selected" : ""}>${esc(s)}</option>`).join("");
}

function renderCards() {
  const stocks = state.data.stocks;
  const ranked = stocks.filter((s) => s.tier !== "Insufficient data");
  const count = (t) => stocks.filter((s) => s.tier === t).length;
  const top = ranked.slice(0, 5);

  const bySector = {};
  for (const s of ranked) (bySector[s.sector] ||= []).push(s);
  const bestPerSector = Object.entries(bySector)
    .filter(([, list]) => list.length >= 2)
    .map(([sector, list]) => ({ sector, s: list[0] }))
    .sort((a, b) => b.s.score - a.s.score).slice(0, 5);

  $("summaryCards").innerHTML = `
    <div class="card"><h3>Top 5 to research</h3><ol>${top.map((s) =>
      `<li data-sym="${esc(s.symbol)}">${esc(s.name)} <small>${nf1.format(s.score)}</small></li>`).join("") || "<li>No data yet</li>"}</ol></div>
    <div class="card"><h3>Best in industry</h3><ol>${bestPerSector.map((x) =>
      `<li data-sym="${esc(x.s.symbol)}">${esc(x.s.name)} <small>${esc(x.sector)}</small></li>`).join("") || "<li>No data yet</li>"}</ol></div>
    <div class="card"><h3>Priority mix</h3>
      <div><span class="tier t-high">High priority</span> <b>${count("High priority")}</b></div>
      <div style="margin-top:6px"><span class="tier t-look">Worth a look</span> <b>${count("Worth a look")}</b></div>
      <div style="margin-top:6px"><span class="tier t-low">Lower priority</span> <b>${count("Lower priority")}</b></div>
      <div style="margin-top:6px"><span class="tier t-na">Insufficient data</span> <b>${count("Insufficient data")}</b></div></div>
    <div class="card"><h3>${esc(state.data.index)}</h3><div class="big">${stocks.length}</div><div>stocks ranked</div>
      <div style="margin-top:6px;color:var(--muted);font-size:12px">${stocks.filter((s) => s.peg != null).length} with a usable PEG</div></div>`;
  for (const li of $("summaryCards").querySelectorAll("li[data-sym]")) {
    li.onclick = () => openDrawer(stocks.find((s) => s.symbol === li.dataset.sym));
  }
}

function visibleStocks() {
  const text = $("search").value.trim().toLowerCase();
  const sector = $("sectorFilter").value;
  const tier = $("tierFilter").value;
  let list = state.data.stocks.filter((s) =>
    (!text || s.name.toLowerCase().includes(text) || s.symbol.toLowerCase().includes(text)) &&
    (!sector || s.sector === sector) && (!tier || s.tier === tier));

  const k = state.sortKey;
  const dir = state.sortAsc ? 1 : -1;
  list = [...list].sort((a, b) => {
    const va = a[k], vb = b[k];
    if (va == null && vb == null) return a.rank - b.rank;
    if (va == null) return 1;   // missing values always last
    if (vb == null) return -1;
    if (typeof va === "string") return va.localeCompare(vb) * dir;
    return (va - vb) * dir;
  });
  return list;
}

function cell(value, fmt, opts = {}) {
  if (value == null) return `<span class="na" title="${esc(opts.why || "Not available")}">–</span>`;
  let cls = "val";
  if (opts.good != null && opts.good(value)) cls += " g";
  else if (opts.bad != null && opts.bad(value)) cls += " b";
  return `<span class="${cls}">${fmt(value)}</span>`;
}

/** One table row. searched = a stock found with the search box (rank shows where it would stand). */
function rowHtml(s, searched = false) {
  const t = tierClass(s.tier);
  const metric = (key) => s.metrics.find((m) => m.key === key);
  const finNote = "Not used for banks, NBFCs and insurers";
  const growth = s.growthUsed != null
    ? `${cell(s.growthUsed, (v) => nf1.format(v) + "%", { good: (v) => v >= 15, bad: (v) => v < 0 })}${s.earningsVolatile ? ' <span class="warn" title="Volatile earnings">⚠</span>' : ""}
       <small>hist ${s.historicalEpsCagr != null ? nf1.format(s.historicalEpsCagr) + "%" : "–"} · fcst ${s.forecastGrowth != null ? nf1.format(s.forecastGrowth) + "%" : "–"}</small>`
    : cell(null, null, { why: metric("EarningsGrowth")?.note });
  const rank = searched
    ? `<span title="${esc(s.rankContext || "")}">${s.inIndex ? "" : "≈"}${s.rank}</span>`
    : s.rank;
  const chips = s.indices.length
    ? s.indices.map((i) => `<span class="chip idx">${esc(i)}</span>`).join("")
    : `<span class="chip other" title="${esc(s.rankContext || "")}">Not in index</span>`;
  return `<tr data-sym="${esc(s.symbol)}" class="${s.tier === "Insufficient data" ? "dim" : ""}">
    <td class="rank">${rank}</td>
    <td class="stock"><div class="nm">${esc(s.name)}${searched ? ` <button class="x" data-remove="${esc(s.symbol)}" title="Remove from searched stocks">×</button>` : ""}</div>
      <div class="sy">${esc(s.symbol)} · <span class="chip">${esc(s.sector)}</span>${chips}</div></td>
    <td><div class="score"><div class="bar"><div class="fill-${t}" style="width:${s.score ?? 0}%"></div></div>
      <b>${s.score != null ? nf0.format(s.score) : "–"}</b> <span class="tier t-${t}">${esc(s.tier)}</span></div></td>
    <td class="num">${cell(s.pe, nf1.format, { why: metric("PE")?.note })}</td>
    <td class="num">${pegBadge(s)}</td>
    <td class="num">${cell(s.roe, (v) => nf1.format(v) + "%", { good: (v) => v >= 18, bad: (v) => v < 10 })}</td>
    <td class="num">${s.isFinancial ? `<span class="na" title="${finNote}">n/a</span>` : cell(s.roce, (v) => nf1.format(v) + "%", { good: (v) => v >= 18, bad: (v) => v < 10, why: metric("ROCE")?.note })}</td>
    <td class="num">${s.isFinancial ? `<span class="na" title="${finNote}">n/a</span>` : cell(s.debtToEquity, nf2.format, { good: (v) => v <= 0.3, bad: (v) => v > 1.5, why: metric("DebtToEquity")?.note })}</td>
    <td class="num growth">${growth}</td>
    <td class="num">${Math.round(s.coverage * 100)}%${s.error ? ' <span class="warn" title="' + esc(s.error) + '">⚠</span>' : ""}</td>
  </tr>`;
}

function renderRows() {
  const list = visibleStocks();
  $("countText").textContent = `${list.length} of ${state.data.stocks.length} stocks`;
  for (const th of document.querySelectorAll("thead th")) {
    const key = SORT_KEYS[th.dataset.sort];
    th.classList.toggle("sorted", key === state.sortKey);
    th.classList.toggle("asc", key === state.sortKey && state.sortAsc);
  }

  if (list.length === 0) {
    const text = $("search").value.trim();
    const guess = suggestItems.find((m) => !m.inIndex) || suggestItems[0];
    const sym = guess ? guess.symbol : text.toUpperCase().replace(/\s+/g, "");
    $("rows").innerHTML = state.data.stocks.length && text
      ? `<tr><td colspan="10" class="empty">"${esc(text)}" is not in ${esc(state.data.index)}.
           ${/^[A-Z0-9&-]{1,20}$/.test(sym) ? `<br><button class="btn primary" style="margin-top:10px" onclick="analyse('${esc(sym)}')">Analyse ${esc(guess ? `${guess.symbol} · ${guess.name}` : sym)} from NSE</button>` : ""}</td></tr>`
      : `<tr><td colspan="10" class="empty">${state.data.stocks.length ? "No stocks match the filters." : "No data yet. Click Refresh data."}</td></tr>`;
    return;
  }

  $("rows").innerHTML = list.map((s) => rowHtml(s)).join("");

  for (const tr of $("rows").querySelectorAll("tr[data-sym]")) {
    tr.onclick = () => openDrawer(state.data.stocks.find((s) => s.symbol === tr.dataset.sym));
  }
}

function findStock(sym) {
  return state.searchedData[sym] || (state.data && state.data.stocks.find((s) => s.symbol === sym));
}

// ---- Search any NSE stock -------------------------------------------------------------------------------------------------
async function fetchStock(sym, fresh = false) {
  const q = new URLSearchParams({ ...(state.weights || {}), ...(fresh ? { fresh: "true" } : {}) });
  const res = await fetch(`/api/stock/${encodeURIComponent(sym)}?${q}`);
  const body = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(body.error || `HTTP ${res.status}`);
  return body;
}

async function loadSearchedStocks() {
  if (state.searched.length === 0) { renderSearched(); return; }
  const results = await Promise.all(state.searched.map((sym) => fetchStock(sym).catch(() => null)));
  state.searched.forEach((sym, i) => { if (results[i]) state.searchedData[sym] = results[i]; });
  renderSearched();
}

function renderSearched() {
  const list = state.searched.map((sym) => state.searchedData[sym]).filter(Boolean);
  $("searchedSection").hidden = list.length === 0 && !state.pending;
  $("searchedRows").innerHTML =
    (state.pending ? `<tr><td colspan="10" class="empty">Fetching ${esc(state.pending)} and comparing it with its index peers…</td></tr>` : "") +
    list.map((s) => rowHtml(s, true)).join("");
  for (const tr of $("searchedRows").querySelectorAll("tr[data-sym]")) {
    tr.onclick = (e) => {
      if (e.target.dataset.remove) {
        e.stopPropagation();
        state.searched = state.searched.filter((x) => x !== e.target.dataset.remove);
        delete state.searchedData[e.target.dataset.remove];
        saveSearched();
        renderSearched();
        return;
      }
      openDrawer(state.searchedData[tr.dataset.sym]);
    };
  }
}

async function analyse(sym, fresh = false) {
  closeSuggest();
  $("search").value = "";   // the text would otherwise keep filtering the index table
  renderRows();
  state.pending = sym;
  renderSearched();
  $("searchedSection").scrollIntoView({ behavior: "smooth", block: "start" });
  try {
    const s = await fetchStock(sym, fresh);
    state.searchedData[s.symbol] = s;
    state.searched = [s.symbol, ...state.searched.filter((x) => x !== s.symbol)].slice(0, 20);
    saveSearched();
    state.pending = null;
    renderSearched();
    openDrawer(s);
  } catch (e) {
    state.pending = null;
    renderSearched();
    toast(`${sym}: ${e.message}`);
  }
}

var suggestTimer, suggestItems = [], suggestIndex = -1;
function closeSuggest() { $("suggest").hidden = true; suggestIndex = -1; }

function renderSuggest() {
  const box = $("suggest");
  const text = $("search").value.trim();
  if (!text) { closeSuggest(); return; }
  box.innerHTML = suggestItems.map((m, i) => `<div class="sg${i === suggestIndex ? " on" : ""}" data-sym="${esc(m.symbol)}">
      <b>${esc(m.symbol)}</b> <span>${esc(m.name)}</span>${m.inIndex ? '<span class="chip idx">index</span>' : ""}</div>`).join("") ||
    `<div class="sg none">No NSE stock matches "${esc(text)}". Press Enter to try it as a symbol.</div>`;
  box.hidden = false;
  for (const el of box.querySelectorAll(".sg[data-sym]")) el.onmousedown = (e) => { e.preventDefault(); analyse(el.dataset.sym); };
}

$("search").addEventListener("input", () => {
  renderRows(); // the same text also filters the index table
  clearTimeout(suggestTimer);
  const text = $("search").value.trim();
  if (text.length < 2) { closeSuggest(); return; }
  suggestTimer = setTimeout(async () => {
    try {
      const res = await fetch(`/api/search?q=${encodeURIComponent(text)}`);
      suggestItems = res.ok ? await res.json() : [];
    } catch {
      suggestItems = [];
    }
    if ($("search").value.trim() !== text) return; // the user kept typing
    suggestIndex = suggestItems.length ? 0 : -1;
    renderSuggest();
    renderRows(); // the empty-table button names the best NSE match
  }, 200);
});

$("search").addEventListener("keydown", (e) => {
  if (e.key === "ArrowDown" || e.key === "ArrowUp") {
    if (!suggestItems.length) return;
    e.preventDefault();
    suggestIndex = (suggestIndex + (e.key === "ArrowDown" ? 1 : suggestItems.length - 1)) % suggestItems.length;
    renderSuggest();
  } else if (e.key === "Enter") {
    const pick = suggestItems[suggestIndex];
    const typed = $("search").value.trim().toUpperCase();
    if (pick) analyse(pick.symbol);
    else if (/^[A-Z0-9&-]{1,20}$/.test(typed)) analyse(typed);
  } else if (e.key === "Escape") {
    closeSuggest();
  }
});
$("search").addEventListener("blur", () => setTimeout(closeSuggest, 150));

// ---- PEG ------------------------------------------------------------------------------------------------------------------
const PEG_BANDS = [
  { max: 0.5, label: "Potentially undervalued", range: "Below 0.5", cls: "g" },
  { max: 1.0, label: "Attractive valuation", range: "0.5 – 1.0", cls: "g" },
  { max: 1.5, label: "Reasonably valued", range: "1.0 – 1.5", cls: "" },
  { max: 2.0, label: "Relatively expensive", range: "1.5 – 2.0", cls: "b" },
  { max: Infinity, label: "Potentially overvalued", range: "Above 2.0", cls: "b" },
];

function pegBadge(s) {
  if (s.peg == null) {
    const why = s.pe == null ? "no P/E" : /EPS growth is/.test(s.pegNote || "") ? "growth ≤ 2%" : "no growth data";
    return `<span class="na" title="${esc(s.pegNote || s.pegBasis)}">n/a</span><small class="why">${why}</small>`;
  }
  const band = PEG_BANDS.find((b) => b.label === s.pegBand) || {};
  const marker = s.pegQuality === "Indicative" ? "≈" : "";
  const cls = s.pegQuality === "Reference only" ? "val ref" : `val ${band.cls || ""}`;
  const tip = `${s.pegBand}. P/E ${nf1.format(s.pe)} ÷ growth ${nf1.format(s.pegGrowth)} = ${nf2.format(s.peg)}. Growth from ${s.pegBasis}.${s.pegNote ? " " + s.pegNote : ""}`;
  return `<span class="${cls}" title="${esc(tip)}">${marker}${nf2.format(s.peg)}</span>`;
}

function pegSection(s) {
  const pe = s.pe != null ? nf1.format(s.pe) : "–";
  const step1 = s.pe == null
    ? `<p>P/E cannot be calculated: ${esc(s.pegNote || "no P/E")}</p>`
    : `<div class="calc"><span>Step 1 · P/E</span> = Price ÷ EPS = ${s.price != null ? "₹" + nf2.format(s.price) : "–"} ÷ ${s.trailingEps != null ? "₹" + nf2.format(s.trailingEps) : "–"} = <b>${pe}</b></div>`;
  const step2 = s.peg == null
    ? `<div class="calc"><span>Step 2 · PEG</span> not calculated: ${esc(s.pegNote || s.pegBasis)}</div>`
    : `<div class="calc"><span>Step 2 · PEG</span> = P/E ÷ annual EPS growth (%) = ${pe} ÷ ${nf1.format(s.pegGrowth)} = <b>${nf2.format(s.peg)}</b>
         <span class="tier ${s.pegQuality === "Reliable" ? "t-high" : s.pegQuality === "Indicative" ? "t-look" : "t-na"}">${esc(s.pegQuality)}</span></div>
       <p class="src" style="margin:4px 0 0">Growth used: ${nf1.format(s.pegGrowth)}% a year, from ${esc(s.pegBasis)}.${s.pegNote ? " " + esc(s.pegNote) : ""}</p>`;
  const growthLine = `3–5 yr history ${s.historicalEpsCagr != null ? nf1.format(s.historicalEpsCagr) + "%/yr over " + s.historicalYears + " yrs" : "n/a"} · ` +
    `analysts' 5-yr ${s.forecastGrowth != null ? nf1.format(s.forecastGrowth) + "%/yr" : "n/a"} · analysts' next year ${s.forecastNextYear != null ? nf1.format(s.forecastNextYear) + "%" : "n/a"}`;
  const table = `<table class="annual peg-bands"><thead><tr><th>PEG ratio</th><th>Interpretation</th></tr></thead><tbody>${
    PEG_BANDS.map((b) => `<tr class="${b.label === s.pegBand ? "here" : ""}"><td>${b.range}</td><td>${b.label}${b.label === s.pegBand ? " ◀ this stock" : ""}</td></tr>`).join("")
  }</tbody></table><p class="src">General screening guidelines, not universal valuation rules.</p>`;
  return `<div class="section"><h3>PEG ratio</h3>${step1}${step2}
    <p class="src" style="margin:8px 0 10px">EPS growth available: ${growthLine}</p>${table}</div>`;
}

// ---- Stock detail -------------------------------------------------------------------------------------------------------
function ring(score, tier) {
  const v = score ?? 0, r = 58, c = 2 * Math.PI * r;
  const color = { high: "#11865a", look: "#b7791f", low: "#c0392b", na: "#a3adbb" }[tierClass(tier)];
  return `<svg class="ring" viewBox="0 0 140 140">
    <circle cx="70" cy="70" r="${r}" fill="none" stroke="#eef0f4" stroke-width="12"/>
    <circle cx="70" cy="70" r="${r}" fill="none" stroke="${color}" stroke-width="12" stroke-linecap="round"
      stroke-dasharray="${(c * v) / 100} ${c}" transform="rotate(-90 70 70)"/>
    <text x="70" y="70" text-anchor="middle" font-size="32" fill="#16202e">${score != null ? Math.round(score) : "–"}</text>
    <text x="70" y="92" text-anchor="middle" font-size="11" fill="#5d6b7e">out of 100</text></svg>`;
}

function metricRow(m, s) {
  const t = m.score == null ? "na" : m.score >= 65 ? "high" : m.score >= 40 ? "look" : "low";
  const median = m.sectorMedian == null ? "–"
    : m.key === "PE" ? nf1.format(m.sectorMedian)
    : m.key === "PEG" || m.key === "DebtToEquity" ? nf2.format(m.sectorMedian)
    : nf1.format(m.sectorMedian) + "%";
  const scoreText = m.score == null ? "left out" : nf0.format(m.score);
  return `<div class="metric">
    <div class="lbl">${esc(m.label)}<small>${m.lowerIsBetter ? "lower is better" : "higher is better"} · industry median ${median}</small></div>
    <div class="val"><b>${esc(m.display)}</b></div>
    <div class="bar"><div class="fill-${t}" style="width:${m.score ?? 0}%"></div></div>
    <div class="sc" title="${m.weightUsed ? `${m.weightUsed}% of this stock's score` : "Not part of this stock's score"}">${scoreText}</div>
    ${m.note ? `<div class="note">${esc(m.note)}</div>` : ""}
  </div>`;
}

function annualTable(s) {
  const years = (s.annual || []).slice(-6);
  if (years.length === 0) return "<p class='src'>No annual statement data.</p>";
  const cr = (v) => (v == null ? "–" : nf0.format(v / 1e7));
  const rows = [
    ["Diluted EPS (₹)", (y) => (y.dilutedEps == null ? "–" : nf2.format(y.dilutedEps))],
    ["Net profit (₹ cr)", (y) => cr(y.netIncome)],
    ["EBIT (₹ cr)", (y) => cr(y.ebit)],
    ["Equity (₹ cr)", (y) => cr(y.equity)],
    ["Total debt (₹ cr)", (y) => cr(y.totalDebt)],
  ];
  return `<table class="annual"><thead><tr><th>Year ending</th>${years.map((y) => `<th>${esc(y.periodEnd.slice(0, 7))}</th>`).join("")}</tr></thead>
    <tbody>${rows.map(([label, f]) => `<tr><td>${label}</td>${years.map((y) => `<td>${f(y)}</td>`).join("")}</tr>`).join("")}</tbody></table>`;
}

function priceChart(h) {
  const pts = h.candles;
  if (!pts || pts.length < 2) return `<p class="err">No price history${h.error ? `: ${esc(h.error)}` : ""}.</p>`;
  const W = 680, H = 180, P = 28;
  const closes = pts.map((p) => p.close);
  const min = Math.min(...closes), max = Math.max(...closes);
  const x = (i) => P + (i * (W - 2 * P)) / (pts.length - 1);
  const y = (v) => H - P - ((v - min) * (H - 2 * P)) / (max - min || 1);
  const path = pts.map((p, i) => `${i ? "L" : "M"}${x(i).toFixed(1)},${y(p.close).toFixed(1)}`).join(" ");
  const first = closes[0], last = closes[closes.length - 1];
  const change = ((last / first) - 1) * 100;
  const color = change >= 0 ? "#11865a" : "#c0392b";
  return `<svg class="chart" viewBox="0 0 ${W} ${H}" preserveAspectRatio="none">
      <path d="${path} L${x(pts.length - 1)},${H - P} L${x(0)},${H - P} Z" fill="${color}" opacity=".08"/>
      <path d="${path}" fill="none" stroke="${color}" stroke-width="2"/>
      <text x="${P}" y="14" font-size="11" fill="#5d6b7e">High ₹${nf2.format(max)}</text>
      <text x="${P}" y="${H - 8}" font-size="11" fill="#5d6b7e">Low ₹${nf2.format(min)}</text>
      <text x="${W - P}" y="14" font-size="12" text-anchor="end" fill="${color}" font-weight="700">1 yr ${change >= 0 ? "+" : ""}${nf1.format(change)}%</text>
    </svg>
    <div class="src">${esc(pts[0].date)} to ${esc(pts[pts.length - 1].date)} · daily closes · Source: ${esc(h.source)} · fetched ${fmtTime(h.fetchedAt)}</div>`;
}

async function openDrawer(s, animate = true) {
  if (!s) return;
  state.selected = s.symbol;
  const t = tierClass(s.tier);

  $("drawerBody").innerHTML = `
    <div class="d-head">
      <div><h2>${esc(s.name)}</h2>
        <div class="sy">${esc(s.symbol)} · ${esc(s.sector)}${s.industry && s.industry !== s.sector ? " · " + esc(s.industry) : ""} ${s.indices.map((i) => `<span class="chip idx">${esc(i)}</span>`).join("")}</div></div>
      <button class="close" aria-label="Close" onclick="closeDrawer()">×</button>
    </div>
    <div class="d-top">
      ${ring(s.score, s.tier)}
      <div>
        ${s.rankContext ? `<div class="ctx">${esc(s.rankContext)} <button class="btn ghost small" onclick="analyse('${esc(s.symbol)}', true)">⟳ Fetch latest</button></div>` : ""}
        <div style="margin-bottom:10px"><span class="tier t-${t}" style="font-size:13px">${s.inIndex === false ? "≈" : ""}#${s.rank} · ${esc(s.tier)}</span>
          <span style="color:var(--muted);margin-left:8px">data coverage ${Math.round(s.coverage * 100)}%</span></div>
        <div class="kv">
          <div><span>Price</span><b>${s.price != null ? "₹" + nf2.format(s.price) : "–"}</b></div>
          <div><span>Market cap</span><b>${s.marketCapCr != null ? "₹" + nf0.format(s.marketCapCr) + " cr" : "–"}</b></div>
          <div><span>P/E</span><b>${s.pe != null ? nf1.format(s.pe) : "–"}</b></div>
          <div><span>PEG</span><b>${s.peg != null ? (s.pegQuality === "Indicative" ? "≈" : "") + nf2.format(s.peg) : "n/a"}</b>${s.pegBand ? `<small style="display:block;color:var(--muted);font-size:11px">${esc(s.pegBand)}</small>` : ""}</div>
          <div><span>ROE</span><b>${s.roe != null ? nf1.format(s.roe) + "%" : "–"}</b></div>
          <div><span>${s.isFinancial ? "ROCE / D/E" : "ROCE"}</span><b>${s.isFinancial ? "n/a (lender)" : s.roce != null ? nf1.format(s.roce) + "%" : "–"}</b></div>
        </div>
      </div>
    </div>

    <div class="section"><h3>Score by metric (vs ${esc(s.sector)} peers and all stocks)</h3>
      ${s.metrics.map((m) => metricRow(m, s)).join("")}
    </div>

    ${pegSection(s)}

    ${s.flags.length ? `<div class="section"><h3>Things to check</h3><ul class="list flags">${s.flags.map((f) => `<li>${esc(f)}</li>`).join("")}</ul></div>` : ""}

    <div class="cols2">
      <div class="section"><h3>Strengths</h3>${s.strengths.length ? `<ul class="list pos">${s.strengths.map((x) => `<li>${esc(x)}</li>`).join("")}</ul>` : "<p class='src'>None stand out against peers.</p>"}</div>
      <div class="section"><h3>Concerns</h3>${s.concerns.length ? `<ul class="list neg">${s.concerns.map((x) => `<li>${esc(x)}</li>`).join("")}</ul>` : "<p class='src'>None stand out against peers.</p>"}</div>
    </div>

    <div class="section"><h3>1-year price</h3><div id="chartBox"><p class="src">Loading price history…</p></div></div>

    <div class="section"><h3>Annual figures</h3>${annualTable(s)}
      <div class="src">Fundamentals source: ${esc(s.source || "–")} · fetched ${fmtTime(s.fetchedAt)}</div>
      ${s.error ? `<div class="err">${esc(s.error)}</div>` : ""}
    </div>
    <p class="disclaimer" style="margin-top:16px;color:var(--muted)">A starting point for research, not a recommendation. Check the figures against the company's annual report.</p>`;

  $("drawer").classList.add("open");
  $("drawer").setAttribute("aria-hidden", "false");
  $("scrim").hidden = false;
  if (animate) $("drawer").scrollTop = 0;

  try {
    const res = await fetch(`/api/history/${encodeURIComponent(s.symbol)}`);
    const h = await res.json();
    if (state.selected === s.symbol) $("chartBox").innerHTML = priceChart(h);
  } catch (e) {
    $("chartBox").innerHTML = `<p class="err">Could not load price history.</p>`;
  }
}

function closeDrawer() {
  state.selected = null;
  $("drawer").classList.remove("open");
  $("drawer").setAttribute("aria-hidden", "true");
  $("scrim").hidden = true;
}
window.closeDrawer = closeDrawer;

// ---- Refresh ------------------------------------------------------------------------------------------------------------
function renderRefresh(r) {
  const running = r && r.running;
  $("refreshBtn").disabled = running;
  $("refreshBtn").classList.toggle("spin", !!running);
  $("refreshLabel").textContent = running ? "Refreshing…" : "Refresh data";
  $("refreshBanner").hidden = !running;
  if (running) {
    const pct = r.total ? (100 * r.done) / r.total : 0;
    $("progressBar").style.width = `${pct}%`;
    $("refreshText").textContent = `Fetching latest data: ${r.done} of ${r.total}${r.current ? ` (${r.current})` : ""}${r.failed ? `, ${r.failed} with problems` : ""}. The table updates as data arrives.`;
    startPolling();
  }
}

function startPolling() {
  if (state.polling) return;
  let lastDone = -1;
  state.polling = setInterval(async () => {
    const res = await fetch("/api/status");
    const s = await res.json();
    renderRefresh(s.refresh);
    if (s.refresh.done !== lastDone && s.refresh.done % 5 === 0) { lastDone = s.refresh.done; load(); }
    if (!s.refresh.running) {
      clearInterval(state.polling);
      state.polling = null;
      await load();
      if (s.refresh.message) toast(s.refresh.message);
    }
  }, 2000);
}

function toast(text) {
  $("refreshBanner").hidden = false;
  $("refreshText").textContent = text;
  $("progressBar").style.width = "100%";
  setTimeout(() => { if (!state.polling) $("refreshBanner").hidden = true; }, 5000);
}

// ---- Weights ------------------------------------------------------------------------------------------------------------
function renderWeights() {
  if (!state.weights) return;
  $("weightGrid").innerHTML = Object.keys(DEFAULT_WEIGHTS).map((k) => `
    <label>${WEIGHT_LABELS[k]} <span class="wv" id="wv-${k}">${state.weights[k]}</span>
      <input type="range" min="0" max="40" step="1" value="${state.weights[k]}" data-w="${k}"></label>`).join("");
  let timer;
  for (const input of $("weightGrid").querySelectorAll("input")) {
    input.oninput = () => {
      state.weights[input.dataset.w] = Number(input.value);
      $(`wv-${input.dataset.w}`).textContent = input.value;
      localStorage.setItem("sr.weights", JSON.stringify(state.weights));
      clearTimeout(timer);
      timer = setTimeout(load, 250);
    };
  }
}

// ---- Wiring -------------------------------------------------------------------------------------------------------------
for (const b of document.querySelectorAll(".seg button")) {
  b.classList.toggle("on", b.dataset.index === state.index);
  b.onclick = () => {
    state.index = b.dataset.index;
    localStorage.setItem("sr.index", state.index);
    for (const x of document.querySelectorAll(".seg button")) x.classList.toggle("on", x === b);
    load();
  };
}

for (const th of document.querySelectorAll("thead th")) {
  th.onclick = () => {
    const key = SORT_KEYS[th.dataset.sort];
    if (state.sortKey === key) state.sortAsc = !state.sortAsc;
    else { state.sortKey = key; state.sortAsc = ["rank", "name", "pe", "peg", "debtToEquity"].includes(key); }
    renderRows();
  };
}

$("sectorFilter").onchange = renderRows;
$("tierFilter").onchange = renderRows;
$("scrim").onclick = closeDrawer;
document.addEventListener("keydown", (e) => { if (e.key === "Escape") closeDrawer(); });
$("weightsBtn").onclick = () => {
  const open = $("weightsPanel").hidden;
  $("weightsPanel").hidden = !open;
  $("weightsBtn").setAttribute("aria-expanded", String(open));
};
$("resetWeights").onclick = () => {
  state.weights = null;
  localStorage.removeItem("sr.weights");
  load();
};
$("refreshBtn").onclick = async (e) => {
  const res = await fetch(`/api/refresh${e.shiftKey ? "?all=true" : ""}`, { method: "POST" });
  const body = await res.json();
  renderRefresh(body.status);
  if (!body.status.running) toast(body.status.message || "Everything is up to date. Shift+click Refresh to re-fetch all stocks.");
};

renderWeights();
load();
