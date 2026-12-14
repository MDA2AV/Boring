using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Boring.Tls;
using Glyph11.Parser;

namespace Boring.Http.Tests;

/// <summary>Runs each test on a thread of its own with a time limit, prints PASS or FAIL, and exits non-zero on a failure.</summary>
internal sealed class Runner(string? filter)
{
    private int _passed, _failed;

    public void Test(string name, Action body, int timeoutMs = 30_000)
    {
        if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Apps.TakeErrors();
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
        failure ??= Apps.TakeUnexpectedError();
        Apps.StopAll();

        if (failure is null)
        {
            _passed++;
            Console.WriteLine($"PASS  {name} ({clock.ElapsedMilliseconds} ms)");
        }
        else
        {
            _failed++;
            Console.WriteLine($"FAIL  {name}: {failure.GetType().Name}: {failure.Message}");
        }
    }

    public int Finish()
    {
        Console.WriteLine();
        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }
}

/// <summary>Apps on 127.0.0.1 and a free port, stopped after each test, with what they report collected.</summary>
internal static class Apps
{
    private static readonly List<HttpApp> s_running = [];
    private static readonly ConcurrentQueue<Exception> s_errors = new();

    public static HttpApp Start(Action<HttpApp> configure, int readTimeoutMs = 60_000, long maxBody = 8 * 1024 * 1024,
        ParserLimits? limits = null, TlsOptions? tls = null)
    {
        var app = new HttpApp(new HttpOptions
        {
            Port = 0,
            Address = IPAddress.Loopback,
            ReactorCount = 1,
            ReadTimeoutMs = readTimeoutMs,
            MaxRequestBodySize = maxBody,
            Limits = limits ?? new HttpOptions().Limits,
            TlsPort = tls is null ? null : (ushort)0,
            Tls = tls,
            OnError = s_errors.Enqueue,
        });
        configure(app);
        app.Start();
        lock (s_running)
        {
            s_running.Add(app);
        }
        return app;
    }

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
        return errors.Count == 0 ? null : new Exception($"the app reported {errors.Count} error(s), the first: {errors[0]}");
    }

    public static void StopAll()
    {
        HttpApp[] apps;
        lock (s_running)
        {
            apps = [.. s_running];
            s_running.Clear();
        }
        foreach (HttpApp app in apps)
        {
            app.Stop();
        }
    }
}

internal sealed record Response(int Status, Dictionary<string, string> Headers, byte[] Body)
{
    public string Text => Encoding.UTF8.GetString(Body);

    public string? Header(string name) => Headers.GetValueOrDefault(name);
}

/// <summary>A client connection that writes raw bytes and reads answers one at a time.</summary>
internal sealed class Http : IDisposable
{
    private readonly Stream _stream;
    private readonly Socket _socket;
    private byte[] _buffer = new byte[64 * 1024];
    private int _start, _end;

    private Http(Socket socket, Stream stream)
    {
        _socket = socket;
        _stream = stream;
    }

    public static Http Connect(HttpApp app, int port = -1)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, ReceiveTimeout = 10_000 };
        socket.Connect(IPAddress.Loopback, port < 0 ? app.Ports[0] : port);
        return new Http(socket, new NetworkStream(socket, ownsSocket: false));
    }

    public static Http ConnectTls(HttpApp app)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, ReceiveTimeout = 10_000 };
        socket.Connect(IPAddress.Loopback, app.Ports[1]);
        var tls = new SslStream(new NetworkStream(socket, ownsSocket: false), false, (_, _, _, _) => true);
        tls.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ApplicationProtocols = [SslApplicationProtocol.Http11],
        });
        Check.Equal(SslApplicationProtocol.Http11, tls.NegotiatedApplicationProtocol, "ALPN");
        return new Http(socket, tls);
    }

    public void Send(string text) => Send(Encoding.ASCII.GetBytes(text));

    public void Send(byte[] bytes)
    {
        _stream.Write(bytes);
        _stream.Flush();
    }

    /// <summary>A GET for <paramref name="target"/>, read back.</summary>
    public Response Get(string target, string headers = "")
    {
        Send($"GET {target} HTTP/1.1\r\nHost: test\r\n{headers}\r\n");
        return Read();
    }

    /// <summary>One answer: its head, then as many body bytes as its Content-Length says (none for HEAD or a 1xx).</summary>
    public Response Read(bool head = false)
    {
        int end;
        while ((end = _buffer.AsSpan(_start, _end - _start).IndexOf("\r\n\r\n"u8)) < 0)
        {
            Fill();
        }

        string[] lines = Encoding.ASCII.GetString(_buffer, _start, end).Split("\r\n");
        _start += end + 4;
        int status = int.Parse(lines[0].Split(' ')[1]);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            headers[line[..colon]] = line[(colon + 1)..].Trim();
        }

        int length = head || status < 200 ? 0 : int.Parse(headers.GetValueOrDefault("Content-Length", "0"));
        while (_end - _start < length)
        {
            Fill();
        }
        byte[] body = _buffer.AsSpan(_start, length).ToArray();
        _start += length;
        return new Response(status, headers, body);
    }

    /// <summary>Whether the server ends the connection, with nothing more sent, within <paramref name="timeoutMs"/>.</summary>
    public bool SeesEnd(int timeoutMs = 5_000)
    {
        _socket.ReceiveTimeout = timeoutMs;
        try
        {
            return _start == _end && _stream.Read(new byte[1]) == 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void Fill()
    {
        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        if (_end == _buffer.Length)
        {
            Array.Resize(ref _buffer, _buffer.Length * 2);
        }
        int n = _stream.Read(_buffer, _end, _buffer.Length - _end);
        if (n == 0)
        {
            throw new IOException("the server closed the connection");
        }
        _end += n;
    }

    public void Dispose()
    {
        _stream.Dispose();
        _socket.Dispose();
    }
}

internal static class Certificates
{
    public static TlsOptions SelfSigned()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return new TlsOptions { CertificatePem = certificate.ExportCertificatePem(), KeyPem = key.ExportPkcs8PrivateKeyPem() };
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
}
