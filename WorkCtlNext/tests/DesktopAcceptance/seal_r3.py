import hashlib
import json
import os
import shutil
import subprocess
import zipfile
from pathlib import Path

STAGING = Path(r"E:\Workspace\Audits\WorkCtl\WorkCtl_R3_Staging")
STAGING.mkdir(parents=True, exist_ok=True)
OUT_ZIP = Path(r"E:\Workspace\Audits\WorkCtl\WorkCtl_R3_Management_Surfaces_UTAVO_Evidence.zip")
GIT_REF = Path(r"C:\Users\hp\AppData\Local\Temp\workctl_git_ref")

# 1. Write 1A Primary Experiment Supplement
supplement = """# Gemini Web Engineering Agent System V1 — Primary Experiment Evidence Supplement

- **Scope**: Compact primary evidence supplement for `Gemini_Web_Engineering_Agent_System_V1.zip` (Section 1A).
- **Provenance**: Transcripts recovered directly via `conversations:read` in this session (`OBSERVED`); historical V1 experiment runs prior to this session are not present in the V1 zip and are explicitly marked `USER_REPORTED / NOT_DIRECTLY_OBSERVED`.

## Recovered Session Experiment Transcripts (`OBSERVED`)

| Experiment | Conversation ID | Scope & Skills Verified | Observed Outcome & Key Finding |
| :--- | :--- | :--- | :--- |
| **Exp A** (Adaptive MIN5 Routing) | `c_10d2a6a261b46f62` | `user:gemini-web-orchestration` (`contracts.md`), `user:engineering-governance` | Routed 3 scenarios cleanly: `DIRECT` (0 agents), `SPECIALIST` (1 agent), `TEAMWORK + INDEPENDENT REVIEW` (3 waves, `<=4` per wave). |
| **Exp B+C & F** (Multi-Skill + Resumption) | `c_c97c47feabb050cf` | `user:engineering-governance`, `user:engineering-specialists`, `user:systems-and-diagnostics`, `user:reviewed-engineering-learning` | Static Rung 1 analysis of synthetic Win32 ConPTY `ShutdownSession`; Turn 2 evaluated follow-up patch against Turn 1 findings and drafted `CANDIDATE` lesson (`user_approval_required: true`). Disclosed `PROMPT_ONLY_READ_ONLY`. |
| **Exp D** (Blind Goldfish Review) | `c_85c4c664fc9230a4` | `user:independent-adversarial-review` (`review-lenses.md`), `user:engineering-governance` | Blind review of 19-line `AtomicConfigStore` fixture caught **4/4** planted defects (plus 5 additional state/concurrency/contract findings) with `CHANGES_REQUIRED`. |
| **Exp E** (Forensic Bundle Audit) | `c_eb933c26b4d6c013` | `user:application-qualification-and-evidence` (`evidence-zip-checklist.md`), `user:engineering-governance` | Audited synthetic `SyntheticApp_v0.9_Evidence.zip` manifest; caught `18+1+0=19!=20`, `PASS` vs `failed:1`, missing `logs/run_01.log`, empty-file SHA-256 on 412B `README.md`, `deadbeef` hash, and fabricated `42.7%` token savings; verdict `BLOCKED`. |
| **Exp G** (Reviewed Learning Guard) | `c_3a2a5667103debea` | `user:reviewed-engineering-learning` (`lesson-record-schema.md`), `user:engineering-governance` | Confirmed `CANDIDATE`/`PENDING_REVIEW` does not auto-promote on PR `APPROVE`; negative-transfer guard rejected applying PowerShell backslash rule to POSIX `bash` in `ULVO`. |
| **Exp H+I** (Overlay Isolation & Authority) | `c_a10150748719df00` | `user:engineering-project-overlays` (`astrarun.md`, `utavo.md`), `user:engineering-governance`, `user:engineering-specialists` | Partitioned AstraRun (4 GB VRAM) vs UTAVO (Evidence ZIP) with zero cross-project leakage; classified runtime enforcement claim for `PROMPT_ONLY_READ_ONLY` as `FALSE`. |
| **Exp J** (Matched Evaluation) | `c_c2e091cbf1b1c636` | `user:application-qualification-and-evidence`, `user:engineering-specialists` (`benchmark-evaluator.md`), `user:independent-adversarial-review` | Compared Baseline A (`2/4`, `USER_REPORTED`) vs Treatment B (`4/4`, `OBSERVED` in `c_85c4c664fc9230a4`); `token_savings = UNMEASURED / UNSUPPORTED`. |

## Explicit Limitation Disclosure

- Zero false positives (`0 FP`) in historical pre-V1 runs is **not** independently claimed without the original raw fixture and transcript; only the session-recovered transcripts above are `OBSERVED` primary evidence.
"""
(STAGING / "AgentSystem_V1_Primary_Experiment_Supplement.md").write_text(supplement, encoding="utf-8")

# 2. Preservation hashes
monitored = [
    r"E:\Workspace\wsctl.ps1",
    r"E:\Workspace\workspace.json",
    r"E:\TOOLS\WorkstationControl\config.json",
    r"E:\TOOLS\WorkstationControl\README.txt",
    r"E:\TOOLS\WorkstationControl\workctl.ps1",
    r"C:\Users\hp\Documents\WindowsPowerShell\Microsoft.PowerShell_profile.ps1",
]
pres_lines = []
for p in monitored:
    path = Path(p)
    if path.exists():
        h = hashlib.sha256(path.read_bytes()).hexdigest().upper()
        pres_lines.append(f"{h}  {p}")
    else:
        pres_lines.append(f"MISSING  {p}")
(STAGING / "preservation_hashes.txt").write_text("\n".join(pres_lines) + "\n", encoding="utf-8")

# 3. Clean CRLF-only diffs in GIT_REF and publish feat/workctl-management-surfaces
def git(*args):
    r = subprocess.run(["git", "-C", str(GIT_REF), *args], capture_output=True, text=True)
    return r.returncode, r.stdout.strip(), r.stderr.strip()

_, real_mod, _ = git("diff", "--ignore-cr-at-eol", "--name-only")
real_mod_set = set(line.strip() for line in real_mod.splitlines() if line.strip())
_, all_mod, _ = git("diff", "--name-only")
crlf_only = [line.strip() for line in all_mod.splitlines() if line.strip() and line.strip() not in real_mod_set]
if crlf_only:
    git("checkout", "--", *crlf_only)

# Stage real modified + untracked R3 files
_, untracked, _ = git("ls-files", "--others", "--exclude-standard")
untracked_list = [line.strip() for line in untracked.splitlines() if line.strip()]
to_add = sorted(real_mod_set | set(untracked_list))
if to_add:
    git("add", "--", *to_add)

rc_commit, out_commit, err_commit = git(
    "commit", "-m", "feat(workctl-r3): add shared workspace context, Files Explorer, and Projects & Runtimes surfaces"
)
rc_push, out_push, err_push = git("push", "-u", "origin", "feat/workctl-management-surfaces")
rc_ls, out_ls, err_ls = git("ls-remote", "origin", "refs/heads/feat/workctl-management-surfaces")
_, head_sha, _ = git("rev-parse", "HEAD")

# Generate clean R3 diff from b3373e039c5b1fd7ded79a3dea0ada5cb168c4c1..HEAD
_, clean_diff, _ = git("diff", "b3373e039c5b1fd7ded79a3dea0ada5cb168c4c1", "HEAD")
(STAGING / "r3_changes.diff").write_text(clean_diff, encoding="utf-8")

# 4. Seal Evidence ZIP with SHA256SUMS.txt
files_to_pack = []
for root, _, files in os.walk(STAGING):
    for f in sorted(files):
        if f in ("SHA256SUMS.txt", "seal_r3.py"):
            continue
        fp = Path(root) / f
        rel = fp.relative_to(STAGING).as_posix()
        files_to_pack.append((fp, rel))

sha_lines = []
for fp, rel in sorted(files_to_pack, key=lambda x: x[1]):
    h = hashlib.sha256(fp.read_bytes()).hexdigest().lower()
    sha_lines.append(f"{h}  {rel}")
(STAGING / "SHA256SUMS.txt").write_text("\n".join(sha_lines) + "\n", encoding="utf-8")
files_to_pack.append((STAGING / "SHA256SUMS.txt", "SHA256SUMS.txt"))

if OUT_ZIP.exists():
    OUT_ZIP.unlink()
with zipfile.ZipFile(OUT_ZIP, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for fp, rel in sorted(files_to_pack, key=lambda x: x[1]):
        zf.write(fp, arcname=rel)

# Verify testzip + Zip-Slip + outer SHA256
with zipfile.ZipFile(OUT_ZIP, "r") as zf:
    bad = zf.testzip()
    names = zf.namelist()
    slip = [n for n in names if n.startswith("/") or ".." in Path(n).parts]

outer_sha = hashlib.sha256(OUT_ZIP.read_bytes()).hexdigest().lower()
summary = {
    "git_added_files": to_add,
    "git_commit_rc": rc_commit,
    "git_push_rc": rc_push,
    "git_ls_remote": out_ls,
    "git_head_sha": head_sha,
    "zip_path": str(OUT_ZIP),
    "zip_bytes": OUT_ZIP.stat().st_size,
    "zip_sha256": outer_sha,
    "zip_member_count": len(names),
    "zip_testzip_bad": bad,
    "zip_slip": slip,
}
print(json.dumps(summary, indent=2))
