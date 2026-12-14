'use strict';
(() => {
  const grid = document.getElementById('grid');
  const summary = document.getElementById('summary');
  const q = document.getElementById('q');
  const hideOff = document.getElementById('hideOff');
  let me = { role: 'view' };
  let machines = [];

  hideOff.checked = localStorage.getItem('ssr.hideOff') === '1';
  hideOff.addEventListener('change', () => { localStorage.setItem('ssr.hideOff', hideOff.checked ? '1' : '0'); render(); });
  q.addEventListener('input', render);
  document.getElementById('logout').addEventListener('click', async () => {
    try { await api('/api/logout', { method: 'POST' }); } catch (_) {}
    location.href = '/login.html';
  });

  const ORDER = { live: 0, vmix: 1, idle: 2, offline: 3 };
  const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });

  function presetName(v) {
    if (!v || !v.running) return '';
    if (!v.api) return 'vMix open (turn on Web Controller for details)';
    return v.preset || 'vMix (unsaved preset)';
  }

  function diskInfo(st) {
    if (!st || !st.disks || !st.disks.length) return null;
    const d = st.disks.reduce((a, b) => (b.freeGB < a.freeGB ? b : a));
    const cls = d.freeGB < 15 ? 'bad' : d.freeGB < 50 ? 'warn' : '';
    return el('span', { class: cls }, `${d.drive} ${Math.round(d.freeGB)} GB free`);
  }

  function card(m) {
    const state = machineState(m);
    const st = m.status || {};
    const v = st.vmix;
    const pill = { live: 'LIVE', vmix: 'VMIX', idle: 'IDLE', offline: 'OFFLINE' }[state];
    const kids = [];
    kids.push(el('div', { class: 'row' },
      el('span', { class: 'name' }, m.name || m.id),
      el('span', { class: 'grow' }),
      el('span', { class: 'pill ' + state }, pill)));

    if (m.online) {
      const p = presetName(v);
      if (p) {
        kids.push(el('div', { class: 'preset', title: p }, p,
          v && v.api && v.active ? el('span', { class: 'muted' }, '  ▶ ' + v.active) : null));
      }
      if (v && v.running) {
        kids.push(el('div', { class: 'chips' }, liveChips(v).map(([label, on]) => el('span', { class: 'chip' + (on ? ' on' : '') }, label))));
      }
      if (v && v.api) {
        const meter = el('div', { class: 'meter', title: v.muted ? 'Master muted' : 'Master level' });
        for (const a of [v.meterL, v.meterR]) {
          const fill = el('div', { class: 'fill' });
          fill.style.width = (v.muted ? 0 : meterPct(a)) + '%';
          meter.append(el('div', { class: 'mbar' }, fill));
        }
        kids.push(meter);
      }
      const stats = el('div', { class: 'stats' });
      if (st.cpu !== undefined) stats.append(el('span', null, `CPU ${Math.round(st.cpu)}%`));
      if (st.mem !== undefined) stats.append(el('span', null, `RAM ${Math.round(st.mem)}%`));
      if (st.gpu) {
        const g = st.gpu;
        stats.append(el('span', { class: g.temp >= 87 ? 'bad' : g.temp >= 80 ? 'warn' : '' },
          `GPU ${g.util}%` + (g.temp ? ` ${g.temp}°C` : '')));
      }
      const d = diskInfo(st);
      if (d) stats.append(d);
      if (st.uptime) stats.append(el('span', null, 'up ' + fmtUptime(st.uptime)));
      if (!st.ffmpeg) stats.append(el('span', { class: 'bad' }, 'ffmpeg missing'));
      if (st.viewOnly) stats.append(el('span', { class: 'warn' }, 'view-only machine'));
      kids.push(stats);
    } else {
      const row = el('div', { class: 'row stats' }, el('span', null, 'Last seen ' + fmtAgo(m.lastSeen)), el('span', { class: 'grow' }));
      if (me.role === 'admin') {
        row.append(el('button', {
          class: 'forget ghost', title: 'Remove from the list (it comes back if the agent reconnects)',
          onclick: async (e) => {
            e.preventDefault(); e.stopPropagation();
            if (!confirm(`Remove ${m.name || m.id} from the list?`)) return;
            try { await api('/api/machines/' + encodeURIComponent(m.id), { method: 'DELETE' }); load(); } catch (ex) { toast(ex.message); }
          },
        }, 'Forget'));
      }
      kids.push(row);
    }
    if (m.viewers && m.viewers.length) {
      kids.push(el('div', { class: 'who' }, '👁 ' + m.viewers.map((x) => x.user + (x.control ? ' (controlling)' : '')).join(', ')));
    }
    const attrs = { class: 'card ' + state };
    if (m.online || (m.viewers && m.viewers.length)) attrs.href = 'view.html?id=' + encodeURIComponent(m.id);
    return el(attrs.href ? 'a' : 'div', attrs, kids);
  }

  function render() {
    const term = q.value.trim().toLowerCase();
    const list = machines
      .filter((m) => !(hideOff.checked && !m.online))
      .filter((m) => {
        if (!term) return true;
        const v = m.status && m.status.vmix;
        return [m.id, m.name, v && v.preset].filter(Boolean).join(' ').toLowerCase().includes(term);
      })
      .sort((a, b) => (ORDER[machineState(a)] - ORDER[machineState(b)]) || collator.compare(a.name || a.id, b.name || b.id));

    const online = machines.filter((m) => m.online).length;
    const live = machines.filter((m) => machineState(m) === 'live').length;
    const watched = machines.filter((m) => m.viewers && m.viewers.length).length;
    summary.replaceChildren(el('b', null, online), ` online · `, el('b', null, live), ` live` + (watched ? ` · ${watched} being viewed` : ''));

    grid.replaceChildren(...(list.length ? list.map(card) : [el('div', { class: 'empty' },
      machines.length ? 'No machines match.' : 'No machines yet. Install the agent on a show machine and it appears here.')]));
  }

  async function load() {
    try {
      const data = await api('/api/machines');
      machines = data.machines || [];
      render();
    } catch (ex) {
      if (ex.message !== 'signed out') summary.textContent = 'Server unreachable — retrying…';
    }
  }

  api('/api/me').then((m) => { me = m; render(); }).catch(() => {});
  load();
  setInterval(() => { if (!document.hidden) load(); }, 2000);
  document.addEventListener('visibilitychange', () => { if (!document.hidden) load(); });
})();
