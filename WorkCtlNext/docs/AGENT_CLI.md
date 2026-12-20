# WorkCtl Next — Agent-First Structured CLI Contract (R4.1)

AI coding agents invoke `workctl` (session-scoped shim inside WorkCtl terminals, or `workctl-next.exe` directly from `src\WorkCtlNext\bin\Release\net10.0\workctl-next.exe`) without entering interactive TUI alt-screen. Agent CLI always initializes `CapabilityDispatcher` with `DispatcherPolicyMode.ReadOnly` and `CallerSurface.AgentCli`. Live terminal window IPC is deferred to R5.2; standalone CLI invocations honestly report `liveWindowContext.available = false`.

## Commands
- `workctl --help`
- `workctl capabilities [--compact] --json`
- `workctl context [--project <id>] [--detailed] [--compact] [--include-env-status] --json`
- `workctl project list [--category <cat>] [--tag <tag>] [--detailed] [--compact] [--limit <n>] --json` (legacy alias: `projects`)
- `workctl project inspect <project> [--compact] --json` (legacy alias: `project-inspect`)
- `workctl-next runtimes [--include-projects] [--limit <n>] --json`
- `workctl-next health --json`
- `workctl-next suggest [--query <text>] [--project <id>] [--limit <n>] --json`
- `workctl-next ls [--path <dir>] [--limit <n>] --json` (alias: `dir`)
- `workctl-next stat --path <target> --json` (alias: `inspect-file`)
- `workctl-next preview --path <file> [--limit <lines>] --json`
- `workctl-next resolve --path <target> [--cwd <dir>] --json`
- `workctl-next tasks [--sort <cpu|mem|pid|name>] [--filter <text>] [--limit <n>] --json`
- `workctl-next tasks inspect --pid <pid> --json`
- `workctl-next processes [--limit <n>] --json`
- `workctl-next storage --json`
- `workctl-next network --json`
- `workctl-next git [--path <dir>] --json`
- `workctl-next packages [--query <text>] [--limit <n>] --json`
- `workctl-next utavo --json`
- `workctl-next guide [--query <text>] [--category <provider>] [--limit <n>] --json`
- `workctl-next assist-context [--path <file>] [--query <text>] [--cwd <dir>] [--limit <n>] --json`

## Blocked Operations on Agent CLI
- Filesystem mutating verbs (`rm`, `delete`, `del`, `mv`, `move`, `cp`, `copy`, `mkdir`, `rename`) exit immediately with **exit code `2`** and `error.code = "POLICY_BLOCKED"`.
- Process termination (`kill`, `terminate`, `end-task`) and interactive/captured shell passthrough (`pwsh`, `cmd`, `fg`, `run`) exit immediately with **exit code `2`** and `error.code = "POLICY_BLOCKED"`.
- Arbitrary PowerShell/shell pipelines (`|`, `&&`, `;`, `>`, `$(`) are not accepted on Agent CLI.

## Guarantees & Exit Codes
1. **Valid JSON on stdout** (compact single-line UTF-8 JSON by default; `--pretty` supported).
2. **Zero ANSI escapes** on both stdout and stderr.
3. **Predictable Exit Codes**: `0=ok`, `1=operational/error`, `2=usage/policy (POLICY_BLOCKED)`, `3=not_found/ambiguous`, `4=provider_unavailable`, `5=timeout/cancelled`.
