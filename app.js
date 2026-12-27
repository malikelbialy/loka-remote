const NTFY = 'https://ntfy.sh';
const $ = (id) => document.getElementById(id);
const text = new TextEncoder(), untext = new TextDecoder();
const settings = {
  get: (k, other) => { try { return localStorage.getItem('lr-' + k) ?? other; } catch { return other; } },
  set: (k, v) => { try { localStorage.setItem('lr-' + k, v); } catch { /* تصفح خاص */ } },
};

if (window.top !== window.self) { document.body.replaceChildren(); throw new Error('framed'); }

// ---------- المفتاح: متخزن كـ CryptoKey ما يتقريش تاني، حتى من الصفحة نفسها ----------

const store = (mode, run) => new Promise((done, fail) => {
  const open = indexedDB.open('loka-remote', 1);
  open.onupgradeneeded = () => open.result.createObjectStore('keys');
  open.onerror = () => fail(open.error);
  open.onsuccess = () => {
    const work = open.result.transaction('keys', mode), ask = run(work.objectStore('keys'));
    work.oncomplete = () => { open.result.close(); done(ask.result); };
    work.onerror = () => fail(work.error);
  };
});
const importKey = (code) => crypto.subtle.importKey('raw', text.encode(code), 'HKDF', false, ['deriveKey', 'deriveBits']);
const hkdf = (salt, info) => ({ name: 'HKDF', hash: 'SHA-256', salt, info: text.encode(info) });
const aes = (key, salt, info, use) => crypto.subtle.deriveKey(hkdf(salt, info), key, { name: 'AES-GCM', length: 256 }, false, [use]);
const EMPTY = new Uint8Array();
const bytes = (b64) => Uint8Array.from(atob(b64), (c) => c.charCodeAt(0));
const cleanCode = (raw) => raw.split('#').pop().toUpperCase().replace(/[^A-Z0-9]/g, '').replaceAll('0', 'O').replaceAll('1', 'I').replaceAll('8', 'B');

let key = null;

// ---------- عنوان اللابتوب ----------

async function findLaptop() {
  const topic = 'lr' + [...new Uint8Array(await crypto.subtle.deriveBits(hkdf(EMPTY, 'topic'), key, 128))].map((b) => b.toString(16).padStart(2, '0')).join('');
  const reply = await fetch(`${NTFY}/${topic}/json?poll=1&since=12h`, { cache: 'no-store', signal: AbortSignal.timeout(12000) });
  if (!reply.ok) throw new Error('ntfy ' + reply.status);
  const opener = await aes(key, EMPTY, 'address', 'decrypt');
  let best = null;
  for (const line of (await reply.text()).split('\n')) {
    try {
      const { event, message } = JSON.parse(line);
      if (event !== 'message') continue;
      const box = bytes(message);
      const found = JSON.parse(untext.decode(await crypto.subtle.decrypt({ name: 'AES-GCM', iv: box.slice(0, 12) }, opener, box.slice(12))));
      if (/^https:\/\/[a-z0-9-]+\.trycloudflare\.com$/.test(found.url) && (!best || found.ts >= best.ts)) best = found;
    } catch { /* رسالة مش بتاعتنا */ }
  }
  return best;
}

// ---------- الاتصال ----------

let link = null, attempt = 0, wanted = false, turningOff = false;

class Link {
  constructor(url, on) {
    this.on = on;
    this.sent = this.got = 0;
    this.outbox = this.inbox = Promise.resolve();
    this.ws = new WebSocket(url.replace('https:', 'wss:') + '/ws');
    this.ws.binaryType = 'arraybuffer';
    this.timer = setTimeout(() => this.ws.close(), 15000);
    this.ws.onmessage = (e) => { this.inbox = this.inbox.then(() => this.receive(e.data)).catch((error) => { console.error(error); this.ws.close(); }); };
    this.ws.onclose = (e) => { clearTimeout(this.timer); clearInterval(this.beat); on.close(e.code, this.ready); };
  }
  iv(n) { const v = new DataView(new ArrayBuffer(12)); v.setBigUint64(4, BigInt(n)); return new Uint8Array(v.buffer); }
  async receive(data) {
    if (typeof data === 'string') {
      if (this.opener) return;
      const theirs = bytes(JSON.parse(data).salt), ours = crypto.getRandomValues(new Uint8Array(32));
      const salt = new Uint8Array([...theirs, ...ours]);
      [this.sealer, this.opener] = await Promise.all([aes(key, salt, 'c2s', 'encrypt'), aes(key, salt, 's2c', 'decrypt')]);
      this.ws.send(JSON.stringify({ salt: btoa(String.fromCharCode(...ours)) }));
      this.send({ t: 'hello' });
      return;
    }
    const plain = await crypto.subtle.decrypt({ name: 'AES-GCM', iv: this.iv(this.got++) }, this.opener, data);
    if (new Uint8Array(plain, 0, 1)[0] === 1) return this.on.frame(plain);
    const message = JSON.parse(untext.decode(new Uint8Array(plain, 1)));
    if (message.t === 'ready') {
      this.ready = true;
      clearTimeout(this.timer);
      this.beat = setInterval(() => {
        if (performance.now() - this.heard > 25000) this.ws.close();
        this.send({ t: 'ping', at: Math.round(performance.now()) });
      }, 8000);
    }
    this.heard = performance.now();
    this.on.message(message);
  }
  send(message) {
    this.outbox = this.outbox.then(async () => {
      if (this.ws.readyState !== 1) return;
      const n = this.sent++;
      this.ws.send(await crypto.subtle.encrypt({ name: 'AES-GCM', iv: this.iv(n) }, this.sealer, text.encode(JSON.stringify(message))));
    }).catch(console.error);
  }
}
const send = (message) => link?.ready && link.send(message);

const show = (name) => { for (const id of ['pair', 'wait', 'live']) $(id).hidden = id !== name; };
function waiting(title, detail, stopped = false) {
  document.querySelectorAll('dialog[open]').forEach((d) => d.close());
  $('wait-title').textContent = title;
  $('wait-text').textContent = detail;
  $('retry').hidden = !stopped;
  $('retry').textContent = 'Try again';
  $('checks').hidden = true;
  $('wait').dataset.state = stopped ? 'trouble' : 'search';
  show('wait');
}
const ago = (seconds) => {
  const minutes = Math.max(1, Math.round(seconds / 60)), many = minutes > 90;
  return new Intl.RelativeTimeFormat('en').format(-(many ? Math.round(minutes / 60) : minutes), many ? 'hour' : 'minute');
};

async function connect() {
  const mine = ++attempt;
  wanted = true;
  link?.ws.close();
  link = null;
  waiting('Finding your laptop', 'Your screen shows up in a few seconds.');
  for (let round = 0; mine === attempt; round++) {
    let found = null, offline = false;
    try { found = await findLaptop(); } catch { offline = true; }
    if (mine !== attempt) return;
    if (found && await openLink(found.url, mine)) return;
    if (mine !== attempt) return;
    if (round >= 6) {
      if (offline) waiting('Your phone is offline', 'Turn on Wi-Fi or mobile data, then try again.', true);
      else {
        waiting("Your laptop isn't answering", (found ? `Last seen ${ago(Date.now() / 1000 - found.ts)}. ` : 'No laptop is using this code. ') + 'Check that:', true);
        $('checks').hidden = false;
      }
      return;
    }
    await new Promise((r) => setTimeout(r, Math.min(1500 + round * 1000, 5000)));
  }
}

const openLink = (url, mine) => new Promise((done) => {
  const next = new Link(url, {
    message: (m) => {
      if (mine !== attempt) return;
      if (m.t === 'ready') { link = next; live(m); done(true); }
      receive(m);
    },
    frame: (data) => mine === attempt && drawFrame(data),
    close: (code, wasReady) => {
      done(false);
      if (!wasReady || mine !== attempt) return;
      link = null;
      if (turningOff) return laptopOff();
      if (code === 4002) return waiting('Another phone took over', 'Only one phone can control the laptop at a time.', true);
      if (code === 4003) return waiting('Disconnected from the laptop', 'Someone at the laptop ended this session.', true);
      if (!document.hidden) connect();
    },
  });
});

function laptopOff() {
  attempt++;
  turningOff = false;
  waiting('Your laptop is off', 'To use it again, press its power button and sign in to Windows. Then connect from here.', true);
  $('wait').dataset.state = 'off';
  $('retry').textContent = 'Connect';
}

document.addEventListener('visibilitychange', () => {
  if (!wanted || !key) return;
  if (document.hidden) send({ t: 'pause', on: true });
  else if (link?.ready && link.ws.readyState === 1 && performance.now() - link.heard < 12000) send({ t: 'pause', on: false });
  else if ($('retry').hidden) connect();
});

// ---------- الصورة ----------

const canvas = $('screen'), ctx = canvas.getContext('2d', { alpha: false }), stage = $('stage');
const view = { zoom: 1, x: 0, y: 0, fit: 1 }, pointer = { x: 0.5, y: 0.5 };
let monitors = 1, frames = 0, received = 0, delay = 0;

async function drawFrame(data) {
  const v = new DataView(data), seq = v.getUint32(1), w = v.getUint16(5), h = v.getUint16(7), pieces = [];
  let at = 10;
  for (let i = v.getUint8(9); i > 0; i--) {
    const [x, y] = [v.getUint16(at), v.getUint16(at + 2)], size = v.getUint32(at + 8);
    pieces.push(createImageBitmap(new Blob([new Uint8Array(data, at + 12, size)], { type: 'image/jpeg' })).then((image) => ({ image, x, y })));
    at += 12 + size;
  }
  const ready = await Promise.all(pieces);
  if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; layout(); }
  for (const { image, x, y } of ready) { ctx.drawImage(image, x, y); image.close(); }
  frames++;
  received += data.byteLength;
  link?.send({ t: 'ack', seq });
}

function layout() {
  const { clientWidth: W, clientHeight: H } = stage;
  if (!W || !H) return;
  view.fit = Math.min(W / canvas.width, H / canvas.height);
  const scale = view.fit * view.zoom, w = canvas.width * scale, h = canvas.height * scale;
  view.x = w <= W ? (W - w) / 2 : Math.min(0, Math.max(W - w, view.x));
  view.y = h <= H ? (H - h) / 2 : Math.min(0, Math.max(H - h, view.y));
  canvas.style.transform = `translate(${view.x}px, ${view.y}px) scale(${scale})`;
  $('pointer').style.transform = `translate(${view.x + pointer.x * w}px, ${view.y + pointer.y * h}px)`;
}
const spot = (px, py) => {
  const scale = view.fit * view.zoom, clamp = (n) => Math.min(1, Math.max(0, n));
  return { x: clamp((px - view.x) / (canvas.width * scale)), y: clamp((py - view.y) / (canvas.height * scale)) };
};
function zoomAt(px, py, zoom) {
  const next = Math.min(6, Math.max(1, zoom)), ratio = next / view.zoom;
  view.x = px - (px - view.x) * ratio;
  view.y = py - (py - view.y) * ratio;
  view.zoom = next;
}
function followPointer() {                       // وانت مكبر، الصورة تمشي ورا الماوس
  const scale = view.fit * view.zoom, W = stage.clientWidth, H = stage.clientHeight, edge = 60;
  const x = view.x + pointer.x * canvas.width * scale, y = view.y + pointer.y * canvas.height * scale;
  if (x < edge) view.x += edge - x; else if (x > W - edge) view.x -= x - (W - edge);
  if (y < edge) view.y += edge - y; else if (y > H - edge) view.y -= y - (H - edge);
}
new ResizeObserver(layout).observe(stage);
const fitViewport = () => { document.documentElement.style.setProperty('--view', visualViewport.height + 'px'); scrollTo(0, 0); };
visualViewport.addEventListener('resize', fitViewport);
fitViewport();

// ---------- اللمس ----------

let mode = settings.get('hand', 'touch'), rightNext = false;
const fingers = new Map();
let gesture = null, lastTap = { at: 0, x: 0, y: 0 }, moveQueued = false;

function moveTo(p) {
  Object.assign(pointer, p);
  layout();
  if (moveQueued) return;
  moveQueued = true;
  setTimeout(() => { moveQueued = false; sendMove(); }, 30);
}
const sendMove = () => send({ t: 'move', x: +pointer.x.toFixed(5), y: +pointer.y.toFixed(5) });
const button = (b, d) => send({ t: 'button', b, d });
function click(b = rightNext ? 2 : 0) {
  sendMove();
  button(b, true);
  button(b, false);
  setRight(false);
}
function setRight(on) { rightNext = on; $('b-right').setAttribute('aria-pressed', on); }
const wheel = (dx, dy) => {
  gesture.wx += dx; gesture.wy += dy;
  const x = Math.trunc(gesture.wx), y = Math.trunc(gesture.wy);
  if (Math.abs(x) + Math.abs(y) < 12) return;
  gesture.wx -= x; gesture.wy -= y;
  send({ t: 'wheel', dx: x, dy: y });
};
const local = (e) => { const r = stage.getBoundingClientRect(); return { x: e.clientX - r.left, y: e.clientY - r.top }; };
const pair = () => {
  const [a, b] = [...fingers.values()];
  return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2, gap: Math.hypot(a.x - b.x, a.y - b.y) };
};

stage.addEventListener('pointerdown', (e) => {
  e.preventDefault();
  stage.setPointerCapture(e.pointerId);
  const p = local(e);
  fingers.set(e.pointerId, p);
  if (e.pointerType === 'mouse' && e.button === 2) { moveTo(spot(p.x, p.y)); return click(2); }
  if (fingers.size === 1) {
    gesture = { kind: 'tap', start: p, last: p, at: performance.now(), wx: 0, wy: 0 };
    gesture.hold = setTimeout(() => {            // ضغطة مطولة: امسك واسحب، ولو سيبت من غير سحب يبقى كليك يمين
      if (gesture?.kind !== 'tap') return;
      gesture.kind = 'held';
      if (mode === 'touch') moveTo(spot(p.x, p.y));
      const at = mode === 'touch' ? p : { x: view.x + pointer.x * canvas.width * view.fit * view.zoom, y: view.y + pointer.y * canvas.height * view.fit * view.zoom };
      $('press-ring').style.transform = `translate(${at.x}px, ${at.y}px)`;
      $('press-ring').classList.add('on');
      navigator.vibrate?.(15);
    }, 450);
  } else if (fingers.size === 2) {
    clearTimeout(gesture?.hold);
    if (gesture?.kind === 'drag') button(0, false);
    $('press-ring').classList.remove('on');
    const two = pair();
    gesture = { kind: 'two', start: two, last: two, at: performance.now(), wx: 0, wy: 0 };
  }
});

stage.addEventListener('pointermove', (e) => {
  if (!fingers.has(e.pointerId) || !gesture) return;
  const p = local(e);
  fingers.set(e.pointerId, p);
  if (fingers.size >= 2) {
    const now = pair(), { start, last } = gesture;
    if (gesture.kind === 'two') {
      if (Math.abs(now.gap - start.gap) > 24) gesture.kind = 'pinch';
      else if (Math.hypot(now.x - start.x, now.y - start.y) > 10) gesture.kind = mode === 'touch' && view.zoom > 1 ? 'pinch' : 'scroll';
    }
    if (gesture.kind === 'pinch') {
      view.x += now.x - last.x;
      view.y += now.y - last.y;
      zoomAt(now.x, now.y, view.zoom * now.gap / Math.max(last.gap, 1));
      layout();
    } else if (gesture.kind === 'scroll') wheel(-(now.x - last.x) * 4, (now.y - last.y) * 4);
    gesture.last = now;
    return;
  }
  if (gesture.kind === 'done') return;
  const dx = p.x - gesture.last.x, dy = p.y - gesture.last.y;
  const far = Math.hypot(p.x - gesture.start.x, p.y - gesture.start.y) > 9;
  if (gesture.kind === 'tap' && far) {
    clearTimeout(gesture.hold);
    gesture.kind = mode === 'touch' ? 'swipe' : 'steer';
    if (mode === 'touch') { moveTo(spot(gesture.start.x, gesture.start.y)); sendMove(); }
  } else if (gesture.kind === 'held' && far) {
    sendMove();
    button(0, true);
    gesture.kind = 'drag';
    $('press-ring').classList.remove('on');
  }
  if (gesture.kind === 'swipe') wheel(-dx * 4, dy * 4);
  if (gesture.kind === 'steer' || (gesture.kind === 'drag' && mode !== 'touch')) {
    const scale = view.fit * view.zoom, speed = 1.1 + Math.min(Math.hypot(dx, dy) / 12, 1.6);
    const clamp = (n) => Math.min(1, Math.max(0, n));
    moveTo({ x: clamp(pointer.x + dx * speed / (canvas.width * scale)), y: clamp(pointer.y + dy * speed / (canvas.height * scale)) });
    followPointer();
    layout();
  } else if (gesture.kind === 'drag') moveTo(spot(p.x, p.y));
  gesture.last = p;
});

function lift(e) {
  if (!fingers.delete(e.pointerId) || !gesture) return;
  clearTimeout(gesture.hold);
  $('press-ring').classList.remove('on');
  const { kind, start, at } = gesture, cancelled = e.type === 'pointercancel';
  if (kind === 'drag') { sendMove(); button(0, false); }
  else if (kind === 'held' && !cancelled) click(2);
  else if (kind === 'two' && !cancelled && performance.now() - at < 350) {
    if (mode === 'touch') moveTo(spot(start.x, start.y));
    click(2);
  } else if (kind === 'tap' && !cancelled) {
    if (mode === 'touch') {
      // الضغطة التانية السريعة تنزل على نفس النقطة عشان ويندوز يحسبها دبل كليك
      const again = performance.now() - lastTap.at < 400 && Math.hypot(start.x - lastTap.x, start.y - lastTap.y) < 28;
      const p = again ? lastTap : start;
      moveTo(spot(p.x, p.y));
      lastTap = { at: performance.now(), x: p.x, y: p.y };
    }
    click();
  }
  gesture = fingers.size ? { ...gesture, kind: 'done' } : null;
}
stage.addEventListener('pointerup', lift);
stage.addEventListener('pointercancel', lift);
stage.addEventListener('contextmenu', (e) => e.preventDefault());
stage.addEventListener('wheel', (e) => { e.preventDefault(); send({ t: 'wheel', dx: Math.round(e.deltaX), dy: Math.round(-e.deltaY) }); }, { passive: false });
document.addEventListener('gesturestart', (e) => e.preventDefault());

// ---------- الكتابة ----------

const type = $('type'), GUARD = '\u200b';         // حرف مخفي عشان زرار المسح يشتغل والخانة فاضية
let typed = GUARD;
const mods = new Set();
const setMods = () => document.querySelectorAll('[data-mod]').forEach((b) => b.setAttribute('aria-pressed', mods.has(b.dataset.mod)));
const resetType = () => { type.value = typed = GUARD; type.setSelectionRange(1, 1); };
const press = (k, n = 1) => { send({ t: 'key', k, n, mods: [...mods] }); mods.clear(); setMods(); };

type.addEventListener('input', () => {
  const now = type.value;
  // بنقارن بالحروف الكاملة عشان الإيموجي يتمسح مرة واحدة
  const a = Array.from(typed), b = Array.from(now);
  let same = 0;
  while (same < a.length && same < b.length && a[same] === b[same]) same++;
  const gone = a.length - same, added = b.slice(same).join('').replaceAll(GUARD, '');
  typed = now;
  if (gone) send({ t: 'key', k: 'Backspace', n: gone, mods: [] });
  if (added) {
    if (mods.size && /^[a-z0-9]$/i.test(added)) press(added.toLowerCase());
    else send({ t: 'text', s: added });
  }
  if (!now || /\n/.test(now)) resetType();
});
type.addEventListener('focus', () => { if (!type.value) resetType(); });
type.addEventListener('keydown', (e) => {
  const named = { Escape: 'Escape', Tab: 'Tab', ArrowLeft: 'Left', ArrowRight: 'Right', ArrowUp: 'Up', ArrowDown: 'Down' }[e.key];
  if (named) { e.preventDefault(); press(named); }
});
$('enter').onclick = () => { press('Enter'); resetType(); type.focus(); };
$('keys').addEventListener('pointerdown', (e) => { if (e.pointerType !== 'mouse') return; e.preventDefault(); });
$('keys').addEventListener('mousedown', (e) => e.preventDefault());   // الكيبورد ما يقفلش
$('keys').onclick = (e) => {
  const { key: k, mod } = e.target.dataset;
  if (mod) { mods.has(mod) ? mods.delete(mod) : mods.add(mod); setMods(); }
  if (k) press(k);
};
$('enter').addEventListener('mousedown', (e) => e.preventDefault());
$('b-keys').onclick = $('typing-done').onclick = () => {
  const open = $('typing').hidden;
  $('typing').hidden = !open;
  $('live').classList.toggle('is-typing', open);
  $('b-keys').setAttribute('aria-expanded', open);
  if (open) { resetType(); type.focus(); } else type.blur();
};
type.addEventListener('blur', () => setTimeout(() => {
  if (document.activeElement === type || $('typing').hidden || !matchMedia('(pointer: coarse)').matches) return;
  if (matchMedia('(orientation: landscape) and (max-height: 520px)').matches) $('b-keys').click();
}, 200));

// ---------- الأدوات ----------

function setHand(next) {
  mode = next;
  settings.set('hand', next);
  $('b-touch').querySelector('use').setAttribute('href', next === 'touch' ? '#i-touch' : '#i-mouse');
  $('b-touch').querySelector('span').textContent = next === 'touch' ? 'Touch' : 'Trackpad';
}
$('b-touch').onclick = () => {
  setHand(mode === 'touch' ? 'pad' : 'touch');
  notice(mode === 'touch' ? 'Touch: tap the thing you want to click.' : 'Trackpad: slide anywhere to move the pointer, tap to click.', 3500);
};
$('b-right').onclick = () => {
  if (mode !== 'touch') return click(2);
  setRight(!rightNext);
  notice(rightNext ? 'Now tap where you want to right click.' : '', 3500);
};

let noticeTimer;
function notice(message, time) {
  clearTimeout(noticeTimer);
  $('notice').textContent = message;
  $('notice').hidden = !message;
  if (time) noticeTimer = setTimeout(() => { $('notice').hidden = true; if (locked) notice(LOCKED); }, time);
}

let apps = null, locked = false;
const LOCKED = "Windows is locked or asking for permission. That step has to be done on the laptop.";
const FIRST = [/^claude$/i, /^google chrome$/i, /^microsoft edge$/i, /^(file explorer|مستكشف الملفات)$/i, /^(visual studio code|steam|discord|whatsapp)$/i];
const rank = (name) => { const i = FIRST.findIndex((r) => r.test(name)); return i < 0 ? FIRST.length : i; };

const COLOURS = ['coral', 'yellow', 'blue', 'green', 'pink'];
function cap(name) {
  const b = document.createElement('b'), [letter] = name.trim();
  b.textContent = letter.toUpperCase();
  b.className = COLOURS[letter.codePointAt(0) % COLOURS.length];
  b.ariaHidden = 'true';
  return b;
}
function quickApps() {
  document.querySelectorAll('.quick-app').forEach((t) => t.remove());
  const tiles = apps.filter((a) => rank(a.name) < FIRST.length).slice(0, 3).map((a, i) => {
    const tile = document.createElement('button'), name = document.createElement('span');
    tile.className = 'tile quick-app';
    name.textContent = a.name.replace(/^(Google|Microsoft) /, '');
    tile.append(cap(a.name), name);
    tile.firstChild.className = COLOURS[i];
    tile.onclick = () => open(a);
    return tile;
  });
  $('quick').prepend(...tiles);
}

function listApps() {
  const q = $('find').value.trim().toLowerCase();
  const hits = (apps ?? []).filter((a) => a.name.toLowerCase().includes(q));
  const rows = hits.map((a) => {
    const b = document.createElement('button'), li = document.createElement('li'), name = document.createElement('span');
    name.textContent = a.name;
    name.dir = 'auto';
    b.append(cap(a.name), name);
    b.onclick = () => open(a);
    li.append(b);
    return li;
  });
  $('app-list').replaceChildren(...rows);
  $('apps-empty').textContent = !apps ? 'Getting the apps from your laptop…' : hits.length ? '' : q ? 'No app with that name. Press Go to open it in the browser.' : 'No apps came back. Type a website and it opens in the browser.';
}
function open(a) {
  send({ t: 'launch', id: a.id });
  $('apps').close();
  notice(`Opening ${a.name}`, 1800);
}
$('b-apps').onclick = $('b-rail-apps').onclick = () => { $('find').value = ''; listApps(); $('apps').showModal(); $('find').blur(); if (!apps) send({ t: 'apps' }); };
$('find').oninput = listApps;
$('search-form').onsubmit = (e) => {
  e.preventDefault();
  const q = $('find').value.trim(), hit = (apps ?? []).find((a) => a.name.toLowerCase().includes(q.toLowerCase()));
  if (!q) return;
  const isLink = /^(https?:\/\/)?[\w-]+(\.[\w-]+)+([/?#:]\S*)?$/i.test(q);
  if (hit && !isLink) return open(hit);
  send({ t: 'url', url: isLink ? encodeURI(decodeURI(/^http/i.test(q) ? q : 'https://' + q)) : 'https://www.google.com/search?q=' + encodeURIComponent(q) });
  $('apps').close();
  notice('Opening it in the browser', 1800);
};

$('b-more').onclick = $('b-rail-more').onclick = () => $('more').showModal();
document.querySelectorAll('[data-close]').forEach((b) => { b.onclick = () => b.closest('dialog').close(); });
document.querySelectorAll('dialog').forEach((d) => { d.onclick = (e) => { if (d.id !== 'countdown' && e.target === d && e.clientY < d.getBoundingClientRect().top) d.close(); }; });
document.querySelectorAll('[name=mode]').forEach((r) => {
  r.checked = r.value === settings.get('mode', 'auto');
  r.onchange = () => { settings.set('mode', r.value); send({ t: 'mode', m: r.value }); };
});
document.querySelectorAll('[data-combo]').forEach((b) => {
  b.onclick = () => { const parts = b.dataset.combo.split('+'), k = parts.pop(); send({ t: 'key', k, mods: parts }); if (!/^(Volume|Mute|Play)/.test(k)) $('more').close(); navigator.vibrate?.(8); };
});
let monitor = 0;
$('next-monitor').onclick = () => { send({ t: 'monitor', i: monitor + 1 }); view.zoom = 1; $('more').close(); };
const openPower = () => {
  $('more').close();
  $('lock-note').hidden = $('shutdown-note').hidden = true;
  $('power').showModal();
};
$('b-power').onclick = $('show-power').onclick = openPower;
for (const on of [true, false]) $(on ? 'display-on' : 'display-off').onclick = () => { send({ t: 'display', on }); $('power').close(); };
$('shutdown').onclick = () => {
  if ($('shutdown-note').hidden) { $('shutdown-note').hidden = false; return; }
  send({ t: 'shutdown', on: true });
  $('power').close();
};
let countdownTimer;
function countdown(seconds) {
  clearInterval(countdownTimer);
  const end = performance.now() + seconds * 1000;
  const tick = () => {
    const left = Math.ceil((end - performance.now()) / 1000);
    if (left > 0) { $('countdown-title').textContent = `Shutting down in ${left}`; return; }
    clearInterval(countdownTimer);
    $('countdown-title').textContent = 'Shutting down';
    $('cancel-shutdown').hidden = true;
  };
  $('cancel-shutdown').hidden = false;
  tick();
  countdownTimer = setInterval(tick, 250);
  if (!$('countdown').open) $('countdown').showModal();
}
$('countdown').oncancel = (e) => e.preventDefault();
$('cancel-shutdown').onclick = () => send({ t: 'shutdown', on: false });
$('lock').onclick = () => {
  if ($('lock-note').hidden) { $('lock-note').hidden = false; return; }
  send({ t: 'lock' });
  $('power').close();
};

async function forget() {
  attempt++;
  wanted = false;
  link?.ws.close();
  link = key = apps = null;
  document.querySelectorAll('dialog[open]').forEach((d) => d.close());
  await store('readwrite', (s) => s.delete('main')).catch(console.error);
  show('pair');
}
$('guide').onclose = () => settings.set('guided', 'yes');
$('show-guide').onclick = () => { $('more').close(); $('guide').showModal(); };
$('forget').onclick = $('forget-wait').onclick = forget;
$('retry').onclick = connect;

setInterval(() => {
  if (!link) return;
  $('stats').textContent = `${frames} frames a second, ${Math.round(received / 1024)} KB, ${delay} ms delay`;
  frames = received = 0;
}, 1000);

// ---------- رسايل اللابتوب ----------

function live() {
  show('live');
  document.title = 'My laptop';
  view.zoom = 1;
  locked = turningOff = false;
  notice('');
  link.send({ t: 'mode', m: settings.get('mode', 'auto') });
  if (!apps) link.send({ t: 'apps' });
  layout();
  if (!settings.get('guided', '')) $('guide').showModal();
}
function receive(m) {
  if (m.t === 'ready' || m.t === 'monitor') { monitors = m.monitors; monitor = m.monitor; $('next-monitor').hidden = monitors < 2; }
  if (m.t === 'cursor' && !fingers.size) { pointer.x = m.at[0]; pointer.y = m.at[1]; layout(); }
  if (m.t === 'cursor') $('pointer').hidden = m.at.some((n) => n < 0 || n > 1);
  if (m.t === 'pong') delay = Math.round(performance.now() - m.at);
  if (m.t === 'locked') { locked = m.on; notice(m.on ? LOCKED : ''); }
  if (m.t === 'ready') $('b-power').disabled = $('show-power').disabled = !m.power;
  if (m.t === 'display') notice(m.on ? '' : 'The laptop screen is off. Touch anywhere to turn it on.');
  if (m.t === 'shutdown') {
    turningOff = m.on && m.ok;
    if (turningOff) countdown(m.seconds);
    else if (m.on) notice("Windows didn't accept the shutdown. Try again.", 3500);
    else if (m.ok) { clearInterval(countdownTimer); $('countdown').close(); notice('The laptop stays on', 2000); }
    else turningOff = true;                      // الإلغاء اتأخر والجهاز بيقفل فعلا
  }
  if (m.t === 'apps') { apps = m.list.sort((a, b) => rank(a.name) - rank(b.name) || a.name.localeCompare(b.name)); quickApps(); if ($('apps').open) listApps(); }
}

// ---------- البداية ----------

async function usePair(raw) {
  const code = cleanCode(raw);
  if (!/^[A-Z2-7]{32}$/.test(code)) return false;
  key = await importKey(code);
  await store('readwrite', (s) => s.put(key, 'main')).catch(console.error);
  return true;
}
$('pair-form').onsubmit = async (e) => {
  e.preventDefault();
  const n = cleanCode($('code').value).length;
  if (await usePair($('code').value)) { $('code').value = ''; $('code-error').textContent = ''; connect(); }
  else $('code-error').textContent = n === 32 ? 'One of the letters is wrong. Check it again.' : `The code has 32 letters and numbers. You typed ${n}.`;
};

async function start() {
  setHand(mode);
  const hash = location.hash;
  if (hash.length > 1) history.replaceState(null, '', location.pathname);   // الكود ما يفضلش في التاريخ
  if (hash.length > 1 && await usePair(hash)) return connect();
  key ??= await store('readonly', (s) => s.get('main')).catch(() => null);
  key ? connect() : show('pair');
}
addEventListener('hashchange', start);
start();
