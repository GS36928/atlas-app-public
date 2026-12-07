// Atlas front end. Plain JavaScript, no framework.
// The browser never sees any API key: it only talks to our own /api/* endpoints.

const $ = id => document.getElementById(id);
const fmt = s => `${Math.floor(s / 60)}:${String(Math.floor(s % 60)).padStart(2, '0')}`;

const FRIENDLY = 'Something went wrong on our side - please try again';
const OFFLINE = "You're offline - check your connection and try again.";
const SAFE_ERRORS = new Set([
  'trial_used', 'trial_over', 'signup_required', 'no_agent', 'daily_limit', 'busy', 'paused',
  'under_18', 'bad_email', 'too_short', 'bad_name', 'build_limit', 'empty', 'too_big',
  'turn_in_progress', 'call_ended', 'not_configured', 'not_found', 'server_error'
]);
function safeMessage(data, fallback) {
  if (data && SAFE_ERRORS.has(data.error) && data.message) return data.message;
  return fallback || FRIENDLY;
}
function errText(err) {
  if (!navigator.onLine || (err && err.code === 'offline')) return OFFLINE;
  if (err && SAFE_ERRORS.has(err.code) && err.message) return err.message;
  return FRIENDLY;
}

async function api(path, options = {}) {
  const opts = { credentials: 'same-origin', ...options };
  const method = (opts.method || 'GET').toUpperCase();
  const timeoutMs = opts.timeoutMs || 25000;
  delete opts.timeoutMs;
  const attempts = method === 'GET' ? 3 : 1;
  let last = null;
  for (let i = 0; i < attempts; i++) {
    if (!navigator.onLine) throw Object.assign(new Error(OFFLINE), { code: 'offline' });
    const ctrl = new AbortController();
    const t = setTimeout(() => ctrl.abort(), timeoutMs);
    try {
      const res = await fetch(path, { ...opts, signal: ctrl.signal });
      clearTimeout(t);
      let data = null;
      try { data = await res.json(); } catch { /* not json */ }
      if (!res.ok) {
        const retryable = res.status === 429 || res.status >= 500;
        if (method === 'GET' && retryable && i < attempts - 1) {
          await new Promise(r => setTimeout(r, 400 * (i + 1)));
          continue;
        }
        throw Object.assign(new Error(safeMessage(data, FRIENDLY)), { code: data?.error, status: res.status });
      }
      return data;
    } catch (err) {
      clearTimeout(t);
      if (err && err.status) throw err;
      if (err && err.code === 'offline') throw err;
      const offline = !navigator.onLine;
      last = Object.assign(new Error(offline ? OFFLINE : FRIENDLY), { code: offline ? 'offline' : (err && err.name === 'AbortError' ? 'timeout' : 'network') });
      if (method === 'GET' && i < attempts - 1) {
        await new Promise(r => setTimeout(r, 400 * (i + 1)));
        continue;
      }
      throw last;
    }
  }
  throw last || Object.assign(new Error(FRIENDLY), { code: 'network' });
}
const postJson = (path, body) => api(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
function say(el, text, cls = '') { if (!el) return; el.textContent = text; el.className = 'msg ' + cls; }

// ---------- History API router (old #hashes redirect to these paths) ----------
// Builder, signup, and the call panel live on the home page so a first visit can finish in two steps.
const pathToPage = {
  '/': 'home',
  '/signup': 'signup',
  '/builder': 'builder',
  '/call': 'call',
  '/dashboard': 'dashboard',
  '/contact-sales': 'upgrade',
  '/privacy': 'privacy'
};
const hashToPath = {
  home: '/', signup: '/signup', builder: '/builder', call: '/call',
  dashboard: '/dashboard', upgrade: '/contact-sales', 'contact-sales': '/contact-sales',
  privacy: '/privacy'
};
const homeSections = new Set(['home', 'signup', 'builder', 'call']);
const pageTitles = {
  home: 'Atlas — AI phone receptionists for US businesses',
  signup: 'Get started · Atlas',
  builder: 'Builder · Atlas',
  call: 'Call · Atlas',
  dashboard: 'Dashboard · Atlas',
  upgrade: 'Contact Sales · Atlas',
  privacy: 'Privacy Policy · Atlas'
};
function currentPath() {
  const p = location.pathname.replace(/\/+$/, '');
  return p === '' ? '/' : p;
}
function go(path) {
  if (!path.startsWith('/')) path = '/' + path;
  if (currentPath() !== path || location.hash) history.pushState(null, '', path);
  route();
}
function route() {
  if (location.hash) {
    const key = location.hash.slice(1);
    if (hashToPath[key]) history.replaceState(null, '', hashToPath[key]);
  }
  const path = currentPath();
  const name = pathToPage[path] || 'home';
  const onHome = homeSections.has(name);
  $('home').classList.toggle('active', onHome);
  $('dashboard').classList.toggle('active', name === 'dashboard');
  $('upgrade').classList.toggle('active', name === 'upgrade');
  const privacy = $('privacy');
  if (privacy) privacy.classList.toggle('active', name === 'privacy');
  document.title = pageTitles[name] || pageTitles.home;
  document.querySelectorAll('nav a').forEach(a => {
    const href = new URL(a.href, location.origin).pathname.replace(/\/+$/, '') || '/';
    a.classList.toggle('active', href === path);
  });
  if (name === 'dashboard') loadDashboard();
  if (onHome) {
    loadBuilder();
    loadCallGate();
    refreshSignupState();
    const target = name !== 'home' ? $(name) : null;
    if (target) target.scrollIntoView({ behavior: 'smooth', block: 'start' });
    else window.scrollTo(0, 0);
  } else {
    window.scrollTo(0, 0);
  }
  const notice = $('site-notice');
  if (notice) {
    const flash = sessionStorage.getItem('atlas_flash');
    if (flash && onHome && name === 'home') {
      sessionStorage.removeItem('atlas_flash');
      notice.textContent = flash;
      notice.hidden = false;
    } else if (!flash) {
      notice.hidden = true;
    }
  }
}
window.addEventListener('popstate', route);
document.addEventListener('click', e => {
  const a = e.target.closest('a[href]');
  if (!a || e.defaultPrevented || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
  if (a.target && a.target !== '_self') return;
  const url = new URL(a.href, location.origin);
  if (url.origin !== location.origin) return;
  if (url.pathname.startsWith('/api')) return;
  if (/\.\w+$/.test(url.pathname)) return;
  e.preventDefault();
  go(url.pathname.replace(/\/+$/, '') || '/');
});

async function refreshSignupState() {
  const status = $('signup-status');
  if (!status) return;
  try {
    const me = await api('/api/me');
    const ready = me.signedUp && me.over18Confirmed;
    if (ready) {
      $('signup-form').hidden = true;
      status.hidden = false;
      status.textContent = me.email
        ? `You are confirmed as ${me.name ? me.name + ' (' + me.email + ')' : me.email}. You can begin a call.`
        : 'You are confirmed. You can begin a call.';
      document.querySelectorAll('.js-google-signin').forEach(btn => { btn.hidden = true; });
    } else {
      $('signup-form').hidden = false;
      if (me.signedUp && !me.over18Confirmed) {
        status.hidden = false;
        status.textContent = 'Please confirm you are 18 or older to finish signing in.';
        if (me.email) {
          $('email').value = me.email;
          $('email').readOnly = true;
        }
      } else {
        status.hidden = true;
        $('email').readOnly = false;
      }
      document.querySelectorAll('.js-google-signin').forEach(btn => { btn.hidden = false; });
    }
    syncGoogleButtons(window._googleAuthConfigured);
    const params = new URLSearchParams(location.search);
    if (params.get('error') === 'google')
      say($('signup-msg'), "Google sign-in didn't complete. You can try again or continue with your email.", 'bad');
    if (params.get('need18') === '1' && !(me.over18Confirmed))
      say($('signup-msg'), 'Please confirm you are 18 or older to finish signing in.');
  } catch { }
}

// ---------- signup (18+) ----------
$('signup-form').addEventListener('submit', async e => {
  e.preventDefault();
  const over18 = $('over18').checked;
  if (!over18) return say($('signup-msg'), 'You must confirm you are 18 or older.', 'bad');
  try {
    const afterGoogle = new URLSearchParams(location.search).get('need18') === '1' || $('email').readOnly;
    await postJson('/api/signup', { email: $('email').value, over18 });
    localStorage.setItem('atlas_email', $('email').value);
    say($('signup-msg'), afterGoogle ? 'You are in!' : 'You are in! You can begin a call.', 'ok');
    await refreshSignupState();
    loadCallGate();
    setTimeout(() => go(afterGoogle ? '/dashboard' : '/call'), 400);
  } catch (err) { say($('signup-msg'), errText(err), 'bad'); }
});

// ---------- builder ----------
function showAgent(a, notice) {
  $('agent-out').hidden = false;
  $('draft-note').hidden = !notice;
  $('draft-note').textContent = notice || '';
  $('a-name').textContent = a.name;
  $('a-greeting').textContent = a.greeting;
  $('a-instructions').textContent = a.instructions;
  fillList($('a-tools'), a.tools.map(t => `${t.name}: ${t.description}`));
  fillList($('a-guardrails'), a.guardrails);
}
function fillList(ul, items) {
  ul.replaceChildren(...items.map(t => Object.assign(document.createElement('li'), { textContent: t })));
}
async function loadBuilder() {
  try { const me = await api('/api/me'); if (me.agent) showAgent(me.agent, me.agent.offline ? 'This is a starting draft you can review. Add more detail and draft again if you want it tailored further.' : null); } catch { }
}
async function generateDescription() {
  const name = $('biz-name').value.trim();
  if (name.length < 2 || name.length > 80) {
    say($('build-msg'), 'Enter a business name (2 to 80 characters) first.', 'bad');
    return false;
  }
  $('describe-btn').disabled = true;
  say($('build-msg'), 'Writing a description...');
  try {
    const r = await postJson('/api/describe', { name, goal: $('biz-goal').value.trim() });
    $('desc').value = r.description;
    $('desc-note').hidden = false;
    say($('build-msg'), 'Description ready. Review it, then click Draft my agent.', 'ok');
    return true;
  } catch (err) {
    say($('build-msg'), errText(err), 'bad');
    return false;
  } finally {
    $('describe-btn').disabled = false;
  }
}
$('describe-btn').addEventListener('click', () => generateDescription());
$('build-btn').addEventListener('click', async () => {
  if (!$('desc').value.trim() && $('biz-name').value.trim()) {
    $('build-btn').disabled = true;
    await generateDescription();
    $('build-btn').disabled = false;
    return; // fill #desc and let them review; do not draft on this click
  }
  $('build-btn').disabled = true; say($('build-msg'), 'Drafting...');
  try {
    const r = await postJson('/api/build', { description: $('desc').value });
    showAgent(r.agent, r.notice);
    say($('build-msg'), 'Draft ready.', 'ok');
    loadCallGate();
    $('agent-out').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
  } catch (err) { say($('build-msg'), errText(err), 'bad'); $('build-btn').disabled = false; if ($('describe-btn')) $('describe-btn').disabled = false; }
  $('build-btn').disabled = false;
});

// ---------- call ----------
let callId = null, recorder = null, chunks = [], stream = null, maxTimer = null, busy = false, leftSeconds = 0;
// Hands-free: a small voice detector starts recording when you speak and sends the turn after a short pause.
let audioCtx = null, vadTimer = null, muted = false, loudMs = 0, quietMs = 0;
const VAD_LEVEL = 0.02, VAD_START_MS = 150, VAD_END_MS = 1100, VAD_TICK = 50;

function line(who, text) {
  const d = document.createElement('div');
  d.className = 'line ' + (who === 'You' ? 'you' : 'agent');
  const b = document.createElement('b'); b.textContent = who + ': ';
  d.append(b, document.createTextNode(text));
  $('transcript').append(d); $('transcript').scrollTop = 1e6;
}
function setUsage(u) {
  if (!u) return;
  leftSeconds = u.remainingSeconds;
  if ($('call-left')) $('call-left').textContent = fmt(leftSeconds);
}
function showBuyPlan(show) {
  const buy = $('call-buy'), controls = $('call-controls');
  if (buy) buy.hidden = !show;
  if (controls) controls.hidden = !!show;
}
function setCallUi(inCall) {
  $('start-call').disabled = inCall; $('talk').disabled = !inCall; $('end-call').disabled = !inCall;
  muted = false; $('talk').textContent = 'Mute';
}
async function loadCallGate() {
  const gate = $('call-gate'); if (gate) gate.hidden = true;
  try {
    const [st, me] = await Promise.all([api('/api/status'), api('/api/me')]);
    setUsage(me.usage);
    if (me.trialUsed || (me.usage && (me.usage.trialUsed || me.usage.remainingSeconds <= 0))) {
      showBuyPlan(true);
      if ($('start-call')) $('start-call').disabled = true;
      return;
    }
    showBuyPlan(false);
    let msg = null;
    if (!st.callsAvailable) msg = 'Calling isn\'t available right now. Please try again later.';
    else if (st.trialsPaused) msg = 'Free trials are paused for now.';
    else if (!me.signedUp || !me.over18Confirmed) msg = 'Start your free trial first (Get started on the home page).';
    else if (!me.agent) msg = 'Draft an agent in the Builder first.';
    if (msg) { gate.textContent = msg; gate.hidden = false; }
    $('start-call').disabled = !!msg || !!callId;
  } catch (err) { if (gate) { gate.textContent = errText(err); gate.hidden = false; } if ($('start-call')) $('start-call').disabled = false; }
}

function playBase64(b64, mime) {
  return new Promise(resolve => {
    const a = new Audio(`data:${mime};base64,${b64}`);
    a.onended = a.onerror = resolve;
    a.play().catch(resolve);   // if autoplay is blocked we just continue; the text is shown anyway
  });
}

$('start-call').addEventListener('click', async () => {
  say($('call-status'), 'Dialing...'); $('transcript').replaceChildren();
  $('start-call').disabled = true;
  try {
    stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true } });
  } catch { say($('call-status'), 'Microphone blocked. Allow it in the browser address bar and try again.', 'bad'); $('start-call').disabled = false; return; }
  try {
    const r = await postJson('/api/call/start', {});
    callId = r.callId; setUsage(r.usage); setCallUi(true);
    line(r.agentName, r.greeting);
    say($('call-status'), 'Connected.', 'ok');
    startVad();
    busy = true;
    await playBase64(r.audio, r.audioMime);
    busy = false;
    if (r.trialOver || (r.usage && r.usage.trialUsed)) {
      showBuyPlan(true);
      await endCall("You've used your 3 free minutes - buy a plan to keep going", true);
      return;
    }
    if (callId) say($('call-status'), 'Listening... just talk.', 'ok');
  } catch (err) {
    stopStream(); setCallUi(false); callId = null; busy = false;
    if (err.code === 'trial_used' || err.code === 'trial_over') { showBuyPlan(true); }
    else { say($('call-status'), errText(err), 'bad'); if ($('start-call')) $('start-call').disabled = false; }
  }
});

function stopStream() { stopVad(); stream?.getTracks().forEach(t => t.stop()); stream = null; }

function startVad() {
  stopVad();
  audioCtx = new (window.AudioContext || window.webkitAudioContext)();
  const analyser = audioCtx.createAnalyser(); analyser.fftSize = 1024;
  audioCtx.createMediaStreamSource(stream).connect(analyser);
  const buf = new Float32Array(analyser.fftSize);
  loudMs = 0; quietMs = 0;
  vadTimer = setInterval(() => {
    if (!callId) return;
    analyser.getFloatTimeDomainData(buf);
    let sum = 0; for (const v of buf) sum += v * v;
    const loud = Math.sqrt(sum / buf.length) > VAD_LEVEL;
    if (!recorder) {
      // don't listen while the agent is thinking/speaking (avoids hearing itself) or while muted
      if (busy || muted) { loudMs = 0; return; }
      loudMs = loud ? loudMs + VAD_TICK : 0;
      if (loudMs >= VAD_START_MS) { loudMs = 0; quietMs = 0; startRecording(); }
    } else {
      quietMs = loud ? 0 : quietMs + VAD_TICK;
      if (quietMs >= VAD_END_MS) { quietMs = 0; stopRecording(); }
    }
  }, VAD_TICK);
}
function stopVad() { clearInterval(vadTimer); vadTimer = null; audioCtx?.close().catch(() => {}); audioCtx = null; }

function startRecording() {
  if (!callId || busy || recorder) return;
  chunks = [];
  recorder = new MediaRecorder(stream);
  recorder.ondataavailable = e => e.data.size && chunks.push(e.data);
  recorder.onstop = sendTurn;
  recorder.start();
  say($('call-status'), 'Hearing you...', 'ok');
  maxTimer = setTimeout(stopRecording, 20000);   // never record more than 20 s per turn
}
function stopRecording() {
  clearTimeout(maxTimer);
  if (recorder && recorder.state === 'recording') recorder.stop();
  }

async function sendTurn() {
  const type = recorder.mimeType || 'audio/webm';
  recorder = null;
  const blob = new Blob(chunks, { type });
  if (blob.size < 1500) { say($('call-status'), 'Listening... just talk.', 'ok'); return; }   // a cough or click, ignore it
  busy = true; say($('call-status'), 'Thinking...');
  try {
    const r = await api(`/api/turn?callId=${callId}`, { method: 'POST', headers: { 'Content-Type': type }, body: blob });
    setUsage(r.usage);
    if (!r.heard) say($('call-status'), r.message);
    else {
      line('You', r.heard); line($('a-name').textContent || 'Agent', r.reply);
      say($('call-status'), 'Speaking...');
      await playBase64(r.audio, r.audioMime);
      say($('call-status'), 'Listening... just talk.', 'ok');
    }
    if (r.callbackRequested) showCallbackCard();
    if (r.trialOver) { await endCall("You've used your 3 free minutes - buy a plan to keep going"); if (r.usage && r.usage.trialUsed) showBuyPlan(true); return; }
  } catch (err) {
    say($('call-status'), errText(err), 'bad');
    if (err.code === 'trial_used' || err.code === 'trial_over') { showBuyPlan(true); await endCall(errText(err), true); return; }
    if (err.status === 410 || err.status === 402 || (err.status === 503 && err.code !== 'provider')) { await endCall(errText(err), true); return; }
    busy = false; if ($('start-call')) $('start-call').disabled = false;
  }
  busy = false;
}

async function endCall(msg, skipApi) {
  const id = callId; callId = null; busy = false;
  if (id && !skipApi) { try { const r = await api(`/api/call/end?callId=${id}`, { method: 'POST' }); setUsage(r.usage); } catch { } }
  stopStream(); setCallUi(false);
  say($('call-status'), msg || 'Call ended.');
  loadCallGate();
}

$('end-call').addEventListener('click', () => endCall('Call ended.'));
// The second button mutes / unmutes your microphone during the call.
$('talk').addEventListener('click', () => {
  if (!callId) return;
  muted = !muted;
  if (muted && recorder) { chunks = []; recorder.onstop = () => { recorder = null; }; recorder.stop(); clearTimeout(maxTimer); }
  $('talk').textContent = muted ? 'Unmute' : 'Mute';
  say($('call-status'), muted ? 'Muted.' : 'Listening... just talk.', muted ? '' : 'ok');
});
window.addEventListener('beforeunload', () => { if (callId) navigator.sendBeacon(`/api/call/end?callId=${callId}`); });

// ---------- dashboard ----------
async function loadDashboard() {
  try {
    const me = await api('/api/me');
    const cap = (me.usage && me.usage.capSeconds) || 180;
    const left = me.usage ? me.usage.remainingSeconds : cap;
    const used = me.usage ? me.usage.usedSeconds : 0;
    const over = me.trialUsed || (me.usage && me.usage.trialUsed) || left <= 0;
    $('d-used').textContent = fmt(used);
    $('d-left').textContent = fmt(left);
    $('d-calls').textContent = '3:00';
    $('d-plan').textContent = me.upgraded ? 'Business' : (over ? 'Trial used' : 'Free trial');
    $('d-agent').textContent = me.agent ? me.agent.name : 'none yet';
    const bar = $('d-usage-bar');
    if (bar) bar.style.width = Math.min(100, cap ? (used / cap) * 100 : 0) + '%';
    const label = $('d-usage-label');
    if (label) label.textContent = over
      ? "You've used your 3 free minutes - buy a plan to keep going."
      : `${fmt(left)} left of your free 3 minutes. Use them in one call or several.`;
    const signed = $('d-signed-in');
    if (signed) {
      signed.hidden = !me.signedUp;
      if (me.signedUp) $('d-auth-who').textContent = me.name ? `${me.name} (${me.email})` : (me.email || 'your account');
    }
    await loadCallbacks();
  } catch { }
}

async function loadCallbacks() {
  const list = $('d-callbacks');
  const empty = $('d-callbacks-empty');
  if (!list || !empty) return;
  try {
    const r = await api('/api/callbacks');
    const items = r.callbacks || [];
    list.replaceChildren();
    empty.hidden = items.length > 0;
    for (const c of items) {
      const li = document.createElement('li');
      const when = c.createdUtc ? new Date(c.createdUtc).toLocaleString() : '';
      const bits = [c.name, c.phone, c.email].filter(Boolean).join(' · ');
      li.innerHTML = ''; // text only below
      const top = document.createElement('div');
      top.textContent = bits;
      const meta = document.createElement('div');
      meta.className = 'meta';
      meta.textContent = when;
      li.append(top, meta);
      list.append(li);
    }
  } catch { empty.hidden = false; }
}

function showCallbackCard() {
  $('callback-card').hidden = false;
  $('callback-form').hidden = false;
  $('cb-thanks').hidden = true;
  say($('cb-msg'), '');
}
$('callback-link').addEventListener('click', showCallbackCard);
$('callback-form').addEventListener('submit', async e => {
  e.preventDefault();
  $('cb-submit').disabled = true;
  try {
    await postJson('/api/callback', {
      name: $('cb-name').value,
      phone: $('cb-phone').value,
      email: $('cb-email').value
    });
    $('callback-form').hidden = true;
    $('cb-thanks').hidden = false;
  } catch (err) { say($('cb-msg'), errText(err), 'bad'); }
  $('cb-submit').disabled = false;
});

// ---------- contact sales (no payment; confirmation only) ----------
$('contact-form').addEventListener('submit', async e => {
  e.preventDefault();
  $('upgrade-btn').disabled = true;
  try {
    await postJson('/api/contact', {
      name: $('contact-name').value,
      business: $('contact-business').value,
      email: $('contact-email').value,
      phone: $('contact-phone').value,
      message: $('contact-message').value
    });
    $('contact-form').hidden = true;
    $('contact-thanks').hidden = false;
  } catch (err) { say($('upgrade-msg'), errText(err), 'bad'); }
  $('upgrade-btn').disabled = false;
});

// ---------- Google sign-in ----------
// Real OAuth is at /login/google. If that is ever swapped, change only this constant.
const GOOGLE_SIGNIN_URL = '/login/google';
window._googleAuthConfigured = false;

function syncGoogleButtons(configured) {
  const ok = configured === true;
  window._googleAuthConfigured = ok;
  document.querySelectorAll('.js-google-signin').forEach(btn => {
    btn.disabled = !ok;
    if (ok) btn.removeAttribute('title');
    else btn.setAttribute('title', 'Google sign-in unavailable');
  });
  const note = $('google-unavailable');
  if (note) note.hidden = ok;
}

async function loadGoogleAvailability() {
  try {
    const st = await api('/api/status');
    syncGoogleButtons(!!st.googleAuth);
  } catch {
    syncGoogleButtons(false);
  }
}

function startGoogleSignIn(e) {
  e && e.preventDefault();
  if (!window._googleAuthConfigured) return;
  location.href = GOOGLE_SIGNIN_URL;
}
document.querySelectorAll('.js-google-signin').forEach(btn => {
  btn.addEventListener('click', startGoogleSignIn);
});
$('d-signout').addEventListener('click', async e => {
  e.preventDefault();
  try {
    await postJson('/api/signout', {});
    sessionStorage.setItem('atlas_flash', "You've been signed out.");
    go('/');
  } catch (err) { /* already signed out */ }
});
loadGoogleAvailability();


route();
