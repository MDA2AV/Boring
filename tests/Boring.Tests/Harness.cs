using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Boring.Utils;

namespace Boring.Tests;

/// <summary>A test that can't run here, as kTLS without the kernel's tls module.</summary>
internal sealed class SkipException(string reason) : Exception(reason);

/// <summary>Runs each test on a thread of its own with a time limit, prints PASS, FAIL or SKIP, and exits non-zero on a failure.</summary>
internal sealed class Runner(string? filter)
{
    private int _passed, _failed, _skipped;

    public void Test(string name, Action body, int timeoutMs = 30_000)
    {
        if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Servers.TakeErrors();
        var clock = Stopwatch.StartNew();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception e)
            {
                failure = e;
            }
        }) { IsBackground = true, Name = "test" };
        thread.Start();
        if (!thread.Join(timeoutMs))
        {
            failure = new TimeoutException($"still running after {timeoutMs} ms");
        }

        // What a handler threw fails the test it ran in, unless the test took the errors to check them itself.
        failure ??= Servers.TakeUnexpectedError();
        Servers.StopAll();

        switch (failure)
        {
            case null:
                _passed++;
                Console.WriteLine($"PASS  {name} ({clock.ElapsedMilliseconds} ms)");
                break;
            case SkipException skip:
                _skipped++;
                Console.WriteLine($"SKIP  {name}: {skip.Message}");
                break;
            default:
                _failed++;
                Console.WriteLine($"FAIL  {name}: {failure.GetType().Name}: {failure.Message}");
                break;
        }
    }

    public int Finish()
    {
        Console.WriteLine();
        Console.WriteLine($"{_passed} passed, {_failed} failed, {_skipped} skipped");
        return _failed == 0 ? 0 : 1;
    }
}

/// <summary>Servers on 127.0.0.1 and a free port, stopped after each test, with what they report collected.</summary>
internal static class Servers
{
    private static readonly List<Server> s_running = [];
    private static readonly ConcurrentQueue<Exception> s_errors = new();
    private static readonly List<Action> s_afterStop = [];

    public static Server Start(Func<TcpConnection, Task> handler, int reactors = 1, int recvBuffer = 16 * 1024,
        int readTimeoutMs = 60_000, int sendTimeoutMs = 60_000, ushort[]? extraPorts = null)
    {
        var server = new Server(new ServerConfig
        {
            ReactorCount = reactors,
            RecvBufferSize = recvBuffer,
            OnError = s_errors.Enqueue,
            Tcp = new TcpOptions
            {
                Port = 0,
                ExtraPorts = extraPorts ?? [],
                Address = IPAddress.Loopback,
                ReadTimeoutMs = readTimeoutMs,
                SendTimeoutMs = sendTimeoutMs,
            },
        })
        {
            TcpHandle = handler,
        };
        server.Start();
        lock (s_running)
        {
            s_running.Add(server);
        }
        return server;
    }

    /// <summary>What the servers reported so far, taken.</summary>
    public static List<Exception> TakeErrors()
    {
        var errors = new List<Exception>();
        while (s_errors.TryDequeue(out Exception? error))
        {
            errors.Add(error);
        }
        return errors;
    }

    public static Exception? TakeUnexpectedError()
    {
        List<Exception> errors = TakeErrors();
        return errors.Count == 0 ? null : new Exception($"a server reported {errors.Count} error(s), the first: {errors[0]}");
    }

    /// <summary>Runs once this test's servers have stopped: a TLS service's disposal, which no handshake may outlive.</summary>
    public static void AfterStop(Action action)
    {
        lock (s_running)
        {
            s_afterStop.Add(action);
        }
    }

    public static void StopAll()
    {
        Server[] servers;
        Action[] after;
        lock (s_running)
        {
            servers = [.. s_running];
            after = [.. s_afterStop];
            s_running.Clear();
            s_afterStop.Clear();
        }
        foreach (Server server in servers)
        {
            server.Stop(TimeSpan.FromSeconds(2));
        }
        foreach (Action action in after)
        {
            action();
        }
        TakeErrors();
    }
}

internal static class Client
{
    public static Socket Connect(Server server, int timeoutMs = 10_000) => Connect(server.EndPoint!.Port, timeoutMs);

    public static Socket Connect(int port, int timeoutMs = 10_000)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveTimeout = timeoutMs,
            SendTimeout = timeoutMs,
        };
        socket.Connect(new IPEndPoint(IPAddress.Loopback, port));
        return socket;
    }

    /// <summary>A client with a small receive window: until it reads, the server's sends fill the socket and wait.</summary>
    public static Socket ConnectSmallWindow(Server server, int timeoutMs = 10_000)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveBufferSize = 16 * 1024,   // before the connect, which settles the window
            ReceiveTimeout = timeoutMs,
            SendTimeout = timeoutMs,
        };
        socket.Connect(server.EndPoint!);
        return socket;
    }

    public static byte[] ReadExactly(Socket socket, int count)
    {
        var bytes = new byte[count];
        ReadExactly(socket, bytes);
        return bytes;
    }

    public static void ReadExactly(Socket socket, Span<byte> into)
    {
        int got = 0;
        while (got < into.Length)
        {
            int n = socket.Receive(into[got..]);
            if (n == 0)
            {
                throw new IOException($"the server closed after {got} of {into.Length} bytes");
            }
            got += n;
        }
    }

    /// <summary>Whether the server ends the connection within the time, dropping whatever comes before the end.</summary>
    public static bool SeesEnd(Socket socket, int timeoutMs = 5_000)
    {
        socket.ReceiveTimeout = timeoutMs;
        var buffer = new byte[64 * 1024];
        try
        {
            while (socket.Receive(buffer) > 0)
            {
            }
            return true;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
        {
            return true;
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock)
        {
            return false;
        }
    }

    /// <summary>A TLS client over a fresh connection, trusting whatever certificate the server shows.</summary>
    public static SslStream ConnectTls(Server server, string host = "localhost", string[]? alpn = null,
        X509Certificate2? clientCertificate = null, Action<X509Certificate?>? seen = null)
    {
        Socket socket = Connect(server);
        var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = host,
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            {
                seen?.Invoke(certificate);
                return true;
            },
            ApplicationProtocols = alpn?.Select(a => new SslApplicationProtocol(a)).ToList(),
            ClientCertificates = clientCertificate is null ? null : [clientCertificate],
        };
        try
        {
            ssl.AuthenticateAsClientAsync(options).GetAwaiter().GetResult();
        }
        catch
        {
            ssl.Dispose();
            throw;
        }
        return ssl;
    }

    public static byte[] ReadExactly(Stream stream, int count)
    {
        var bytes = new byte[count];
        stream.ReadExactly(bytes);
        return bytes;
    }
}

/// <summary>Certificates made in the process: no files, nothing to expire between runs.</summary>
internal static class Certificates
{
    public sealed record Issued(string CertificatePem, string KeyPem, X509Certificate2 Certificate);

    public static Issued SelfSigned(string commonName, bool authority = false)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = Request(commonName, key, authority);
        X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return new Issued(certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem(), certificate);
    }

    /// <summary>A client certificate <paramref name="authority"/> issued, with its key, loaded the way SslStream wants it.</summary>
    public static X509Certificate2 IssueClient(Issued authority, string commonName)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = Request(commonName, key, authority: false);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], critical: false));

        using ECDsa issuerKey = ECDsa.Create();
        issuerKey.ImportFromPem(authority.KeyPem);
        X509Certificate2 issuer = X509Certificate2.CreateFromPem(authority.CertificatePem, authority.KeyPem);
        X509Certificate2 certificate = request
            .Create(issuer, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMonths(6), RandomNumberGenerator.GetBytes(8))
            .CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), password: null);
    }

    private static CertificateRequest Request(string commonName, ECDsa key, bool authority)
    {
        var request = new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, critical: true));
        if (authority)
        {
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        }
        else
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(commonName);
            request.CertificateExtensions.Add(names.Build());
        }
        return request;
    }
}

/// <summary>A client thread whose failure surfaces at <see cref="Join"/> instead of ending the process.</summary>
internal sealed class Background
{
    private readonly Thread _thread;
    private Exception? _error;

    public Background(Action body)
    {
        _thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception e)
            {
                _error = e;
            }
        }) { IsBackground = true };
        _thread.Start();
    }

    public void Join(int timeoutMs = 20_000)
    {
        if (!_thread.Join(timeoutMs))
        {
            throw new TimeoutException("a client thread hung");
        }
        if (_error is not null)
        {
            throw new Exception($"a client thread failed: {_error.Message}", _error);
        }
    }
}

internal static class Threads
{
    /// <summary>Runs <paramref name="count"/> client threads to the end and fails with the first that failed.</summary>
    public static void Run(int count, Action<int> body, int timeoutMs = 20_000)
    {
        var clients = Enumerable.Range(0, count).Select(id => new Background(() => body(id))).ToList();
        foreach (Background client in clients)
        {
            client.Join(timeoutMs);
        }
    }
}

internal static class Check
{
    public static void True(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"{what}: expected {expected}, got {actual}");
        }
    }

    public static void Eventually(Func<bool> condition, string message, int timeoutMs = 5_000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new Exception(message);
            }
            Thread.Sleep(5);
        }
    }

    public static void Throws<TException>(Action action, string what) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new Exception($"{what}: expected {typeof(TException).Name}");
    }
}

internal static class Handlers
{
    /// <summary>Sends back whatever arrives, through the raw API: items, then one flush per read.</summary>
    public static async Task Echo(TcpConnection connection)
    {
        while (true)
        {
            RecvSnapshot snapshot = await connection.ReadAsync();
            while (connection.TryGetItem(snapshot, out SpscRecvRing.Item item))
            {
                connection.Write(item.AsSpan());
                connection.ReturnBuffer(in item);
            }
            await connection.FlushAsync();
            if (snapshot.IsClosed)
            {
                return;
            }
        }
    }

    /// <summary>Sends back whatever arrives, through a pipe.</summary>
    public static async Task PipeEcho(TcpConnection connection)
    {
        var pipe = new TcpConnectionDualPipe(connection);
        await EchoThrough(pipe.Input, pipe.Output);
        pipe.Input.Complete();
        pipe.Output.Complete();
    }

    public static async Task EchoThrough(PipeReader input, PipeWriter output)
    {
        while (true)
        {
            ReadResult result = await input.ReadAsync();
            foreach (ReadOnlyMemory<byte> segment in result.Buffer)
            {
                output.Write(segment.Span);
            }
            input.AdvanceTo(result.Buffer.End);
            await output.FlushAsync();
            if (result.IsCompleted)
            {
                return;
            }
        }
    }

    /// <summary>Answers each line with its length, through a pipe that holds a partial line until the rest arrives.</summary>
    public static async Task Lines(TcpConnection connection)
    {
        var pipe = new TcpConnectionDualPipe(connection);
        while (true)
        {
            ReadResult result = await pipe.Input.ReadAsync();
            ReadOnlySequence<byte> buffer = result.Buffer;
            bool answered = false;
            while (buffer.PositionOf((byte)'\n') is { } end)
            {
                long length = buffer.Slice(0, end).Length;
                length.TryFormat(pipe.Output.GetSpan(20), out int written);
                pipe.Output.Advance(written);
                pipe.Output.Write("\n"u8);
                buffer = buffer.Slice(buffer.GetPosition(1, end));
                answered = true;
            }

            pipe.Input.AdvanceTo(buffer.Start, buffer.End);
            if (answered)
            {
                await pipe.Output.FlushAsync();
            }
            if (result.IsCompleted)
            {
                break;
            }
        }
        pipe.Input.Complete();
        pipe.Output.Complete();
    }
}
