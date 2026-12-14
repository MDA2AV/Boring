namespace Boring.Http;

/// <summary>One request and its answer. A connection reuses its context from one request to the next.</summary>
public sealed class HttpContext
{
    private Dictionary<object, object?>? _items;

    internal HttpContext(int routeParameters, bool isTls, ushort localPort)
    {
        Request = new HttpRequest(routeParameters);
        Response = new HttpResponse();
        IsTls = isTls;
        LocalPort = localPort;
    }

    public HttpRequest Request { get; }

    public HttpResponse Response { get; }

    /// <summary>Whether the request came over TLS.</summary>
    public bool IsTls { get; }

    /// <summary>The port the connection came in on.</summary>
    public ushort LocalPort { get; }

    /// <summary>State for this request only, shared between middleware and the handler.</summary>
    public IDictionary<object, object?> Items => _items ??= [];

    internal void Reset()
    {
        Request.Reset();
        Response.Reset();
        _items = null;
    }

    /// <summary>The connection ended: the parser's pooled lists go back.</summary>
    internal void Release()
    {
        Response.Reset();
        Request.Parsed.Dispose();
    }
}
