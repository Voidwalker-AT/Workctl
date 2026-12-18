import json
import os
import subprocess
import sys

ROOT = r"E:\Workspace\Audits\WorkCtl\WorkCtl_R8_2A_1_Staging\qualification\utavo_dogfood_r82a1_closure"
SC_DIR = os.path.join(ROOT, "scenarios")
DISP_CLI = os.path.join(ROOT, "disposable_cli")
DISP_DESKTOP = os.path.join(ROOT, "disposable_desktop")
DB_PATH = os.path.join(ROOT, "dogfood.sqlite")
CAND = r"E:\Workspace\Audits\WorkCtl\WorkCtl_R8_2A_1_Staging\qualification\frozen_candidate_r82a1_closure"
CLI_EXE = os.path.join(CAND, "workctl-next.exe")
TERM_EXE = os.path.join(CAND, "workctl-terminal.exe")
UTAVO = r"C:\Users\hp\scoop\apps\utavo\current\utavo.exe"

os.makedirs(SC_DIR, exist_ok=True)
os.makedirs(DISP_CLI, exist_ok=True)
os.makedirs(DISP_DESKTOP, exist_ok=True)

# Prepare isolated desktop fixture folders
proj_dir = os.path.join(DISP_DESKTOP, "ProjectAlpha")
settings_dir = os.path.join(DISP_DESKTOP, "settings")
data_dir = os.path.join(DISP_DESKTOP, "data")
utavo_dir = os.path.join(DISP_DESKTOP, "utavo")
for d in (proj_dir, settings_dir, data_dir, utavo_dir):
    os.makedirs(d, exist_ok=True)

settings_path = os.path.join(settings_dir, "settings.json")
with open(settings_path, "w", encoding="utf-8") as f:
    json.dump({
        "SchemaVersion": 1,
        "Intelligence": {
            "EnableCommandKnowledge": True,
            "EnableWorkspaceContextIntelligence": True,
            "EnableContextualRanking": True,
            "EnableNativePowerShellCompletion": True,
            "EnableNativePowerShellPredictor": True
        }
    }, f, indent=2)

cli_scenario = {
    "schema_version": 1,
    "id": "workctl-r82a1-closure-cli-v1",
    "name": "WorkCtl R8.2A.1 Closure Frozen CLI Health & Catalog",
    "description": "UTAVO v1.4.1 CLI dogfood qualification for frozen_candidate_r82a1_closure workctl-next.exe.",
    "target": {
        "kind": "cli_application",
        "product": "WorkCtl",
        "version": "R8.2A.1-closure",
        "executable": CLI_EXE,
        "executable_sha256": "73a3f32cbf39340705bbfa762de15b12ce03cb8519b6af896d45a4fecc80e604",
        "working_dir": DISP_CLI
    },
    "execution": {
        "provider": "cli",
        "runtime_provider": "native",
        "timeout_seconds": 30.0,
        "step_timeout_seconds": 15.0,
        "session_mode": "qualification",
        "launch_lane": "FROZEN_PACKAGED_LAUNCH"
    },
    "scope": {
        "authority_level": "READ_ONLY",
        "target_source_mutation": False,
        "disposable_state_required": True,
        "network": "disabled",
        "protected_paths": [
            r"E:\Workspace\Active\WorkCtlNext",
            r"E:\Workspace\Active\ProofStack"
        ]
    },
    "steps": [
        {
            "id": "ver",
            "action": "run_command",
            "command": [CLI_EXE, "--version"],
            "expected_exit_code": 0
        },
        {
            "id": "wsctl_cat",
            "action": "run_command",
            "command": [CLI_EXE, "knowledge", "--query", "wsctl", "--json"],
            "expected_exit_code": 0
        }
    ],
    "assertions": [
        {"id": "a_exit", "type": "exit_code_equals", "expected": 0, "meaningful": True},
        {"id": "a_fs", "type": "no_unauthorized_fs_changes", "meaningful": True, "target": CAND}
    ],
    "approval_required": True,
    "tags": ["workctl", "r82a1", "closure", "cli"]
}

desktop_scenario = {
    "schema_version": 1,
    "id": "workctl-r82a1-closure-desktop-v1",
    "name": "WorkCtl R8.2A.1 Closure Frozen Desktop Launch & Isolation",
    "description": "UTAVO v1.4.1 desktop dogfood qualification for frozen_candidate_r82a1_closure workctl-terminal.exe.",
    "target": {
        "kind": "desktop_application",
        "product": "WorkCtl",
        "version": "R8.2A.1-closure",
        "executable": TERM_EXE,
        "executable_sha256": "45887eb5cb7b321d683f766c82b310cce27d64bad80c939486b07c3742c3a4cc",
        "working_dir": proj_dir,
        "args": ["--cwd", proj_dir],
        "env": {
            "WORKCTL_SETTINGS_PATH": settings_path,
            "APPDATA": settings_dir,
            "LOCALAPPDATA": data_dir,
            "WORKCTL_SETTINGS_DIR": settings_dir,
            "WORKCTL_DATA_DIR": data_dir,
            "UTAVO_DB_PATH": os.path.join(utavo_dir, "utavo.sqlite")
        }
    },
    "execution": {
        "provider": "desktop",
        "runtime_provider": "native",
        "desktop_backend": "uia",
        "timeout_seconds": 60.0,
        "step_timeout_seconds": 20.0,
        "session_mode": "qualification",
        "launch_lane": "FROZEN_PACKAGED_LAUNCH"
    },
    "scope": {
        "authority_level": "APPROVED_INTERACTION",
        "target_source_mutation": False,
        "disposable_state_required": True,
        "network": "disabled",
        "protected_paths": [
            r"E:\Workspace\Active\WorkCtlNext",
            r"E:\Workspace\Active\ProofStack"
        ]
    },
    "steps": [
        {"id": "launch", "action": "launch_application", "description": "Launch frozen WorkCtl R8.2A.1 closure candidate"},
        {"id": "settle", "action": "sleep", "params": {"seconds": 2.5}},
        {"id": "discover", "action": "discover_windows", "description": "Discover owned WorkCtl window"},
        {"id": "dialogs", "action": "detect_error_dialogs", "description": "Verify zero crash/error dialogs"},
        {"id": "shot", "action": "capture_screenshot", "description": "Capture PrintWindow screenshot"},
        {"id": "ocr", "action": "observe_text", "description": "Observe visible viewport text"},
        {"id": "close", "action": "close_application", "description": "Gracefully close owned WorkCtl instance"}
    ],
    "assertions": [
        {"id": "a_win", "type": "window_exists", "description": "WorkCtl main window exists", "meaningful": True},
        {"id": "a_shot", "type": "screenshot_valid", "description": "Target window screenshot is valid", "meaningful": True, "target": "shot"},
        {"id": "a_clean", "type": "no_residual_owned_session", "description": "Zero residual owned processes after close", "meaningful": True},
        {"id": "a_fs", "type": "no_unauthorized_fs_changes", "description": "Frozen candidate untouched", "meaningful": True, "target": CAND},
        {"id": "a_ocr", "type": "ocr_text_contains", "description": "OCR confirms isolated ProjectAlpha startup", "expected": "ProjectAlpha", "meaningful": True}
    ],
    "evidence": {
        "recording_level": "detailed",
        "capture_screenshots": True,
        "require_screenshots": True,
        "capture_before_after_screenshots": False,
        "capture_failure_screenshot": True,
        "capture_stdout_stderr": True,
        "capture_process_observations": True,
        "redact_secrets": True
    },
    "cleanup": {
        "close_owned_application": True,
        "terminate_descendants": True,
        "remove_owned_disposable_state": False,
        "preserve_evidence_on_failure": True
    },
    "approval_required": True,
    "tags": ["workctl", "r82a1", "closure", "desktop"]
}

def run_utavo(args):
    proc = subprocess.run([UTAVO, "--db-path", DB_PATH] + args, capture_output=True, text=True)
    return proc.returncode, proc.stdout.strip(), proc.stderr.strip()

results = {}
for sc, disp in [(cli_scenario, DISP_CLI), (desktop_scenario, DISP_DESKTOP)]:
    sc_path = os.path.join(SC_DIR, f"{sc['id']}.json")
    with open(sc_path, "w", encoding="utf-8") as f:
        json.dump(sc, f, indent=2)
    reg_rc, reg_out, reg_err = run_utavo(["dogfood", "scenario", "register", sc_path, "--json"])
    app_rc, app_out, app_err = run_utavo(["dogfood", "scenario", "approve", sc["id"], "--json"])
    run_rc, run_out, run_err = run_utavo(["dogfood", "run", "--disposable-dir", disp, "--json", sc["id"]])
    results[sc["id"]] = {
        "register_rc": reg_rc,
        "approve_rc": app_rc,
        "run_rc": run_rc,
        "run_stdout": run_out[:4000],
        "run_stderr": run_err[:1000]
    }
    print(f"=== {sc['id']} (rc={run_rc}) ===")
    print(run_out[:2000])
    if run_err:
        print("STDERR:", run_err[:500])

summary_path = os.path.join(ROOT, "r82a1_closure_dogfood_summary.json")
with open(summary_path, "w", encoding="utf-8") as f:
    json.dump(results, f, indent=2)
print("SUMMARY_WRITTEN:", summary_path)
