using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;

namespace Boring.Tests;

/// <summary>What the buffers hold: memory in proportion to the bytes held, not to the reads they came in or the answers sent.</summary>
internal static class BufferTests
{
    public static void Register(Runner runner)
    {
        runner.Test("pipes: a header trickled a byte per segment into a read that isn't consumed holds one receive buffer", () =>
        {
            // A parser waiting for the end of a header examines everything and consumes nothing. Each byte comes in a recv of
            // its own, into a 16 KiB buffer: held as they came, 1,024 bytes would pin 16 MiB.
            const int Bytes = 1024;
            var seen = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                var pipe = new TcpConnectionDualPipe(connection);
                while (true)
                {
                    ReadResult result = await pipe.Input.ReadAsync();
                    if (result.Buffer.PositionOf((byte)'\n') is not null || result.IsCompleted)
                    {
                        seen.TrySetResult(result.Buffer.Length);
                        await release.Task;   // held while the test counts what the pool had to make
                        pipe.Input.AdvanceTo(result.Buffer.End);
                        break;
                    }
                    pipe.Input.AdvanceTo(result.Buffer.Start, result.Buffer.End);
                }
                pipe.Input.Complete();
                pipe.Output.Complete();
            });

            using Socket socket = Client.Connect(server);
            for (int i = 0; i < Bytes; i++)
            {
                socket.Send("x"u8);
                Thread.Sleep(1);   // a segment, and a recv on the server, each
            }
            socket.Send("\n"u8);
            Check.True(seen.Task.Wait(10_000), "the handler never saw the end of the header");
            int slabs = server.Buffers.SlabCount;
            release.SetResult();
            Check.Equal(Bytes + 1L, seen.Task.Result, "bytes held");
            Check.True(slabs <= 1, $"{Bytes + 1} bytes held took {slabs} slabs of 64 receive buffers");
        }, timeoutMs: 60_000);

        runner.Test("pipes: pieces of every size, partly consumed and partly held, arrive intact over 4 KiB receive buffers", () =>
        {
            const int Total = 300_000;
            var payload = new byte[Total];
            new Random(11).NextBytes(payload);
            var got = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                var pipe = new TcpConnectionDualPipe(connection);
                var received = new MemoryStream();
                while (true)
                {
                    ReadResult result = await pipe.Input.ReadAsync();
                    ReadOnlySequence<byte> buffer = result.Buffer;
                    bool all = received.Length + buffer.Length >= Total || result.IsCompleted;

                    // All but the last 1,000 bytes are consumed and all of it is examined: what stays held is what the next
                    // reads are added to.
                    ReadOnlySequence<byte> taken = all ? buffer : buffer.Slice(0, Math.Max(0, buffer.Length - 1000));
                    foreach (ReadOnlyMemory<byte> segment in taken)
                    {
                        received.Write(segment.Span);
                    }
                    pipe.Input.AdvanceTo(taken.End, buffer.End);
                    if (all)
                    {
                        break;
                    }
                }
                got.SetResult(received.ToArray());
                pipe.Input.Complete();
                pipe.Output.Complete();
            }, recvBuffer: 4096);

            using Socket socket = Client.Connect(server);
            var random = new Random(12);
            for (int sent = 0; sent < Total;)
            {
                int piece = Math.Min(random.Next(1, 6000), Total - sent);
                socket.Send(payload, sent, piece, SocketFlags.None);
                sent += piece;
                if (random.Next(4) == 0)
                {
                    Thread.Sleep(1);
                }
            }
            Check.True(got.Task.Wait(10_000), "the handler never got all of it");
            Check.True(got.Task.Result.AsSpan().SequenceEqual(payload), "the bytes arrived different");
        });

        runner.Test("write segments: none before the first write, one while a small answer is staged, none after it or a large one", () =>
        {
            var held = new TaskCompletionSource<(int AtAccept, int Staged, int AfterSmall, int AfterLarge)>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                int atAccept = connection.WriteBytesHeld;
                connection.Write("small"u8);
                int staged = connection.WriteBytesHeld;
                await connection.FlushAsync();
                int afterSmall = connection.WriteBytesHeld;
                connection.Write(new byte[8 << 20]);
                await connection.FlushAsync();
                held.SetResult((atAccept, staged, afterSmall, connection.WriteBytesHeld));
            });

            using Socket socket = Client.Connect(server);
            Client.ReadExactly(socket, 5 + (8 << 20));
            Check.True(held.Task.Wait(5000), "the handler never flushed");
            (int atAccept, int staged, int afterSmall, int afterLarge) = held.Task.Result;
            Check.Equal(0, atAccept, "bytes held at accept");
            Check.Equal(16 * 1024, staged, "bytes held with a small answer staged");
            Check.Equal(0, afterSmall, "bytes held after the small answer went out");
            Check.Equal(0, afterLarge, "bytes held after an 8 MiB answer went out");
        });

        runner.Test("write segments: an answer over more segments than one sendmsg takes arrives whole and in order", () =>
        {
            // 256-byte segments: 1 MiB is 4,096 of them, four sendmsg calls' worth at the least.
            byte[] answer = new byte[1 << 20];
            new Random(21).NextBytes(answer);
            Server server = Servers.Start(async connection =>
            {
                for (int at = 0; at < answer.Length; at += 1000)   // in pieces that don't line up with the segments
                {
                    connection.Write(answer.AsSpan(at, Math.Min(1000, answer.Length - at)));
                }
                await connection.FlushAsync();
            }, writeBuffer: 256);

            using Socket socket = Client.Connect(server);
            byte[] got = Client.ReadExactly(socket, answer.Length);
            Check.True(got.AsSpan().SequenceEqual(answer), "the answer arrived different");
        });

        runner.Test("write segments: a flush the socket takes in pieces resumes mid-segment, and the answer arrives intact", () =>
        {
            // 1,000-byte segments line up with neither pages nor packets. The client reads only once the answer has filled
            // the socket, far past what the kernel buffers: the sends stop part way into a segment, park, and resume there.
            byte[] answer = new byte[16 << 20];
            new Random(23).NextBytes(answer);
            Server server = Servers.Start(async connection =>
            {
                connection.Write(answer);
                await connection.FlushAsync();
            }, writeBuffer: 1000);

            using Socket socket = Client.ConnectSmallWindow(server);
            Thread.Sleep(300);
            byte[] got = Client.ReadExactly(socket, answer.Length);
            Check.True(got.AsSpan().SequenceEqual(answer), "the answer arrived different");
        });

        runner.Test("write segments: a span asked for past a segment's size is served whole, in order with the segments around it", () =>
        {
            byte[] middle = new byte[10_000];
            new Random(22).NextBytes(middle);
            var heldAfter = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                connection.Write("head"u8);
                StageWhole(connection, middle);
                connection.Write("tail"u8);
                await connection.FlushAsync();
                heldAfter.SetResult(connection.WriteBytesHeld);
            }, writeBuffer: 1024);

            using Socket socket = Client.Connect(server);
            byte[] got = Client.ReadExactly(socket, 4 + middle.Length + 4);
            Check.True(got.AsSpan(0, 4).SequenceEqual("head"u8), "the head arrived different");
            Check.True(got.AsSpan(4, middle.Length).SequenceEqual(middle), "the large span arrived different");
            Check.True(got.AsSpan(4 + middle.Length).SequenceEqual("tail"u8), "the tail arrived different");
            Check.True(heldAfter.Task.Wait(5000), "the handler never flushed");
            Check.Equal(0, heldAfter.Task.Result, "bytes held after the flush");
        });

        runner.Test("write segments: every one is back in the pool once the connections are gone, however they ended", () =>
        {
            // f: flushed. u: left staged, never flushed. a: staged, then aborted. p: a flush parked on a peer that left unread.
            Server server = Servers.Start(async connection =>
            {
                byte mode = 0;
                RecvSnapshot snapshot = await connection.ReadAsync();
                while (connection.TryGetItem(snapshot, out RecvItem item))
                {
                    if (mode == 0 && item.Length > 0)
                    {
                        mode = item.AsSpan()[0];
                    }
                    connection.ReturnBuffer(in item);
                }

                connection.Write(new byte[mode == (byte)'p' ? 8 << 20 : 100_000]);
                if (mode is (byte)'f' or (byte)'p')
                {
                    await connection.FlushAsync();
                }
                else if (mode == (byte)'a')
                {
                    connection.Abort();
                }
            }, writeBuffer: 4096);

            foreach (char mode in "fuap")
            {
                using Socket socket = Client.Connect(server);
                socket.Send([(byte)mode]);
                if (mode == 'f')
                {
                    Client.ReadExactly(socket, 100_000);
                }
                else if (mode == 'p')
                {
                    Thread.Sleep(200);   // the flush fills the socket and parks; then the peer goes, unread
                }
            }

            Check.Eventually(() => server.ConnectionCount == 0, "connections still open");
            Check.True(server.WriteBuffers.Capacity > 0, "no write segment was ever rented");
            Check.Equal(server.WriteBuffers.Capacity, server.WriteBuffers.FreeCount, "write segments free once every connection ended");
        });
    }

    // Asks for one span bigger than a segment and fills it: no await in between, as a span can't cross one.
    private static void StageWhole(TcpConnection connection, byte[] bytes)
    {
        Span<byte> span = connection.GetSpan(bytes.Length);
        Check.True(span.Length >= bytes.Length, $"asked for {bytes.Length} bytes, given {span.Length}");
        bytes.CopyTo(span);
        connection.Advance(bytes.Length);
    }
}
