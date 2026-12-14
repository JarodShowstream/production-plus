'use strict';
(() => {
  const f = document.getElementById('f');
  const err = document.getElementById('err');
  const btn = f.querySelector('button[type=submit]');
  const pinBox = document.getElementById('pinmode');
  const userBox = document.getElementById('usermode');
  const sw = document.getElementById('switch');
  let mode = 'pin';

  f.who.value = localStorage.getItem('ssr.name') || '';
  function setMode(m) {
    mode = m;
    pinBox.hidden = m !== 'pin';
    userBox.hidden = m === 'pin';
    (m === 'pin' ? f.pin : f.user).focus();
  }
  api('/api/authmode').then((am) => {
    if (!am.pin && am.users) setMode('user');
    if (am.pin && am.users) {
      sw.hidden = false;
      sw.addEventListener('click', () => {
        setMode(mode === 'pin' ? 'user' : 'pin');
        sw.textContent = mode === 'pin' ? 'Use a personal account instead' : 'Use the team PIN instead';
      });
    }
  }).catch(() => {});

  f.addEventListener('submit', async (e) => {
    e.preventDefault();
    err.hidden = true;
    btn.disabled = true;
    btn.textContent = 'Checking…';
    try {
      const body = mode === 'pin'
        ? { pin: f.pin.value.trim(), name: f.who.value.trim() }
        : { user: f.user.value.trim(), pass: f.pass.value, code: f.code.value.trim() };
      if (mode === 'pin') localStorage.setItem('ssr.name', body.name);
      await api('/api/login', { method: 'POST', body });
      const next = new URLSearchParams(location.search).get('next') || '/';
      location.href = next.startsWith('/') && !next.startsWith('//') ? next : '/';
    } catch (ex) {
      err.textContent = ex.message;
      err.hidden = false;
      f.pin.value = '';
      f.pass.value = '';
      f.code.value = '';
    } finally {
      btn.disabled = false;
      btn.textContent = 'Enter';
    }
  });
})();
