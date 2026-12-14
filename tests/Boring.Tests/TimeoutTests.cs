using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace Boring.Tests;

internal static class TimeoutTests
{
    public static void Register(Runner runner)
    {
        runner.Test("read timeout: a read waiting on a silent peer past ReadTimeoutMs ends closed", () =>
        {
            var waited = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                var clock = Stopwatch.StartNew();
                RecvSnapshot snapshot = await connection.ReadAsync();
                waited.SetResult(snapshot.IsClosed ? clock.ElapsedMilliseconds : -1);
            }, readTimeoutMs: 400);

            using Socket socket = Client.Connect(server);
            Check.True(waited.Task.Wait(5000), "the read never ended");
            long ms = waited.Task.Result;
            Check.True(ms >= 350 && ms < 2000, $"the read ended after {ms} ms, for a 400 ms timeout");
            Check.True(Client.SeesEnd(socket), "the peer never saw the end");
        });

        runner.Test("send timeout: a flush to a peer that stopped reading ends past SendTimeoutMs, closed", () =>
        {
            var flushed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                connection.Write(new byte[64 << 20]);
                await connection.FlushAsync();
                flushed.SetResult(connection.IsClosed);
            }, sendTimeoutMs: 400);

            using Socket socket = Client.Connect(server);
            socket.ReceiveBufferSize = 4096;   // and never read
            Check.True(flushed.Task.Wait(5000), "the flush never ended");
            Check.True(flushed.Task.Result, "the flush ended without the connection closed");
        });

        runner.Test("lingering: a peer that never closes after its handler returned is released after ReadTimeoutMs", () =>
        {
            Server server = Servers.Start(async connection =>
            {
                connection.Write("bye"u8);
                await connection.FlushAsync();
            }, readTimeoutMs: 400);

            using Socket socket = Client.Connect(server);
            Check.Equal("bye", Encoding.ASCII.GetString(Client.ReadExactly(socket, 3)), "the answer");
            Check.Equal(0, socket.Receive(new byte[8]), "bytes after the FIN");
            Check.True(server.ConnectionCount == 1, "the connection went before its peer closed or its time was up");
            Check.Eventually(() => server.ConnectionCount == 0, "the connection was kept past ReadTimeoutMs", timeoutMs: 3000);
        });
    }
}
