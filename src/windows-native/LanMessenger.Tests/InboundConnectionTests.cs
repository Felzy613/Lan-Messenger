using LanMessenger.Core.Networking;
using LanMessenger.Core.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Buffers.Binary;

namespace LanMessenger.Tests;

// What open connections can cost. There was no limit on them, and four bytes
// announcing a 50 MiB frame allocated all of it. Mirror of the limits in
// InboundConnectionTests.swift; the coordinator that applies them needs a UI
// thread's dispatcher, so it is not covered here.
[TestClass]
public class InboundConnectionTests
{
    // MARK: - The gate

    private readonly List<string> _hungUp = [];

    private InboundConnectionGate.Slot? Admit(InboundConnectionGate gate, string name, string from) =>
        gate.Admit(from, () => _hungUp.Add(name));

    [TestMethod]
    public void AnAddressAtItsLimitLosesItsOwnQuietestConnection()
    {
        var gate  = new InboundConnectionGate(maxTotal: 10, maxPerAddress: 2, maxClosing: 5);
        var first = Admit(gate, "a1", "a")!;
        Admit(gate, "b1", "b");
        Admit(gate, "a2", "a");
        gate.FrameArrived(first);   // a2 is now the one quiet for longest

        Assert.IsNotNull(Admit(gate, "a3", "a"), "the new connection is let in");
        CollectionAssert.AreEqual(new[] { "a2" }, _hungUp);
        Assert.AreEqual(3, gate.OpenCount);
    }

    /// Otherwise one host could push out everybody else.
    [TestMethod]
    public void AFullGateHangsUpOnWhoeverHoldsTheMost()
    {
        var gate = new InboundConnectionGate(maxTotal: 4, maxPerAddress: 4, maxClosing: 5);
        Admit(gate, "friend", "b");   // the quietest of all
        for (var i = 1; i <= 3; i++) Admit(gate, $"a{i}", "a");

        Assert.IsNotNull(Admit(gate, "new", "c"));
        CollectionAssert.AreEqual(new[] { "a1" }, _hungUp);
    }

    /// It may belong to a media session by then.
    [TestMethod]
    public void AReleasedConnectionIsNeverHungUp()
    {
        var gate  = new InboundConnectionGate(maxTotal: 1, maxPerAddress: 1, maxClosing: 5);
        var media = Admit(gate, "media", "a")!;
        Assert.IsTrue(gate.Release(media));
        var second = Admit(gate, "second", "a")!;
        Assert.AreEqual(0, _hungUp.Count);

        Assert.IsNotNull(Admit(gate, "third", "a"));
        CollectionAssert.AreEqual(new[] { "second" }, _hungUp);
        Assert.IsFalse(gate.Release(second), "it has already been hung up");
    }

    [TestMethod]
    public void AConnectionIsRefusedOnlyWhenHungUpOnesDoNotClose()
    {
        var gate  = new InboundConnectionGate(maxTotal: 1, maxPerAddress: 1, maxClosing: 1);
        var first = Admit(gate, "1", "a")!;
        Assert.IsNotNull(Admit(gate, "2", "a"));
        Assert.IsNull(Admit(gate, "3", "a"));
        CollectionAssert.AreEqual(new[] { "1" }, _hungUp, "a refusal must not hang up anybody");
        gate.Release(first);
        Assert.IsNotNull(Admit(gate, "4", "a"));
    }

    [TestMethod]
    public void OnlyAFewLargeFramesAtOnce()
    {
        var gate   = new InboundConnectionGate();
        var a      = Enumerable.Range(0, 3).Select(i => Admit(gate, $"a{i}", "a")!).ToList();
        var others = new[] { "b", "c", "d" }.Select(n => Admit(gate, n, n)!).ToList();
        Assert.IsTrue(gate.BeginLargeFrame(a[0]));
        Assert.IsTrue(gate.BeginLargeFrame(a[1]));
        Assert.IsFalse(gate.BeginLargeFrame(a[2]), "two for one address");
        Assert.IsTrue(gate.BeginLargeFrame(others[0]));
        Assert.IsTrue(gate.BeginLargeFrame(others[1]));
        Assert.IsFalse(gate.BeginLargeFrame(others[2]), "four in all");
        gate.EndLargeFrame(a[0]);
        Assert.IsTrue(gate.BeginLargeFrame(others[2]));
    }

    /// The largest frame there is, at a slow 64 KiB a second.
    [TestMethod]
    public void ASlowLinkHasTimeForTheLargestFrame()
    {
        Assert.IsTrue(InboundConnectionGate.TimeAllowed(FrameCodec.MaxFrameSize).TotalSeconds > 800);
        Assert.IsTrue(InboundConnectionGate.TimeAllowed(100).TotalSeconds < 65);
    }

    // MARK: - Reading a frame

    /// Hands out `data` a few bytes at a time and remembers the largest read
    /// asked for, which is how much buffer was waiting.
    private sealed class Trickle(byte[] data, int step) : Stream
    {
        private int _at;
        public int LargestRead { get; private set; }
        public int Left => data.Length - _at;

        public override int Read(Span<byte> buffer)
        {
            LargestRead = Math.Max(LargestRead, buffer.Length);
            var n = Math.Min(Math.Min(buffer.Length, step), Left);
            data.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Framed(byte[] body, int? announced = null)
    {
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)(announced ?? body.Length));
        body.CopyTo(frame, 4);
        return frame;
    }

    [TestMethod]
    public async Task AnAnnouncedLengthIsNotAllocatedUntilItArrives()
    {
        var stream = new Trickle(Framed(new byte[10], announced: FrameCodec.MaxFrameSize), 64);
        await Assert.ThrowsExceptionAsync<IOException>(() => FrameCodec.ReadFrameAsync(stream));
        Assert.IsTrue(stream.LargestRead <= 256 * 1024, $"{stream.LargestRead}");
    }

    [TestMethod]
    public async Task AFrameArrivingInPiecesIsWhole()
    {
        var body  = Enumerable.Range(0, 700_000).Select(i => (byte)(i * 31)).ToArray();
        var bytes = Framed(body).Concat(new byte[] { 1, 2, 3 }).ToArray();   // the start of the next one

        var stream = new Trickle(bytes, 9_001);
        CollectionAssert.AreEqual(body, await FrameCodec.ReadFrameAsync(stream));
        Assert.AreEqual(3, stream.Left, "it must not read into the next frame");

        CollectionAssert.AreEqual(body, FrameCodec.ReadFrame(new Trickle(bytes, 9_001)));
    }

    [TestMethod]
    public async Task AFrameCanBeRefusedBeforeItsBodyIsRead()
    {
        var stream = new Trickle(Framed(new byte[5_000]), 9_001);
        var seen = 0;
        await Assert.ThrowsExceptionAsync<InvalidDataException>(
            () => FrameCodec.ReadFrameAsync(stream, default, length => { seen = length; return false; }));
        Assert.AreEqual(5_000, seen);
        Assert.AreEqual(5_000, stream.Left);
    }
}
