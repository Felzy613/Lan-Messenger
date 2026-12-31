using LanMessenger.Core.Networking.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

[TestClass]
public class CapturePacingTests
{
    // ---- Pacing ------------------------------------------------------------

    [TestMethod]
    public void APictureIsDueOncePerSlot()
    {
        var pacer = new FramePacer(33);
        Assert.IsTrue(pacer.IsDue(0));
        pacer.Took(0);
        Assert.IsFalse(pacer.IsDue(20));
        Assert.IsTrue(pacer.IsDue(33));
    }

    [TestMethod]
    public void APictureThatIsOwedIsNotWaitedForLongerThanItsSlot()
    {
        var pacer = new FramePacer(33);
        pacer.Took(0);
        Assert.AreEqual(FramePacer.IdleWaitMs, pacer.WaitMs(10, owed: false));
        Assert.AreEqual(23 + FramePacer.GraceMs, pacer.WaitMs(10, owed: true));
        Assert.AreEqual(FramePacer.GraceMs, pacer.WaitMs(500, owed: true));
    }

    // ---- Recovery ----------------------------------------------------------

    [TestMethod]
    public void RetriesSlowDownAndStaySlow()
    {
        var recovery = new CaptureRecovery();
        recovery.Failed(0, secureDesktop: true);
        var delays = Enumerable.Range(0, 7).Select(_ => recovery.NextDelayMs()).ToArray();
        CollectionAssert.AreEqual(new[] { 0, 100, 250, 500, 1000, 1000, 1000 }, delays);
    }

    [TestMethod]
    public void OnlyTheFirstFailureOfAnIncidentIsNews()
    {
        var recovery = new CaptureRecovery();
        Assert.IsTrue(recovery.Failed(0, secureDesktop: true));
        recovery.NextDelayMs();
        Assert.IsFalse(recovery.Failed(10, secureDesktop: true));

        // Handed back and taken away again at once. Not a new incident, and not
        // a reason to go back to retrying without a pause.
        recovery.Rebuilt();
        Assert.IsFalse(recovery.Worked(20));
        Assert.IsFalse(recovery.Failed(30, secureDesktop: true));
        Assert.AreEqual(100, recovery.NextDelayMs());

        recovery.Rebuilt();
        Assert.IsFalse(recovery.Worked(100));
        Assert.IsTrue(recovery.Worked(1200), "working for a second is recovered");
        Assert.IsFalse(recovery.Worked(1300), "and that is said once");
        Assert.IsTrue(recovery.Failed(5000, secureDesktop: false));
    }

    [TestMethod]
    public void AUacPromptIsWaitedForLongerThanAFault()
    {
        var fault = new CaptureRecovery();
        fault.Failed(0, secureDesktop: false);
        Assert.IsFalse(fault.ShouldGiveUp(CaptureRecovery.FaultLimitMs - 1));
        Assert.IsTrue(fault.ShouldGiveUp(CaptureRecovery.FaultLimitMs));

        // Windows leaves a prompt up for two minutes.
        var secure = new CaptureRecovery();
        secure.Failed(0, secureDesktop: true);
        Assert.IsFalse(secure.ShouldGiveUp(125_000));
        Assert.IsTrue(secure.ShouldGiveUp(CaptureRecovery.SecureDesktopLimitMs));
    }

    [TestMethod]
    public void TheClockStartsAgainWhenTheCauseChanges()
    {
        var recovery = new CaptureRecovery();
        recovery.Failed(0, secureDesktop: true);
        recovery.Failed(60_000, secureDesktop: true);
        recovery.Failed(60_100, secureDesktop: false);
        Assert.IsFalse(recovery.ShouldGiveUp(60_200), "a minute of UAC counted against a fault");
        Assert.IsTrue(recovery.ShouldGiveUp(60_100 + CaptureRecovery.FaultLimitMs));
    }

    // ---- The encoder's layout ----------------------------------------------

    [TestMethod]
    public void RowPaddingNeverReachesTheEncoder()
    {
        // 4x4 in rows of 6. The padding is 0xFF; the picture counts up.
        const int width = 4, height = 4, stride = 6;
        var source = Enumerable.Repeat((byte)0xFF, stride * height * 3 / 2).ToArray();
        byte next = 0;
        for (int row = 0; row < height * 3 / 2; row++)
            for (int x = 0; x < width; x++) source[row * stride + x] = next++;

        var packed = new byte[Nv12Layout.PackedLength(width, height)];
        Nv12Layout.CopyPacked(source, stride, width, height, packed);
        CollectionAssert.AreEqual(Enumerable.Range(0, 24).Select(i => (byte)i).ToArray(), packed);
    }

    [TestMethod]
    public void AnUnpaddedPictureIsCopiedWholeFromALongerBuffer()
    {
        // The converter's buffer is reused, so it can be left over from a larger
        // display. The rest of it is not part of this picture.
        var source = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        var packed = new byte[Nv12Layout.PackedLength(4, 4)];
        Nv12Layout.CopyPacked(source, 4, 4, 4, packed);
        CollectionAssert.AreEqual(source[..24], packed);
    }
}
