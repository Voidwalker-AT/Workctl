#!/usr/bin/env python3
"""
Reproducible Windows x64 portable release packager for WorkCtl (Section 27).
Builds Release binaries with explicit Version + SourceRevisionId, stages
workctl-terminal.exe, workctl-next.exe, wctl.cmd, WorkCtl.Predictor.dll, and
runtime payloads, and emits:
  - WorkCtl-v<version>-windows-x64-portable.zip
  - SHA256SUMS.txt
  - package_manifest.json
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import zipfile
from datetime import datetime, timezone
from pathlib import Path


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def build_env() -> dict[str, str]:
    env = os.environ.copy()
    user_profile = env.get("USERPROFILE") or str(Path.home())
    env.setdefault("USERPROFILE", user_profile)
    env.setdefault("LOCALAPPDATA", str(Path(user_profile) / "AppData" / "Local"))
    env.setdefault("APPDATA", str(Path(user_profile) / "AppData" / "Roaming"))
    env.setdefault("NUGET_PACKAGES", str(Path(user_profile) / ".nuget" / "packages"))
    return env


def resolve_commit_sha(repo_root: Path, explicit_commit: str | None) -> str:
    if explicit_commit:
        return explicit_commit.strip()
    try:
        return subprocess.check_output(
            ["git", "-C", str(repo_root), "rev-parse", "HEAD"],
            text=True,
            stderr=subprocess.DEVNULL,
        ).strip()
    except Exception:
        return "unknown"


def main() -> int:
    parser = argparse.ArgumentParser(description="Build WorkCtl Windows x64 portable release ZIP.")
    parser.add_argument("--version", required=True, help="Release version, e.g. 1.0.0-rc.2")
    parser.add_argument("--output-dir", required=True, help="Directory to write ZIP, SHA256SUMS.txt, and manifest")
    parser.add_argument("--commit", default=None, help="Override Git commit SHA embedded in InformationalVersion")
    parser.add_argument("--no-restore", action="store_true", help="Pass --no-restore to dotnet publish")
    args = parser.parse_args()

    workctl_next_root = Path(__file__).resolve().parents[1]
    repo_root = workctl_next_root.parent
    out_dir = Path(args.output_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    version = args.version.strip()
    commit = resolve_commit_sha(repo_root, args.commit)
    info_ver = f"{version}+{commit[:12]}" if commit != "unknown" else version
    zip_name = f"WorkCtl-v{version}-windows-x64-portable.zip"
    zip_path = out_dir / zip_name

    env = build_env()
    with tempfile.TemporaryDirectory(prefix="workctl_pkg_") as tmp_str:
        tmp = Path(tmp_str)
        pub_pred = tmp / "pub_predictor"
        pub_cli = tmp / "pub_cli"
        pub_term = tmp / "pub_term"
        stage = tmp / "stage"
        stage.mkdir(parents=True, exist_ok=True)

        common_props = [
            "-c", "Release",
            "--disable-build-servers",
            f"-p:Version={version}",
            f"-p:InformationalVersion={info_ver}",
            f"-p:SourceRevisionId={commit}",
            "-v", "minimal",
        ]
        if args.no_restore:
            common_props.append("--no-restore")

        projects = [
            (workctl_next_root / "src" / "WorkCtl.Predictor" / "WorkCtl.Predictor.csproj", pub_pred),
            (workctl_next_root / "src" / "WorkCtlNext" / "WorkCtlNext.csproj", pub_cli),
            (workctl_next_root / "src" / "WorkCtlTerminal" / "WorkCtlTerminal.csproj", pub_term),
        ]

        for proj, dest in projects:
            cmd = ["dotnet", "publish", str(proj), "-o", str(dest), *common_props]
            proc = subprocess.run(cmd, env=env, capture_output=True, text=True, timeout=180)
            if proc.returncode != 0:
                print(proc.stdout)
                print(proc.stderr)
                raise SystemExit(f"dotnet publish failed for {proj.name} (rc={proc.returncode})")

        # Copy merged payload: predictor -> cli -> terminal
        for src_dir in (pub_pred, pub_cli, pub_term):
            for item in src_dir.rglob("*"):
                if item.is_dir():
                    continue
                rel = item.relative_to(src_dir)
                if item.suffix.lower() == ".pdb":
                    continue
                target = stage / rel
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(item, target)

        # Create clean wctl.cmd shim inside portable bundle
        (stage / "wctl.cmd").write_text('@echo off\r\n"%~dp0workctl-next.exe" %*\r\n', encoding="ascii")

        # Verify required files exist
        required = [
            "workctl-terminal.exe",
            "workctl-terminal.dll",
            "workctl-next.exe",
            "workctl-next.dll",
            "wctl.cmd",
            "WorkCtl.Predictor.dll",
        ]
        missing = [r for r in required if not (stage / r).exists()]
        if missing:
            raise SystemExit(f"Missing required staged files: {missing}")

        # Deterministic ZIP creation (sorted entries, fixed timestamp)
        entries = sorted([p for p in stage.rglob("*") if p.is_file()], key=lambda p: p.relative_to(stage).as_posix().lower())
        manifest_files = []
        with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
            for fpath in entries:
                arcname = fpath.relative_to(stage).as_posix()
                zi = zipfile.ZipInfo(arcname, date_time=(2026, 12, 20, 0, 0, 0))
                zi.compress_type = zipfile.ZIP_DEFLATED
                data = fpath.read_bytes()
                zf.writestr(zi, data)
                manifest_files.append({
                    "path": arcname,
                    "bytes": len(data),
                    "sha256": hashlib.sha256(data).hexdigest(),
                })

    zip_sha = sha256_file(zip_path)
    zip_size = zip_path.stat().st_size
    (out_dir / "SHA256SUMS.txt").write_text(f"{zip_sha}  {zip_name}\n", encoding="utf-8")

    manifest = {
        "product": "WorkCtl",
        "package_name": "workctl-next",
        "version": version,
        "informational_version": info_ver,
        "commit": commit,
        "built_at_utc": datetime.now(timezone.utc).isoformat(),
        "zip_name": zip_name,
        "zip_bytes": zip_size,
        "zip_sha256": zip_sha,
        "file_count": len(manifest_files),
        "files": manifest_files,
    }
    (out_dir / "package_manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")

    print(f"PACKAGED: {zip_path}")
    print(f"BYTES: {zip_size}")
    print(f"SHA256: {zip_sha}")
    print(f"FILES: {len(manifest_files)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
