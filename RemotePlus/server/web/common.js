'use strict';
/* Shared helpers for the dashboard and viewer. */

const isTouch = matchMedia('(pointer: coarse)').matches;

// el('div', {class: 'x', onclick: fn}, 'text', child, ...) — builds DOM without innerHTML.
function el(tag, attrs, ...kids) {
  const n = document.createElement(tag);
  if (attrs) {
    for (const [k, v] of Object.entries(attrs)) {
      if (v === undefined || v === null || v === false) continue;
      if (k === 'class') n.className = v;
      else if (k.startsWith('on')) n.addEventListener(k.slice(2), v);
      else if (k === 'text') n.textContent = v;
      else n.setAttribute(k, v === true ? '' : v);
    }
  }
  for (const k of kids.flat()) {
    if (k === undefined || k === null || k === false) continue;
    n.append(k instanceof Node ? k : document.createTextNode(String(k)));
  }
  return n;
}

async function api(path, opts = {}) {
  const r = await fetch(path, {
    credentials: 'same-origin',
    headers: opts.body ? { 'Content-Type': 'application/json' } : {},
    ...opts,
    body: opts.body ? JSON.stringify(opts.body) : undefined,
  });
  if (r.status === 401 && !path.endsWith('/login')) {
    location.href = '/login.html?next=' + encodeURIComponent(location.pathname + location.search);
    throw new Error('signed out');
  }
  let data = null;
  try { data = await r.json(); } catch (_) {}
  if (!r.ok) throw new Error((data && data.error) || r.statusText);
  return data;
}

function fmtAgo(iso) {
  const s = Math.max(0, (Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 90) return 'just now';
  if (s < 3600) return Math.round(s / 60) + ' min ago';
  if (s < 86400 * 2) return Math.round(s / 3600) + ' h ago';
  return Math.round(s / 86400) + ' days ago';
}

function fmtUptime(sec) {
  if (!sec) return '';
  const d = Math.floor(sec / 86400), h = Math.floor((sec % 86400) / 3600), m = Math.floor((sec % 3600) / 60);
  return d ? `${d}d ${h}h` : h ? `${h}h ${m}m` : `${m}m`;
}

// Amplitude (0..1) -> bar width % on a -60..0 dBFS scale.
function meterPct(a) {
  if (!a || a <= 0) return 0;
  const db = 20 * Math.log10(a);
  return Math.max(0, Math.min(100, ((db + 60) / 60) * 100));
}

function vmixLive(v) {
  return !!(v && (v.streaming || v.recording || v.external || v.fullscreen || v.multicorder));
}

function machineState(m) {
  if (!m.online) return 'offline';
  const v = m.status && m.status.vmix;
  if (vmixLive(v)) return 'live';
  if (v && v.running) return 'vmix';
  return 'idle';
}

function liveChips(v) {
  return [
    ['STREAM', v && v.streaming], ['REC', v && v.recording], ['EXT', v && v.external],
    ['FULLSCREEN', v && v.fullscreen], ['MULTICORDER', v && v.multicorder],
  ];
}

let toastT = null;
function toast(text, ms = 3000) {
  let t = document.querySelector('.toast');
  if (!t) { t = el('div', { class: 'toast' }); document.body.append(t); }
  t.textContent = text;
  t.hidden = false;
  clearTimeout(toastT);
  toastT = setTimeout(() => { t.hidden = true; }, ms);
}
