using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WorkCtlNext.Cli;
using WorkCtlNext.Ipc;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R6_2_CodingWorkspaceTests
{
    [Fact]
    public void CodingWorkspacePreset_CreatesFourPaneLayout_AndPersistsEditorTargetPath()
    {
        var engine = new DynamicWorkspaceEngine();
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl_r6_2_ws_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string sampleFile = Path.Combine(tempDir, "main.py");
        File.WriteAllText(sampleFile, "print('hello')\n");

        try
        {
            WorkspaceTabState ws = engine.CreateCodingWorkspacePreset(
                projectId: "demo-project",
                workingDirectory: tempDir);

            List<PaneTabGroup> groups = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).ToList();
            Assert.Equal(3, groups.Count);

            WorkspaceTabState quad = engine.CreateQuadWorkspacePreset(
                projectId: "demo-project",
                workingDirectory: tempDir);
            Assert.Equal(4, DynamicWorkspaceEngine.EnumerateGroups(quad.Root).Count());

            List<WorkspacePaneDescriptor> allPanes = groups.SelectMany(g => g.Tabs).ToList();
            WorkspacePaneDescriptor editorPane = Assert.Single(allPanes, p => p.PaneType == WorkspacePaneType.Editor);
            Assert.True(engine.UpdatePaneMetadata(ws, editorPane.PaneId, targetFilePath: sampleFile));
            Assert.Contains(allPanes, p => p.PaneType == WorkspacePaneType.Terminal);
            Assert.Contains(allPanes, p => p.PaneType == WorkspacePaneType.Files);
            Assert.Contains(allPanes, p => p.PaneType == WorkspacePaneType.Projects);
            Assert.Contains(allPanes, p => p.PaneType == WorkspacePaneType.Verification);
            Assert.Contains(allPanes, p => p.PaneType == WorkspacePaneType.VisualPreview);

            // Round-trip persistence preserves Editor pane and TargetFilePath
            PersistedWorkspaceLayout exported = engine.ExportMetadata(ws);
            var engine2 = new DynamicWorkspaceEngine();
            (WorkspaceTabState restored, bool usedFallback, _) = engine2.RestoreFromPersistedMetadata(exported);
            Assert.False(usedFallback);
            List<WorkspacePaneDescriptor> restoredPanes = DynamicWorkspaceEngine.EnumerateGroups(restored.Root)
                .SelectMany(g => g.Tabs)
                .ToList();
            Assert.Contains(restoredPanes, p => p.PaneType == WorkspacePaneType.Editor && string.Equals(p.TargetFilePath, sampleFile, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void VisualPreviewService_LoadsSafePngAndText_AndBlocksHtmlSvgAndSecrets()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl_r6_2_prev_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var svc = new VisualPreviewService();

        try
        {
            // Minimal valid 1x1 PNG (67 bytes)
            byte[] png1x1 = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
            string pngPath = Path.Combine(tempDir, "sample.png");
            File.WriteAllBytes(pngPath, png1x1);

            string mdPath = Path.Combine(tempDir, "notes.md");
            File.WriteAllText(mdPath, "# WorkCtl R6\nRead-only preview test.");

            string htmlPath = Path.Combine(tempDir, "page.html");
            File.WriteAllText(htmlPath, "<html><script>alert(1)</script></html>");

            string svgPath = Path.Combine(tempDir, "vector.svg");
            File.WriteAllText(svgPath, "<svg onload=\"alert(1)\"></svg>");

            string envPath = Path.Combine(tempDir, ".env");
            File.WriteAllText(envPath, "API_KEY=secret");

            var ct = TestContext.Current.CancellationToken;
            long s1 = svc.BeginRequest();
            VisualPreviewResult pngRes = svc.LoadPreview(pngPath, s1, ct);
            Assert.True(pngRes.Succeeded, pngRes.ErrorMessage);
            Assert.Equal(PreviewKind.RasterImage, pngRes.Kind);
            Assert.Equal(1, pngRes.ImageWidthPx);
            Assert.Equal(1, pngRes.ImageHeightPx);

            long s2 = svc.BeginRequest();
            VisualPreviewResult mdRes = svc.LoadPreview(mdPath, s2, ct);
            Assert.True(mdRes.Succeeded, mdRes.ErrorMessage);
            Assert.Equal(PreviewKind.Markdown, mdRes.Kind);
            Assert.Contains("WorkCtl R6", mdRes.TextContent);

            // Stale sequence detection
            VisualPreviewResult staleRes = svc.LoadPreview(mdPath, s1, ct);
            Assert.False(staleRes.Succeeded);
            Assert.True(staleRes.IsStale);

            // Active web content blocked
            long s3 = svc.BeginRequest();
            VisualPreviewResult htmlRes = svc.LoadPreview(htmlPath, s3, ct);
            Assert.False(htmlRes.Succeeded);
            Assert.Equal(PreviewKind.BlockedActiveContent, htmlRes.Kind);

            long s4 = svc.BeginRequest();
            VisualPreviewResult svgRes = svc.LoadPreview(svgPath, s4, ct);
            Assert.False(svgRes.Succeeded);
            Assert.Equal(PreviewKind.BlockedActiveContent, svgRes.Kind);

            // Sensitive file blocked
            long s5 = svc.BeginRequest();
            VisualPreviewResult envRes = svc.LoadPreview(envPath, s5, ct);
            Assert.False(envRes.Succeeded);
            Assert.Equal(PreviewKind.BlockedActiveContent, envRes.Kind);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LiveIpcCliRouter_MatchesEditorAndPreviewCommands_AsMutating()
    {
        Assert.True(LiveIpcCliRouter.TryMatchLiveCommand(["open", "editor", "E:\\Temp\\demo.py", "--expected-revision", "3"], out string cmd1, out Dictionary<string, string> pos1, out string[] flags1));
        Assert.Equal("open.editor", cmd1);
        Assert.Equal("E:\\Temp\\demo.py", pos1["file"]);
        Assert.Equal(["--expected-revision", "3"], flags1);
        Assert.Equal(IpcCommandKind.Mutating, IpcProtocol.ClassifyCommand(cmd1));

        Assert.True(LiveIpcCliRouter.TryMatchLiveCommand(["open", "editor", "--cwd", "E:\\Temp"], out string cmd2, out Dictionary<string, string> pos2, out string[] flags2));
        Assert.Equal("open.editor", cmd2);
        Assert.False(pos2.ContainsKey("file"));
        Assert.Equal(["--cwd", "E:\\Temp"], flags2);

        Assert.True(LiveIpcCliRouter.TryMatchLiveCommand(["open", "preview", "E:\\Temp\\plot.png"], out string cmd3, out Dictionary<string, string> pos3, out _));
        Assert.Equal("open.preview", cmd3);
        Assert.Equal("E:\\Temp\\plot.png", pos3["file"]);
        Assert.Equal(IpcCommandKind.Mutating, IpcProtocol.ClassifyCommand(cmd3));
    }

    [Fact]
    public void NeovimEditorService_ValidatesPathsAndQuotesWin32ArgumentsSafely()
    {
        Assert.False(NeovimEditorService.TryValidateEditorTargetPath("", out _, out _));
        Assert.False(NeovimEditorService.TryValidateEditorTargetPath("bad\0path.txt", out _, out _));
        Assert.False(NeovimEditorService.TryValidateEditorTargetPath("bad\npath.txt", out _, out _));

        string quoted = NeovimEditorService.BuildWin32CommandLine(
            @"C:\Users\hp\scoop\apps\neovim\current\bin\nvim.exe",
            ["-u", @"E:\Workspace\Active\WorkCtlNext\editor\neovim\init.lua", "--", @"C:\Temp\folder with spaces\-weird café.txt"]);

        Assert.Contains(" -- ", quoted);
        Assert.Contains(@"""C:\Temp\folder with spaces\-weird café.txt""", quoted);
    }
}
