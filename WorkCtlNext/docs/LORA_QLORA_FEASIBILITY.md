# WorkCtl Local Model & Conditional LoRA/QLoRA Feasibility Report

## 1. Workstation Hardware & Inference Baseline
- **CPU / RAM**: Intel Core i5-12450H, 16 GB system RAM
- **GPU / VRAM**: NVIDIA RTX 2050, **4 GB VRAM**
- **Current Inference Artifact**: `qwen2.5-coder-1.5b-instruct-q4_k_m.gguf` served via `llama-server.exe` (on-demand loopback inference; never loaded at terminal startup).

## 2. Root-Cause Breakdown of Prior Assistant Failures
1. **Greeting Misrouting (`"hi"` → hidden files command)**: Caused by substring matching in `GuideCatalog` (`"hi"` inside `"hidden"`) and missing intent gating — **solved deterministically** via `AssistantIntentClassifier` + word-boundary ranked retrieval + `MinimumAssistantConfidenceScore = 24`.
2. **Missing ULVO/UTAVO Conceptual Knowledge**: Caused by command-only catalog entries — **solved via RAG / Knowledge Center** (`ulvo.architecture`, `utavo.architecture`, `ulvo.inspect`, `utavo.doctor --json`).
3. **Unverified Context / Arbitrary Shell Hallucinations**: **Solved via `AssistantToolDispatcher`** (strict read-only allowlist of 9 tools, max 3 tool calls/turn, 2,000-char output cap, zero arbitrary shell execution).

## 3. LoRA / QLoRA Feasibility Assessment on 4 GB VRAM
- **GGUF Cannot Be Fine-Tuned Directly**: `qwen2.5-coder-1.5b-instruct-q4_k_m.gguf` is a quantized inference artifact. QLoRA training requires downloading the unquantized HF base weights (`Qwen/Qwen2.5-Coder-1.5B-Instruct`, ~3.1 GB FP16) plus `bitsandbytes`/`peft`/`trl` (PyTorch CUDA stack).
- **VRAM Headroom**: 4-bit QLoRA on a 1.5B model with sequence length 512–1024 and batch size 1 fits tightly inside 4 GB VRAM (~3.2–3.7 GB peak) with gradient checkpointing, leaving very narrow margin on Windows WDDM.
- **Decision**: **DEFER FINE-TUNING (STOP AT RESEARCH GATE)**. Knowledge freshness (ULVO/UTAVO/WSCTL versions) belongs in RAG (`GuideCatalog`), while intent gating, refusal safety, and tool-call schema validation are already enforced deterministically with zero VRAM cost. Revisit a small QLoRA behavioral adapter only if future held-out evaluations on ambiguous multi-step tool-calling queries show >15% JSON/tool-selection failure after RAG + structured prompting.
