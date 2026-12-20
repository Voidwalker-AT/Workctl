## Summary
Describe what changed and why.

## Verification
- [ ] `dotnet build WorkCtlNext\WorkCtlNext.slnx -c Release` (`0` warnings, `0` errors)
- [ ] `dotnet test WorkCtlNext\tests\WorkCtlNext.Tests\WorkCtlNext.Tests.csproj -c Release --no-build -- xUnit.MaxParallelThreads=4`
- [ ] `python -m pytest WorkCtlNext\docs\eval\test_eval_scorer.py -v`
- [ ] Checked [`AGENTS.md`](AGENTS.md) invariants and confirmed no secrets or machine-local paths were committed
