# WorkCtl SC.0 System Control Performance & Battery Budget

- **Provenance**: `READ_ONLY_HOST_VERIFIED`, `ARCHITECTURE_DESIGNED`

## 1. Interactive Latency Targets (Non-Elevated SC.1?SC.2)

| Operation | p50 Target | p95 Target | Hard Timeout | Host Baseline Reference |
|---|---|---|---|---|
| `port list` / `port who` | <= 30 ms | <= 60 ms | 500 ms | 21.44 ms observed |
| `proc list` / `proc top` | <= 40 ms | <= 80 ms | 500 ms | 25.69 ms observed |
| `disk list` | <= 45 ms | <= 90 ms | 500 ms | 35.71 ms observed |
| `gpu status` (WDDM counters) | <= 65 ms | <= 100 ms | 750 ms | 52.82?59.19 ms observed |
| `thermal status` (PerfCounter) | <= 80 ms | <= 120 ms | 750 ms | 73.16 ms observed |
| `sys summary` (parallel fan-out) | <= 120 ms | <= 200 ms | 1500 ms | Bounded by slowest native counter |
| Cold WMI/CIM static hardware | Cached (TTL 5m) | <= 700 ms cold | 2000 ms | 620.70 ms observed |

## 2. Battery & Hybrid-GPU (Optimus) Constraints
- **Zero Background Polling of NVML / `nvidia-smi`**: Querying NVML can wake an idle discrete GPU from D3cold, draining laptop battery and spiking fan noise.
- **On-Demand Only for `gpu deep`**: NVML/CLI queries execute only when explicitly requested (`gpu deep`) or when WDDM counters confirm active dGPU engine utilization.
- **No Continuous High-Frequency Loops**: TUI status bars use event-driven or coarse (>= 2 s) cached snapshots; CLI invocations are strictly one-shot.
