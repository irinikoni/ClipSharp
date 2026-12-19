"""Desktop launcher for CS2 Clipper: single-instance guard, local server, and native Chromium app window."""

import json
import os
import subprocess
import threading
import time
import urllib.request
import webbrowser

from . import __version__
from .cs2_env import app_log
from .presets import get_app_data_dir
from .server import start_server
from .win_native import focus_existing_window


def _find_app_browser() -> str | None:
    local = os.environ.get("LOCALAPPDATA", "")
    candidates = [
        r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Google\Chrome\Application\chrome.exe",
        r"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        os.path.join(local, r"Google\Chrome\Application\chrome.exe"),
        r"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe",
        r"C:\Program Files (x86)\BraveSoftware\Brave-Browser\Application\brave.exe",
        os.path.join(local, r"BraveSoftware\Brave-Browser\Application\brave.exe"),
        os.path.join(local, r"Vivaldi\Application\vivaldi.exe"),
        r"C:\Program Files\Vivaldi\Application\vivaldi.exe",
    ]
    for c in candidates:
        if c and os.path.isfile(c):
            return c
    return None


def _instance_lock_path() -> str:
    return os.path.join(get_app_data_dir(), "instance.json")


def _launch_app_window(url: str) -> subprocess.Popen | None:
    browser = _find_app_browser()
    if browser:
        profile_dir = os.path.join(get_app_data_dir(), "webview_profile")
        os.makedirs(profile_dir, exist_ok=True)
        cmd = [
            browser,
            f"--app={url}",
            "--window-size=1320,860",
            f"--user-data-dir={profile_dir}",
            "--no-first-run",
            "--no-default-browser-check",
        ]
        try:
            return subprocess.Popen(cmd)
        except Exception:
            webbrowser.open(url)
            return None
    webbrowser.open(url)
    return None


def _try_reuse_running_instance() -> bool:
    """If another CS2 Clipper backend is already alive, open/focus its window instead of spawning a duplicate."""
    p = _instance_lock_path()
    if not os.path.isfile(p):
        return False
    try:
        info = json.load(open(p, "r", encoding="utf-8"))
        port = int(info.get("port", 0))
        if port <= 0:
            return False
        url = f"http://127.0.0.1:{port}/"
        with urllib.request.urlopen(f"{url}api/ping", timeout=1.0) as resp:
            if resp.status == 200:
                if not focus_existing_window("CS2 Clipper"):
                    _launch_app_window(url)
                app_log(f"Reused existing CS2 Clipper instance on port {port}.")
                return True
    except Exception:
        pass
    return False


def _write_instance_lock(port: int):
    try:
        with open(_instance_lock_path(), "w", encoding="utf-8") as f:
            json.dump({"pid": os.getpid(), "port": port, "ts": time.time()}, f)
    except OSError:
        pass


def _clear_instance_lock(my_port: int):
    p = _instance_lock_path()
    try:
        if os.path.isfile(p):
            info = json.load(open(p, "r", encoding="utf-8"))
            if int(info.get("port", 0)) == my_port:
                os.remove(p)
    except Exception:
        pass


def run_app(port: int = 0, no_browser: bool = False):
    # Single-instance guard (skip when explicit --port or --no-browser is passed for scripted/dev runs)
    if not no_browser and port == 0:
        if _try_reuse_running_instance():
            return

    httpd, ctrl, actual_port = start_server(port=port)
    url = f"http://127.0.0.1:{actual_port}/"
    app_log(f"Started CS2 Clipper v{__version__} on 127.0.0.1:{actual_port} (no_browser={no_browser})")
    if not no_browser and port == 0:
        _write_instance_lock(actual_port)

    server_thread = threading.Thread(target=httpd.serve_forever, daemon=True)
    server_thread.start()

    browser_proc = None
    if not no_browser:
        browser_proc = _launch_app_window(url)

    # Keep server alive while the app window is open or ANY background job is running.
    # Never time out just because a background/minimized browser window throttled JS timers!
    try:
        while not ctrl.shutdown_requested.is_set():
            time.sleep(0.5)
            busy = (
                ctrl.render_mgr.get_state()["running"]
                or ctrl.dep_install_state["running"]
                or ctrl.archive_mgr.get_state()["running"]
                or ctrl.discord_state["running"]
                or ctrl.steam_sync.is_downloading()
            )
            if busy:
                ctrl.closing_at = None
                continue

            # Explicit pagehide/beforeunload beacon when the user closes the window (3.5s grace allows F5 reload)
            if ctrl.closing_at is not None and (time.time() - ctrl.closing_at) > 3.5:
                break

            # Dedicated Chromium --app process exited
            if browser_proc is not None and browser_proc.poll() is not None:
                if ctrl.has_client and (time.time() - ctrl.last_heartbeat) > 5.0:
                    break
                if not ctrl.has_client and (time.time() - ctrl.started_at) > 30.0:
                    break
    except KeyboardInterrupt:
        pass
    finally:
        if not no_browser and port == 0:
            _clear_instance_lock(actual_port)
        httpd.shutdown()
        httpd.server_close()
