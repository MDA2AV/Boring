using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// ─────────────────────────────────────────────────────────────────────────────────────────────
//  sockets - the raw sample on System.Net.Sockets, the baseline Boring is measured against:
//  .NET's own epoll engine, whose completions run on the same thread pool. One async handler
//  per connection, answering every receive with the same response.
//
//      dotnet run -c Release --project samples/Sockets
//
//  Knobs, from the environment: SOCKETS_PORT (18095), SOCKETS_SPIN_US (0), as the raw sample's.
// ─────────────────────────────────────────────────────────────────────────────────────────────

int port = Env("SOCKETS_PORT", 18095);
long spinTicks = Env("SOCKETS_SPIN_US", 0) * Stopwatch.Frequency / 1_000_000;
byte[] response = "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\nok"u8.ToArray();

using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
listener.Listen(1024);
Console.WriteLine($"[sockets] System.Net.Sockets. Listening on {listener.LocalEndPoint}");

using var stop = new ManualResetEventSlim();
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Set(); });
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Set(); });
_ = AcceptLoop();
stop.Wait();

async Task AcceptLoop()
{
    while (true)
    {
        Socket socket = await listener.AcceptAsync();
        socket.NoDelay = true;
        _ = Serve(socket);
    }
}

async Task Serve(Socket socket)
{
    byte[] buffer = GC.AllocateUninitializedArray<byte>(16 * 1024, pinned: true);
    try
    {
        while (true)
        {
            int n = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None);
            if (n == 0)
            {
                return;
            }

            if (spinTicks > 0 && buffer.AsSpan(0, n).StartsWith("GET /spin"u8))
            {
                long until = Stopwatch.GetTimestamp() + spinTicks;
                while (Stopwatch.GetTimestamp() < until)
                {
                }
            }

            await socket.SendAsync(response.AsMemory(), SocketFlags.None);
        }
    }
    catch (SocketException)
    {
    }
    finally
    {
        socket.Dispose();
    }
}

static int Env(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : fallback;
