'use strict';
(() => {
  const MID = new URLSearchParams(location.search).get('id') || '';
  const $ = (id) => document.getElementById(id);
  const stage = $('stage');
  const cv = $('cv');
  const msgEl = $('msg');
  const kb = $('kb');
  const ctx = cv.getContext('2d', { alpha: false, desynchronized: true });

  // ---------------- state ----------------
  let ws = null;
  let closing = false;
  let retryT = null;
  let info = null;
  let status = null;
  let stream = null;
  let monitors = [];
  let me = { user: '', role: 'admin' };
  let control = false;
  let viewersList = [];
  let quality = localStorage.getItem('ssr.quality') || (isTouch ? 'med' : 'high');
  const monKey = 'ssr.mon.' + MID;

  function setMsg(t) { msgEl.replaceChildren(el('span', null, t)); msgEl.hidden = false; }
  function clearMsg() { msgEl.hidden = true; }

  // ---------------- websocket ----------------
  function connect() {
    clearTimeout(retryT);
    const url = (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/ws/view?id=' + encodeURIComponent(MID);
    ws = new WebSocket(url);
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => {
      setMsg('Waiting for video…');
      const pref = localStorage.getItem(monKey);
      send({ type: 'start', monitor: pref === null ? -1 : Number(pref), quality, join: true });
      if (control) send({ type: 'control', on: true });
    };
    ws.onmessage = (ev) => {
      if (typeof ev.data === 'string') {
        let m;
        try { m = JSON.parse(ev.data); } catch (_) { return; }
        onText(m);
      } else if (new Uint8Array(ev.data, 0, 1)[0] === 2) {
        RemoteAudio.packet(ev.data);
      } else {
        onVideo(ev.data);
      }
    };
    ws.onclose = () => {
      ws = null;
      resetDecoder();
      if (closing) return;
      setMsg('Connection lost. Reconnecting…');
      api('/api/me').catch(() => {}); // bounces to the sign-in page if the session ended
      retryT = setTimeout(connect, 2000);
    };
  }

  function send(obj) {
    if (ws && ws.readyState === 1) ws.send(JSON.stringify(obj));
  }
  RemoteAudio.init(send);

  function onText(m) {
    switch (m.type) {
      case 'info':
        info = m;
        me = { user: m.user, role: m.role };
        status = m.status || null;
        stream = m.stream || null;
        monitors = (status && status.monitors) || (m.hello && m.hello.monitors) || [];
        $('mname').textContent = m.name || m.id;
        RemoteAudio.setDevices(m.hello && m.hello.audio, m.audio || '');
        document.title = (m.name || m.id) + ' · Remote+';
        if (!m.online) setMsg('This machine is offline. Waiting for it to come back…');
        renderAll();
        break;
      case 'hello':
        if (info) { info.hello = m.hello; info.name = m.name; $('mname').textContent = m.name || info.id; }
        if (m.hello && m.hello.monitors) monitors = m.hello.monitors;
        RemoteAudio.setDevices(m.hello && m.hello.audio);
        renderAll();
        break;
      case 'status':
        status = m.status;
        if (status && status.monitors) monitors = status.monitors;
        renderAll();
        break;
      case 'stream':
        stream = m.stream;
        onStream();
        break;
      case 'switch':
        waitKey = true;
        setMsg(`${m.by} switched to ${m.monitor < 0 ? 'the main display' : 'display ' + (m.monitor + 1)} (${m.quality})…`);
        break;
      case 'audio':
        RemoteAudio.remoteSet(m.dev, m.by);
        break;
      case 'viewers':
        viewersList = m.list || [];
        renderViewers();
        break;
      case 'agent':
        if (info) info.online = m.online;
        if (m.online) setMsg('Machine is back online. Starting video…');
        else { status = null; setMsg('Machine went offline. Waiting for it to come back…'); }
        renderAll();
        break;
      case 'control':
        control = !!m.on;
        renderControl();
        break;
      case 'pong':
        if (typeof m.t === 'number') stats.rtt = performance.now() - m.t;
        break;
      case 'error':
        toast(m.error || 'Error');
        break;
    }
  }

  function onStream() {
    if (!stream) return;
    if (stream.state === 'starting') setMsg('Starting capture…');
    else if (stream.state === 'error') setMsg('Capture problem: ' + (stream.error || 'unknown') + ' Retrying…');
    else if (stream.state === 'stopped') setMsg('Capture stopped.');
    if (stream.quality) quality = stream.quality;
    renderMonitors();
    renderQuality();
    renderStats();
  }

  // ---------------- video ----------------
  let decoder = null;
  let cfgKey = '';
  let waitKey = true;
  let lastFrameAt = 0;
  const stats = { frames: 0, bytes: 0, fps: 0, kbps: 0, rtt: null, skipped: 0, w: 0, h: 0 };

  function resetDecoder() {
    if (decoder && decoder.state !== 'closed') {
      try { decoder.close(); } catch (_) {}
    }
    decoder = null;
    cfgKey = '';
    waitKey = true;
  }

  // Annex-B byte stream -> list of NAL unit views.
  function splitNals(u8) {
    const out = [];
    const n = u8.length;
    let i = 0;
    let start = -1;
    while (i + 2 < n) {
      if (u8[i] === 0 && u8[i + 1] === 0 && u8[i + 2] === 1) {
        if (start >= 0) {
          let end = i;
          while (end > start && u8[end - 1] === 0) end--;
          if (end > start) out.push(u8.subarray(start, end));
        }
        i += 3;
        start = i;
      } else {
        i++;
      }
    }
    if (start >= 0 && start < n) out.push(u8.subarray(start, n));
    return out;
  }

  const hex2 = (b) => b.toString(16).padStart(2, '0');
  function bytesKey(a) {
    let s = '';
    for (let i = 0; i < a.length; i++) s += hex2(a[i]);
    return s;
  }

  // AVCDecoderConfigurationRecord from one SPS and one PPS.
  function buildAvcC(sps, pps) {
    const b = new Uint8Array(11 + sps.length + pps.length);
    b[0] = 1; b[1] = sps[1]; b[2] = sps[2]; b[3] = sps[3];
    b[4] = 0xff; // 4-byte NAL lengths
    b[5] = 0xe1; // one SPS
    b[6] = sps.length >> 8; b[7] = sps.length & 0xff;
    b.set(sps, 8);
    let o = 8 + sps.length;
    b[o++] = 1; // one PPS
    b[o++] = pps.length >> 8; b[o++] = pps.length & 0xff;
    b.set(pps, o);
    return b;
  }

  // NAL list -> length-prefixed (AVCC) access unit, without SPS/PPS/AUD.
  function toAvcc(nals) {
    let len = 0;
    for (const n of nals) {
      const t = n[0] & 31;
      if (t !== 7 && t !== 8 && t !== 9) len += 4 + n.length;
    }
    const out = new Uint8Array(len);
    const dv = new DataView(out.buffer);
    let o = 0;
    for (const n of nals) {
      const t = n[0] & 31;
      if (t === 7 || t === 8 || t === 9) continue;
      dv.setUint32(o, n.length);
      out.set(n, o + 4);
      o += 4 + n.length;
    }
    return out;
  }

  function configure(sps, pps, key) {
    if (!('VideoDecoder' in window)) {
      setMsg(window.isSecureContext
        ? 'This browser can\'t decode the video. Use Chrome, Edge, Safari 16.4+ or Firefox 130+.'
        : 'Video needs HTTPS. Open this site through its https:// address.');
      return false;
    }
    if (!decoder || decoder.state === 'closed') {
      decoder = new VideoDecoder({
        output: onFrame,
        error: (e) => { console.warn('decoder error', e); resetDecoder(); },
      });
    }
    const codec = 'avc1.' + hex2(sps[1]) + hex2(sps[2]) + hex2(sps[3]);
    try {
      decoder.configure({ codec, description: buildAvcC(sps, pps), optimizeForLatency: true });
      cfgKey = key;
      return true;
    } catch (e) {
      setMsg('Video decoder setup failed: ' + e.message);
      resetDecoder();
      return false;
    }
  }

  function onVideo(buf) {
    const u8 = new Uint8Array(buf);
    if (u8.length < 11 || u8[0] !== 1) return;
    const key = (u8[1] & 1) === 1;
    stats.bytes += u8.length;
    if (!key && waitKey) return;
    const ts = Number(new DataView(buf).getBigUint64(2));
    const nals = splitNals(u8.subarray(10));
    if (key) {
      let sps = null;
      let pps = null;
      for (const n of nals) {
        const t = n[0] & 31;
        if (t === 7 && !sps) sps = n;
        else if (t === 8 && !pps) pps = n;
      }
      if (sps && pps) {
        const k = bytesKey(sps) + '/' + bytesKey(pps);
        if (k !== cfgKey || !decoder || decoder.state !== 'configured') {
          if (!configure(sps, pps, k)) return;
        }
      }
      if (!decoder || decoder.state !== 'configured') return;
      waitKey = false;
    }
    if (!decoder || decoder.state !== 'configured') return;
    if (!key && decoder.decodeQueueSize > 6) { // decoder falling behind: skip to next keyframe
      waitKey = true;
      stats.skipped++;
      return;
    }
    try {
      decoder.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: ts, data: toAvcc(nals) }));
    } catch (e) {
      console.warn(e);
      resetDecoder();
    }
  }

  function onFrame(frame) {
    const w = frame.displayWidth;
    const h = frame.displayHeight;
    if (cv.width !== w || cv.height !== h) {
      cv.width = w;
      cv.height = h;
      layout();
    }
    ctx.drawImage(frame, 0, 0, w, h);
    frame.close();
    stats.frames++;
    stats.w = w;
    stats.h = h;
    lastFrameAt = performance.now();
    if (!msgEl.hidden) clearMsg();
  }

  // ---------------- layout & zoom ----------------
  const zoom = { s: 1, x: 0, y: 0 };

  function layout() {
    const sw = stage.clientWidth;
    const sh = stage.clientHeight;
    const vw = cv.width || 1280;
    const vh = cv.height || 720;
    const s = Math.min(sw / vw, sh / vh);
    const w = Math.max(1, Math.floor(vw * s));
    const h = Math.max(1, Math.floor(vh * s));
    cv.style.width = w + 'px';
    cv.style.height = h + 'px';
    cv.style.left = Math.floor((sw - w) / 2) + 'px';
    cv.style.top = Math.floor((sh - h) / 2) + 'px';
    clampZoom();
    applyZoom();
  }

  function clampZoom() {
    if (zoom.s <= 1.001) { zoom.s = 1; zoom.x = 0; zoom.y = 0; return; }
    const sw = stage.clientWidth;
    const sh = stage.clientHeight;
    const left0 = parseFloat(cv.style.left) || 0;
    const top0 = parseFloat(cv.style.top) || 0;
    const cw = cv.clientWidth * zoom.s;
    const ch = cv.clientHeight * zoom.s;
    let L = left0 + zoom.x;
    let T = top0 + zoom.y;
    L = cw <= sw ? (sw - cw) / 2 : Math.min(0, Math.max(sw - cw, L));
    T = ch <= sh ? (sh - ch) / 2 : Math.min(0, Math.max(sh - ch, T));
    zoom.x = L - left0;
    zoom.y = T - top0;
  }

  function applyZoom() {
    cv.style.transform = zoom.s === 1 ? '' : `translate(${zoom.x}px, ${zoom.y}px) scale(${zoom.s})`;
    $('zoomreset').hidden = zoom.s <= 1.001;
  }

  function resetZoom() {
    zoom.s = 1; zoom.x = 0; zoom.y = 0;
    applyZoom();
  }

  // ---------------- input ----------------
  const r5 = (v) => Math.round(v * 1e5) / 1e5;
  let pending = [];
  let flushScheduled = false;
  const keysDown = new Set();
  const buttonsDown = new Set();
  const mods = new Set();

  function norm(cx, cy) {
    const r = cv.getBoundingClientRect();
    return {
      x: Math.min(1, Math.max(0, (cx - r.left) / r.width)),
      y: Math.min(1, Math.max(0, (cy - r.top) / r.height)),
    };
  }

  function push(ev) { pending.push(ev); }

  function qmove(p) {
    const ev = { t: 'mm', x: r5(p.x), y: r5(p.y) };
    const last = pending[pending.length - 1];
    if (last && last.t === 'mm') pending[pending.length - 1] = ev;
    else pending.push(ev);
    if (!flushScheduled) {
      flushScheduled = true;
      requestAnimationFrame(flush);
    }
  }

  function flush() {
    flushScheduled = false;
    if (!pending.length) return;
    if (control) send({ type: 'input', e: pending });
    pending = [];
  }

  function releaseAll() {
    for (const c of keysDown) push({ t: 'ku', c });
    keysDown.clear();
    for (const b of buttonsDown) push({ t: 'mu', b });
    buttonsDown.clear();
    push({ t: 'rs' });
    flush();
  }

  // Mouse (desktop)
  cv.addEventListener('mousemove', (e) => { if (control) qmove(norm(e.clientX, e.clientY)); });
  cv.addEventListener('mousedown', (e) => {
    if (!control || e.button > 2) return;
    e.preventDefault();
    cv.focus({ preventScroll: true });
    qmove(norm(e.clientX, e.clientY));
    buttonsDown.add(e.button);
    push({ t: 'md', b: e.button });
    flush();
  });
  window.addEventListener('mouseup', (e) => {
    if (!buttonsDown.has(e.button)) return;
    buttonsDown.delete(e.button);
    if (!control) return;
    push({ t: 'mu', b: e.button });
    flush();
  });
  cv.addEventListener('contextmenu', (e) => e.preventDefault());

  let wheelAcc = 0;
  cv.addEventListener('wheel', (e) => {
    if (!control) return;
    e.preventDefault();
    let dy = e.deltaY;
    if (e.deltaMode === 1) dy *= 40;
    else if (e.deltaMode === 2) dy *= 800;
    wheelAcc += dy;
    let notches = 0;
    while (Math.abs(wheelAcc) >= 100) {
      const dir = wheelAcc > 0 ? 1 : -1;
      notches -= dir; // browser +deltaY = scroll down = Windows negative wheel
      wheelAcc -= 100 * dir;
    }
    if (notches) {
      qmove(norm(e.clientX, e.clientY));
      push({ t: 'wh', d: notches * 120 });
      flush();
    }
  }, { passive: false });

  // Keyboard
  const KEY_TO_CODE = {
    Enter: 'Enter', Backspace: 'Backspace', Tab: 'Tab', Escape: 'Escape', Delete: 'Delete',
    ArrowUp: 'ArrowUp', ArrowDown: 'ArrowDown', ArrowLeft: 'ArrowLeft', ArrowRight: 'ArrowRight',
    Home: 'Home', End: 'End', PageUp: 'PageUp', PageDown: 'PageDown',
  };
  function codeOf(e) {
    if (e.code && e.code !== 'Unidentified') return e.code;
    return KEY_TO_CODE[e.key] || '';
  }

  window.addEventListener('keydown', (e) => {
    if (!control) return;
    const t = e.target;
    if (t && (t.tagName === 'SELECT' || (t.tagName === 'INPUT' && t !== kb))) return;
    const code = codeOf(e);
    if (!code) return;
    // Printable characters typed on the phone keyboard arrive through the input diff below.
    if (t === kb && e.key && e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey) return;
    e.preventDefault();
    keysDown.add(code);
    push({ t: 'kd', c: code, k: e.key && e.key.length <= 16 ? e.key : '' });
    flush();
  }, true);

  window.addEventListener('keyup', (e) => {
    const code = codeOf(e);
    if (!code || !keysDown.has(code)) return;
    e.preventDefault();
    keysDown.delete(code);
    if (!control) return;
    push({ t: 'ku', c: code });
    flush();
  }, true);

  window.addEventListener('blur', () => { if (control) releaseAll(); });
  document.addEventListener('visibilitychange', () => { if (document.hidden && control) releaseAll(); });

  // Phone keyboard: a hidden input; we diff its value to find typed text and deletions.
  const KB_BASE = ' ';
  let kbPrev = KB_BASE;
  let composing = false;
  function kbReset() { kb.value = KB_BASE; kbPrev = KB_BASE; }
  kb.addEventListener('compositionstart', () => { composing = true; });
  kb.addEventListener('compositionend', () => { composing = false; });
  kb.addEventListener('input', () => {
    const cur = kb.value;
    if (control) {
      let i = 0;
      while (i < cur.length && i < kbPrev.length && cur[i] === kbPrev[i]) i++;
      const deleted = kbPrev.length - i;
      const inserted = cur.slice(i);
      for (let k = 0; k < deleted; k++) combo('Backspace');
      if (inserted) sendText(inserted);
    }
    kbPrev = cur;
    if (!composing && (cur.length === 0 || cur.length > 40)) kbReset();
  });
  $('kbd').addEventListener('click', () => {
    kbReset();
    kb.focus();
  });

  function charToCode(ch) {
    const up = ch.toUpperCase();
    if (up >= 'A' && up <= 'Z' && up.length === 1) return 'Key' + up;
    if (ch >= '0' && ch <= '9') return 'Digit' + ch;
    return ({ ' ': 'Space', '.': 'Period', ',': 'Comma', '/': 'Slash', '-': 'Minus', '=': 'Equal', ';': 'Semicolon',
      "'": 'Quote', '[': 'BracketLeft', ']': 'BracketRight', '\\': 'Backslash', '`': 'Backquote' })[ch] || '';
  }

  function sendText(s) {
    if (!control || !s) return;
    if (mods.size && s.length === 1) {
      const code = charToCode(s);
      if (code) { combo(code); return; }
    }
    push({ t: 'tx', s });
    flush();
    clearMods();
  }

  function combo(code) {
    const held = [...mods];
    for (const m of held) push({ t: 'kd', c: m });
    push({ t: 'kd', c: code });
    push({ t: 'ku', c: code });
    for (const m of held.reverse()) push({ t: 'ku', c: m });
    flush();
    clearMods();
  }

  function clearMods() {
    mods.clear();
    document.querySelectorAll('.keypanel .mod').forEach((b) => b.classList.remove('on'));
  }

  $('keypanel').addEventListener('click', (e) => {
    const b = e.target.closest('button');
    if (!b) return;
    e.preventDefault();
    if (!control) { toast('Tap "View only" to take control first.'); return; }
    if (b.dataset.mod) {
      if (mods.has(b.dataset.mod)) mods.delete(b.dataset.mod);
      else mods.add(b.dataset.mod);
      b.classList.toggle('on', mods.has(b.dataset.mod));
    } else if (b.dataset.release) {
      clearMods();
      releaseAll();
    } else if (b.dataset.code) {
      combo(b.dataset.code);
    }
  });

  // Touch: tap = click, long-press = right-click, drag = left-drag,
  // two fingers = pinch-zoom/pan (or scroll when not zoomed).
  let tState = null;
  const dist = (a, b) => Math.hypot(a.clientX - b.clientX, a.clientY - b.clientY);
  const mid = (a, b) => ({ x: (a.clientX + b.clientX) / 2, y: (a.clientY + b.clientY) / 2 });

  function canvasOrigin() {
    const r = stage.getBoundingClientRect();
    return { x: r.left + (parseFloat(cv.style.left) || 0), y: r.top + (parseFloat(cv.style.top) || 0) };
  }

  function click(p, button) {
    qmove(p);
    push({ t: 'md', b: button });
    push({ t: 'mu', b: button });
    flush();
  }

  stage.addEventListener('touchstart', (e) => {
    e.preventDefault();
    const ts = e.touches;
    if (ts.length === 1 && !tState) {
      const t = ts[0];
      tState = { mode: 'one', x0: t.clientX, y0: t.clientY, x: t.clientX, y: t.clientY, moved: false, dragging: false, long: false };
      tState.timer = setTimeout(() => {
        if (tState && tState.mode === 'one' && !tState.moved && control) {
          tState.long = true;
          click(norm(tState.x0, tState.y0), 2);
          if (navigator.vibrate) navigator.vibrate(15);
        }
      }, 550);
    } else if (ts.length >= 2) {
      if (tState && tState.mode === 'one') {
        clearTimeout(tState.timer);
        if (tState.dragging && control) {
          buttonsDown.delete(0);
          push({ t: 'mu', b: 0 });
          flush();
        }
      }
      const m = mid(ts[0], ts[1]);
      tState = { mode: 'two', d0: dist(ts[0], ts[1]), m0: m, last: m, z0: { ...zoom }, kind: '', acc: 0 };
    }
  }, { passive: false });

  stage.addEventListener('touchmove', (e) => {
    e.preventDefault();
    if (!tState) return;
    const ts = e.touches;
    if (tState.mode === 'one' && ts.length === 1) {
      const t = ts[0];
      tState.x = t.clientX;
      tState.y = t.clientY;
      if (!tState.moved && Math.hypot(t.clientX - tState.x0, t.clientY - tState.y0) > 10) {
        tState.moved = true;
        clearTimeout(tState.timer);
      }
      if (tState.moved && control && !tState.long) {
        if (!tState.dragging) {
          tState.dragging = true;
          qmove(norm(tState.x0, tState.y0));
          buttonsDown.add(0);
          push({ t: 'md', b: 0 });
          flush();
        }
        qmove(norm(t.clientX, t.clientY));
      }
    } else if (tState.mode === 'two' && ts.length >= 2) {
      const d = dist(ts[0], ts[1]);
      const m = mid(ts[0], ts[1]);
      const ratio = d / (tState.d0 || 1);
      if (!tState.kind) {
        if (Math.abs(ratio - 1) > 0.12) tState.kind = 'zoom';
        else if (Math.hypot(m.x - tState.m0.x, m.y - tState.m0.y) > 12) tState.kind = zoom.s > 1.001 ? 'zoom' : 'scroll';
      }
      if (tState.kind === 'zoom') {
        const o = canvasOrigin();
        const s = Math.min(6, Math.max(1, tState.z0.s * ratio));
        const px = (tState.m0.x - o.x - tState.z0.x) / tState.z0.s;
        const py = (tState.m0.y - o.y - tState.z0.y) / tState.z0.s;
        zoom.s = s;
        zoom.x = m.x - o.x - px * s;
        zoom.y = m.y - o.y - py * s;
        clampZoom();
        applyZoom();
      } else if (tState.kind === 'scroll' && control) {
        tState.acc += m.y - tState.last.y;
        let notches = 0;
        while (Math.abs(tState.acc) >= 30) {
          const dir = tState.acc > 0 ? 1 : -1;
          notches += dir; // finger down = content down = wheel up (+)
          tState.acc -= 30 * dir;
        }
        if (notches) {
          qmove(norm(tState.m0.x, tState.m0.y));
          push({ t: 'wh', d: notches * 120 });
          flush();
        }
      }
      tState.last = m;
    }
  }, { passive: false });

  function touchEnd(e) {
    e.preventDefault();
    if (!tState) return;
    if (tState.mode === 'one') {
      clearTimeout(tState.timer);
      if (control && !tState.long) {
        if (tState.dragging) {
          qmove(norm(tState.x, tState.y));
          buttonsDown.delete(0);
          push({ t: 'mu', b: 0 });
          flush();
        } else if (!tState.moved) {
          click(norm(tState.x0, tState.y0), 0);
        }
      }
    }
    if (e.touches.length === 0) tState = null;
  }
  stage.addEventListener('touchend', touchEnd, { passive: false });
  stage.addEventListener('touchcancel', touchEnd, { passive: false });

  // ---------------- controls ----------------
  $('ctl').addEventListener('click', () => {
    if (me.role === 'view') { toast('Your account is view-only.'); return; }
    if (!control) {
      const v = status && status.vmix;
      if (vmixLive(v)) {
        const what = liveChips(v).filter((c) => c[1]).map((c) => c[0]).join(', ');
        if (!confirm(`This machine is LIVE (${what}). Take control?`)) return;
      }
    } else {
      releaseAll();
    }
    control = !control;
    renderControl();
    send({ type: 'control', on: control });
  });

  $('quality').addEventListener('change', (e) => {
    quality = e.target.value;
    localStorage.setItem('ssr.quality', quality);
    const mon = stream && typeof stream.monitor === 'number' ? stream.monitor : -1;
    send({ type: 'start', monitor: mon, quality, join: false });
  });

  $('keysbtn').addEventListener('click', () => {
    const p = $('keypanel');
    p.hidden = !p.hidden;
    requestAnimationFrame(layout);
  });
  $('zoomreset').addEventListener('click', resetZoom);
  $('infobtn').addEventListener('click', () => { $('statsbox').hidden = !$('statsbox').hidden; renderStats(); });

  const fsBtn = $('fs');
  if (!document.documentElement.requestFullscreen) fsBtn.hidden = true;
  fsBtn.addEventListener('click', () => {
    if (document.fullscreenElement) document.exitFullscreen();
    else document.documentElement.requestFullscreen().catch(() => {});
  });

  // ---------------- rendering ----------------
  function renderAll() {
    renderTitle();
    renderMonitors();
    renderQuality();
    renderLive();
    renderControl();
    renderStats();
  }

  function renderTitle() {
    const online = info ? info.online !== false : false;
    const state = machineState({ online, status });
    const pill = $('mstate');
    pill.className = 'pill ' + state;
    pill.textContent = { live: 'LIVE', vmix: 'VMIX', idle: 'IDLE', offline: 'OFFLINE' }[state];
  }

  function renderMonitors() {
    const box = $('mons');
    const cur = stream && typeof stream.monitor === 'number' ? stream.monitor : -1;
    box.replaceChildren(...monitors.map((m) => {
      const b = el('button', {
        class: 'btn' + (m.index === cur ? ' on' : ''),
        title: `Display ${m.index + 1}: ${m.w}×${m.h}${m.primary ? ' (main)' : ''}${m.gpu ? ' on ' + m.gpu : ''}`,
      }, String(m.index + 1) + (m.primary ? '★' : ''));
      b.addEventListener('click', () => {
        localStorage.setItem(monKey, String(m.index));
        resetZoom();
        send({ type: 'start', monitor: m.index, quality, join: false });
      });
      return b;
    }));
    box.hidden = monitors.length < 2;
  }

  function renderQuality() { $('quality').value = quality; }

  function renderLive() {
    const v = status && status.vmix;
    const b = $('live');
    const live = vmixLive(v);
    b.hidden = !live;
    if (live) {
      b.textContent = 'ON AIR · ' + liveChips(v).filter((c) => c[1]).map((c) => c[0]).join(' · ') + (v.preset ? ' · ' + v.preset : '');
    }
    requestAnimationFrame(layout);
  }

  function renderControl() {
    const b = $('ctl');
    b.textContent = control ? 'Controlling' : 'View only';
    b.classList.toggle('on', control);
    stage.classList.toggle('control', control);
    $('kbd').hidden = !control || !isTouch;
    $('keysbtn').hidden = !control;
    if (!control) {
      $('keypanel').hidden = true;
      kb.blur();
    }
    if (me.role === 'view') b.title = 'View-only account';
  }

  function renderViewers() {
    const box = $('viewers');
    const others = viewersList.filter((v) => v.id !== (info && info.you));
    box.hidden = viewersList.length === 0;
    box.replaceChildren('👁 ', ...viewersList.map((v, i) => [
      i ? ', ' : '',
      el('b', null, v.id === (info && info.you) ? 'you' : v.user),
      v.control ? el('span', { class: 'c' }, ' (controlling)') : '',
    ]).flat());
    if (!others.length && !control) box.hidden = true;
  }

  function renderStats() {
    const box = $('statsbox');
    if (box.hidden) return;
    const s = stream || {};
    const st = status || {};
    const lines = [
      `${stats.fps.toFixed(0)} fps  ${Math.round(stats.kbps).toLocaleString()} kb/s  rtt ${stats.rtt == null ? '–' : Math.round(stats.rtt) + ' ms'}`,
      `${stats.w}×${stats.h}  ${s.encoder || '?'}  ${s.capture || '?'}`,
      `cpu ${st.cpu !== undefined ? Math.round(st.cpu) + '%' : '–'}  gpu ${st.gpu ? st.gpu.util + '% ' + (st.gpu.temp || '') + '°C' : '–'}`,
      `skipped ${stats.skipped}  uplink drops ${st.drops || 0}`,
    ];
    box.textContent = lines.join('\n');
  }

  // ---------------- timers & startup ----------------
  let tick = 0;
  let t0 = performance.now();
  setInterval(() => {
    const now = performance.now();
    const dt = (now - t0) / 1000;
    t0 = now;
    stats.fps = stats.frames / dt;
    stats.kbps = (stats.bytes * 8) / dt / 1000;
    stats.frames = 0;
    stats.bytes = 0;
    renderStats();
    if (++tick % 2 === 0) send({ type: 'ping', t: performance.now() });
    if (lastFrameAt && now - lastFrameAt > 6000 && msgEl.hidden && info && info.online) setMsg('Video stalled. Waiting for frames…');
  }, 1000);

  let wakeLock = null;
  async function keepAwake() {
    try { if ('wakeLock' in navigator && !document.hidden) wakeLock = await navigator.wakeLock.request('screen'); } catch (_) {}
  }
  document.addEventListener('visibilitychange', () => { if (!document.hidden) keepAwake(); });
  window.addEventListener('pagehide', () => { closing = true; if (control) releaseAll(); if (ws) ws.close(); });

  if (!MID) { setMsg('No machine selected.'); return; }
  cv.width = 1280;
  cv.height = 720;
  ctx.fillStyle = '#000';
  ctx.fillRect(0, 0, cv.width, cv.height);
  new ResizeObserver(layout).observe(stage);
  layout();
  renderQuality();
  renderControl();
  keepAwake();
  connect();
})();
