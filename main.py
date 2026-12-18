"""Entry point for CS2 Clipper (both source execution and standalone PyInstaller .exe)."""

import argparse
import multiprocessing

from cs2clipper.app import run_app


def main():
    multiprocessing.freeze_support()
    ap = argparse.ArgumentParser(description="CS2 Clipper — Lightweight CS2 multikill scanner & smooth POV clip renderer.")
    ap.add_argument("--port", type=int, default=0, help="Local HTTP port (0 = auto)")
    ap.add_argument("--no-browser", action="store_true", help="Start server without launching the app window")
    args = ap.parse_args()
    run_app(port=args.port, no_browser=args.no_browser)


if __name__ == "__main__":
    main()
