"""Zero-dependency Steam Mobile QR sign-in + selective CS2 match history demo downloader.

Talks strictly to official Valve/Steam endpoints:
  - https://api.steampowered.com/IAuthenticationService/{BeginAuthSessionViaQR,PollAuthSessionStatus}/v1/
  - https://login.steampowered.com/jwt/finalizelogin
  - https://steamcommunity.com/profiles/<steamid64>/gcpd/730?tab=...
  - http(s)://replay<cluster>.valve.net/730/<matchid>_<outcomeid>.dem.bz2

Security & Privacy:
  - Never prompts for Steam username/password or Steam Web API keys.
  - Renders QR codes 100% locally via qr_encode.encode_qr_matrix (challenge URL never leaves PC).
  - Encrypts saved session tokens on disk with Windows DPAPI (CryptProtectData, user-scoped).
  - Read-only web requests only — never spoofs CS2 Game Coordinator or kicks active matches.
"""

from __future__ import annotations

import base64
import bz2
import calendar
import glob
import hashlib
import http.cookiejar
import json
import os
import re
import secrets
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from html.parser import HTMLParser

from .cs2_env import app_log
from .presets import get_app_data_dir
from .qr_encode import encode_qr_matrix
from .win_native import dpapi_decrypt, dpapi_encrypt

_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)

_STEAM_ID64_BASE = 76561197960265728

GCPD_TABS: dict[str, tuple[str, str]] = {
    "premier": ("matchhistorypremier", "Premier"),
    "competitive": ("matchhistorycompetitivepermap", "Competitive"),
    "wingman": ("matchhistorywingman", "Wingman"),
}

_REPLAY_URL_RE = re.compile(
    r"https?://replay(\d+)\.valve\.net/730/([0-9]+_[0-9]+)\.dem\.bz2",
    re.IGNORECASE,
)
_REPLAY_HOST_RE = re.compile(r"^replay\d+\.valve\.net$", re.IGNORECASE)
_SCORE_RE = re.compile(r"(\d+)\s*[:\-]\s*(\d+)")
_DATE_RE = re.compile(r"(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2})(?:\s+GMT)?", re.IGNORECASE)


# ==================== MINIMAL PROTOBUF WIRE ENCODING ====================

def _pb_varint(val: int) -> bytes:
    v = val & 0xFFFFFFFFFFFFFFFF
    out = bytearray()
    while True:
        b = v & 0x7F
        v >>= 7
        if v:
            out.append(b | 0x80)
        else:
            out.append(b)
            break
    return bytes(out)


def _pb_uint64(field_num: int, val: int) -> bytes:
    return _pb_varint((field_num << 3) | 0) + _pb_varint(val)


def _pb_bytes(field_num: int, data: bytes) -> bytes:
    return _pb_varint((field_num << 3) | 2) + _pb_varint(len(data)) + data


def _pb_str(field_num: int, text: str) -> bytes:
    return _pb_bytes(field_num, text.encode("utf-8"))


def _decode_jwt_payload(token: str) -> dict:
    try:
        parts = (token or "").split(".")
        if len(parts) < 2:
            return {}
        seg = parts[1]
        pad = "=" * ((4 - len(seg) % 4) % 4)
        raw = base64.urlsafe_b64decode(seg + pad)
        return json.loads(raw.decode("utf-8"))
    except Exception:
        return {}


def _multipart_encode(fields: dict[str, str]) -> tuple[bytes, str]:
    boundary = f"----CS2Clipper{secrets.token_hex(12)}"
    chunks: list[bytes] = []
    for k, v in fields.items():
        chunks.append(
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="{k}"\r\n\r\n'
            f"{v}\r\n".encode("utf-8")
        )
    chunks.append(f"--{boundary}--\r\n".encode("utf-8"))
    return b"".join(chunks), f"multipart/form-data; boundary={boundary}"


# ==================== STEAM AUTH & WEB SESSION HELPERS ====================

def _steam_api_post(interface: str, method: str, pb_payload: bytes, timeout: int = 15) -> tuple[dict, int]:
    url = f"https://api.steampowered.com/{interface}/{method}/v1/?format=json"
    form = urllib.parse.urlencode({
        "input_protobuf_encoded": base64.b64encode(pb_payload).decode("ascii"),
    }).encode("ascii")
    req = urllib.request.Request(
        url,
        data=form,
        headers={
            "User-Agent": _UA,
            "Content-Type": "application/x-www-form-urlencoded",
            "Origin": "https://steamcommunity.com",
            "Referer": "https://steamcommunity.com/",
        },
        method="POST",
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        eresult = int(resp.headers.get("X-eresult") or 1)
        data = json.loads(resp.read().decode("utf-8"))
        return data.get("response") or {}, eresult


def begin_qr_auth_session() -> dict:
    """Start a Steam Mobile App QR authentication session via IAuthenticationService."""
    dev_name = "CS2 Clipper (Windows)"
    # CAuthentication_DeviceDetails: field 1 friendly_name, field 2 platform_type=2 (WebBrowser)
    dev_details = _pb_str(1, dev_name) + _pb_uint64(2, 2)
    # CAuthentication_BeginAuthSessionViaQR_Request
    payload = (
        _pb_str(1, dev_name)
        + _pb_uint64(2, 2)
        + _pb_bytes(3, dev_details)
        + _pb_str(4, "Community")
    )
    resp, eresult = _steam_api_post("IAuthenticationService", "BeginAuthSessionViaQR", payload)
    if eresult != 1 or not resp.get("challenge_url") or not resp.get("client_id"):
        raise RuntimeError(f"Steam QR sign-in could not start (EResult={eresult}).")
    return {
        "client_id": str(resp["client_id"]),
        "request_id": str(resp["request_id"]),
        "challenge_url": str(resp["challenge_url"]),
        "interval": max(2.0, min(10.0, float(resp.get("interval") or 5.0))),
    }


def poll_qr_auth_session(client_id: str, request_id_b64: str) -> tuple[dict, int]:
    """Poll Steam for QR approval status."""
    payload = _pb_uint64(1, int(client_id)) + _pb_bytes(2, base64.b64decode(request_id_b64))
    return _steam_api_post("IAuthenticationService", "PollAuthSessionStatus", payload)


def finalize_steam_web_session(refresh_token: str, steamid64: str = "", access_token: str = "") -> dict:
    """Exchange a Steam refresh_token for steamcommunity.com session cookies (steamLoginSecure + sessionid)."""
    jar = http.cookiejar.CookieJar()
    opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(jar))

    sessionid = secrets.token_hex(12)
    try:
        req_init = urllib.request.Request("https://steamcommunity.com/", headers={"User-Agent": _UA})
        with opener.open(req_init, timeout=12) as r:
            r.read(2048)
        for c in jar:
            if c.name == "sessionid" and c.value:
                sessionid = c.value
                break
    except Exception:
        pass

    steam_login_secure = ""
    resolved_sid = steamid64
    if not resolved_sid:
        jwt_p = _decode_jwt_payload(refresh_token)
        resolved_sid = str(jwt_p.get("sub") or "")

    # Step 1: POST login.steampowered.com/jwt/finalizelogin
    try:
        body, ctype = _multipart_encode({
            "nonce": refresh_token,
            "sessionid": sessionid,
            "redir": "https://steamcommunity.com/login/home/?goto=",
        })
        req_fin = urllib.request.Request(
            "https://login.steampowered.com/jwt/finalizelogin",
            data=body,
            headers={
                "User-Agent": _UA,
                "Content-Type": ctype,
                "Origin": "https://steamcommunity.com",
                "Referer": "https://steamcommunity.com/",
                "Accept": "application/json, text/plain, */*",
            },
            method="POST",
        )
        with opener.open(req_fin, timeout=15) as resp:
            fin_data = json.loads(resp.read().decode("utf-8"))

        if fin_data.get("steamID"):
            resolved_sid = str(fin_data["steamID"])

        # Step 2: POST steamcommunity.com/login/settoken from transfer_info
        for info in fin_data.get("transfer_info") or []:
            turl = str(info.get("url") or "")
            if not turl.startswith("https://steamcommunity.com/"):
                continue
            params = dict(info.get("params") or {})
            if resolved_sid:
                params["steamID"] = resolved_sid
            tbody, tctype = _multipart_encode({k: str(v) for k, v in params.items()})
            req_set = urllib.request.Request(
                turl,
                data=tbody,
                headers={
                    "User-Agent": _UA,
                    "Content-Type": tctype,
                    "Origin": "https://steamcommunity.com",
                    "Referer": "https://steamcommunity.com/",
                },
                method="POST",
            )
            with opener.open(req_set, timeout=15) as r2:
                r2.read(1024)

        for c in jar:
            if c.name == "steamLoginSecure" and c.value:
                steam_login_secure = c.value
            elif c.name == "sessionid" and c.value:
                sessionid = c.value
    except Exception as ex:
        app_log(f"Steam finalizelogin warning: {ex}")

    # Modern Steam web JWT fallback if transfer_info didn't emit a cookie
    if not steam_login_secure and resolved_sid and access_token:
        steam_login_secure = f"{resolved_sid}%7C%7C{access_token}"

    if not steam_login_secure or not resolved_sid:
        raise RuntimeError("Steam session could not be finalized (token may have expired — try signing in again).")

    return {
        "steamid64": resolved_sid,
        "steam_login_secure": steam_login_secure,
        "sessionid": sessionid,
    }


# ==================== STEAM GCPD/730 MATCH HISTORY HTML PARSER ====================

def _parse_int(s: str, default: int = 0) -> int:
    m = re.search(r"-?\d+", s or "")
    return int(m.group(0)) if m else default


def _parse_mvps(s: str) -> int:
    txt = (s or "").strip()
    if not txt:
        return 0
    m = re.search(r"\d+", txt)
    if m:
        return int(m.group(0))
    if "★" in txt or "*" in txt:
        return 1
    return 0


def _clean_map_and_mode(header_text: str, default_mode: str) -> tuple[str, str]:
    raw = re.sub(r"\s+", " ", (header_text or "").strip())
    mode = default_mode
    map_name = raw
    for prefix, mode_lbl in (
        ("Premier ", "Premier"),
        ("Competitive ", "Competitive"),
        ("Wingman ", "Wingman"),
        ("Scrimmage ", "Scrimmage"),
        ("Short Competitive ", "Competitive"),
    ):
        if raw.lower().startswith(prefix.lower()):
            mode = mode_lbl
            map_name = raw[len(prefix):].strip()
            break
    if not map_name:
        map_name = "Unknown"
    return mode, map_name


def _parse_gmt_epoch(date_str: str) -> float:
    m = _DATE_RE.search(date_str or "")
    if not m:
        return 0.0
    try:
        st = time.strptime(m.group(1), "%Y-%m-%d %H:%M:%S")
        return float(calendar.timegm(st))
    except Exception:
        return 0.0


class _GcpdHtmlParser(HTMLParser):
    """Stdlib HTMLParser tailored to Steam's gcpd/730 csgo_scoreboard_inner_{left,right} tables."""

    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.matches: list[dict] = []
        self._table_stack: list[str] = []  # "left" | "right" | "other"
        self._cur_left: dict | None = None
        self._cur_right: dict | None = None
        self._in_tr = False
        self._in_cell = False
        self._cell_is_header = False
        self._cell_classes = ""
        self._cell_text: list[str] = []
        self._row_cells: list[dict] = []
        self._row_links: list[str] = []
        self._row_miniprofile: str = ""
        self._row_profile_sid: str = ""
        self._row_link_title: str = ""
        self._in_link_title = False

    def _active_table(self) -> str:
        for t in reversed(self._table_stack):
            if t in ("left", "right"):
                return t
        return ""

    def handle_starttag(self, tag: str, attrs: list[tuple[str, str | None]]):
        t = tag.lower()
        ad = {k.lower(): (v or "") for k, v in attrs}
        cls = ad.get("class", "")

        if t == "table":
            if "csgo_scoreboard_inner_left" in cls:
                self._table_stack.append("left")
                self._cur_left = {"rows": [], "demo_url": None}
            elif "csgo_scoreboard_inner_right" in cls:
                self._table_stack.append("right")
                self._cur_right = {"headers": [], "rows": []}
            else:
                self._table_stack.append("other")
            return

        active = self._active_table()
        if not active:
            return

        if t == "tr":
            self._in_tr = True
            self._row_cells = []
            self._row_links = []
            self._row_miniprofile = ""
            self._row_profile_sid = ""
            self._row_link_title = ""
        elif t in ("td", "th") and self._in_tr:
            self._in_cell = True
            self._cell_is_header = (t == "th")
            self._cell_classes = cls
            self._cell_text = []
        elif self._in_cell:
            if "data-miniprofile" in ad and ad["data-miniprofile"]:
                self._row_miniprofile = ad["data-miniprofile"].strip()
            if t == "a":
                href = ad.get("href", "")
                if href:
                    self._row_links.append(href)
                    m_sid = re.search(r"/profiles/(7656119\d{10})", href)
                    if m_sid:
                        self._row_profile_sid = m_sid.group(1)
                if "linktitle" in cls.lower():
                    self._in_link_title = True

    def handle_endtag(self, tag: str):
        t = tag.lower()
        if t == "a" and self._in_link_title:
            self._in_link_title = False
            return

        active = self._active_table()

        if t in ("td", "th") and self._in_cell:
            txt = re.sub(r"\s+", " ", "".join(self._cell_text)).strip()
            self._row_cells.append({
                "text": txt,
                "is_header": self._cell_is_header,
                "classes": self._cell_classes,
            })
            self._in_cell = False
            self._cell_text = []
            return

        if t == "tr" and self._in_tr:
            self._in_tr = False
            if active == "left" and self._cur_left is not None:
                row_txt = " ".join(c["text"] for c in self._row_cells if c["text"]).strip()
                if row_txt:
                    self._cur_left["rows"].append(row_txt)
                for href in self._row_links:
                    if _REPLAY_URL_RE.search(href):
                        self._cur_left["demo_url"] = href
            elif active == "right" and self._cur_right is not None and self._row_cells:
                if all(c["is_header"] for c in self._row_cells):
                    self._cur_right["headers"] = [c["text"] for c in self._row_cells]
                else:
                    self._cur_right["rows"].append({
                        "cells": self._row_cells,
                        "miniprofile": self._row_miniprofile,
                        "steamid64": self._row_profile_sid,
                        "link_title": self._row_link_title.strip(),
                    })
            return

        if t == "table" and self._table_stack:
            popped = self._table_stack.pop()
            if popped == "right" and self._cur_left is not None and self._cur_right is not None:
                self.matches.append({"left": self._cur_left, "right": self._cur_right})
                self._cur_left = None
                self._cur_right = None

    def handle_data(self, data: str):
        if self._in_cell:
            self._cell_text.append(data)
            if self._in_link_title:
                self._row_link_title += data


def _extract_continue_token(html_text: str) -> str:
    m = re.search(r"g_sGcContinueToken\s*=\s*['\"]([^'\"]+)['\"]", html_text or "")
    return m.group(1).strip() if m else ""


def _extract_session_id(html_text: str) -> str:
    m = re.search(r"g_sessionID\s*=\s*['\"]([^'\"]+)['\"]", html_text or "")
    return m.group(1).strip() if m else ""


def parse_gcpd_match_history(
    html_text: str,
    default_mode: str = "Premier",
    my_steamid64: str = "",
    existing_demo_names: set[str] | None = None,
) -> list[dict]:
    """Parse Steam's gcpd/730 match history HTML into structured selectable match records."""
    parser = _GcpdHtmlParser()
    parser.feed(html_text or "")
    parser.close()

    my_sid = str(my_steamid64 or "").strip()
    my_acc = 0
    if my_sid.isdigit() and int(my_sid) > _STEAM_ID64_BASE:
        my_acc = int(my_sid) - _STEAM_ID64_BASE

    existing_low = [n.lower() for n in (existing_demo_names or set())]
    results: list[dict] = []

    for raw in parser.matches:
        left = raw["left"]
        right = raw["right"]
        lrows = left["rows"]
        if not lrows:
            continue

        mode, map_display = _clean_map_and_mode(lrows[0], default_mode)
        date_str = ""
        duration_str = ""
        for line in lrows[1:]:
            if not date_str and _DATE_RE.search(line):
                date_str = _DATE_RE.search(line).group(1) + " GMT"
            elif "duration" in line.lower():
                duration_str = line.split(":", 1)[-1].strip()

        demo_url = left.get("demo_url")
        cluster = ""
        file_key = ""
        if demo_url:
            m_url = _REPLAY_URL_RE.search(demo_url)
            if m_url:
                cluster = m_url.group(1)
                file_key = m_url.group(2)
                demo_url = m_url.group(0)
            else:
                demo_url = None

        # Dynamic column mapping from scoreboard header (handles Premier/Competitive/Wingman variations)
        headers_low = [h.strip().lower() for h in (right.get("headers") or [])]
        col_map = {"k": 2, "a": 3, "d": 4, "mvp": 5, "hsp": 6, "score": 7}
        if headers_low:
            for idx, h in enumerate(headers_low):
                if h in ("k", "kills"):
                    col_map["k"] = idx
                elif h in ("a", "assists"):
                    col_map["a"] = idx
                elif h in ("d", "deaths"):
                    col_map["d"] = idx
                elif "★" in h or "mvp" in h:
                    col_map["mvp"] = idx
                elif "hsp" in h or "hs" in h:
                    col_map["hsp"] = idx
                elif "score" in h:
                    col_map["score"] = idx

        players = []
        team_idx = 0
        team0_score = None
        team1_score = None
        my_row = None

        for r in right.get("rows") or []:
            cells = r["cells"]
            # Score divider row
            if len(cells) == 1 and ("csgo_scoreboard_score" in cells[0]["classes"] or _SCORE_RE.search(cells[0]["text"])):
                ms = _SCORE_RE.search(cells[0]["text"])
                if ms:
                    team0_score = int(ms.group(1))
                    team1_score = int(ms.group(2))
                team_idx = 1
                continue

            if len(cells) < 5:
                continue

            name = r["link_title"] or cells[0]["text"]
            if not name:
                continue

            def _cell_at(k_name: str) -> str:
                ci = col_map.get(k_name, -1)
                return cells[ci]["text"] if 0 <= ci < len(cells) else ""

            kills = _parse_int(_cell_at("k"), 0)
            assists = _parse_int(_cell_at("a"), 0)
            deaths = _parse_int(_cell_at("d"), 0)
            mvps = _parse_mvps(_cell_at("mvp"))
            hsp = _parse_int(_cell_at("hsp"), 0)
            score = _parse_int(_cell_at("score"), 0)
            acc_id = int(r["miniprofile"]) if r["miniprofile"].isdigit() else 0
            p_sid = r["steamid64"] or (str(_STEAM_ID64_BASE + acc_id) if acc_id > 0 else "")

            is_me = bool(
                (my_sid and p_sid == my_sid)
                or (my_acc and acc_id == my_acc)
            )
            prec = {
                "name": name,
                "steamid64": p_sid,
                "accountid": acc_id,
                "team": team_idx,
                "kills": kills,
                "assists": assists,
                "deaths": deaths,
                "mvps": mvps,
                "hsp": hsp,
                "score": score,
                "is_me": is_me,
            }
            players.append(prec)
            if is_me:
                my_row = prec

        # Result & perspective-normalized score (your team first)
        result = ""
        score_str = ""
        if team0_score is not None and team1_score is not None:
            if my_row is not None:
                my_sc = team0_score if my_row["team"] == 0 else team1_score
                op_sc = team1_score if my_row["team"] == 0 else team0_score
                score_str = f"{my_sc} - {op_sc}"
                result = "W" if my_sc > op_sc else "L" if my_sc < op_sc else "T"
            else:
                score_str = f"{team0_score} : {team1_score}"

        my_stats = None
        good_game = False
        if my_row is not None:
            kd = round(my_row["kills"] / max(1, my_row["deaths"]), 2)
            my_stats = {
                "kills": my_row["kills"],
                "assists": my_row["assists"],
                "deaths": my_row["deaths"],
                "mvps": my_row["mvps"],
                "hsp": my_row["hsp"],
                "score": my_row["score"],
                "kd": kd,
            }
            if mode == "Wingman":
                good_game = (my_row["kills"] >= 8) or (kd >= 1.5 and my_row["kills"] >= 6) or (my_row["mvps"] >= 3)
            else:
                good_game = (my_row["kills"] >= 16) or (kd >= 1.3 and my_row["kills"] >= 12) or (my_row["mvps"] >= 3)

        already_dl = False
        if file_key:
            fk_low = file_key.lower()
            already_dl = any(fk_low in nm for nm in existing_low)

        epoch = _parse_gmt_epoch(date_str)
        date_local = (
            time.strftime("%Y-%m-%d %H:%M", time.localtime(epoch))
            if epoch > 0
            else (date_str[:16] if date_str else "Unknown")
        )
        match_id = file_key or hashlib.sha1(f"{mode}|{map_display}|{date_str}|{score_str}".encode("utf-8")).hexdigest()[:16]
        suggested_filename = f"match730_{file_key}_{cluster}.dem" if (file_key and cluster) else f"match730_{match_id}.dem"

        results.append({
            "match_id": match_id,
            "file_key": file_key,
            "cluster": cluster,
            "mode": mode,
            "map_display": map_display,
            "date_str": date_str,
            "date_local": date_local,
            "epoch": epoch,
            "duration": duration_str,
            "score_str": score_str,
            "result": result,
            "demo_url": demo_url,
            "expired": demo_url is None,
            "already_downloaded": already_dl,
            "suggested_filename": suggested_filename,
            "my_stats": my_stats,
            "good_game": good_game,
            "players": [
                {"name": p["name"], "kills": p["kills"], "deaths": p["deaths"], "team": p["team"], "is_me": p["is_me"]}
                for p in players
            ],
        })

    return results


# ==================== STEAM SYNC MANAGER ====================

class SteamSyncManager:
    """Manages DPAPI-encrypted Steam web auth, async match history fetching, and selective demo downloads."""

    def __init__(self):
        self.lock = threading.Lock()
        self._session: dict | None = None
        self._auth_cancel = threading.Event()
        self._dl_cancel = threading.Event()

        self.auth_state = {
            "active": False,
            "phase": "idle",  # idle | waiting_qr | finalizing | signed_in | error | cancelled
            "qr_matrix": [],
            "message": "",
            "error": None,
        }
        self.fetch_state = {
            "running": False,
            "message": "",
            "error": None,
            "last_fetched": 0.0,
        }
        self.matches: list[dict] = []
        self.download_state = {
            "running": False,
            "done": 0,
            "total": 0,
            "current_label": "",
            "file_pct": 0,
            "downloaded_mb": 0.0,
            "total_mb": 0.0,
            "status_line": "",
            "error": None,
            "completed_files": [],
            "failed": [],
            "cancelled": False,
        }
        self._load_saved_session()

    def _session_path(self) -> str:
        return os.path.join(get_app_data_dir(), "steam_web_session.bin")

    def _load_saved_session(self) -> None:
        p = self._session_path()
        if not os.path.isfile(p):
            return
        try:
            with open(p, "rb") as f:
                enc = f.read()
            raw = dpapi_decrypt(enc)
            data = json.loads(raw.decode("utf-8"))
            if data.get("steamid64") and (data.get("steam_login_secure") or data.get("refresh_token")):
                self._session = data
        except Exception as ex:
            app_log(f"Could not load saved Steam Sync session (re-sign-in needed): {ex}")
            self._session = None

    def _save_session(self, data: dict) -> None:
        raw = json.dumps(data, ensure_ascii=False).encode("utf-8")
        enc = dpapi_encrypt(raw)
        p = self._session_path()
        tmp = p + ".tmp"
        with open(tmp, "wb") as f:
            f.write(enc)
        os.replace(tmp, p)
        self._session = data

    def sign_out(self) -> None:
        self._auth_cancel.set()
        p = self._session_path()
        if os.path.isfile(p):
            try:
                os.remove(p)
            except OSError:
                pass
        with self.lock:
            self._session = None
            self.matches = []
            self.auth_state = {
                "active": False,
                "phase": "idle",
                "qr_matrix": [],
                "message": "Signed out.",
                "error": None,
            }
            self.fetch_state = {"running": False, "message": "", "error": None, "last_fetched": 0.0}

    def is_downloading(self) -> bool:
        with self.lock:
            return bool(self.download_state["running"])

    def get_state(self, existing_demo_names: set[str] | None = None) -> dict:
        with self.lock:
            sess = dict(self._session) if self._session else None
            auth = dict(self.auth_state)
            fetch = dict(self.fetch_state)
            dl = dict(self.download_state)
            matches = [dict(m) for m in self.matches]

        if existing_demo_names is not None and matches:
            ex_low = [n.lower() for n in existing_demo_names]
            for m in matches:
                fk = (m.get("file_key") or "").lower()
                if fk:
                    m["already_downloaded"] = any(fk in nm for nm in ex_low)

        return {
            "signed_in": bool(sess),
            "steamid64": sess.get("steamid64", "") if sess else "",
            "account_name": sess.get("account_name", "") if sess else "",
            "auth": auth,
            "fetch": fetch,
            "download": dl,
            "matches": matches,
        }

    # ---------- QR LOGIN ----------

    def start_qr_login(self, on_signed_in=None) -> None:
        with self.lock:
            if self.auth_state["active"]:
                return
            self._auth_cancel.clear()
            self.auth_state = {
                "active": True,
                "phase": "waiting_qr",
                "qr_matrix": [],
                "message": "Requesting Steam Mobile QR code...",
                "error": None,
            }

        def worker():
            try:
                qr_info = begin_qr_auth_session()
                client_id = qr_info["client_id"]
                request_id = qr_info["request_id"]
                interval = qr_info["interval"]
                matrix = encode_qr_matrix(qr_info["challenge_url"])
                with self.lock:
                    self.auth_state.update({
                        "phase": "waiting_qr",
                        "qr_matrix": matrix,
                        "message": "Open Steam Mobile App -> tap the QR scanner icon -> scan & approve.",
                        "error": None,
                    })

                deadline = time.time() + 180.0
                while not self._auth_cancel.is_set() and time.time() < deadline:
                    # Wait `interval` seconds in responsive 0.25s slices
                    t_end = time.time() + interval
                    while time.time() < t_end:
                        if self._auth_cancel.is_set():
                            break
                        time.sleep(0.25)
                    if self._auth_cancel.is_set():
                        break

                    resp, eresult = poll_qr_auth_session(client_id, request_id)
                    if eresult not in (1, 0):
                        raise RuntimeError(f"Steam QR session expired or rejected (EResult={eresult}).")

                    # Valve rotates challenge_url periodically while waiting
                    if resp.get("new_client_id") and resp.get("new_challenge_url"):
                        client_id = str(resp["new_client_id"])
                        new_mat = encode_qr_matrix(str(resp["new_challenge_url"]))
                        with self.lock:
                            self.auth_state["qr_matrix"] = new_mat

                    if resp.get("had_remote_interaction"):
                        with self.lock:
                            self.auth_state["message"] = "QR scanned! Tap 'Sign In' on your phone to confirm..."

                    refresh_tok = resp.get("refresh_token")
                    if refresh_tok:
                        access_tok = str(resp.get("access_token") or "")
                        account_name = str(resp.get("account_name") or "")
                        with self.lock:
                            self.auth_state.update({
                                "phase": "finalizing",
                                "qr_matrix": [],
                                "message": "Finalizing Steam Community session...",
                            })
                        web_sess = finalize_steam_web_session(
                            refresh_token=str(refresh_tok),
                            access_token=access_tok,
                        )
                        sess_record = {
                            "steamid64": web_sess["steamid64"],
                            "account_name": account_name or web_sess["steamid64"],
                            "refresh_token": str(refresh_tok),
                            "steam_login_secure": web_sess["steam_login_secure"],
                            "sessionid": web_sess["sessionid"],
                            "saved_at": time.time(),
                        }
                        self._save_session(sess_record)
                        app_log(f"Steam Sync signed in via QR (SteamID64={sess_record['steamid64']})")
                        with self.lock:
                            self.auth_state = {
                                "active": False,
                                "phase": "signed_in",
                                "qr_matrix": [],
                                "message": f"Signed in as {sess_record['account_name']}.",
                                "error": None,
                            }
                        if on_signed_in:
                            on_signed_in()
                        return

                with self.lock:
                    if self._auth_cancel.is_set():
                        self.auth_state = {
                            "active": False,
                            "phase": "cancelled",
                            "qr_matrix": [],
                            "message": "Sign-in cancelled.",
                            "error": None,
                        }
                    else:
                        self.auth_state = {
                            "active": False,
                            "phase": "error",
                            "qr_matrix": [],
                            "message": "QR code timed out — click 'Sign In with Steam QR' to try again.",
                            "error": "QR code timed out.",
                        }
            except Exception as ex:
                app_log(f"Steam QR sign-in error: {ex}")
                with self.lock:
                    self.auth_state = {
                        "active": False,
                        "phase": "error",
                        "qr_matrix": [],
                        "message": f"Error: {ex}",
                        "error": str(ex),
                    }

        threading.Thread(target=worker, daemon=True).start()

    def cancel_qr_login(self) -> None:
        self._auth_cancel.set()

    # ---------- MATCH HISTORY FETCH ----------

    def _gcpd_get(self, url: str, session: dict) -> tuple[str, str]:
        """GET a steamcommunity.com URL with steamLoginSecure + sessionid cookies. Returns (final_url, text)."""
        cookie_hdr = f"steamLoginSecure={session['steam_login_secure']}; sessionid={session['sessionid']}; Steam_Language=english"
        req = urllib.request.Request(
            url,
            headers={
                "User-Agent": _UA,
                "Cookie": cookie_hdr,
                "Accept-Language": "en-US,en;q=0.9",
                "Referer": "https://steamcommunity.com/",
            },
        )
        with urllib.request.urlopen(req, timeout=20) as resp:
            final_url = resp.geturl()
            text = resp.read().decode("utf-8", errors="replace")
            return final_url, text

    def _is_login_wall(self, final_url: str, text: str) -> bool:
        low_u = (final_url or "").lower()
        if "/login/" in low_u or "login.steampowered.com" in low_u:
            return True
        if "csgo_scoreboard_inner_left" not in text and ("steam_login" in text.lower() or "Sign in to Steam" in text):
            return True
        return False

    def _refresh_web_cookie(self) -> dict:
        with self.lock:
            sess = dict(self._session) if self._session else None
        if not sess or not sess.get("refresh_token"):
            raise RuntimeError("Steam session expired — please sign in with Steam QR again.")
        web_sess = finalize_steam_web_session(
            refresh_token=sess["refresh_token"],
            steamid64=sess.get("steamid64", ""),
        )
        sess["steam_login_secure"] = web_sess["steam_login_secure"]
        sess["sessionid"] = web_sess["sessionid"]
        sess["saved_at"] = time.time()
        self._save_session(sess)
        return sess

    def start_fetch_matches(
        self,
        tabs: list[str] | None = None,
        pages_per_tab: int = 2,
        existing_demo_names_fn=None,
    ) -> None:
        with self.lock:
            if not self._session:
                raise RuntimeError("Sign in with Steam QR first.")
            if self.fetch_state["running"]:
                return
            self.fetch_state = {
                "running": True,
                "message": "Fetching recent CS2 match history from Steam...",
                "error": None,
                "last_fetched": self.fetch_state.get("last_fetched", 0.0),
            }

        req_tabs = [t for t in (tabs or ["premier", "competitive", "wingman"]) if t in GCPD_TABS]
        if not req_tabs:
            req_tabs = ["premier", "competitive"]
        max_pages = max(1, min(4, int(pages_per_tab or 2)))

        def worker():
            try:
                with self.lock:
                    sess = dict(self._session) if self._session else None
                if not sess:
                    raise RuntimeError("Not signed in.")

                existing_names = existing_demo_names_fn() if existing_demo_names_fn else set()
                all_by_id: dict[str, dict] = {}
                refreshed_once = False

                for tab_id in req_tabs:
                    tab_param, mode_lbl = GCPD_TABS[tab_id]
                    with self.lock:
                        self.fetch_state["message"] = f"Fetching {mode_lbl} matches from Steam..."

                    url = f"https://steamcommunity.com/profiles/{sess['steamid64']}/gcpd/730?tab={tab_param}&l=english"
                    final_url, html_text = self._gcpd_get(url, sess)
                    if self._is_login_wall(final_url, html_text):
                        if not refreshed_once:
                            with self.lock:
                                self.fetch_state["message"] = "Refreshing Steam session cookie..."
                            sess = self._refresh_web_cookie()
                            refreshed_once = True
                            final_url, html_text = self._gcpd_get(url, sess)
                        if self._is_login_wall(final_url, html_text):
                            raise RuntimeError("Steam session expired. Click 'Sign Out' and scan Steam QR again.")

                    page_sid = _extract_session_id(html_text) or sess["sessionid"]
                    parsed = parse_gcpd_match_history(
                        html_text,
                        default_mode=mode_lbl,
                        my_steamid64=sess["steamid64"],
                        existing_demo_names=existing_names,
                    )
                    for m in parsed:
                        all_by_id[m["match_id"]] = m

                    cont = _extract_continue_token(html_text)
                    page = 1
                    while cont and page < max_pages:
                        page += 1
                        with self.lock:
                            self.fetch_state["message"] = f"Fetching {mode_lbl} matches (page {page})..."
                        ajax_url = (
                            f"https://steamcommunity.com/profiles/{sess['steamid64']}/gcpd/730?"
                            + urllib.parse.urlencode({
                                "ajax": "1",
                                "tab": tab_param,
                                "continue_token": cont,
                                "sessionid": page_sid,
                                "l": "english",
                            })
                        )
                        try:
                            _, raw_json = self._gcpd_get(ajax_url, sess)
                            j = json.loads(raw_json)
                            if not j.get("success") or not j.get("html"):
                                break
                            more = parse_gcpd_match_history(
                                j["html"],
                                default_mode=mode_lbl,
                                my_steamid64=sess["steamid64"],
                                existing_demo_names=existing_names,
                            )
                            for m in more:
                                all_by_id[m["match_id"]] = m
                            cont = str(j.get("continue_token") or "").strip()
                        except Exception:
                            break

                merged = sorted(all_by_id.values(), key=lambda x: (x.get("epoch", 0.0), x["match_id"]), reverse=True)
                avail_cnt = sum(1 for m in merged if not m["expired"] and not m["already_downloaded"])
                with self.lock:
                    self.matches = merged
                    self.fetch_state = {
                        "running": False,
                        "message": f"Loaded {len(merged)} match(es) — {avail_cnt} available to download.",
                        "error": None,
                        "last_fetched": time.time(),
                    }
                app_log(f"Steam Sync fetched {len(merged)} matches ({avail_cnt} new downloadable).")
            except Exception as ex:
                app_log(f"Steam Sync fetch error: {ex}")
                with self.lock:
                    self.fetch_state = {
                        "running": False,
                        "message": f"Fetch failed: {ex}",
                        "error": str(ex),
                        "last_fetched": self.fetch_state.get("last_fetched", 0.0),
                    }

        threading.Thread(target=worker, daemon=True).start()

    # ---------- SELECTIVE DEMO DOWNLOADER ----------

    def start_download(
        self,
        match_ids: list[str],
        csgo_dir: str | None,
        on_complete=None,
    ) -> int:
        wanted = {str(mid) for mid in (match_ids or []) if mid}
        with self.lock:
            if self.download_state["running"]:
                raise RuntimeError("A demo download batch is already running.")
            selected = [
                dict(m) for m in self.matches
                if m["match_id"] in wanted and m.get("demo_url") and not m.get("expired")
            ]
            if not selected:
                raise ValueError("Select at least one downloadable match.")
            self._dl_cancel.clear()
            self.download_state = {
                "running": True,
                "done": 0,
                "total": len(selected),
                "current_label": "",
                "file_pct": 0,
                "downloaded_mb": 0.0,
                "total_mb": 0.0,
                "status_line": f"Starting download of {len(selected)} demo(s)...",
                "error": None,
                "completed_files": [],
                "failed": [],
                "cancelled": False,
            }

        using_replays = bool(csgo_dir and os.path.isdir(csgo_dir))
        dest_dir = os.path.join(csgo_dir, "replays") if using_replays else os.path.join(get_app_data_dir(), "downloaded_demos")
        os.makedirs(dest_dir, exist_ok=True)

        def worker():
            completed: list[str] = []
            failed: list[str] = []
            try:
                for idx, m in enumerate(selected):
                    if self._dl_cancel.is_set():
                        break
                    label = f"{m['map_display']} ({m.get('date_local', '')})"
                    url = m["demo_url"]
                    parsed_u = urllib.parse.urlparse(url)
                    if not _REPLAY_HOST_RE.match(parsed_u.hostname or ""):
                        failed.append(f"{label}: Refused non-Valve replay host")
                        continue

                    out_path = os.path.join(dest_dir, m["suggested_filename"])
                    if os.path.isfile(out_path) and os.path.getsize(out_path) > 1024:
                        completed.append(out_path)
                        with self.lock:
                            self.download_state["done"] = idx + 1
                            self.download_state["completed_files"] = list(completed)
                        continue

                    bz2_tmp = out_path + ".bz2.part"
                    dem_tmp = out_path + ".part"
                    with self.lock:
                        self.download_state.update({
                            "current_label": label,
                            "file_pct": 0,
                            "downloaded_mb": 0.0,
                            "total_mb": 0.0,
                            "status_line": f"[{idx + 1}/{len(selected)}] Downloading {label}...",
                        })

                    try:
                        # Valve replay servers serve .dem.bz2 over http:// (try alternate scheme if needed)
                        alt_url = url.replace("http://", "https://", 1) if url.startswith("http://") else url.replace("https://", "http://", 1)
                        resp = None
                        last_err = None
                        for candidate in (url, alt_url):
                            try:
                                req = urllib.request.Request(candidate, headers={"User-Agent": _UA})
                                resp = urllib.request.urlopen(req, timeout=30)
                                break
                            except Exception as e:
                                last_err = e
                        if resp is None:
                            raise RuntimeError(f"Download failed: {last_err}")

                        with resp:
                            total_b = int(resp.headers.get("Content-Length") or 0)
                            got_b = 0
                            with open(bz2_tmp, "wb") as f_bz:
                                while True:
                                    if self._dl_cancel.is_set():
                                        raise InterruptedError("Cancelled by user")
                                    chunk = resp.read(256 * 1024)
                                    if not chunk:
                                        break
                                    f_bz.write(chunk)
                                    got_b += len(chunk)
                                    pct = int((got_b / total_b) * 85) if total_b > 0 else 40
                                    with self.lock:
                                        self.download_state["file_pct"] = pct
                                        self.download_state["downloaded_mb"] = round(got_b / (1024 * 1024), 1)
                                        self.download_state["total_mb"] = round(total_b / (1024 * 1024), 1)

                        # Decompress .dem.bz2 and verify Source 2 header
                        with self.lock:
                            self.download_state["file_pct"] = 90
                            self.download_state["status_line"] = f"[{idx + 1}/{len(selected)}] Extracting {label}..."

                        with bz2.open(bz2_tmp, "rb") as src, open(dem_tmp, "wb") as dst:
                            first = src.read(1024 * 1024)
                            if len(first) < 8 or first[:8] != b"PBDEMS2\x00":
                                raise ValueError("Downloaded file is not a valid CS2 Source 2 (.dem) replay.")
                            dst.write(first)
                            while True:
                                if self._dl_cancel.is_set():
                                    raise InterruptedError("Cancelled by user")
                                blk = src.read(1024 * 1024)
                                if not blk:
                                    break
                                dst.write(blk)

                        os.replace(dem_tmp, out_path)
                        if m.get("epoch", 0) > 0:
                            try:
                                os.utime(out_path, (m["epoch"], m["epoch"]))
                            except OSError:
                                pass
                        completed.append(out_path)
                        app_log(f"Steam Sync downloaded & extracted {os.path.basename(out_path)}")

                        with self.lock:
                            for mm in self.matches:
                                if mm["match_id"] == m["match_id"]:
                                    mm["already_downloaded"] = True
                            self.download_state["done"] = idx + 1
                            self.download_state["file_pct"] = 100
                            self.download_state["completed_files"] = list(completed)
                    except InterruptedError:
                        break
                    except Exception as ex:
                        failed.append(f"{label}: {ex}")
                        app_log(f"Steam Sync demo failed ({label}): {ex}")
                        with self.lock:
                            self.download_state["done"] = idx + 1
                            self.download_state["failed"] = list(failed)
                    finally:
                        for tmp_f in (bz2_tmp, dem_tmp):
                            if os.path.exists(tmp_f):
                                try:
                                    os.remove(tmp_f)
                                except OSError:
                                    pass

                cancelled = self._dl_cancel.is_set()
                if cancelled:
                    summary = f"Cancelled ({len(completed)} downloaded)."
                elif failed:
                    summary = f"Downloaded {len(completed)}/{len(selected)} demo(s) ({len(failed)} failed)."
                else:
                    summary = f"Downloaded {len(completed)} demo(s) into replays/."

                with self.lock:
                    self.download_state.update({
                        "running": False,
                        "cancelled": cancelled,
                        "status_line": summary,
                        "completed_files": list(completed),
                        "failed": list(failed),
                    })
                if completed and on_complete:
                    on_complete(completed, using_replays)
            except Exception as ex:
                with self.lock:
                    self.download_state.update({
                        "running": False,
                        "error": str(ex),
                        "status_line": f"Error: {ex}",
                    })

        threading.Thread(target=worker, daemon=True).start()
        return len(selected)

    def cancel_download(self) -> None:
        self._dl_cancel.set()


def collect_existing_demo_names(csgo_dir: str | None, extra_demos: list[str] | None = None) -> set[str]:
    """Return basenames of all locally available CS2 .dem files (replays + extra_demos + downloaded_demos)."""
    names: set[str] = set()
    if csgo_dir:
        rdir = os.path.join(csgo_dir, "replays")
        if os.path.isdir(rdir):
            for fp in glob.glob(os.path.join(rdir, "*.dem")):
                names.add(os.path.basename(fp))
    dl_dir = os.path.join(get_app_data_dir(), "downloaded_demos")
    if os.path.isdir(dl_dir):
        for fp in glob.glob(os.path.join(dl_dir, "*.dem")):
            names.add(os.path.basename(fp))
    for fp in extra_demos or []:
        if fp:
            names.add(os.path.basename(fp))
    return names
