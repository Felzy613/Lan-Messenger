using LanMessenger.Core.Networking.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// Every press the viewer sends has to be let go again, however the release goes
// missing. Mirror of RemoteHeldInputTests.swift, plus the way WinUI reports a
// second button.
[TestClass]
public class RemoteHeldInputTests
{
    private const RemotePointerButton Left = RemotePointerButton.Left;
    private const RemotePointerButton Right = RemotePointerButton.Right;
    private static readonly RemoteHeldInput.Point Inside = new(0.25f, 0.75f);
    private static readonly RemoteHeldInput.Point Edge = new(1, 0.75f);

    private static RemoteInputRecord Up(ushort usage) =>
        RemoteInputRecord.Key(usage, false, false, RemoteInputModifiers.None);

    private static void AreEqual(IEnumerable<RemoteInputRecord> expected,
                                 IReadOnlyList<RemoteInputRecord> actual, string message = "") =>
        CollectionAssert.AreEqual(expected.ToList(), actual.ToList(), message);

    // ---- Buttons -----------------------------------------------------------

    [TestMethod]
    public void AReleaseOutsideThePictureIsStillSent()
    {
        var held = new RemoteHeldInput();
        AreEqual([RemoteInputRecord.PointerButton(Left, true, 0.25f, 0.75f)],
                 held.SyncButtons([Left], Inside, Inside));

        AreEqual([], held.Move(null), "a bar is not part of the remote screen");
        AreEqual([RemoteInputRecord.PointerButton(Left, false, 1, 0.75f)],
                 held.SyncButtons([], null, Edge),
                 "the drag ended in a letterbox bar and the host never heard");
        Assert.IsFalse(held.HoldsButtons);
    }

    [TestMethod]
    public void APressInTheBarsIsIgnoredAndSoIsItsRelease()
    {
        var held = new RemoteHeldInput();
        AreEqual([], held.SyncButtons([Left], null, Edge));
        // Dragged onto the picture. The button is down, but it was not pressed
        // on the remote machine.
        AreEqual([], held.SyncButtons([Left], Inside, Inside));
        AreEqual([], held.SyncButtons([], Inside, Inside));
    }

    [TestMethod]
    public void ASecondButtonOfAChordIsPressedAndReleased()
    {
        // WinUI raises one press for the first button and one release for the
        // last. The right button here only ever shows up in a move.
        var held = new RemoteHeldInput();
        held.SyncButtons([Left], Inside, Inside);
        AreEqual([RemoteInputRecord.PointerButton(Right, true, 0.25f, 0.75f)],
                 held.SyncButtons([Left, Right], Inside, Inside));
        AreEqual([RemoteInputRecord.PointerButton(Left, false, 0.25f, 0.75f)],
                 held.SyncButtons([Right], Inside, Inside));
        AreEqual([RemoteInputRecord.PointerButton(Right, false, 1, 0.75f)],
                 held.SyncButtons([], null, Edge));
    }

    [TestMethod]
    public void LosingThePointerLiftsButtonsAndLeavesKeys()
    {
        var held = new RemoteHeldInput();
        held.Key(0xE1, true, false, RemoteInputModifiers.Shift);
        held.SyncButtons([Left], Inside, Inside);
        AreEqual([RemoteInputRecord.PointerButton(Left, false, 0.25f, 0.75f)], held.ReleaseButtons());
        AreEqual([], held.ReleaseButtons());
        Assert.IsTrue(held.HoldsKeys);
        // Still physically down: that is not a new press.
        AreEqual([], held.SyncButtons([Left], Inside, Inside));
    }

    // ---- Losing focus ------------------------------------------------------

    [TestMethod]
    public void LosingFocusLiftsKeysAndButtonsOnce()
    {
        // Alt+Tab: Windows keeps the Tab and gives the release of Alt to
        // whatever came to the front.
        var held = new RemoteHeldInput();
        held.Key(0xE2, true, false, RemoteInputModifiers.Alt);
        held.SyncButtons([Left], Inside, Inside);

        AreEqual([Up(0xE2), RemoteInputRecord.PointerButton(Left, false, 0.25f, 0.75f)],
                 held.ReleaseAll());
        AreEqual([], held.ReleaseAll(), "there is nothing left to lift");
        AreEqual([], held.Key(0xE2, false, false, RemoteInputModifiers.None));
    }

    [TestMethod]
    public void RepeatsAreForwardedAndNeedOneRelease()
    {
        var held = new RemoteHeldInput();
        held.Key(0x04, true, false, RemoteInputModifiers.None);
        AreEqual([RemoteInputRecord.Key(0x04, true, true, RemoteInputModifiers.None)],
                 held.Key(0x04, true, true, RemoteInputModifiers.None));
        AreEqual([Up(0x04)], held.Key(0x04, false, false, RemoteInputModifiers.None));
        Assert.IsFalse(held.HoldsKeys);
    }
}
