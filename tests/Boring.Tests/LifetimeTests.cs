using System.IO.Pipelines;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Boring.Utils;

namespace Boring.Tests;

internal static class LifetimeTests
{
    public static void Register(Runner runner)
    {
        runner.Test("end: a peer that closes ends ReadAsync with a closed snapshot, and its handler returns", () =>
        {
            var ended = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                int total = 0;
                while (true)
                {
                    RecvSnapshot snapshot = await connection.ReadAsync();
                    total += Drop(connection, snapshot);
                    if (snapshot.IsClosed)
                    {
                        break;
                    }
                }
                ended.SetResult(total);
            });

            using (Socket socket = Client.Connect(server))
            {
                socket.Send(new byte[1000]);
                socket.Shutdown(SocketShutdown.Send);
                Check.True(Client.SeesEnd(socket), "the server never closed");
            }

            Check.True(ended.Task.Wait(5000), "the handler never returned");
            Check.Equal(1000, ended.Task.Result, "bytes the handler read");
            Check.Eventually(() => server.ConnectionCount == 0, "the connection was never released");
        });

        runner.Test("end: a handler that returns closes its connection after what it flushed", () =>
        {
            Server server = Servers.Start(async connection =>
            {
                connection.Write("bye\n"u8);
                await connection.FlushAsync();
            });

            using Socket socket = Client.Connect(server);
            Check.Equal("bye\n", Encoding.ASCII.GetString(Client.ReadExactly(socket, 4)), "what came before the end");
            Check.True(Client.SeesEnd(socket), "the server never closed");
        });

        runner.Test("end: a handler that returns with more of the client's bytes unread still gets its whole answer out", () =>
        {
            // Closing a socket with unread bytes resets it, and the reset throws away what is still to be sent. The handler's
            // return sends a FIN instead, after what is still going out, and drops what arrives until the peer's own.
            const int Answer = 8 << 20;
            Server server = Servers.Start(async connection =>
            {
                RecvSnapshot snapshot = await connection.ReadAsync();
                Drop(connection, snapshot);
                await Task.Delay(300);   // the client's extra bytes arrive meanwhile, and stay unread

                var pipe = new TcpConnectionDualPipe(connection);
                pipe.Output.GetSpan(Answer)[..Answer].Fill((byte)'a');
                pipe.Output.Advance(Answer);
                pipe.Output.Complete();   // returns with nearly all of it still to send: the client isn't reading
            });

            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                ReceiveBufferSize = 16 * 1024,
                ReceiveTimeout = 10_000,
            };
            socket.Connect(server.EndPoint!);
            socket.Send("request"u8);
            Thread.Sleep(100);                     // the handler has read the request
            socket.Send(new byte[64 * 1024]);   // bytes it will never read, there before it answers
            Thread.Sleep(600);                     // its handler has returned

            byte[] got = Client.ReadExactly(socket, Answer);
            Check.True(got.AsSpan().IndexOfAnyExcept((byte)'a') < 0, "the answer arrived damaged");
            Check.True(Client.SeesEnd(socket), "the server never closed");
        });

        runner.Test("end: what a handler throws is reported, and its connection closed", () =>
        {
            Server server = Servers.Start(async connection =>
            {
                await connection.ReadAsync();
                throw new InvalidOperationException("boom");
            });

            using Socket socket = Client.Connect(server);
            socket.Send("x"u8);
            Check.True(Client.SeesEnd(socket), "the server never closed");
            List<Exception> errors = Servers.TakeErrors();
            Check.True(errors.Count == 1 && errors[0].Message == "boom", $"reported: {string.Join(" | ", errors.Select(e => e.Message))}");
        });

        runner.Test("abort: Abort() from another task while a read waits ends that read closed, and the peer sees the end", () =>
        {
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                ValueTask<RecvSnapshot> waiting = connection.ReadAsync();
                _ = Task.Run(async () =>
                {
                    await Task.Delay(200);
                    connection.Abort();
                });
                RecvSnapshot snapshot = await waiting;
                result.SetResult(snapshot.IsClosed && connection.IsClosed);
            });

            using Socket socket = Client.Connect(server);   // silent, so only the abort can end the read
            Check.True(result.Task.Wait(5000), "the waiting read never returned");
            Check.True(result.Task.Result, "the read didn't end as closed");
            Check.True(Client.SeesEnd(socket), "the peer never saw the end");
        });

        runner.Test("half-close: ShutdownWrite sends the FIN after what was flushed, and the read side stays open", () =>
        {
            var after = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                connection.Write("done\n"u8);
                await connection.FlushAsync();
                connection.ShutdownWrite();

                var received = new StringBuilder();
                while (true)
                {
                    RecvSnapshot snapshot = await connection.ReadAsync();
                    while (connection.TryGetItem(snapshot, out SpscRecvRing.Item item))
                    {
                        received.Append(Encoding.ASCII.GetString(item.AsSpan()));
                        connection.ReturnBuffer(in item);
                    }
                    if (snapshot.IsClosed)
                    {
                        break;
                    }
                }
                after.SetResult(received.ToString());
            });

            using Socket socket = Client.Connect(server);
            Check.Equal("done\n", Encoding.ASCII.GetString(Client.ReadExactly(socket, 5)), "what came before the FIN");
            Check.Equal(0, socket.Receive(new byte[16]), "bytes after the FIN");
            socket.Send("still listening?"u8);
            socket.Shutdown(SocketShutdown.Send);
            Check.True(after.Task.Wait(5000), "the handler never saw the client's end");
            Check.Equal("still listening?", after.Task.Result, "what the server read after its FIN");
        });

        runner.Test("half-close: ShutdownWrite while a parked flush is being sent on the pool waits for it, then the FIN", () =>
        {
            // White-box timing: the end is asked for exactly while the delivery of a parked flush is sending, which is
            // where it once took the buffer from under the sender and sent its FIN early.
            const int Size = 8 << 20;
            FieldInfo state = typeof(TcpConnection).GetField("_wr", BindingFlags.NonPublic | BindingFlags.Instance)!;
            int parked = Constant("Parked"), delivering = Constant("Delivering");
            Server server = Servers.Start(async connection =>
            {
                connection.GetSpan(Size)[..Size].Fill((byte)'h');
                connection.Advance(Size);
                ValueTask flush = connection.FlushAsync();   // parks: the client isn't reading yet
                int now;
                do
                {
                    now = (int)state.GetValue(connection)!;
                }
                while (now == parked || now == delivering);
                connection.ShutdownWrite();
                await flush;
            });

            using Socket socket = Client.ConnectSmallWindow(server);
            Thread.Sleep(200);
            byte[] got = Client.ReadExactly(socket, Size);
            Check.True(got.AsSpan().IndexOfAnyExcept((byte)'h') < 0, "the bytes arrived damaged");
            Check.Equal(0, socket.Receive(new byte[16]), "bytes after the FIN");

            static int Constant(string name) =>
                (int)typeof(TcpConnection).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
        });

        runner.Test("pipes: completing the writer sends what was written, then the FIN, behind a flush still going out", () =>
        {
            const int Size = 8 << 20;
            Server server = Servers.Start(async connection =>
            {
                var pipe = new TcpConnectionDualPipe(connection);
                Memory<byte> memory = pipe.Output.GetMemory(Size);
                memory.Span[..Size].Fill((byte)'p');
                pipe.Output.Advance(Size);
                pipe.Output.Complete();   // no flush awaited: the completion sends it, and the FIN waits behind it

                ReadResult rest = await pipe.Input.ReadAsync();   // the read side stays open until the client ends it
                pipe.Input.AdvanceTo(rest.Buffer.End);
                pipe.Input.Complete();
            });

            using Socket socket = Client.Connect(server);
            Thread.Sleep(200);   // the send fills the socket and waits
            byte[] got = Client.ReadExactly(socket, Size);
            Check.True(got.AsSpan().IndexOfAnyExcept((byte)'p') < 0, "the bytes arrived damaged");
            Check.Equal(0, socket.Receive(new byte[16]), "bytes after the FIN");
            socket.Shutdown(SocketShutdown.Send);
        });

        runner.Test("end: a client that half-closed before a completed writer's answer still gets all of it", () =>
        {
            // The client's FIN is in before the answer goes out, and most of the answer goes after the handler returned. The
            // socket waits for that send, rather than closing under it on the client's FIN with what looks like a clean end.
            const int Answer = 8 << 20;
            Server server = Servers.Start(async connection =>
            {
                var pipe = new TcpConnectionDualPipe(connection);
                while (true)
                {
                    ReadResult request = await pipe.Input.ReadAsync();
                    pipe.Input.AdvanceTo(request.Buffer.End);
                    if (request.IsCompleted)
                    {
                        break;   // the client's FIN
                    }
                }
                pipe.Output.GetSpan(Answer)[..Answer].Fill((byte)'a');
                pipe.Output.Advance(Answer);
                pipe.Output.Complete();
            });

            using Socket socket = Client.ConnectSmallWindow(server);
            socket.Send("request"u8);
            socket.Shutdown(SocketShutdown.Send);
            Thread.Sleep(300);   // not reading yet: the answer fills the socket, and the rest waits past the handler's return
            byte[] got = Client.ReadExactly(socket, Answer);
            Check.True(got.AsSpan().IndexOfAnyExcept((byte)'a') < 0, "the answer arrived damaged");
            Check.True(Client.SeesEnd(socket), "the server never closed");
            Check.Eventually(() => server.ConnectionCount == 0, "the connection was never released");
        });

        runner.Test("end: a client that half-closes while a completed writer's answer goes out still gets all of it", () =>
        {
            // As above, but the FIN comes in after the handler returned, so the drain is what reads it.
            const int Answer = 8 << 20;
            Server server = Servers.Start(async connection =>
            {
                var pipe = new TcpConnectionDualPipe(connection);
                ReadResult request = await pipe.Input.ReadAsync();
                pipe.Input.AdvanceTo(request.Buffer.End);
                pipe.Output.GetSpan(Answer)[..Answer].Fill((byte)'a');
                pipe.Output.Advance(Answer);
                pipe.Output.Complete();
            });

            using Socket socket = Client.ConnectSmallWindow(server);
            socket.Send("request"u8);
            Thread.Sleep(100);   // the handler has answered and returned
            socket.Shutdown(SocketShutdown.Send);
            Thread.Sleep(300);
            byte[] got = Client.ReadExactly(socket, Answer);
            Check.True(got.AsSpan().IndexOfAnyExcept((byte)'a') < 0, "the answer arrived damaged");
            Check.True(Client.SeesEnd(socket), "the server never closed");
            Check.Eventually(() => server.ConnectionCount == 0, "the connection was never released");
        });

        runner.Test("abort: a cancel while a completed writer's answer is still going out sends the FIN, and the connection goes", () =>
        {
            // The abort drops what waits to go out; the end queued behind that send must still run.
            const int Answer = 8 << 20;
            Server server = Servers.Start(async connection =>
            {
                var pipe = new TcpConnectionDualPipe(connection);
                pipe.Output.GetSpan(Answer)[..Answer].Fill((byte)'a');
                pipe.Output.Advance(Answer);
                pipe.Output.Complete();   // most of it waits on the socket: the client isn't reading
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100);
                    pipe.Input.CancelPendingRead();   // aborts the connection
                });
                ReadResult rest = await pipe.Input.ReadAsync();
                pipe.Input.AdvanceTo(rest.Buffer.End);
            });

            using Socket socket = Client.ConnectSmallWindow(server);
            Thread.Sleep(300);
            Check.True(Client.SeesEnd(socket), "the server never sent its FIN");
            socket.Shutdown(SocketShutdown.Send);
            Check.Eventually(() => server.ConnectionCount == 0, "the connection was never released");
        });

        runner.Test("stop: Stop ends every handler and closes the port", () =>
        {
            int returned = 0;
            Server server = Servers.Start(async connection =>
            {
                while (true)
                {
                    RecvSnapshot snapshot = await connection.ReadAsync();
                    Drop(connection, snapshot);
                    if (snapshot.IsClosed)
                    {
                        break;
                    }
                }
                Interlocked.Increment(ref returned);
            });

            List<Socket> sockets = [.. Enumerable.Range(0, 10).Select(_ => Client.Connect(server))];
            Check.Eventually(() => server.ConnectionCount == 10, "the server never had all 10 connections");

            server.Stop();
            Check.Equal(0, server.ConnectionCount, "connections left after Stop");
            Check.Equal(10, Volatile.Read(ref returned), "handlers that returned");
            foreach (Socket socket in sockets)
            {
                Check.True(Client.SeesEnd(socket), "a client never saw the end");
                socket.Dispose();
            }
            Check.Throws<SocketException>(() => Client.Connect(server).Dispose(), "connecting after Stop");
        });
    }

    // Gives back what a snapshot holds, returning how many bytes that was.
    internal static int Drop(TcpConnection connection, in RecvSnapshot snapshot)
    {
        int total = 0;
        while (connection.TryGetItem(snapshot, out SpscRecvRing.Item item))
        {
            total += item.Len;
            connection.ReturnBuffer(in item);
        }
        return total;
    }
}
