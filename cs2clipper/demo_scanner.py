"""Enhanced CS2 Source 2 (.dem) parser & multi-demo scanner with exact player, team, and clutch tracking.

Key capabilities:
- Full Source 2 userinfo tracking across DEM_StringTables (cmd 6), DEM_FullPacket (cmd 13),
  CSVCMsg_CreateStringTable (msg 44), CSVCMsg_UpdateStringTable (msg 45), player_connect, and player_changename
- Time-indexed per-slot player history so BOTs/disconnects/substitutes never erase human players
- Fast event-ID pre-filtering (~3-4x faster cold parsing by skipping 98% of non-kill events)
- Works with Valve MM, Premier, FACEIT, ESEA, and external .dem files (resets round numbering on match start)
- Uses bundled 64-bit snappy.dll with pure-Python Snappy fallback (zero compiler dependencies)
- Accurate per-round teams (JSON-cache-safe int keys), teamkill exclusion, and T/CT 1vX clutch verification
- Unicode NFKD name normalization so stylized fonts (e.g. '𝐨𝐳𝐢𝐤𝐮𝐫𝐚') match plain text searches
"""

import concurrent.futures
import ctypes
import datetime
import glob
import hashlib
import json
import os
import struct
import unicodedata
from collections import defaultdict

from .cs2_env import STEAMID64_BASE, get_bundle_root
from .presets import get_app_data_dir

_SNAPPY = None
_SNAPPY_TRIED = False

INVALID_SLOT = 65535

KEEP_EVENTS = {
    "round_prestart",
    "round_freeze_end",
    "round_officially_ended",
    "round_end",
    "round_announce_match_start",
    "player_death",
    "player_team",
    "player_spawn",
    "player_connect",
    "player_info",
    "player_changename",
    "bomb_planted",
    "bomb_defused",
    "bomb_exploded",
    "cs_win_panel_match",
    # Action events for smart dynamic lead/tail padding & dead-gap detection
    "weapon_fire",
    "player_hurt",
    "player_blind",
    "flashbang_detonate",
    "smokegrenade_detonate",
    "hegrenade_detonate",
    "inferno_startburn",
}

WEAPON_DISPLAY = {
    "ak47": "AK-47",
    "m4a1": "M4A4",
    "m4a1_silencer": "M4A1-S",
    "awp": "AWP",
    "ssg08": "Scout",
    "deagle": "Deagle",
    "usp_silencer": "USP-S",
    "glock": "Glock-18",
    "hkp2000": "P2000",
    "p250": "P250",
    "fiveseven": "Five-SeveN",
    "tec9": "Tec-9",
    "cz75a": "CZ75-Auto",
    "elite": "Dualies",
    "revolver": "R8",
    "galilar": "Galil AR",
    "famas": "FAMAS",
    "aug": "AUG",
    "sg556": "SG 553",
    "mp9": "MP9",
    "mac10": "MAC-10",
    "mp7": "MP7",
    "mp5sd": "MP5-SD",
    "ump45": "UMP-45",
    "p90": "P90",
    "bizon": "PP-Bizon",
    "xm1014": "XM1014",
    "mag7": "MAG-7",
    "nova": "Nova",
    "sawedoff": "Sawed-Off",
    "negev": "Negev",
    "m249": "M249",
    "scar20": "SCAR-20",
    "g3sg1": "G3SG1",
    "hegrenade": "HE Grenade",
    "inferno": "Molotov",
    "taser": "Zeus",
    "knife": "Knife",
}


def normalize_name(text: str) -> str:
    """Fold stylized Unicode characters (e.g. mathematical bold '𝐨𝐳𝐢𝐤𝐮𝐫𝐚') to plain lowercase for search."""
    if not text:
        return ""
    decomposed = unicodedata.normalize("NFKD", str(text))
    stripped = "".join(ch for ch in decomposed if not unicodedata.combining(ch))
    return stripped.lower().strip()


def format_weapon(raw: str) -> str:
    if not raw:
        return "Unknown"
    if raw.startswith("knife") or raw == "bayonet":
        return "Knife"
    return WEAPON_DISPLAY.get(raw, raw.upper())


def format_map(raw: str) -> str:
    if not raw:
        return "Unknown"
    clean = raw.replace("de_", "").replace("cs_", "")
    return clean.capitalize()


def _load_snappy():
    global _SNAPPY, _SNAPPY_TRIED
    if _SNAPPY_TRIED:
        return _SNAPPY
    _SNAPPY_TRIED = True
    dll_path = os.path.join(get_bundle_root(), "bin", "snappy.dll")
    if os.path.isfile(dll_path):
        try:
            lib = ctypes.CDLL(dll_path)
            lib.snappy_uncompressed_length.argtypes = [ctypes.c_char_p, ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t)]
            lib.snappy_uncompressed_length.restype = ctypes.c_int
            lib.snappy_decompress.argtypes = [ctypes.c_char_p, ctypes.c_size_t, ctypes.c_char_p, ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t)]
            lib.snappy_decompress.restype = ctypes.c_int
            _SNAPPY = lib
        except Exception:
            _SNAPPY = None
    return _SNAPPY


def _pure_python_snappy_decompress(data: bytes) -> bytes:
    """Fallback pure-Python Snappy decompressor if snappy.dll cannot be loaded."""
    pos = 0
    n = len(data)
    ulen = 0
    shift = 0
    while pos < n:
        b = data[pos]
        pos += 1
        ulen |= (b & 0x7F) << shift
        if not (b & 0x80):
            break
        shift += 7
    out = bytearray()
    while pos < n:
        tag = data[pos]
        pos += 1
        ttype = tag & 0x03
        if ttype == 0:
            length = tag >> 2
            if length < 60:
                length += 1
            else:
                extra = length - 59
                length = int.from_bytes(data[pos:pos + extra], "little") + 1
                pos += extra
            out.extend(data[pos:pos + length])
            pos += length
        else:
            if ttype == 1:
                length = ((tag >> 2) & 0x07) + 4
                offset = ((tag & 0xE0) << 3) | data[pos]
                pos += 1
            elif ttype == 2:
                length = (tag >> 2) + 1
                offset = int.from_bytes(data[pos:pos + 2], "little")
                pos += 2
            else:
                length = (tag >> 2) + 1
                offset = int.from_bytes(data[pos:pos + 4], "little")
                pos += 4
            start = len(out) - offset
            if offset >= length:
                out.extend(out[start:start + length])
            else:
                for i in range(length):
                    out.append(out[start + i])
    return bytes(out)


def decompress_snappy(data: bytes) -> bytes:
    lib = _load_snappy()
    if lib is not None:
        ulen = ctypes.c_size_t(0)
        r = lib.snappy_uncompressed_length(data, len(data), ctypes.byref(ulen))
        if r >= 0:
            out_buf = ctypes.create_string_buffer(ulen.value)
            out_len = ctypes.c_size_t(0)
            r = lib.snappy_decompress(data, len(data), out_buf, ulen.value, ctypes.byref(out_len))
            if r == 0:
                return out_buf.raw[:out_len.value]
    return _pure_python_snappy_decompress(data)


def _read_varint(buf: bytes, pos: int):
    result = 0
    shift = 0
    while True:
        b = buf[pos]
        pos += 1
        result |= (b & 0x7F) << shift
        if not (b & 0x80):
            return result, pos
        shift += 7


def _parse_protobuf(data: bytes):
    pos = 0
    n = len(data)
    fields = []
    while pos < n:
        tag, pos = _read_varint(data, pos)
        field_num = tag >> 3
        wire_type = tag & 0x7
        if wire_type == 0:
            val, pos = _read_varint(data, pos)
            fields.append((field_num, wire_type, val))
        elif wire_type == 1:
            if pos + 8 > n:
                break
            val = struct.unpack_from("<Q", data, pos)[0]
            pos += 8
            fields.append((field_num, wire_type, val))
        elif wire_type == 2:
            length, pos = _read_varint(data, pos)
            val = data[pos:pos + length]
            pos += length
            fields.append((field_num, wire_type, val))
        elif wire_type == 5:
            if pos + 4 > n:
                break
            val = struct.unpack_from("<I", data, pos)[0]
            pos += 4
            fields.append((field_num, wire_type, val))
        else:
            break
    return fields


class _BitReader:
    def __init__(self, data: bytes):
        self.data = data
        self.bitpos = 0
        self.nbits = len(data) * 8

    def remaining_bits(self):
        return self.nbits - self.bitpos

    def read_bits(self, n: int) -> int:
        if n == 0:
            return 0
        val = 0
        bits_read = 0
        data = self.data
        bp = self.bitpos
        while bits_read < n:
            byte_idx = bp >> 3
            bit_off = bp & 7
            take = min(n - bits_read, 8 - bit_off)
            chunk = (data[byte_idx] >> bit_off) & ((1 << take) - 1)
            val |= chunk << bits_read
            bp += take
            bits_read += take
        self.bitpos = bp
        return val

    def read_ubitvar(self) -> int:
        ret = self.read_bits(6)
        sel = ret & 48
        if sel == 16:
            ret = (ret & 15) | (self.read_bits(4) << 4)
        elif sel == 32:
            ret = (ret & 15) | (self.read_bits(8) << 4)
        elif sel == 48:
            ret = (ret & 15) | (self.read_bits(28) << 4)
        return ret

    def read_varuint32(self) -> int:
        result = 0
        shift = 0
        while True:
            b = self.read_bits(8)
            result |= (b & 0x7F) << shift
            if not (b & 0x80):
                return result
            shift += 7

    def read_bytes(self, n: int) -> bytes:
        if (self.bitpos & 7) == 0:
            byte_idx = self.bitpos >> 3
            self.bitpos += n * 8
            return self.data[byte_idx:byte_idx + n]
        out = bytearray(n)
        for i in range(n):
            out[i] = self.read_bits(8)
        return bytes(out)

    def read_cstring(self) -> str:
        out = bytearray()
        while self.remaining_bits() >= 8:
            b = self.read_bits(8)
            if b == 0:
                break
            out.append(b)
        return out.decode("utf-8", errors="replace")


def _parse_player_info(raw: bytes) -> dict:
    info = {}
    for fn, wt, val in _parse_protobuf(raw):
        if fn == 1 and wt == 2:
            info["name"] = val.decode("utf-8", errors="replace")
        elif fn == 2 and wt in (0, 1):
            info["xuid"] = val
        elif fn == 3 and wt == 0:
            info["userid"] = val
        elif fn == 4 and wt in (0, 1):
            info["steamid"] = val
        elif fn == 5 and wt == 0:
            info["fakeplayer"] = bool(val)
        elif fn == 6 and wt == 0:
            info["ishltv"] = bool(val)
    return info


def _decode_string_table_entries(
    data: bytes,
    num_entries: int,
    fixed_size: bool,
    ud_bits: int,
    flags: int,
    varint_bc: bool,
) -> list[tuple[int, str | None, bytes | None]]:
    """Decode Source 2 CSVCMsg_CreateStringTable / CSVCMsg_UpdateStringTable bit-packed entries."""
    br = _BitReader(data)
    idx = -1
    history: list[str] = []
    results = []
    for _ in range(num_entries):
        if br.remaining_bits() < 3:
            break
        if br.read_bits(1):
            idx += 1
        else:
            idx += br.read_varuint32() + 2
        key = None
        if br.read_bits(1):
            if br.read_bits(1):
                hpos = br.read_bits(5)
                hlen = br.read_bits(5)
                base = history[hpos][:hlen] if hpos < len(history) else ""
                key = base + br.read_cstring()
            else:
                key = br.read_cstring()
            history.append(key)
            if len(history) > 32:
                history.pop(0)
        val = None
        if br.read_bits(1):
            if fixed_size:
                nbytes = (ud_bits + 7) // 8
                if br.remaining_bits() >= nbytes * 8:
                    val = br.read_bytes(nbytes)
            else:
                is_comp = bool(br.read_bits(1)) if (flags & 1) else False
                nbytes = br.read_ubitvar() if varint_bc else br.read_bits(17)
                if br.remaining_bits() >= nbytes * 8:
                    val = br.read_bytes(nbytes)
                    if is_comp and val:
                        try:
                            val = decompress_snappy(val)
                        except Exception:
                            pass
        results.append((idx, key, val))
    return results


def _is_valid_slot(slot) -> bool:
    return isinstance(slot, int) and 0 <= slot < 64


class _PlayerRosterTracker:
    """Time-indexed player slot tracker that never loses human players to BOT/disconnect overwrites."""

    def __init__(self):
        # slot -> list of (tick, entry_dict)
        self.slot_history: dict[int, list[tuple[int, dict]]] = defaultdict(list)
        # xuid_str -> merged player summary
        self.by_id: dict[str, dict] = {}

    def record(self, slot: int, pinfo: dict, tick: int):
        if not _is_valid_slot(slot) or not pinfo:
            return
        if pinfo.get("ishltv"):
            return
        name = (pinfo.get("name") or "").strip()
        if not name and not pinfo.get("xuid") and not pinfo.get("steamid"):
            return
        if name in ("DemoAutoRecorder", "DemoRecorder", "GOTV", "SourceTV"):
            return

        xuid = int(pinfo.get("xuid") or pinfo.get("steamid") or 0)
        fake = bool(pinfo.get("fakeplayer"))
        # Filter out Valve's fake GOTV/auto-recorder bots with non-user SteamIDs
        if fake and xuid == 0 and not name:
            return
        accountid = (xuid - STEAMID64_BASE) if xuid > STEAMID64_BASE else 0
        # Normalize tick (tick 4294967295 / 0xFFFFFFFF is initial pre-tick metadata -> treat as 0)
        eff_tick = 0 if tick >= 0x7FFFFFFF else max(0, int(tick))

        hist = self.slot_history[slot]
        # Never overwrite a known human player in this slot with a BOT/fakeplayer
        if fake and any(not prev_e["fakeplayer"] for _, prev_e in hist):
            return

        pid = str(xuid) if xuid > 0 else f"slot_{slot}_{name or 'bot'}"
        entry = {
            "slot": slot,
            "spec_slot": slot + 1,
            "name": name or f"slot_{slot}",
            "steamid64": str(xuid) if xuid > 0 else pid,
            "raw_xuid": xuid,
            "accountid": accountid,
            "fakeplayer": fake,
        }

        if hist and hist[-1][1]["steamid64"] == entry["steamid64"]:
            # Same player still in this slot: preserve newer non-empty name
            if name and hist[-1][1]["name"] != name:
                hist.append((eff_tick, entry))
        else:
            hist.append((eff_tick, entry))

        # Merge into demo-wide player summary (preserves all aliases used during match)
        if not fake or xuid > 0:
            if pid not in self.by_id:
                self.by_id[pid] = {
                    "slot": slot,
                    "spec_slot": slot + 1,
                    "name": entry["name"],
                    "aliases": [entry["name"]],
                    "steamid64": entry["steamid64"],
                    "accountid": accountid,
                    "fakeplayer": fake,
                    "slots": [slot],
                }
            else:
                cur = self.by_id[pid]
                if entry["name"] and entry["name"] not in cur["aliases"]:
                    cur["aliases"].append(entry["name"])
                    cur["name"] = entry["name"]
                if slot not in cur["slots"]:
                    cur["slots"].append(slot)
                cur["slot"] = slot
                cur["spec_slot"] = slot + 1
                if not fake:
                    cur["fakeplayer"] = False

    def record_name_change(self, slot: int, new_name: str, tick: int):
        if not _is_valid_slot(slot) or not new_name:
            return
        cur = self.resolve(slot, tick)
        if cur:
            updated = dict(cur)
            updated["name"] = new_name.strip()
            self.record(slot, {
                "name": updated["name"],
                "xuid": updated.get("raw_xuid", 0),
                "fakeplayer": updated.get("fakeplayer", False),
            }, tick)

    def resolve(self, slot: int, tick: int) -> dict | None:
        """Resolve which player occupied `slot` at `tick` (preferring human players over BOTs)."""
        hist = self.slot_history.get(slot)
        if not hist:
            return None
        chosen = None
        for t, entry in hist:
            if t <= tick:
                chosen = entry
            else:
                break
        if chosen is None:
            chosen = hist[0][1]
        return chosen

    def build_player_list(self) -> list[dict]:
        """Return deduplicated list of all players seen in this demo (preferring humans, preserving all)."""
        out = []
        seen_ids = set()
        for pid, p in sorted(self.by_id.items(), key=lambda kv: (kv[1]["fakeplayer"], kv[1]["slot"])):
            seen_ids.add(pid)
            out.append(p)
        # Include any slot-only entries (e.g. bots that somehow had no xuid) if not already added
        for slot, hist in sorted(self.slot_history.items()):
            for _, e in hist:
                if e["steamid64"] not in seen_ids:
                    seen_ids.add(e["steamid64"])
                    out.append({
                        "slot": slot,
                        "spec_slot": slot + 1,
                        "name": e["name"],
                        "aliases": [e["name"]],
                        "steamid64": e["steamid64"],
                        "accountid": e["accountid"],
                        "fakeplayer": e["fakeplayer"],
                        "slots": [slot],
                    })
        return out


def _parse_string_tables(data: bytes, roster: _PlayerRosterTracker, tick: int):
    for fn, wt, val in _parse_protobuf(data):
        if fn == 1 and wt == 2:
            tname = None
            items = []
            for tfn, twt, tval in _parse_protobuf(val):
                if tfn == 1 and twt == 2:
                    tname = tval.decode("utf-8", errors="replace")
                elif tfn == 2 and twt == 2:
                    items.append(tval)
            if tname == "userinfo":
                for it in items:
                    slot = None
                    pdata = None
                    for ifn, iwt, ival in _parse_protobuf(it):
                        if ifn == 1 and iwt == 2:
                            slot = ival.decode("utf-8", errors="replace")
                        elif ifn == 2 and iwt == 2:
                            pdata = ival
                    if slot is not None and slot.isdigit() and pdata:
                        pinfo = _parse_player_info(pdata)
                        if pinfo:
                            roster.record(int(slot), pinfo, tick)


def _parse_game_event_list(data: bytes, event_schemas: dict, keep_eids: set):
    for fn, wt, val in _parse_protobuf(data):
        if fn == 1 and wt == 2:
            eid = None
            ename = None
            keys = []
            for dfn, dwt, dval in _parse_protobuf(val):
                if dfn == 1:
                    eid = dval
                elif dfn == 2:
                    ename = dval.decode("utf-8", errors="replace")
                elif dfn == 3 and dwt == 2:
                    ktype = None
                    kname = None
                    for kfn, kwt, kval in _parse_protobuf(dval):
                        if kfn == 1:
                            ktype = kval
                        elif kfn == 2:
                            kname = kval.decode("utf-8", errors="replace")
                    keys.append((ktype, kname))
            if eid is not None:
                event_schemas[eid] = (ename, keys)
                if ename in KEEP_EVENTS:
                    keep_eids.add(eid)


def _peek_game_event_id(data: bytes) -> int | None:
    """Fast-path check of field 2 (eventid) in CMsgSource1LegacyGameEvent without decoding keys."""
    pos = 0
    n = len(data)
    while pos < n:
        tag, pos = _read_varint(data, pos)
        fn = tag >> 3
        wt = tag & 0x7
        if fn == 2 and wt == 0:
            val, _ = _read_varint(data, pos)
            return val
        if wt == 0:
            _, pos = _read_varint(data, pos)
        elif wt == 1:
            pos += 8
        elif wt == 2:
            length, pos = _read_varint(data, pos)
            pos += length
        elif wt == 5:
            pos += 4
        else:
            break
    return None


def _parse_game_event(data: bytes, event_schemas: dict):
    eid = None
    ename = None
    vals = []
    for fn, wt, val in _parse_protobuf(data):
        if fn == 1 and wt == 2:
            ename = val.decode("utf-8", errors="replace")
        elif fn == 2 and wt == 0:
            eid = val
        elif fn == 3 and wt == 2:
            kval = None
            for kfn, kwt, kv in _parse_protobuf(val):
                if kfn == 2 and kwt == 2:
                    kval = kv.decode("utf-8", errors="replace")
                elif kfn == 3 and kwt == 5:
                    kval = struct.unpack("<f", struct.pack("<I", kv))[0]
                elif kfn in (4, 5, 6):
                    if kv >= (1 << 31):
                        kv -= (1 << 32)
                    kval = kv
                elif kfn == 7:
                    kval = bool(kv)
                elif kfn == 8:
                    kval = kv
            vals.append(kval)
    if eid in event_schemas:
        sname, skeys = event_schemas[eid]
        out = {}
        for i, (_, kname) in enumerate(skeys):
            if i < len(vals):
                out[kname] = vals[i]
        return sname, out
    return ename or str(eid), {}


def _process_packet_data(
    packet_bytes: bytes,
    tick: int,
    event_schemas: dict,
    keep_eids: set,
    events_out: list,
    roster: _PlayerRosterTracker,
    st_state: dict,
    meta_out: dict,
):
    br = _BitReader(packet_bytes)
    while br.remaining_bits() >= 16:
        msg_type = br.read_ubitvar()
        msg_size = br.read_varuint32()
        if br.remaining_bits() < msg_size * 8:
            break
        if msg_type == 40 and "protocol" not in meta_out:
            # CSVCMsg_ServerInfo -> field 1 is network protocol version (e.g. 14202)
            for fn, wt, val in _parse_protobuf(br.read_bytes(msg_size)):
                if fn == 1 and wt == 0:
                    meta_out["protocol"] = int(val)
                    break
        elif msg_type == 44:
            # CSVCMsg_CreateStringTable: track userinfo table ID & decode initial entries
            mb = br.read_bytes(msg_size)
            fmap = {f2: v2 for f2, _w2, v2 in _parse_protobuf(mb)}
            tname = fmap.get(1, b"").decode("utf-8", errors="replace") if isinstance(fmap.get(1), bytes) else ""
            tid = st_state["next_tid"]
            st_state["next_tid"] = tid + 1
            if tname == "userinfo":
                st_state["userinfo_tid"] = tid
                sd = fmap.get(7, b"")
                if fmap.get(9) and isinstance(sd, bytes) and sd:
                    try:
                        sd = decompress_snappy(sd)
                    except Exception:
                        sd = b""
                cfg = (
                    bool(fmap.get(3, 0)),
                    int(fmap.get(5, 0)),
                    int(fmap.get(6, 0)),
                    bool(fmap.get(10, 0)),
                )
                st_state["userinfo_cfg"] = cfg
                if isinstance(sd, bytes) and sd:
                    for idx, key, val_bytes in _decode_string_table_entries(sd, int(fmap.get(2, 0)), *cfg):
                        if val_bytes:
                            slot = int(key) if (key and key.isdigit()) else idx
                            roster.record(slot, _parse_player_info(val_bytes), tick)
        elif msg_type == 45:
            # CSVCMsg_UpdateStringTable: decode live userinfo updates (mid-match joins/reconnects/name changes)
            if st_state["userinfo_tid"] is None:
                br.bitpos += msg_size * 8
            else:
                mb = br.read_bytes(msg_size)
                fmap = {f2: v2 for f2, _w2, v2 in _parse_protobuf(mb)}
                if fmap.get(1) == st_state["userinfo_tid"] and st_state["userinfo_cfg"]:
                    sd = fmap.get(3, b"")
                    if isinstance(sd, bytes) and sd:
                        for idx, key, val_bytes in _decode_string_table_entries(
                            sd, int(fmap.get(2, 0)), *st_state["userinfo_cfg"]
                        ):
                            if val_bytes:
                                slot = int(key) if (key and key.isdigit()) else idx
                                roster.record(slot, _parse_player_info(val_bytes), tick)
        elif msg_type == 205:
            _parse_game_event_list(br.read_bytes(msg_size), event_schemas, keep_eids)
        elif msg_type == 207:
            mb = br.read_bytes(msg_size)
            # Fast-path skip ~98% of non-relevant game events (footsteps, weapon_fire, item_equip, etc.)
            eid = _peek_game_event_id(mb)
            if eid is not None and keep_eids and eid not in keep_eids:
                continue
            ename, ev = _parse_game_event(mb, event_schemas)
            if ename in KEEP_EVENTS:
                if ename in ("player_connect", "player_info"):
                    uid = ev.get("userid")
                    if _is_valid_slot(uid):
                        roster.record(uid, {
                            "name": ev.get("name", ""),
                            "xuid": ev.get("xuid") or 0,
                            "fakeplayer": bool(ev.get("bot")),
                        }, tick)
                elif ename == "player_changename":
                    uid = ev.get("userid")
                    if _is_valid_slot(uid):
                        roster.record_name_change(uid, ev.get("newname", ""), tick)
                else:
                    events_out.append((tick, ename, ev))
        else:
            br.bitpos += msg_size * 8


def _infer_rosters_by_round(rounds: list, player_team_events: list, all_slots: set):
    """Build per-round team assignments (2=T, 3=CT) using player_team + fallback kill-graph bipartition."""
    # Seed initial teams from first player_team oldteam (e.g. halftime swap gives exact 1st-half team!)
    team_at_start: dict[int, int] = {}
    for tick, ev in player_team_events:
        uid = ev.get("userid")
        old_t = ev.get("oldteam")
        new_t = ev.get("team")
        if _is_valid_slot(uid) and uid not in team_at_start:
            if old_t in (2, 3):
                team_at_start[uid] = old_t
            elif new_t in (2, 3) and tick < 500:
                team_at_start[uid] = new_t

    # Fallback: fill any remaining players using bipartite kill graph across rounds (strictly ignoring world 65535!)
    adj = defaultdict(lambda: defaultdict(int))
    for r in rounds:
        for k in r["kills"]:
            a, v = k["attacker_slot"], k["victim_slot"]
            if _is_valid_slot(a) and _is_valid_slot(v) and a != v:
                adj[a][v] += 1
                adj[v][a] += 1

    # Propagate known teams across strongest opposite-team links first (resilient against occasional teamkills)
    changed = True
    while changed:
        changed = False
        for v in sorted(all_slots):
            if v in team_at_start or not _is_valid_slot(v):
                continue
            votes = {2: 0, 3: 0}
            for u, cnt in adj[v].items():
                if u in team_at_start:
                    votes[5 - team_at_start[u]] += cnt
            if votes[2] != votes[3]:
                team_at_start[v] = 2 if votes[2] > votes[3] else 3
                changed = True

    if not team_at_start and all_slots:
        for seed in sorted(s for s in all_slots if _is_valid_slot(s)):
            if seed in team_at_start:
                continue
            team_at_start[seed] = 2
            q = [seed]
            while q:
                u = q.pop(0)
                for v in adj[u]:
                    if _is_valid_slot(v) and v not in team_at_start:
                        team_at_start[v] = 5 - team_at_start[u]
                        q.append(v)

    # Walk player_team events chronologically to compute exact team map at each round's start
    cur_teams = dict(team_at_start)
    pt_idx = 0
    pt_len = len(player_team_events)
    for r in rounds:
        t_ref = r["freeze_end_tick"] or r["prestart_tick"]
        while pt_idx < pt_len and player_team_events[pt_idx][0] <= t_ref:
            ev = player_team_events[pt_idx][1]
            uid = ev.get("userid")
            nt = ev.get("team")
            if _is_valid_slot(uid) and nt in (2, 3):
                cur_teams[uid] = nt
            pt_idx += 1
        r["teams"] = dict(cur_teams)


def _normalize_round_teams(teams_raw) -> dict[int, int]:
    """Ensure round['teams'] keys are ints even after JSON cache round-trip (JSON stringifies dict keys!)."""
    out = {}
    if isinstance(teams_raw, dict):
        for k, v in teams_raw.items():
            try:
                ki = int(k)
                if _is_valid_slot(ki) and v in (2, 3):
                    out[ki] = int(v)
            except (TypeError, ValueError):
                continue
    return out


def _normalize_round_actions(actions_raw) -> dict[int, list[int]]:
    """Ensure round['actions'] keys are ints and tick lists are sorted ints after JSON cache round-trip."""
    out = {}
    if isinstance(actions_raw, dict):
        for k, v in actions_raw.items():
            try:
                ki = int(k)
                if _is_valid_slot(ki) and isinstance(v, list):
                    out[ki] = [int(t) for t in v]
            except (TypeError, ValueError):
                continue
    return out


def _record_action(cur_round: dict, slot, tick_val: int):
    if not _is_valid_slot(slot):
        return
    acts = cur_round["actions"].setdefault(int(slot), [])
    if not acts or (tick_val - acts[-1]) >= 24:
        acts.append(int(tick_val))


def parse_demo_file(dem_path: str) -> dict:
    """Parse a single CS2 .dem file into structured match, player, and round data."""
    st = os.stat(dem_path)
    with open(dem_path, "rb") as f:
        buf = f.read()
    if len(buf) < 16 or buf[:8] != b"PBDEMS2\x00":
        raise ValueError("Not a valid CS2 Source 2 (.dem) replay.")

    pos = 16
    n = len(buf)
    roster = _PlayerRosterTracker()
    st_state = {"next_tid": 0, "userinfo_tid": None, "userinfo_cfg": None}
    event_schemas = {}
    keep_eids = set()
    events = []
    file_header = {}
    file_info = {}
    pkt_meta = {}

    while pos < n:
        try:
            cmd_raw, pos = _read_varint(buf, pos)
            tick, pos = _read_varint(buf, pos)
            size, pos = _read_varint(buf, pos)
        except IndexError:
            break
        if pos + size > n:
            break
        payload = buf[pos:pos + size]
        pos += size

        compressed = bool(cmd_raw & 0x40)
        cmd = cmd_raw & ~0x40
        if cmd not in (1, 2, 6, 7, 8, 13):
            continue
        if compressed:
            payload = decompress_snappy(payload)

        if cmd == 1:
            for fn, wt, val in _parse_protobuf(payload):
                file_header[fn] = val.decode("utf-8", errors="replace") if wt == 2 else val
        elif cmd == 2:
            for fn, wt, val in _parse_protobuf(payload):
                if fn == 1 and wt == 5:
                    file_info["playback_time"] = struct.unpack("<f", struct.pack("<I", val))[0]
                elif fn == 2:
                    file_info["playback_ticks"] = val
                elif fn == 3:
                    file_info["playback_frames"] = val
        elif cmd == 6:
            _parse_string_tables(payload, roster, tick)
        elif cmd in (7, 8):
            for fn, wt, val in _parse_protobuf(payload):
                if fn == 3 and wt == 2:
                    _process_packet_data(val, tick, event_schemas, keep_eids, events, roster, st_state, pkt_meta)
        elif cmd == 13:
            for fn, wt, val in _parse_protobuf(payload):
                if fn == 1 and wt == 2:
                    _parse_string_tables(val, roster, tick)
                elif fn == 2 and wt == 2:
                    for pfn, pwt, pval in _parse_protobuf(val):
                        if pfn == 3 and pwt == 2:
                            _process_packet_data(pval, tick, event_schemas, keep_eids, events, roster, st_state, pkt_meta)

    tickrate = (file_info["playback_ticks"] / file_info["playback_time"]) if file_info.get("playback_time") else 64.0
    if tickrate < 16 or tickrate > 256:
        tickrate = 64.0
    map_name = file_header.get(5, "unknown")

    player_list = roster.build_player_list()
    all_slots = set()
    for p in player_list:
        for s in p.get("slots", [p["slot"]]):
            if _is_valid_slot(s):
                all_slots.add(s)

    match_start_tick = 0
    for tick, ename, _ in events:
        if ename == "round_announce_match_start":
            match_start_tick = tick

    player_team_events = [(t, ev) for t, en, ev in events if en == "player_team"]

    raw_rounds = []
    cur = None
    match_ended = False
    for tick, ename, ev in events:
        if ename == "round_prestart":
            match_ended = False
            if cur is not None:
                raw_rounds.append(cur)
            cur = {
                "round": len(raw_rounds) + 1,
                "prestart_tick": tick,
                "freeze_end_tick": None,
                "end_tick": None,
                "winner": None,
                "has_match_start": False,
                "bomb_planted": False,
                "bomb_defused": False,
                "bomb_exploded": False,
                "spawns": [],
                "kills": [],
                "actions": {},
            }
        elif ename == "round_announce_match_start" and cur is not None:
            cur["has_match_start"] = True
        elif cur is not None:
            if ename == "round_freeze_end":
                cur["freeze_end_tick"] = tick
            elif ename == "round_end":
                if cur["end_tick"] is None:
                    cur["end_tick"] = tick
                w = ev.get("winner")
                if w in (2, 3):
                    cur["winner"] = int(w)
            elif ename == "round_officially_ended":
                cur["end_tick"] = tick
            elif ename == "cs_win_panel_match":
                if cur["end_tick"] is None:
                    cur["end_tick"] = tick
                match_ended = True
            elif ename == "bomb_planted":
                cur["bomb_planted"] = True
                _record_action(cur, ev.get("userid"), tick)
            elif ename == "bomb_defused":
                cur["bomb_defused"] = True
                _record_action(cur, ev.get("userid"), tick)
            elif ename == "bomb_exploded":
                cur["bomb_exploded"] = True
            elif ename == "weapon_fire":
                _record_action(cur, ev.get("userid"), tick)
            elif ename == "player_hurt":
                _record_action(cur, ev.get("attacker"), tick)
                _record_action(cur, ev.get("userid"), tick)
            elif ename == "player_blind":
                if float(ev.get("blind_duration") or 0) >= 0.4:
                    _record_action(cur, ev.get("userid"), tick)
            elif ename in ("flashbang_detonate", "smokegrenade_detonate", "hegrenade_detonate", "inferno_startburn"):
                _record_action(cur, ev.get("userid"), tick)
            elif ename == "player_spawn":
                uid = ev.get("userid")
                if _is_valid_slot(uid) and uid not in cur["spawns"]:
                    cur["spawns"].append(uid)
            elif ename == "player_death" and not match_ended:
                att = ev.get("attacker")
                vic = ev.get("userid")
                # Skip freezetime disconnect self-deaths (player disconnected during freeze & reconnected)
                if cur["freeze_end_tick"] is None and att == vic:
                    continue
                att_info = roster.resolve(att, tick) if _is_valid_slot(att) else None
                vic_info = roster.resolve(vic, tick) if _is_valid_slot(vic) else None
                cur["kills"].append({
                    "tick": tick,
                    "time_s": round(tick / tickrate, 2),
                    "attacker_slot": att if _is_valid_slot(att) else None,
                    "attacker_sid": att_info["steamid64"] if att_info else None,
                    "attacker": att_info["name"] if att_info else ("World" if att == INVALID_SLOT else f"id={att}"),
                    "victim_slot": vic if _is_valid_slot(vic) else None,
                    "victim_sid": vic_info["steamid64"] if vic_info else None,
                    "victim": vic_info["name"] if vic_info else f"id={vic}",
                    "weapon": ev.get("weapon", ""),
                    "headshot": bool(ev.get("headshot")),
                    "thrusmoke": bool(ev.get("thrusmoke")),
                    "noscope": bool(ev.get("noscope")),
                    "attackerblind": bool(ev.get("attackerblind")),
                    "penetrated": int(ev.get("penetrated") or 0),
                    "attackerinair": bool(ev.get("attackerinair")),
                })
    if cur is not None:
        raw_rounds.append(cur)

    # Trim warmup / knife rounds strictly before the round where round_announce_match_start fired
    start_idx = 0
    if match_start_tick > 0 and raw_rounds:
        ms_indices = [i for i, rr in enumerate(raw_rounds) if rr["has_match_start"]]
        if ms_indices:
            start_idx = ms_indices[-1]
            rr0 = raw_rounds[start_idx]
            if (
                start_idx + 1 < len(raw_rounds)
                and not rr0["kills"]
                and rr0["freeze_end_tick"] is None
                and (raw_rounds[start_idx + 1]["prestart_tick"] - rr0["prestart_tick"]) < int(4.0 * tickrate)
            ):
                start_idx += 1

    rounds = []
    for rr in raw_rounds[start_idx:]:
        rr.pop("has_match_start", None)
        rr["round"] = len(rounds) + 1
        rounds.append(rr)

    # Edge case: short custom demo that never emitted round_prestart
    if not rounds and events:
        cur = {
            "round": 1, "prestart_tick": 0, "freeze_end_tick": None, "end_tick": None, "winner": None,
            "bomb_planted": False, "bomb_defused": False, "bomb_exploded": False, "spawns": [], "kills": [],
        }
        for tick, ename, ev in events:
            if ename == "round_prestart":
                if cur["kills"]:
                    rounds.append(cur)
                cur = {
                    "round": len(rounds) + 1, "prestart_tick": tick, "freeze_end_tick": None, "end_tick": None, "winner": None,
                    "bomb_planted": False, "bomb_defused": False, "bomb_exploded": False, "spawns": [], "kills": [],
                }
            elif ename == "round_freeze_end":
                cur["freeze_end_tick"] = tick
            elif ename in ("round_officially_ended", "round_end", "cs_win_panel_match"):
                cur["end_tick"] = tick
            elif ename == "player_death":
                att, vic = ev.get("attacker"), ev.get("userid")
                att_info = roster.resolve(att, tick) if _is_valid_slot(att) else None
                vic_info = roster.resolve(vic, tick) if _is_valid_slot(vic) else None
                cur["kills"].append({
                    "tick": tick, "time_s": round(tick / tickrate, 2),
                    "attacker_slot": att if _is_valid_slot(att) else None,
                    "attacker_sid": att_info["steamid64"] if att_info else None,
                    "attacker": att_info["name"] if att_info else ("World" if att == INVALID_SLOT else f"id={att}"),
                    "victim_slot": vic if _is_valid_slot(vic) else None,
                    "victim_sid": vic_info["steamid64"] if vic_info else None,
                    "victim": vic_info["name"] if vic_info else f"id={vic}",
                    "weapon": ev.get("weapon", ""), "headshot": bool(ev.get("headshot")),
                    "thrusmoke": bool(ev.get("thrusmoke")), "noscope": bool(ev.get("noscope")),
                    "attackerblind": bool(ev.get("attackerblind")), "penetrated": int(ev.get("penetrated") or 0),
                    "attackerinair": bool(ev.get("attackerinair")),
                })
        if cur["kills"]:
            rounds.append(cur)

    _infer_rosters_by_round(rounds, player_team_events, all_slots)

    return {
        "demo_path": os.path.abspath(dem_path),
        "demo_name": os.path.basename(dem_path),
        "file_size": st.st_size,
        "mtime": st.st_mtime,
        "mtime_str": datetime.datetime.fromtimestamp(st.st_mtime).strftime("%Y-%m-%d %H:%M"),
        "map": map_name,
        "map_display": format_map(map_name),
        "protocol": pkt_meta.get("protocol"),
        "tickrate": round(tickrate, 2),
        "playback_ticks": file_info.get("playback_ticks", 0),
        "playback_time_s": round(file_info.get("playback_time", 0.0), 2),
        "players": player_list,
        "rounds": rounds,
    }


def _cache_path() -> str:
    # v5: adds compact per-round action ticks for smart dynamic lead/tail and >18s dead-gap cutting
    return os.path.join(get_app_data_dir(), "demo_cache_v5.json")


def _hydrate_cached_demo(demo: dict) -> dict:
    """Restore int dict keys in round['teams'] and round['actions'] after JSON deserialization."""
    for r in demo.get("rounds") or []:
        r["teams"] = _normalize_round_teams(r.get("teams"))
        r["actions"] = _normalize_round_actions(r.get("actions"))
    return demo


def _load_cache() -> dict:
    p = _cache_path()
    if os.path.isfile(p):
        try:
            with open(p, "r", encoding="utf-8") as f:
                data = json.load(f)
            if isinstance(data, dict):
                return {k: _hydrate_cached_demo(v) for k, v in data.items() if isinstance(v, dict)}
        except Exception:
            pass
    return {}


def _save_cache(cache: dict):
    if len(cache) > 300:
        keys = sorted(cache.keys(), key=lambda k: cache[k].get("mtime", 0), reverse=True)[:300]
        cache = {k: cache[k] for k in keys}
    try:
        with open(_cache_path(), "w", encoding="utf-8") as f:
            json.dump(cache, f)
    except Exception:
        pass


def _cache_key(dem_path: str) -> str:
    st = os.stat(dem_path)
    return f"{os.path.abspath(dem_path).lower()}|{st.st_size}|{int(st.st_mtime)}"


def _parse_worker(dem_path: str):
    try:
        return (dem_path, parse_demo_file(dem_path), None)
    except Exception as e:
        return (dem_path, None, str(e))


def list_replay_files(csgo_dir: str | None, extra_demos: list[str] | None = None, limit: int = 20) -> list[str]:
    files = []
    if csgo_dir:
        replays_dir = os.path.join(csgo_dir, "replays")
        if os.path.isdir(replays_dir):
            found = glob.glob(os.path.join(replays_dir, "*.dem"))
            found = [f for f in found if not os.path.basename(f).startswith("_clip_tmp")]
            found.sort(key=os.path.getmtime, reverse=True)
            # limit <= 0 means scan ALL available demos
            files.extend(found if (limit is not None and limit <= 0) else found[:limit])
    if extra_demos:
        seen = {os.path.abspath(f).lower() for f in files}
        for ed in extra_demos:
            if ed and os.path.isfile(ed):
                norm = os.path.abspath(ed)
                if norm.lower() not in seen:
                    files.insert(0, norm)
                    seen.add(norm.lower())
    return files


def scan_demos(
    demo_paths: list[str],
    progress_cb=None,
) -> tuple[list[dict], list[dict]]:
    """Parse all demo_paths (using disk cache + parallel workers for uncached demos)."""
    cache = _load_cache()
    parsed_demos = []
    errors = []
    to_parse = []
    key_map = {}

    for dp in demo_paths:
        if not os.path.isfile(dp):
            continue
        k = _cache_key(dp)
        key_map[dp] = k
        if k in cache:
            parsed_demos.append(cache[k])
        else:
            to_parse.append(dp)

    total = len(demo_paths)
    done = len(parsed_demos)
    if progress_cb:
        progress_cb(done, total, f"Loaded {done} cached demo(s)...")

    if to_parse:
        workers = min(max(1, (os.cpu_count() or 4)), 6, len(to_parse))
        pool_cls = concurrent.futures.ProcessPoolExecutor if len(to_parse) >= 2 else concurrent.futures.ThreadPoolExecutor
        try:
            with pool_cls(max_workers=workers) as ex:
                futs = {ex.submit(_parse_worker, dp): dp for dp in to_parse}
                for fut in concurrent.futures.as_completed(futs):
                    dp, res, err = fut.result()
                    done += 1
                    if res is not None:
                        cache[key_map[dp]] = res
                        parsed_demos.append(res)
                        if progress_cb:
                            progress_cb(done, total, f"Parsed {res['map_display']} ({os.path.basename(dp)})")
                    else:
                        errors.append({"demo": os.path.basename(dp), "path": dp, "error": err or "Parse failed"})
                        if progress_cb:
                            progress_cb(done, total, f"Skipped unreadable demo {os.path.basename(dp)}")
        except Exception:
            with concurrent.futures.ThreadPoolExecutor(max_workers=min(4, len(to_parse))) as ex:
                futs = {ex.submit(_parse_worker, dp): dp for dp in to_parse if key_map[dp] not in cache}
                for fut in concurrent.futures.as_completed(futs):
                    dp, res, err = fut.result()
                    done += 1
                    if res is not None:
                        cache[key_map[dp]] = res
                        parsed_demos.append(res)
        _save_cache(cache)

    parsed_demos.sort(key=lambda d: d.get("mtime", 0), reverse=True)
    return parsed_demos, errors


def _player_matches_query(p: dict, q_raw: str, q_norm: str) -> bool:
    if q_raw == str(p["steamid64"]) or q_raw == str(p.get("accountid", "")):
        return True
    names = p.get("aliases") or [p.get("name", "")]
    for nm in names:
        if q_raw in nm.lower() or (q_norm and q_norm in normalize_name(nm)):
            return True
    return False


def _compute_smart_bounds(
    first_t: int,
    last_t: int,
    player_actions: list[int],
    floor_t: int,
    round_end_t: int | None,
    tr: float,
    lead_sec: float,
    tail_sec: float,
    smart_trim: bool,
) -> tuple[int, int]:
    """Compute clip start/end ticks, optionally using in-game action ticks for dynamic lead/tail."""
    if not smart_trim or not player_actions:
        rec_start = max(floor_t, int(first_t - lead_sec * tr))
        rec_end = int(last_t + tail_sec * tr)
    else:
        # Walk backwards from first_kill through continuous skirmish actions (gunfire/hurt/blind/util/bomb)
        max_lead_s = min(lead_sec + 1.0, 10.0)
        min_lead_s = min(lead_sec, 2.6)
        pre_window = [t for t in player_actions if (first_t - int(max_lead_s * tr)) <= t < first_t]
        if not pre_window:
            # Quiet angle hold — trim lead tightly instead of recording empty wall-watching
            rec_start = max(floor_t, int(first_t - min_lead_s * tr))
        else:
            chain_start = first_t
            for t in reversed(pre_window):
                if (chain_start - t) <= int(2.6 * tr):
                    chain_start = t
                else:
                    break
            if chain_start < first_t:
                lead_t = max(first_t - int(max_lead_s * tr), chain_start - int(1.6 * tr))
                lead_t = min(lead_t, first_t - int(2.2 * tr))
                rec_start = max(floor_t, lead_t)
            else:
                rec_start = max(floor_t, int(first_t - min_lead_s * tr))

        # Walk forwards from last_kill through follow-up actions (continuing fight, bomb plant/defuse)
        max_tail_s = min(tail_sec + 0.5, 8.0)
        min_tail_s = min(tail_sec, 2.8)
        post_window = [t for t in player_actions if last_t < t <= (last_t + int(max_tail_s * tr))]
        if not post_window:
            rec_end = int(last_t + min_tail_s * tr)
        else:
            chain_end = last_t
            for t in post_window:
                if (t - chain_end) <= int(2.2 * tr):
                    chain_end = t
                else:
                    break
            if chain_end > last_t:
                tail_t = min(last_t + int(max_tail_s * tr), chain_end + int(1.4 * tr))
                rec_end = max(last_t + int(min_tail_s * tr), tail_t)
            else:
                rec_end = int(last_t + min_tail_s * tr)

    if round_end_t:
        if last_t >= round_end_t - int(8.5 * tr):
            rec_end = min(round_end_t - 40, max(rec_end, int(last_t + min(max(tail_sec, 3.8), 4.5) * tr)))
        elif rec_end > round_end_t - 40:
            rec_end = max(last_t + int(2.5 * tr), round_end_t - 50)

    if rec_end < rec_start + int(2.0 * tr):
        rec_end = rec_start + int(2.0 * tr)
    return rec_start, rec_end


def _compute_tight_segments(
    klist: list[dict],
    player_actions: list[int],
    rec_start: int,
    rec_end: int,
    tr: float,
    tight_gap_sec: float,
) -> tuple[list[list[int]], float]:
    """Split highlights with dead gaps (> tight_gap_sec) between kills into clean active [start_tick, end_tick] chunks."""
    if len(klist) < 2 or tight_gap_sec <= 0:
        return [], round(max(3.0, (rec_end - rec_start) / tr), 1)

    gap_ticks = int(tight_gap_sec * tr)
    clusters: list[list[dict]] = [[klist[0]]]
    for k in klist[1:]:
        if (k["tick"] - clusters[-1][-1]["tick"]) > gap_ticks:
            clusters.append([k])
        else:
            clusters[-1].append(k)

    if len(clusters) < 2:
        return [], round(max(3.0, (rec_end - rec_start) / tr), 1)

    raw_segs: list[list[int]] = []
    for idx, cl in enumerate(clusters):
        c_first = cl[0]["tick"]
        c_last = cl[-1]["tick"]
        if idx == 0:
            s_t = rec_start
        else:
            # Look briefly back for action context before this cluster resumes
            pre = [t for t in player_actions if (c_first - int(3.8 * tr)) <= t < c_first]
            if pre:
                s_t = max(rec_start, min(c_first - int(2.2 * tr), pre[0] - int(1.0 * tr)))
            else:
                s_t = max(rec_start, c_first - int(2.4 * tr))

        if idx == len(clusters) - 1:
            e_t = rec_end
        else:
            e_t = min(rec_end, c_last + int(2.0 * tr))
        raw_segs.append([int(s_t), int(max(s_t + int(tr), e_t))])

    # Merge any segments separated by less than 2.5s after padding
    merged: list[list[int]] = [raw_segs[0]]
    min_cut_ticks = int(2.5 * tr)
    for seg in raw_segs[1:]:
        if seg[0] <= merged[-1][1] + min_cut_ticks:
            merged[-1][1] = max(merged[-1][1], seg[1])
        else:
            merged.append(seg)

    if len(merged) < 2:
        return [], round(max(3.0, (rec_end - rec_start) / tr), 1)

    total_tight_s = round(sum((e - s) / tr for s, e in merged), 1)
    full_s = max(3.0, (rec_end - rec_start) / tr)
    if (full_s - total_tight_s) < 6.0:
        return [], round(full_s, 1)
    return merged, total_tight_s


def extract_highlights(
    parsed_demos: list[dict],
    target_steamids: set[str] | None = None,
    player_query: str = "",
    min_kills: int = 3,
    lead_sec: float = 4.5,
    tail_sec: float = 4.0,
    smart_trim: bool = True,
    tight_gap_sec: float = 18.0,
) -> list[dict]:
    """Extract and score all multikill highlights across parsed demos."""
    highlights = []
    q_raw = (player_query or "").strip().lower()
    q_norm = normalize_name(q_raw)
    target_sids_str = {str(s) for s in target_steamids} if target_steamids else None

    for demo in parsed_demos:
        tr = demo["tickrate"] or 64.0
        players = demo["players"]
        sid_to_player = {str(p["steamid64"]): p for p in players}
        slot_to_player = {}
        for p in players:
            for s in p.get("slots", [p["slot"]]):
                if s not in slot_to_player or not p.get("fakeplayer"):
                    slot_to_player[s] = p

        # Filter target players by steamid64 (handles slot reuse & multi-alias cleanly)
        allowed_sids = None
        if q_raw and q_raw != "__all__":
            matched = {str(p["steamid64"]) for p in players if _player_matches_query(p, q_raw, q_norm)}
            if not matched:
                continue
            allowed_sids = matched
        elif target_sids_str and q_raw != "__all__":
            matched = {str(p["steamid64"]) for p in players if str(p["steamid64"]) in target_sids_str}
            if matched:
                allowed_sids = matched
            else:
                continue

        for r in demo["rounds"]:
            # Defensively normalize teams & actions keys to int even if an unhydrated dict is passed
            teams = _normalize_round_teams(r.get("teams"))
            actions_map = _normalize_round_actions(r.get("actions"))
            spawns = {s for s in (r.get("spawns") or []) if _is_valid_slot(s)}
            by_att = defaultdict(list)
            for k in r["kills"]:
                att = k["attacker_slot"]
                vic = k["victim_slot"]
                if not _is_valid_slot(att) or att == vic:
                    continue
                # Exclude teamkills when teams are known
                if att in teams and vic in teams and teams[att] == teams[vic]:
                    continue
                att_sid = str(k.get("attacker_sid") or "")
                if not att_sid:
                    p_tmp = slot_to_player.get(att)
                    att_sid = str(p_tmp["steamid64"]) if p_tmp else f"slot_{att}"
                by_att[(att_sid, att)].append(k)

            for (att_sid, att_slot), klist in by_att.items():
                if len(klist) < min_kills:
                    continue
                p_obj = sid_to_player.get(att_sid) or slot_to_player.get(att_slot)
                if not p_obj:
                    # Fallback synthetic player so valid multikills are never silently dropped
                    p_obj = {
                        "slot": att_slot,
                        "spec_slot": att_slot + 1,
                        "name": klist[0].get("attacker") or f"Player_{att_slot}",
                        "aliases": [klist[0].get("attacker") or f"Player_{att_slot}"],
                        "steamid64": att_sid,
                        "accountid": 0,
                        "fakeplayer": False,
                    }
                if allowed_sids is not None and str(p_obj["steamid64"]) not in allowed_sids:
                    continue

                died = any(k["victim_slot"] == att_slot for k in r["kills"])
                first_t = klist[0]["tick"]
                last_t = klist[-1]["tick"]
                span_s = round((last_t - first_t) / tr, 2)

                # Accurate 1vX clutch simulation using exact round teams + spawns + T/CT win conditions
                my_team = teams.get(att_slot)
                clutch_1vx = 0
                clutch_won = False
                if my_team in (2, 3):
                    roster_pool = spawns if len(spawns) >= 4 else set(teams.keys())
                    alive_tm = {s for s in roster_pool if teams.get(s) == my_team}
                    alive_en = {s for s in roster_pool if teams.get(s) == (5 - my_team)}
                    alive_tm.add(att_slot)
                    max_1vx = 0
                    died_before_win = False
                    for k in r["kills"]:
                        if alive_tm == {att_slot} and len(alive_en) >= 1 and k["attacker_slot"] == att_slot:
                            max_1vx = max(max_1vx, len(alive_en))
                        v = k["victim_slot"]
                        if v == att_slot and len(alive_en) > 0:
                            died_before_win = True
                        alive_tm.discard(v)
                        alive_en.discard(v)
                    if max_1vx >= 2:
                        clutch_1vx = max_1vx
                        winner = r.get("winner")
                        if winner in (2, 3):
                            clutch_won = (winner == my_team)
                        elif my_team == 2:  # Terrorist
                            clutch_won = (len(alive_en) == 0) or bool(r.get("bomb_exploded"))
                        else:  # Counter-Terrorist (3)
                            if r.get("bomb_defused"):
                                clutch_won = True
                            elif r.get("bomb_exploded"):
                                clutch_won = False
                            elif r.get("bomb_planted"):
                                # Bomb planted & neither defused nor exploded recorded: only won if all Ts dead & CT survived
                                clutch_won = (len(alive_en) == 0) and (not died_before_win)
                            else:
                                # No plant: won if all Ts dead or CT survived to round time expiry
                                clutch_won = (len(alive_en) == 0) or (not died_before_win)

                # Special kill tags
                hs_count = sum(1 for k in klist if k["headshot"])
                smoke_count = sum(1 for k in klist if k["thrusmoke"])
                wall_count = sum(1 for k in klist if k["penetrated"])
                blind_count = sum(1 for k in klist if k["attackerblind"])
                noscope_count = sum(1 for k in klist if k["noscope"])
                air_count = sum(1 for k in klist if k["attackerinair"])
                collat_count = sum(1 for i in range(1, len(klist)) if klist[i]["tick"] == klist[i - 1]["tick"])

                tags = []
                if clutch_1vx >= 2 and clutch_won:
                    tags.append(f"1v{clutch_1vx} CLUTCH")
                if smoke_count:
                    tags.append(f"SMOKE x{smoke_count}" if smoke_count > 1 else "SMOKE")
                if wall_count:
                    tags.append(f"WALL x{wall_count}" if wall_count > 1 else "WALL")
                if blind_count:
                    tags.append("BLIND")
                if noscope_count:
                    tags.append("NOSCOPE")
                if air_count:
                    tags.append("AIR")
                if collat_count:
                    tags.append("COLLAT")
                if span_s <= 6.5 and len(klist) >= 3:
                    tags.append(f"FAST {span_s:.1f}s")
                if hs_count >= 3 or (len(klist) >= 3 and hs_count == len(klist)):
                    tags.append(f"{hs_count}/{len(klist)} HS")

                # Compute clip tick range using smart action-based dynamic lead/tail + >18s dead-gap detection
                floor_t = r["freeze_end_tick"] or r["prestart_tick"]
                p_actions = actions_map.get(att_slot) or []
                rec_start, rec_end = _compute_smart_bounds(
                    first_t, last_t, p_actions, floor_t, r["end_tick"], tr,
                    lead_sec, tail_sec, smart_trim,
                )
                est_dur_s = round(max(3.0, (rec_end - rec_start) / tr), 1)
                tight_segments, tight_dur_s = _compute_tight_segments(
                    klist, p_actions, rec_start, rec_end, tr, tight_gap_sec,
                )
                has_dead_gap = len(tight_segments) >= 2

                is_value_2k = (
                    len(klist) == 2
                    and (
                        (clutch_1vx >= 2 and clutch_won)
                        or smoke_count > 0
                        or wall_count > 0
                        or blind_count > 0
                        or noscope_count > 0
                        or air_count > 0
                        or collat_count > 0
                        or (hs_count == 2 and span_s <= 2.2)
                    )
                )

                score = (
                    len(klist) * 28.0
                    + (30.0 if len(klist) >= 5 else 0.0)
                    + (12.0 if len(klist) == 4 else 0.0)
                    + (clutch_1vx * 12.0 if clutch_won else 0.0)
                    + smoke_count * 10.0
                    + wall_count * 9.0
                    + blind_count * 12.0
                    + noscope_count * 12.0
                    + air_count * 12.0
                    + collat_count * 15.0
                    + (hs_count / len(klist)) * 10.0
                    + (10.0 if span_s <= 7.0 else (5.0 if span_s <= 14.0 else 0.0))
                    + (4.0 if not died else -6.0)
                    + (4.0 if any(k["weapon"] in ("ssg08", "deagle") for k in klist) else 0.0)
                )

                suggested_variants = ["live"]
                if has_dead_gap:
                    suggested_variants.append("tight")
                if blind_count > 0:
                    suggested_variants.append("lowflash_xray")
                elif smoke_count > 0 or wall_count > 0:
                    suggested_variants.append("xray")
                if len(klist) >= 4 or clutch_won or span_s <= 8.0:
                    suggested_variants.append("fragmovie")
                if span_s <= 7.5:
                    suggested_variants.append("slowmo")
                elif len(klist) >= 4:
                    suggested_variants.append("cinematic")

                weapons_pretty = list(dict.fromkeys(format_weapon(k["weapon"]) for k in klist))
                uid_raw = f"{demo['demo_path']}|r{r['round']}|s{att_slot}|t{first_t}"
                hid = hashlib.sha1(uid_raw.encode("utf-8")).hexdigest()[:12]

                prev_t = None
                kill_timeline = []
                for k in klist:
                    gap = round(k["time_s"] - prev_t, 2) if prev_t is not None else 0.0
                    prev_t = k["time_s"]
                    ktags = []
                    if k["headshot"]: ktags.append("HS")
                    if k["thrusmoke"]: ktags.append("SMOKE")
                    if k["penetrated"]: ktags.append("WALL")
                    if k["attackerblind"]: ktags.append("BLIND")
                    if k["noscope"]: ktags.append("NOSCOPE")
                    if k["attackerinair"]: ktags.append("AIR")
                    kill_timeline.append({
                        "tick": k["tick"],
                        "time_s": k["time_s"],
                        "gap_s": gap,
                        "victim": k["victim"],
                        "weapon": format_weapon(k["weapon"]),
                        "tags": ktags,
                    })

                aliases = p_obj.get("aliases") or [p_obj["name"]]
                highlights.append({
                    "id": hid,
                    "demo_path": demo["demo_path"],
                    "demo_name": demo["demo_name"],
                    "mtime": demo["mtime"],
                    "mtime_str": demo["mtime_str"],
                    "map": demo["map"],
                    "map_display": demo["map_display"],
                    "demo_protocol": demo.get("protocol"),
                    "tickrate": tr,
                    "round": r["round"],
                    "kills_count": len(klist),
                    "label": "ACE" if len(klist) >= 5 else f"{len(klist)}K",
                    "player_name": p_obj["name"],
                    "player_aliases": aliases,
                    "steamid64": str(p_obj["steamid64"]),
                    "accountid": p_obj["accountid"],
                    "spec_slot": p_obj["spec_slot"],
                    "slot": p_obj["slot"],
                    "hs_count": hs_count,
                    "span_s": span_s,
                    "died": died,
                    "clutch_1vx": clutch_1vx if clutch_won else 0,
                    "weapons": weapons_pretty,
                    "tags": tags,
                    "has_smoke": smoke_count > 0,
                    "has_wall": wall_count > 0,
                    "has_blind": blind_count > 0,
                    "has_noscope": noscope_count > 0,
                    "first_kill_tick": first_t,
                    "last_kill_tick": last_t,
                    "round_floor_tick": floor_t,
                    "round_end_tick": r["end_tick"],
                    "start_tick": rec_start,
                    "end_tick": rec_end,
                    "est_duration_s": est_dur_s,
                    "has_dead_gap": has_dead_gap,
                    "tight_segments": tight_segments,
                    "tight_duration_s": tight_dur_s,
                    "is_value_2k": is_value_2k,
                    "score": round(score, 1),
                    "suggested_variants": suggested_variants,
                    "kills": kill_timeline,
                })

    highlights.sort(key=lambda h: (h["score"], h["mtime"]), reverse=True)
    return highlights
