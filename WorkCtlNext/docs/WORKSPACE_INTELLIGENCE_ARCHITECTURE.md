# WorkCtl Workspace Intelligence Architecture

## 1. Authoritative Ownership Map

| Information | Authoritative Source | Existing WorkCtl Access | Refresh Strategy | Sensitivity |
| :--- | :--- | :--- | :--- | :--- |
| Registered projects & actions | `E:\Workspace\workspace.json` (WSCTL) | `WsctlProvider` + `WorkspaceDiscoveryEngine` | Event-driven + bounded reconciliation | Low (metadata only) |
| Runtime & environment bindings | `.ulvo/manifest.toml` & `ulvo` CLI (ULVO v1.6.x) | `UlvoProvider` + `WorkspaceDiscoveryEngine` | On-demand + manifest change | High for vault (vault strictly excluded) |
| Qualification & verification | `utavo` CLI (UTAVO v1.0.x) | `UtavoProvider` | On-demand read-only checks | Low |
| Git repository & worktree state | `.git/HEAD`, `.git` worktree pointers, `git` CLI | `GitProvider` + `WorkspaceDiscoveryEngine` | Fast metadata parse + on-demand `git status` | Low |
| Installed packages | WinGet / Scoop | `PackageProvider` | Cached with TTL | Low |
| Sealed audit evidence | `E:\Workspace\Audits\**\*.zip` | `WorkspaceDiscoveryEngine` | Metadata-only (name, size, timestamp) | Medium (no private extraction) |
| Derived workspace index | `%LOCALAPPDATA%\WorkCtl\workspace_index.json` | `WorkspaceKnowledgeIndexStore` | Rebuildable derived cache outside Git | Derived only |

## 2. Privacy, Exclusion & Traversal Policy
- **Excluded directories**: `.git`, `node_modules`, `.venv`, `venv`, `env`, `__pycache__`, `bin`, `obj`, `target`, `dist`, `build`, `.pytest_cache`, `.cache`, `.tmp`, `TempBuild`, `Backups`, `.ulvo/vault`, `vault`.
- **Excluded sensitive/binary files**: `.env`, `.env.*`, `*.pem`, `*.key`, `*.pfx`, `*.p12`, `*secret*`, `*credential*`, `*token*`, `id_rsa*`, `id_ed25519*`, `ConsoleHost_history.txt`, model weights (`.gguf`, `.pt`, `.pth`, `.safetensors`, `.onnx`, `.ckpt`), datasets (`.parquet`).
- **Content indexing**: Strictly limited to approved documentation (`README*.md`, `AGENTS.md`, `docs/*.md`) and supported manifests under a 256 KB default cap. Manifests and scripts are never executed.
- **Symlink / junction safety**: Directory reparse points are resolved via `ResolveLinkTarget(true)`. Targets outside approved managed roots or creating cycles are skipped.

## 3. Layered Workspace RAG & LoRA/QLoRA Decision
- **Layer A (Structured Lookup)**: Exact project ID, longest-prefix path ownership, ULVO runtime binding, git branch/worktree, and explicit freshness.
- **Layer B (Keyword Retrieval)**: Token-scored retrieval across project-scoped manifests, docs, actions, and audit evidence with zero cross-project leakage.
- **Layer C (Embeddings / Semantic Retrieval)**: **DEFERRED** — structured + keyword retrieval achieves deterministic exactness on project/path/runtime/evidence queries without downloading an unapproved embedding model or adding background RAM overhead.
- **LoRA / QLoRA Fine-Tuning Decision**: **`DEFER`** — Grounding, topic-gated architecture resolution, and read-only structured workspace tools resolve the observed failure modes deterministically without memorizing changing workspace state in model weights or downloading unapproved base training checkpoints.
