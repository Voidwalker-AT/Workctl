# Security Policy

## Supported Versions
| Version | Supported |
| --- | --- |
| `1.0.0-rc.2` (`main`) | Yes |
| `< 1.0.0-rc.2` | No |

## Security Model & Invariants
WorkCtl enforces fail-closed workstation boundaries:
1. **Read-Only Observation**: Process-tree and TCP listening socket observation uses read-only Win32 APIs. WorkCtl never sends active HTTP probes to observed ports and never embeds WebView2.
2. **Single Endpoint Action Authority**: System browser launches require an explicit user gesture, positive HTTP evidence, fresh authoritative `(PID, CreationTimeUtcTicks, LocalAddress, LocalPort, AddressFamily, Transport)` snapshot revalidation, unshadowed loopback/wildcard verification, and pre-launch cancellation/context checks.
3. **OS-Level TOCTOU Disclosure**: Bounded fresh ownership revalidation runs immediately before `ShellExecute` launch; an OS-level TOCTOU window still exists between final socket observation and browser connection.
4. **No Silent Shell Execution**: Management drawers and the read-only CLI never auto-execute mutating commands or project scripts.
5. **Secret Redaction**: Untrusted display names and context packets pass through redaction filters; `.env` secrets are never read into assistant context packets.

## Reporting a Vulnerability
Please report suspected security vulnerabilities privately via [GitHub Security Advisories](https://github.com/Voidwalker-AT/Workctl/security/advisories/new) rather than opening a public issue. Include reproduction steps, affected version (`wctl --version`), and expected vs. observed behavior.
