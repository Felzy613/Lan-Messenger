using LanMessenger.Core.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Diagnostics;
using System.Text.Json;

namespace LanMessenger.Tests;

// An update that fails has to leave the old version running, and say why. The
// installer itself is not run here.
[TestClass]
public sealed class UpdateSafetyTests
{
    private string _dir = "";

    [TestInitialize]
    public void Setup() =>
        _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"update safety {Guid.NewGuid():N}")).FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_dir, recursive: true);

    // ── Checksum ─────────────────────────────────────────────────────────────

    private static UpdateInfo Info(string tag, string? sidecar = null) => new("2.3.0", "",
        new Uri($"https://github.com/o/r/releases/download/{tag}/LanMessenger-Setup-2.3.0.exe"),
        sidecar is null ? null : new Uri(sidecar), 0);

    [TestMethod]
    public void TheSidecarIsLookedForOnThePerPlatformRelease()
    {
        const string expected = "https://github.com/o/r/releases/download/windows-v2.3.0/LanMessenger-Setup-2.3.0.exe.sha256";
        Assert.AreEqual(expected, UpdateService.SidecarCandidates(Info("release-win2.3.0-mac2.2.0")).Single().AbsoluteUri);
        Assert.AreEqual(expected, UpdateService.SidecarCandidates(Info("windows-v2.3.0", expected)).Single().AbsoluteUri);
    }

    [TestMethod]
    public void SidecarFormats()
    {
        var hex = string.Concat(Enumerable.Repeat("Ab", 32));
        foreach (var text in new[] { $"{hex}  LanMessenger-Setup-2.3.0.exe\n", $"{hex}\n", $"\uFEFF{hex}\r\n", hex })
            Assert.AreEqual(hex.ToLowerInvariant(), UpdateService.ParseSidecar(text));
        Assert.IsNull(UpdateService.ParseSidecar("<html>Not found</html>"));
        Assert.IsNull(UpdateService.ParseSidecar(new string('z', 64)));
    }

    [TestMethod]
    public async Task WithoutAChecksumTheUpdateIsRefused()
    {
        var urls = new[] { new Uri("https://a.test/1"), new Uri("https://a.test/2") };
        var missing = await Assert.ThrowsExceptionAsync<UpdateException>(() =>
            UpdateService.ExpectedSha256Async(urls, (_, _) => Task.FromResult((404, "")), [0]));
        StringAssert.Contains(missing.Message, "no checksum was published");

        var tries = 0;
        var unreachable = await Assert.ThrowsExceptionAsync<UpdateException>(() =>
            UpdateService.ExpectedSha256Async(urls, (_, _) => { tries++; throw new HttpRequestException("no route"); }, [0, 0]));
        StringAssert.Contains(unreachable.Message, "no route");
        Assert.AreEqual(6, tries);
    }

    [TestMethod]
    public async Task AChecksumIsTriedAgainAndElsewhere()
    {
        var hex = string.Concat(Enumerable.Repeat("0f", 32));
        var asked = new List<string>();
        var found = await UpdateService.ExpectedSha256Async(
            [new Uri("https://a.test/1"), new Uri("https://a.test/2")],
            (url, _) =>
            {
                asked.Add(url.AbsolutePath);
                return Task.FromResult(url.AbsolutePath == "/1" ? (404, "") : asked.Count < 3 ? (503, "") : (200, hex));
            }, [0]);
        Assert.AreEqual(hex, found);
        CollectionAssert.AreEqual(new[] { "/1", "/2", "/2" }, asked);
    }

    // ── Download ─────────────────────────────────────────────────────────────

    /// <summary>Hands out its bytes, then never answers again.</summary>
    private sealed class StallingStream(byte[] first) : MemoryStream(first)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = await base.ReadAsync(buffer, ct);
            if (read == 0) await Task.Delay(Timeout.Infinite, ct);
            return read;
        }
    }

    [TestMethod, Timeout(10_000)]
    public async Task AStalledDownloadGivesUp()
    {
        var error = await Assert.ThrowsExceptionAsync<UpdateException>(() => UpdateService.CopyAsync(
            new StallingStream(new byte[1000]), new MemoryStream(), 2000, TimeSpan.FromMilliseconds(300), null, default));
        StringAssert.Contains(error.Message, "download stopped");
    }

    [TestMethod]
    public async Task ADownloadIsCopiedWhole()
    {
        var data = new byte[200_000];
        Random.Shared.NextBytes(data);
        var copy = new MemoryStream();
        Assert.AreEqual(data.Length, await UpdateService.CopyAsync(
            new MemoryStream(data), copy, data.Length, TimeSpan.FromSeconds(5), null, default));
        CollectionAssert.AreEqual(data, copy.ToArray());
    }

    // ── A check that failed ──────────────────────────────────────────────────

    [TestMethod]
    public async Task AFailedCheckIsNotUpToDate()
    {
        var check = await UpdateService.Shared.CheckAsync("");
        Assert.IsNull(check.Available);
        Assert.IsNotNull(check.Error);
    }

    // ── The launch after ─────────────────────────────────────────────────────

    private void WritePending() => File.WriteAllText(Path.Combine(_dir, UpdateService.PendingFileName),
        JsonSerializer.Serialize(new UpdateService.PendingUpdate("1.0.0", "2.0.0", "LanMessenger-Setup-2.0.0")));

    [TestMethod]
    public void AFinishedUpdateIsSilentAndCleansUp()
    {
        WritePending();
        File.WriteAllText(Path.Combine(_dir, "LanMessenger-Setup-2.0.0.exe"), "installer");
        // Still closing: it has just opened this version.
        Assert.IsNull(UpdateService.FinishPreviousUpdate(_dir, "2.0.0", _ => true));
        Assert.AreEqual(0, Directory.GetFiles(_dir).Length);
    }

    [TestMethod]
    public void AnUpdateOvertakenByANewerInstallIsNotReported()
    {
        WritePending();
        Assert.IsNull(UpdateService.FinishPreviousUpdate(_dir, "2.1.0", _ => false));
    }

    [TestMethod]
    public void AnUpdateThatDidNotTakeIsReportedOnce()
    {
        WritePending();
        Assert.IsNull(UpdateService.FinishPreviousUpdate(_dir, "1.0.0", _ => true), "the installer is still at work");
        var message = UpdateService.FinishPreviousUpdate(_dir, "1.0.0", _ => false);
        StringAssert.Contains(message, "2.0.0 was not installed");
        Assert.IsNull(UpdateService.FinishPreviousUpdate(_dir, "1.0.0", _ => false));
    }

    // ── The relauncher ───────────────────────────────────────────────────────

    /// <summary>A stand-in app that leaves a file behind when it is opened.</summary>
    private (string App, string Opened) StandIn(string name)
    {
        var app = Path.Combine(_dir, name + ".cmd");
        var opened = Path.Combine(_dir, "opened.txt");
        File.WriteAllText(app, $"@echo opened> \"{opened}\"\r\n");
        return (app, opened);
    }

    private int RunRelauncher(string app)
    {
        var script = Path.Combine(_dir, "relaunch.ps1");
        File.WriteAllText(script, UpdateService.RelaunchScript);
        // An installer that is already gone.
        using var installer = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 1") { CreateNoWindow = true, UseShellExecute = false })!;
        installer.WaitForExit();
        using var relauncher = UpdateService.RelauncherProcess(script, installer.Id, app, grace: 0)!;
        Assert.IsTrue(relauncher.WaitForExit(30_000), "the relauncher did not finish");
        return relauncher.ExitCode;
    }

    [TestMethod]
    public void AfterAFailedInstallTheAppIsOpenedAgain()
    {
        var (app, opened) = StandIn("T" + Guid.NewGuid().ToString("N")[..8]);
        Assert.AreEqual(0, RunRelauncher(app));
        for (var i = 0; i < 100 && !File.Exists(opened); i++) Thread.Sleep(50);
        Assert.IsTrue(File.Exists(opened));
        Thread.Sleep(200);   // let cmd close the script before it is deleted
    }

    [TestMethod]
    public void AnAppThatIsRunningIsNotOpenedTwice()
    {
        var (app, opened) = StandIn(Process.GetCurrentProcess().ProcessName);
        Assert.AreEqual(0, RunRelauncher(app));
        Thread.Sleep(500);
        Assert.IsFalse(File.Exists(opened));
    }
}
