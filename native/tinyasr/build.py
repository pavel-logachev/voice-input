#!/usr/bin/env python
"""Builds tinyasr.dll for the Voice Input installer from a pinned commit of github.com/dkaraush/tinyasr.

Needs git, Rust (x86_64-pc-windows-msvc) and the MSVC build tools. Output in build/out:
tinyasr.dll (static CRT, no VC++ redistributable needed), silero_vad.onnx and the GPL-3.0 LICENSE.
"""
from __future__ import annotations

import gzip
import hashlib
import os
import shutil
import subprocess
from pathlib import Path

REPOSITORY = "https://github.com/dkaraush/tinyasr"
COMMIT = "074a32767c4e9a1088355399156372b38ee09354"
VAD_SHA256 = "f6f4407b41e05e277e7f5cfd9b9ae957b1dfe763c6076a934734c0b448e09b31"


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def run(command: list[str], cwd: Path, env: dict[str, str] | None = None) -> None:
    print("+", subprocess.list2cmdline(command), flush=True)
    subprocess.run(command, cwd=cwd, check=True, env=env, timeout=1800)


def main() -> int:
    here = Path(__file__).resolve().parent
    source = here / "build" / "src"
    out = here / "build" / "out"
    if not (source / ".git").is_dir():
        source.parent.mkdir(parents=True, exist_ok=True)
        run(["git", "clone", "--filter=blob:none", "--no-checkout", REPOSITORY, str(source)], here)
    run(["git", "fetch", "--depth", "1", "origin", COMMIT], source)
    run(["git", "checkout", "--force", COMMIT], source)

    env = dict(os.environ)
    env["RUSTFLAGS"] = (env.get("RUSTFLAGS", "") + " -C target-feature=+crt-static").strip()
    run(["cargo", "build", "--release", "--target", "x86_64-pc-windows-msvc"], here, env)

    if out.exists():
        shutil.rmtree(out)
    out.mkdir(parents=True)
    shutil.copy2(here / "target" / "x86_64-pc-windows-msvc" / "release" / "tinyasr.dll", out / "tinyasr.dll")
    vad = out / "silero_vad.onnx"
    vad.write_bytes(gzip.decompress((source / "models" / "silero_vad.onnx.gz").read_bytes()))
    if sha256(vad) != VAD_SHA256:
        raise RuntimeError(f"silero_vad.onnx checksum mismatch: {sha256(vad)}")
    shutil.copy2(source / "LICENSE", out / "LICENSE")
    (out / "SOURCE.txt").write_text(f"{REPOSITORY}/tree/{COMMIT}\n", encoding="utf-8")
    print(f"TINYASR_BUILD_PASS dll={out / 'tinyasr.dll'} sha256={sha256(out / 'tinyasr.dll')}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
