"""Self-contained unit & API smoke tests for CS2 Clipper (runs cleanly in GitHub Actions without CS2)."""

import bz2
import ctypes
import gzip
import json
import os
import re
import shutil
import stat
import sys
import tempfile
import threading
import unittest
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from unittest import mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if ROOT not in sys.path:
    sys.path.insert(0, ROOT)


def _http(base: str, path: str, method: str = "GET", body=None, headers=None):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    hdrs = {"Content-Type": "application/json"}
    if headers:
        hdrs.update(headers)
    req = urllib.request.Request(base + path, data=data, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(req, timeout=8) as resp:
            return resp.status, resp.read(), dict(resp.headers)
    except urllib.error.HTTPError as e:
        return e.code, e.read(), dict(e.headers)


class TestPackageIntegrity(unittest.TestCase):
    def test_zero_tkinter_imports(self):
        import cs2clipper.app
        import cs2clipper.build_archiver
        import cs2clipper.cs2_env
        import cs2clipper.demo_scanner
        import cs2clipper.dependencies
        import cs2clipper.presets
        import cs2clipper.qr_encode
        import cs2clipper.recorder
        import cs2clipper.server
        import cs2clipper.steam_sync
        import cs2clipper.win_native

        self.assertNotIn("tkinter", sys.modules)
        self.assertNotIn("_tkinter", sys.modules)


class TestWinNative(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="cs2c_unit_wn_")

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    @unittest.skipUnless(sys.platform == "win32", "Windows-only struct test")
    def test_openfilenamew_size(self):
        from cs2clipper import win_native as wn

        expected = 152 if ctypes.sizeof(ctypes.c_void_p) == 8 else 88
        self.assertEqual(ctypes.sizeof(wn.OPENFILENAMEW), expected)

    def test_compressed_demo_extraction(self):
        from cs2clipper import win_native as wn

        fake_dem = b"PBDEMS2\x00" + b"\x00" * 64
        gz_p = os.path.join(self.tmp, "match.dem.gz")
        with gzip.open(gz_p, "wb") as f:
            f.write(fake_dem)
        bz_p = os.path.join(self.tmp, "match.dem.bz2")
        with bz2.open(bz_p, "wb") as f:
            f.write(fake_dem)
        zp_p = os.path.join(self.tmp, "bundle.zip")
        with zipfile.ZipFile(zp_p, "w") as zf:
            zf.writestr("nested/map1.dem", fake_dem)
        bad_p = os.path.join(self.tmp, "bad.dem.gz")
        with gzip.open(bad_p, "wb") as f:
            f.write(b"NOT_A_SOURCE2_DEMO")

        with mock.patch.dict(os.environ, {"LOCALAPPDATA": self.tmp}):
            r_gz = wn.extract_demo_if_compressed(gz_p)
            r_bz = wn.extract_demo_if_compressed(bz_p)
            r_zp = wn.extract_demo_if_compressed(zp_p)
            self.assertEqual(len(r_gz), 1)
            self.assertEqual(len(r_bz), 1)
            self.assertEqual(len(r_zp), 1)
            for out_p in (r_gz[0], r_bz[0], r_zp[0]):
                with open(out_p, "rb") as f:
                    self.assertEqual(f.read(), fake_dem)
            with self.assertRaises(ValueError):
                wn.extract_demo_if_compressed(bad_p)

    @unittest.skipUnless(sys.platform == "win32", "Windows-only DPAPI test")
    def test_dpapi_encrypt_decrypt_roundtrip(self):
        from cs2clipper import win_native as wn

        secret = b'{"steamid64":"76561198000000001","refresh_token":"demo_tok"}'
        enc = wn.dpapi_encrypt(secret)
        self.assertNotEqual(enc, secret)
        self.assertEqual(wn.dpapi_decrypt(enc), secret)
        with self.assertRaises(RuntimeError):
            wn.dpapi_decrypt(enc, entropy=b"wrong_entropy")


class TestPresetsAndConfigSafety(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="cs2c_unit_cfg_")

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_reset_settings_preserves_machine_paths(self):
        from cs2clipper import presets

        with mock.patch.dict(os.environ, {"LOCALAPPDATA": self.tmp}):
            custom_out = os.path.join(self.tmp, "MyClips")
            presets.save_settings({
                "fps": 30,
                "blur": False,
                "output_dir": custom_out,
                "extra_cs2_builds": [r"D:\CS2_Builds\1.41.2.9\game\csgo"],
                "builds_archive_dir": r"D:\CS2_Builds",
                "extra_demos": [r"C:\Demos\faceit.dem"],
            })
            after = presets.reset_settings(preserve_paths=True)
            self.assertEqual(after["fps"], 120)
            self.assertTrue(after["blur"])
            self.assertEqual(after["output_dir"], custom_out)
            self.assertEqual(after["extra_cs2_builds"], [r"D:\CS2_Builds\1.41.2.9\game\csgo"])
            self.assertEqual(after["builds_archive_dir"], r"D:\CS2_Builds")
            self.assertEqual(after["extra_demos"], [r"C:\Demos\faceit.dem"])

    def test_aspect_ratio_enforcement(self):
        from cs2clipper.cs2_env import aspect_ratio_mode_for_res

        self.assertEqual(aspect_ratio_mode_for_res(1280, 1024)[0], "0")
        self.assertEqual(aspect_ratio_mode_for_res(1280, 960)[0], "0")
        self.assertEqual(aspect_ratio_mode_for_res(1440, 1080)[0], "0")
        self.assertEqual(aspect_ratio_mode_for_res(1920, 1080)[0], "1")
        self.assertEqual(aspect_ratio_mode_for_res(1680, 1050)[0], "2")

    def test_safe_config_guard_readonly_and_recovery(self):
        from cs2clipper.cs2_env import SafeConfigGuard

        cfg_dir = os.path.join(self.tmp, "userdata_cfg")
        os.makedirs(cfg_dir, exist_ok=True)
        vid_path = os.path.join(cfg_dir, "cs2_video.txt")
        orig_txt = '"video.cfg"\n{\n\t"setting.defaultres"\t\t"1280"\n\t"setting.defaultresheight"\t\t"1024"\n\t"setting.aspectratiomode"\t\t"1"\n}\n'
        with open(vid_path, "w", encoding="utf-8") as f:
            f.write(orig_txt)
        os.chmod(vid_path, stat.S_IREAD)

        with mock.patch.dict(os.environ, {"LOCALAPPDATA": self.tmp}):
            guard = SafeConfigGuard(cfg_dir)
            guard.backup()
            guard.write_video_overrides(1280, 1024, "max-fast")
            with open(vid_path, encoding="utf-8") as f:
                mod_txt = f.read()
            self.assertIn('"setting.aspectratiomode"\t\t"0"', mod_txt)
            # Simulate crash recovery without calling guard.restore()
            recovered = SafeConfigGuard.recover_pending_backup()
            self.assertTrue(recovered)
            with open(vid_path, encoding="utf-8") as f:
                self.assertEqual(f.read(), orig_txt)
            # Ensure read-only flag was preserved (then clear for tearDown cleanup)
            self.assertFalse(os.access(vid_path, os.W_OK))
            os.chmod(vid_path, stat.S_IWRITE | stat.S_IREAD)

    def test_sharded_appinfo_forward_dates_and_protocol_boundaries(self):
        from cs2clipper.cs2_env import detect_cs2_beta_branches, is_protocol_compatible

        # Simulate 2026 Steam sharded appcache\appinfo\appinfo_2e.vdf (no legacy appinfo.vdf)
        sharded_dir = os.path.join(self.tmp, "appcache", "appinfo")
        os.makedirs(sharded_dir, exist_ok=True)
        # Put two branches right next to each other to confirm forward-only date matching (no date bleed!)
        raw = (
            b"\x001.40.8.8 (16-Jul-2025)\x00\x01"
            b"1.41.2.9\x00"  # intentionally undated right after 1.40.8.8
            b"1.41.4.1 (19-Apr-2026)\x00"
            b"1.42.0.0\x00"
        )
        with open(os.path.join(sharded_dir, "appinfo_2e.vdf"), "wb") as f:
            f.write(raw)

        branches = detect_cs2_beta_branches(self.tmp)
        by_name = {b["name"]: b for b in branches}
        self.assertEqual(by_name["1.40.8.8"]["date"], "16-Jul-2025")
        self.assertEqual(by_name["1.41.2.9"]["date"], "")  # Must NOT bleed 1.40.8.8 or 1.41.4.1 date!
        self.assertEqual(by_name["1.41.4.1"]["date"], "19-Apr-2026")

        # Exact protocol boundary rules
        self.assertTrue(is_protocol_compatible(14138, 14141, branches))   # 14138 plays on checkpoint 1.41.4.1
        self.assertFalse(is_protocol_compatible(14141, 14148, branches))  # 14141 blocked on 14148 across dated checkpoint 14141
        self.assertFalse(is_protocol_compatible(14141, 14155, branches))  # 14141 blocked on 14155
        self.assertTrue(is_protocol_compatible(14200, 14202, branches))   # minor hotfix 1.42.0.0 plays on 1.42.0.2

    def test_delete_archived_build_safety_guards(self):
        from cs2clipper.build_archiver import delete_archived_build

        arch_root = os.path.join(self.tmp, "CS2_Builds")
        pool_dir = os.path.join(arch_root, "pool")
        ext_dir = os.path.join(self.tmp, "ExternalCS2")
        for d in (arch_root, pool_dir, ext_dir):
            os.makedirs(os.path.join(d, "game", "csgo"), exist_ok=True)
        with self.assertRaises(PermissionError):
            delete_archived_build(os.path.join(arch_root, "game", "csgo"), arch_root, None)
        with self.assertRaises(PermissionError):
            delete_archived_build(os.path.join(pool_dir, "game", "csgo"), arch_root, None)
        with self.assertRaises(PermissionError):
            delete_archived_build(os.path.join(ext_dir, "game", "csgo"), arch_root, None)
        with self.assertRaises(PermissionError):
            delete_archived_build(os.path.join(ext_dir, "game", "csgo"), None, None)


class TestDemoScannerLogic(unittest.TestCase):
    def test_unicode_normalization(self):
        from cs2clipper.demo_scanner import normalize_name

        self.assertEqual(normalize_name("𝐨𝐳𝐢𝐤𝐮𝐫𝐚"), "ozikura")
        self.assertEqual(normalize_name("  Café  "), "cafe")

    def test_highlight_clutch_teamkill_and_json_teams(self):
        from cs2clipper.demo_scanner import extract_highlights

        # Simulate a JSON-round-tripped demo (string keys in round["teams"])
        demo = {
            "demo_path": r"C:\Demos\sample.dem",
            "demo_name": "sample.dem",
            "mtime": 1700000000,
            "mtime_str": "2026-12-18 12:00",
            "map": "de_mirage",
            "map_display": "Mirage",
            "protocol": 14138,
            "tickrate": 64.0,
            "file_size": 1000000,
            "players": [
                {"slot": 0, "slots": [0], "spec_slot": 1, "name": "kestrel", "aliases": ["kestrel"], "steamid64": "76561198000000001", "accountid": 1001, "fakeplayer": False},
                {"slot": 1, "slots": [1], "spec_slot": 2, "name": "ally", "aliases": ["ally"], "steamid64": "76561198000000002", "accountid": 1002, "fakeplayer": False},
                {"slot": 2, "slots": [2], "spec_slot": 3, "name": "en1", "aliases": ["en1"], "steamid64": "76561198000000003", "accountid": 1003, "fakeplayer": False},
                {"slot": 3, "slots": [3], "spec_slot": 4, "name": "en2", "aliases": ["en2"], "steamid64": "76561198000000004", "accountid": 1004, "fakeplayer": False},
                {"slot": 4, "slots": [4], "spec_slot": 5, "name": "en3", "aliases": ["en3"], "steamid64": "76561198000000005", "accountid": 1005, "fakeplayer": False},
            ],
            "rounds": [
                {
                    "round": 12,
                    "prestart_tick": 1000,
                    "freeze_end_tick": 1200,
                    "end_tick": 3200,
                    "winner": 2,
                    "bomb_planted": False,
                    "bomb_defused": False,
                    "bomb_exploded": False,
                    "spawns": [0, 1, 2, 3, 4],
                    "teams": {"0": 2, "1": 2, "2": 3, "3": 3, "4": 3},  # string keys on purpose!
                    "kills": [
                        # Teamkill by slot 0 on ally slot 1 must be excluded
                        {"tick": 1500, "time_s": 4.7, "attacker_slot": 0, "attacker_sid": "76561198000000001", "attacker": "kestrel", "victim_slot": 1, "victim": "ally", "weapon": "ak47", "headshot": False, "thrusmoke": False, "penetrated": False, "attackerblind": False, "noscope": False, "attackerinair": False},
                        # Now 1v3 clutch! 3 enemy kills -> 3K + 1v3 CLUTCH
                        {"tick": 1800, "time_s": 9.4, "attacker_slot": 0, "attacker_sid": "76561198000000001", "attacker": "kestrel", "victim_slot": 2, "victim": "en1", "weapon": "ak47", "headshot": True, "thrusmoke": True, "penetrated": False, "attackerblind": False, "noscope": False, "attackerinair": False},
                        {"tick": 1950, "time_s": 11.7, "attacker_slot": 0, "attacker_sid": "76561198000000001", "attacker": "kestrel", "victim_slot": 3, "victim": "en2", "weapon": "ak47", "headshot": True, "thrusmoke": False, "penetrated": False, "attackerblind": False, "noscope": False, "attackerinair": False},
                        {"tick": 2100, "time_s": 14.1, "attacker_slot": 0, "attacker_sid": "76561198000000001", "attacker": "kestrel", "victim_slot": 4, "victim": "en3", "weapon": "ak47", "headshot": True, "thrusmoke": False, "penetrated": False, "attackerblind": False, "noscope": False, "attackerinair": False},
                    ],
                }
            ],
        }
        hls = extract_highlights([demo], player_query="__all__", min_kills=3)
        self.assertEqual(len(hls), 1)
        h = hls[0]
        self.assertEqual(h["kills_count"], 3)  # Teamkill excluded!
        self.assertEqual(h["clutch_1vx"], 3)
        self.assertIn("1v3 CLUTCH", h["tags"])
        self.assertIn("SMOKE", h["tags"])
        self.assertEqual(h["round_floor_tick"], 1200)
        self.assertEqual(h["round_end_tick"], 3200)

    def test_smart_action_bounds_dead_gap_tight_and_value_2k(self):
        from cs2clipper.demo_scanner import extract_highlights

        # 3K with a 25-second dead gap between kill 1 (tick 2000) and kill 2/3 (ticks 3600, 3700) @ 64Hz
        demo = {
            "demo_path": r"C:\Demos\tight.dem",
            "demo_name": "tight.dem",
            "mtime": 1700000001,
            "mtime_str": "2026-12-18 12:10",
            "map": "de_inferno",
            "map_display": "Inferno",
            "protocol": 14138,
            "tickrate": 64.0,
            "file_size": 1000000,
            "players": [
                {"slot": 0, "slots": [0], "spec_slot": 1, "name": "kestrel", "aliases": ["kestrel"], "steamid64": "76561198000000001", "accountid": 1001, "fakeplayer": False},
                {"slot": 1, "slots": [1], "spec_slot": 2, "name": "en1", "aliases": ["en1"], "steamid64": "76561198000000002", "accountid": 1002, "fakeplayer": False},
                {"slot": 2, "slots": [2], "spec_slot": 3, "name": "en2", "aliases": ["en2"], "steamid64": "76561198000000003", "accountid": 1003, "fakeplayer": False},
                {"slot": 3, "slots": [3], "spec_slot": 4, "name": "en3", "aliases": ["en3"], "steamid64": "76561198000000004", "accountid": 1004, "fakeplayer": False},
            ],
            "rounds": [
                {
                    "round": 4,
                    "prestart_tick": 500,
                    "freeze_end_tick": 600,
                    "end_tick": 4500,
                    "winner": 2,
                    "spawns": [0, 1, 2, 3],
                    "teams": {"0": 2, "1": 3, "2": 3, "3": 3},
                    # No pre-kill action before tick 2000 (quiet hold) -> smart_trim tightens lead to ~2.6s
                    "actions": {"0": [2000, 3550, 3600, 3700]},
                    "kills": [
                        {"tick": 2000, "time_s": 31.25, "attacker_slot": 0, "attacker_sid": "76561198000000001", "attacker": "kestrel", "victim_slot": 1, "victim": "en1", "weapon": "ak47", "headshot": True, "thrusmoke": False, "penetrated": False, "attackerblind": False, "noscope": False, "attackerinair": False},
                        {"tick": 3600, "time_s": 56.25, "attacker_slot": 0, "attacker_sid": "76561198000000001", "attacker": "kestrel", "victim_slot": 2, "victim": "en2", "weapon": "ak47", "headshot": True, "thrusmoke": False, "penetrated": False, "attackerblind": False, "noscope": False, "attackerinair": False},
                        {"tick": 3700, "time_s": 57.81, "attacker_slot": 0, "attacker_sid": "76561198000000001", "attacker": "kestrel", "victim_slot": 3, "victim": "en3", "weapon": "ak47", "headshot": True, "thrusmoke": False, "penetrated": False, "attackerblind": False, "noscope": False, "attackerinair": False},
                    ],
                },
                {
                    "round": 5,
                    "prestart_tick": 5000,
                    "freeze_end_tick": 5100,
                    "end_tick": 6200,
                    "winner": 2,
                    "spawns": [0, 1, 2],
                    "teams": {"0": 2, "1": 3, "2": 3},
                    "actions": {"0": [5400, 5500, 5600]},
                    "kills": [
                        {"tick": 5600, "time_s": 87.5, "attacker_slot": 0, "attacker_sid": "76561198000000001", "attacker": "kestrel", "victim_slot": 1, "victim": "en1", "weapon": "awp", "headshot": False, "thrusmoke": True, "penetrated": False, "attackerblind": False, "noscope": False, "attackerinair": False},
                        {"tick": 5700, "time_s": 89.1, "attacker_slot": 0, "attacker_sid": "76561198000000001", "attacker": "kestrel", "victim_slot": 2, "victim": "en2", "weapon": "awp", "headshot": False, "thrusmoke": False, "penetrated": False, "attackerblind": False, "noscope": False, "attackerinair": False},
                    ],
                },
            ],
        }
        hls = extract_highlights([demo], player_query="__all__", min_kills=2, lead_sec=4.5, tail_sec=4.0, smart_trim=True, tight_gap_sec=18.0)
        by_r = {h["round"]: h for h in hls}
        r4 = by_r[4]
        self.assertTrue(r4["has_dead_gap"])
        self.assertEqual(len(r4["tight_segments"]), 2)
        self.assertLess(r4["tight_duration_s"], r4["est_duration_s"] - 10.0)
        self.assertIn("tight", r4["suggested_variants"])
        # Quiet angle hold before tick 2000 should tighten lead below 4.5s
        self.assertGreater(r4["start_tick"], 2000 - int(3.2 * 64))
        # Round 5: 1v2 clutch + smoke 2K qualifies as is_value_2k
        self.assertTrue(by_r[5]["is_value_2k"])


class TestSteamSyncAndQr(unittest.TestCase):
    def test_qr_encoder_iso18004_roundtrip(self):
        from cs2clipper.qr_encode import (
            _GF_EXP,
            _VERSION_SPECS_M,
            _build_base_grid,
            _gf_mul,
            _mask_bit,
            encode_qr_matrix,
        )

        for sample in (
            "hi",
            "https://s.team/q/1/1815140945089598387",
            "https://s.team/q/1/1815140945089598387?pad=1234567890",
            "Z" * 106,
        ):
            mat = encode_qr_matrix(sample)
            size = len(mat)
            ver = (size - 17) // 4
            total_cw, data_cw, ec_per_block, num_blocks, align_c = _VERSION_SPECS_M[ver]
            grid = [[1 if ch == "1" else 0 for ch in row] for row in mat]
            # Verify dark module & format copies match
            self.assertEqual(grid[size - 8][8], 1)
            c1 = [(8, 0), (8, 1), (8, 2), (8, 3), (8, 4), (8, 5), (8, 7), (8, 8), (7, 8), (5, 8), (4, 8), (3, 8), (2, 8), (1, 8), (0, 8)]
            c2 = [(size - 1, 8), (size - 2, 8), (size - 3, 8), (size - 4, 8), (size - 5, 8), (size - 6, 8), (size - 7, 8),
                  (8, size - 8), (8, size - 7), (8, size - 6), (8, size - 5), (8, size - 4), (8, size - 3), (8, size - 2), (8, size - 1)]
            f1 = f2 = 0
            for r, c in c1:
                f1 = (f1 << 1) | grid[r][c]
            for r, c in c2:
                f2 = (f2 << 1) | grid[r][c]
            self.assertEqual(f1, f2)
            unmasked = f1 ^ 0x5412
            mask = (unmasked >> 10) & 0x7

            # Extract & unmask data bits -> RS syndrome == 0 -> exact UTF-8 decode
            _, is_func = _build_base_grid(ver, align_c)
            bits = []
            up = True
            col = size - 1
            while col > 0:
                if col == 6:
                    col -= 1
                for r in (range(size - 1, -1, -1) if up else range(size)):
                    for c in (col, col - 1):
                        if not is_func[r][c]:
                            bits.append(grid[r][c] ^ (1 if _mask_bit(mask, r, c) else 0))
                up = not up
                col -= 2

            cws = [sum(bits[i * 8 + k] << (7 - k) for k in range(8)) for i in range(total_cw)]
            blk_len = data_cw // num_blocks
            d_blks = [[] for _ in range(num_blocks)]
            e_blks = [[] for _ in range(num_blocks)]
            idx = 0
            for _ in range(blk_len):
                for b in range(num_blocks):
                    d_blks[b].append(cws[idx])
                    idx += 1
            for _ in range(ec_per_block):
                for b in range(num_blocks):
                    e_blks[b].append(cws[idx])
                    idx += 1

            for b in range(num_blocks):
                full = d_blks[b] + e_blks[b]
                for p in range(ec_per_block):
                    acc = 0
                    for coef in full:
                        acc = _gf_mul(acc, _GF_EXP[p]) ^ coef
                    self.assertEqual(acc, 0)

            flat = [x for blk in d_blks for x in blk]
            dbits = [(byte >> s) & 1 for byte in flat for s in range(7, -1, -1)]
            n_len = sum(dbits[4 + k] << (7 - k) for k in range(8))
            raw = bytes(sum(dbits[12 + i * 8 + k] << (7 - k) for k in range(8)) for i in range(n_len))
            self.assertEqual(raw.decode("utf-8"), sample)

    def test_gcpd_match_history_parser_and_selective_flags(self):
        from cs2clipper.steam_sync import parse_gcpd_match_history

        my_sid = str(76561197960265728 + 1001)
        fixture_html = f"""
        <table class="generic_kv_table csgo_scoreboard_root"><tbody>
          <tr>
            <td><table class="csgo_scoreboard_inner_left"><tbody>
              <tr><td>Premier Mirage</td></tr>
              <tr><td>2026-12-18 22:14:05 GMT</td></tr>
              <tr><td>Match Duration: 38:15</td></tr>
              <tr><td><a href="http://replay142.valve.net/730/003860194927073821011_1869343885.dem.bz2">Download GOTV Replay</a></td></tr>
            </tbody></table></td>
            <td><table class="csgo_scoreboard_inner_right"><tbody>
              <tr><th>Player Name</th><th>Ping</th><th>K</th><th>A</th><th>D</th><th>★</th><th>HSP</th><th>Score</th></tr>
              <tr><td><a class="linkTitle" href="https://steamcommunity.com/profiles/{my_sid}" data-miniprofile="1001">kestrel</a></td><td>21</td><td>26</td><td>4</td><td>11</td><td>★3</td><td>58%</td><td>64</td></tr>
              <tr><td><a class="linkTitle" href="https://steamcommunity.com/id/teammate1" data-miniprofile="2002">TeammateOne</a></td><td>28</td><td>19</td><td>6</td><td>13</td><td>★</td><td>47%</td><td>48</td></tr>
              <tr><td colspan="8" class="csgo_scoreboard_score">13 : 9</td></tr>
              <tr><td><a class="linkTitle" href="https://steamcommunity.com/profiles/76561198000003003" data-miniprofile="3003">EnemyA</a></td><td>35</td><td>14</td><td>2</td><td>17</td><td></td><td>30%</td><td>34</td></tr>
            </tbody></table></td>
          </tr>
          <tr>
            <td><table class="csgo_scoreboard_inner_left"><tbody>
              <tr><td>Premier Inferno</td></tr>
              <tr><td>2026-12-17 19:00:00 GMT</td></tr>
              <tr><td><a href="http://replay185.valve.net/730/003859999999999999999_1111111111.dem.bz2">Download GOTV Replay</a></td></tr>
            </tbody></table></td>
            <td><table class="csgo_scoreboard_inner_right"><tbody>
              <tr><th>Player Name</th><th>Ping</th><th>K</th><th>A</th><th>D</th><th>★</th><th>HSP</th><th>Score</th></tr>
              <tr><td><a class="linkTitle" href="https://steamcommunity.com/profiles/76561198000003003" data-miniprofile="3003">EnemyA</a></td><td>25</td><td>24</td><td>3</td><td>9</td><td>4</td><td>55%</td><td>58</td></tr>
              <tr><td colspan="8" class="csgo_scoreboard_score">13 : 5</td></tr>
              <tr><td><a class="linkTitle" href="https://steamcommunity.com/id/customvanity" data-miniprofile="1001">kestrel</a></td><td>22</td><td>6</td><td>1</td><td>16</td><td></td><td>17%</td><td>14</td></tr>
            </tbody></table></td>
          </tr>
          <tr>
            <td><table class="csgo_scoreboard_inner_left"><tbody>
              <tr><td>Competitive Dust II</td></tr>
              <tr><td>2026-10-01 12:00:00 GMT</td></tr>
            </tbody></table></td>
            <td><table class="csgo_scoreboard_inner_right"><tbody>
              <tr><th>Player Name</th><th>Ping</th><th>K</th><th>A</th><th>D</th><th>★</th><th>HSP</th><th>Score</th></tr>
              <tr><td><a class="linkTitle" data-miniprofile="1001">kestrel</a></td><td>20</td><td>20</td><td>2</td><td>15</td><td>2</td><td>45%</td><td>45</td></tr>
              <tr><td colspan="8" class="csgo_scoreboard_score">12 : 12</td></tr>
              <tr><td><a class="linkTitle" data-miniprofile="4004">EnemyB</a></td><td>20</td><td>18</td><td>4</td><td>16</td><td>2</td><td>40%</td><td>42</td></tr>
            </tbody></table></td>
          </tr>
        </tbody></table>
        """

        existing = {"match730_003859999999999999999_1111111111_185.dem"}
        matches = parse_gcpd_match_history(
            fixture_html,
            default_mode="Premier",
            my_steamid64=my_sid,
            existing_demo_names=existing,
        )
        self.assertEqual(len(matches), 3)

        m1, m2, m3 = matches
        # Match 1: Good game Win, downloadable & not yet on disk
        self.assertEqual(m1["map_display"], "Mirage")
        self.assertEqual(m1["mode"], "Premier")
        self.assertEqual(m1["result"], "W")
        self.assertEqual(m1["score_str"], "13 - 9")
        self.assertEqual(m1["my_stats"]["kills"], 26)
        self.assertEqual(m1["my_stats"]["mvps"], 3)
        self.assertEqual(m1["my_stats"]["hsp"], 58)
        self.assertTrue(m1["good_game"])
        self.assertFalse(m1["expired"])
        self.assertFalse(m1["already_downloaded"])
        self.assertEqual(m1["suggested_filename"], "match730_003860194927073821011_1869343885_142.dem")
        self.assertIn("TeammateOne", [p["name"] for p in m1["players"]])

        # Match 2: Rough game Loss (user on bottom team via data-miniprofile vanity URL), already downloaded
        self.assertEqual(m2["map_display"], "Inferno")
        self.assertEqual(m2["result"], "L")
        self.assertEqual(m2["score_str"], "5 - 13")
        self.assertEqual(m2["my_stats"]["kills"], 6)
        self.assertFalse(m2["good_game"])
        self.assertFalse(m2["expired"])
        self.assertTrue(m2["already_downloaded"])

        # Match 3: Tie, expired (>30 days, no GOTV URL)
        self.assertEqual(m3["mode"], "Competitive")
        self.assertEqual(m3["map_display"], "Dust II")
        self.assertEqual(m3["result"], "T")
        self.assertEqual(m3["score_str"], "12 - 12")
        self.assertTrue(m3["expired"])
        self.assertIsNone(m3["demo_url"])


class TestHttpServerSecurity(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="cs2c_unit_srv_")
        self.clips_dir = os.path.join(self.tmp, "clips")
        os.makedirs(self.clips_dir, exist_ok=True)
        self.sample_clip = os.path.join(self.clips_dir, "test_clip.mp4")
        with open(self.sample_clip, "wb") as f:
            f.write(bytes(range(256)) * 4)  # 1024 bytes

        self.env_patch = mock.patch.dict(os.environ, {"LOCALAPPDATA": self.tmp})
        self.env_patch.start()
        from cs2clipper.server import start_server

        self.httpd, self.ctrl, port = start_server(0)
        self.ctrl.settings["output_dir"] = self.clips_dir
        self.base = f"http://127.0.0.1:{port}"
        self.thread = threading.Thread(target=self.httpd.serve_forever, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.httpd.shutdown()
        self.httpd.server_close()
        self.env_patch.stop()
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_ping_token_csrf_range_and_clip_actions(self):
        # /api/ping
        code, raw, _ = _http(self.base, "/api/ping")
        self.assertEqual(code, 200)
        self.assertTrue(json.loads(raw)["ok"])

        # index.html meta token
        code, html_b, _ = _http(self.base, "/")
        self.assertEqual(code, 200)
        m = re.search(r'<meta name="cs2c-token" content="([a-f0-9]+)"', html_b.decode("utf-8"))
        self.assertIsNotNone(m)
        tok = m.group(1)

        # /favicon.ico served cleanly without charset
        code, ico_b, hdrs = _http(self.base, "/favicon.ico")
        self.assertEqual(code, 200)
        self.assertGreater(len(ico_b), 500)
        self.assertNotIn("charset", hdrs.get("Content-Type", ""))

        # POST without token -> 403
        code, _, _ = _http(self.base, "/api/heartbeat", "POST", {})
        self.assertEqual(code, 403)

        # POST with cross-site Origin -> 403
        code, _, _ = _http(self.base, "/api/heartbeat", "POST", {}, {"X-CS2C-Token": tok, "Origin": "https://evil.example"})
        self.assertEqual(code, 403)

        # POST with valid token -> 200
        code, _, _ = _http(self.base, "/api/heartbeat", "POST", {}, {"X-CS2C-Token": tok})
        self.assertEqual(code, 200)

        # /api/closing beacon token -> 200
        code, _, _ = _http(self.base, "/api/closing", "POST", {"token": tok})
        self.assertEqual(code, 200)

        # /api/builds/open-folder rejects non-directory file
        code, _, _ = _http(self.base, "/api/builds/open-folder", "POST", {"path": self.sample_clip}, {"X-CS2C-Token": tok})
        self.assertEqual(code, 404)

        # RFC Range: normal, suffix, out-of-bounds, malformed
        code, b, _ = _http(self.base, "/api/video?name=test_clip.mp4", headers={"Range": "bytes=0-63"})
        self.assertEqual(code, 206)
        self.assertEqual(len(b), 64)

        code, b, _ = _http(self.base, "/api/video?name=test_clip.mp4", headers={"Range": "bytes=-32"})
        self.assertEqual(code, 206)
        self.assertEqual(len(b), 32)

        code, _, _ = _http(self.base, "/api/video?name=test_clip.mp4", headers={"Range": "bytes=999999-"})
        self.assertEqual(code, 416)

        code, _, _ = _http(self.base, "/api/video?name=test_clip.mp4", headers={"Range": "bytes=bad-range"})
        self.assertEqual(code, 416)

        # Path traversal blocked on delete
        code, _, _ = _http(self.base, "/api/clips/delete", "POST", {"name": "..\\evil.mp4"}, {"X-CS2C-Token": tok})
        self.assertEqual(code, 404)

        code, _, _ = _http(self.base, "/api/clips/delete", "POST", {"name": "not_mp4.txt"}, {"X-CS2C-Token": tok})
        self.assertEqual(code, 400)

        # Valid delete works
        code, raw, _ = _http(self.base, "/api/clips/delete", "POST", {"name": "test_clip.mp4"}, {"X-CS2C-Token": tok})
        self.assertEqual(code, 200)
        self.assertFalse(os.path.exists(self.sample_clip))

        # Drag-and-drop /api/demos/upload validates token & PBDEMS2 header
        fake_dem = b"PBDEMS2\x00" + b"\x00" * 64
        req_unauth = urllib.request.Request(
            self.base + "/api/demos/upload",
            data=fake_dem,
            headers={"X-File-Name": "dropped.dem"},
            method="POST",
        )
        with self.assertRaises(urllib.error.HTTPError) as ctx:
            urllib.request.urlopen(req_unauth, timeout=5)
        self.assertEqual(ctx.exception.code, 403)

        req_ok = urllib.request.Request(
            self.base + "/api/demos/upload",
            data=fake_dem,
            headers={"X-CS2C-Token": tok, "X-File-Name": "dropped.dem"},
            method="POST",
        )
        with urllib.request.urlopen(req_ok, timeout=5) as resp:
            self.assertEqual(resp.status, 200)
            up_res = json.loads(resp.read())
            self.assertTrue(up_res["ok"])
            self.assertEqual(up_res["total_count"], 1)

        # Steam Sync endpoints: GET status + CSRF protection on POST routes
        code, raw, _ = _http(self.base, "/api/sync/status")
        self.assertEqual(code, 200)
        sync_st = json.loads(raw)
        self.assertFalse(sync_st["signed_in"])
        self.assertEqual(sync_st["matches"], [])

        code, _, _ = _http(self.base, "/api/sync/fetch", "POST", {})
        self.assertEqual(code, 403)

        code, raw, _ = _http(self.base, "/api/sync/signout", "POST", {}, {"X-CS2C-Token": tok})
        self.assertEqual(code, 200)
        self.assertTrue(json.loads(raw)["ok"])


if __name__ == "__main__":
    unittest.main()
