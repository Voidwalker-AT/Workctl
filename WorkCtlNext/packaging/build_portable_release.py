#!/usr/bin/env python3
"""
Reproducible Windows x64 portable release packager for WorkCtl (Sections 17-20).
Enforces clean Git provenance (unless --allow-dirty-dev), single canonical SourceRevisionId
without duplicate InformationalVersion commit suffixing, MIT LICENSE + THIRD_PARTY_NOTICES.md
inclusion, zero bundled System.Management.Automation.dll, and deterministic ZIP metadata.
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
    env.setdefault("HOME", user_profile)
    env.setdefault("LOCALAPPDATA", str(Path(user_profile) / "AppData" / "Local"))
    env.setdefault("APPDATA", str(Path(user_profile) / "AppData" / "Roaming"))
    env.setdefault("TEMP", str(Path(user_profile) / "AppData" / "Local" / "Temp"))
    env.setdefault("TMP", str(Path(user_profile) / "AppData" / "Local" / "Temp"))
    env.setdefault("ALLUSERSPROFILE", r"C:\ProgramData")
    env.setdefault("ProgramData", r"C:\ProgramData")
    env.setdefault("ProgramFiles", r"C:\Program Files")
    env.setdefault("ProgramFiles(x86)", r"C:\Program Files (x86)")
    env.setdefault("CommonProgramFiles", r"C:\Program Files\Common Files")
    env.setdefault("CommonProgramFiles(x86)", r"C:\Program Files (x86)\Common Files")
    env.setdefault("SystemRoot", r"C:\Windows")
    env.setdefault("WINDIR", r"C:\Windows")
    env.setdefault("NUGET_PACKAGES", str(Path(user_profile) / ".nuget" / "packages"))
    return env


def resolve_git_provenance(repo_root: Path, allow_dirty_dev: bool) -> tuple[str, bool, str]:
    """Fail-closed Git HEAD and clean-tree verification."""
    try:
        head_sha = subprocess.check_output(
            ["git", "-C", str(repo_root), "rev-parse", "HEAD"],
            text=True,
            stderr=subprocess.PIPE,
        ).strip()
    except Exception as exc:
        raise SystemExit(f"PROVENANCE_ERROR: Cannot resolve Git HEAD in {repo_root}: {exc}")

    if len(head_sha) != 40 or not all(c in "0123456789abcdef" for c in head_sha.lower()):
        raise SystemExit(f"PROVENANCE_ERROR: Invalid Git HEAD SHA '{head_sha}'")

    porcelain = subprocess.check_output(
        ["git", "-C", str(repo_root), "status", "--porcelain"],
        text=True,
        stderr=subprocess.PIPE,
    ).strip()
    is_clean = (porcelain == "")
    if not is_clean and not allow_dirty_dev:
        raise SystemExit(
            "PROVENANCE_ERROR: Working tree is dirty; official release packaging requires a clean Git tree. "
            "Pass --allow-dirty-dev only for explicitly labeled development builds.\n" + porcelain[:500]
        )
    return head_sha, is_clean, porcelain


def extract_runtime_requirements(stage: Path) -> dict[str, object]:
    reqs: dict[str, object] = {}
    for name in ("workctl-terminal.runtimeconfig.json", "workctl-next.runtimeconfig.json"):
        p = stage / name
        if p.exists():
            data = json.loads(p.read_text(encoding="utf-8"))
            ro = data.get("runtimeOptions", {})
            reqs[name] = {
                "tfm": ro.get("tfm"),
                "framework": ro.get("framework"),
                "frameworks": ro.get("frameworks"),
            }
    return reqs


def main() -> int:
    parser = argparse.ArgumentParser(description="Build WorkCtl Windows x64 portable release ZIP.")
    parser.add_argument("--version", required=True, help="Release version, e.g. 1.0.0-rc.3")
    parser.add_argument("--output-dir", required=True, help="Directory to write ZIP, SHA256SUMS.txt, and manifest")
    parser.add_argument("--no-restore", action="store_true", help="Pass --no-restore to dotnet publish")
    parser.add_argument(
        "--allow-dirty-dev",
        action="store_true",
        help="Allow packaging from a dirty working tree (explicitly labeled -dirty; never for official releases)",
    )
    args = parser.parse_args()

    workctl_next_root = Path(__file__).resolve().parents[1]
    repo_root = workctl_next_root.parent
    out_dir = Path(args.output_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    commit, git_clean, _ = resolve_git_provenance(repo_root, args.allow_dirty_dev)
    version = args.version.strip()
    effective_version = version if git_clean else f"{version}-dirty"
    # Single canonical SourceRevisionId: pass -p:Version and -p:SourceRevisionId ONLY
    # (never pre-append commit to InformationalVersion, which caused duplicate short.full SHA).
    zip_name = f"WorkCtl-v{effective_version}-windows-x64-portable.zip"
    zip_path = out_dir / zip_name

    if zip_path.exists():
        raise SystemExit(f"IMMUTABILITY_ERROR: Refusing to overwrite existing release archive: {zip_path}")

    # Locate MIT LICENSE and THIRD_PARTY_NOTICES.md
    license_src = repo_root / "LICENSE"
    if not license_src.exists():
        license_src = workctl_next_root / "LICENSE"
    if not license_src.exists():
        raise SystemExit(f"LICENSE_ERROR: Repository MIT LICENSE not found at {repo_root / 'LICENSE'}")

    notices_src = workctl_next_root / "THIRD_PARTY_NOTICES.md"
    if not notices_src.exists():
        raise SystemExit(f"NOTICES_ERROR: THIRD_PARTY_NOTICES.md not found at {notices_src}")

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
            f"-p:Version={effective_version}",
            f"-p:SourceRevisionId={commit}",
            "-p:Deterministic=true",
            "-p:ContinuousIntegrationBuild=true",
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

        # Include MIT LICENSE and THIRD_PARTY_NOTICES.md (Section 17)
        shutil.copy2(license_src, stage / "LICENSE")
        shutil.copy2(notices_src, stage / "THIRD_PARTY_NOTICES.md")

        # Create clean wctl.cmd shim inside portable bundle
        (stage / "wctl.cmd").write_text('@echo off\r\n"%~dp0workctl-next.exe" %*\r\n', encoding="ascii")

        # Verify required files exist and ZERO host System.Management.Automation.dll bundled
        required = [
            "LICENSE",
            "THIRD_PARTY_NOTICES.md",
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

        bundled_sma = [p.name for p in stage.rglob("System.Management.Automation*.dll")]
        if bundled_sma:
            raise SystemExit(f"SMA_BOUNDARY_VIOLATION: Forbidden host SMA assemblies staged: {bundled_sma}")

        runtime_reqs = extract_runtime_requirements(stage)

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
        "version": effective_version,
        "target_architecture": "win-x64",
        "commit": commit,
        "git_clean": git_clean,
        "bundled_host_sma_count": 0,
        "license_included": True,
        "third_party_notices_included": True,
        "runtime_requirements": runtime_reqs,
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
