"""Loka Remote: يبث شاشة اللابتوب للموبايل ويستقبل اللمس والكتابة.

الاتصال كله مشفر بمفتاح موجود على اللابتوب والموبايل بس. السيرفرات اللي في النص
(Cloudflare للنقل و ntfy للعنوان) بتشوف بيانات مشفرة.
"""
import asyncio
import base64
import ctypes
import json
import logging
import logging.handlers
import os
import re
import secrets
import struct
import subprocess
import sys
import threading
import time
import webbrowser
from concurrent.futures import ThreadPoolExecutor
from io import BytesIO
from pathlib import Path

import mss
import numpy as np
from aiohttp import ClientSession, ClientTimeout, WSMsgType, web
from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF
from PIL import Image

WINDOWS = sys.platform == "win32"
SITE = os.environ.get("LOKA_SITE", "https://malikelbialy.github.io/loka-remote/")
NTFY = os.environ.get("LOKA_NTFY", "https://ntfy.sh")
PORT = int(os.environ.get("LOKA_PORT", "47930"))
HERE = Path(__file__).resolve().parent
DATA = Path(os.environ.get("LOKA_DATA") or Path(os.environ.get("LOCALAPPDATA", Path.home())) / "LokaRemote")
KEY_FILE = DATA / "key.txt"
NO_WINDOW = 0x08000000 if WINDOWS else 0

HELLO_TIMEOUT = 10
MAX_WAITING = 4          # اتصالات لسه ما أثبتتش إن معاها المفتاح
SHUTDOWN_DELAY = 10      # ثواني يقدر يتراجع فيها
IDLE_LIMIT = 45          # ثواني من غير أي رسالة من الموبايل = الاتصال مات
TILE = 64
MAX_RECTS = 16
WIDTHS = {"fast": 960, "auto": 1280, "sharp": 1920}

log = logging.getLogger("loka")


# ---------- المفتاح والتشفير ----------

def new_key():
    return base64.b32encode(secrets.token_bytes(20)).decode()          # 32 حرف = 160 بت


def load_key(replace=False):
    DATA.mkdir(parents=True, exist_ok=True)
    if replace or not KEY_FILE.exists():
        KEY_FILE.write_text(new_key(), encoding="ascii")
    return KEY_FILE.read_text(encoding="ascii").strip()


def derive(key, salt, info, size=32):
    return HKDF(hashes.SHA256(), size, salt, info).derive(key.encode())


def topic_of(key):
    return "lr" + derive(key, b"", b"topic", 16).hex()


def seal_address(key, url):
    nonce = secrets.token_bytes(12)
    body = json.dumps({"url": url, "ts": int(time.time())}).encode()
    return base64.b64encode(nonce + AESGCM(derive(key, b"", b"address")).encrypt(nonce, body, None)).decode()


class Channel:
    """AES-GCM لكل رسالة، ومفتاح مختلف لكل اتجاه ولكل اتصال، والعداد بيمنع إعادة الرسائل."""

    def __init__(self, key, salt):
        self.out, self.inp = AESGCM(derive(key, salt, b"s2c")), AESGCM(derive(key, salt, b"c2s"))
        self.sent = self.got = 0

    def seal(self, data):
        nonce = struct.pack(">IQ", 0, self.sent)
        self.sent += 1
        return self.out.encrypt(nonce, data, None)

    def open(self, data):
        nonce = struct.pack(">IQ", 0, self.got)
        self.got += 1
        return self.inp.decrypt(nonce, data, None)


# ---------- ويندوز: الماوس والكيبورد ----------

VK = {
    "Enter": 0x0D, "Backspace": 0x08, "Tab": 0x09, "Escape": 0x1B, "Space": 0x20, "Delete": 0x2E, "Insert": 0x2D,
    "Home": 0x24, "End": 0x23, "PageUp": 0x21, "PageDown": 0x22,
    "Left": 0x25, "Up": 0x26, "Right": 0x27, "Down": 0x28,
    "Ctrl": 0x11, "Alt": 0x12, "Shift": 0x10, "Win": 0x5B,
    "VolumeUp": 0xAF, "VolumeDown": 0xAE, "Mute": 0xAD, "Play": 0xB3,
    **{f"F{i}": 0x6F + i for i in range(1, 13)},
    **{c: ord(c.upper()) for c in "abcdefghijklmnopqrstuvwxyz0123456789"},
}
EXTENDED = {0x2E, 0x2D, 0x24, 0x23, 0x21, 0x22, 0x25, 0x26, 0x27, 0x28, 0x5B, 0xAF, 0xAE, 0xAD, 0xB3}


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [("dx", ctypes.c_long), ("dy", ctypes.c_long), ("mouseData", ctypes.c_uint32),
                ("dwFlags", ctypes.c_uint32), ("time", ctypes.c_uint32), ("dwExtraInfo", ctypes.c_size_t)]


class KEYBDINPUT(ctypes.Structure):
    _fields_ = [("wVk", ctypes.c_uint16), ("wScan", ctypes.c_uint16), ("dwFlags", ctypes.c_uint32),
                ("time", ctypes.c_uint32), ("dwExtraInfo", ctypes.c_size_t)]


class _INPUTUNION(ctypes.Union):
    _fields_ = [("mi", MOUSEINPUT), ("ki", KEYBDINPUT)]


class INPUT(ctypes.Structure):
    _fields_ = [("type", ctypes.c_uint32), ("u", _INPUTUNION)]


class WindowsInput:
    def __init__(self):
        self.user32 = ctypes.WinDLL("user32", use_last_error=True)
        self.user32.SendInput.argtypes = [ctypes.c_uint, ctypes.POINTER(INPUT), ctypes.c_int]
        self.user32.OpenInputDesktop.restype = ctypes.c_void_p
        self.user32.CloseDesktop.argtypes = [ctypes.c_void_p]
        self.kernel32 = ctypes.WinDLL("kernel32")

    def _send(self, items):
        array = (INPUT * len(items))(*items)
        self.user32.SendInput(len(items), array, ctypes.sizeof(INPUT))

    @staticmethod
    def _mouse(flags, dx=0, dy=0, data=0):
        return INPUT(0, _INPUTUNION(mi=MOUSEINPUT(dx, dy, data & 0xFFFFFFFF, flags, 0, 0)))

    @staticmethod
    def _key(vk=0, scan=0, flags=0):
        return INPUT(1, _INPUTUNION(ki=KEYBDINPUT(vk, scan, flags, 0, 0)))

    def move(self, x, y):
        left, top, width, height = (self.user32.GetSystemMetrics(i) for i in (76, 77, 78, 79))
        dx = round((x - left) * 65535 / max(width - 1, 1))
        dy = round((y - top) * 65535 / max(height - 1, 1))
        self._send([self._mouse(0x0001 | 0x8000 | 0x4000, dx, dy)])

    def button(self, which, down):
        flags = {0: (0x0002, 0x0004), 1: (0x0020, 0x0040), 2: (0x0008, 0x0010)}[which]
        self._send([self._mouse(flags[0] if down else flags[1])])

    def wheel(self, dx, dy):
        if dy:
            self._send([self._mouse(0x0800, data=dy)])
        if dx:
            self._send([self._mouse(0x1000, data=dx)])

    def vk(self, code, down):
        flags = (0 if down else 0x0002) | (0x0001 if code in EXTENDED else 0)
        self._send([self._key(vk=code, scan=self.user32.MapVirtualKeyW(code, 0), flags=flags)])

    def text(self, value):
        items = []
        for (unit,) in struct.iter_unpack("<H", value.encode("utf-16-le")):
            items += [self._key(scan=unit, flags=0x0004), self._key(scan=unit, flags=0x0004 | 0x0002)]
        if items:
            self._send(items)

    def cursor(self):
        class POINT(ctypes.Structure):
            _fields_ = [("x", ctypes.c_long), ("y", ctypes.c_long)]
        point = POINT()
        self.user32.GetCursorPos(ctypes.byref(point))
        return point.x, point.y

    def locked(self):
        desk = self.user32.OpenInputDesktop(0, False, 0x0100)
        if desk:
            self.user32.CloseDesktop(desk)
        return not desk

    def lock(self):
        self.user32.LockWorkStation()

    def display(self, on):
        if on:
            self._send([self._mouse(0x0001, dx=1), self._mouse(0x0001, dx=-1)])
        else:
            self.user32.PostMessageW(ctypes.c_void_p(0xFFFF), 0x0112, ctypes.c_size_t(0xF170), ctypes.c_ssize_t(2))

    def shutdown(self, start):
        options = ["/s", "/t", str(SHUTDOWN_DELAY)] if start else ["/a"]
        return subprocess.run(["shutdown", *options], creationflags=NO_WINDOW).returncode == 0

    def stay_awake(self, screen_on):
        # النظام ما ينامش طول ما البرنامج شغال، والشاشة تفضل منورة وانت متصل بس
        self.kernel32.SetThreadExecutionState(ctypes.c_uint(0x80000000 | 1 | (2 if screen_on else 0)))

    def apps(self):
        script = ("[Console]::OutputEncoding=[Text.Encoding]::UTF8;"
                  "Get-StartApps | Select-Object Name,AppID | ConvertTo-Json -Compress")
        raw = subprocess.run(["powershell", "-NoProfile", "-Command", script],
                             capture_output=True, timeout=40, creationflags=NO_WINDOW).stdout
        found = json.loads(raw.decode("utf-8", "replace") or "[]")
        found = [found] if isinstance(found, dict) else found
        return [{"name": a["Name"], "id": a["AppID"]} for a in found
                if not re.search(r"uninstall|إزالة|^https?:", f'{a["Name"]}', re.I)]

    def launch(self, app_id):
        subprocess.Popen(["explorer.exe", f"shell:AppsFolder\\{app_id}"], creationflags=NO_WINDOW)


class RecordingInput:
    """بديل للاختبار على غير ويندوز: بيسجل الأوامر بدل ما ينفذها."""

    def __init__(self):
        self.calls, self.at = [], (0, 0)

    def move(self, x, y):
        self.at = (round(x), round(y))
        self.calls.append(["move", *self.at])

    def cursor(self):
        return self.at

    def locked(self):
        return (DATA / "locked.flag").exists()

    def stay_awake(self, screen_on):
        pass

    def shutdown(self, start):
        self.calls.append(["shutdown", start])
        return True

    def apps(self):
        return [{"name": n, "id": n} for n in ("Claude", "Google Chrome", "File Explorer", "Steam", "Discord")]

    def __getattr__(self, name):
        return lambda *args: self.calls.append([name, *args])


# ---------- الشاشة ----------

class Screen:
    """بيشتغل كله في thread واحد لأن mss مربوط بالـ thread اللي اتعمل فيه."""

    def __init__(self):
        self.pool = ThreadPoolExecutor(1, thread_name_prefix="screen")
        self.sct = None

    def run(self, fn, *args):
        return asyncio.get_running_loop().run_in_executor(self.pool, fn, *args)

    def _open(self):
        if self.sct is None:
            self.sct = (getattr(mss, "MSS", None) or mss.mss)()
        return self.sct

    def monitors(self):
        # نسخة جديدة كل مرة عشان لو شاشة اتوصلت أو اتشالت
        self.sct = None
        return [dict(m) for m in self._open().monitors[1:]]

    def grab(self, monitor, width):
        shot = self._open().grab(monitor)
        image = Image.frombytes("RGB", shot.size, shot.bgra, "raw", "BGRX")
        if image.width > width:
            image = image.resize((width, round(image.height * width / image.width)), Image.BILINEAR)
        return image, np.asarray(image)

    @staticmethod
    def changed(new, old):
        """المستطيلات اللي اتغيرت، بدل ما نبعت الشاشة كلها كل مرة."""
        h, w = new.shape[:2]
        if old is None or old.shape != new.shape:
            return [(0, 0, w, h)]
        diff = (new != old).any(axis=2)
        rows, cols = -(-h // TILE), -(-w // TILE)
        padded = np.zeros((rows * TILE, cols * TILE), bool)
        padded[:h, :w] = diff
        tiles = padded.reshape(rows, TILE, cols, TILE).any(axis=(1, 3))
        rects, open_runs = [], {}
        for r in range(rows + 1):
            runs, c = set(), 0
            while r < rows and c < cols:
                if tiles[r, c]:
                    start = c
                    while c < cols and tiles[r, c]:
                        c += 1
                    runs.add((start, c))
                else:
                    c += 1
            for run in [k for k in open_runs if k not in runs]:
                rects.append((run[0], open_runs.pop(run), run[1], r))
            for run in runs:
                open_runs.setdefault(run, r)
        if len(rects) > MAX_RECTS:
            rects = [(min(a[0] for a in rects), min(a[1] for a in rects), max(a[2] for a in rects), max(a[3] for a in rects))]
        return [(x0 * TILE, y0 * TILE, min(x1 * TILE, w), min(y1 * TILE, h)) for x0, y0, x1, y1 in rects]

    def encode(self, image, rects, quality, seq):
        parts = [struct.pack(">BIHHB", 1, seq, image.width, image.height, len(rects))]
        for x0, y0, x1, y1 in rects:
            buffer = BytesIO()
            image.crop((x0, y0, x1, y1)).save(buffer, "JPEG", quality=quality, subsampling=0 if quality > 80 else 2)
            parts += [struct.pack(">HHHHI", x0, y0, x1 - x0, y1 - y0, buffer.tell()), buffer.getvalue()]
        return b"".join(parts)


# ---------- جلسة موبايل واحد ----------

class Session:
    def __init__(self, app, ws, channel):
        self.app, self.ws, self.channel = app, ws, channel
        self.lock = asyncio.Lock()
        self.monitors, self.monitor = [], 0
        self.mode, self.quality = "auto", 60
        self.seq = self.acked = 0
        self.sent_at, self.bytes_at = {}, {}
        self.wake = asyncio.Event()
        self.previous = None
        self.held_buttons, self.held_keys = set(), set()
        self.paused = self.display_off = False
        self.blurry = False

    async def send(self, data):
        async with self.lock:                     # الترتيب لازم يفضل زي العداد
            await self.ws.send_bytes(self.channel.seal(data))

    async def tell(self, **message):
        await self.send(b"\0" + json.dumps(message, ensure_ascii=False).encode())

    async def start(self):
        self.monitors = await self.app.screen.run(self.app.screen.monitors)
        await self.tell(t="ready", name=self.app.name, monitors=len(self.monitors), monitor=self.monitor, power=True)
        streaming = asyncio.create_task(self.stream())
        try:
            async for message in self.ws:
                if message.type != WSMsgType.BINARY:
                    break
                data = json.loads(self.channel.open(message.data))
                try:
                    await self.handle(data)
                except (KeyError, ValueError, TypeError, IndexError) as error:
                    log.warning("رسالة مش مفهومة: %r", error)
        finally:
            streaming.cancel()
            self.release()

    def release(self):
        for b in self.held_buttons:
            self.app.input.button(b, False)
        for k in self.held_keys:
            self.app.input.vk(k, False)
        self.held_buttons.clear()
        self.held_keys.clear()

    async def handle(self, m):
        hands, kind = self.app.input, m["t"]
        if self.display_off and kind in ("move", "button", "wheel", "text", "key", "launch", "url"):
            await self.set_display(True)          # أي لمسة بتنور الشاشة أصلا
        if kind == "ack":
            self.acked = max(self.acked, int(m["seq"]))
            self.adapt(int(m["seq"]))
        elif kind == "ping":
            await self.tell(t="pong", at=m.get("at"))
        elif kind == "move":
            box = self.monitors[self.monitor]
            x, y = (min(max(float(m[k]), 0), 1) for k in ("x", "y"))
            hands.move(box["left"] + x * (box["width"] - 1), box["top"] + y * (box["height"] - 1))
        elif kind == "button":
            which, down = int(m["b"]), bool(m["d"])
            hands.button(which, down)
            (self.held_buttons.add if down else self.held_buttons.discard)(which)
        elif kind == "wheel":
            hands.wheel(*(min(max(int(m.get(k, 0)), -2400), 2400) for k in ("dx", "dy")))
        elif kind == "text":
            for i, line in enumerate(str(m["s"])[:5000].replace("\r", "").split("\n")):
                if i:
                    self.press([VK["Enter"]])
                hands.text(line)
        elif kind == "key":
            self.press([VK[k] for k in (*m.get("mods", []), m["k"])], min(int(m.get("n", 1)), 200))
        elif kind == "apps":
            await self.tell(t="apps", list=await self.app.list_apps())
        elif kind == "launch":
            if any(a["id"] == m["id"] for a in await self.app.list_apps()):
                hands.launch(m["id"])
        elif kind == "url":
            url = str(m["url"])
            if re.match(r"https?://[^\s\"'<>]+$", url):
                await asyncio.to_thread(webbrowser.open, url)
        elif kind == "monitor":
            self.monitors = await self.app.screen.run(self.app.screen.monitors)
            self.monitor = int(m["i"]) % len(self.monitors)
            self.previous = None
            await self.tell(t="monitor", monitors=len(self.monitors), monitor=self.monitor)
        elif kind == "mode":
            self.mode = m["m"] if m["m"] in WIDTHS else "auto"
            self.previous = None
        elif kind == "pause":
            self.paused = bool(m["on"])
            self.previous = None
        elif kind == "lock":
            hands.lock()
        elif kind == "display":
            await self.set_display(bool(m["on"]))
        elif kind == "shutdown":
            start = bool(m["on"])
            done = await asyncio.to_thread(hands.shutdown, start)
            log.info("طلب قفل الجهاز: %s، اتنفذ: %s", start, done)
            await self.tell(t="shutdown", on=start, ok=done, seconds=SHUTDOWN_DELAY)
        self.wake.set()

    async def set_display(self, on):
        self.display_off = not on
        self.app.input.stay_awake(on)
        self.app.input.display(on)
        await self.tell(t="display", on=on)

    def press(self, codes, times=1):
        *mods, main = codes
        for code in mods:
            self.app.input.vk(code, True)
        for _ in range(times):
            self.app.input.vk(main, True)
            self.app.input.vk(main, False)
        for code in reversed(mods):
            self.app.input.vk(code, False)

    def adapt(self, seq):
        """الجودة بتنزل لما النت يبطأ وترجع تطلع لما يتحسن."""
        started, size = self.sent_at.pop(seq, None), self.bytes_at.pop(seq, 0)
        if started is None or size < 15_000:
            return
        took = time.monotonic() - started
        if took > 0.45:
            self.quality = max(30, self.quality - 8)
        elif took < 0.22:
            self.quality = min(78, self.quality + 3)

    async def stream(self):
        screen, still_since, last_cursor, was_locked = self.app.screen, time.monotonic(), None, None
        while True:
            locked = self.app.input.locked()
            if locked != was_locked:
                was_locked, self.previous = locked, None
                await self.tell(t="locked", on=locked)
            if self.paused or locked or self.seq - self.acked >= 2:
                self.wake.clear()
                try:
                    await asyncio.wait_for(self.wake.wait(), 0.5)
                except asyncio.TimeoutError:
                    pass
                continue
            began = time.monotonic()
            box = self.monitors[self.monitor]
            x, y = self.app.input.cursor()
            cursor = [round((x - box["left"]) / box["width"], 4), round((y - box["top"]) / box["height"], 4)]
            if cursor != last_cursor:
                last_cursor = cursor
                await self.tell(t="cursor", at=cursor)
            try:
                image, pixels = await screen.run(screen.grab, box, WIDTHS[self.mode])
            except Exception as error:            # الشاشة بتتبدل أو بتتقفل، نستنى ونجرب تاني
                log.info("الشاشة مش متاحة: %r", error)
                await asyncio.sleep(0.7)
                self.monitors = await screen.run(screen.monitors)
                self.monitor = min(self.monitor, len(self.monitors) - 1)
                continue
            rects = await screen.run(screen.changed, pixels, self.previous)
            self.previous = pixels
            quality = self.quality
            area = sum((r[2] - r[0]) * (r[3] - r[1]) for r in rects) / (image.width * image.height)
            if rects and area < 0.03:
                quality = 88                      # مؤشر الكتابة والحاجات الصغيرة تتبعت واضحة من الأول
            elif rects:
                still_since, self.blurry = began, True
            if self.blurry and began - still_since > 0.5:
                # الصورة وقفت: لقطة أخيرة واضحة عشان الكلام يتقري
                rects, quality, self.blurry = [(0, 0, image.width, image.height)], 88, False
            if rects:
                self.seq += 1
                data = await screen.run(screen.encode, image, rects, quality, self.seq)
                self.sent_at[self.seq], self.bytes_at[self.seq] = time.monotonic(), len(data)
                await self.send(data)
            pause = 1 / 15 if rects or began - still_since < 3 else 1 / 6
            await asyncio.sleep(max(0.005, pause - (time.monotonic() - began)))


# ---------- النفق والعنوان ----------

class Tunnel:
    """cloudflared بيدي اللابتوب عنوان https من غير فتح بورتات في الراوتر."""

    def __init__(self, app):
        self.app, self.process, self.url, self.published = app, None, None, 0

    def stop(self):
        if self.process and self.process.returncode is None:
            self.process.kill()

    async def run(self):
        fixed = os.environ.get("LOKA_URL")
        while True:
            try:
                if fixed:
                    self.url = fixed
                    await self.publish()
                    await asyncio.sleep(3600)
                else:
                    await self.once()
            except (OSError, asyncio.TimeoutError) as error:
                log.warning("النفق وقف: %r", error)
            finally:
                self.stop()
                self.url = None
            await asyncio.sleep(6)

    async def once(self):
        exe = HERE / "cloudflared.exe" if WINDOWS else "cloudflared"
        self.process = await asyncio.create_subprocess_exec(
            str(exe), "tunnel", "--no-autoupdate", "--url", f"http://127.0.0.1:{PORT}",
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, creationflags=NO_WINDOW)
        reader = asyncio.create_task(self.read())
        try:
            for _ in range(80):
                if self.url or self.process.returncode is not None:
                    break
                await asyncio.sleep(0.5)
            if not self.url:
                return
            # العنوان الجديد بياخد ثواني لحد ما الـ DNS يعرفه، فما ننشروش قبل ما يشتغل
            await asyncio.sleep(5)
            for _ in range(12):
                if await self.alive():
                    break
                await asyncio.sleep(4)
            misses = 0
            await self.publish()
            while self.process.returncode is None and misses < 4:
                await asyncio.sleep(45)
                misses = 0 if await self.alive() else misses + 1
                if time.time() - self.published > 3 * 3600:
                    await self.publish()
        finally:
            reader.cancel()

    async def read(self):
        async for line in self.process.stderr:
            found = re.search(rb"https://[a-z0-9-]+\.trycloudflare\.com", line)
            if found and b"//api." not in found[0]:
                self.url = found[0].decode()
                log.info("النفق جاهز")

    async def alive(self):
        try:
            async with self.app.http.get(self.url + "/ping") as reply:
                return reply.status == 200
        except (OSError, asyncio.TimeoutError):
            return False

    async def publish(self):
        if not self.url:
            return
        for wait in (0, 5, 20, 60):
            await asyncio.sleep(wait)
            try:
                async with self.app.http.post(f"{NTFY}/{topic_of(self.app.key)}", data=seal_address(self.app.key, self.url)) as reply:
                    if reply.status == 200:
                        self.published = time.time()
                        self.app.status("مستني الموبايل")
                        return
                    log.warning("نشر العنوان رد بـ %s", reply.status)
            except (OSError, asyncio.TimeoutError) as error:
                log.warning("نشر العنوان فشل: %r", error)
        raise OSError("العنوان ما اتنشرش")


# ---------- البرنامج ----------

class App:
    def __init__(self):
        self.key = load_key()
        self.name = os.environ.get("COMPUTERNAME", "اللابتوب")
        self.input = WindowsInput() if WINDOWS else RecordingInput()
        self.screen, self.tunnel = Screen(), Tunnel(self)
        self.sessions, self.waiting, self.apps_cache = set(), 0, None
        self.tray = self.loop = self.http = None

    def status(self, text):
        log.info("الحالة: %s", text)
        if self.tray:
            self.tray.title = f"Loka Remote: {text}"

    async def list_apps(self):
        if not self.apps_cache or time.monotonic() - self.apps_cache[0] > 600:
            self.apps_cache = (time.monotonic(), await asyncio.to_thread(self.input.apps))
        return self.apps_cache[1]

    async def socket(self, request):
        if self.waiting >= MAX_WAITING:
            return web.Response(status=429)
        ws = web.WebSocketResponse(max_msg_size=64 * 1024, compress=False, receive_timeout=IDLE_LIMIT)
        self.waiting += 1
        try:
            await ws.prepare(request)
            session = await asyncio.wait_for(self.handshake(ws), HELLO_TIMEOUT)
        except (asyncio.TimeoutError, InvalidTag, ValueError, KeyError, TypeError):
            log.warning("محاولة دخول من غير المفتاح الصح")
            await asyncio.sleep(1)
            await ws.close(code=4001)
            return ws
        finally:
            self.waiting -= 1
        await self.serve(session)
        return ws

    async def handshake(self, ws):
        ours = secrets.token_bytes(32)
        await ws.send_json({"v": 1, "salt": base64.b64encode(ours).decode()})
        theirs = base64.b64decode(json.loads(await ws.receive_str())["salt"], validate=True)
        if len(theirs) != 32:
            raise ValueError("salt")
        channel = Channel(self.key, ours + theirs)
        hello = json.loads(channel.open(await ws.receive_bytes()))
        if hello["t"] != "hello":
            raise ValueError("hello")
        return Session(self, ws, channel)

    async def serve(self, session):
        for other in list(self.sessions):         # موبايل واحد في المرة، والجديد بياخد مكان القديم
            await other.ws.close(code=4002)
        self.sessions.add(session)
        self.input.stay_awake(True)
        self.status("موبايل متصل دلوقتي")
        if self.tray:
            try:
                self.tray.notify("موبايل اتصل باللابتوب وبيتحكم فيه", "Loka Remote")
            except Exception as error:
                log.info("الإشعار ما ظهرش: %r", error)
        try:
            await session.start()
        except (InvalidTag, asyncio.TimeoutError, ConnectionError, ValueError) as error:
            log.info("الجلسة خلصت: %r", error)
        finally:
            self.sessions.discard(session)
            if not self.sessions:
                self.input.stay_awake(False)
                self.status("مستني الموبايل")
            await session.ws.close()

    async def kick(self):
        for session in list(self.sessions):
            await session.ws.close(code=4003)

    async def change_key(self):
        self.key = load_key(replace=True)
        await self.kick()
        await self.tunnel.publish()

    async def main(self):
        self.loop = asyncio.get_running_loop()
        self.http = ClientSession(timeout=ClientTimeout(total=15), trust_env=False)
        self.input.stay_awake(False)
        server = web.Application()
        server.add_routes([web.get("/ws", self.socket), web.get("/ping", lambda _: web.Response(text="ok"))])
        if not WINDOWS:
            server.add_routes([web.get("/calls", lambda _: web.json_response(self.input.calls))])
        runner = web.AppRunner(server, access_log=None)
        await runner.setup()
        await web.TCPSite(runner, "127.0.0.1", PORT).start()
        self.status("بيشتغل")
        await self.tunnel.run()


def pair_link(key):
    return f"{SITE}#{key}"


def show_pairing():
    """نافذة على اللابتوب فيها الـ QR والكود. الكود عمره ما بيطلع بره الجهاز لوحده."""
    import tkinter as tk
    import qrcode
    from PIL import ImageTk
    dpi_aware()
    key = load_key()
    window = tk.Tk()
    window.title("Loka Remote")
    window.configure(bg="#1b1814", padx=36, pady=28)
    window.attributes("-topmost", True)
    code = qrcode.QRCode(border=3, box_size=9)
    code.add_data(pair_link(key))
    picture = ImageTk.PhotoImage(code.make_image(fill_color="#1b1814", back_color="#ffe2bd").convert("RGB"))
    tk.Label(window, text="صوّر الكود بكاميرا الموبايل", fg="#ffe2bd", bg="#1b1814", font=("Segoe UI", 18, "bold")).pack(pady=(0, 16))
    tk.Label(window, image=picture, bd=0).pack()
    tk.Label(window, text="أو اكتبه في الموقع:", fg="#b8ab98", bg="#1b1814", font=("Segoe UI", 12)).pack(pady=(16, 4))
    entry = tk.Entry(window, width=42, justify="center", font=("Consolas", 14), bd=0, fg="#ffe2bd", readonlybackground="#2a251f")
    entry.insert(0, " ".join(key[i:i + 4] for i in range(0, len(key), 4)))
    entry.configure(state="readonly")
    entry.pack(ipady=8)
    tk.Label(window, text="اللي معاه الكود ده يقدر يتحكم في اللابتوب كله، فما تبعتوش لحد", fg="#ff9c7a", bg="#1b1814", font=("Segoe UI", 11)).pack(pady=(14, 0))
    window.mainloop()


def dpi_aware():
    if WINDOWS:
        user32 = ctypes.WinDLL("user32")
        user32.SetProcessDpiAwarenessContext.argtypes = [ctypes.c_void_p]
        user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))


def make_tray(app):
    import pystray
    from PIL import ImageDraw
    icon = Image.new("RGBA", (64, 64))
    draw = ImageDraw.Draw(icon)
    draw.rounded_rectangle((4, 10, 60, 46), 6, fill="#ffe2bd")
    draw.rectangle((11, 17, 53, 39), fill="#1b1814")
    draw.rectangle((22, 50, 42, 56), fill="#ffe2bd")

    def later(make):
        return lambda *_: asyncio.run_coroutine_threadsafe(make(), app.loop)

    def pairing(*_):
        subprocess.Popen([sys.executable, str(HERE / "agent.py"), "--pair"], creationflags=NO_WINDOW)

    def new_key_and_show(*_):
        asyncio.run_coroutine_threadsafe(app.change_key(), app.loop)
        threading.Timer(1, pairing).start()

    def leave(tray, *_):
        app.tunnel.stop()
        tray.stop()

    return pystray.Icon("LokaRemote", icon, "Loka Remote", pystray.Menu(
        pystray.MenuItem("وصّل موبايل (QR)", pairing, default=True),
        pystray.MenuItem("افصل الموبايل المتصل", later(app.kick)),
        pystray.MenuItem("كود جديد وافصل كل الموبايلات", new_key_and_show),
        pystray.MenuItem("اقفل التحكم من بعيد", leave)))


def single_instance():
    if not WINDOWS:
        return True
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    single_instance.handle = kernel32.CreateMutexW(None, False, "LokaRemoteAgent")
    return ctypes.get_last_error() != 183


def main():
    DATA.mkdir(parents=True, exist_ok=True)
    if "--pair" in sys.argv:
        return show_pairing()
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s", handlers=[
        logging.handlers.RotatingFileHandler(DATA / "log.txt", maxBytes=500_000, backupCount=1, encoding="utf-8")])
    if not single_instance():
        return
    dpi_aware()
    app = App()
    if not WINDOWS or "--no-tray" in sys.argv:
        return asyncio.run(app.main())
    app.tray = make_tray(app)

    def work():
        try:
            asyncio.run(app.main())
        except Exception:
            log.exception("البرنامج وقف")
            app.status("وقف بسبب خطأ، افتحه تاني")

    threading.Thread(target=work, daemon=True).start()
    app.tray.run()
    app.tunnel.stop()
    os._exit(0)


if __name__ == "__main__":
    main()
