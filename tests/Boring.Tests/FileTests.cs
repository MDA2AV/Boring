using System.Net.Sockets;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Boring.Tests;

internal static class FileTests
{
    public static void Register(Runner runner)
    {
        runner.Test("file: ReadFileAsync stages a file behind a header, and one flush sends both", () =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"boring-{Guid.NewGuid():N}.bin");
            byte[] content = new byte[300_000];
            new Random(3).NextBytes(content);
            File.WriteAllBytes(path, content);
            try
            {
                Server server = Servers.Start(async connection =>
                {
                    using SafeFileHandle file = File.OpenHandle(path);
                    int fd = (int)file.DangerousGetHandle();
                    connection.Write(Encoding.ASCII.GetBytes($"{content.Length}\n"));

                    long offset = 0;
                    while (offset < content.Length)
                    {
                        int read = await connection.ReadFileAsync(fd, 64 * 1024, offset);
                        Check.True(read > 0, $"ReadFileAsync returned {read} at {offset}");
                        offset += read;
                    }
                    await connection.FlushAsync();
                });

                using Socket socket = Client.Connect(server);
                string header = Encoding.ASCII.GetString(Client.ReadExactly(socket, 7));
                Check.Equal("300000\n", header, "the header");
                byte[] got = Client.ReadExactly(socket, content.Length);
                Check.True(got.AsSpan().SequenceEqual(content), "the file arrived different");
            }
            finally
            {
                File.Delete(path);
            }
        });

        runner.Test("file: one ReadFileAsync reads a whole file across many segments", () =>
        {
            // 4 KiB segments: 300,000 bytes take 74 of them, filled by one preadv.
            byte[] content = new byte[300_000];
            new Random(4).NextBytes(content);
            WithFile(content, path =>
            {
                var reads = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                Server server = Servers.Start(async connection =>
                {
                    using SafeFileHandle file = File.OpenHandle(path);
                    connection.Write("head"u8);
                    int read = await connection.ReadFileAsync((int)file.DangerousGetHandle(), content.Length, 0);
                    reads.SetResult(read);
                    await connection.FlushAsync();
                }, writeBuffer: 4096);

                using Socket socket = Client.Connect(server);
                byte[] got = Client.ReadExactly(socket, 4 + content.Length);
                Check.True(reads.Task.Wait(5000), "the handler never read");
                Check.Equal(content.Length, reads.Task.Result, "bytes the one read took");
                Check.True(got.AsSpan(0, 4).SequenceEqual("head"u8), "the head arrived different");
                Check.True(got.AsSpan(4).SequenceEqual(content), "the file arrived different");
            });
        });

        runner.Test("file: a read past what one preadv fills stops there, and the next call goes on", () =>
        {
            // 256-byte segments: one preadv fills 1,024 of them, 262,144 bytes, short of the file.
            byte[] content = new byte[300_000];
            new Random(5).NextBytes(content);
            WithFile(content, path =>
            {
                var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                Server server = Servers.Start(async connection =>
                {
                    using SafeFileHandle file = File.OpenHandle(path);
                    int fd = (int)file.DangerousGetHandle();
                    long offset = 0;
                    while (offset < content.Length)
                    {
                        int read = await connection.ReadFileAsync(fd, content.Length - (int)offset, offset);
                        Check.True(read > 0, $"ReadFileAsync returned {read} at {offset}");
                        first.TrySetResult(read);
                        offset += read;
                    }
                    await connection.FlushAsync();
                }, writeBuffer: 256);

                using Socket socket = Client.Connect(server);
                byte[] got = Client.ReadExactly(socket, content.Length);
                Check.True(first.Task.Wait(5000), "the handler never read");
                Check.Equal(1024 * 256, first.Task.Result, "bytes the first read took");
                Check.True(got.AsSpan().SequenceEqual(content), "the file arrived different");
            });
        });

        runner.Test("file: a failed read, or one at the end of the file, stages nothing and keeps no segment", () =>
        {
            WithFile(new byte[100], path =>
            {
                var results = new TaskCompletionSource<(int Failed, int AtEnd, int Held, int HeldAfter)>(TaskCreationOptions.RunContinuationsAsynchronously);
                Server server = Servers.Start(async connection =>
                {
                    using SafeFileHandle file = File.OpenHandle(path);
                    connection.Write("x"u8);
                    int held = connection.WriteBytesHeld;
                    int failed = await connection.ReadFileAsync(-1, 100_000, 0);
                    int atEnd = await connection.ReadFileAsync((int)file.DangerousGetHandle(), 100_000, 100);
                    results.SetResult((failed, atEnd, held, connection.WriteBytesHeld));
                    await connection.FlushAsync();
                });

                using Socket socket = Client.Connect(server);
                byte[] got = Client.ReadExactly(socket, 1);
                Check.True(results.Task.Wait(5000), "the handler never read");
                (int failed, int atEnd, int held, int heldAfter) = results.Task.Result;
                Check.Equal(-9, failed, "what a read of a bad descriptor returned (-EBADF)");
                Check.Equal(0, atEnd, "what a read at the end of the file returned");
                Check.Equal(held, heldAfter, "bytes held after the two reads that staged nothing");
                Check.Equal((byte)'x', got[0], "what was sent");
                socket.ReceiveTimeout = 5000;
                Check.Equal(0, socket.Receive(new byte[1]), "bytes before the FIN after the one staged");
            });
        });

        runner.Test("file: ReadFileAsync on a closed connection returns -EPIPE", () =>
        {
            var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Server server = Servers.Start(async connection =>
            {
                connection.Abort();
                result.SetResult(await connection.ReadFileAsync(0, 16, 0));
            });

            using Socket socket = Client.Connect(server);
            Check.True(result.Task.Wait(5000), "the handler never ran");
            Check.Equal(-32, result.Task.Result, "what ReadFileAsync returned");
        });
    }

    // A temporary file holding content, deleted after body.
    private static void WithFile(byte[] content, Action<string> body)
    {
        string path = Path.Combine(Path.GetTempPath(), $"boring-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, content);
        try
        {
            body(path);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
