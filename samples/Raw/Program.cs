using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using Boring;
using Boring.Utils;

// ─────────────────────────────────────────────────────────────────────────────────────────────
//  raw - ioxide's Playground/Tcp/Raw on Boring: the same handler, the same response, so the
//  two can be benched against each other with wrk.
//
//      dotnet run -c Release --project samples/Raw
//      curl http://127.0.0.1:18093/
//
//  Knobs, from the environment:
//      BORING_PORT       18093
//      BORING_REACTORS   one per 16 cores
//      BORING_SPIN_US    0; otherwise a read holding "GET /spin" first busy-loops this many
//                          microseconds, a handler doing CPU work while the others go on
// ─────────────────────────────────────────────────────────────────────────────────────────────

ushort port = (ushort)Env("BORING_PORT", 18093);
int reactors = Env("BORING_REACTORS", Math.Max(1, Environment.ProcessorCount / 16));
long spinTicks = Env("BORING_SPIN_US", 0) * Stopwatch.Frequency / 1_000_000;

byte[] response = "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\nok"u8.ToArray();

var server = new Server(new ServerConfig
{
    ReactorCount = reactors,
    Tcp = new TcpOptions { Port = port, Address = IPAddress.Loopback },
})
{
    // The handler. It runs on the thread pool, and every read or flush that has to wait continues there.
    TcpHandle = async conn =>
    {
        while (true)
        {
            RecvSnapshot snapshot = await conn.ReadAsync();

            // Boring hands you raw bytes and stays out of HTTP. This doesn't parse the request: it gives every received
            // buffer back, after a look for the spin path.
            bool spin = false;
            while (conn.TryGetItem(snapshot, out SpscRecvRing.Item item))
            {
                spin |= spinTicks > 0 && item.AsSpan().StartsWith("GET /spin"u8);
                conn.ReturnBuffer(in item);
            }

            if (spin)
            {
                Spin(spinTicks);
            }

            conn.Write(response);
            await conn.FlushAsync();

            if (snapshot.IsClosed)
            {
                return;   // peer went away
            }
        }
    },
};

server.Start();
Console.WriteLine($"[boring raw] {reactors} reactor(s), handlers on the thread pool. Listening on {server.EndPoint}");

using var stop = new ManualResetEventSlim();
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Set(); });
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Set(); });
stop.Wait();
server.Stop();

static void Spin(long ticks)
{
    long until = Stopwatch.GetTimestamp() + ticks;
    while (Stopwatch.GetTimestamp() < until)
    {
    }
}

static int Env(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : fallback;
