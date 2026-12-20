using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WorkCtlNext.Ipc;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R6_3_HardeningRegressionTests
{
    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public void F01_NeovimWorkingDirectoryValidation_RejectsUnsafeOrMissing_AndPreservesSpacesUnicodeApostrophes()
    {
        // Reject UNC, device paths, reserved DOS names, control chars, relative paths, and missing dirs
        Assert.False(NeovimEditorService.TryValidateWorkingDirectory(@"\\server\share\proj", out _, out _));
        Assert.False(NeovimEditorService.TryValidateWorkingDirectory("//server/share/proj", out _, out _));
        Assert.False(NeovimEditorService.TryValidateWorkingDirectory(@"\\.\CON", out _, out _));
        Assert.False(NeovimEditorService.TryValidateWorkingDirectory(@"C:\Temp\CON", out _, out _));
        Assert.False(NeovimEditorService.TryValidateWorkingDirectory("relative\\dir", out _, out _));
        Assert.False(NeovimEditorService.TryValidateWorkingDirectory("C:\\Temp\\bad\ndir", out _, out _));
        Assert.False(NeovimEditorService.TryValidateWorkingDirectory(Path.Combine(Path.GetTempPath(), $"does_not_exist_{Guid.NewGuid():N}"), out _, out _));

        // Preserve legitimate local directory with spaces, Unicode, and apostrophe
        string baseDir = Path.Combine(Path.GetTempPath(), $"workctl_f01_{Guid.NewGuid():N}");
        string specialDir = Path.Combine(baseDir, "Anmol's café 日本語 project");
        Directory.CreateDirectory(specialDir);
        try
        {
            Assert.True(NeovimEditorService.TryValidateWorkingDirectory(specialDir, out string normDir, out string? err), err);
            Assert.Equal(Path.GetFullPath(specialDir), normDir);

            // BuildLaunchPlan rejects UNC workingDirectory cleanly
            NeovimLaunchPlan badPlan = NeovimEditorService.BuildLaunchPlan(@"\\server\share", null, useWorkCtlConfig: false);
            Assert.False(badPlan.Ready);
            Assert.Contains("UNC", badPlan.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // BuildLaunchPlan accepts valid special directory without requiring a regular file
            NeovimLaunchPlan okPlan = NeovimEditorService.BuildLaunchPlan(specialDir, null, useWorkCtlConfig: false);
            Assert.True(okPlan.Ready, okPlan.ErrorMessage);
            Assert.Equal(normDir, okPlan.WorkingDirectory);
        }
        finally
        {
            if (Directory.Exists(baseDir))
                Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task F02_LiveMutationAuthorizationGate_RejectsQueuedRequest_WhenDisabledBeforeExecution()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new LiveMutationAuthorizationGate(initialEnabled: true);
        int stateMutations = 0;

        // 1. Transport thread accepts and queues request while mutations are enabled
        Assert.True(gate.TryBeginDispatch(out long capturedEpoch));

        var requestQueued = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUiExecution = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<string> uiTask = Task.Run(async () =>
        {
            requestQueued.SetResult(true);
            await allowUiExecution.Task.WaitAsync(ct);

            // 3. UI thread revalidates immediately before executing mutation
            if (!gate.AuthorizeOnExecutionThread(capturedEpoch, out _))
                return IpcErrorCodes.MutationDisabled;

            Interlocked.Increment(ref stateMutations);
            return "OK";
        }, ct);

        await requestQueued.Task.WaitAsync(ct);

        // 2. User disables live mutations while request is queued
        gate.SetEnabled(false);
        allowUiExecution.SetResult(true);

        string outcome = await uiTask;
        Assert.Equal(IpcErrorCodes.MutationDisabled, outcome);
        Assert.Equal(0, stateMutations);

        // Even if toggled off and back on while queued, stale epoch is still rejected
        var gate2 = new LiveMutationAuthorizationGate(initialEnabled: true);
        Assert.True(gate2.TryBeginDispatch(out long staleEpoch));
        gate2.SetEnabled(false);
        gate2.SetEnabled(true);
        Assert.False(gate2.AuthorizeOnExecutionThread(staleEpoch, out string? epochReason));
        Assert.False(string.IsNullOrWhiteSpace(epochReason));
    }

    [Fact]
    public void F04_F05_VisualPreviewService_ReturnsSingleReadImageBytes_AndRejectsWebPAndUnsafeTargets()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl_f04_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var svc = new VisualPreviewService();
        CancellationToken ct = TestContext.Current.CancellationToken;

        try
        {
            byte[] png1x1 = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
            string pngPath = Path.Combine(tempDir, "valid.png");
            File.WriteAllBytes(pngPath, png1x1);

            string webpPath = Path.Combine(tempDir, "unsupported.webp");
            File.WriteAllBytes(webpPath, [0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00]);

            long s1 = svc.BeginRequest();
            VisualPreviewResult pngRes = svc.LoadPreview(pngPath, s1, ct);
            Assert.True(pngRes.Succeeded, pngRes.ErrorMessage);
            Assert.Equal(PreviewKind.RasterImage, pngRes.Kind);
            Assert.NotNull(pngRes.ImageBytes);
            Assert.Equal(png1x1.Length, pngRes.ImageBytes!.Length);

            // F-05: WebP is explicitly NOT supported by VisualPreviewService
            long s2 = svc.BeginRequest();
            VisualPreviewResult webpRes = svc.LoadPreview(webpPath, s2, ct);
            Assert.False(webpRes.Succeeded);
            Assert.Equal(PreviewKind.Unsupported, webpRes.Kind);

            // F-04: UNC and reserved device paths rejected
            long s3 = svc.BeginRequest();
            VisualPreviewResult uncRes = svc.LoadPreview(@"\\server\share\pic.png", s3, ct);
            Assert.False(uncRes.Succeeded);
            Assert.Equal(PreviewKind.BlockedActiveContent, uncRes.Kind);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
