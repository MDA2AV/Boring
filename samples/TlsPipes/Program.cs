using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Boring;
using Boring.Tls;

// ─────────────────────────────────────────────────────────────────────────────────────────────
//  tls-pipes - ioxide's Playground/Tls/OpenSslPipes on Boring: TLS through TlsConnectionDualPipe,
//  BoringSSL both ways unless kTLS is asked for, one 8 KiB answer per request.
//
//      dotnet run -c Release --project samples/TlsPipes
//      curl -k https://127.0.0.1:18443/
//
//  Knobs, from the environment:
//      BORING_PORT                 18443
//      BORING_REACTORS             one per 16 cores
//      BORING_BODY                 8192 bytes: TLS cost is per byte, so a 2-byte "ok" would hide it
//      BORING_TLS_CERT / _KEY      PEM files; unset, a self-signed certificate made at start
//      BORING_KTLS                 0; 1 for kernel TLS transmit, 2 for transmit and receive
// ─────────────────────────────────────────────────────────────────────────────────────────────

ushort port = (ushort)Env("BORING_PORT", 18443);
int reactors = Env("BORING_REACTORS", Math.Max(1, Environment.ProcessorCount / 16));
int bodyBytes = Env("BORING_BODY", 8 * 1024);
int ktls = Env("BORING_KTLS", 0);

(string certificatePem, string keyPem) = Certificate();
TlsService tls = TlsService.Start(new TlsOptions
{
    CertificatePem = certificatePem,
    KeyPem = keyPem,
    Alpn = ["http/1.1"],
    KernelTx = ktls >= 1,
    KernelRx = ktls >= 2,
});

byte[] body = new byte[bodyBytes];
"boring-tls-pipes "u8.CopyTo(body);
for (int i = "boring-tls-pipes "u8.Length; i < bodyBytes; i++)
{
    body[i] = (byte)('a' + (i % 26));
}
byte[] response = [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bodyBytes}\r\n\r\n"), .. body];

var server = new Server(new ServerConfig
{
    ReactorCount = reactors,
    Tcp = new TcpOptions { Port = port, Address = IPAddress.Loopback },
})
{
    TcpHandle = async conn =>
    {
        TlsSession? session = null;
        TlsConnectionDualPipe? pipe = null;
        try
        {
            session = await tls.AcceptAsync(conn);
            pipe = new TlsConnectionDualPipe(conn, session, ownsSession: false);

            while (true)
            {
                ReadResult read = await pipe.Input.ReadAsync();
                int answered = 0;
                SequencePosition consumed = read.Buffer.Start;
                var reader = new SequenceReader<byte>(read.Buffer);
                while (reader.TryReadTo(out ReadOnlySequence<byte> _, "\r\n\r\n"u8, advancePastDelimiter: true))
                {
                    consumed = reader.Position;
                    answered++;
                }

                pipe.Input.AdvanceTo(consumed, read.Buffer.End);
                for (int n = 0; n < answered; n++)
                {
                    pipe.Output.Write(response);
                }
                if (answered > 0)
                {
                    await pipe.Output.FlushAsync();
                }
                if (read.IsCompleted || read.IsCanceled)
                {
                    return;
                }
            }
        }
        catch (Exception e)
        {
            pipe?.Output.Complete(e);
            Console.Error.WriteLine($"[boring tls-pipes] connection failed: {e.Message}");
        }
        finally
        {
            if (pipe is not null)
            {
                await pipe.DisposeAsync();
            }
            session?.Dispose();
        }
    },
};

server.Start();
Console.WriteLine($"[boring tls-pipes] {reactors} reactor(s), {bodyBytes}-byte body, tx={(ktls >= 1 ? "kernel" : "boringssl")}, " +
                  $"rx={(ktls >= 2 ? "kernel" : "boringssl")}. Listening on {server.EndPoint}");

using var stop = new ManualResetEventSlim();
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Set(); });
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Set(); });
stop.Wait();
server.Stop();
tls.Dispose();

static (string CertificatePem, string KeyPem) Certificate()
{
    string? certificatePath = Environment.GetEnvironmentVariable("BORING_TLS_CERT");
    string? keyPath = Environment.GetEnvironmentVariable("BORING_TLS_KEY");
    if (certificatePath is not null && keyPath is not null)
    {
        return (File.ReadAllText(certificatePath), File.ReadAllText(keyPath));
    }

    using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
    var names = new SubjectAlternativeNameBuilder();
    names.AddDnsName("localhost");
    names.AddIpAddress(IPAddress.Loopback);
    request.CertificateExtensions.Add(names.Build());
    using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    return (certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
}

static int Env(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : fallback;
