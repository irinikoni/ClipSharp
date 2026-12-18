"""Build standalone portable CS2Clipper.exe, CS2Clipper-Win64.zip, and SHA256SUMS.txt via PyInstaller."""

import hashlib
import os
import shutil
import subprocess
import sys
import zipfile

ROOT = os.path.dirname(os.path.abspath(__file__))

EXCLUDED_MODULES = [
    # Tcl/Tk GUI stack (~2.8 MB compressed / ~7 MB unpacked) — replaced by pure ctypes Win32 dialogs
    "tkinter", "_tkinter", "turtle", "turtledemo", "idlelib",
    # Unused database / compression / legacy network stdlib modules
    "sqlite3", "_sqlite3", "lzma", "_lzma",
    "xmlrpc", "ftplib", "imaplib", "poplib", "smtplib", "nntplib", "telnetlib",
    # Dev / test / docs tooling
    "pytest", "unittest", "pydoc", "doctest", "pdb", "bdb", "test",
]


def _sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def main():
    dist_dir = os.path.join(ROOT, "dist")
    build_dir = os.path.join(ROOT, "build")
    spec_file = os.path.join(ROOT, "CS2Clipper.spec")
    ico_path = os.path.join(ROOT, "cs2clipper", "web", "favicon.ico")
    ver_path = os.path.join(ROOT, "version_info.txt")

    for p in (dist_dir, build_dir):
        if os.path.exists(p):
            shutil.rmtree(p, ignore_errors=True)

    cmd = [
        sys.executable, "-m", "PyInstaller",
        "--noconfirm",
        "--clean",
        "--onefile",
        "--noconsole",
        "--name", "CS2Clipper",
        "--add-data", f"{os.path.join(ROOT, 'cs2clipper', 'web')};cs2clipper/web",
        "--add-binary", f"{os.path.join(ROOT, 'cs2clipper', 'bin', 'snappy.dll')};cs2clipper/bin",
    ]
    if os.path.isfile(ico_path):
        cmd += ["--icon", ico_path]
    if os.path.isfile(ver_path):
        cmd += ["--version-file", ver_path]
    for mod in EXCLUDED_MODULES:
        cmd += ["--exclude-module", mod]
    cmd.append(os.path.join(ROOT, "main.py"))

    print("Running PyInstaller...")
    subprocess.run(cmd, cwd=ROOT, check=True)

    exe_path = os.path.join(dist_dir, "CS2Clipper.exe")
    if not os.path.isfile(exe_path):
        raise FileNotFoundError("PyInstaller did not produce dist/CS2Clipper.exe")

    # Package a clean shareable ZIP containing CS2Clipper.exe + README.md + LICENSE
    zip_path = os.path.join(dist_dir, "CS2Clipper-Win64.zip")
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        zf.write(exe_path, "CS2Clipper/CS2Clipper.exe")
        for doc in ("README.md", "LICENSE"):
            doc_p = os.path.join(ROOT, doc)
            if os.path.isfile(doc_p):
                zf.write(doc_p, f"CS2Clipper/{doc}")

    # Generate SHA256SUMS.txt for GitHub Releases verification
    sums_path = os.path.join(dist_dir, "SHA256SUMS.txt")
    with open(sums_path, "w", encoding="utf-8", newline="\n") as f:
        for artifact in (exe_path, zip_path):
            f.write(f"{_sha256_file(artifact)}  {os.path.basename(artifact)}\n")

    if os.path.isfile(spec_file):
        os.remove(spec_file)
    shutil.rmtree(build_dir, ignore_errors=True)

    exe_mb = os.path.getsize(exe_path) / (1024 * 1024)
    zip_mb = os.path.getsize(zip_path) / (1024 * 1024)
    print(f"BUILT EXE: {exe_path} ({exe_mb:.2f} MiB / {os.path.getsize(exe_path) / 1_000_000:.2f} MB dec)")
    print(f"BUILT ZIP: {zip_path} ({zip_mb:.2f} MiB / {os.path.getsize(zip_path) / 1_000_000:.2f} MB dec)")
    print(f"SHA256SUMS: {sums_path}")


if __name__ == "__main__":
    main()
