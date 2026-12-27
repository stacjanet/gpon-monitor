"use strict";

const APP_VERSION = "1.12.0";
const settings = { ontCardRefreshSeconds: 30 };

const $ = (s, el = document) => el.querySelector(s);
const view = $("#view");
const esc = (v) => v === null || v === undefined ? "" : String(v)
  .replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
const dash = (v, unit = "") => v === null || v === undefined || v === "" ? '<span class="muted">–</span>' : esc(v) + unit;

async function api(path, opts = {}) {
  let res;
  try {
    res = await fetch("/api" + path, { headers: { "Content-Type": "application/json" }, ...opts });
  } catch {
    throw new Error("Połączenie z aplikacją zostało przerwane przed odpowiedzią. " +
      "Sprawdź na serwerze: journalctl -u gponmonitor -n 50 oraz /opt/gponmonitor/logs/crash.log");
  }
  let data = null;
  try { data = await res.json(); } catch { /* brak treści */ }
  if (!res.ok) {
    if (data && data.error) throw new Error(data.error);
    if (res.status === 504) throw new Error("OLT odpowiada zbyt długo – serwer proxy przerwał połączenie (HTTP 504). Zwiększ proxy_read_timeout w nginx.");
    if (res.status === 502) throw new Error("Aplikacja nie odpowiada za serwerem proxy (HTTP 502). Sprawdź: systemctl status gponmonitor");
    throw new Error(`Błąd HTTP ${res.status}`);
  }
  return data;
}

function toast(msg, bad = false) {
  const t = $("#toast");
  t.textContent = msg;
  t.className = "toast" + (bad ? " bad" : "");
  t.hidden = false;
  clearTimeout(toast._t);
  toast._t = setTimeout(() => (t.hidden = true), 5000);
}

/* Telefon – ten sam warunek co w style.css. */
const phoneQuery = window.matchMedia("(max-width: 800px), (pointer: coarse) and (max-height: 500px) and (max-width: 1100px)");
const isPhone = () => phoneQuery.matches;

/* Na telefonie wiersze tabel .cards są kartami bez nagłówka, więc każda komórka dostaje podpis z nagłówka kolumny. */
function labelCells(root) {
  root.querySelectorAll("table.cards").forEach(t => {
    const names = [...t.querySelectorAll("thead th")].map(h => h.querySelector("input") ? "" : h.textContent.trim());
    t.querySelectorAll("tbody tr").forEach(tr => [...tr.cells].forEach((c, i) => { if (names[i]) c.dataset.label = names[i]; }));
  });
}

/* Szerokość wykresu w jednostkach SVG. Na telefonie równa szerokości na ekranie, żeby napisy nie malały. */
const chartWidth = (box, full) => isPhone() ? Math.max(280, Math.min(full, box.clientWidth || window.innerWidth - 32)) : full;

function crumbs(parts) {
  $("#crumbs").innerHTML = parts.map(p => p.href ? `<a href="${p.href}">${esc(p.text)}</a>` : esc(p.text)).join(" › ");
}

let olts = [];
/* Numer bieżącego widoku – wyniki zapytań z poprzedniego widoku są ignorowane. */
let viewGen = 0;
const stale = (g) => g !== viewGen;
async function getOlts() {
  if (!olts.length) olts = await api("/olts");
  return olts;
}

/* ------------------------------------------------------------ Strona główna */

function showConfigWarning(g) {
  api("/config-status").then(c => {
    const w = $("#cfg-warn");
    if (!stale(g) && w && c.error) w.innerHTML = `<div class="warnbox" style="border-color:var(--bad);color:#ffb3b3">${esc(c.error)}</div>`;
  }).catch(() => { });
}

async function renderHome() {
  crumbs([{ text: "Lista OLT" }]);
  const g = viewGen;
  const list = await getOlts();
  if (stale(g)) return;
  if (!list.length) {
    view.innerHTML = `<div id="cfg-warn"></div><div class="empty">Brak OLT w pliku devicesconfiguration.json</div>`;
    showConfigWarning(g);
    return;
  }
  view.innerHTML = `<h1>OLT</h1><div id="cfg-warn"></div><div id="alarm-warn"></div><div class="grid">${list.map((o, i) => `
    <a class="card" href="#/olt/${encodeURIComponent(o.id)}" data-card="${i}">
      <h3>${esc(o.name)} <span class="muted">${esc(o.model)}</span></h3>
      <div class="muted mono">${esc(o.host)}${o.description ? " · " + esc(o.description) : ""}</div>
      <div class="body loading">Odpytywanie OLT</div>
    </a>`).join("")}</div>`;

  showConfigWarning(g);
  showAlarmBanner(g);
  await Promise.all(list.map(async (o, i) => {
    const body = $(`[data-card="${i}"] .body`);
    if (!body) return;
    try {
      const s = await api(`/olts/${encodeURIComponent(o.id)}/status`);
      if (stale(g)) return;
      if (s.error) throw new Error(s.error);
      body.className = "body";
      body.innerHTML = `
        <div class="muted" style="margin-top:6px">${esc(s.sysName || "")} ${s.uptime ? "· uptime " + esc(s.uptime) : ""}</div>
        <div class="stats">
          <div class="stat"><b>${s.onts}</b><span>ONT</span></div>
          <div class="stat"><b class="lvl-ok">${s.ontsOnline}</b><span>online</span></div>
          <div class="stat"><b style="color:var(--bad)">${s.ontsOffline}</b><span>offline</span></div>
          <div class="stat"><b>${s.ponPortsUp}/${s.ponPorts}</b><span>porty PON up</span></div>
          <div class="stat" data-temp><b class="muted">…</b><span>maks. temp.</span></div>
        </div>`;
      api(`/olts/${encodeURIComponent(o.id)}/health`).then(h => {
        const el = $(`[data-card="${i}"] [data-temp] b`);
        if (stale(g) || !el) return;
        const t = h.maxBoardTemperatureC;
        const faulty = h.boards.filter(b => b.faulty).length;
        el.className = tempClass(t, h);
        el.textContent = t == null ? "–" : t + "°C";
        if (faulty) el.insertAdjacentHTML("afterend", `<span style="color:var(--bad)">⚠ ${faulty} ${plural(faulty, "karta", "karty", "kart")} z awarią</span>`);
        const hot = h.boards.filter(b => b.temperatureC === t)[0];
        if (hot) {
          const st = el.closest("[data-temp]");
          st.classList.add("clickable");
          st.title = "Wykres temperatury";
          st.addEventListener("click", (ev) => {
            ev.preventDefault(); ev.stopPropagation();
            location.hash = `#/olt/${encodeURIComponent(o.id)}/health?board=${encodeURIComponent(hot.frame + "/" + hot.slot)}`;
          });
        }
      }).catch(() => { const el = $(`[data-card="${i}"] [data-temp] b`); if (el) el.textContent = "–"; });
    } catch (e) {
      if (stale(g)) return;
      body.className = "body err";
      body.textContent = e.message;
    }
  }));
}

/* ------------------------------------------------------------ Lista ONT */

const state = { oltId: null, onts: [], sort: { key: "fsp", dir: 1 }, filter: { q: "", status: "", port: "", rx: "" } };

/* Sortowanie na telefonie, gdzie nie ma nagłówków kolumn do klikania. */
const ONT_SORTS = [["fsp:1", "Sortuj: port i ID"], ["description:1", "Sortuj: opis A–Z"], ["rxPower:1", "Sortuj: najsłabsza moc Rx"],
  ["lastDownTime:-1", "Sortuj: ostatnio rozłączone"]];

function fspKey(fsp) {
  return fsp.split("/").map(n => n.padStart(3, "0")).join("/");
}

async function renderOlt(id, tab) {
  const g = viewGen;
  const list = await getOlts();
  if (stale(g)) return;
  const olt = list.find(o => o.id === id);
  if (!olt) { view.innerHTML = `<div class="empty">Nie znaleziono OLT</div>`; return; }
  crumbs([{ text: "Lista OLT", href: "#/" }, { text: olt.name }]);
  state.oltId = id;

  const tabs = `<div class="tabs">
      <a href="#/olt/${encodeURIComponent(id)}" class="${tab ? "" : "active"}">ONT</a>
      <a href="#/olt/${encodeURIComponent(id)}/autofind" class="${tab === "autofind" ? "active" : ""}">Nowe ONT (autofind)</a>
      <a href="#/olt/${encodeURIComponent(id)}/drops" class="${tab === "drops" ? "active" : ""}">Spadki sygnału</a>
      <a href="#/olt/${encodeURIComponent(id)}/unused" class="${tab === "unused" ? "active" : ""}">Nieużywane ONT</a>
      <a href="#/olt/${encodeURIComponent(id)}/traffic" class="${tab === "traffic" ? "active" : ""}">Ruch PON</a>
      <a href="#/olt/${encodeURIComponent(id)}/health" class="${tab === "health" ? "active" : ""}">Stan OLT</a>
      <a href="#/olt/${encodeURIComponent(id)}/diag" class="${tab === "diag" ? "active" : ""}">Diagnostyka</a>
    </div>`;

  // Na telefonie zakładki przewijają się w bok – pokaż od razu tę aktywną.
  requestAnimationFrame(() => {
    const bar = $(".tabs"), active = $(".tabs a.active");
    if (bar && active) bar.scrollLeft = active.offsetLeft - (bar.clientWidth - active.offsetWidth) / 2;
  });

  if (tab === "unused") return renderUnused(olt, tabs);
  if (tab === "autofind") return renderAutofind(olt, tabs);
  if (tab === "register") return renderRegister(olt, tabs.replace('href="#/olt/' + encodeURIComponent(id) + '/autofind" class=""', 'href="#/olt/' + encodeURIComponent(id) + '/autofind" class="active"'));
  if (tab === "diag") return renderDiag(olt, tabs);
  if (tab === "drops") return renderDrops(olt, tabs);
  if (tab === "health") return renderHealth(olt, tabs);
  if (tab === "traffic") return renderTraffic(olt, tabs);
  const qParam = new URLSearchParams(location.hash.split("?")[1] || "").get("q");
  if (qParam) state.filter.q = qParam;

  view.innerHTML = `<h1>${esc(olt.name)} <span class="muted" style="font-weight:400">${esc(olt.model)} · ${esc(olt.host)}</span></h1>
    ${tabs}
    <div class="toolbar">
      <input type="search" id="q" placeholder="Szukaj: SN, opis, F/S/P, ONT ID…" value="${esc(state.filter.q)}"${isPhone() ? "" : " autofocus"}>
      <select id="f-status"><option value="">Wszystkie stany</option><option value="online">online</option><option value="offline">offline</option></select>
      <select id="f-port"><option value="">Wszystkie porty</option></select>
      <select id="f-rx"><option value="">Każda moc Rx</option><option value="bad">Rx poza normą</option></select>
      <select id="f-sort" class="phone-only" aria-label="Sortowanie">${ONT_SORTS.map(([v, t]) => `<option value="${v}">${t}</option>`).join("")}</select>
      <button id="reload">Odśwież z OLT</button>
      <div class="summary" id="summary"></div>
    </div>
    <div id="table" class="loading">Pobieranie listy ONT</div>`;

  $("#q").addEventListener("input", e => { state.filter.q = e.target.value; drawTable(); });
  $("#f-status").addEventListener("change", e => { state.filter.status = e.target.value; drawTable(); });
  $("#f-port").addEventListener("change", e => { state.filter.port = e.target.value; drawTable(); });
  $("#f-rx").addEventListener("change", e => { state.filter.rx = e.target.value; drawTable(); });
  $("#f-sort").addEventListener("change", e => {
    const [key, dir] = e.target.value.split(":");
    state.sort = { key, dir: +dir };
    drawTable();
  });
  $("#reload").addEventListener("click", () => loadOnts(true));
  $("#f-status").value = state.filter.status;
  $("#f-rx").value = state.filter.rx;
  await loadOnts(false);
}

async function loadOnts(refresh) {
  const g = viewGen;
  const btn = $("#reload");
  if (btn) btn.disabled = true;
  try {
    const r = await api(`/olts/${encodeURIComponent(state.oltId)}/onts${refresh ? "?refresh=true" : ""}`);
    if (stale(g)) return;
    state.onts = r.items;
    state.rx = { enabled: r.rxEnabled, at: r.rxAt, loading: r.rxLoading, error: r.rxError };
    if (r.rxEnabled && r.rxLoading) pollRx(g);
    const ports = [...new Set(state.onts.map(o => o.fsp))].sort((a, b) => fspKey(a).localeCompare(fspKey(b)));
    const sel = $("#f-port");
    sel.innerHTML = `<option value="">Wszystkie porty</option>` + ports.map(p => `<option>${esc(p)}</option>`).join("");
    sel.value = ports.includes(state.filter.port) ? state.filter.port : "";
    drawTable();
  } catch (e) {
    const t = $("#table");
    if (stale(g) || !t) return;
    t.className = "err";
    t.textContent = e.message;
  } finally {
    if (btn) btn.disabled = false;
  }
}

function rxInfo() {
  const rx = state.rx;
  if (!rx || !rx.enabled) return "";
  if (rx.loading) return `<span title="OLT liczy moc optyczną każdego ONT na żywo – na dużym OLT trwa to kilka minut">Rx: <b class="lvl-high">wczytywanie w tle…</b></span>`;
  if (rx.error && !rx.at) return `<span title="${esc(rx.error)}">Rx: <b style="color:var(--bad)">błąd</b></span>`;
  return rx.at ? `<span title="Moc Rx odświeżana w tle">Rx z <b>${esc(rx.at.slice(11, 16))}</b></span>` : "";
}

/* Dopóki moc Rx czyta się w tle, co 15 s dociągaj ją (bez ponownego czytania listy). */
function pollRx(g) {
  clearTimeout(pollRx.t);
  pollRx.t = setTimeout(async () => {
    if (stale(g) || !$("#table")) return;
    try {
      const r = await api(`/olts/${encodeURIComponent(state.oltId)}/rx`);
      if (stale(g)) return;
      const map = new Map(r.values.map(v => [`${v.ifIndex}.${v.ontId}`, v]));
      for (const o of state.onts) {
        const v = o.status === "online" ? map.get(`${o.ifIndex}.${o.ontId}`) : null;
        o.rxPower = v ? v.rx : null;
        o.rxLevel = v ? v.level : null;
      }
      state.rx = { enabled: true, at: r.at, loading: r.loading, error: r.error };
      drawTable();
      if (r.loading) pollRx(g);
    } catch { pollRx(g); }
  }, 15000);
}

function drawTable() {
  if (!$("#table") || !$("#summary")) return;
  const f = state.filter;
  const q = f.q.trim().toLowerCase();
  let rows = state.onts.filter(o =>
    (!f.status || o.status === f.status) &&
    (!f.port || o.fsp === f.port) &&
    (!f.rx || (o.rxLevel && o.rxLevel !== "ok")) &&
    (!q || [o.sn, o.description, o.fsp, `${o.fsp}/${o.ontId}`, String(o.ontId)]
      .some(v => v && v.toLowerCase().includes(q))));

  const { key, dir } = state.sort;
  const val = (o) => key === "fsp" ? fspKey(o.fsp) + "/" + String(o.ontId).padStart(4, "0")
    : key === "rxPower" ? (o.rxPower ?? 999 * dir)   // bez odczytu zawsze na końcu
    : (o[key] ?? "");
  rows.sort((a, b) => (val(a) > val(b) ? 1 : val(a) < val(b) ? -1 : 0) * dir);

  $("#f-sort").value = `${key}:${dir}`;

  const on = state.onts.filter(o => o.status === "online").length;
  $("#summary").innerHTML = `<span>Wyświetlono <b>${rows.length}</b></span><span>Online <b class="lvl-ok">${on}</b></span>
    <span>Offline <b style="color:var(--bad)">${state.onts.length - on}</b></span>${rxInfo()}`;

  const th = (k, t) => `<th data-k="${k}">${t}${key === k ? (dir > 0 ? " ▲" : " ▼") : ""}</th>`;
  const tbl = $("#table");
  tbl.className = "";
  if (!rows.length) { tbl.innerHTML = `<div class="empty">Brak ONT spełniających kryteria</div>`; return; }
  const shown = rows.slice(0, 2000);
  tbl.innerHTML = `<table class="ont-list${key === "lastDownTime" ? " by-time" : ""}"><thead><tr>
      ${th("fsp", "F/S/P : ID")}${th("sn", "SN")}${th("description", "Opis")}${th("status", "Stan")}
      ${th("rxPower", "Rx [dBm]")}${th("lastDownCause", "Ostatnia przyczyna rozłączenia")}${th("lastDownTime", "Ostatnie rozłączenie")}
    </tr></thead><tbody>${shown.map(o => `
      <tr data-if="${o.ifIndex}" data-id="${o.ontId}" class="${esc(o.status)}">
        <td class="mono">${esc(o.fsp)} : ${o.ontId}</td>
        <td class="mono">${dash(o.sn)}</td>
        <td class="desc">${dash(o.description)}</td>
        <td><span class="pill ${o.status}">${esc(o.status)}</span></td>
        <td class="num ${o.rxLevel ? "lvl-" + o.rxLevel : ""}">${o.rxPower !== null ? o.rxPower.toFixed(2) : '<span class="muted">–</span>'}</td>
        <td>${dash(o.lastDownCause)}</td>
        <td class="mono">${dash(o.lastDownTime)}</td>
      </tr>`).join("")}</tbody></table>
    ${rows.length > shown.length ? `<div class="muted" style="margin-top:8px">Pokazano pierwsze ${shown.length} z ${rows.length}. Zawęź wyszukiwanie.</div>` : ""}`;

  tbl.querySelectorAll("th").forEach(h => h.addEventListener("click", () => {
    const k = h.dataset.k;
    state.sort = { key: k, dir: state.sort.key === k ? -state.sort.dir : 1 };
    drawTable();
  }));
  tbl.querySelectorAll("tbody tr").forEach(tr => tr.addEventListener("click", () => {
    tbl.querySelectorAll("tr.sel").forEach(x => x.classList.remove("sel"));
    tr.classList.add("sel");
    openOnt(state.oltId, tr.dataset.if, tr.dataset.id);
  }));
}

/* ------------------------------------------------------------ Karta ONT */

const drawer = { olt: null, ifIndex: null, ontId: null, timer: null, data: null, busy: false };

function openOnt(oltId, ifIndex, ontId) {
  Object.assign(drawer, { olt: oltId, ifIndex, ontId, data: null });
  drawer.hist = createHistoryPanel(oltId, ifIndex, ontId);
  // Osobny wpis w historii: przycisk „wstecz” w telefonie zamyka kartę zamiast wychodzić z listy.
  if ($("#drawer").hidden) history.pushState({ ont: true }, "");
  $("#drawer").hidden = false;
  $("#backdrop").hidden = false;
  $("#d-title").textContent = "ONT " + ontId;
  $("#d-sub").textContent = "";
  $("#d-body").innerHTML = `<div class="loading">Odczyt ONT na żywo</div>`;
  const o = olts.find(x => x.id === oltId);
  $("#d-reset").hidden = !(o && o.actionsEnabled);
  $("#d-delete").hidden = !(o && o.actionsEnabled);
  loadOnt();
  scheduleOnt();
}

/* Zamknięcie przez użytkownika: cofa wpis dodany w openOnt, a kartę chowa popstate. */
function closeOnt() {
  if ($("#drawer").hidden) return;
  if (history.state && history.state.ont) history.back();
  else hideOnt();
}

function hideOnt() {
  clearInterval(drawer.timer);
  drawer.timer = null;
  $("#drawer").hidden = true;
  $("#backdrop").hidden = true;
}

function scheduleOnt() {
  clearInterval(drawer.timer);
  if ($("#d-auto").checked) drawer.timer = setInterval(loadOnt, settings.ontCardRefreshSeconds * 1000);
}

async function loadOnt() {
  if (drawer.busy || $("#drawer").hidden) return;
  drawer.busy = true;
  const { olt, ifIndex, ontId } = drawer;
  try {
    const d = await api(`/olts/${encodeURIComponent(olt)}/onts/${ifIndex}/${ontId}`);
    if (drawer.ifIndex !== ifIndex || drawer.ontId !== ontId || $("#drawer").hidden) return;
    drawer.data = d;
    renderOnt(d);
  } catch (e) {
    $("#d-body").innerHTML = `<div class="err">${esc(e.message)}</div>` +
      (drawer.data ? `<div class="muted">Pokazuję ostatni odczyt.</div>` : "");
    if (drawer.data) renderOnt(drawer.data, true);
  } finally {
    drawer.busy = false;
  }
}

function pw(v, level, label) {
  const cls = level ? "lvl-" + level : "";
  return `<div class="card"><b class="${cls}">${v === null || v === undefined ? "–" : v.toFixed(2)}</b><span>${label}</span></div>`;
}

function renderOnt(d, append = false) {
  $("#d-title").textContent = d.sn || "ONT " + d.ontId;
  $("#d-sub").innerHTML = `${esc(d.oltName)} · <span class="mono">${esc(d.fsp)} : ${d.ontId}</span>`;
  const online = d.status === "online";
  const kv = (rows) => `<dl class="kv">${rows.map(([k, v]) => `<dt>${k}</dt><dd>${v}</dd>`).join("")}</dl>`;
  const html = `
    <div class="section">
      <h4>Stan</h4>
      ${kv([
        ["Stan", `<span class="pill ${d.status}">${esc(d.status)}</span>`],
        ["Uptime", dash(d.uptime)],
        ["Ostatnie włączenie", dash(d.lastUpTime)],
        ["Ostatnie rozłączenie", dash(d.lastDownTime)],
        ["Przyczyna rozłączenia", dash(d.lastDownCause)],
        ["Ostatni dying-gasp", dash(d.lastDyingGasp)],
        ["Konfiguracja", dash(d.configStatus)],
        ["Zgodność profilu", dash(d.matchStatus)],
      ])}
    </div>
    <div class="section">
      <h4>Optyka</h4>
      ${online ? `<div class="power">
          ${pw(d.rxPower, d.rxLevel, "ONT Rx [dBm]")}
          ${pw(d.oltRxPower, d.oltRxLevel, "OLT Rx [dBm]")}
          ${pw(d.txPower, null, "ONT Tx [dBm]")}
        </div>
        <div style="margin-top:10px">${kv([
          ["Odległość", dash(d.distanceM, " m")],
          ["Temperatura", dash(d.temperature, " °C")],
          ["Napięcie", dash(d.voltage, " V")],
          ["Prąd lasera", dash(d.biasCurrent, " mA")],
        ])}</div>` : `<div class="muted">ONT offline – brak odczytów optycznych.</div>`}
    </div>
    <div class="section">
      <h4>Urządzenie</h4>
      ${kv([
        ["SN", `<span class="mono">${dash(d.sn)}</span>`],
        ["SN (hex)", `<span class="mono">${dash(d.snHex)}</span>`],
        ["Opis", dash(d.description)],
        ["Producent", dash(d.vendor)],
        ["Model", dash(d.model)],
        ["Oprogramowanie", dash(d.software)],
        ["Line profile", dash(d.lineProfile)],
        ["Service profile", dash(d.serviceProfile)],
        ["Liczba MAC", dash(d.macCount)],
      ])}
    </div>
    <div class="section">
      <h4>Porty ETH</h4>
      ${d.ethPorts && d.ethPorts.length ? `<table class="small-table cards c3"><thead><tr>
          <th>Port</th><th>Link</th><th>Prędkość</th><th>Duplex</th><th>Typ</th><th>Admin</th><th>VLAN</th></tr></thead>
          <tbody>${d.ethPorts.map(p => `<tr>
            <td>ETH ${p.port}</td>
            <td><span class="pill ${p.link === "up" ? "online" : p.link === "down" ? "offline" : ""}">${dash(p.link)}</span></td>
            <td>${dash(p.speed)}</td><td>${dash(p.duplex)}</td><td>${dash(p.type)}</td><td>${dash(p.adminState)}</td><td>${dash(p.vlan)}</td>
          </tr>`).join("")}</tbody></table>` : `<div class="muted">${online ? "Brak danych o portach." : "ONT offline."}</div>`}
    </div>
    <div class="section"><h4>Historia mocy ONT Rx</h4><div id="d-hist-slot"></div></div>
    <div class="stamp">Odczyt: ${new Date(d.readAt).toLocaleTimeString("pl-PL")}</div>`;
  if (append) $("#d-body").insertAdjacentHTML("beforeend", html);
  else $("#d-body").innerHTML = html;
  labelCells($("#d-body"));
  const slot = $("#d-hist-slot");
  if (slot && drawer.hist) slot.appendChild(drawer.hist);
}

window.addEventListener("popstate", () => {
  // „Wstecz” przy otwartym oknie z hasłem ma je anulować; trwającej operacji nie przerywamy.
  if ($("#confirm").open && !$("#c-ok").disabled) $("#c-cancel").click();
  hideOnt();
});
$("#d-close").addEventListener("click", closeOnt);
$("#backdrop").addEventListener("click", closeOnt);
$("#d-auto").addEventListener("change", scheduleOnt);
$("#d-refresh").addEventListener("click", loadOnt);
document.addEventListener("keydown", e => { if (e.key === "Escape" && !$("#confirm").open) closeOnt(); });

$("#d-reset").addEventListener("click", async () => {
  const d = drawer.data;
  if (!d || !d.sn) { toast("Poczekaj na odczyt ONT.", true); return; }
  await confirmAction({
    title: "Restart ONT",
    html: `Wysłać restart do ONT <b class="mono">${esc(d.sn)}</b> (${esc(d.fsp)} : ${d.ontId})${d.description ? ", " + esc(d.description) : ""}?
           <div class="muted" style="margin-top:6px">Klient straci usługę na ok. 1–3 minuty.</div>`,
    run: (password) => api(`/olts/${encodeURIComponent(drawer.olt)}/onts/${d.ifIndex}/${d.ontId}/reset`, {
      method: "POST", body: JSON.stringify({ password, sn: d.sn }),
    }).then(r => toast(r.message)),
  });
});

$("#d-delete").addEventListener("click", async () => {
  const d = drawer.data;
  if (!d || !d.sn) { toast("Poczekaj na odczyt ONT.", true); return; }
  const online = d.status === "online";
  const r = await confirmAction({
    title: "Usunięcie ONT",
    html: `Usunąć ONT <b class="mono">${esc(d.sn)}</b> (${esc(d.fsp)} : ${d.ontId})${d.description ? ", " + esc(d.description) : ""}
           razem z jego service-portami?
           ${online ? `<div class="warnbox" style="margin-top:8px">ONT jest <b>online</b> – klient od razu straci usługę.</div>` : ""}
           <div class="muted" style="margin-top:6px">Tego nie da się cofnąć: ONT trzeba będzie zarejestrować od nowa (wróci na listę autofind).</div>`,
    word: true,
    okText: "Usuń ONT",
    run: (password, confirm) => api(`/olts/${encodeURIComponent(drawer.olt)}/onts/${d.ifIndex}/${d.ontId}/delete`, {
      method: "POST", body: JSON.stringify({ password, confirm, sn: d.sn }),
    }),
  });
  if (!r) return;
  toast(r.message);
  closeOnt();
  route();
});

/* ------------------------------------------------------------ Historia mocy (wykres) */

/* Panel tworzony raz na otwarcie karty – przenoszony do każdej nowej wersji karty, więc nie migocze przy odświeżaniu. */
function createHistoryPanel(oltId, ifIndex, ontId) {
  const el = document.createElement("div");
  el.className = "hist";
  el.innerHTML = `<div class="hist-tools">${[1, 7, 30, 90].map(d =>
      `<button data-d="${d}" class="${d === 7 ? "on" : ""}">${d === 1 ? "24 h" : d + " dni"}</button>`).join("")}</div>
    <div class="hist-chart loading">Wczytywanie historii</div>`;
  const load = async (days) => {
    el.querySelectorAll(".hist-tools button").forEach(b => b.classList.toggle("on", +b.dataset.d === days));
    const box = el.querySelector(".hist-chart");
    try {
      const r = await api(`/olts/${encodeURIComponent(oltId)}/onts/${ifIndex}/${ontId}/history?days=${days}`);
      if (drawer.ifIndex !== ifIndex || drawer.ontId !== ontId) return;
      box.className = "hist-chart";
      if (!r.enabled) { box.innerHTML = `<div class="muted">Historia wyłączona (Monitoring.HistoryEnabled).</div>`; return; }
      if (!r.points.length) {
        box.innerHTML = `<div class="muted">Brak zapisanych odczytów. Moc jest zapisywana co ok. 15 min, gdy ONT jest online.</div>`;
        return;
      }
      drawRxChart(box, r.points, r.rxLow, days, r.oltRxLow);
    } catch (e) {
      box.className = "hist-chart err";
      box.textContent = e.message;
    }
  };
  el.querySelectorAll(".hist-tools button").forEach(b => b.addEventListener("click", () => load(+b.dataset.d)));
  load(7);
  return el;
}

/* Odczyt wartości z wykresu myszą albo palcem. Po podniesieniu palca odczyt zostaje, żeby dało się go przeczytać. */
function onChartPointer(hit, show, hide) {
  hit.addEventListener("pointerdown", show);
  hit.addEventListener("pointermove", show);
  hit.addEventListener("pointerleave", (ev) => { if (ev.pointerType === "mouse") hide(); });
}

/* Wykres mocy: Rx na ONT (odbiór u klienta) i Rx na OLT (odbiór od klienta) na jednej osi dBm.
   Kolory sprawdzone pod kątem daltonizmu na tle karty; dodatkowo legenda i podpisy przy końcach linii. */
const RX_SERIES = [
  { key: "rx", name: "Rx ONT", long: "odbiór na ONT", cls: "s-ont" },
  { key: "oltRx", name: "Rx OLT", long: "odbiór na OLT", cls: "s-olt" },
];

function drawRxChart(box, points, rxLow, days, oltRxLow) {
  const W = chartWidth(box, 500), H = 200, L = 44, R = 46, T = 10, B = 26;
  const t0 = Date.now() / 1000 - days * 86400, t1 = Date.now() / 1000;
  const series = RX_SERIES.map(s => ({ ...s, pts: points.filter(p => p[s.key] != null).map(p => ({ t: p.t, v: p[s.key] })) }))
    .filter(s => s.pts.length);
  const all = series.flatMap(s => s.pts.map(p => p.v));
  const thresholds = [{ v: rxLow, label: `próg ONT ${rxLow}` }];
  if (series.some(s => s.key === "oltRx") && oltRxLow != null) thresholds.push({ v: oltRxLow, label: `próg OLT ${oltRxLow}` });
  let lo = Math.min(...all, ...thresholds.map(t => t.v)) - 1, hi = Math.max(...all) + 1;
  lo = Math.floor(lo); hi = Math.ceil(hi);
  if (hi - lo < 4) { hi += 2; lo -= 2; }
  const x = t => L + (t - t0) / (t1 - t0) * (W - L - R);
  const y = v => T + (hi - v) / (hi - lo) * (H - T - B);
  const step = (hi - lo) > 12 ? 4 : 2;
  let grid = "";
  for (let v = Math.ceil(lo / step) * step; v <= hi; v += step)
    grid += `<line x1="${L}" x2="${W - R}" y1="${y(v)}" y2="${y(v)}" class="g"/><text x="${L - 6}" y="${y(v) + 4}" class="ax" text-anchor="end">${v}</text>`;
  const fmtT = days <= 1 ? { hour: "2-digit", minute: "2-digit" } : { day: "2-digit", month: "2-digit" };
  let xt = "";
  const ticks = W < 320 ? 2 : 4;
  for (let i = 0; i <= ticks; i++) {
    const t = t0 + (t1 - t0) * i / ticks;
    xt += `<text x="${x(t)}" y="${H - 6}" class="ax" text-anchor="${i === 0 ? "start" : i === ticks ? "end" : "middle"}">${new Date(t * 1000).toLocaleString("pl-PL", fmtT)}</text>`;
  }
  // Przerwa w linii, gdy brak odczytów wyraźnie dłużej niż zwykle (ONT offline, OLT nie odpowiadał).
  const gaps = points.slice(1).map((p, i) => p.t - points[i].t).sort((a, b) => a - b);
  const typical = gaps.length ? gaps[Math.floor(gaps.length / 2)] : 900;
  const gapLimit = Math.max(7200, typical * 3);
  const showAll = points.length <= 150;
  let lines = "";
  series.forEach(s => {
    let d = "", dots = "", prev = null;
    s.pts.forEach((p, i) => {
      const start = prev === null || p.t - prev > gapLimit;
      d += (start ? "M" : "L") + x(p.t).toFixed(1) + "," + y(p.v).toFixed(1);
      const next = s.pts[i + 1];
      const alone = start && (!next || next.t - p.t > gapLimit);
      if (showAll || alone) dots += `<circle cx="${x(p.t).toFixed(1)}" cy="${y(p.v).toFixed(1)}" r="${alone ? 3 : 2}" class="pt"/>`;
      prev = p.t;
    });
    lines += `<g class="${s.cls}"><path d="${d}" class="ln"/>${dots}</g>`;
  });
  // podpisy przy końcach linii (rozsunięte, gdy wypadają blisko siebie)
  const ends = series.map(s => ({ s, yy: y(s.pts[s.pts.length - 1].v) })).sort((a, b) => a.yy - b.yy);
  for (let i = 1; i < ends.length; i++) if (ends[i].yy - ends[i - 1].yy < 12) ends[i].yy = ends[i - 1].yy + 12;
  const endLabels = ends.map(e => `<text x="${W - R + 6}" y="${(e.yy + 4).toFixed(1)}" class="ax lbl">${e.s.key === "rx" ? "ONT" : "OLT"}</text>`).join("");
  let th = "";
  thresholds.forEach((t, i) => {
    if (t.v < lo || t.v > hi) return;
    th += `<line x1="${L}" x2="${W - R}" y1="${y(t.v)}" y2="${y(t.v)}" class="th"/>` +
      `<text x="${i === 0 ? W - R : L + 4}" y="${y(t.v) - 4}" class="ax" text-anchor="${i === 0 ? "end" : "start"}">${t.label} dBm</text>`;
  });
  const legend = series.length > 1 ? `<div class="hist-legend">${series.map(s =>
    `<span><i class="sw ${s.cls}"></i>${s.name} <span class="muted">(${s.long})</span></span>`).join("")}</div>` : "";
  const sum = series.map(s => {
    const v = s.pts.map(p => p.v);
    return `${s.name}: ostatnio <b>${v[v.length - 1].toFixed(2)}</b> · min <b>${Math.min(...v).toFixed(2)}</b> · max <b>${Math.max(...v).toFixed(2)}</b>`;
  }).join("<br>");
  box.innerHTML = `${legend}<svg viewBox="0 0 ${W} ${H}" class="rx-svg" role="img" aria-label="Moc Rx ONT i OLT w czasie">
      ${grid}${th}${xt}${lines}${endLabels}
      <line class="cross" y1="${T}" y2="${H - B}" visibility="hidden"/>
      ${series.map(s => `<circle class="dot ${s.cls}" r="4" visibility="hidden"/>`).join("")}
      <rect x="${L}" y="${T}" width="${W - L - R}" height="${H - T - B}" fill="transparent" class="hit"/>
    </svg>
    <div class="hist-tip" hidden></div>
    <div class="muted hist-sum">${sum} <span>· ${points.length} odczytów (dBm)</span></div>`;
  const svg = box.querySelector("svg"), tip = box.querySelector(".hist-tip");
  const cross = svg.querySelector(".cross");
  const dots = series.map(s => svg.querySelector(`.dot.${s.cls}`));
  onChartPointer(svg.querySelector(".hit"), ev => {
    const pt = svg.createSVGPoint(); pt.x = ev.clientX; pt.y = ev.clientY;
    const sp = pt.matrixTransform(svg.getScreenCTM().inverse());
    const t = t0 + (sp.x - L) / (W - L - R) * (t1 - t0);
    let best = points[0];
    for (const p of points) if (Math.abs(p.t - t) < Math.abs(best.t - t)) best = p;
    cross.setAttribute("x1", x(best.t)); cross.setAttribute("x2", x(best.t)); cross.setAttribute("visibility", "visible");
    series.forEach((s, i) => {
      const v = best[s.key];
      if (v == null) { dots[i].setAttribute("visibility", "hidden"); return; }
      dots[i].setAttribute("cx", x(best.t)); dots[i].setAttribute("cy", y(v)); dots[i].setAttribute("visibility", "visible");
    });
    tip.hidden = false;
    tip.innerHTML = series.map(s => `<i class="sw ${s.cls}"></i>${s.name}: <b>${best[s.key] == null ? "–" : best[s.key].toFixed(2) + " dBm"}</b>`).join("<br>") +
      `<br><span class="muted">${new Date(best.t * 1000).toLocaleString("pl-PL")}</span>`;
    const bw = box.clientWidth, px = x(best.t) / W * bw;
    tip.style.left = Math.min(Math.max(px - 85, 0), bw - 175) + "px";
  }, () => {
    tip.hidden = true; cross.setAttribute("visibility", "hidden"); dots.forEach(d => d.setAttribute("visibility", "hidden"));
  });
}

/* ------------------------------------------------------------ Spadki sygnału */

async function renderDrops(olt, tabs) {
  const g = viewGen;
  view.innerHTML = `${oltHeader(olt)}${tabs}
    <div class="toolbar">
      <label class="muted">Spadek o co najmniej <input type="number" id="dr-thr" step="0.5" min="0.5" style="width:70px"> dB</label>
      <label class="muted">względem średniej z <input type="number" id="dr-days" min="1" max="90" style="width:60px"> dni</label>
      <button id="dr-load">Pokaż</button>
      <div class="summary" id="dr-sum"></div>
    </div>
    <div id="dr" class="loading">Liczenie spadków z historii</div>`;
  const load = async () => {
    const thr = $("#dr-thr").value, days = $("#dr-days").value;
    const q = new URLSearchParams();
    if (thr) q.set("threshold", thr);
    if (days) q.set("days", days);
    try {
      const r = await api(`/olts/${encodeURIComponent(olt.id)}/drops?${q}`);
      if (stale(g) || !$("#dr")) return;
      $("#dr-thr").value = r.threshold; $("#dr-days").value = r.baselineDays;
      const el = $("#dr");
      el.className = "";
      $("#dr-sum").innerHTML = r.latestAt ? `<span>Ostatni zapis <b>${esc(r.latestAt)}</b></span><span>Znaleziono <b>${r.items.length}</b></span>` : "";
      if (!r.enabled) { el.innerHTML = `<div class="empty">Historia wyłączona (Monitoring.HistoryEnabled).</div>`; return; }
      if (!r.latestAt) { el.innerHTML = `<div class="empty">Historia jeszcze się zbiera. Pierwszy zapis pojawi się po zakończeniu odczytu mocy w tle.</div>`; return; }
      if (!r.items.length) { el.innerHTML = `<div class="empty">Żaden ONT nie stracił ${r.threshold} dB lub więcej względem średniej z ${r.baselineDays} dni.</div>`; return; }
      el.innerHTML = `<table class="cards"><thead><tr><th>F/S/P : ID</th><th>SN</th><th>Opis</th><th>Stan</th>
        <th>Średnia [dBm]</th><th>Teraz [dBm]</th><th>Spadek [dB]</th><th>Odczytów</th></tr></thead><tbody>
        ${r.items.map(i => `<tr data-if="${i.ifIndex}" data-id="${i.ontId}">
          <td class="mono">${esc(i.fsp)} : ${i.ontId}</td><td class="mono">${dash(i.sn)}</td><td class="desc">${dash(i.description)}</td>
          <td>${i.status ? `<span class="pill ${i.status}">${esc(i.status)}</span>` : dash(null)}</td>
          <td class="num">${i.baseline.toFixed(2)}</td><td class="num lvl-low">${i.current.toFixed(2)}</td>
          <td class="num lvl-low">−${i.drop.toFixed(2)}</td><td class="num">${i.samples}</td></tr>`).join("")}
        </tbody></table>`;
      labelCells(el);
      el.querySelectorAll("tbody tr").forEach(tr => tr.addEventListener("click", () => openOnt(olt.id, tr.dataset.if, tr.dataset.id)));
    } catch (e) {
      if (!stale(g) && $("#dr")) { $("#dr").className = "err"; $("#dr").textContent = e.message; }
    }
  };
  $("#dr-load").addEventListener("click", load);
  await load();
}

/* ------------------------------------------------------------ Ruch na portach PON (na żywo) */

const fmtMbps = (v) => v == null ? "–" : v >= 1000 ? (v / 1000).toFixed(2) + " Gbit/s" : v >= 10 ? v.toFixed(0) + " Mbit/s" : v.toFixed(1) + " Mbit/s";
const TRAFFIC_KEEP = 360;   // ile odczytów trzymać w pamięci (przy 10 s to 1 godzina)

async function renderTraffic(olt, tabs) {
  const g = viewGen;
  const hist = new Map();       // ifIndex -> [{t, down, up}]
  let selected = null, sortLoad = false, last = null, timer = null;
  view.innerHTML = `${oltHeader(olt)}${tabs}
    <div class="toolbar">
      <label class="switch muted"><input type="checkbox" id="tr-sort"> sortuj wg obciążenia</label>
      <div class="summary" id="tr-sum"></div>
    </div>
    <div id="tr-chart"></div>
    <div id="tr-table" class="loading">Odczyt liczników ruchu z OLT</div>`;
  $("#tr-sort").addEventListener("change", e => { sortLoad = e.target.checked; draw(); });

  const draw = () => {
    if (!last) return;
    const r = last;
    $("#tr-sum").innerHTML = `<span>Odczyt ${esc(r.at)}${r.intervalSeconds ? ` · średnia z ${r.intervalSeconds} s` : ""}</span>
      <span class="muted">co ${r.pollSeconds} s · 100% = ${fmtMbps(r.downCapacityMbps)} w dół / ${fmtMbps(r.upCapacityMbps)} w górę</span>`;
    const ports = [...r.ports];
    if (sortLoad) ports.sort((a, b) => (b.downPercent ?? -1) - (a.downPercent ?? -1));
    const el = $("#tr-table");
    el.className = "";
    el.innerHTML = (r.note ? `<div class="warnbox">${esc(r.note)}</div>` : "") +
      `<table class="fit tr-table cards"><thead><tr><th>Port</th><th>W dół (do ONT)</th><th>Zapełnienie 2,5G</th><th>W górę (od ONT)</th><th>Zapełnienie 1,25G</th><th>Ostatnia godzina (w dół)</th></tr></thead>
      <tbody>${ports.map(p => {
        const h = hist.get(p.ifIndex) || [];
        const peak = h.reduce((m, x) => Math.max(m, x.down ?? 0), 0);
        return `<tr data-if="${p.ifIndex}" class="${selected === p.ifIndex ? "sel" : ""}">
          <td class="mono">${esc(p.fsp)}${p.up === false ? ' <span class="muted">(down)</span>' : ""}</td>
          <td class="num">${fmtMbps(p.downMbps)}</td><td>${bar(p.downPercent)}</td>
          <td class="num">${fmtMbps(p.upMbps)}</td><td>${bar(p.upPercent)}</td>
          <td>${spark(h)} <span class="muted num">max ${fmtMbps(h.length ? peak : null)}</span></td></tr>`;
      }).join("")}</tbody></table>
      <div class="muted" style="margin-top:6px;font-size:12px">Kliknij port, żeby zobaczyć wykres na żywo. Dane zbierane tylko, gdy ta zakładka jest otwarta.</div>`;
    labelCells(el);
    el.querySelectorAll("tbody tr").forEach(tr => tr.addEventListener("click", () => {
      // Na telefonie wykres jest nad listą portów, więc po wybraniu portu trzeba do niego przewinąć.
      setTimeout(() => { if (selected !== null && isPhone()) $("#tr-chart").scrollIntoView({ behavior: "smooth", block: "start" }); });
      selected = selected === +tr.dataset.if ? null : +tr.dataset.if; draw();
    }));
    const box = $("#tr-chart");
    const sel = r.ports.find(p => p.ifIndex === selected);
    if (!sel) { box.innerHTML = ""; return; }
    box.innerHTML = `<div class="card tr-card"><h4>Port ${esc(sel.fsp)} · na żywo</h4><div class="hist tr-hist"></div></div>`;
    drawTrafficChart(box.querySelector(".tr-hist"), hist.get(selected) || [], r.downCapacityMbps);
  };

  const tick = async () => {
    if (stale(g)) return;
    try {
      const r = await api(`/olts/${encodeURIComponent(olt.id)}/traffic`);
      if (stale(g)) return;
      const t = Date.now() / 1000;
      if (r.intervalSeconds) r.ports.forEach(p => {
        const h = hist.get(p.ifIndex) || [];
        if (!h.length || h[h.length - 1].at !== r.at) h.push({ t, at: r.at, down: p.downMbps, up: p.upMbps });
        if (h.length > TRAFFIC_KEEP) h.shift();
        hist.set(p.ifIndex, h);
      });
      last = r;
      draw();
      timer = setTimeout(tick, (r.intervalSeconds ? r.pollSeconds : 2) * 1000);
    } catch (e) {
      if (stale(g)) return;
      const el = $("#tr-table");
      if (el && !last) { el.className = "err"; el.textContent = e.message; }
      else toast(e.message, true);
      timer = setTimeout(tick, 15000);
    }
  };
  tick();
}

function spark(h) {
  const W = 120, H = 22;
  const pts = h.filter(x => x.down != null);
  if (pts.length < 2) return `<svg class="spark" viewBox="0 0 ${W} ${H}"></svg>`;
  const max = Math.max(1, ...pts.map(x => x.down));
  const d = pts.map((x, i) => `${i ? "L" : "M"}${(i / (pts.length - 1) * W).toFixed(1)},${(H - 1 - x.down / max * (H - 2)).toFixed(1)}`).join("");
  return `<svg class="spark" viewBox="0 0 ${W} ${H}" preserveAspectRatio="none"><path d="${d}"/></svg>`;
}

function niceStep(max) {
  const raw = max / 4, p = Math.pow(10, Math.floor(Math.log10(raw)));
  return [1, 2, 2.5, 5, 10].map(m => m * p).find(s => s >= raw) || raw;
}

function drawTrafficChart(box, pts, capacity) {
  if (pts.length < 2) { box.innerHTML = `<div class="loading">Zbieranie odczytów do wykresu</div>`; return; }
  const W = chartWidth(box, 900), H = W < 500 ? 200 : 260, L = 64, R = 60, T = 10, B = 26;
  const t0 = pts[0].t, t1 = pts[pts.length - 1].t;
  const series = [{ key: "down", cls: "s-ont", name: "W dół", long: "do ONT" }, { key: "up", cls: "s-olt", name: "W górę", long: "od ONT" }];
  const max = Math.max(1, ...pts.flatMap(p => [p.down ?? 0, p.up ?? 0]));
  const step = niceStep(max), hi = Math.ceil(max / step) * step;
  const x = t => L + (t - t0) / Math.max(1, t1 - t0) * (W - L - R);
  const y = v => T + (hi - v) / hi * (H - T - B);
  let grid = "";
  for (let v = 0; v <= hi + 1e-9; v += step)
    grid += `<line x1="${L}" x2="${W - R}" y1="${y(v)}" y2="${y(v)}" class="g"/><text x="${L - 6}" y="${y(v) + 4}" class="ax" text-anchor="end">${v === 0 ? "0" : fmtMbps(v).replace(" Mbit/s", "M").replace(" Gbit/s", "G")}</text>`;
  let xt = "";
  const ticks = W < 500 ? 2 : 3;
  for (let i = 0; i <= ticks; i++) {
    const t = t0 + (t1 - t0) * i / ticks;
    xt += `<text x="${x(t)}" y="${H - 6}" class="ax" text-anchor="${i === 0 ? "start" : i === ticks ? "end" : "middle"}">${new Date(t * 1000).toLocaleTimeString("pl-PL")}</text>`;
  }
  const lines = series.map(s => {
    const d = pts.filter(p => p[s.key] != null).map((p, i) => `${i ? "L" : "M"}${x(p.t).toFixed(1)},${y(p[s.key]).toFixed(1)}`).join("");
    return `<g class="${s.cls}"><path d="${d}" class="ln"/></g>`;
  }).join("");
  const lastP = pts[pts.length - 1];
  const ends = series.filter(s => lastP[s.key] != null).map(s => ({ s, yy: y(lastP[s.key]) })).sort((a, b) => a.yy - b.yy);
  for (let i = 1; i < ends.length; i++) if (ends[i].yy - ends[i - 1].yy < 12) ends[i].yy = ends[i - 1].yy + 12;
  const endLabels = ends.map(e => `<text x="${W - R + 6}" y="${(e.yy + 4).toFixed(1)}" class="ax lbl">${e.s.name}</text>`).join("");
  const pct = (v) => capacity ? ` (${(v / capacity * 100).toFixed(1)}% z 2,5G)` : "";
  box.innerHTML = `<div class="hist-legend">${series.map(s => `<span><i class="sw ${s.cls}"></i>${s.name} <span class="muted">(${s.long})</span></span>`).join("")}</div>
    <svg viewBox="0 0 ${W} ${H}" class="rx-svg" role="img" aria-label="Ruch na porcie PON w czasie">
      ${grid}${xt}${lines}${endLabels}
      <line class="cross" y1="${T}" y2="${H - B}" visibility="hidden"/>
      ${series.map(s => `<circle class="dot ${s.cls}" r="4" visibility="hidden"/>`).join("")}
      <rect x="${L}" y="${T}" width="${W - L - R}" height="${H - T - B}" fill="transparent" class="hit"/>
    </svg>
    <div class="hist-tip" hidden></div>
    <div class="muted hist-sum">W dół teraz <b>${fmtMbps(lastP.down)}</b>${lastP.down != null ? pct(lastP.down) : ""} · max <b>${fmtMbps(Math.max(...pts.map(p => p.down ?? 0)))}</b> ·
      w górę teraz <b>${fmtMbps(lastP.up)}</b> · ${pts.length} odczytów</div>`;
  const svg = box.querySelector("svg"), tip = box.querySelector(".hist-tip"), cross = svg.querySelector(".cross");
  const dots = series.map(s => svg.querySelector(`.dot.${s.cls}`));
  onChartPointer(svg.querySelector(".hit"), ev => {
    const pt = svg.createSVGPoint(); pt.x = ev.clientX; pt.y = ev.clientY;
    const sp = pt.matrixTransform(svg.getScreenCTM().inverse());
    const t = t0 + (sp.x - L) / (W - L - R) * (t1 - t0);
    let best = pts[0];
    for (const p of pts) if (Math.abs(p.t - t) < Math.abs(best.t - t)) best = p;
    cross.setAttribute("x1", x(best.t)); cross.setAttribute("x2", x(best.t)); cross.setAttribute("visibility", "visible");
    series.forEach((s, i) => {
      if (best[s.key] == null) { dots[i].setAttribute("visibility", "hidden"); return; }
      dots[i].setAttribute("cx", x(best.t)); dots[i].setAttribute("cy", y(best[s.key])); dots[i].setAttribute("visibility", "visible");
    });
    tip.hidden = false;
    tip.innerHTML = `<b>${esc(best.at)}</b><br>W dół: ${fmtMbps(best.down)}<br>W górę: ${fmtMbps(best.up)}`;
    const bx = box.getBoundingClientRect();
    tip.style.left = Math.min(bx.width - 180, Math.max(0, ev.clientX - bx.left + 12)) + "px";
    tip.style.top = "30px";
  }, () => {
    tip.hidden = true; cross.setAttribute("visibility", "hidden"); dots.forEach(d => d.setAttribute("visibility", "hidden"));
  });
}

/* ------------------------------------------------------------ Rejestracja ONT */

const PL_MAP = { ą: "a", ć: "c", ę: "e", ł: "l", ń: "n", ó: "o", ś: "s", ź: "z", ż: "z",
  Ą: "A", Ć: "C", Ę: "E", Ł: "L", Ń: "N", Ó: "O", Ś: "S", Ź: "Z", Ż: "Z" };
/* Opis na OLT: tylko ASCII, spacje zamieniane na _, maks. 64 znaki. */
const oltText = (v) => String(v || "").replace(/[ąćęłńóśźżĄĆĘŁŃÓŚŹŻ]/g, c => PL_MAP[c])
  .normalize("NFD").replace(/[\u0300-\u036f]/g, "").replace(/\s+/g, "_").replace(/[^\x21-\x7E]/g, "").slice(0, 64);
const TAG_NAMES = { 1: "transparent", 2: "translate", 3: "translate-and-add", 5: "translate-double", 6: "translate-and-remove" };
const IP_MODES = { 1: "DHCP", 2: "statyczny", 4: "plik konf." };

async function renderRegister(olt, tabs) {
  const g = viewGen;
  const params = new URLSearchParams(location.hash.split("?")[1] || "");
  const ifIndex = params.get("if");
  const snHex = (params.get("sn") || "").toUpperCase();
  const model = params.get("model") || "";
  const back = `#/olt/${encodeURIComponent(olt.id)}/autofind`;
  view.innerHTML = `${oltHeader(olt)}${tabs}
    <div id="rg" class="loading">Odczyt profili i wolnych numerów ONT z OLT</div>`;
  if (!olt.actionsEnabled) {
    $("#rg").className = "warnbox";
    $("#rg").textContent = "Rejestracja wyłączona: brak WriteCommunity dla tego OLT w devicesconfiguration.json.";
    return;
  }
  let opt;
  try {
    opt = await api(`/olts/${encodeURIComponent(olt.id)}/register/options?ifIndex=${encodeURIComponent(ifIndex)}&sn=${encodeURIComponent(snHex)}`);
  } catch (e) {
    if (!stale(g)) { $("#rg").className = "err"; $("#rg").textContent = e.message; }
    return;
  }
  if (stale(g)) return;
  const snShow = /^[0-9A-F]{16}$/.test(snHex) && /^[\x20-\x7e]{4}$/.test(String.fromCharCode(...snHex.slice(0, 8).match(/../g).map(h => parseInt(h, 16))))
    ? String.fromCharCode(...snHex.slice(0, 8).match(/../g).map(h => parseInt(h, 16))) + snHex.slice(8) : snHex;
  const optList = (arr, sel) => arr.map(n => `<option ${n === sel ? "selected" : ""}>${esc(n)}</option>`).join("");
  const el = $("#rg");
  el.className = "reg";
  el.innerHTML = `
    <p><a href="${back}">‹ Wróć do listy autofind</a></p>
    <h2 class="mono">Rejestracja ${esc(snShow)} <span class="muted" style="font-weight:400">${esc(model)} · port ${esc(opt.fsp)}</span></h2>
    ${opt.alreadyRegistered ? `<div class="warnbox" style="border-color:var(--bad);color:#ffb3b3">Ten ONT jest już zarejestrowany: ${esc(opt.alreadyRegistered)}.</div>` : ""}
    <div class="card reg-card">
      <h4>1. Wzór konfiguracji</h4>
      <p class="muted">Wybierz parę profili używaną na tym OLT. Aplikacja skopiuje service-porty i ustawienia IP z przykładowego ONT (wzoru).</p>
      <select id="rg-tpl" style="width:100%">
        <option value="">– wybierz –</option>
        ${opt.profiles.map((p, i) => `<option value="${i}">${esc(p.line)} / ${esc(p.srv)} · ${p.count} ONT${p.countOnPort ? ` (${p.countOnPort} na tym porcie)` : ""} · wzór ${esc(p.exampleFsp)} ONT ${p.exampleOntId}${p.exampleDesc ? " " + esc(p.exampleDesc) : ""}</option>`).join("")}
      </select>
      <div id="rg-model-note" class="muted" style="margin-top:6px"></div>
    </div>
    <div class="card reg-card">
      <h4>2. ONT</h4>
      <div class="reg-grid">
        <label>ONT ID<input type="number" id="rg-ont" min="0" max="127" value="${opt.freeOntId ?? ""}">
          <span class="muted">zajęte: ${opt.usedOntIds.length ? esc(opt.usedOntIds.join(", ")) : "brak"}</span></label>
        <label>Opis (klient)<input id="rg-desc" maxlength="64" placeholder="np. Kowalski_Lipno_Polna_5"><span class="muted">bez polskich liter, spacje → _</span></label>
        <label>Profil line<select id="rg-line"><option value=""></option>${optList(opt.lineProfiles)}</select></label>
        <label>Profil srv<select id="rg-srv"><option value=""></option>${optList(opt.srvProfiles)}</select></label>
      </div>
    </div>
    <div class="card reg-card">
      <h4>3. Service-porty (usługi)</h4>
      <div id="rg-sp" class="muted">Najpierw wybierz wzór.</div>
      <datalist id="rg-tables">${opt.trafficTables.map(t => `<option value="${esc(t)}">`).join("")}</datalist>
    </div>
    <div class="card reg-card">
      <h4>4. Adres IP ONT (zarządzanie)</h4>
      <div id="rg-ip" class="muted">Najpierw wybierz wzór.</div>
    </div>
    <div class="toolbar">
      <button id="rg-preview">Podgląd operacji</button>
      <button id="rg-go" class="primary" disabled>Zarejestruj na OLT</button>
      <span class="muted" id="rg-hint">Przed wysłaniem zrób podgląd.</span>
    </div>
    <div id="rg-out"></div>`;

  let sps = [], ips = [], modelFrom = "";
  const descEl = $("#rg-desc");
  descEl.addEventListener("input", () => {
    const pos = descEl.selectionStart;
    const v = oltText(descEl.value);
    if (v !== descEl.value) { descEl.value = v; descEl.setSelectionRange(pos, pos); }
  });
  const invalidate = () => { $("#rg-go").disabled = true; $("#rg-hint").textContent = "Zmieniono dane – zrób ponownie podgląd."; };
  el.addEventListener("input", (e) => { if (e.target.closest("input,select") && e.target.id !== "rg-tpl") invalidate(); });

  const drawSp = () => {
    const box = $("#rg-sp");
    if (!sps.length) { box.className = "muted"; box.textContent = "Wzór nie ma service-portów."; return; }
    box.className = "";
    box.innerHTML = `<table class="small-table fit reg-table cards"><thead><tr>
        <th></th><th>VLAN</th><th>User VLAN</th><th>Gemport</th><th>Tryb</th><th>Upload (inbound)</th><th>Download (outbound)</th><th>Opis wzoru</th>
      </tr></thead><tbody>${sps.map((p, i) => `<tr>
        <td><input type="checkbox" class="sp-on" data-i="${i}" checked></td>
        <td><input type="number" class="sp-vlan" data-i="${i}" value="${p.vlan}" min="1" max="4094"></td>
        <td><input type="number" class="sp-uvlan" data-i="${i}" value="${p.userVlan ?? ""}" min="0" max="4095"></td>
        <td><input type="number" class="sp-gem" data-i="${i}" value="${p.gemPort}" min="0" max="1023"></td>
        <td class="muted">${esc(TAG_NAMES[p.tagTransform] || (p.tagTransform ?? "–"))}</td>
        <td><input class="sp-in" list="rg-tables" data-i="${i}" value="${esc(p.inboundTable || "")}" placeholder="${p.rxTrafficIndex != null ? "indeks " + p.rxTrafficIndex : ""}"></td>
        <td><input class="sp-out" list="rg-tables" data-i="${i}" value="${esc(p.outboundTable || "")}" placeholder="${p.txTrafficIndex != null ? "indeks " + p.txTrafficIndex : ""}"></td>
        <td class="muted">${dash(p.desc)}</td>
      </tr>`).join("")}</tbody></table>`;
    labelCells(box);
  };
  const drawIp = () => {
    const box = $("#rg-ip");
    if (!ips.length) { box.className = "muted"; box.textContent = "Wzór nie ma ustawionego adresu IP ONT – nic nie zostanie ustawione."; return; }
    box.className = "";
    box.innerHTML = `<table class="small-table fit reg-table cards"><thead><tr><th></th><th>Tryb</th><th>VLAN</th><th>Priorytet</th></tr></thead><tbody>
      ${ips.map((p, i) => `<tr>
        <td><input type="checkbox" class="ip-on" data-i="${i}" checked></td>
        <td>${esc(IP_MODES[p.mode] || p.mode)}</td>
        <td><input type="number" class="ip-vlan" data-i="${i}" value="${p.vlan ?? ""}" min="1" max="4094"></td>
        <td><input type="number" class="ip-pri" data-i="${i}" value="${p.priority ?? ""}" min="0" max="7"></td>
      </tr>`).join("")}</tbody></table>`;
    labelCells(box);
  };

  $("#rg-tpl").addEventListener("change", async (e) => {
    invalidate();
    const p = opt.profiles[+e.target.value];
    if (!p) return;
    $("#rg-line").value = p.line;
    $("#rg-srv").value = p.srv;
    const note = $("#rg-model-note");
    note.className = "loading";
    note.textContent = `Odczyt konfiguracji wzoru ${p.exampleFsp} ONT ${p.exampleOntId}`;
    try {
      const m = await api(`/olts/${encodeURIComponent(olt.id)}/register/model?ifIndex=${p.exampleIfIndex}&ontId=${p.exampleOntId}`);
      if (stale(g)) return;
      sps = m.servicePorts; ips = m.ipConfigs;
      modelFrom = `${m.fsp} ONT ${m.ontId} ${m.sn || ""}`;
      note.className = "muted";
      note.innerHTML = `Wzór: <b>${esc(m.fsp)} ONT ${m.ontId}</b> ${esc(m.sn || "")} ${esc(m.description || "")} · ${sps.length} service-port(y)` +
        (m.note ? `<div class="warnbox" style="margin-top:6px">${esc(m.note)}</div>` : "");
      drawSp(); drawIp();
    } catch (err) {
      if (stale(g)) return;
      note.className = "err"; note.textContent = err.message;
    }
  });

  const num = (v) => v === "" || v === null || v === undefined ? null : Number(v);
  const collect = (dryRun, password) => ({
    password, dryRun, ifIndex: Number(ifIndex), snHex, modelFrom,
    ontId: num($("#rg-ont").value),
    lineProfile: $("#rg-line").value, srvProfile: $("#rg-srv").value,
    description: oltText(descEl.value),
    servicePorts: sps.map((p, i) => ({ p, i })).filter(({ i }) => $(`.sp-on[data-i="${i}"]`).checked).map(({ p, i }) => ({
      ...p,
      vlan: num($(`.sp-vlan[data-i="${i}"]`).value),
      userVlan: num($(`.sp-uvlan[data-i="${i}"]`).value),
      gemPort: num($(`.sp-gem[data-i="${i}"]`).value),
      inboundTable: $(`.sp-in[data-i="${i}"]`).value.trim() || null,
      outboundTable: $(`.sp-out[data-i="${i}"]`).value.trim() || null,
    })),
    ipConfigs: ips.map((p, i) => ({ p, i })).filter(({ i }) => $(`.ip-on[data-i="${i}"]`).checked).map(({ p, i }) => ({
      ...p, vlan: num($(`.ip-vlan[data-i="${i}"]`).value), priority: num($(`.ip-pri[data-i="${i}"]`).value),
    })),
  });

  const drawSteps = (r) => `<ol class="reg-steps">${r.steps.map(s => `<li class="${s.ok === true ? "ok" : s.ok === false ? "bad" : ""}">
      <b>${esc(s.title)}</b>${s.ok === true ? ' <span class="lvl-ok">✓</span>' : s.ok === false ? ` <span class="lvl-bad">✗ ${esc(s.error)}</span>` : ""}
      <pre class="mono">${esc(s.sets.join("\n"))}</pre></li>`).join("")}</ol>`;

  $("#rg-preview").addEventListener("click", async () => {
    const out = $("#rg-out");
    out.className = "loading"; out.textContent = "Sprawdzanie na OLT";
    try {
      const r = await api(`/olts/${encodeURIComponent(olt.id)}/register`, { method: "POST", body: JSON.stringify(collect(true, null)) });
      if (stale(g)) return;
      out.className = "";
      if (!r.ok) { out.innerHTML = `<div class="err">${esc(r.error)}</div>`; return; }
      out.innerHTML = `<h3>Podgląd: to zostanie wysłane do OLT (SNMP SET)</h3>${drawSteps(r)}`;
      $("#rg-go").disabled = false;
      $("#rg-hint").textContent = `ONT ${r.sn} → ${r.fsp} ONT ${r.ontId}`;
    } catch (e) {
      if (!stale(g)) { out.className = "err"; out.textContent = e.message; }
    }
  });

  $("#rg-go").addEventListener("click", async () => {
    const body = collect(false, null);
    const r = await confirmAction({
      title: "Rejestracja ONT",
      html: `Zarejestrować <b class="mono">${esc(snShow)}</b> na porcie <b>${esc(opt.fsp)}</b> jako ONT <b>${esc(body.ontId)}</b>
        z profilami <b>${esc(body.lineProfile)}</b> / <b>${esc(body.srvProfile)}</b> i ${body.servicePorts.length} service-port(ami)?`,
      okText: "Zarejestruj",
      run: (pass) => api(`/olts/${encodeURIComponent(olt.id)}/register`, { method: "POST", body: JSON.stringify({ ...body, password: pass }) }),
    });
    if (!r || stale(g)) return;
    $("#rg-go").disabled = true;
    const out = $("#rg-out");
    out.className = "";
    out.innerHTML = (r.ok
      ? `<div class="okbox">Zarejestrowano ${esc(r.sn)} jako ${esc(r.fsp)} ONT ${r.ontId}. <a href="#/olt/${encodeURIComponent(olt.id)}?q=${encodeURIComponent(r.sn)}">Pokaż na liście ONT</a></div>`
      : `<div class="err">${esc(r.error)}</div>`) + drawSteps(r);
    toast(r.ok ? "ONT zarejestrowany" : r.error, !r.ok);
  });
}

/* ------------------------------------------------------------ Potwierdzenie z hasłem */

function confirmAction({ title, html, word = false, okText = "Wykonaj", run }) {
  return new Promise(resolve => {
    const dlg = $("#confirm");
    $("#c-title").textContent = title;
    $("#c-text").innerHTML = html;
    $("#c-word-wrap").hidden = !word;
    $("#c-word").value = "";
    $("#c-pass").value = "";
    $("#c-err").textContent = "";
    $("#c-ok").textContent = okText;
    $("#c-ok").disabled = false;
    const form = $("#confirm-form");
    const cleanup = () => { form.onsubmit = null; $("#c-cancel").onclick = null; };
    $("#c-cancel").onclick = () => { cleanup(); dlg.close(); resolve(null); };
    form.onsubmit = async (e) => {
      e.preventDefault();
      if (word && $("#c-word").value.trim() !== "USUŃ") { $("#c-err").textContent = "Wpisz USUŃ."; return; }
      $("#c-ok").disabled = true;
      $("#c-err").textContent = "";
      try {
        const r = await run($("#c-pass").value, $("#c-word").value.trim());
        cleanup(); dlg.close(); resolve(r ?? true);
      } catch (err) {
        $("#c-err").textContent = err.message;
        $("#c-ok").disabled = false;
      }
    };
    dlg.showModal();
    (word ? $("#c-word") : $("#c-pass")).focus();
  });
}

/* ------------------------------------------------------------ Nieużywane ONT */

async function renderUnused(olt, tabs) {
  const params = new URLSearchParams(location.hash.split("?")[1] || "");
  const days = params.get("days") || "";
  view.innerHTML = `<h1>${esc(olt.name)} <span class="muted" style="font-weight:400">${esc(olt.model)} · ${esc(olt.host)}</span></h1>
    ${tabs}
    <div class="toolbar">
      <label class="muted">Offline dłużej niż <input type="number" id="days" min="1" style="width:80px" value="${esc(days)}"> dni</label>
      <button id="u-load">Szukaj</button>
      ${olt.actionsEnabled ? `<button class="danger" id="u-del" disabled>Skasuj zaznaczone</button>` : ""}
      <div class="summary" id="u-sum"></div>
    </div>
    ${olt.actionsEnabled ? "" : `<div class="warnbox">Kasowanie wyłączone: brak WriteCommunity dla tego OLT w devicesconfiguration.json.</div>`}
    <div id="u-table" class="loading">Szukanie nieużywanych ONT (może potrwać przy dużym OLT)</div>`;

  const g = viewGen;
  const load = async () => {
    const el = $("#u-table");
    if (stale(g) || !el) return;
    const d = $("#days").value;
    el.className = "loading";
    el.textContent = "Szukanie nieużywanych ONT";
    try {
      const r = await api(`/olts/${encodeURIComponent(olt.id)}/unused${d ? "?days=" + encodeURIComponent(d) : ""}`);
      if (stale(g) || !$("#u-table")) return;
      $("#days").value = r.days;
      drawUnused(olt, r);
    } catch (e) {
      const t = $("#u-table");
      if (stale(g) || !t) return;
      t.className = "err";
      t.textContent = e.message;
    }
  };
  $("#u-load").addEventListener("click", load);
  await load();
}

function drawUnused(olt, r) {
  const el = $("#u-table");
  el.className = "";
  $("#u-sum").innerHTML = `<span>Znaleziono <b>${r.items.length}</b></span>`;
  if (!r.items.length) { el.innerHTML = `<div class="empty">Brak ONT offline dłużej niż ${r.days} dni</div>`; return; }
  el.innerHTML = `${r.servicePortsError ? `<div class="warnbox">Nie udało się odczytać service-portów: ${esc(r.servicePortsError)}</div>` : ""}
    <table class="cards pick"><thead><tr>
      <th style="width:30px"><label><input type="checkbox" id="u-all"><span class="phone-only">Zaznacz wszystkie</span></label></th>
      <th>F/S/P : ID</th><th>SN</th><th>Opis</th><th>Ostatnie rozłączenie</th><th>Dni offline</th><th>Przyczyna</th><th>Service-porty</th>
    </tr></thead><tbody>${r.items.map((it, i) => {
      const u = it.ont;
      return `<tr data-i="${i}">
        <td><input type="checkbox" class="u-chk" data-i="${i}"></td>
        <td class="mono">${esc(u.fsp)} : ${u.ontId}</td>
        <td class="mono">${dash(u.sn)}</td>
        <td class="desc">${dash(u.description)}</td>
        <td class="mono">${u.neverOnline ? '<span class="muted">nigdy online</span>' : dash(u.lastDownTime)}</td>
        <td class="num">${dash(u.daysOffline)}</td>
        <td>${dash(u.lastDownCause)}</td>
        <td class="num">${dash(it.servicePorts)}</td>
      </tr>`;
    }).join("")}</tbody></table>`;

  labelCells(el);
  const chks = [...el.querySelectorAll(".u-chk")];
  const btn = $("#u-del");
  const update = () => {
    const n = chks.filter(c => c.checked).length;
    if (btn) { btn.disabled = n === 0; btn.textContent = n ? `Skasuj zaznaczone (${n})` : "Skasuj zaznaczone"; }
  };
  chks.forEach(c => c.addEventListener("change", update));
  $("#u-all").addEventListener("change", e => { chks.forEach(c => (c.checked = e.target.checked)); update(); });
  el.querySelectorAll("tbody tr").forEach(tr => tr.addEventListener("click", e => {
    if (e.target.matches("input")) return;
    const c = tr.querySelector(".u-chk"); c.checked = !c.checked; update();
  }));

  if (btn) btn.onclick = async () => {
    const sel = chks.filter(c => c.checked).map(c => r.items[+c.dataset.i]);
    const sp = sel.reduce((a, it) => a + (it.servicePorts || 0), 0);
    const res = await confirmAction({
      title: `Kasowanie ${sel.length} ONT`,
      word: true,
      okText: "Skasuj",
      html: `Zostanie skasowanych <b>${sel.length}</b> ONT z ${esc(olt.name)} wraz z ich service-portami (${sp}).
        <b>Tej operacji nie można cofnąć.</b>
        <div class="muted mono" style="margin-top:6px;max-height:140px;overflow:auto">${sel.slice(0, 50)
          .map(it => `${esc(it.ont.fsp)} : ${it.ont.ontId} · ${esc(it.ont.sn || "")} ${esc(it.ont.description || "")}`).join("<br>")}
          ${sel.length > 50 ? `<br>… i ${sel.length - 50} więcej` : ""}</div>`,
      run: (password, confirm) => api(`/olts/${encodeURIComponent(olt.id)}/onts/delete`, {
        method: "POST",
        body: JSON.stringify({ password, confirm, items: sel.map(it => ({ ifIndex: it.ont.ifIndex, ontId: it.ont.ontId, sn: it.ont.sn })) }),
      }),
    });
    if (!res) return;
    const ok = res.results.filter(x => x.ok).length;
    const bad = res.results.filter(x => !x.ok);
    toast(`Skasowano ${ok} z ${res.results.length} ONT.` + (bad.length ? ` Błędy: ${bad.length}` : ""), bad.length > 0);
    if (bad.length) {
      $("#u-table").insertAdjacentHTML("afterbegin", `<div class="warnbox">${bad.map(b =>
        `${esc(b.fsp)} : ${b.ontId} (${esc(b.sn)}) – ${esc(b.error)}`).join("<br>")}</div>`);
      setTimeout(() => $("#u-load").click(), 4000);
    } else {
      $("#u-load").click();
    }
  };
}

/* ------------------------------------------------------------ Autofind */

const oltHeader = (olt) =>
  `<h1>${esc(olt.name)} <span class="muted" style="font-weight:400">${esc(olt.model)} · ${esc(olt.host)}</span></h1>`;

async function renderAutofind(olt, tabs) {
  const g = viewGen;
  view.innerHTML = `${oltHeader(olt)}${tabs}
    <div class="toolbar">
      <select id="af-port"><option value="">Wszystkie porty</option></select>
      <button id="af-load">Szukaj nowych ONT</button>
      <div class="summary" id="af-sum"></div>
    </div>
    <div id="af-table" class="muted">Wybierz port i kliknij „Szukaj nowych ONT”. Odczyt idzie na żywo z OLT.</div>`;
  try {
    const ports = await api(`/olts/${encodeURIComponent(olt.id)}/ports`);
    if (stale(g)) return;
    $("#af-port").insertAdjacentHTML("beforeend", ports.map(p =>
      `<option value="${p.ifIndex}">${esc(p.fsp)}${p.up === false ? " (down)" : ""}</option>`).join(""));
  } catch (e) {
    if (!stale(g)) toast(e.message, true);
  }
  $("#af-load").addEventListener("click", async () => {
    const el = $("#af-table");
    const btn = $("#af-load");
    const port = $("#af-port").value;
    btn.disabled = true;
    el.className = "loading";
    el.textContent = "Odczyt listy autofind z OLT";
    try {
      const r = await api(`/olts/${encodeURIComponent(olt.id)}/autofind${port ? "?ifIndex=" + port : ""}`);
      if (stale(g) || !$("#af-table")) return;
      drawAutofind(olt, r, port);
    } catch (e) {
      const t = $("#af-table");
      if (stale(g) || !t) return;
      t.className = "err";
      t.textContent = e.message;
    } finally {
      const b = $("#af-load");
      if (b) b.disabled = false;
    }
  });
}

function drawAutofind(olt, r, port) {
  const el = $("#af-table");
  el.className = "";
  $("#af-sum").innerHTML = `<span>Znaleziono <b>${r.items.length}</b></span>`;
  const warn = r.portsWithAutofindDisabled.length
    ? `<div class="warnbox">Autofind wyłączony na portach: ${r.portsWithAutofindDisabled.map(esc).join(", ")}.
       Włączysz go na OLT: <span class="mono">interface gpon F/S</span>, potem <span class="mono">port P ont-auto-find enable</span>.</div>` : "";
  if (!r.items.length) {
    el.innerHTML = warn + `<div class="empty">Brak nowych ONT ${port ? "na tym porcie" : "na OLT"}.</div>`;
    return;
  }
  el.innerHTML = warn + `<table class="cards"><thead><tr>
      <th>Port</th><th>SN</th><th>SN (hex)</th><th>Model</th><th>Wersja HW</th><th>Oprogramowanie</th><th>Hasło</th><th>Wykryty</th><th></th>
    </tr></thead><tbody>${r.items.map((a, i) => `<tr>
      <td class="mono">${esc(a.fsp)}</td>
      <td class="mono">${dash(a.sn)}</td>
      <td class="mono">${dash(a.snHex)}</td>
      <td>${dash(a.model)}</td>
      <td>${dash(a.hwVersion)}</td>
      <td>${dash(a.software)}</td>
      <td class="mono">${dash(a.password)}</td>
      <td class="mono">${dash(a.foundAt)}${a.foundAgo ? `<div class="muted">${esc(a.foundAgo)} temu</div>` : ""}</td>
      <td class="nowrap"><button class="af-copy" data-i="${i}">Kopiuj SN</button>
        ${olt.actionsEnabled && a.snHex ? `<a class="btn primary" href="#/olt/${encodeURIComponent(olt.id)}/register?if=${a.ifIndex}&sn=${encodeURIComponent(a.snHex)}&model=${encodeURIComponent(a.model || "")}">Zarejestruj</a>` : ""}</td>
    </tr>`).join("")}</tbody></table>`;
  labelCells(el);
  el.querySelectorAll(".af-copy").forEach(b => b.addEventListener("click", async (e) => {
    e.stopPropagation();
    const sn = r.items[+b.dataset.i].sn || "";
    try { await navigator.clipboard.writeText(sn); toast(`Skopiowano ${sn}`); }
    catch { toast(sn); }
  }));
}

/* ------------------------------------------------------------ Diagnostyka */

async function renderDiag(olt, tabs) {
  const g = viewGen;
  view.innerHTML = `${oltHeader(olt)}${tabs}
    <div class="toolbar"><button id="dg-load">Odśwież</button>
      <span class="muted">Ostatnie zapytania SNMP do tego OLT (pełny log: logs/snmp.log)</span></div>
    <div id="dg" class="loading">Wczytywanie</div>`;
  const load = async () => {
    try {
      const r = await api(`/olts/${encodeURIComponent(olt.id)}/diag`);
      if (stale(g) || !$("#dg")) return;
      const ops = r.operations;
      const walks = ops.filter(o => o.kind === "WALK" && !o.error);
      const pdus = walks.reduce((a, o) => a + o.pdus, 0);
      const ms = walks.reduce((a, o) => a + o.ms - o.queueMs, 0);
      const errs = ops.filter(o => o.error).length;
      const st = r.settings;
      const el = $("#dg");
      el.className = "";
      el.innerHTML = `<div class="grid" style="margin-bottom:14px">
          <div class="card"><div class="stats">
            <div class="stat"><b>${pdus ? Math.round(ms / pdus) : "–"}</b><span>śr. ms na PDU</span></div>
            <div class="stat"><b>${errs}</b><span>błędów / timeoutów</span></div>
            <div class="stat"><b>${ops.length}</b><span>operacji w pamięci</span></div>
          </div></div>
          <div class="card muted">TimeoutMs: <b>${st.timeoutMs}</b> · Retries: <b>${st.retries}</b><br>
            MaxRepetitions: <b>${st.maxRepetitions}</b> · MaxConcurrentRequests: <b>${st.maxConcurrentRequests}</b></div>
        </div>
        ${ops.length ? `<table class="cards c3 diag"><thead><tr><th>Czas</th><th>Typ</th><th>Co</th><th>Wiersze</th><th>PDU</th>
          <th>Czas [ms]</th><th>Najwolniejsze PDU</th><th>Kolejka [ms]</th><th>Błąd</th></tr></thead><tbody>
          ${ops.map(o => `<tr${o.kind === "RAZEM" ? ' style="font-weight:600"' : ""}>
            <td class="mono">${new Date(o.at).toLocaleTimeString("pl-PL")}</td><td>${esc(o.kind)}</td>
            <td class="mono">${esc(o.target)}</td><td class="num">${o.rows}</td><td class="num">${o.pdus || ""}</td>
            <td class="num ${o.ms >= 5000 ? "lvl-low" : ""}">${o.ms}</td><td class="num">${o.slowestPduMs || ""}</td>
            <td class="num">${o.queueMs || ""}</td><td class="desc" style="color:var(--bad)">${esc(o.error || "")}</td>
          </tr>`).join("")}</tbody></table>` : `<div class="empty">Brak zapytań od uruchomienia aplikacji. Otwórz listę ONT.</div>`}`;
      labelCells(el);
    } catch (e) {
      if (!stale(g) && $("#dg")) { $("#dg").className = "err"; $("#dg").textContent = e.message; }
    }
  };
  $("#dg-load").addEventListener("click", load);
  await load();
}



/* ------------------------------------------------------------ Stan OLT */

function tempClass(t, h) {
  if (t == null) return "muted";
  if (h.tempAlarmC > 0 && t >= h.tempAlarmC) return "lvl-bad";
  if (t >= h.tempWarnC) return "lvl-low";
  return "lvl-ok";
}

function bar(pct) {
  if (pct == null) return dash(null);
  const cls = pct >= 90 ? "bad" : pct >= 75 ? "warn" : "";
  return `<span class="meter ${cls}"><i style="width:${pct}%"></i></span> <span class="num">${pct}%</span>`;
}

async function renderHealth(olt, tabs) {
  const g = viewGen;
  view.innerHTML = `${oltHeader(olt)}${tabs}
    <div class="toolbar"><button id="h-load">Odśwież z OLT</button><div class="summary" id="h-sum"></div></div>
    <div id="h-chart"></div>
    <div id="h" class="loading">Odczyt stanu kart</div>`;
  let chartSel = null, chartDays = 7;
  const openChart = async (sel) => {
    chartSel = sel;
    const box = $("#h-chart");
    if (!sel) { box.innerHTML = ""; return; }
    box.innerHTML = `<div class="card tr-card"><h4>Temperatura: ${esc(sel.label)}</h4>
      <div class="hist"><div class="hist-tools">${[1, 7, 30, 90].map(d =>
        `<button data-d="${d}" class="${d === chartDays ? "on" : ""}">${d === 1 ? "24 h" : d + " dni"}</button>`).join("")}
        <button class="icon" id="h-chart-close" title="Zamknij" style="margin-left:auto">✕</button></div>
      <div class="hist-chart loading">Wczytywanie historii</div></div></div>`;
    box.querySelectorAll(".hist-tools button[data-d]").forEach(b => b.addEventListener("click", () => { chartDays = +b.dataset.d; openChart(chartSel); }));
    $("#h-chart-close").addEventListener("click", () => openChart(null));
    try {
      const r = await api(`/olts/${encodeURIComponent(olt.id)}/health/history?kind=${sel.kind}&key=${encodeURIComponent(sel.key)}&days=${chartDays}`);
      if (stale(g) || chartSel !== sel) return;
      const c = box.querySelector(".hist-chart");
      c.className = "hist-chart";
      if (!r.enabled) { c.innerHTML = `<div class="muted">Zapis temperatur jest wyłączony (Monitoring.TempHistoryEnabled).</div>`; return; }
      if (r.points.length < 2) { c.innerHTML = `<div class="muted">Za mało odczytów. Temperatury zapisywane są co ${r.intervalMinutes} min – wykres pojawi się po kilku zapisach.</div>`; return; }
      drawTempChart(c, r.points, chartDays, sel.kind === "board" ? r.warnC : null, sel.kind === "board" ? r.alarmC : null);
    } catch (e) {
      const c = box.querySelector(".hist-chart");
      if (c && !stale(g)) { c.className = "hist-chart err"; c.textContent = e.message; }
    }
  };
  const tempCell = (t, cls, kind, key, label) => t == null ? `<td class="num">${dash(null)}</td>` :
    `<td class="num ${cls}"><a href="#" class="temp-link" data-kind="${kind}" data-key="${esc(key)}" data-label="${esc(label)}" title="Pokaż wykres">${t}°C</a></td>`;
  const load = async (refresh) => {
    try {
      const h = await api(`/olts/${encodeURIComponent(olt.id)}/health${refresh ? "?refresh=true" : ""}`);
      if (stale(g) || !$("#h")) return;
      const el = $("#h"); el.className = "";
      $("#h-sum").innerHTML = `<span>Odczyt <b>${esc(h.at)}</b></span>` +
        `<span>Próg ostrzeżenia <b>${h.tempWarnC}°C</b>, alarmu <b>${h.tempAlarmC > 0 ? h.tempAlarmC + "°C" : "wyłączony"}</b></span>`;
      el.innerHTML = `
        ${h.note ? `<div class="warnbox">${esc(h.note)}</div>` : ""}
        <h2 class="sec">Karty</h2>
        ${h.boards.length ? `<table class="small-table fit cards c3"><thead><tr><th>Slot</th><th>Karta</th><th>Stan</th>
            <th>Temperatura</th><th>CPU</th><th>Pamięć</th></tr></thead><tbody>
          ${h.boards.map(b => `<tr class="nohover">
            <td class="mono">${b.frame}/${b.slot}</td><td class="mono">${dash(b.name)}</td>
            <td>${b.status ? `<span class="pill ${b.faulty ? "offline" : "online"}">${esc(b.status)}</span>` : dash(null)}</td>
            ${tempCell(b.temperatureC, tempClass(b.temperatureC, h), "board", b.frame + "/" + b.slot, `karta ${b.frame}/${b.slot}${b.name ? " " + b.name : ""}`)}
            <td>${bar(b.cpuPercent)}</td><td>${bar(b.ramPercent)}</td></tr>`).join("")}
          </tbody></table>` : `<div class="empty">Brak danych o kartach.</div>`}
        <h2 class="sec" style="margin-top:20px">Moduły optyczne portów PON</h2>
        ${h.optics.length ? `<table class="small-table fit cards c4"><thead><tr><th>Port</th><th>Temperatura</th><th>Napięcie</th>
            <th>Moc Tx [dBm]</th></tr></thead><tbody>
          ${h.optics.map(o => `<tr class="nohover"><td class="mono">${esc(o.fsp)}</td>
            ${tempCell(o.temperatureC, o.temperatureC != null && o.temperatureC >= 70 ? "lvl-low" : "", "sfp", String(o.ifIndex), `moduł SFP portu ${o.fsp}`)}
            <td class="num">${o.voltageV == null ? dash(null) : o.voltageV.toFixed(2) + " V"}</td>
            <td class="num">${o.txDbm == null ? dash(null) : o.txDbm.toFixed(2)}</td></tr>`).join("")}
          </tbody></table>` : `<div class="empty">Brak danych o modułach optycznych.</div>`}`;
      labelCells(el);
      el.querySelectorAll(".temp-link").forEach(a => a.addEventListener("click", (ev) => {
        ev.preventDefault();
        openChart({ kind: a.dataset.kind, key: a.dataset.key, label: a.dataset.label });
        $("#h-chart").scrollIntoView({ behavior: "smooth", block: "nearest" });
      }));
      const want = new URLSearchParams(location.hash.split("?")[1] || "").get("board");
      if (want && !chartSel) {
        const b = h.boards.find(x => `${x.frame}/${x.slot}` === want);
        if (b) openChart({ kind: "board", key: want, label: `karta ${want}${b.name ? " " + b.name : ""}` });
      }
    } catch (e) {
      if (!stale(g) && $("#h")) { $("#h").className = "err"; $("#h").textContent = e.message; }
    }
  };
  $("#h-load").addEventListener("click", () => load(true));
  await load(false);
}

function drawTempChart(box, points, days, warnC, alarmC) {
  const W = chartWidth(box, 900), H = W < 500 ? 200 : 240, L = 44, R = 60, T = 10, B = 26;
  const t1 = Date.now() / 1000, t0 = t1 - days * 86400;
  const vals = points.map(p => p.v);
  const ths = [warnC && { v: warnC, label: `ostrzeżenie ${warnC}°C` }, alarmC > 0 && { v: alarmC, label: `alarm ${alarmC}°C` }].filter(Boolean);
  let lo = Math.floor(Math.min(...vals) - 3), hi = Math.ceil(Math.max(...vals, ...ths.filter(t => t.v - Math.max(...vals) < 15).map(t => t.v)) + 3);
  const step = hi - lo > 30 ? 10 : 5;
  lo = Math.floor(lo / step) * step; hi = Math.ceil(hi / step) * step;
  const x = t => L + (t - t0) / (t1 - t0) * (W - L - R);
  const y = v => T + (hi - v) / (hi - lo) * (H - T - B);
  let grid = "";
  for (let v = lo; v <= hi; v += step)
    grid += `<line x1="${L}" x2="${W - R}" y1="${y(v)}" y2="${y(v)}" class="g"/><text x="${L - 6}" y="${y(v) + 4}" class="ax" text-anchor="end">${v}°</text>`;
  const fmtT = days <= 1 ? { hour: "2-digit", minute: "2-digit" } : { day: "2-digit", month: "2-digit" };
  let xt = "";
  const ticks = W < 320 ? 2 : 4;
  for (let i = 0; i <= ticks; i++) {
    const t = t0 + (t1 - t0) * i / ticks;
    xt += `<text x="${x(t)}" y="${H - 6}" class="ax" text-anchor="${i === 0 ? "start" : i === ticks ? "end" : "middle"}">${new Date(t * 1000).toLocaleString("pl-PL", fmtT)}</text>`;
  }
  const gaps = points.slice(1).map((p, i) => p.t - points[i].t).sort((a, b) => a - b);
  const gapLimit = Math.max(1800, (gaps[Math.floor(gaps.length / 2)] || 300) * 3);
  let d = "", prev = null;
  points.forEach(p => { d += (prev === null || p.t - prev > gapLimit ? "M" : "L") + x(p.t).toFixed(1) + "," + y(p.v).toFixed(1); prev = p.t; });
  let th = "";
  ths.forEach(t => {
    if (t.v < lo || t.v > hi) return;
    th += `<line x1="${L}" x2="${W - R}" y1="${y(t.v)}" y2="${y(t.v)}" class="th"/><text x="${L + 4}" y="${y(t.v) - 4}" class="ax" text-anchor="start">${t.label}</text>`;
  });
  const last = points[points.length - 1];
  box.innerHTML = `<svg viewBox="0 0 ${W} ${H}" class="rx-svg temp-svg" role="img" aria-label="Temperatura w czasie">
      ${grid}${th}${xt}<g class="s-ont"><path d="${d}" class="ln"/></g>
      <text x="${W - R + 6}" y="${y(last.v) + 4}" class="ax lbl">${last.v}°C</text>
      <line class="cross" y1="${T}" y2="${H - B}" visibility="hidden"/><circle class="dot s-ont" r="4" visibility="hidden"/>
      <rect x="${L}" y="${T}" width="${W - L - R}" height="${H - T - B}" fill="transparent" class="hit"/>
    </svg><div class="hist-tip" hidden></div>
    <div class="muted hist-sum">teraz <b>${last.v}°C</b> · min <b>${Math.min(...vals)}°C</b> · max <b>${Math.max(...vals)}°C</b> · średnio <b>${(vals.reduce((a, b) => a + b, 0) / vals.length).toFixed(1)}°C</b> · ${points.length} odczytów</div>`;
  const svg = box.querySelector("svg"), tip = box.querySelector(".hist-tip"), cross = svg.querySelector(".cross"), dot = svg.querySelector(".dot");
  onChartPointer(svg.querySelector(".hit"), ev => {
    const pt = svg.createSVGPoint(); pt.x = ev.clientX; pt.y = ev.clientY;
    const sp = pt.matrixTransform(svg.getScreenCTM().inverse());
    const t = t0 + (sp.x - L) / (W - L - R) * (t1 - t0);
    let best = points[0];
    for (const p of points) if (Math.abs(p.t - t) < Math.abs(best.t - t)) best = p;
    cross.setAttribute("x1", x(best.t)); cross.setAttribute("x2", x(best.t)); cross.setAttribute("visibility", "visible");
    dot.setAttribute("cx", x(best.t)); dot.setAttribute("cy", y(best.v)); dot.setAttribute("visibility", "visible");
    tip.hidden = false;
    tip.innerHTML = `<b>${new Date(best.t * 1000).toLocaleString("pl-PL")}</b><br>${best.v}°C`;
    const bx = box.getBoundingClientRect();
    tip.style.left = Math.min(bx.width - 180, Math.max(0, ev.clientX - bx.left + 12)) + "px";
    tip.style.top = "40px";
  }, () => { tip.hidden = true; cross.setAttribute("visibility", "hidden"); dot.setAttribute("visibility", "hidden"); });
}

/* ------------------------------------------------------------ Alarmy (awarie masowe) */

function showAlarmBanner(g) {
  api("/alarms/summary").then(s => {
    const w = $("#alarm-warn");
    if (stale(g) || !w || !s.active) return;
    w.innerHTML = `<a class="alarm-banner" href="#/alarms">⚠ ${plural(s.active, "Trwa", "Trwają", "Trwa")} ${s.active} ${plural(s.active, "alarm", "alarmy", "alarmów")}${s.onts ? ` – ${s.onts} ONT offline` : ""}. Szczegóły w zakładce Alarmy.</a>`;
  }).catch(() => { });
}

function plural(n, one, few, many) {
  if (n === 1) return one;
  const d = n % 10, dd = n % 100;
  return d >= 2 && d <= 4 && (dd < 12 || dd > 14) ? few : many;
}

function updateAlarmBadge() {
  api("/alarms/summary").then(s => {
    const b = $("#alarm-badge");
    b.hidden = !s.active;
    b.textContent = s.active;
    b.title = s.active ? `${s.onts} ONT offline` : "";
  }).catch(() => { });
}

function alarmTitle(a) {
  if (a.kind === "olt") return `${esc(a.oltName)} – OLT nie odpowiada na SNMP`;
  if (a.kind === "temp") return `${esc(a.oltName)} · karta <span class="mono">${esc(a.fsp)}</span> – wysoka temperatura (${a.down}°C)`;
  if (a.kind === "board") return `${esc(a.oltName)} · karta <span class="mono">${esc(a.fsp)}</span> – awaria karty`;
  return `${esc(a.oltName)} · port <span class="mono">${esc(a.fsp)}</span>`;
}
const alarmWhere = (a) => a.kind === "olt" ? "cały OLT (brak SNMP)" : a.kind === "temp" ? `karta ${esc(a.fsp)}: temp. maks. ${a.maxDown}°C`
  : a.kind === "board" ? `karta ${esc(a.fsp)}: awaria` : esc(a.fsp);
const isPortAlarm = (a) => a.kind === "port";

function alarmOntTable(a) {
  if (!a.onts || !a.onts.length) return "";
  return `<details><summary>Lista ONT (${a.onts.length})</summary>
    <table class="small-table cards"><thead><tr><th>ID</th><th>SN</th><th>Opis</th><th>Przyczyna</th><th>Stan</th></tr></thead><tbody>
    ${a.onts.map(o => `<tr data-olt="${esc(a.olt)}" data-if="${a.ifIndex}" data-id="${o.ontId}">
      <td class="mono">${o.ontId}</td><td class="mono">${dash(o.sn)}</td><td class="desc">${dash(o.description)}</td>
      <td>${dash(o.cause)}</td><td><span class="pill ${o.back ? "online" : "offline"}">${o.back ? "wrócił" : "offline"}</span></td></tr>`).join("")}
    </tbody></table></details>`;
}

async function renderAlarms() {
  crumbs([{ href: "#/", text: "Lista OLT" }, { text: "Alarmy" }]);
  $("#nav-alarms").classList.add("active");
  const g = viewGen;
  await getOlts().catch(() => { });
  if (stale(g)) return;
  view.innerHTML = `<h1>Alarmy</h1><div id="al" class="loading">Wczytywanie</div>`;
  const load = async () => {
    const days = ($("#al-days") && $("#al-days").value) || 30;
    const r = await api(`/alarms?days=${days}`);
    if (stale(g) || !$("#al")) return;
    const s = r.settings;
    const el = $("#al");
    el.className = "";
    const mail = r.mail.configured
      ? `<span class="okbox">✓</span> e-mail przez <b>${esc(r.mail.host)}:${r.mail.port}</b> do <b>${r.mail.to.map(esc).join(", ")}</b>`
      : `<span style="color:var(--warn)">E-mail nie jest skonfigurowany</span> – uzupełnij sekcję <span class="mono">Alarms.Smtp</span> w devicesconfiguration.json. Alarmy są tylko zapisywane tutaj.`;
    el.innerHTML = `
      ${r.enabled ? "" : `<div class="warnbox">Monitoring awarii jest wyłączony (Alarms.Enabled = false).</div>`}
      <div class="panel">
        <div style="display:flex;gap:12px;align-items:center;flex-wrap:wrap">
          <div style="flex:1">${mail}</div>
          <button id="al-test" ${r.mail.configured ? "" : "disabled"}>Wyślij testowy e-mail</button>
        </div>
        <div class="chips" style="margin-top:10px">
          <span>Sprawdzanie co <b>${s.checkIntervalSeconds} s</b></span>
          <span>Awaria portu: <b>≥ ${s.minOnts} ONT</b> i <b>≥ ${s.minPercent}%</b> ONT portu w ciągu <b>${s.windowMinutes} min</b></span>
          <span>Pomijane przyczyny: <b>${s.ignoreDownCauses.length ? s.ignoreDownCauses.map(c => c === 13 ? "dying-gasp (zasilanie)" : "kod " + c).join(", ") : "brak"}</b></span>
          <span>Koniec awarii: wróciło <b>≥ ${s.clearPercent}%</b> ONT</span>
          <span>OLT bez odpowiedzi: po <b>${s.oltUnreachableChecks}</b> nieudanych sprawdzeniach</span>
        </div>
      </div>
      <h2 class="sec">Trwające (${r.active.length})</h2>
      ${r.active.length ? r.active.map(a => `<div class="alarm-card">
          <h3>${alarmTitle(a)} <span class="muted" style="font-weight:400;font-size:13px">od ${esc(a.started)} · ${esc(a.duration)}</span></h3>
          <div class="meta">${!isPortAlarm(a) ? esc(a.note || "") :
            `Offline <b style="color:var(--bad)">${a.onts.filter(o => !o.back).length}</b> z ${a.total} ONT pracujących przed awarią` +
            (a.power ? ` · pominięto ${a.power} z zanikiem zasilania` : "")}
            ${a.mail ? ` · ${esc(a.mail)}` : ""}</div>
          ${alarmOntTable(a)}
        </div>`).join("") : `<div class="panel okbox">Brak trwających awarii masowych.</div>`}
      <div class="toolbar" style="margin-top:20px">
        <h2 class="sec" style="margin:0">Historia</h2>
        <label class="muted">z ostatnich <select id="al-days">
          ${[7, 30, 90, 365].map(d => `<option value="${d}" ${+days === d ? "selected" : ""}>${d} dni</option>`).join("")}
        </select></label>
      </div>
      ${r.history.length ? `<table class="cards"><thead><tr><th>Początek</th><th>Koniec</th><th>Czas</th><th>OLT</th><th>Port</th>
          <th>Max offline</th><th>ONT portu</th><th>E-mail</th></tr></thead><tbody>
          ${r.history.map(a => `<tr data-alarm="${a.id}">
            <td class="mono">${esc(a.started)}</td><td class="mono">${esc(a.ended)}</td><td>${esc(a.duration)}</td>
            <td>${esc(a.oltName)}</td><td class="mono">${alarmWhere(a)}</td>
            <td class="num">${isPortAlarm(a) ? a.maxDown : ""}</td><td class="num">${isPortAlarm(a) ? a.total : ""}</td>
            <td class="desc muted">${dash(a.mail)}</td></tr>`).join("")}
        </tbody></table>` : `<div class="empty">Brak zakończonych awarii w wybranym okresie.</div>`}
      <h2 class="sec" style="margin-top:20px">Stan sprawdzania OLT</h2>
      <table class="cards"><thead><tr><th>OLT</th><th>Monitoring</th><th>Ostatnie sprawdzenie</th><th>Czas</th><th>ONT online</th><th>Błąd</th></tr></thead><tbody>
        ${r.olts.map(o => `<tr class="nohover">
          <td>${esc(o.name)}</td><td>${o.enabled ? "włączony" : '<span class="muted">wyłączony</span>'}</td>
          <td class="mono">${dash(o.lastCheck)}</td><td class="num">${o.lastCheck ? (o.checkMs / 1000).toFixed(1) + " s" : ""}</td>
          <td class="num">${o.onts ? `${o.online} / ${o.onts}` : ""}</td>
          <td class="desc" style="color:var(--bad)">${o.lastError ? esc(o.lastError) + (o.failures > 1 ? ` (${o.failures}× z rzędu)` : "") : ""}</td></tr>`).join("")}
      </tbody></table>`;
    labelCells(el);
    el.querySelectorAll("tr[data-olt]").forEach(tr => tr.addEventListener("click", () => openOnt(tr.dataset.olt, tr.dataset.if, tr.dataset.id)));
    $("#al-days").addEventListener("change", () => load().catch(showErr));
    $("#al-test").addEventListener("click", async () => {
      const res = await confirmAction({
        title: "Testowy e-mail",
        html: `Wysłać wiadomość testową na: <b>${r.mail.to.map(esc).join(", ")}</b>?`,
        okText: "Wyślij",
        run: (password) => api("/alarms/test-mail", { method: "POST", body: JSON.stringify({ password }) }),
      });
      if (res && res.message) toast(res.message);
    });
  };
  const showErr = (e) => { if (!stale(g) && $("#al")) { $("#al").className = "err"; $("#al").textContent = e.message; } };
  await load().catch(showErr);
  // odświeżanie co minutę, dopóki widok jest otwarty
  const timer = setInterval(() => {
    if (stale(g) || !$("#al")) return clearInterval(timer);
    if ($("#confirm").open || $("#al details[open]") || !$("#drawer").hidden) return;
    load().catch(showErr);
  }, 60000);
}

/* ------------------------------------------------------------ Routing */

async function route() {
  const g = ++viewGen;
  hideOnt();
  $("#nav-alarms").classList.remove("active");
  updateAlarmBadge();
  const h = location.hash.replace(/^#/, "").split("?")[0];
  const m = h.match(/^\/olt\/([^/]+)(?:\/(unused|autofind|register|diag|drops|health|traffic))?$/);
  try {
    if (m) await renderOlt(decodeURIComponent(m[1]), m[2]);
    else if (h === "/alarms") await renderAlarms();
    else await renderHome();
  } catch (e) {
    console.error(e);
    if (!stale(g)) view.innerHTML = `<div class="err">${esc(e.message)}</div>
      <div class="muted" style="margin-top:8px;font-size:12px">GPON Monitor ${APP_VERSION} · ${esc((e.stack || "").split("\n").slice(0, 3).join(" | "))}</div>`;
  }
}
window.addEventListener("hashchange", route);
document.querySelector(".brand small").textContent += " · v" + APP_VERSION;
api("/settings").then(s => {
  Object.assign(settings, s);
  $("#d-auto-label").textContent = `odświeżaj co ${settings.ontCardRefreshSeconds} s`;
}).catch(() => { /* zostają wartości domyślne */ });
route();
setInterval(updateAlarmBadge, 60000);

/* ------------------------------------------------------------ PWA (instalacja na telefonie) */

if ("serviceWorker" in navigator) {
  if (window.isSecureContext) {
    window.addEventListener("load", () => {
      navigator.serviceWorker.register("sw.js", { scope: "./" })
        .catch(e => console.warn("Service worker nie został zarejestrowany:", e));
    });
  } else {
    console.warn("Strona otwarta bez HTTPS – instalacja jako aplikacja (PWA) nie będzie dostępna.");
  }
}
