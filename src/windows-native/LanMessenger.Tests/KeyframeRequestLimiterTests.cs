using LanMessenger.Core.Networking.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// Mirror of KeyframeRequestLimiterTests.swift.
[TestClass]
public class KeyframeRequestLimiterTests
{
    [TestMethod]
    public void TheFirstRequestGoesOutAtOnce()
    {
        var limiter = new KeyframeRequestLimiter();
        Assert.AreEqual(0L, limiter.Request(100_000));
        Assert.IsTrue(limiter.TakeDue(100_000));
        Assert.IsFalse(limiter.TakeDue(100_000), "one request is one keyframe");
    }

    [TestMethod]
    public void ARequestInsideTheIntervalIsDelayedNotLost()
    {
        // The decoder asks once per stall and never again, so a refusal here
        // would leave the picture broken until something else asked.
        var limiter = new KeyframeRequestLimiter();
        limiter.Request(100_000);
        limiter.TakeDue(100_000);

        Assert.AreEqual(750L, limiter.Request(100_250));
        Assert.IsFalse(limiter.TakeDue(100_500));
        Assert.IsTrue(limiter.TakeDue(101_000));
    }

    [TestMethod]
    public void ABurstOfFaultsIsOneRequest()
    {
        var limiter = new KeyframeRequestLimiter();
        limiter.Request(100_000);
        limiter.TakeDue(100_000);
        Assert.IsNotNull(limiter.Request(100_100));
        Assert.IsNull(limiter.Request(100_200));
        Assert.IsNull(limiter.Request(100_300));
        Assert.IsTrue(limiter.TakeDue(101_000));
        Assert.IsFalse(limiter.TakeDue(102_000));
    }
}
