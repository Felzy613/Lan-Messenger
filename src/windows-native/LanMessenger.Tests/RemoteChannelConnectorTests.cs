using LanMessenger.Core.Networking.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LanMessenger.Tests;

// Mirror of RemoteChannelConnectorTests.swift.
[TestClass]
public class RemoteChannelConnectorTests
{
    [TestMethod]
    [Timeout(20_000)]
    public void ItDeliversTheFrameAndHandsBackTheConnection()
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try
        {
            byte[] frame = Encoding.ASCII.GetBytes("attach");
            using var client = RemoteChannelConnector.Connect(
                "127.0.0.1", frame, ((IPEndPoint)server.LocalEndpoint).Port, TimeSpan.FromSeconds(3));
            Assert.IsNotNull(client);

            using var accepted = server.AcceptTcpClient();
            var received = new byte[frame.Length];
            accepted.GetStream().ReadExactly(received);
            CollectionAssert.AreEqual(frame, received);
        }
        finally { server.Stop(); }
    }

    // Neither of these connects to somewhere that is not there. Something on the PC
    // they run on accepts every connection, a closed loopback port and 0.0.0.0
    // included, so there is no such place.

    [TestMethod]
    [Timeout(20_000)]
    public void AFailureIsNullNotAnException() =>
        Assert.IsNull(RemoteChannelConnector.Connect("127.0.0.1", [1], 70_000, TimeSpan.FromSeconds(5)));

    [TestMethod]
    [Timeout(20_000)]
    public void TheDeadlineIsObserved()
    {
        // No time at all, so it is over before even a listener that is there can
        // answer.
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try
        {
            Assert.IsNull(RemoteChannelConnector.Connect(
                "127.0.0.1", [1], ((IPEndPoint)server.LocalEndpoint).Port, TimeSpan.Zero));
        }
        finally { server.Stop(); }
    }

    [TestMethod]
    public void TheTimeoutFitsInsideTheHostsAcceptWindow() =>
        Assert.IsTrue(RemoteChannelConnector.Timeout < TimeSpan.FromSeconds(10));
}
