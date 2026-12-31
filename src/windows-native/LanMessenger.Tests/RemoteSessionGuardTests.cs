using LanMessenger.Core.Networking.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

[TestClass]
public class RemoteSessionGuardTests
{
    [TestMethod]
    [Timeout(20_000)]
    public void SleepIsAskedForByName()
    {
        // The guard's window is message-only, and Windows sends those no
        // broadcasts, so WM_POWERBROADCAST never came. Twice, because the window
        // class outlives the first guard.
        for (int session = 0; session < 2; session++)
        {
            using var guard = new RemoteSessionGuard();
            guard.Arm(_ => { });
            Assert.IsTrue(guard.SuspendRegistered, $"session {session} would sleep while shared");
        }
    }
}
