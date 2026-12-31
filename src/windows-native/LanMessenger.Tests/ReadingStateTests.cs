using LanMessenger.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// Whether an arriving message is marked read, which also tells its sender it
// was. Mirrors ReadingStateTests.swift. Where the window's own state comes from
// needs a running window and is not reachable from MSTest.
[TestClass]
public class ReadingStateTests
{
    private static bool IsReading(string? selected = "A", bool chatShown = true, bool visible = true, bool focused = true) =>
        ReadingState.IsReading("A", selected, chatShown, visible, focused);

    [TestMethod]
    public void TheSelectedConversationInFrontIsBeingRead() => Assert.IsTrue(IsReading());

    // The reported fault: open, but behind another app, and the sender was told
    // the message had been read.
    [TestMethod]
    public void AWindowBehindAnotherAppIsNotBeingRead() => Assert.IsFalse(IsReading(focused: false));

    [TestMethod]
    public void AMinimisedOrHiddenWindowIsNotBeingRead() => Assert.IsFalse(IsReading(visible: false));

    [TestMethod]
    public void AChatUnderTheArchiveListIsNotBeingRead() => Assert.IsFalse(IsReading(chatShown: false));

    [TestMethod]
    public void AnotherConversationIsNotBeingRead()
    {
        Assert.IsFalse(IsReading(selected: "B"));
        Assert.IsFalse(IsReading(selected: null));
    }

    // A message must never raise a toast and be reported read at the same time.
    [TestMethod]
    public void NothingIsReadWhileToastsAreShown()
    {
        foreach (var visible in new[] { false, true })
            foreach (var focused in new[] { false, true })
                if (!ReadingState.IsInFront(visible, focused))
                    Assert.IsFalse(IsReading(visible: visible, focused: focused));
    }
}
