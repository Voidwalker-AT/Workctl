# WorkCtl Test Execution Policy (Tiers T0–T9)

All WorkCtl test runs MUST emit unique, non-overwriting TRX filenames (for example `workctl_<tier>_<utc_timestamp>.trx`) so failed runs are preserved alongside subsequent passing runs.

## Tier Taxonomy

- **T0 — Pure Unit Tests**: Deterministic in-process logic, parsers, security authority policy, settings schema, version formatting, and command catalog contracts. Run in both local regression and hosted GitHub Actions CI.
- **T1 — Module Integration**: Multi-component in-process integration (IPC framing, predictor dispatch, readiness stage transitions, snapshot invalidation). Run in both local regression and hosted CI.
- **T2 — Concurrency & Lifecycle**: Coalesced refresh, cancellation gates, re-entrancy locks, and deterministic race controls. Never serialized to mask races. Run in both local regression and hosted CI.
- **T3 — Host-Dependent Integration (`[Trait("Tier", "T3_HostIntegration")]`)**: Tests requiring workstation-local binaries or host ConPTY/OS timing (Neovim `nvim.exe`, local ULVO/WSCTL Scoop installations, live Python TCP listener / file-watcher timing). **Always executed in full local workstation regression** (`dotnet test WorkCtlNext/tests/WorkCtlNext.Tests/WorkCtlNext.Tests.csproj -c Release`), and explicitly separated via `--filter "Tier!=T3_HostIntegration"` on GitHub hosted `windows-latest` runners where Neovim/ULVO/WSCTL are not installed. No test is ever silently skipped.
- **T4 — Production Desktop**: Installed `workctl-terminal.exe` launch, owned-window screenshot validation (SC01–SC12), graceful `WM_CLOSE`, and settings authority checks.
- **T5 — Performance**: Bounded cold initialization (30 independent trials, 45 ms completion deadline, 35 ms readiness wait) and warm production IPC matrix (>= 200 requests).
- **T6 — Resource Retention**: Matched-state natural resource retention (private bytes, working set, handles, threads, owned child processes; zero forced GC).
- **T7 — UTAVO Dogfood**: Real isolated UTAVO v1.4.1 fail-to-pass verification workflow with real run IDs and run comparison.
- **T8 — Operator Acceptance**: Attended human verification checklist (marked `PENDING_OPERATOR` until completed by the operator).
- **T9 — Independent Evidence Review**: Fresh-context adversarial audit against primary receipts and sealed Evidence ZIPs.
