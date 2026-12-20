# Changelog

All notable changes to WorkCtl are documented in this file.

## [1.0.0-rc.3] - 2026-12-20

### Security & Authority
- Enforced single authoritative wildcard loopback destination check in `DevelopmentServiceActionAuthority` (`reval.WildcardMappingVerified ?? currentEp.WildcardLoopbackVerified`) so fresh negative/unavailable revalidation cannot be overridden by older positive flags.
- Added W01–W15 wildcard regression matrix with recording-launcher invocation assertions and live Windows TCP listener controls.

### Packaging, Provenance & CI
- Removed duplicate `InformationalVersion` + `SourceRevisionId` commit formatting; single canonical commit identity emitted across CLI `--version`, manifest, and release metadata.
- Enforced clean Git worktree provenance, MIT `LICENSE` and `THIRD_PARTY_NOTICES.md` inclusion, and zero bundled host `System.Management.Automation.dll` assertion in `build_portable_release.py`.
- Added Scoop `pre_install` / `pre_uninstall` guards for `Microsoft.WindowsDesktop.App` 10.x runtime prerequisite and running-application protection (no forced close).
- Documented T0–T9 test execution policy (`TEST_EXECUTION_POLICY.md`) and updated GitHub Actions CI to run hosted-safe T0/T1/T2 tests + Python evaluator suite + package integrity verification.

### Documentation & Privacy
- Removed wrong-application screenshots from `main` in independent privacy commit `5fe30f5460fb23a279fb4ee4498a7319a97f08b3` and kept `README.md` text-only pending operator visual inspection of replacement captures.

## [1.0.0-rc.2] - 2026-12-20
### Security & Reliability
- **P1 (Fail-Closed Revalidation)**: Removed synthetic snapshot construction, `ObservedAtUtc` fabrication, and legacy boolean-only launch paths from `ServiceBrowserLaunchPolicy` and `VisualPreviewPaneControl`; all browser launches require fresh authoritative `EndpointRevalidationContext` revalidation.
- **P2 (Wildcard Endpoint Authority)**: Removed unconditional `WildcardMappingVerified = true` overrides across UI and revalidation callers; wildcard listeners (`0.0.0.0` / `[::]`) are now verified against the live OS-wide TCP listening table to block loopback-shadowing conflicts.
- **P3 (Pre-Launch Cancellation & Context Gate)**: Added pre-launch cancellation and UI/session context validity re-checks immediately before `ShellExecute` launch while preserving OS-level TOCTOU disclosure.
- **Preview Invalidation**: Upgraded `InvalidateStaleServicePreviews` to verify full authoritative endpoint identity (`IsEndpointIdentityStillActive`) and cancel in-flight preview actions upon invalidation.
- **Startup & Readiness Hardening**: Moved `UpdateSessionEffectivePath` Stage 1 (`ProviderReady`) overlay computation off the WPF UI dispatcher thread into single-flight background execution, and enforced strict `ReadinessStage >= minimumStage` checks in `TryAwaitOrRefreshPreparedSnapshotAsync` and `IntelligenceIpcHandler`.

### Productization & Repository Consolidation
- Added reproducible in-repo Windows x64 portable release packager (`WorkCtlNext/packaging/build_portable_release.py`).
- Consolidated public documentation (`README.md`, `LICENSE`, `SECURITY.md`, `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, `CHANGELOG.md`, `AGENTS.md`, `ARCHITECTURE_DEBT.md`, `INSTALLATION_AND_PACKAGING.md`) and GitHub CI workflow / issue / PR templates.
- Verified Release build (`0` warnings, `0` errors), full .NET regression (`965/965` passed), and Python evaluator suite (`29/29` passed).

## [1.0.0-rc.1] - 2026-12-20
- Milestone B Windows productization: Scoop `workctl-next` packaging, `%LOCALAPPDATA%\WorkCtl\settings.json` authority, and legacy `workctl.cmd` coexistence.
- Milestone A (R8.2A.2 Phase 4B.1) stabilization closure and evidence archival.
