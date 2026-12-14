using System.IO.Pipelines;
using System.Runtime.InteropServices;
using Boring.Tls;

namespace Boring.Http;

/// <summary>
/// An HTTP/1.1 application on Boring: routes and middleware, served by a Boring <see cref="Server"/>. Requests run on the
/// thread pool, one connection's requests one at a time and in order.
/// </summary>
/// <example>
/// <code>
/// var app = new HttpApp(new HttpOptions { Port = 8080 });
/// app.MapGet("/hello/{name}", ctx => ctx.Response.Text($"hello {ctx.Request.RouteValues.GetString("name")}"));
/// app.Run();
/// </code>
/// </example>
public sealed class HttpApp
{
    private readonly Router _router = new();
    private readonly List<MiddlewareDelegate> _middleware = [];
    private Server? _server;
    private TlsService? _tls;

    public HttpApp(HttpOptions? options = null) => Options = options ?? new HttpOptions();

    public HttpOptions Options { get; }

    /// <summary>The ports listened on once started, the plain one first, as bound.</summary>
    public IReadOnlyList<ushort> Ports => _server?.Ports ?? [];

    /// <summary>The route patterns mapped, in the order they were added.</summary>
    public IReadOnlyList<string> Routes => _router.Patterns;

    internal RequestDelegate Pipeline { get; private set; } = static _ => default;

    internal int RouteParameters => _router.MaxParameters;

    /// <summary>Adds a middleware; they run in the order they are added, around the routed handler.</summary>
    public HttpApp Use(MiddlewareDelegate middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        ThrowIfStarted();
        _middleware.Add(middleware);
        return this;
    }

    /// <summary>
    /// Routes <paramref name="method"/> requests whose path fits <paramref name="pattern"/>: literal segments,
    /// <c>{name}</c> parameters, and a last <c>{*name}</c> that takes the rest of the path.
    /// </summary>
    public HttpApp Map(string method, string pattern, RequestDelegate handler)
    {
        ThrowIfStarted();
        _router.Add(method, pattern, handler);
        return this;
    }

    public HttpApp MapGet(string pattern, RequestDelegate handler) => Map("GET", pattern, handler);

    public HttpApp MapPost(string pattern, RequestDelegate handler) => Map("POST", pattern, handler);

    public HttpApp MapPut(string pattern, RequestDelegate handler) => Map("PUT", pattern, handler);

    public HttpApp MapDelete(string pattern, RequestDelegate handler) => Map("DELETE", pattern, handler);

    public HttpApp MapPatch(string pattern, RequestDelegate handler) => Map("PATCH", pattern, handler);

    public HttpApp MapGet(string pattern, Action<HttpContext> handler) => MapGet(pattern, Sync(handler));

    public HttpApp MapPost(string pattern, Action<HttpContext> handler) => MapPost(pattern, Sync(handler));

    public HttpApp MapPut(string pattern, Action<HttpContext> handler) => MapPut(pattern, Sync(handler));

    public HttpApp MapDelete(string pattern, Action<HttpContext> handler) => MapDelete(pattern, Sync(handler));

    public HttpApp MapPatch(string pattern, Action<HttpContext> handler) => MapPatch(pattern, Sync(handler));

    /// <summary>Opens the listeners and starts serving. Mapping is closed from here on.</summary>
    public void Start()
    {
        ThrowIfStarted();
        if (Options.Tls is null != Options.TlsPort is null)
        {
            throw new InvalidOperationException("TlsPort and Tls are set together, or neither.");
        }
        if (Options.MaxRequestBodySize < 0 || Options.MaxRequestBodySize > Array.MaxLength / 2)
        {
            throw new InvalidOperationException($"MaxRequestBodySize must be between 0 and {Array.MaxLength / 2}.");
        }

        _router.Freeze();
        RequestDelegate pipeline = Dispatch;
        for (int i = _middleware.Count - 1; i >= 0; i--)
        {
            MiddlewareDelegate middleware = _middleware[i];
            RequestDelegate next = pipeline;
            pipeline = context => middleware(context, next);
        }
        Pipeline = pipeline;

        _tls = Options.Tls is null ? null : TlsService.Start(Options.Tls);
        var server = new Server(new ServerConfig
        {
            ReactorCount = Options.ReactorCount,
            DualStack = Options.DualStack,
            OnError = ReportError,
            Tcp = new TcpOptions
            {
                Port = Options.Port,
                ExtraPorts = Options.TlsPort is { } tlsPort ? [tlsPort] : [],
                Address = Options.Address,
                ReadTimeoutMs = Options.ReadTimeoutMs,
                SendTimeoutMs = Options.SendTimeoutMs,
                WriteSlabSize = Options.WriteBufferSize,
            },
        })
        {
            TcpHandle = ServeAsync,
        };

        // Set first: the ports are bound before the reactors start, and a handler reads them to tell TLS apart.
        _server = server;
        try
        {
            server.Start();
        }
        catch
        {
            _server = null;
            _tls?.Dispose();
            _tls = null;
            throw;
        }
    }

    /// <summary>Stops accepting, ends every connection, and waits up to 5 seconds for their requests to finish.</summary>
    public void Stop()
    {
        _server?.Stop();
        _tls?.Dispose();
    }

    /// <summary>Starts, serves until SIGINT or SIGTERM, then stops.</summary>
    public void Run()
    {
        Start();
        using var stop = new ManualResetEventSlim();
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Set(); });
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; stop.Set(); });
        stop.Wait();
        Stop();
    }

    internal void ReportError(Exception error)
    {
        if (Options.OnError is { } onError)
        {
            onError(error);
        }
        else
        {
            Console.Error.WriteLine($"[boring.http] {error}");
        }
    }

    private async Task ServeAsync(TcpConnection connection)
    {
        bool isTls = _tls is not null && connection.ListenerPort == _server!.Ports[1];
        TlsSession? session = null;
        TlsConnectionDualPipe? tlsPipe = null;
        try
        {
            IDuplexPipe pipe;
            if (isTls)
            {
                try
                {
                    session = await _tls!.AcceptAsync(connection);
                }
                catch (IOException)
                {
                    return;   // a handshake that failed or a peer that left during it: nothing to serve
                }
                pipe = tlsPipe = new TlsConnectionDualPipe(connection, session, ownsSession: false);
            }
            else
            {
                pipe = new TcpConnectionDualPipe(connection);
            }

            await new Http1Connection(this, pipe, isTls, connection.ListenerPort).ServeAsync();
        }
        finally
        {
            if (tlsPipe is not null)
            {
                await tlsPipe.DisposeAsync();
            }
            session?.Dispose();
        }
    }

    private ValueTask Dispatch(HttpContext context)
    {
        HttpRequest request = context.Request;
        request.RouteValues.Reset(request.Parsed.Path);
        RequestDelegate? handler = _router.Find(request.MethodBytes, request.RawPath, request.RouteValues, out string? allow);
        if (handler is not null)
        {
            return handler(context);
        }

        if (allow is not null)
        {
            context.Response.StatusCode = 405;
            context.Response.AddHeader("Allow", allow);
        }
        else
        {
            context.Response.StatusCode = 404;
        }
        return default;
    }

    private static RequestDelegate Sync(Action<HttpContext> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return context =>
        {
            handler(context);
            return default;
        };
    }

    private void ThrowIfStarted()
    {
        if (_server is not null)
        {
            throw new InvalidOperationException("The app has started: map and add middleware before Start.");
        }
    }
}
