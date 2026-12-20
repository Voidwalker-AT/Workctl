# Contributing to WorkCtl

Thank you for your interest in contributing to WorkCtl.

## Prerequisites
- Windows 10/11 (x64)
- .NET 10 SDK (with Windows Desktop workload)
- Python 3.11+ with `pytest` (for evaluator unit tests and packaging scripts)

## Development Workflow
1. Fork the repository and create a focused feature or bugfix branch from `main`.
2. Read [`AGENTS.md`](AGENTS.md) for permanent architecture and verification invariants.
3. Build and test with zero warnings and zero errors:
   ```powershell
   dotnet build WorkCtlNext\WorkCtlNext.slnx -c Release
   dotnet test WorkCtlNext\tests\WorkCtlNext.Tests\WorkCtlNext.Tests.csproj -c Release --no-build -- xUnit.MaxParallelThreads=4
   python -m pytest WorkCtlNext\docs\eval\test_eval_scorer.py -v
   ```
4. Never weaken assertions, skip failing tests, or commit machine-specific paths, build outputs, or secrets.
5. Open a Pull Request describing the root cause, verification commands run, and any residual limitations.
