// Sound from the machine: a device picker plus an Opus player (WebCodecs AudioDecoder).
// The device is shared by everyone viewing the machine, like the quality setting.
window.RemoteAudio = (() => {
  const sel = document.getElementById('audiodev');
  let send = () => {};
  let ctx = null;
  let dec = null;
  let next = 0;
  let current = '';
  let broken = false;   // this browser can't decode it: stop retrying on every tap

  function setDevices(list, dev) {
    const want = dev === undefined ? current : dev;
    const opts = [el('option', { value: '' }, '🔇 Sound off')];
    for (const d of list || []) opts.push(el('option', { value: d }, '🔊 ' + d));
    if (want && !(list || []).includes(want)) opts.push(el('option', { value: want }, '🔊 ' + want));
    sel.replaceChildren(...opts);
    sel.hidden = !(list && list.length);
    current = want || '';
    sel.value = current;
  }

  function remoteSet(dev, by) {
    current = dev || '';
    sel.value = current;
    if (!ctx && current) toast(`${by} turned on sound from ${current}. Tap the screen to hear it.`, 5000);
    next = 0;
  }

  function start() {
    if (!('AudioDecoder' in window)) { toast("This browser can't play the sound (needs Chrome, Edge or a recent Safari)."); return false; }
    // iPhone: play even with the silent switch on (Safari 17+)
    if (navigator.audioSession) try { navigator.audioSession.type = 'playback'; } catch (_) {}
    if (!ctx) ctx = new AudioContext({ sampleRate: 48000, latencyHint: 'interactive' });
    ctx.resume();
    if (!dec || dec.state === 'closed') {
      const cfg = { codec: 'opus', sampleRate: 48000, numberOfChannels: 2 };
      dec = new AudioDecoder({ output: play, error: (e) => { dec = null; broken = true; toast("Sound stopped: this browser couldn't play it (" + e.message + ")."); } });
      AudioDecoder.isConfigSupported(cfg).then(r => { if (!r.supported) { broken = true; toast("This browser can't play the sound (no Opus). Try Chrome, or update the phone."); } }, () => {});
      dec.configure(cfg);
    }
    next = 0;
    return true;
  }

  function play(data) {
    const buf = ctx.createBuffer(data.numberOfChannels, data.numberOfFrames, data.sampleRate);
    for (let c = 0; c < data.numberOfChannels; c++) data.copyTo(buf.getChannelData(c), { planeIndex: c, format: 'f32-planar' });
    data.close();
    const now = ctx.currentTime;
    // keep ~120 ms of cushion; if we fell behind or drifted far ahead, start fresh rather than lag
    if (next < now || next > now + 0.5) next = now + 0.12;
    const src = ctx.createBufferSource();
    src.buffer = buf;
    src.connect(ctx.destination);
    src.start(next);
    next += buf.duration;
  }

  function packet(buf) {
    if (!ctx || !dec || dec.state !== 'configured' || !current) return;
    const u8 = new Uint8Array(buf);
    const ts = Number(new DataView(buf).getBigUint64(2));
    try { dec.decode(new EncodedAudioChunk({ type: 'key', timestamp: ts, data: u8.subarray(10) })); } catch (_) { dec = null; }
  }

  // sound already on (picked here before, or by someone else): browsers only start audio after a tap, so start on the first one
  const unlock = () => { if (current && !broken && (!ctx || ctx.state !== 'running' || !dec)) start(); };
  document.addEventListener('pointerdown', unlock, true);
  document.addEventListener('keydown', unlock, true);

  sel.addEventListener('change', () => {
    current = sel.value;
    if (current && !start()) { current = ''; sel.value = ''; }
    send({ type: 'audio', dev: current });
  });

  return { init: (fn) => { send = fn; }, setDevices, remoteSet, packet };
})();
