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

        runner.Test("write buffer: none until the first write, the slab after a small answer, none kept after a large one", () =>
        {
            var sizes = new TaskCompletionSource<(int AtAccept, int AfterSmall, int AfterLarge)>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                int atAccept = connection.WriteBufferLength;
                connection.Write("small"u8);
                await connection.FlushAsync();
                int afterSmall = connection.WriteBufferLength;
                connection.Write(new byte[8 << 20]);
                await connection.FlushAsync();
                sizes.SetResult((atAccept, afterSmall, connection.WriteBufferLength));
            });

            using Socket socket = Client.Connect(server);
            Client.ReadExactly(socket, 5 + (8 << 20));
            Check.True(sizes.Task.Wait(5000), "the handler never flushed");
            (int atAccept, int afterSmall, int afterLarge) = sizes.Task.Result;
            Check.Equal(0, atAccept, "write buffer at accept");
            Check.Equal(16 * 1024, afterSmall, "write buffer after a small answer");
            Check.Equal(0, afterLarge, "write buffer kept after an 8 MiB answer");
        });
    }
}
