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
        import cs2clipper.recorder
        import cs2clipper.server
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


if __name__ == "__main__":
    unittest.main()
