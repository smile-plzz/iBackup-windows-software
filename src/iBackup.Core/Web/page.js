// Pairing, shared by the page that sends to the PC and the page that gets from it.
const iBackup = (() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const store = {
    get(k) { try { return localStorage.getItem(k); } catch { return null; } },
    set(k, v) { try { localStorage.setItem(k, v); } catch { /* Private browsing can block storage. */ } }
  };

  const query = new URLSearchParams(location.search);
  let key = query.get('k') || store.get('ibackup-key') || '';
  if (query.has('k')) history.replaceState(null, '', location.pathname);

  const headers = () => ({ 'X-iBackup-Key': key });

  // Calls ready when the PC accepts the key, or askForPin when the form with the PIN is needed.
  async function connect(ready, askForPin) {
    if (key) {
      try {
        const response = await fetch('/api/status', { headers: headers() });
        if (response.ok) { store.set('ibackup-key', key); ready(); return; }
      } catch { /* Ask for the PIN below. */ }
    }
    key = '';
    askForPin();
    $('pairForm').onsubmit = async event => {
      event.preventDefault();
      $('pairError').hidden = true;
      try {
        const response = await fetch('/api/pair', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ pin: $('pin').value.replace(/\s/g, '') })
        });
        const body = await response.json();
        if (!response.ok) throw new Error(body.error);
        key = body.key;
        await connect(ready, askForPin);
      } catch (error) {
        $('pairError').textContent = error.message || 'The PC did not answer.';
        $('pairError').hidden = false;
      }
    };
  }

  return { $, store, headers, connect };
})();
