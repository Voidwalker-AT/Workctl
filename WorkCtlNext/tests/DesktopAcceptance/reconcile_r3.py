import hashlib
import json
import os
import subprocess
import zipfile
from pathlib import Path

def run(cmd):
    r = subprocess.run(cmd, capture_output=True, text=True)
    return {"rc": r.returncode, "stdout": r.stdout.strip(), "stderr": r.stderr.strip()}

def sha256_file(p: Path):
    return hashlib.sha256(p.read_bytes()).hexdigest().lower()

def sha256_norm_lf(p: Path):
    data = p.read_bytes().replace(b"\r\n", b"\n")
    return hashlib.sha256(data).hexdigest().lower()

active = Path(r"E:\Workspace\Active\WorkCtlNext")
git_ref = Path(r"C:\Users\hp\AppData\Local\Temp\workctl_git_ref")
staging = Path(r"E:\Workspace\Audits\WorkCtl\WorkCtl_R3_Staging")
ev_zip = Path(r"E:\Workspace\Audits\WorkCtl\WorkCtl_R3_Management_Surfaces_UTAVO_Evidence.zip")
cand_dir = active / r"src\WorkCtlTerminal\bin\Release\net10.0-windows"

report = {}

# 1. Git roots & config
report["git_active_root"] = run(["git", "-C", str(active), "rev-parse", "--show-toplevel"])
report["git_ref_root"] = run(["git", "-C", str(git_ref), "rev-parse", "--show-toplevel"])
report["git_ref_branch"] = run(["git", "-C", str(git_ref), "branch", "-vv"])
report["git_ref_head"] = run(["git", "-C", str(git_ref), "rev-parse", "HEAD"])
report["git_ref_remote"] = run(["git", "-C", str(git_ref), "remote", "-v"])
report["git_ref_status"] = run(["git", "-C", str(git_ref), "status", "--porcelain=v1"])
report["git_ref_staged"] = run(["git", "-C", str(git_ref), "diff", "--cached", "--name-status"])
report["git_ref_unstaged"] = run(["git", "-C", str(git_ref), "diff", "--name-status"])
report["git_ref_config_user"] = run(["git", "-C", str(git_ref), "config", "--list", "--show-origin"])
report["git_ref_log_top3"] = run(["git", "-C", str(git_ref), "log", "-n", "3", "--format=%H | %an <%ae> | %s"])
report["git_ref_ls_remote"] = run(["git", "-C", str(git_ref), "ls-remote", "origin", "refs/heads/feat/workctl-management-surfaces"])

# Test why git commit failed (dry-run or exact author check without mutating)
report["git_commit_dry_run"] = run(["git", "-C", str(git_ref), "commit", "--dry-run", "-m", "test"])

# 2. Source equivalence across active vs git_ref/WorkCtlNext (src, tests, docs)
sync_diffs = []
for sub in ("src", "tests", "docs"):
    a_root = active / sub
    g_root = git_ref / "WorkCtlNext" / sub
    a_files = {}
    for r, dirs, files in os.walk(a_root):
        dirs[:] = [d for d in dirs if d not in ("bin", "obj")]
        for f in files:
            p = Path(r) / f
            a_files[p.relative_to(active).as_posix()] = p
    g_files = {}
    for r, dirs, files in os.walk(g_root):
        dirs[:] = [d for d in dirs if d not in ("bin", "obj")]
        for f in files:
            p = Path(r) / f
            g_files[p.relative_to(git_ref / "WorkCtlNext").as_posix()] = p
    all_keys = sorted(set(a_files) | set(g_files))
    for k in all_keys:
        if k not in a_files:
            sync_diffs.append({"file": k, "status": "only_in_git_ref"})
        elif k not in g_files:
            sync_diffs.append({"file": k, "status": "only_in_active"})
        else:
            ha = sha256_file(a_files[k])
            hg = sha256_file(g_files[k])
            if ha != hg:
                hna = sha256_norm_lf(a_files[k])
                hng = sha256_norm_lf(g_files[k])
                sync_diffs.append({
                    "file": k,
                    "status": "crlf_only_diff" if hna == hng else "content_diff",
                    "active_sha256": ha,
                    "git_ref_sha256": hg,
                })
report["source_sync_diffs"] = sync_diffs

# 3. Candidate directory manifest
cand_manifest = []
if cand_dir.exists():
    for p in sorted(cand_dir.rglob("*")):
        if p.is_file():
            rel = p.relative_to(cand_dir).as_posix()
            cand_manifest.append({"path": rel, "bytes": p.stat().st_size, "sha256": sha256_file(p)})
report["candidate_dir"] = str(cand_dir)
report["candidate_key_binaries"] = [
    m for m in cand_manifest if m["path"] in ("workctl-terminal.exe", "workctl-terminal.dll", "workctl-next.dll", "workctl-terminal.deps.json", "workctl-terminal.runtimeconfig.json")
]
report["candidate_total_files"] = len(cand_manifest)

# 4. Evidence ZIP inspection
if ev_zip.exists():
    with zipfile.ZipFile(ev_zip, "r") as zf:
        bad = zf.testzip()
        members = [{"name": info.filename, "size": info.file_size} for info in zf.infolist()]
        sha_txt = zf.read("SHA256SUMS.txt").decode("utf-8", errors="replace") if "SHA256SUMS.txt" in zf.namelist() else ""
        r3_diff_size = len(zf.read("r3_changes.diff")) if "r3_changes.diff" in zf.namelist() else -1
    report["evidence_zip"] = {
        "exists": True,
        "bytes": ev_zip.stat().st_size,
        "sha256": sha256_file(ev_zip),
        "testzip_bad": bad,
        "member_count": len(members),
        "members": members,
        "r3_changes_diff_bytes": r3_diff_size,
        "sha256sums_lines": len([l for l in sha_txt.splitlines() if l.strip()]),
    }

# 5. Inspect 5 UTAVO run logs / exported zips for steps, assertions, screenshots
utavo_runs = []
utavo_dir = staging / "utavo_runs"
if utavo_dir.exists():
    for zp in sorted(utavo_dir.glob("*.zip")):
        with zipfile.ZipFile(zp, "r") as zf:
            names = zf.namelist()
            run_json = json.loads(zf.read("run.json").decode("utf-8")) if "run.json" in names else {}
            pngs = [n for n in names if n.endswith(".png")]
            utavo_runs.append({
                "zip": zp.name,
                "run_id": run_json.get("run_id"),
                "scenario_id": run_json.get("scenario_id"),
                "verdict": run_json.get("verdict"),
                "target_executable": run_json.get("target_executable"),
                "target_executable_sha256": run_json.get("target_executable_sha256"),
                "actual_executable_sha256": run_json.get("actual_executable_sha256"),
                "steps": [{"id": s.get("step_id"), "action": s.get("action"), "verdict": s.get("verdict")} for s in run_json.get("step_results", [])],
                "assertions": [{"id": a.get("assertion_id"), "type": a.get("type"), "verdict": a.get("verdict"), "message": a.get("message")} for a in run_json.get("assertion_results", [])],
                "cleanup_succeeded": (run_json.get("cleanup_receipt") or {}).get("succeeded"),
                "residual_pids": (run_json.get("cleanup_receipt") or {}).get("residual_pids"),
                "png_count": len(pngs),
                "evidence_audit_status": (run_json.get("evidence_audit") or {}).get("status"),
            })
report["utavo_runs"] = utavo_runs

out_path = staging / "reconciliation_report.json"
out_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
# Also save full candidate manifest
(staging / "candidate_directory_manifest.json").write_text(json.dumps(cand_manifest, indent=2), encoding="utf-8")
print(json.dumps({
    "git_active_root": report["git_active_root"],
    "git_ref_head": report["git_ref_head"],
    "git_ref_ls_remote": report["git_ref_ls_remote"],
    "git_commit_dry_run": report["git_commit_dry_run"],
    "git_ref_log_top3": report["git_ref_log_top3"],
    "source_sync_diffs_count": len(sync_diffs),
    "source_sync_non_crlf": [d for d in sync_diffs if d["status"] != "crlf_only_diff"],
    "candidate_key_binaries": report["candidate_key_binaries"],
    "candidate_total_files": report["candidate_total_files"],
    "evidence_zip_r3_diff_bytes": report.get("evidence_zip", {}).get("r3_changes_diff_bytes"),
    "utavo_run_count": len(utavo_runs),
}, indent=2))
