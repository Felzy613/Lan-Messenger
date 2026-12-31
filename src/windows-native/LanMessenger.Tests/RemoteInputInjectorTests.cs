using LanMessenger.Core.Networking.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// What reaches SendInput, seen without moving anybody's pointer. Mirror of
// RemoteInputInjectorTests.swift.
[TestClass]
public class RemoteInputInjectorTests
{
    private const uint LeftDown = 0x0002, LeftUp = 0x0004, RightUp = 0x0010;
    private const uint Wheel = 0x0800, HWheel = 0x1000, KeyUp = 0x0002;

    private readonly List<SyntheticInput> _sent = [];
    private RemoteGrant _grant = RemoteGrant.Control;
    private (int, int, int, int) _surface = (0, 0, 1920, 1080);

    private RemoteInputInjector MakeInjector() => new(() => _grant, () => _surface, _sent.Add);

    // ---- Scrolling ---------------------------------------------------------

    [TestMethod]
    public void ScrollingUpOnTheViewerScrollsUpHere()
    {
        // Positive dy is up on the wire, and up is positive for the wheel. This
        // was negated, so every scroll went the wrong way.
        MakeInjector().Inject([RemoteInputRecord.PointerScroll(0, 2, 0.5f, 0.5f)]);
        Assert.AreEqual(240, _sent.Single(e => e.Flags == Wheel).Data);
    }

    [TestMethod]
    public void ScrollingLeftOnTheViewerScrollsLeftHere()
    {
        // Positive dx is left on the wire; the tilt wheel counts up to the right.
        MakeInjector().Inject([RemoteInputRecord.PointerScroll(1, 0, 0.5f, 0.5f)]);
        Assert.AreEqual(-120, _sent.Single(e => e.Flags == HWheel).Data);
    }

    [TestMethod]
    public void SlowScrollingAddsUp()
    {
        var injector = MakeInjector();
        for (int i = 0; i < 10; i++)
            injector.Inject([RemoteInputRecord.PointerScroll(0, 0.25f, 0.5f, 0.5f)]);
        Assert.AreEqual(240, _sent.Where(e => e.Flags == Wheel).Sum(e => e.Data),
                        "ten quarter lines are two whole ones, not nothing");
    }

    // ---- Letting go --------------------------------------------------------

    [TestMethod]
    public void HeldButtonsAreLiftedAsWellAsKeys()
    {
        var injector = MakeInjector();
        injector.Inject([
            RemoteInputRecord.Key(0xE1, true, false, RemoteInputModifiers.Shift),
            RemoteInputRecord.PointerButton(RemotePointerButton.Left, true, 0.5f, 0.5f),
            RemoteInputRecord.PointerButton(RemotePointerButton.Right, true, 0.5f, 0.5f),
            RemoteInputRecord.PointerButton(RemotePointerButton.Right, false, 0.5f, 0.5f),
        ]);
        _sent.Clear();

        injector.ReleaseEverything();
        Assert.AreEqual(1, _sent.Count(e => !e.IsMouse && (e.Flags & KeyUp) != 0));
        Assert.AreEqual(1, _sent.Count(e => e.IsMouse && e.Flags == LeftUp));
        Assert.AreEqual(0, _sent.Count(e => e.IsMouse && e.Flags == RightUp), "already up");

        _sent.Clear();
        injector.ReleaseEverything();
        Assert.AreEqual(0, _sent.Count);
    }

    [TestMethod]
    public void NothingIsPressedWithoutAGrant()
    {
        var injector = MakeInjector();
        _grant = RemoteGrant.Viewing;
        injector.Inject([RemoteInputRecord.PointerButton(RemotePointerButton.Left, true, 0.5f, 0.5f)]);
        Assert.AreEqual(0, _sent.Count);
        Assert.AreEqual(1L, injector.Refused);
    }

    [TestMethod]
    [Timeout(20_000)]
    public void NothingStaysDownWhenInputRacesTheRevoke()
    {
        // Input arrives on the media thread and Stop comes from another. A burst
        // that had passed the grant check could press again after everything had
        // been lifted.
        for (int round = 0; round < 200; round++)
        {
            _grant = RemoteGrant.Control;
            _sent.Clear();
            var injector = MakeInjector();
            var typing = Task.Run(() =>
            {
                for (int i = 0; i < 20; i++)
                    injector.Inject([RemoteInputRecord.PointerButton(
                        RemotePointerButton.Left, true, 0.5f, 0.5f)]);
            });
            _grant = RemoteGrant.Viewing;
            injector.ReleaseEverything();
            typing.Wait();

            var last = _sent.LastOrDefault(e => e.Flags is LeftDown or LeftUp);
            Assert.AreNotEqual(LeftDown, last.Flags, $"round {round}: the button was left down");
        }
    }

    // ---- Geometry ----------------------------------------------------------

    [TestMethod]
    public void TheSurfaceIsReadAtEveryEvent()
    {
        _surface = (0, 0, 200, 100);
        var injector = MakeInjector();
        injector.Inject([RemoteInputRecord.PointerMove(1, 1)]);
        _surface = (0, 0, 100, 50);
        injector.Inject([RemoteInputRecord.PointerMove(1, 1)]);
        Assert.IsTrue(_sent[1].X < _sent[0].X,
                      "the display shrank and the pointer still went to the old corner");
    }
}
