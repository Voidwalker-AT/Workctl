"""Launch isolated attended operator fixture for WorkCtl R8.2A.1 Closure."""
import hashlib
import json
import os
import subprocess
import time

FROZEN_DIR = r"E:\Workspace\Audits\WorkCtl\WorkCtl_R8_2A_1_Staging\qualification\frozen_candidate_r82a1_closure"
EXE_PATH = os.path.join(FROZEN_DIR, "workctl-terminal.exe")
FIXTURE_ROOT = r"C:\Users\hp\AppData\Local\Temp\workctl_r82a1_closure_attended"


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def main() -> None:
    appdata = os.path.join(FIXTURE_ROOT, "AppData", "Roaming")
    localappdata = os.path.join(FIXTURE_ROOT, "AppData", "Local")
    wctl_cfg = os.path.join(appdata, "WorkCtlNext")
    utavo_dir = os.path.join(FIXTURE_ROOT, "utavo")
    proj_a = os.path.join(FIXTURE_ROOT, "workspaces", "ProjectAlpha")
    proj_b = os.path.join(FIXTURE_ROOT, "workspaces", "ProjectBeta")

    for directory in (wctl_cfg, localappdata, utavo_dir, proj_a, proj_b):
        os.makedirs(directory, exist_ok=True)

    with open(os.path.join(proj_a, "package.json"), "w", encoding="utf-8") as f:
        json.dump(
            {
                "name": "project-alpha",
                "version": "1.0.0",
                "scripts": {"test": "echo alpha-ok", "dev": "echo alpha-dev"},
            },
            f,
            indent=2,
        )

    with open(os.path.join(proj_b, "pyproject.toml"), "w", encoding="utf-8") as f:
        f.write('[project]\nname = "project-beta"\nversion = "0.1.0"\n')

    settings_path = os.path.join(wctl_cfg, "settings.json")
    settings = {
        "SchemaVersion": 1,
        "Appearance": {
            "Theme": "Graphite",
        },
        "Intelligence": {
            "EnableCommandKnowledge": True,
            "EnableWorkspaceContextIntelligence": True,
            "EnableContextualRanking": True,
            "EnableNativePowerShellCompletion": True,
            "EnableNativePowerShellPredictor": True,
        },
    }
    with open(settings_path, "w", encoding="utf-8") as f:
        json.dump(settings, f, indent=2)

    utavo_db = os.path.join(utavo_dir, "utavo_attended.db")
    relaunch_cmd = os.path.join(FIXTURE_ROOT, "relaunch_attended.cmd")
    with open(relaunch_cmd, "w", encoding="utf-8") as f:
        f.write(
            "@echo off\r\n"
            f"set APPDATA={appdata}\r\n"
            f"set LOCALAPPDATA={localappdata}\r\n"
            f"set WORKCTL_SETTINGS_PATH={settings_path}\r\n"
            f"set UTAVO_DB_PATH={utavo_db}\r\n"
            f'start "" /D "{proj_a}" "{EXE_PATH}"\r\n'
        )

    env = dict(os.environ)
    env["APPDATA"] = appdata
    env["LOCALAPPDATA"] = localappdata
    env["WORKCTL_SETTINGS_PATH"] = settings_path
    env["UTAVO_DB_PATH"] = utavo_db

    proc = subprocess.Popen(
        [EXE_PATH, "--cwd", proj_a],
        cwd=proj_a,
        env=env,
        creationflags=subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP,
    )
    time.sleep(3)

    result = {
        "fixture_root": FIXTURE_ROOT,
        "relaunch_script": relaunch_cmd,
        "settings_path": settings_path,
        "utavo_db_path": utavo_db,
        "executable": EXE_PATH,
        "executable_sha256": sha256_file(EXE_PATH),
        "launched_pid": proc.pid,
        "alive_after_3s": proc.poll() is None,
    }
    with open(os.path.join(FIXTURE_ROOT, "launch_receipt.json"), "w", encoding="utf-8") as f:
        json.dump(result, f, indent=2)
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
