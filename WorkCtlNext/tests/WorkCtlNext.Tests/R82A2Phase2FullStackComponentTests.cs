using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R82A2Phase2FullStackComponentTests : IDisposable
{
    private readonly string _tempRoot;

    public R82A2Phase2FullStackComponentTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "workctl_p2_fs_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private string BuildDecisiveFullStackFixture()
    {
        string mono = Path.Combine(_tempRoot, "monorepo");
        Directory.CreateDirectory(mono);
        Directory.CreateDirectory(Path.Combine(mono, ".git"));

        // 1. frontend/ (JS/TS React + Vite + pnpm + hostile script + same-named README.md)
        string fe = Path.Combine(mono, "frontend");
        Directory.CreateDirectory(Path.Combine(fe, "src"));
        File.WriteAllText(Path.Combine(fe, "package.json"), """
        {
          "name": "@demo/frontend",
          "engines": { "node": ">=20" },
          "scripts": {
            "dev": "vite",
            "build": "vite build",
            "test:ui": "vitest run",
            "evil; calc": "echo pwn"
          },
          "dependencies": { "react": "^19.0.0" },
          "devDependencies": { "vite": "^6.0.0", "vitest": "^3.0.0" }
        }
        """);
        File.WriteAllText(Path.Combine(fe, "pnpm-lock.yaml"), "lockfileVersion: '9.0'\n");
        File.WriteAllText(Path.Combine(fe, "tsconfig.json"), "{}");
        File.WriteAllText(Path.Combine(fe, "vite.config.ts"), "export default {};");
        File.WriteAllText(Path.Combine(fe, "src", "App.tsx"), "export function App() { return null; }");
        File.WriteAllText(Path.Combine(fe, "README.md"), "# Frontend");

        // 2. backend/ (Python FastAPI + uv + pytest + ULVO manifest + same-named README.md)
        string be = Path.Combine(mono, "backend");
        Directory.CreateDirectory(Path.Combine(be, ".ulvo"));
        File.WriteAllText(Path.Combine(be, "pyproject.toml"), """
        [project]
        name = "demo-backend"
        requires-python = ">=3.11"
        dependencies = ["fastapi>=0.115", "uvicorn"]

        [project.scripts]
        api-serve = "app.main:run"

        [tool.pytest.ini_options]
        testpaths = ["tests"]
        """);
        File.WriteAllText(Path.Combine(be, "uv.lock"), "version = 1\n");
        File.WriteAllText(Path.Combine(be, ".ulvo", "manifest.toml"), "[project]\nname = \"demo-backend\"\n");
        File.WriteAllText(Path.Combine(be, "main.py"), "from fastapi import FastAPI\napp = FastAPI()\n");
        File.WriteAllText(Path.Combine(be, "README.md"), "# Backend");

        // 3. node-api/ (Node.js Express backend, no frontend frameworks)
        string nodeApi = Path.Combine(mono, "node-api");
        Directory.CreateDirectory(nodeApi);
        File.WriteAllText(Path.Combine(nodeApi, "package.json"), """
        {
          "name": "@demo/node-api",
          "scripts": { "start": "node index.js" },
          "dependencies": { "express": "^4.21.0" }
        }
        """);

        // 4. api-dotnet/ (ASP.NET Core .csproj + global.json + xunit — zero MSBuild execution)
        string dotnetApi = Path.Combine(mono, "api-dotnet");
        Directory.CreateDirectory(dotnetApi);
        File.WriteAllText(Path.Combine(dotnetApi, "global.json"), """{"sdk":{"version":"10.0.100"}}""");
        File.WriteAllText(Path.Combine(dotnetApi, "DemoApi.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="xunit.v3" Version="2.0.0" />
          </ItemGroup>
        </Project>
        """);
        File.WriteAllText(Path.Combine(dotnetApi, "Program.cs"), "Console.WriteLine(\"api\");");

        // 5. infra/ (Dockerfile + compose.yaml with secret env block that MUST NOT be exposed)
        string infra = Path.Combine(mono, "infra");
        Directory.CreateDirectory(infra);
        File.WriteAllText(Path.Combine(infra, "Dockerfile"), "FROM node:20-alpine\nEXPOSE 8080\n");
        File.WriteAllText(Path.Combine(infra, "compose.yaml"), """
        services:
          web:
            build: ../frontend
            ports:
              - "3000:3000"
            environment:
              - DB_PASSWORD=supersecret_do_not_leak
          api:
            build:
              context: ../backend
            ports:
              - "8000:8000"
        """);

        // 6. services/cargo-worker/ (nested secondary ecosystem)
        string cargoWorker = Path.Combine(mono, "services", "cargo-worker");
        Directory.CreateDirectory(cargoWorker);
        File.WriteAllText(Path.Combine(cargoWorker, "Cargo.toml"), "[package]\nname = \"worker\"\nversion = \"0.1.0\"\n");

        return mono;
    }

    [Fact]
    public void Phase21_FullStackMonorepoDiscovery_CoversAllFiveSlicesAndNeverExposesSecrets()
    {
        string mono = BuildDecisiveFullStackFixture();
        var sessionAvail = new Dictionary<string, ProviderAvailabilityState>(StringComparer.OrdinalIgnoreCase)
        {
            ["node"] = ProviderAvailabilityState.ResolvableInSession,
            ["dotnet"] = ProviderAvailabilityState.Unavailable
        };

        FullStackWorkspaceTopology topo = FullStackComponentDiscovery.DiscoverWorkspaceComponents(
            mono,
            maxDepth: 2,
            maxComponents: 24,
            shell: CompletionShellKind.PowerShell7,
            sessionToolAvailability: sessionAvail,
            verifiedRuntimeBinding: null,
            maxDirectoriesVisited: FullStackComponentDiscovery.DefaultMaxDirectoriesVisited,
            maxEntriesExaminedPerDir: FullStackComponentDiscovery.DefaultMaxEntriesExaminedPerDir,
            maxSelectedSubdirsPerDir: FullStackComponentDiscovery.DefaultMaxSelectedSubdirsPerDir,
            maxElapsedMs: 5000,
            cancellationToken: CancellationToken.None);

        Assert.True(topo.IsMonorepo);
        Assert.Equal(PathNormalizer.NormalizeDisplayPath(mono), topo.RepositoryRoot);
        Assert.True(topo.Components.Count >= 6);

        // Slice A: Frontend (React + Vite + TypeScript + pnpm + L4 + hostile script rejected)
        DiscoveredComponentDescriptor fe = Assert.Single(topo.Components, c => c.ComponentId == "frontend");
        Assert.Equal(ComponentRoleKind.Frontend, fe.Role);
        Assert.Equal("Frontend · Node.js", fe.ShortBadgeLabel);
        Assert.Contains("React", fe.DetectedFrameworks);
        Assert.Contains("Vite", fe.DetectedFrameworks);
        Assert.Contains("TypeScript", fe.DetectedFrameworks);
        Assert.Contains("vitest", fe.DetectedTestRunners);
        Assert.Equal("pnpm", fe.PrimaryRuntime?.PackageManager);
        Assert.Equal(">=20", fe.PrimaryRuntime?.DeclaredConstraint);
        Assert.Equal(RuntimeBindingVerificationState.SessionResolvable, fe.PrimaryRuntime?.VerificationState);
        Assert.Equal(ComponentCompatibilityLevel.L3RuntimeBound, fe.CompatibilityLevel);
        Assert.True(fe.Manifest.RejectedManifestEntries >= 1);
        Assert.DoesNotContain(fe.Manifest.Capabilities, c => c.ActionName.Contains(';'));

        // Slice B: Node.js Backend (Express, no frontend frameworks)
        DiscoveredComponentDescriptor nodeApi = Assert.Single(topo.Components, c => c.ComponentId == "node-api");
        Assert.Equal(ComponentRoleKind.Backend, nodeApi.Role);
        Assert.Equal("Backend · Node.js", nodeApi.ShortBadgeLabel);
        Assert.Contains("Express", nodeApi.DetectedFrameworks);

        // Slice C: Python Backend (FastAPI + uv + pytest + ULVO-managed)
        DiscoveredComponentDescriptor be = Assert.Single(topo.Components, c => c.ComponentId == "backend");
        Assert.Equal(ComponentRoleKind.Backend, be.Role);
        Assert.Equal("Backend · Python", be.ShortBadgeLabel);
        Assert.Contains("FastAPI", be.DetectedFrameworks);
        Assert.Contains("pytest", be.DetectedTestRunners);
        Assert.Equal("uv", be.PrimaryRuntime?.PackageManager);
        Assert.Equal(">=3.11", be.PrimaryRuntime?.DeclaredConstraint);
        Assert.Equal(RuntimeBindingVerificationState.UlvoConfigDeclared, be.PrimaryRuntime?.VerificationState);

        // Slice D: .NET API (ASP.NET Core + xunit + declared requirement when session unavailable)
        DiscoveredComponentDescriptor dotnetApi = Assert.Single(topo.Components, c => c.ComponentId == "api-dotnet");
        Assert.Equal(ComponentRoleKind.Api, dotnetApi.Role);
        Assert.Equal("API · .NET", dotnetApi.ShortBadgeLabel);
        Assert.Contains("ASP.NET Core", dotnetApi.DetectedFrameworks);
        Assert.Contains("xunit", dotnetApi.DetectedTestRunners);
        Assert.Equal(RuntimeBindingVerificationState.DeclaredRequirement, dotnetApi.PrimaryRuntime?.VerificationState);

        // Slice E: Infra (Dockerfile + compose.yaml declared services, ports never live-verified, secrets never leaked)
        DiscoveredComponentDescriptor infra = Assert.Single(topo.Components, c => c.ComponentId == "infra");
        Assert.Equal(ComponentRoleKind.Infrastructure, infra.Role);
        Assert.Equal("Infra · Docker", infra.ShortBadgeLabel);
        Assert.Contains(infra.DeclaredServices, s => s.ServiceName == "web" && s.DeclaredPorts.Contains("3000:3000") && !s.IsLiveEndpointVerified);
        Assert.Contains(infra.DeclaredServices, s => s.ServiceName == "api" && s.DeclaredPorts.Contains("8000:8000") && !s.IsLiveEndpointVerified);
        Assert.DoesNotContain("supersecret_do_not_leak", infra.ProvenanceSummary, StringComparison.OrdinalIgnoreCase);

        // Secondary nested ecosystem: Cargo
        DiscoveredComponentDescriptor cargo = Assert.Single(topo.Components, c => c.ComponentId == "services/cargo-worker");
        Assert.Equal("cargo", cargo.PrimaryEcosystem);
    }

    [Fact]
    public void Phase21_SameNamedFilesAndMultiPaneIsolation_NeverCrossLeakOrFallbackToFirstProject()
    {
        string mono = BuildDecisiveFullStackFixture();
        string unrelatedDir = Path.Combine(_tempRoot, "unrelated-proj");
        Directory.CreateDirectory(unrelatedDir);

        FullStackWorkspaceTopology topo = FullStackComponentDiscovery.DiscoverWorkspaceComponents(mono);

        // Same-named README.md in frontend vs backend resolves to exact owning component
        DiscoveredComponentDescriptor? feReadme = FullStackComponentDiscovery.ResolveComponentForPath(topo, Path.Combine(mono, "frontend", "README.md"));
        DiscoveredComponentDescriptor? beReadme = FullStackComponentDiscovery.ResolveComponentForPath(topo, Path.Combine(mono, "backend", "README.md"));
        DiscoveredComponentDescriptor? unrelatedMatch = FullStackComponentDiscovery.ResolveComponentForPath(topo, Path.Combine(unrelatedDir, "README.md"));

        Assert.Equal("frontend", feReadme?.ComponentId);
        Assert.Equal("backend", beReadme?.ComponentId);
        Assert.Null(unrelatedMatch);

        // Two isolated terminal panes in the same monorepo
        var registry = new SessionIntelligenceRegistry();
        var knownProjects = new List<ProjectSummary>
        {
            new(Id: "unrelated-id", Name: "unrelated", RelativePath: "unrelated", FullPath: unrelatedDir, Category: "general", Status: "Active", Accessible: true, Environment: "none", Gpu: "none", Git: false, Actions: []),
            new(Id: "mono-id", Name: "monorepo", RelativePath: "monorepo", FullPath: mono, Category: "fullstack", Status: "Active", Accessible: true, Environment: "none", Gpu: "none", Git: true, Actions: [])
        };

        registry.RegisterSession("win-1", "ws-1", "pane-fe", "sess-fe", CompletionShellKind.PowerShell7, Path.Combine(mono, "frontend"), knownProjects);
        registry.RegisterSession("win-1", "ws-1", "pane-be", "sess-be", CompletionShellKind.PowerShell7, Path.Combine(mono, "backend"), knownProjects);

        MultiRuntimeContextEnvelope? envFe = registry.GetMultiRuntimeContextEnvelope("sess-fe", workspaceRoot: mono);
        MultiRuntimeContextEnvelope? envBe = registry.GetMultiRuntimeContextEnvelope("sess-be", workspaceRoot: mono);

        Assert.NotNull(envFe);
        Assert.NotNull(envBe);
        Assert.Equal("Frontend · Node.js", envFe!.ComponentBadgeLabel);
        Assert.Equal("Backend · Python", envBe!.ComponentBadgeLabel);
        Assert.Equal("mono-id", envFe.AssignedProjectId);
        Assert.Equal("mono-id", envBe.AssignedProjectId);

        // SharedIntelligenceService consumes component context cleanly and respects privacy exclusions
        var shared = new SharedIntelligenceService(new StructuredCompletionService());
        FileIntelligenceAdvice feFile = shared.InspectFileAdvice(Path.Combine(mono, "frontend", "src", "App.tsx"), knownProjects);
        FileIntelligenceAdvice beFile = shared.InspectFileAdvice(Path.Combine(mono, "backend", "main.py"), knownProjects);
        FileIntelligenceAdvice infraFile = shared.InspectFileAdvice(Path.Combine(mono, "infra", "compose.yaml"), knownProjects);
        FileIntelligenceAdvice envSecret = shared.InspectFileAdvice(Path.Combine(mono, "backend", ".env"), knownProjects);

        Assert.Equal("Frontend · Node.js", feFile.ComponentBadgeLabel);
        Assert.Equal("Backend · Python", beFile.ComponentBadgeLabel);
        Assert.Equal("ulvo:python (declared)", beFile.RuntimeHint);
        Assert.Equal("Infra · Docker", infraFile.ComponentBadgeLabel);
        Assert.True(envSecret.PrivacyExcluded);
    }

    [Fact]
    public void Phase21_RemovedComponentAndAmbiguousRoots_FailClosedCleanly()
    {
        string removedDir = Path.Combine(_tempRoot, "gone-component");
        Directory.CreateDirectory(removedDir);
        File.WriteAllText(Path.Combine(removedDir, "package.json"), """{"name":"gone","scripts":{"dev":"vite"}}""");

        DiscoveredComponentDescriptor before = FullStackComponentDiscovery.InspectComponentDirectory(removedDir);
        Assert.Equal(ComponentCompatibilityLevel.L2RoleAndFramework, before.CompatibilityLevel);

        Directory.Delete(removedDir, recursive: true);
        DiscoveredComponentDescriptor after = FullStackComponentDiscovery.InspectComponentDirectory(removedDir);
        Assert.Equal(ComponentCompatibilityLevel.L0Generic, after.CompatibilityLevel);

        // Ambiguous equal-length component roots MUST fail closed (return null)
        string dupRoot = Path.Combine(_tempRoot, "dup");
        Directory.CreateDirectory(dupRoot);
        var c1 = FullStackComponentDiscovery.InspectComponentDirectory(dupRoot) with { ComponentId = "dup-a" };
        var c2 = FullStackComponentDiscovery.InspectComponentDirectory(dupRoot) with { ComponentId = "dup-b" };
        var ambiguousTopo = new FullStackWorkspaceTopology(dupRoot, null, [c1, c2], true, DateTimeOffset.UtcNow);
        Assert.Null(FullStackComponentDiscovery.ResolveComponentForPath(ambiguousTopo, Path.Combine(dupRoot, "file.txt")));
    }
}
