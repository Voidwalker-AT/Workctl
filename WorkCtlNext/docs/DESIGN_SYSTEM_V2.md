# WorkCtl Native Desktop Design System V2

## Surface Hierarchy (Monochrome First)
| Token | Hex | Role |
|---|---|---|
| `SurfaceWindowBrush` | `#0D0D0D` | Window & main content canvas |
| `SurfaceTerminalBrush` | `#101010` | ConPTY viewport & code/command blocks |
| `SurfaceNavBrush` | `#171717` | Toolbar, left Settings navigation, Assistant drawer backdrop |
| `SurfacePanelBrush` | `#1C1C1C` | Cards, response bubbles, menus, tooltips |
| `SurfaceControlBrush` | `#252525` | Buttons, inputs, interactive controls |
| `SurfaceHoverBrush` | `#2D2D2D` | Hover state |
| `SurfaceSelectedBrush` | `#343434` | Active/selected row or pressed state |
| `BorderSubtleBrush` | `#383838` | Crisp 1px structural dividers |
| `TextPrimaryBrush` | `#F0F0F0` | Primary readable text |
| `TextSecondaryBrush` | `#B0B0B0` | Secondary descriptions |
| `TextMutedBrush` | `#929292` | Footer metadata & hints |

## Restrained Semantic Accents
Used only for small icons, 2px category bars, badges, and status text — never full-pane fills:
- Files `#81A1C1` · Development `#B48EAD` · Packages `#88C0D0` · Assistant `#C4B5D4`
- Success `#A3BE8C` · Warning `#EBCB8B` · Error `#E58088`

## Native Chrome & Vector Iconography
- **Dark Title Bar**: Enabled via `DwmSetWindowAttribute` (`DWMWA_USE_IMMERSIVE_DARK_MODE = 20`, fallback `19`) in `MainWindow.SourceInitialized`, preserving native Windows dragging, Snap Layouts, DPI, and system menu.
- **Vector Icons**: All toolbar and overlay icons are defined as native WPF `Geometry` resources in `App.xaml` (Settings gear, New Tab, Profile chevron, Tools, Shortcuts, Search, Back, Close, Files, Tasks, Development, Packages, Assistant, Guide, Warning, Error) with `AutomationProperties.Name` and tooltips.
