"""يشغل البرنامج على ويندوز، ويتصل بيه زي الموبايل بالظبط عن طريق النفق الحقيقي."""
import asyncio
import base64
import io
import json
import os
import struct
import subprocess
import sys
import time
import tkinter as tk
from pathlib import Path

AGENT = Path(__file__).resolve().parent.parent / "agent"
sys.path.insert(0, str(AGENT))
import agent  # noqa: E402
from aiohttp import ClientSession  # noqa: E402
from cryptography.hazmat.primitives.ciphers.aead import AESGCM  # noqa: E402
from PIL import Image  # noqa: E402

if "--target" in sys.argv:                        # نافذة تسجل اللي وصلها فعلا من الماوس والكيبورد
    agent.dpi_aware()
    root, got = tk.Tk(), {"clicks": [], "wheel": 0, "keys": []}
    root.geometry("700x400+100+100")
    root.attributes("-topmost", True)
    box = tk.Text(root, font=("Segoe UI", 16))
    box.pack(fill="both", expand=True)
    box.bind("<Button-1>", lambda e: got["clicks"].append([e.x_root, e.y_root]))
    box.bind("<MouseWheel>", lambda e: got.update(wheel=got["wheel"] + e.delta))

    def save():
        Path("target.part").write_text(json.dumps({**got, "text": box.get("1.0", "end-1c")}), encoding="utf-8")
        try:
            os.replace("target.part", "target.json")
        except PermissionError:                   # الاختبار بيقرا الملف في نفس اللحظة، المرة الجاية
            pass
        root.after(200, save)
    save()
    root.mainloop()
    sys.exit()


async def main():
    key = agent.load_key()
    topic, found = agent.topic_of(key), None
    async with ClientSession() as http:
        for _ in range(60):
            async with http.get(f"https://ntfy.sh/{topic}/json?poll=1&since=12h") as reply:
                for line in (await reply.text()).splitlines():
                    message = json.loads(line)
                    if message["event"] == "message":
                        raw = base64.b64decode(message["message"])
                        found = json.loads(AESGCM(agent.derive(key, b"", b"address")).decrypt(raw[:12], raw[12:], None))
            if found:
                break
            await asyncio.sleep(3)
        assert found, "العنوان ما وصلش"
        print("address via ntfy OK")
        async with http.ws_connect(found["url"].replace("https", "wss") + "/ws", max_msg_size=0) as ws:
            theirs, ours = base64.b64decode((await ws.receive_json())["salt"]), os.urandom(32)
            seal, unseal = (AESGCM(agent.derive(key, theirs + ours, i)) for i in (b"c2s", b"s2c"))
            sent = 0

            async def send(**m):
                nonlocal sent
                await ws.send_bytes(seal.encrypt(struct.pack(">IQ", 0, sent), json.dumps(m).encode(), None))
                sent += 1

            screen, frames, notes, size = None, 0, {}, 0

            async def listen():
                nonlocal screen, frames, size
                got = 0
                async for message in ws:
                    data = unseal.decrypt(struct.pack(">IQ", 0, got), message.data, None)
                    got += 1
                    if data[0] == 0:
                        m = json.loads(data[1:])
                        notes[m["t"]] = m
                        continue
                    _, seq, w, h, n = struct.unpack(">BIHHB", data[:10])
                    screen, at = screen or Image.new("RGB", (w, h)), 10
                    for _ in range(n):
                        x, y, _, _, length = struct.unpack(">HHHHI", data[at:at + 12])
                        screen.paste(Image.open(io.BytesIO(data[at + 12:at + 12 + length])), (x, y))
                        at += 12 + length
                    frames, size = frames + 1, size + len(data)
                    await send(t="ack", seq=seq)

            await ws.send_json({"salt": base64.b64encode(ours).decode()})
            await send(t="hello")
            listening = asyncio.create_task(listen())
            await asyncio.sleep(4)
            print("ready", notes.get("ready"), "locked", notes.get("locked"), "frames", frames)
            import mss
            agent.dpi_aware()
            with mss.mss() as s:
                m = s.monitors[1]
            x, y = 400, 300
            spot = {"x": (x - m["left"]) / (m["width"] - 1), "y": (y - m["top"]) / (m["height"] - 1)}
            await send(t="move", **spot)
            await send(t="button", b=0, d=True)
            await send(t="button", b=0, d=False)
            await asyncio.sleep(0.5)
            await send(t="text", s="Hello سلام 😀!")
            await send(t="key", k="Backspace", mods=[])
            await send(t="key", k="Enter", mods=[])
            await send(t="text", s="copy")
            await send(t="key", k="a", mods=["Ctrl"])
            await send(t="key", k="c", mods=["Ctrl"])
            await send(t="key", k="End", mods=["Ctrl"])
            await send(t="wheel", dx=0, dy=-120)
            await send(t="apps")
            for _ in range(40):
                await asyncio.sleep(1)
                if "apps" in notes:
                    break
            target = json.loads(Path("target.json").read_text(encoding="utf-8"))
            print("target:", json.dumps(target, ensure_ascii=True))
            print("cursor", notes.get("cursor"), "frames", frames, "KB", size // 1024)
            print("apps", len(notes["apps"]["list"]), json.dumps([a["name"] for a in notes["apps"]["list"][:8]]))
            screen.save("seen.png")
            assert target["text"] == "Hello سلام 😀\ncopy", target["text"]
            assert target["clicks"] and all(abs(a - b) <= 1 for a, b in zip(target["clicks"][0], (x, y)))
            assert target["wheel"] == -120
            assert len(notes["apps"]["list"]) > 3
            launch = next(a for a in notes["apps"]["list"] if a["name"] in ("Notepad", "Calculator", "Paint", "WordPad", "File Explorer", "Command Prompt"))
            print("launching", launch["name"])
            await send(t="launch", id=launch["id"])
            await asyncio.sleep(6)
            screen.save("seen-launch.png")
            await send(t="display", on=False)
            await asyncio.sleep(1)
            assert notes["display"]["on"] is False
            await send(t="display", on=True)
            await send(t="shutdown", on=True)     # shutdown حقيقي، وبنلغيه على طول
            await asyncio.sleep(1.5)
            assert notes["shutdown"] == {"t": "shutdown", "on": True, "ok": True, "seconds": 10}, notes["shutdown"]
            await send(t="shutdown", on=False)
            await asyncio.sleep(1.5)
            print("shutdown started and cancelled", notes["shutdown"])
            assert notes["shutdown"]["on"] is False and notes["shutdown"]["ok"], notes["shutdown"]
            listening.cancel()
    print("ALL OK")


python = AGENT / "venv/Scripts/python.exe"
target = subprocess.Popen([str(python), __file__, "--target"])
running = subprocess.Popen([str(AGENT / "venv/Scripts/pythonw.exe"), "agent.py"], cwd=AGENT)
try:
    asyncio.run(main())
    pairing = subprocess.Popen([str(AGENT / "venv/Scripts/pythonw.exe"), "agent.py", "--pair"], cwd=AGENT)
    time.sleep(4)
    assert pairing.poll() is None, "نافذة الـ QR ما فتحتش"
    subprocess.run(["taskkill", "/F", "/T", "/PID", str(pairing.pid)])
finally:
    assert running.poll() is None or print("AGENT DIED")
    for p in (target, running):
        subprocess.run(["taskkill", "/F", "/T", "/PID", str(p.pid)], capture_output=True)
    print((agent.DATA / "log.txt").read_text(encoding="utf-8"))
