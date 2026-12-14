using System.Net.Sockets;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Boring.Tests;

internal static class FileTests
{
    public static void Register(Runner runner)
    {
        runner.Test("file: ReadFileAsync puts a file behind a header in the write buffer, and one flush sends both", () =>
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
                        connection.AdvanceWrite(read);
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
}
