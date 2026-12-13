# WorkCtl Keyboard Shortcuts & Input Protection

WorkCtl is designed for keyboard-first navigation while keeping the native Windows shell (PowerShell 7, Windows PowerShell 5.1, CMD) completely intact. All shortcuts are managed by the single authoritative `ShortcutRegistry` and can be viewed in-app via **`Ctrl+Shift+/`** or customized in **Settings → Shortcuts (`Ctrl+,`)**.

---

## 1. Safety & Input Protection Guarantees

- **Native Shell Ownership**: `Ctrl+C`, `Tab`, `Shift+Tab`, `Enter`, `Backspace`, `Escape`, `Space`, `Ctrl+Z`, `Ctrl+D`, `Ctrl+L`, `Ctrl+R`, `Ctrl+A`, `Ctrl+E`, `Ctrl+K`, `Ctrl+U`, and `Ctrl+W` are permanently protected for native ConPTY / PSReadLine / CMD input and cannot be bound to WorkCtl actions.
- **International AltGr Safety**: On Windows international keyboard layouts, `AltGr` is delivered as `Ctrl+Alt`. WorkCtl rejects any `Ctrl+Alt+<printable>` binding during validation and never intercepts it at runtime, preserving `@`, `€`, `{`, `}`, `[`, `]`, `~`, and `\`.
- **OS-Reserved Protection**: `Ctrl+Shift+Esc`, `Alt+F4`, `Alt+Tab`, and `Ctrl+Alt+Delete` are rejected by validation.
- **Text-Input Focus Protection**: When a search filter, Assistant prompt, or Settings input field has focus, standard editing chords (`Ctrl+C`, `Ctrl+V`, `Ctrl+X`, `Ctrl+A`, `Ctrl+Z`, `Backspace`, `Delete`, `Enter`) always belong to the text box.
- **Scoped Conflict Detection**: Identical chords in mutually exclusive module scopes (for example, `Ctrl+F` in Files vs. Task Manager vs. Packages) are allowed, while any collision within the same scope or with `Global` scope is blocked before saving.

---

## 2. Default Shortcut Inventory

### Navigation & Application (`Global`)
| Chord | Action | Description |
|---|---|---|
| `Ctrl+Shift+K` | Open Command Palette | Open the grouped Command Palette. |
| `Ctrl+Shift+M` | Open Tools Menu | Open the compact workstation Tools menu. |
| `Ctrl+,` | Open Settings | Open Settings without closing active shell tabs (required binding). |
| `Ctrl+Shift+/` | Keyboard Shortcut Reference | Open the searchable Shortcut Quick Reference overlay. |
| `Ctrl+Shift+Enter` | Focus Active Terminal | Close overlays and return keyboard focus to the active native shell. |

### Workstation Modules (`Global`)
| Chord | Action | Description |
|---|---|---|
| `Ctrl+Shift+T` | Open Task Manager | Toggle the guarded Task Manager drawer. |
| `Ctrl+Shift+E` | Open Files Explorer | Toggle the Files Explorer drawer. |
| `Ctrl+Shift+P` | Open Development & Runtimes | Toggle the WSCTL / ULVO / UTAVO drawer. |
| `Ctrl+Shift+G` | Open Packages | Toggle the WinGet & Scoop Packages drawer. |
| `Ctrl+Shift+A` | Open Local AI Assistant | Toggle the grounded Local AI Assistant panel. |
| `Ctrl+Shift+H` | Open Unified Command Guide | Toggle the verified Unified Command Guide. |

### Terminal Tabs & Viewport (`Global` / `Terminal`)
| Chord | Scope | Action |
|---|---|---|
| `Ctrl+Shift+N` | Global | New Default Shell Tab |
| `Ctrl+Shift+O` | Global | Open Shell Profile Picker (`PowerShell 7`, `WinPS 5.1`, `CMD`) |
| `Ctrl+Shift+W` | Global | Close Active Tab (confirms if running) |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Global | Next / Previous Terminal Tab |
| `Alt+1` .. `Alt+4` | Global | Select Terminal Tab 1–4 |
| `Ctrl+Shift+F` | Terminal | Find in Terminal scrollback |
| `Ctrl+Shift+C` / `Ctrl+Shift+V` | Terminal | Copy Selection / Paste into Terminal |
| `Ctrl+=` / `Ctrl+-` / `Ctrl+0` | Terminal | Zoom In / Zoom Out / Reset Font Size |

### Contextual Module Shortcuts
| Scope | Chord | Action |
|---|---|---|
| `Files` | `Ctrl+F` / `Alt+Up` / `F5` | Search Files / Parent Directory / Refresh Directory |
| `Tasks` | `Ctrl+F` / `F5` | Search Processes / Refresh Snapshot |
| `Tasks` | `Alt+M` / `Alt+C` / `Alt+P` / `Alt+N` | Sort by RAM / Sampled CPU / PID / Name |
| `Packages` | `Ctrl+F` / `F5` | Search Packages / Force Refresh Inventory |
| `Development` | `Ctrl+F` / `F5` | Search Projects & Runtimes / Reload Status |
| `Assistant` | `Ctrl+Enter` | Submit Assistant Query |
| `Settings` | `Ctrl+F` / `Ctrl+S` | Focus Settings Search / Validate & Save Draft |

---

## 3. Manual Desktop Verification Checklist

Because automated tests run in a headless environment, verify these interactive desktop behaviors on a live Windows desktop session before marking desktop acceptance complete:

1. Launch `workctl-terminal.exe` and verify the simplified toolbar (`WORKCTL`, `+`, `▾`, dynamic tabs, `Tools ▾`, `?`, `⚙`) leaves full vertical space for the ConPTY viewport.
2. Press `Ctrl+Shift+/` to open the Shortcut Quick Reference, type `task`, verify live filtering, and press `Escape` to return focus to the shell.
3. Open **Settings (`Ctrl+,`) → Shortcuts**, click **Record** on an action, test:
   - Recording `Ctrl+Alt+Q` → blocked with AltGr conflict message.
   - Recording `Ctrl+C` → blocked with native shell protection message.
   - Recording `Ctrl+Shift+Esc` → blocked with OS-reserved message.
   - Recording a valid custom chord, saving (`Ctrl+S`), restarting WorkCtl, and verifying persistence.
4. Resize the window below `960px` width and toggle Task Manager (`Ctrl+Shift+T`): verify the drawer adapts cleanly to full-content overlay width without terminating or blanking the active ConPTY session, then widen above `960px` and confirm split-drawer width (`420–620px`).
5. Confirm native shell typing (`Ctrl+C`, `Tab` completion, `Ctrl+R`, and international AltGr characters) remains completely unobstructed.
