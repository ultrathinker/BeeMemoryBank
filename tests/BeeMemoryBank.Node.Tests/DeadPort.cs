using System;
using System.Net;
using System.Net.Sockets;

namespace BeeMemoryBank.Node.Tests;

/// <summary>
/// An address of this machine where nobody listens, for as long as this is held: the port is taken but never listened on, so a connection is
/// refused. A port that was found free and given back can be handed to the next server that asks for any port, the test's own included, and then
/// "nobody" answers.
/// </summary>
internal sealed class DeadPort : IDisposable
{
    private readonly Socket _held = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

    public DeadPort()
    {
        _held.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Url = $"http://127.0.0.1:{((IPEndPoint)_held.LocalEndPoint!).Port}";
    }

    public string Url { get; }

    public void Dispose() => _held.Dispose();
}
