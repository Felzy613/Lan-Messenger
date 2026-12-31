using LanMessenger.Core.Services;
using System.Net.Sockets;

namespace LanMessenger.Core.Networking.Media;

// Opens the viewer's media connection and writes media_attach on it.
// Mirror of RemoteChannelConnector.swift.
//
// Blocking, bounded, and never on the UI thread. A machine that has just gone to
// sleep answers nothing, and Windows goes on trying for about twenty seconds —
// with the whole window frozen, because the accept that leads here is handled on
// the dispatcher.
public static class RemoteChannelConnector
{
    /// <summary>
    /// Inside the host's 10-second accept window: connecting any later than that
    /// reaches a host that has already stopped expecting us.
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Returns the open connection, which the caller then owns, or null with
    /// nothing left open.
    /// </summary>
    public static TcpClient? Connect(string ip, byte[] frame, int port = 54232,
                                     TimeSpan? timeout = null)
    {
        TcpClient? tcp = null;
        try
        {
            using var deadline = new CancellationTokenSource(timeout ?? Timeout);
            tcp = new TcpClient();
            tcp.ConnectAsync(ip, port, deadline.Token).AsTask().GetAwaiter().GetResult();
            tcp.GetStream().Write(frame, 0, frame.Length);
            return tcp;
        }
        catch (Exception ex)
        {
            tcp?.Dispose();
            string why = ex is OperationCanceledException ? "no answer" : $"{ex.GetType().Name} {ex.Message}";
            LanLogger.Remote("error", peer: ip, reason: $"media_attach failed: {why}");
            return null;
        }
    }
}
