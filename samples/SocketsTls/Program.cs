using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

// ─────────────────────────────────────────────────────────────────────────────────────────────
//  sockets-tls - the TLS pipes sample on System.Net.Sockets and SslStream: .NET's own TLS over
//  its own epoll engine, the baseline Boring's TLS is measured against. One 8 KiB answer per
//  request, requests counted by their blank line, as the TLS pipes sample does.
//
//  Knobs, from the environment: SOCKETS_PORT (18445), SOCKETS_BODY (8192).
// ─────────────────────────────────────────────────────────────────────────────────────────────

int port = Env("SOCKETS_PORT", 18445);
int bodyBytes = Env("SOCKETS_BODY", 8 * 1024);

byte[] body = new byte[bodyBytes];
"sockets-tls "u8.CopyTo(body);
for (int i = "sockets-tls "u8.Length; i < bodyBytes; i++)
{
    body[i] = (byte)('a' + (i % 26));
}
byte[] response = [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bodyBytes}\r\n\r\n"), .. body];

X509Certificate2 certificate = Certificate();
var authentication = new SslServerAuthenticationOptions
{
    ServerCertificateContext = SslStreamCertificateContext.Create(certificate, additionalCertificates: null),
    ApplicationProtocols = [SslApplicationProtocol.Http11],
    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
};

using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
listener.Listen(1024);
Console.WriteLine($"[sockets-tls] SslStream on System.Net.Sockets, {bodyBytes}-byte body. Listening on {listener.LocalEndPoint}");

using var stop = new ManualResetEventSlim();
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Set(); });
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Set(); });
_ = AcceptLoop();
stop.Wait();

async Task AcceptLoop()
{
    while (true)
    {
        Socket socket = await listener.AcceptAsync();
        socket.NoDelay = true;
        _ = Serve(socket);
    }
}

async Task Serve(Socket socket)
{
    byte[] buffer = new byte[16 * 1024];
    int held = 0;
    var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true));
    try
    {
        await ssl.AuthenticateAsServerAsync(authentication);
        while (true)
        {
            int n = await ssl.ReadAsync(buffer.AsMemory(held));
            if (n == 0)
            {
                return;
            }
            held += n;

            int answered = 0, consumed = 0;
            while (buffer.AsSpan(consumed, held - consumed).IndexOf("\r\n\r\n"u8) is int end and >= 0)
            {
                consumed += end + 4;
                answered++;
            }

            buffer.AsSpan(consumed, held - consumed).CopyTo(buffer);
            held -= consumed;
            for (int i = 0; i < answered; i++)
            {
                await ssl.WriteAsync(response);
            }
        }
    }
    catch (Exception e) when (e is IOException or AuthenticationException or SocketException)
    {
    }
    finally
    {
        await ssl.DisposeAsync();
    }
}

static X509Certificate2 Certificate()
{
    using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
    var names = new SubjectAlternativeNameBuilder();
    names.AddDnsName("localhost");
    names.AddIpAddress(IPAddress.Loopback);
    request.CertificateExtensions.Add(names.Build());
    using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), password: null);
}

static int Env(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : fallback;
