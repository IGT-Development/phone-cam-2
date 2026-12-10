"""
Phone Cam 2 — трансляция видео с камеры Android-телефона на ПК как виртуальная камера.

Схемы:
  Телефон (браузер, страница /)  --WebSocket /stream, JPEG-кадры-->  сервер
  Сервер  --pyvirtualcam-->  виртуальная камера «Phone Cam 2»  -->  Discord и др.

Эндпоинты:
  /          — страница для телефона
  /preview   — превью на ПК (что видит сервер)
  /mjpeg     — MJPEG-поток для превью
  /status    — JSON-статус (в т.ч. адрес для телефона)
  /stream    — WebSocket для JPEG-кадров

Если телефон не подключён (или кадры пропали), виртуальная камера
показывает серую заглушку с надписью «Камера не подключена» и адресом.

Настройки через переменные окружения:
  CAM_W, CAM_H — размер виртуальной камеры (по умолчанию 1280x720)
  CAM_FPS      — частота кадров виртуальной камеры (по умолчанию 20)
  PORT         — HTTP-порт (по умолчанию 8444)
  HTTPS_PORT   — HTTPS-порт (по умолчанию 8443)
"""

import asyncio
import io
import ipaddress
import json
import os
import socket
import ssl
import sys
import threading
import time
from pathlib import Path

if getattr(sys, "frozen", False):  # PyInstaller: файлы лежат рядом с Phone Cam 2 server.exe
    BASE = Path(sys.executable).resolve().parent
else:
    BASE = Path(__file__).resolve().parent
CERT_FILE = BASE / "cert.pem"
KEY_FILE = BASE / "key.pem"

CAM_W = int(os.environ.get("CAM_W", "1280"))
CAM_H = int(os.environ.get("CAM_H", "720"))
CAM_FPS = int(os.environ.get("CAM_FPS", "20"))
PORT = int(os.environ.get("PORT", "8444"))
HTTPS_PORT = int(os.environ.get("HTTPS_PORT", "8443"))

from aiohttp import web, WSMsgType

from PIL import Image, ImageDraw, ImageFont
import numpy as np

START_TS = time.time()

# если кадров с телефона нет дольше этого времени — считаем, что он отключился,
# и крутим на виртуальной камере заглушку «Камера не подключена»
PLACEHOLDER_STALE = 2.0
LAN_IP = None  # выставляется в main_async

_lock = threading.Lock()
_latest_rgb = None       # np.ndarray (H, W, 3) uint8 — для виртуальной камеры
_latest_jpeg = None      # bytes — для превью
_stats = {
    "frames": 0,
    "bytes": 0,
    "last_ts": 0.0,
    "cam_active": False,
    "cam_error": None,
    "src_w": 0,
    "src_h": 0,
}
_recv_fps = 0.0      # сглаженный fps приходящих кадров с телефона
_prev_frame_ts = 0.0
_cam = None


LOG_FILE = BASE / "server.log"


def init_log() -> None:
    """Чистый журнал при старте: UTF-8, рядом с Phone Cam 2 server.exe."""
    try:
        with open(LOG_FILE, "w", encoding="utf-8"):
            pass
    except OSError:
        pass


def log(msg: str) -> None:
    line = f"[{time.strftime('%H:%M:%S')}] {msg}"
    print(line, flush=True)
    try:
        with open(LOG_FILE, "a", encoding="utf-8") as f:
            f.write(line + "\n")
    except OSError:
        pass


def detect_lan_ip() -> str | None:
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.connect(("8.8.8.8", 80))
        return s.getsockname()[0]
    except OSError:
        return None
    finally:
        s.close()


def fit_image(img: Image.Image) -> Image.Image:
    """Центрированная обрезка под пропорции камеры + resize."""
    w, h = img.size
    target = CAM_W / CAM_H
    ratio = w / h
    if ratio > target:
        new_w = int(round(h * target))
        x0 = (w - new_w) // 2
        img = img.crop((x0, 0, x0 + new_w, h))
    else:
        new_h = int(round(w / target))
        y0 = (h - new_h) // 2
        img = img.crop((0, y0, w, y0 + new_h))
    return img.resize((CAM_W, CAM_H), Image.LANCZOS)


# ---------- заглушка «камера не подключена» ----------

_fonts: dict = {}


def _get_font(size: int):
    if size in _fonts:
        return _fonts[size]
    fonts_dir = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "Fonts"
    for name in ("segoeui.ttf", "arial.ttf", "tahoma.ttf"):
        p = fonts_dir / name
        if p.exists():
            try:
                _fonts[size] = ImageFont.truetype(str(p), size)
                break
            except Exception:  # noqa: BLE001
                pass
    else:
        _fonts[size] = ImageFont.load_default()
    return _fonts[size]


def make_placeholder() -> Image.Image:
    """Серый кадр с простым уведомлением: телефон не подключён, адресов нет."""
    img = Image.new("RGB", (CAM_W, CAM_H), (64, 68, 76))
    d = ImageDraw.Draw(img)
    lines = [
        ("Камера не подключена", 46, (240, 243, 247), 66),
        ("Включи Phone Cam 2 на компьютере", 28, (172, 180, 192), 44),
        ("и нажми «Запустить камеру» в мобильном приложении", 26, (172, 180, 192), 42),
    ]
    y = (CAM_H - sum(h for *_x, h in lines)) // 2
    for text, size, color, line_h in lines:
        font = _get_font(size)
        w = d.textlength(text, font=font)
        d.text((max(0.0, (CAM_W - w) / 2), y + (line_h - size) // 2), text, font=font, fill=color)
        y += line_h
    return img


_placeholder_rgb = None
_placeholder_jpeg = None


def get_placeholder() -> tuple:
    global _placeholder_rgb, _placeholder_jpeg
    if _placeholder_rgb is None:
        img = make_placeholder()
        buf = io.BytesIO()
        img.save(buf, format="JPEG", quality=90)
        _placeholder_rgb = np.asarray(img, dtype=np.uint8)
        _placeholder_jpeg = buf.getvalue()
    return _placeholder_rgb, _placeholder_jpeg


def handle_frame(data: bytes) -> None:
    global _latest_rgb, _latest_jpeg, _recv_fps, _prev_frame_ts
    try:
        img = Image.open(io.BytesIO(data)).convert("RGB")
        src_w, src_h = img.size
        img = fit_image(img)
        arr = np.asarray(img, dtype=np.uint8)
        buf = io.BytesIO()
        img.save(buf, format="JPEG", quality=90)
        with _lock:
            _latest_rgb = arr
            _latest_jpeg = buf.getvalue()
            _stats["frames"] += 1
            _stats["bytes"] += len(data)
            now = time.time()
            _stats["last_ts"] = now
            _stats["src_w"] = src_w
            _stats["src_h"] = src_h
            if _prev_frame_ts > 0:
                dt = now - _prev_frame_ts
                if dt > 0:
                    inst = 1.0 / dt
                    _recv_fps = inst if _recv_fps <= 0 else 0.8 * _recv_fps + 0.2 * inst
            _prev_frame_ts = now
    except Exception as e:  # noqa: BLE001
        log(f"ошибка обработки кадра: {e}")


def init_virtualcam() -> None:
    global _cam
    try:
        import pyvirtualcam

        _cam = pyvirtualcam.Camera(width=CAM_W, height=CAM_H, fps=CAM_FPS, backend="obs")
        _stats["cam_active"] = True
        log(f"виртуальная камера «Phone Cam 2»: {CAM_W}x{CAM_H} @ {CAM_FPS} fps")
        log("В Discord выбирай «Phone Cam 2» в настройках камеры.")
    except Exception as e:  # noqa: BLE001
        _stats["cam_error"] = str(e)
        log(f"НЕ удалось запустить виртуальную камеру: {e}")
        if "could not be started" in str(e):
            log("Похоже, канал занят: если OBS запущен, выключи в нём виртуальную камеру.")
        else:
            log("Виртуальная камера не зарегистрирована — запусти Phone Cam 2.exe.")


def cam_loop() -> None:
    global _latest_jpeg
    last = None
    was_stale = False
    while True:
        with _lock:
            arr = _latest_rgb
            last_ts = _stats["last_ts"]
        if _cam is None:
            time.sleep(0.05)
            continue
        stale = last_ts == 0.0 or (time.time() - last_ts) > PLACEHOLDER_STALE
        try:
            if stale:
                # телефон не передаёт кадры — показываем на камере надпись
                if not was_stale:
                    ph_rgb, ph_jpeg = get_placeholder()
                    with _lock:
                        _latest_jpeg = ph_jpeg  # в превью тоже видно надпись
                    was_stale = True
                else:
                    ph_rgb, _ph_jpeg = get_placeholder()
                _cam.send(ph_rgb)
                _cam.sleep_until_next_frame()  # выдержка целевого fps
            else:
                was_stale = False
                if arr is not None and arr is not last:
                    _cam.send(arr)
                    _cam.sleep_until_next_frame()  # выдержка целевого fps
                    last = arr
        except Exception as e:  # noqa: BLE001
            _stats["cam_error"] = str(e)
            log(f"ошибка отправки кадра в камеру: {e}")
            return
        time.sleep(0.002)


# ---------- HTTP-обработчики ----------

async def index(request: web.Request) -> web.FileResponse:
    return web.FileResponse(BASE / "phone.html", headers={"Cache-Control": "no-store"})


async def preview_page(request: web.Request) -> web.FileResponse:
    return web.FileResponse(BASE / "preview.html", headers={"Cache-Control": "no-store"})


async def mjpeg(request: web.Request) -> web.StreamResponse:
    resp = web.StreamResponse(
        status=200,
        headers={
            "Content-Type": "multipart/x-mixed-replace; boundary=frame",
            "Cache-Control": "no-store",
        },
    )
    await resp.prepare(request)
    try:
        while True:
            with _lock:
                jpeg = _latest_jpeg
            if jpeg:
                await resp.write(b"--frame\r\nContent-Type: image/jpeg\r\n\r\n")
                await resp.write(jpeg)
                await resp.write(b"\r\n")
            await asyncio.sleep(1 / 15)
    except (ConnectionResetError, asyncio.CancelledError):
        pass
    return resp


async def status(request: web.Request) -> web.Response:
    with _lock:
        s = dict(_stats)
    s["resolution"] = f"{CAM_W}x{CAM_H}"
    s["fps_target"] = CAM_FPS
    s["uptime"] = round(time.time() - START_TS, 1)
    s["cam_frames_sent"] = _cam.frames_sent if _cam is not None else 0
    stale = s["last_ts"] == 0.0 or (time.time() - s["last_ts"]) > PLACEHOLDER_STALE
    s["recv_fps"] = 0 if stale else round(_recv_fps, 1)
    s["src_resolution"] = (str(s["src_w"]) + "x" + str(s["src_h"])) if s["src_w"] else ""
    if LAN_IP:
        s["phone_url"] = f"http://{LAN_IP}:{PORT}"
        s["phone_url_https"] = f"https://{LAN_IP}:{HTTPS_PORT}"
    return web.json_response(s)


async def config(request: web.Request) -> web.Response:
    return web.json_response({
        "http_port": PORT,
        "https_port": HTTPS_PORT,
        "resolution": f"{CAM_W}x{CAM_H}",
        "fps": CAM_FPS,
    })


_qr_cache = {}


def make_qr_png(url: str):
    """QR-код с адресом страницы телефона (PNG в памяти), кэш по URL."""
    if url in _qr_cache:
        return _qr_cache[url]
    try:
        import qrcode
    except Exception:  # noqa: BLE001 - библиотека могла не попасть в сборку
        return None
    qr = qrcode.QRCode(box_size=6, border=2)
    qr.add_data(url)
    qr.make(fit=True)
    img = qr.make_image(fill_color="#0b0d10", back_color="#e8eaed")
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    data = buf.getvalue()
    _qr_cache[url] = data
    return data


async def qr_png(request: web.Request) -> web.Response:
    url = request.query.get("url") or (f"http://{LAN_IP}:{PORT}" if LAN_IP else "")
    data = make_qr_png(url)
    if data is None:
        return web.Response(status=404, text="qr unavailable")
    return web.Response(body=data, content_type="image/png", headers={"Cache-Control": "no-store"})


async def ca_cert(request: web.Request) -> web.FileResponse:
    return web.FileResponse(
        CERT_FILE,
        headers={"Content-Disposition": 'attachment; filename="phonecam-ca.pem"', "Cache-Control": "no-store"},
    )


async def ws_stream(request: web.Request) -> web.WebSocketResponse:
    ws = web.WebSocketResponse(max_msg_size=16 * 1024 * 1024)
    await ws.prepare(request)
    log("телефон подключился")
    try:
        async for msg in ws:
            if msg.type == WSMsgType.BINARY:
                handle_frame(msg.data)
            elif msg.type in (WSMsgType.CLOSE, WSMsgType.CLOSING, WSMsgType.CLOSED, WSMsgType.ERROR):
                break
    finally:
        log("телефон отключился")
    return ws


def make_app() -> web.Application:
    app = web.Application()
    app.router.add_get("/", index)
    app.router.add_get("/preview", preview_page)
    app.router.add_get("/mjpeg", mjpeg)
    app.router.add_get("/status", status)
    app.router.add_get("/ca.pem", ca_cert)
    app.router.add_get("/config", config)
    app.router.add_get("/qr.png", qr_png)
    app.router.add_get("/stream", ws_stream)
    return app


# ---------- самоподписанный сертификат ----------

def ensure_cert() -> bool:
    if CERT_FILE.exists() and KEY_FILE.exists():
        return True
    try:
        from cryptography import x509
        from cryptography.hazmat.primitives import hashes, serialization
        from cryptography.hazmat.primitives.asymmetric import rsa
        from cryptography.x509.oid import NameOID
        import datetime as dt

        key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, "Phone Cam 2")])
        san_items = [x509.DNSName("localhost"), x509.DNSName(socket.gethostname() + ".local")]
        lan = detect_lan_ip()
        if lan:
            san_items.append(x509.IPAddress(ipaddress.IPv4Address(lan)))
        san_items.append(x509.IPAddress(ipaddress.IPv4Address("127.0.0.1")))
        now = dt.datetime.now(dt.timezone.utc)
        cert = (
            x509.CertificateBuilder()
            .subject_name(name)
            .issuer_name(name)
            .public_key(key.public_key())
            .serial_number(x509.random_serial_number())
            .not_valid_before(now - dt.timedelta(days=1))
            .not_valid_after(now + dt.timedelta(days=825))
            .add_extension(x509.SubjectAlternativeName(san_items), critical=False)
            .sign(key, hashes.SHA256())
        )
        KEY_FILE.write_bytes(
            key.private_bytes(
                serialization.Encoding.PEM,
                serialization.PrivateFormat.TraditionalOpenSSL,
                serialization.NoEncryption(),
            )
        )
        CERT_FILE.write_bytes(cert.public_bytes(serialization.Encoding.PEM))
        log("сгенерирован самоподписанный сертификат (для https-портa)")
        return True
    except Exception as e:  # noqa: BLE001
        log(f"сертификат не сгенерирован: {e}")
        return False


# ---------- запуск ----------

async def main_async() -> None:
    global LAN_IP
    init_log()
    LAN_IP = detect_lan_ip()
    init_virtualcam()
    threading.Thread(target=cam_loop, daemon=True).start()

    runner_http = web.AppRunner(make_app())
    await runner_http.setup()
    site_http = web.TCPSite(runner_http, "0.0.0.0", PORT)
    await site_http.start()
    log(f"HTTP-сервер:  http://0.0.0.0:{PORT}  (страница телефона: /)")

    if ensure_cert():
        try:
            ssl_ctx = ssl.create_default_context(ssl.Purpose.CLIENT_AUTH)
            ssl_ctx.load_cert_chain(certfile=str(CERT_FILE), keyfile=str(KEY_FILE))
            runner_https = web.AppRunner(make_app())
            await runner_https.setup()
            site_https = web.TCPSite(runner_https, "0.0.0.0", HTTPS_PORT, ssl_context=ssl_ctx)
            await site_https.start()
            log(f"HTTPS-сервер: https://0.0.0.0:{HTTPS_PORT} (самоподписанный сертификат)")
        except Exception as e:  # noqa: BLE001
            log(f"HTTPS не запущен: {e}")

    if LAN_IP:
        log(f"Открой на телефоне (в той же сети): http://{LAN_IP}:{PORT}")
        log(f"Или защищённая версия: https://{LAN_IP}:{HTTPS_PORT}")
    log("Превью на ПК: http://127.0.0.1:{}/preview".format(PORT))

    stop = asyncio.Event()
    try:
        await stop.wait()
    except (KeyboardInterrupt, SystemExit):
        pass
    finally:
        if _cam is not None:
            try:
                _cam.close()
            except Exception:  # noqa: BLE001
                pass
        await runner_http.cleanup()


if __name__ == "__main__":
    try:
        asyncio.run(main_async())
    except KeyboardInterrupt:
        pass