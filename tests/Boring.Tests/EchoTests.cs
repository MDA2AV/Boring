using System.Net.Sockets;
using System.Text;
using Boring.Utils;

namespace Boring.Tests;

internal static class EchoTests
{
    public static void Register(Runner runner)
    {
        runner.Test("echo: 16 clients each get their own 1 MiB back, in order, through the raw items", () =>
        {
            Server server = Servers.Start(Handlers.Echo);
            ManyMegabytes(server, clients: 16);
        });

        runner.Test("pipes: 16 clients each get their own 1 MiB back, in order, through TcpConnectionDualPipe", () =>
        {
            Server server = Servers.Start(Handlers.PipeEcho);
            ManyMegabytes(server, clients: 16);
        });

        runner.Test("echo: 2,000 round trips of 16 bytes, each waiting for its answer", () =>
        {
            Server server = Servers.Start(Handlers.Echo);
            using Socket socket = Client.Connect(server);
            var message = new byte[16];
            var answer = new byte[16];
            for (int i = 0; i < 2000; i++)
            {
                BitConverter.TryWriteBytes(message, i);
                socket.Send(message);
                Client.ReadExactly(socket, answer);
                Check.True(answer.AsSpan().SequenceEqual(message), $"round trip {i} came back different");
            }
        });

        runner.Test("pipes: 10,000 lines in a few writes are answered one by one over 1 KiB receive buffers", () =>
        {
            Server server = Servers.Start(Handlers.Lines, recvBuffer: 1024);
            var random = new Random(7);
            var request = new StringBuilder();
            var expected = new StringBuilder();
            for (int i = 0; i < 10_000; i++)
            {
                int length = random.Next(0, 200);
                request.Append('x', length).Append('\n');
                expected.Append(length).Append('\n');
            }

            byte[] lines = Encoding.ASCII.GetBytes(request.ToString());
            byte[] want = Encoding.ASCII.GetBytes(expected.ToString());
            using Socket socket = Client.Connect(server);
            var sender = new Background(() =>
            {
                for (int sent = 0; sent < lines.Length; sent += 300_000)
                {
                    socket.Send(lines, sent, Math.Min(300_000, lines.Length - sent), SocketFlags.None);
                }
            });
            byte[] got = Client.ReadExactly(socket, want.Length);
            sender.Join();
            Check.True(got.AsSpan().SequenceEqual(want), "the answers differ from the lines' lengths");
        });

        runner.Test("pipes: a 1 MiB line held unconsumed across 1 KiB receive buffers arrives whole", () =>
        {
            Server server = Servers.Start(Handlers.Lines, recvBuffer: 1024);
            using Socket socket = Client.Connect(server);
            socket.Send(Encoding.ASCII.GetBytes(new string('y', 1 << 20) + "\n"));
            Check.Equal("1048576\n", Encoding.ASCII.GetString(Client.ReadExactly(socket, 8)), "the answer to the long line");
        });

        runner.Test("echo: GetSnapshotMemories hands out what arrived, and ReturnBuffers gives it back", () =>
        {
            Server server = Servers.Start(async connection =>
            {
                while (true)
                {
                    RecvSnapshot snapshot = await connection.ReadAsync();
                    UnmanagedMemoryManager[] memories = connection.GetSnapshotMemories(snapshot);
                    foreach (UnmanagedMemoryManager memory in memories)
                    {
                        connection.Write(memory.Memory.Span);
                    }
                    connection.ReturnBuffers(memories);
                    await connection.FlushAsync();
                    if (snapshot.IsClosed)
                    {
                        return;
                    }
                }
            });

            using Socket socket = Client.Connect(server);
            for (int i = 0; i < 100; i++)
            {
                socket.Send("memories"u8);
                Check.Equal("memories", Encoding.ASCII.GetString(Client.ReadExactly(socket, 8)), $"round trip {i}");
            }
        });
    }

    // Each client sends 1 MiB in pieces of any size while it reads the answer, so both sides fill and wait in turn.
    private static void ManyMegabytes(Server server, int clients)
    {
        Threads.Run(clients, id =>
        {
            var payload = new byte[1 << 20];
            new Random(id).NextBytes(payload);
            using Socket socket = Client.Connect(server);

            var sender = new Background(() =>
            {
                var random = new Random(id + 1000);
                for (int sent = 0; sent < payload.Length;)
                {
                    int piece = Math.Min(random.Next(1, 64 * 1024), payload.Length - sent);
                    socket.Send(payload, sent, piece, SocketFlags.None);
                    sent += piece;
                }
            });
            byte[] echoed = Client.ReadExactly(socket, payload.Length);
            sender.Join();
            Check.True(echoed.AsSpan().SequenceEqual(payload), $"client {id} got different bytes back");
        });
    }
}
