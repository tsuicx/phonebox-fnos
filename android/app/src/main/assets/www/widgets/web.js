import { $, API, I18n, LOCALE, PANEL_HEADERS, ago, api, h, haptic, icon, safeFetch, sizeCanvas, store, t, tick, toast, tp } from '../main.js';
import { W } from '../registry.js';
import { cached, cachedDaily, cachedText, dailyFresh, every, fmtNum, fresh, lines, pctSpan, sparkLine } from './helpers.js';

// ---------------------------------------------------------------- the internet
W.hackernews = {
  needs: ['tick'],
  create(box) {
    const list = h('div', 'hn-list', h('div', 'empty', t('w.loading')));
    box.style.setProperty('--c', '#ff6600');
    box.append(h('div', 'w-title', 'Hacker News', h('span', 'w-sub', '')), list);
    const load = every(15 * 60_000, async () => {
      try {
        const key = 'hn';
        let data = store.get('nc:' + key, null);
        if (!data || Date.now() - data.at > 15 * 60_000) {
          const ids = (await cached('hn-ids', 'https://hacker-news.firebaseio.com/v0/topstories.json', 15 * 60_000)).slice(0, 15);
          const ctl = new AbortController();
          let timer;
          let items;
          try {
            const deadline = new Promise((_, reject) => {
              timer = setTimeout(() => { ctl.abort(); reject(new Error('timeout')); }, 10_000);
            });
            const requests = ids.map((id) => safeFetch(`https://hacker-news.firebaseio.com/v0/item/${id}.json`, { signal: ctl.signal })
              .then((r) => { if (!r.ok) throw new Error('HTTP ' + r.status); return r.json(); }).catch(() => null));
            items = await Promise.race([Promise.all(requests), deadline]);
          } finally { clearTimeout(timer); }
          if (ids.length && !items.some(Boolean)) throw new Error('No stories available');
          data = { at: Date.now(), data: items.filter(Boolean).map((i) => ({ t: i.title, u: i.url, s: i.score, c: i.descendants || 0 })) };
          store.set('nc:' + key, data);
        }
        box.querySelector('.w-sub').textContent = ago(data.at);
        const n = Math.max(1, Math.floor((box.clientHeight - 30) / 33));
        list.replaceChildren(...data.data.slice(0, n).map((s, i) => {
          let host = '';
          try { host = s.u ? new URL(s.u).hostname.replace(/^www\./, '') : 'news.ycombinator.com'; } catch (_) {}
          return h('div', 'hn-i', h('span', 'hn-r', i + 1), h('div', 'hn-b', h('div', 'hn-t', s.t), h('div', 'hn-m', `▲ ${s.s} · ${s.c} comments · ${host}`)));
        }));
      } catch (_) { if (!list.querySelector('.hn-i')) list.replaceChildren(h('div', 'empty', t('w.offline'))); return false; }
    });
    return { update: load };
  },
};

// Headlines from the RSS / Atom feeds set up on the PC. The agent fetches them (at most every 15 minutes); the
// phone gets titles, the feed's name and times, and opens an article on the PC by its id. The list scrolls, and an
// article opened from this phone loses its accent bar (the ids it opened are kept on the phone).
const FEEDS_READ = 'feeds-read', FEEDS_READ_MAX = 500, FEEDS_SHOWN = 60;
const feedsRead = () => new Set(store.get(FEEDS_READ, []));
const markFeedRead = (id) => {
  const ids = store.get(FEEDS_READ, []).filter((x) => x !== id);
  ids.push(id);
  store.set(FEEDS_READ, ids.slice(-FEEDS_READ_MAX));
};
W.feeds = {
  needs: ['tick'],
  create(box, { o }) {
    const only = String(o.feed || '').trim().toLowerCase();
    const onlyCat = String(o.category || '').trim().toLowerCase();
    const showSource = o.showSource !== false, showTime = o.showTime !== false;
    const lineCount = ['2', '3'].includes(String(o.lines)) ? +o.lines : 1;
    const list = h('div', 'fd-list', h('div', 'empty', t('w.loading')));
    if (lineCount > 1) { list.classList.add('wrap'); list.style.setProperty('--fl', lineCount); }
    const sub = h('span', 'w-sub', '');
    box.style.setProperty('--c', '#f59e0b');
    if (o.title !== '') box.append(h('div', 'w-title', o.title || tp('News'), sub));
    box.append(list);
    let data = null, lastKey = '', busy = null;
    const open = async (it) => {
      if (!it.openable || busy) return;
      // this widget's own option, not just whether some widget allows it (the agent checks the latter)
      if (o.open !== true || !data?.canOpen) { toast(t('w.feeds.openOff'), 'err'); return; }
      haptic();
      busy = it.id;
      // one deadline for the request and its body, so a stalled answer can't leave the widget refusing taps
      const ctl = new AbortController();
      const timer = setTimeout(() => ctl.abort(), 8000);
      try {
        const r = await fetch(`${API}/feeds/open?id=${encodeURIComponent(it.id)}`, { method: 'POST', cache: 'no-store', headers: PANEL_HEADERS, signal: ctl.signal });
        const j = await r.json().catch(() => ({}));
        if (r.ok) { toast(t('w.feeds.opening'), 'ok'); markFeedRead(it.id); lastKey = ''; render(); }
        else toast(j.error || t('w.feeds.openFailed'), 'err');
      } catch (_) { toast(t('panel.pcNoAnswer'), 'err'); }
      finally { clearTimeout(timer); busy = null; }
    };
    const render = () => {
      const items = (data?.items || []).filter((i) => {
        if (only && i.source.toLowerCase() !== only) return false;
        if (onlyCat && (i.category || '').toLowerCase() !== onlyCat) return false;
        return true;
      }).slice(0, FEEDS_SHOWN);
      const canOpen = o.open === true && !!data?.canOpen;
      const read = feedsRead();
      const key = JSON.stringify([!!data, canOpen, items.map((i) => i.id + (read.has(i.id) ? '.' : '')), data?.errors, Math.floor(Date.now() / 60_000)]);
      if (key === lastKey) return;
      lastKey = key;
      const err = (data?.errors || []).filter((e) => !only || e.toLowerCase().startsWith(only + ':'));
      sub.replaceChildren(...(err.length ? [icon('warn')] : []));
      sub.title = err.join('\n');
      if (!data) return;
      if (!items.length) {
        const filterName = o.category && o.feed ? `${o.category} · ${o.feed}` : (o.category || o.feed);
        list.replaceChildren(h('div', 'empty', err.length ? err[0] : data.updated && (data.items || []).length ? t('w.feeds.noneFrom', { name: filterName }) : t('w.feeds.addInSettings')));
        return;
      }
      // the list is rebuilt every minute (the ages): keep where it was scrolled to
      const top = list.scrollTop;
      list.replaceChildren(...items.map((it) => {
        const meta = [showSource ? it.source : '', showTime && it.published ? ago(it.published) : ''].filter(Boolean).join(' · ');
        const link = it.openable && canOpen;
        const row = h('div', 'fd-i' + (link ? ' link' + (read.has(it.id) ? ' read' : '') : ''), h('div', 'fd-t', it.title), meta ? h('div', 'fd-m', meta) : null);
        row.onclick = () => open(it);
        return row;
      }));
      list.scrollTop = top;
    };
    const load = every(60_000, async () => {
      try { data = await api('/feeds', 'GET', 5000); lastKey = ''; render(); }
      catch (_) { if (!data) list.replaceChildren(h('div', 'empty', t('w.offline'))); return false; }
    });
    return { update() { load(); render(); } };
  },
};

W.exchange = {
  needs: ['tick'],
  create(box, { o }) {
    const base = (o.base || 'EUR').trim().toUpperCase();
    const syms = [...new Set(lines(o.symbols, ['TRY', 'USD', 'GBP']).map((s) => s.toUpperCase()).filter((s) => /^[A-Z]{3}$/.test(s)))].slice(0, 8);
    const useCbr = o.cbr === true;
    const useBcra = o.bcra === true;
    const useBanrep = o.banrep === true;
    let alive = true;
    const list = h('div', 'fx-list', h('div', 'empty', t('w.loading')));
    const subtitle = h('span', 'w-sub', '');
    box.append(h('div', 'w-title', `1 ${base}`, subtitle), list);

    const isoDate = (d) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
    const dateRange = () => ({ fromDate: isoDate(new Date(Date.now() - 31 * 864e5)), toDate: isoDate(new Date()) });
    const cbrDate = (s) => {
      const [y, m, d] = s.split('-');
      return `${d}/${m}/${y}`;
    };
    const number = (v) => {
      if (typeof v === 'number') return v;
      if (typeof v !== 'string') return NaN;
      return Number(v.replace(/\s/g, '').replace(',', '.'));
    };
    const xmlDoc = (text) => {
      const doc = new DOMParser().parseFromString(text, 'application/xml');
      if (doc.querySelector('parsererror')) throw new Error('Invalid XML');
      return doc;
    };
    const childText = (node, name) => node.getElementsByTagName(name)[0]?.textContent?.trim() || '';
    const parseCbrCurrencies = (text) => {
      const doc = xmlDoc(text), ids = {};
      for (const item of doc.getElementsByTagName('Item')) {
        const iso = childText(item, 'ISO_Char_Code').toUpperCase();
        const id = item.getAttribute('ID');
        if (iso && id) ids[iso] = id;
      }
      if (!Object.keys(ids).length) throw new Error('CBR currency directory is empty');
      return ids;
    };
    const parseCbrHistory = (text) => {
      const doc = xmlDoc(text);
      const records = [...doc.getElementsByTagName('Record')];
      const history = records.map((r) => {
        const [d, m, y] = (r.getAttribute('Date') || '').split('.');
        const nominal = number(childText(r, 'Nominal'));
        const value = number(childText(r, 'Value'));
        return { date: `${y}-${m}-${d}`, rate: Number.isFinite(nominal) && nominal > 0 && Number.isFinite(value) && value > 0 ? value / nominal : NaN };
      }).filter((p) => /^\d{4}-\d{2}-\d{2}$/.test(p.date) && Number.isFinite(p.rate) && p.rate > 0)
        .sort((a, b) => a.date.localeCompare(b.date));
      if (!records.length || !history.length) throw new Error('CBR history is empty or invalid');
      return history;
    };
    const cbrIds = async () => {
      const data = await cachedDaily('fx:cbr:directory', 'https://www.cbr.ru/scripts/XML_valFull.asp', 'text', parseCbrCurrencies);
      return parseCbrCurrencies(data);
    };
    const cbrSeries = async (currency) => {
      const { fromDate, toDate } = dateRange();
      const ids = await cbrIds();
      if (!alive) return null;
      const id = ids[currency];
      if (!id) throw new Error(`CBR has no ISO mapping for ${currency}`);
      const url = `https://www.cbr.ru/scripts/XML_dynamic.asp?date_req1=${encodeURIComponent(cbrDate(fromDate))}&date_req2=${encodeURIComponent(cbrDate(toDate))}&VAL_NM_RQ=${encodeURIComponent(id)}`;
      const data = await cachedDaily(`fx:cbr:${currency}`, url, 'text', parseCbrHistory);
      return parseCbrHistory(data);
    };
    const parseBcraHistory = (data, currency = 'ARS') => {
      if (!data || !Array.isArray(data.results)) throw new Error('Invalid BCRA response');
      const history = data.results.map((day) => {
        const details = day.detalle || [];
        // /Cotizaciones/USD identifies the requested USD quote; tipoCotizacion is ARS per USD.
        const detail = details.find((x) => String(x.codigoMoneda || '').toUpperCase() === 'USD');
        if (!detail) throw new Error('BCRA USD quote is missing');
        // Cotizaciones/USD reports ARS per USD in tipoCotizacion.
        const rate = currency === 'ARS' ? number(detail?.tipoCotizacion) : number(detail?.tipoPase);
        return { date: day.fecha, rate };
      }).filter((p) => /^\d{4}-\d{2}-\d{2}$/.test(p.date) && Number.isFinite(p.rate) && p.rate > 0)
        .sort((a, b) => a.date.localeCompare(b.date));
      if (!history.length) throw new Error('BCRA history is empty or invalid');
      return history;
    };
    // BCRA validates fechaHasta against the calendar date in Argentina, not the
    // device's local date. A phone ahead of Argentina (e.g. UTC+7) can otherwise
    // request tomorrow and receive "La fecha no puede ser mayor al día actual".
    const bcraDateRange = () => {
      const parts = new Intl.DateTimeFormat('en-CA', {
        timeZone: 'America/Argentina/Buenos_Aires',
        year: 'numeric', month: '2-digit', day: '2-digit',
      }).formatToParts(new Date());
      const part = (type) => parts.find((item) => item.type === type)?.value || '';
      const toDate = `${part('year')}-${part('month')}-${part('day')}`;
      const [year, month, day] = toDate.split('-').map(Number);
      const from = new Date(Date.UTC(year, month - 1, day) - 31 * 864e5);
      const fromDate = `${from.getUTCFullYear()}-${String(from.getUTCMonth() + 1).padStart(2, '0')}-${String(from.getUTCDate()).padStart(2, '0')}`;
      return { fromDate, toDate };
    };
    const bcraSeries = async () => {
      const { fromDate, toDate } = bcraDateRange();
      const url = `https://api.bcra.gob.ar/estadisticascambiarias/v1.0/Cotizaciones/USD?fechaDesde=${fromDate}&fechaHasta=${toDate}`;
      const data = await cachedDaily('fx:bcra:USD', url, 'json', (data) => parseBcraHistory(data, 'ARS'));
      return parseBcraHistory(data, 'ARS');
    };
    const parseCsv = (text) => {
      const rows = [];
      let row = [], cell = '', quoted = false;
      for (let i = 0; i < text.length; i++) {
        const ch = text[i];
        if (ch === '"' && quoted && text[i + 1] === '"') { cell += '"'; i++; }
        else if (ch === '"') quoted = !quoted;
        else if (ch === ',' && !quoted) { row.push(cell); cell = ''; }
        else if ((ch === '\n' || ch === '\r') && !quoted) {
          if (cell || row.length) { row.push(cell); rows.push(row); }
          row = []; cell = '';
          if (ch === '\r' && text[i + 1] === '\n') i++;
        } else cell += ch;
      }
      if (cell || row.length) { row.push(cell); rows.push(row); }
      return rows;
    };
    const parseBanrepHistory = (text) => {
      const rows = parseCsv(String(text).replace(/^\uFEFF/, ''));
      if (rows.length < 2) throw new Error('Empty BanRep response');
      const headers = rows[0].map((v) => v.trim().toLowerCase().replace(/^\ufeff/, ''));
      const dateIndex = headers.findIndex((v) => ['fecha', 'time_period', 'time period', 'periodo'].includes(v));
      const valueIndex = headers.findIndex((v) => ['valor', 'obs_value', 'obs value', 'observation_value'].includes(v));
      if (dateIndex < 0 || valueIndex < 0) throw new Error(`Unknown BanRep CSV schema: ${headers.join(',')}`);
      const history = rows.slice(1).map((r) => ({ date: String(r[dateIndex] || '').trim(), rate: number(r[valueIndex]) }))
        .filter((p) => /^\d{4}-\d{2}-\d{2}$/.test(p.date) && Number.isFinite(p.rate) && p.rate > 0)
        .sort((a, b) => a.date.localeCompare(b.date));
      if (!history.length) throw new Error('BanRep history is empty or invalid');
      return history;
    };
    const banrepSeries = async () => {
      const { fromDate, toDate } = dateRange();
      const url = `https://totoro.banrep.gov.co/sdmx/rest/data/BANREP.CIE,DF_TRM,1.0/?startPeriod=${fromDate}&endPeriod=${toDate}&dimensionAtObservation=TIME_PERIOD&detail=full&format=csv`;
      // TRM is a daily fixing, but the API can publish/revise the latest observation during the day.
      // A per-device once-a-day cache let desktop preview and Android retain different latest fixings.
      // Use a short bounded cache and include the requested date range so both clients refresh promptly.
      const data = await cachedText('fx:banrep:TRM', url, 60 * 60_000, parseBanrepHistory);
      return { history: parseBanrepHistory(data.text), fresh: fresh(data) };
    };
    const toMap = (series) => new Map(series.map((p) => [p.date, p.rate]));
    const load = every(60 * 60_000, async () => {
      if (!alive) return false;
      const currencies = [...new Set([base, ...syms])];
      const series = new Map();
      const sourceFor = new Map();
      const observationDateFor = new Map();
      const failures = new Set();
      let retryNeeded = false;
      const usdMap = new Map();
      const valueAt = (map, date) => {
        if (map === usdMap) return 1;
        let value;
        for (const [day, rate] of map) {
          if (day > date) break;
          value = rate;
        }
        return value;
      };
      series.set('USD', usdMap);
      sourceFor.set('USD', 'USD');

      const renderRows = () => {
      const allDates = [...new Set([...series.values()].flatMap((map) => [...map.keys()]))].sort();
      const rows = [];
      const sources = new Set();
      if (![...series.values()].some((map) => map.size > 0)
        && currencies.some((currency) => currency !== 'USD')
        && currencies.filter((currency) => currency !== 'USD').every((currency) => !['RUB', 'ARS', 'COP'].includes(currency))) {
        if (alive) { list.replaceChildren(h('div', 'empty', t('w.ratesUnavailable'))); subtitle.textContent = ''; }
        return;
      }
      for (const symbol of syms) {
        const baseMap = series.get(base), quoteMap = series.get(symbol);
        const points = [];
        if (baseMap && quoteMap) {
          for (const date of allDates) {
            const baseUsd = valueAt(baseMap, date);
            const quoteUsd = valueAt(quoteMap, date);
            if (Number.isFinite(baseUsd) && baseUsd > 0 && Number.isFinite(quoteUsd) && quoteUsd > 0) {
              points.push({ date, rate: baseUsd / quoteUsd });
            }
          }
        }
        const last = points[points.length - 1]?.rate;
        // Compare only dates when both legs have a fresh observation. Carrying one
        // currency forward across dates published only by the other can make unrelated
        // pairs inherit the same percentage change (especially when RUB is the base).
        // USD is the fixed reference leg, so the other currency's observation dates apply.
        let pairDates = [];
        if (baseMap && quoteMap) {
          if (baseMap === usdMap) pairDates = [...quoteMap.keys()];
          else if (quoteMap === usdMap) pairDates = [...baseMap.keys()];
          else {
            const quoteDates = new Set(quoteMap.keys());
            pairDates = [...baseMap.keys()].filter((date) => quoteDates.has(date));
          }
          pairDates.sort();
        }
        const pairPoints = [];
        for (const date of pairDates) {
          const baseUsd = valueAt(baseMap, date);
          const quoteUsd = valueAt(quoteMap, date);
          if (Number.isFinite(baseUsd) && baseUsd > 0 && Number.isFinite(quoteUsd) && quoteUsd > 0) {
            pairPoints.push(baseUsd / quoteUsd);
          }
        }
        const pairLast = pairPoints[pairPoints.length - 1];
        const pairPrev = pairPoints[pairPoints.length - 2];
        const change = Number.isFinite(pairLast) && Number.isFinite(pairPrev) && pairPrev !== 0
          ? pctSpan(((pairLast - pairPrev) / pairPrev) * 100)
          : h('span', 'chg', '—');
        const values = pairPoints;
        const canvas = h('canvas', 'fx-sp');
        const row = h('div', 'fx-i', h('b', null, symbol), h('span', 'fx-v', fmtNum(last)), change, canvas);
        const pairSources = [base, symbol].filter((currency) => sourceFor.has(currency) && sourceFor.get(currency) !== 'USD')
          .map((currency) => `${sourceFor.get(currency)} · ${observationDateFor.get(currency) || ''}`);
        const source = points.length ? [...new Set(pairSources)].join(' + ') : '';
        if (source) sources.add(source);
        row.title = source || (failures.has(base) || failures.has(symbol) ? tp('Provider disabled or pair unavailable') : tp('No rate data'));
        if (values.length > 1) requestAnimationFrame(() => sparkLine(canvas, values, last >= values[0] ? '#22c55e' : '#ef4444'));
        rows.push(row);
      }
      if (!alive) return;
      list.replaceChildren(...(rows.length ? rows : [h('div', 'empty', t('w.ratesUnavailable'))]));
      subtitle.textContent = [...sources].join(' | ') || '';
      };



      const required = currencies.filter((currency) => currency !== 'USD');
      const ordinary = required.filter((currency) => !['RUB', 'ARS', 'COP'].includes(currency));
      if (ordinary.length) {
        try {
          const { fromDate } = dateRange();
          const url = `https://api.frankfurter.dev/v1/${fromDate}..?base=USD&symbols=${ordinary.join(',')}`;
          let data;
          try {
            data = await cached(`fx:USD:${ordinary.sort().join(',')}`, url, 60 * 60_000);
          } catch (error) {
            // Older versions cached rates in the widget's original base-currency format.
            // Convert that legacy history to USD-relative rates instead of treating it as a USD response.
            const legacy = store.get(`nc:fx:${base}:${syms}`, null);
            const legacyRates = legacy?.data?.rates;
            if (!legacyRates) throw error;
            if (base === 'USD') data = legacy.data;
            else {
              const rates = {};
              // A widget that lists neither USD nor a central-bank currency cached no USD quote. Its pairs are all
              // between the base and the ordinary currencies, so the base stands in for USD: the ratios between them,
              // which are all the rows show, come out the same. Nothing USD-relative is made up for any other case.
              const baseBridge = !currencies.includes('USD') && ordinary.length === required.length;
              for (const date of Object.keys(legacyRates).sort()) {
                const quoted = Number(legacyRates[date]?.USD);
                const usdPerBase = Number.isFinite(quoted) && quoted > 0 ? quoted : baseBridge ? 1 : NaN;
                if (!Number.isFinite(usdPerBase) || usdPerBase <= 0) continue;
                const dayRates = {};
                for (const currency of ordinary) {
                  const unitsPerBase = currency === base ? 1 : Number(legacyRates[date]?.[currency]);
                  if (Number.isFinite(unitsPerBase) && unitsPerBase > 0) dayRates[currency] = unitsPerBase / usdPerBase;
                }
                if (Object.keys(dayRates).length) rates[date] = dayRates;
              }
              if (!Object.keys(rates).length) throw error;
              data = { rates };
            }
            retryNeeded = true;
          }
          if (!alive) return false;
          if (!fresh(data)) retryNeeded = true;
          const dates = Object.keys(data?.rates || {}).sort();
          for (const currency of ordinary) {
            const map = new Map();
            for (const date of dates) {
              const unitsPerUsd = Number(data.rates[date]?.[currency]);
              if (Number.isFinite(unitsPerUsd) && unitsPerUsd > 0) map.set(date, 1 / unitsPerUsd);
            }
            if (map.size) {
              const dates = [...map.keys()];
              series.set(currency, map);
              sourceFor.set(currency, 'ECB');
              observationDateFor.set(currency, dates[dates.length - 1]);
            }
            else { failures.add(currency); retryNeeded = true; }
          }
        } catch (_) { ordinary.forEach((currency) => failures.add(currency)); retryNeeded = true; }
      }
      if (!alive) return false;

      if (currencies.includes('RUB') && useCbr) {
        try {
          const history = await cbrSeries('USD');
          if (!alive) return false;
          if (!dailyFresh('fx:cbr:directory') || !dailyFresh('fx:cbr:USD')) retryNeeded = true;
          const map = toMap((history || []).map((p) => ({ date: p.date, rate: 1 / p.rate })));
          if (map.size) { series.set('RUB', map); sourceFor.set('RUB', 'CBR'); observationDateFor.set('RUB', history[history.length - 1]?.date); } else { failures.add('RUB'); retryNeeded = true; }
        } catch (_) { failures.add('RUB'); retryNeeded = true; }
      } else if (currencies.includes('RUB')) failures.add('RUB');
      if (!alive) return false;

      if (currencies.includes('ARS') && useBcra) {
        try {
          const history = await bcraSeries();
          if (!alive) return false;
          if (!dailyFresh('fx:bcra:USD')) retryNeeded = true;
          const map = toMap(history.map((p) => ({ date: p.date, rate: 1 / p.rate })));
          if (map.size) { series.set('ARS', map); sourceFor.set('ARS', 'BCRA'); observationDateFor.set('ARS', history[history.length - 1]?.date); } else { failures.add('ARS'); retryNeeded = true; }
        } catch (_) { failures.add('ARS'); retryNeeded = true; }
      } else if (currencies.includes('ARS')) failures.add('ARS');
      if (!alive) return false;

      if (currencies.includes('COP') && useBanrep) {
        try {
          const result = await banrepSeries();
          if (!alive) return false;
          if (!result.fresh) retryNeeded = true;
          const history = result.history;
          const map = toMap(history.map((p) => ({ date: p.date, rate: 1 / p.rate })));
          if (map.size) { series.set('COP', map); sourceFor.set('COP', 'TRM'); observationDateFor.set('COP', history[history.length - 1]?.date); } else { failures.add('COP'); retryNeeded = true; }
        } catch (_) { failures.add('COP'); retryNeeded = true; }
      } else if (currencies.includes('COP')) failures.add('COP');
      if (!alive) return false;
      // Match the original Exchange widget: render once, after all requested rate sources have settled.
      // Keep the previous DOM visible while providers load so optional currencies never flash as unavailable.
      renderRows();

      return !retryNeeded;
    });
    return { update: load, destroy() { alive = false; } };
  },
};

W.crypto = {
  needs: ['tick'],
  create(box, { o }) {
    const coins = lines(o.coins, ['bitcoin', 'ethereum', 'solana']).map((s) => s.toLowerCase()).slice(0, 8);
    const cur = (o.currency || 'usd').toLowerCase();
    const list = h('div', 'fx-list', h('div', 'empty', t('w.loading')));
    box.append(h('div', 'w-title', tp('Crypto'), h('span', 'w-sub', cur.toUpperCase() + ' · 24 h · 7 d')), list);
    const load = every(5 * 60_000, async () => {
      try {
        const d = await cached(`cg:${cur}:${coins}`, `https://api.coingecko.com/api/v3/coins/markets?vs_currency=${cur}&ids=${coins.join(',')}&sparkline=true&price_change_percentage=24h`, 5 * 60_000);
        list.replaceChildren(...d.map((c) => {
          const cv = h('canvas', 'fx-sp');
          const series = c.sparkline_in_7d?.price || [];
          requestAnimationFrame(() => sparkLine(cv, series, (c.price_change_percentage_24h ?? 0) >= 0 ? '#22c55e' : '#ef4444'));
          return h('div', 'fx-i', h('b', null, (c.symbol || '').toUpperCase()), h('span', 'fx-v', fmtNum(c.current_price)), pctSpan(c.price_change_percentage_24h ?? 0), cv);
        }));
        return fresh(d);
      } catch (_) { list.replaceChildren(h('div', 'empty', t('w.pricesUnavailable'))); return false; }
    });
    return { update: load };
  },
};

const stockText = source => I18n?.tc(source) ?? source;
const quotePercent = n => (n > 0 ? '+' : '') + (n || 0).toFixed(2) + '%';
const stockName = q => ((I18n?.getLang?.() || 'en').startsWith('zh') ? q.name : q.englishName || q.name) || q.code;

W.stocks = {
  needs: ['tick'],
  create(box, { o }) {
    const greenUp = o.colours === 'green-up';
    const upColor = greenUp ? '#22c55e' : '#ef4444';
    const downColor = greenUp ? '#ef4444' : '#22c55e';
    const quoteColor = pct => pct > 0 ? upColor : pct < 0 ? downColor : 'var(--muted)';
    const staleText = stockText('Some data may be stale');
    const chartMode = (o.mode || 'list') === 'chart';
    // ---- chart mode: rows x cols intraday charts on one screen ----
    if (chartMode) {
      // "2*4" = 2 rows, 4 columns (8 charts); legacy "chartCount" = total per screen
      const m = /^\s*(\d+)\s*[*x×]\s*(\d+)\s*$/i.exec(String(o.chartGrid || ''));
      let rows, cols;
      if (m) { rows = Math.min(5, Math.max(1, +m[1])); cols = Math.min(5, Math.max(1, +m[2])); }
      else {
        cols = Math.max(1, Math.min(4, Number(o.chartCount) || 2));
        rows = 1;
      }
      const count = rows * cols;
      const tiles = [];
      let quoteError = false;
      const status = h('span', 'w-sub sc-status');
      status.hidden = true;
      status.setAttribute('aria-live', 'polite');
      const updateStatus = () => {
        status.hidden = !quoteError && !tiles.some(tile => tile.q.err);
        status.textContent = status.hidden ? '' : staleText;
      };
      const grid = h('div', 'sc-grid');
      grid.style.display = 'grid';
      grid.style.gridTemplateColumns = `repeat(${cols}, 1fr)`;
      grid.style.gridTemplateRows = `repeat(${rows}, 1fr)`;
      grid.style.gap = '6px';
      grid.style.height = '100%';
      grid.style.alignContent = 'stretch';
      const drawTile = (tile, q) => {
        const [ctx, w, hh, dpr] = sizeCanvas(tile.canvas);
        const W2 = w, H2 = hh;
        ctx.clearRect(0, 0, W2, H2);
        // frame: the day's open as baseline; prices scale to the data with padding
        const pts = q.points || [];
        if (pts.length < 2) {
          // visible reason instead of a blank tile
          ctx.fillStyle = '#888';
          ctx.font = '11px sans-serif';
          ctx.textAlign = 'center';
          ctx.fillText(q.err ? t('w.offline') : pts.length ? t('w.ratesUnavailable') : t('w.loading'), W2 / 2, H2 / 2);
          return;
        }
        const prices = pts.map((p) => p[1]);
        const open = prices[0];
        // prevClose is the 0% baseline; the scale must include it and the last price
        const prev = q.prevClose > 0 ? q.prevClose : open;
        const last = prices[prices.length - 1];
        const lo = Math.min(...prices, prev), hi = Math.max(...prices, prev);
        const span = (hi - lo) || Math.abs(hi) * 0.001 || 1;
        const pad = H2 * 0.10;
        const up = last >= prev;
        const col = up ? upColor : downColor;
        // grid lines (3 horizontal)
        ctx.strokeStyle = 'rgba(128,128,128,0.18)';
        ctx.lineWidth = 1;
        for (let i = 1; i < 3; i++) {
          const y = pad + ((H2 - pad * 2) * i) / 3;
          ctx.beginPath(); ctx.moveTo(0, y); ctx.lineTo(W2, y); ctx.stroke();
        }
        // 0% baseline (yesterday's close) dashed
        const oy = pad + (H2 - pad * 2) * (1 - (prev - lo) / span);
        ctx.setLineDash([3, 3]);
        ctx.strokeStyle = 'rgba(128,128,128,0.45)';
        ctx.beginPath(); ctx.moveTo(0, oy); ctx.lineTo(W2, oy); ctx.stroke();
        ctx.setLineDash([]);
        // x mapping: by clock time on the market's full-day axis, so a
        // half-day chart only fills the left part (like 同花顺). Codes:
        // sh/sz = A-shares (09:15 auction .. 15:30), hk = 09:30..16:00,
        // anything else falls back to index-based spread.
        const t0 = String(pts[0][0] || '');
        let total = 0, elapsed = (i) => i;
        if (t0.length === 4 && /^\d{4}$/.test(t0)) {
          const mins = (s) => ((+s.slice(0, 2)) * 60 + (+s.slice(2)));
          if (/^(sh|sz)/.test(String(q.code || ''))) {
            const start = mins('0915');               // auction included
            total = mins('1530') - start;             // to 15:30 after-hours
            elapsed = (i) => mins(pts[i][0]) - start;
          } else if (/^hk/.test(String(q.code || ''))) {
            const start = mins('0930');
            total = mins('1600') - start;
            elapsed = (i) => mins(pts[i][0]) - start;
          }
        }
        const n = pts.length;
        const x = (i) => (total > 0
          ? (elapsed(i) / total) * W2
          : (i / (n - 1)) * W2);
        const y = (p) => pad + (H2 - pad * 2) * (1 - (p - lo) / span);
        ctx.strokeStyle = col;
        ctx.lineWidth = Math.max(1.5, dpr > 1 ? 1.5 : 1);
        ctx.beginPath();
        pts.forEach(([t, p], i) => {
          const px = x(i), py = y(p);
          if (i === 0) ctx.moveTo(px, py); else ctx.lineTo(px, py);
        });
        ctx.stroke();
        // fill between the line and the 0% baseline (prevClose), gradient fading down
        ctx.lineTo(x(n - 1), y(prev));
        ctx.lineTo(x(0), y(prev));
        ctx.closePath();
        const g = ctx.createLinearGradient(0, pad, 0, H2);
        const c = (up !== greenUp) ? '239,68,68' : '34,197,94';
        g.addColorStop(0, `rgba(${c},0.22)`);
        g.addColorStop(1, `rgba(${c},0.03)`);
        ctx.fillStyle = g;
        ctx.fill();
        // last price label (top-right; the name lives in the tile header, not here)
        ctx.fillStyle = col;
        ctx.font = `${Math.max(10, Math.round(H2 * 0.12))}px sans-serif`;
        ctx.textAlign = 'right';
        ctx.fillText(String(Math.round(last * 100) / 100), W2 - 2, pad - 1);
      };
      box.append(status, grid);
      let lastKey = '';
      const load = every(60_000, async () => {
        try {
          const d = await api('/stocks', 'GET', 6000);
          const quotes = (d.quotes || []).slice(0, count);
          quoteError = Boolean(d.error && quotes.length);
          if (!quotes.length) {
            lastKey = '';
            tiles.length = 0;
            updateStatus();
            grid.replaceChildren(h('div', 'empty', t('w.ratesUnavailable')));
            return false;
          }
          const key = quotes.map(q => q.code).join(',');
          if (key === lastKey) {
            quotes.forEach((q, i) => {
              const tile = tiles[i];
              tile.q = { ...tile.q, ...q };
              tile.pct.textContent = quotePercent(q.changePct);
              tile.pct.style.color = quoteColor(q.changePct);
            });
            updateStatus();
            loadMinutes();
            return;
          }
          lastKey = key;
          tiles.length = 0;
          grid.replaceChildren(...quotes.map((q) => {
            const cell = h('div', 'sc-tile');
            cell.style.cssText = 'display:flex;flex-direction:column;min-height:0;border:1px solid var(--border,#333);border-radius:8px;overflow:hidden;background:var(--card-bg,transparent)';
            const head = h('div', 'sc-h');
            head.style.cssText = 'display:flex;justify-content:space-between;padding:4px 6px 0;font-size:11px;white-space:nowrap;overflow:hidden';
            const canvas = h('canvas');
            canvas.style.cssText = 'flex:1;width:100%;height:100%;min-height:0;display:block';
            const name = h('b', 'sc-name', stockName(q));
            name.style.cssText = 'overflow:hidden;text-overflow:ellipsis';
            const pct = h('span', 'sc-pct', quotePercent(q.changePct));
            pct.style.color = quoteColor(q.changePct);
            head.append(name, pct);
            cell.append(head, canvas);
            tiles.push({ canvas, pct, q });
            return cell;
          }));
          updateStatus();
          loadMinutes();
        } catch (_) {
          quoteError = Boolean(lastKey);
          updateStatus();
          if (!lastKey) grid.replaceChildren(h('div', 'empty', t('w.offline')));
          return false;
        }
      });
      const loadMinutes = () => {
        for (const tile of tiles) {
          api('/stocks/minutes?code=' + encodeURIComponent(tile.q.code), 'GET', 8000)
            .then(m => {
              if (!Array.isArray(m.points)) { tile.q.err = true; return; }
              tile.q = { ...tile.q, points: m.points, prevClose: Number(m.prevClose) || 0, err: Boolean(m.error) };
            })
            .catch(() => { tile.q.err = true; })
            .finally(() => {
              if (tiles.includes(tile)) {
                updateStatus();
                requestAnimationFrame(() => drawTile(tile, tile.q));
              }
            });
        }
      };
      const ro = new ResizeObserver(() => {
        for (const tile of tiles) drawTile(tile, tile.q);
      });
      ro.observe(grid);
      return { update: load, destroy() { ro.disconnect(); tiles.length = 0; } };
    }
    // ---- list mode ----
    const list = h('div', 'fx-list', h('div', 'empty', t('w.loading')));
    const status = h('span', 'w-sub');
    status.setAttribute('aria-live', 'polite');
    box.append(h('div', 'w-title', stockText('Stocks'), status), list);
    const price = new Intl.NumberFormat(LOCALE, { maximumFractionDigits: 8 });
    let last = '';
    // The shared .fx-i grid fixes the name track at 3.6em, room for about two CJK characters plus
    // an ellipsis, so A-share names (上证指数, 深证成指) show truncated. --fx-name widens that one
    // track to the longest name in the list; the numeric columns follow the grid, and a name that
    // still does not fit keeps the ellipsis. Only this list sets the variable: exchange and crypto
    // rows keep the CSS default (3.6em, 3.4em in a ≤260px widget).
    const measurer = h('span', null, '');
    measurer.style.cssText = 'position:absolute;left:-9999px;top:0;white-space:nowrap;visibility:hidden;pointer-events:none';
    let trackDefault = 0; // the CSS default name track (px), read before the first fit touches it
    const fitNameColumn = () => {
      const rows = [...list.children].filter((el) => el.classList.contains('fx-i'));
      if (!rows.length) return;
      const first = rows[0];
      const cs = getComputedStyle(first);
      const cols = cs.gridTemplateColumns.trim().split(/\s+/);
      const narrow = cols.length < 4; // ≤260px widget: the container query drops the change column
      if (!trackDefault) trackDefault = parseFloat(cols[0]) || 0;
      measurer.style.fontSize = cs.fontSize;
      measurer.style.fontFamily = cs.fontFamily;
      list.append(measurer);
      let namePx = 0, pricePx = 0;
      for (const row of rows) {
        measurer.style.fontWeight = 700; // .fx-i b
        measurer.textContent = row.firstChild.textContent;
        namePx = Math.max(namePx, measurer.offsetWidth);
        measurer.style.fontWeight = 500; // .fx-v
        measurer.textContent = row.children[1].textContent;
        pricePx = Math.max(pricePx, measurer.offsetWidth);
      }
      measurer.remove();
      const font = parseFloat(cs.fontSize) || 13;
      const gap = parseFloat(cs.columnGap) || 8;
      const fixed = (narrow ? gap * 2 : gap * 3) + first.children[2].offsetWidth
        + (narrow ? 0 : first.children[3].offsetWidth) + pricePx; // pct, change and price keep their room
      const cap = Math.max(list.clientWidth - fixed - 4, font * 2); // never below today's ~2-character fallback
      const nameCol = Math.min(Math.max(namePx + 2, Math.min(trackDefault || font * 3.6, cap)), cap);
      list.style.setProperty('--fx-name', `${Math.max(0, Math.round(nameCol))}px`);
    };
    const load = every(30_000, async () => {
      try {
        const d = await api('/stocks', 'GET', 6000);
        const quotes = d.quotes || [];
        const updated = d.updated ? new Date(d.updated).toLocaleTimeString(LOCALE, { hour: '2-digit', minute: '2-digit' }) : '';
        status.textContent = quotes.length ? (d.error ? staleText : updated) : '';
        if (!quotes.length) { last = ''; list.replaceChildren(h('div', 'empty', t('w.ratesUnavailable'))); return false; }
        const key = JSON.stringify(quotes.map((q) => [q.code, q.price, q.changePct]));
        if (key === last) return;
        last = key;
        list.replaceChildren(...quotes.map((q) => {
          // up = red, down = green, flat = dim (A-share colours); the whole row takes the colour
          const col = quoteColor(q.changePct);
          const name = h('b', null, stockName(q));
          name.style.cssText = 'white-space:nowrap;overflow:hidden;text-overflow:ellipsis';
          const pct = h('span', null, quotePercent(q.changePct));
          pct.style.cssText = 'font-weight:600;min-width:56px;text-align:right';
          const row = h('div', 'fx-i', name, h('span', 'fx-v', price.format(q.price)), pct,
            h('span', 'fx-c', (q.change > 0 ? '+' : '') + (q.change || 0).toFixed(2)));
          row.style.color = col;
          return row;
        }));
        fitNameColumn();
      } catch (_) {
        status.textContent = last ? staleText : '';
        if (!last) list.replaceChildren(h('div', 'empty', t('w.offline')));
        return false;
      }
    });
    const ro = new ResizeObserver(fitNameColumn);
    ro.observe(list);
    return { update: load, destroy() { ro.disconnect(); measurer.remove(); } };
  },
};

// Guba (East Money stock forum): latest 10 posts for the stock configured
// on the computer; the agent fetches guba.eastmoney.com and answers /agent/guba.
W.guba = {
  needs: ['tick'],
  create(box, { o }) {
    const code = String(o.code || '002317').trim();
    if (!/^[0-9]{6}$/.test(code)) { box.append(h('div', 'empty', t('w.ratesUnavailable'))); return {}; }
    const count = Math.max(1, Math.min(15, Number(o.count) || 10));
    const list = h('div', 'gb-list', h('div', 'empty', t('w.loading')));
    list.style.cssText = 'flex:1;min-height:0;display:flex;flex-direction:column;justify-content:space-evenly;gap:2px;overflow:hidden';
    box.append(h('div', 'w-title', (I18n?.tc('Stock forum') ?? 'Stock forum') + ' · ' + code, h('span', 'w-sub', '')), list);
    let last = '';
    const load = every(300_000, async () => {
      try {
        const d = await api('/guba?code=' + code + '&count=' + count, 'GET', 8000);
        const posts = d.posts || [];
        if (!posts.length) { last = ''; list.replaceChildren(h('div', 'empty', t('w.offline'))); return false; }
        const updated = d.updated ? new Date(d.updated).toLocaleTimeString(LOCALE, { hour: '2-digit', minute: '2-digit' }) : '';
        box.querySelector('.w-sub').textContent = d.error === 'stale' ? [updated, t('w.offline')].filter(Boolean).join(' · ') : updated;
        const key = JSON.stringify(posts);
        if (key === last) return;
        last = key;
        list.replaceChildren(...posts.map((p) => {
          const row = h('div', 'gb-i');
          row.style.cssText = 'display:flex;flex-direction:column;min-height:0;overflow:hidden';
          // one summary line: title (whole row clickable in a real browser; here just text)
          const title = h('div', 'gb-t', String(p.title || '').slice(0, 40));
          title.style.cssText = 'font-size:12px;line-height:1.25;overflow:hidden;text-overflow:ellipsis;white-space:nowrap';
          const meta = h('div', 'gb-m');
          meta.style.cssText = 'font-size:10px;color:var(--muted);display:flex;gap:8px';
          const when = String(p.time || '').slice(5, 16); // "11-23 22:35"
          meta.append(h('span', null, String(p.author || '').slice(0, 10)), h('span', null, when),
            h('span', null, (I18n?.tc('Reads') ?? 'Reads') + ' ' + (p.reads || 0)), h('span', null, (I18n?.tc('Comments') ?? 'Comments') + ' ' + (p.comments || 0)));
          row.append(title, meta);
          return row;
        }));
      } catch (_) { if (!last) list.replaceChildren(h('div', 'empty', t('w.offline'))); return false; }
    });
    return { update: load };
  },
};

// WeChat Official Account: followers, yesterday's follows, and the latest articles with their reads, likes, "在看"
// and comments. A personal account has no API for any of this, so the agent reads the signed-in MP backend and answers
// /api/wechatmp; the session (cookie and token) stays on the computer, and the widget says so when it has expired.
W.wechatmp = {
  needs: ['tick'],
  create(box, { o }) {
    const mode = o.mode === 'articles' ? 'articles' : 'overview';
    const limit = Math.max(1, Math.min(10, Number(o.count) || 5));
    // On unless the widget's own settings switch it off: an older config that never carried the key keeps the lead.
    const pin = o.pin !== false;
    box.style.setProperty('--c', '#07c160');
    const sub = h('span', 'w-sub', '');
    const body = h('div');
    body.style.cssText = 'flex:1;min-height:0;display:flex;flex-direction:column;gap:4px;overflow:hidden';
    box.append(h('div', 'w-title', (I18n?.tc('Official Account') ?? 'Official Account'), sub), body);
    let drawn = false;
    const say = (text) => { drawn = false; body.replaceChildren(h('div', 'empty', text)); };
    say(t('w.loading'));
    // Three minutes: the per-article numbers are the console's own near-real-time counters, so the poll, not the
    // render, is what keeps them live (the agent refreshes on its own RefreshMinutes cadence).
    const load = every(3 * 60_000, async () => {
      let d;
      try { d = await api('/wechatmp', 'GET', 12000); }
      catch (_) { if (!drawn) say(t('w.offline')); return false; }
      const when = d.updated ? new Date(d.updated).toLocaleTimeString(LOCALE, { hour: '2-digit', minute: '2-digit' }) : '';
      if (d.state === 'unconfigured') {
        sub.textContent = '';
        say(I18n?.tc('Set up on the computer') ?? 'Set up on the computer');
        return false;
      }
      const stale = d.state === 'expired' || d.state === 'error';
      sub.textContent = stale ? (I18n?.tc('Sign in again') ?? 'Sign in again') : when;
      const parts = [];
      // A head count is a whole number: fmtNum keeps four significant digits for the small values prices live at, so
      // it would print 0.000 followers.
      const whole = (v) => Number(v || 0).toLocaleString(LOCALE, { maximumFractionDigits: 0 });
      // A number the backend did not answer with is not zero: an em dash says "unknown" where a 0 would be read as a
      // parse of the wrong field.
      const unknown = (v) => v === null || v === undefined;
      if (mode === 'overview') {
        // One line: the follower count, a size above the rest, then yesterday's traffic — reads, shares, the
        // follower gain. The stats groups are their own spans so a translation longer than the card can give them
        // up in order (see the layout pass below); baseline alignment keeps the sizes on one text baseline.
        const gained = unknown(d.newUsers) ? null : whole(d.newUsers);
        const shares = h('span', null, ' · ' + (I18n?.tc('Shares') ?? 'Shares') + ' '
          + (unknown(d.shares) ? '—' : whole(d.shares)));
        shares.dataset.shares = '1';
        // The console's own red dot: unread comments, shown only while there are some, and kept ahead of the
        // fallback's give-ups because it is the one group that asks for attention.
        const unread = (d.unreadComments ?? 0) > 0
          ? h('span', null, ' · ' + (I18n?.tc('Unread comments') ?? 'Unread comments') + ' ' + whole(d.unreadComments))
          : null;
        const gain = gained === null ? null
          : h('span', null, ' · ' + (I18n?.tc('Followers') ?? 'Followers') + ' +' + gained);
        // The number alone, kept apart from the words so the fallback can drop them without touching it.
        if (gain) gain.dataset.gain = '+' + gained;
        const stats = h('span', 'wx-stats',
          (I18n?.tc('Yesterday') ?? 'Yesterday') + ' · ' + (I18n?.tc('Reads') ?? 'Reads') + ' '
            + (unknown(d.reads) ? '—' : whole(d.reads)),
          ...(unread ? [unread] : []), shares, ...(gain ? [gain] : []));
        const top = h('div', 'wx-top',
          h('span', 'wx-top-num', d.followers > 0 ? whole(d.followers) : '—'),
          h('span', 'wx-top-cap', I18n?.tc('Followers') ?? 'Followers'),
          stats);
        if (stale) top.style.opacity = '.5';
        parts.push(top);
      }
      const list = h('div', 'wx-list');
      // "Pin the most-read article", on unless the widget's settings switch it off — reads are what the card is
      // scanned for. The hottest read then leads the list even when it is not the newest, and the rest keeps its
      // newest-first order behind it. Pinning happens before the limit cuts, so a hit that sits deep in the publish
      // list still surfaces; an article whose reads the console has not answered with (null, an article published
      // today) can never take the lead, and with no counts at all the order stays.
      const ranked = (d.articles || []).slice();
      if (pin) {
        // The lead is the highest-read article of the past week — reads age, so a month-old hit must not outrank
        // this week's work. Ties keep the newer one; an article without counts never takes the lead.
        const week = Date.now() - 7 * 86400e3;
        let best = -1;
        ranked.forEach((p, i) => {
          if ((p.at || 0) >= week && (p.read || 0) > 0 && (best < 0 || (p.read || 0) > (ranked[best].read || 0))) best = i;
        });
        if (best > 0) {
          ranked.unshift(ranked.splice(best, 1)[0]);
          ranked[0].pinned = true;
        }
      }
      const rows = ranked.slice(0, limit);
      for (const p of rows) {
        // Every row names its own kind in the title, 「文章」 or 「贴图」 — the console's item_show_type — because
        // a picture post's title reads exactly like an article's; the pinned one says so ahead of its kind.
        const kind = I18n?.tc(p.kind === 'image' ? 'Images' : 'Articles') ?? (p.kind === 'image' ? 'Images' : 'Articles');
        const tag = (p.pinned ? (I18n?.tc('Pinned') ?? 'Pinned') + ' · ' : '') + kind;
        const title = h('div', 'wx-row-title', '「' + tag + '」' + String(p.title || '').slice(0, 60));
        const meta = h('div', 'wx-row-meta');
        // The date always, the numbers only when the account's console reports them: a row of dashes on every row
        // would be a wall of "unknown" where one date is what the row can honestly say. The agent sends null for a
        // count no page answered with, and a real 0 where one did — a dash is unknown, a 0 is an answer.
        const day = p.at ? new Date(p.at).toLocaleDateString(LOCALE, { month: '2-digit', day: '2-digit' }) : '';
        const count = (v) => (v === null || v === undefined ? '—' : whole(v));
        meta.append(h('span', null, day));
        // Both share units the console answers with: times (share_pv) and, when the analysis list carried it, the
        // people count — the same pair the home strip prints for the whole account.
        const hasCounts = [p.read, p.like, p.recommend, p.share, p.shares, p.comments].some((v) => v !== null && v !== undefined);
        // An article published today has no counts anywhere — the console produces one day's figures from the day
        // after publication on, at noon — so the row says when the numbers arrive instead of looking broken.
        if (!hasCounts && p.at && new Date(p.at).toDateString() === new Date().toDateString())
          meta.append(h('span', 'wx-tomorrow', I18n?.tc('Data tomorrow') ?? 'Data tomorrow'));
        // The article's own unread comments and replies, from the comment threads (real-time, today's articles
        // included): the group goes right after the date, where the attention items survive the fallback.
        if (p.newComments > 0)
          meta.append(h('span', 'wx-new-comments', (I18n?.tc('Unread comments') ?? 'Unread comments') + ' ' + p.newComments));
        if (hasCounts) {
          meta.append(
            h('span', null, (I18n?.tc('Reads') ?? 'Reads') + ' ' + count(p.read)),
            h('span', null, (I18n?.tc('Likes') ?? 'Likes') + ' ' + count(p.like)),
            h('span', null, (I18n?.tc('Wow') ?? 'Wow') + ' ' + count(p.recommend)),
            h('span', null, (I18n?.tc('Shares') ?? 'Shares') + ' ' + count(p.share)),
            ...(p.shares === null || p.shares === undefined ? []
              : [h('span', null, (I18n?.tc('Sharers') ?? 'Sharers') + ' ' + count(p.shares))]),
            h('span', null, (I18n?.tc('Comments') ?? 'Comments') + ' ' + count(p.comments)));
        }
        // A tap on the row expands the quality metrics the meta line has no room for: the share of readers who
        // finished, the seconds a reader spent, and the follows the read brought in — whatever the detail page
        // answered with. Second tap folds it back.
        const bits = [];
        if (p.finishRate != null) bits.push((I18n?.tc('Finish rate') ?? 'Finish rate') + ' ' + Math.round(p.finishRate * 100) + '%');
        if (p.avgRead != null) bits.push((I18n?.tc('Avg read') ?? 'Avg read') + ' ' + whole(p.avgRead) + 's');
        if (p.follows != null) bits.push((I18n?.tc('After read') ?? 'After read') + ' ' + count(p.follows));
        const more = bits.length ? h('div', 'wx-row-more', bits.join(' · ')) : null;
        const row = h('div', 'wx-row', title, meta, ...(more ? [more] : []));
        if (more) {
          row.classList.add('wx-expandable');
          row.onclick = () => more.classList.toggle('open');
        }
        list.append(row);
      }
      if (!rows.length) list.append(h('div', 'empty', I18n?.tc('No articles yet') ?? 'No articles yet'));
      parts.push(list);
      body.replaceChildren(...parts);
      // The last row is often taller than what is left of the card: fade it out rather than cut it on the rounded edge.
      requestAnimationFrame(() => {
        list.classList.toggle('wx-fade', list.scrollHeight > list.clientHeight + 1);
        // The same give for the article rows: five counts are wider than a small card, and the groups give way from
        // the end (comments first, the date last) instead of being cut mid-number by the row's own overflow.
        for (const meta of list.querySelectorAll('.wx-row-meta')) {
          while (meta.children.length > 1 && meta.scrollWidth > meta.clientWidth + 1)
            meta.lastElementChild.remove();
        }
        // A translation longer than the card drops one size rather than clipping the follower gain at the end of
        // the top line — the stats span keeps the row's spare width, so its own overflow is the signal, and the
        // numbers give way in content (word, then shares) before the line clips them.
        const stats = body.querySelector('.wx-top .wx-stats');
        if (!stats || stats.scrollWidth <= stats.clientWidth + 1) return;
        stats.style.fontSize = '10px';
        if (stats.scrollWidth <= stats.clientWidth + 1) return;
        // Still too long: the word goes, the number stays — the cap next to the count already says Followers.
        const gain = stats.lastElementChild;
        if (gain?.dataset?.gain) gain.textContent = ' · ' + gain.dataset.gain;
        if (stats.scrollWidth <= stats.clientWidth + 1) return;
        // And as a last resort the shares go: reads are what the panel is for, the delta is what it warns about.
        stats.querySelector('[data-shares]')?.remove();
      });
      drawn = true;
    });
    return { update: load };
  },
};

W.image = {
  needs: ['tick'],
  create(box, { o }) {
    const url = String(o.url || '');
    const img = h('img', 'im-img');
    img.alt = '';
    img.style.objectFit = o.fit === 'contain' ? 'contain' : 'cover';
    box.append(img);
    if (o.caption) box.append(h('div', 'im-cap', o.caption));
    if (!/^https?:\/\//i.test(url)) { box.replaceChildren(h('div', 'empty', t('w.setImageUrl'))); return {}; }
    img.onerror = () => box.classList.add('err');
    img.onload = () => box.classList.remove('err');
    const mins = Number(o.minutes) || 0;
    // Fragments stay last: a timestamp after # never reaches the image server.
    const hash = url.indexOf('#'), address = hash < 0 ? url : url.slice(0, hash), fragment = hash < 0 ? '' : url.slice(hash);
    const load = every(mins > 0 ? mins * 60_000 : 1e12, () => { img.src = mins > 0 ? address + (address.includes('?') ? '&' : '?') + '_t=' + Date.now() + fragment : url; });
    return { update: load };
  },
};
