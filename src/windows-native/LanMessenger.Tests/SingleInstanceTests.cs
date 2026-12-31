using LanMessenger.Core.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// A second copy of the app splits the incoming messages between two windows, so
// the one the user is looking at stops updating. These pin the guard that stops
// a second copy from starting. Named kernel objects behave the same between two
// handles in one process as between two processes, which is what makes this
// testable here. Every test uses its own name, so a running app is never touched.
[TestClass]
public sealed class SingleInstanceTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private static string UniqueName() => $"LanMessenger.Tests.{Guid.NewGuid():N}";

    [TestMethod]
    public void ASecondCopyIsRefusedWhileTheFirstIsRunning()
    {
        var name = UniqueName();
        using var first = SingleInstance.TryAcquire(name);
        Assert.IsNotNull(first);
        Assert.IsNull(SingleInstance.TryAcquire(name));
        Assert.IsNull(SingleInstance.TryAcquire(name), "a refused launch must not free the name");
    }

    [TestMethod]
    public void EverySecondLaunchAsksTheFirstCopyToShowItself()
    {
        var name = UniqueName();
        using var first = SingleInstance.TryAcquire(name);
        using var shown = new SemaphoreSlim(0);
        first!.OnShowRequested(() => shown.Release());

        Assert.IsNull(SingleInstance.TryAcquire(name));
        Assert.IsTrue(shown.Wait(Soon), "the first relaunch was not reported");
        // The wait has to re-arm: the user does this every day, not once.
        Assert.IsNull(SingleInstance.TryAcquire(name));
        Assert.IsTrue(shown.Wait(Soon), "the second relaunch was not reported");
    }

    [TestMethod]
    public void ALaunchMadeWhileTheFirstCopyIsStillStartingIsNotLost()
    {
        var name = UniqueName();
        using var first = SingleInstance.TryAcquire(name);
        Assert.IsNull(SingleInstance.TryAcquire(name));

        using var shown = new SemaphoreSlim(0);
        first!.OnShowRequested(() => shown.Release());
        Assert.IsTrue(shown.Wait(Soon));
    }

    [TestMethod]
    public void QuittingLetsTheNextLaunchStart()
    {
        var name = UniqueName();
        var first = SingleInstance.TryAcquire(name);
        first!.OnShowRequested(() => { });
        first.Dispose();

        using var next = SingleInstance.TryAcquire(name);
        Assert.IsNotNull(next);
    }
}
