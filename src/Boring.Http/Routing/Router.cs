using System.Text;

namespace Boring.Http;

/// <summary>
/// The routes, tried most specific first: a literal segment before a parameter, a parameter before a catch-all. A path
/// that matches with no handler for the method is a 405; one that matches nothing, a 404.
/// </summary>
internal sealed class Router
{
    private readonly List<Route> _added = [];
    private Route[] _routes = [];

    /// <summary>The most parameters any route captures: what a request's <see cref="RouteValues"/> makes room for.</summary>
    public int MaxParameters { get; private set; }

    public IReadOnlyList<string> Patterns => _added.ConvertAll(r => r.Pattern);

    public void Add(string method, string pattern, RequestDelegate handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(handler);

        Route? route = _added.Find(r => r.Pattern == pattern);
        if (route is null)
        {
            route = new Route(pattern);
            _added.Add(route);
        }
        route.AddHandler(method.ToUpperInvariant(), handler);
    }

    /// <summary>Orders the routes once, before the first request.</summary>
    public void Freeze()
    {
        _routes = [.. _added.OrderBy(r => r.Precedence, StringComparer.Ordinal)];
        MaxParameters = _routes.Length == 0 ? 0 : _routes.Max(r => r.ParameterNames.Length);
    }

    /// <summary>
    /// The handler for <paramref name="method"/> on <paramref name="path"/>, its parameters captured into
    /// <paramref name="values"/>. Null when nothing handles it; <paramref name="allow"/> is then the methods of a route the
    /// path did match, or null when none did.
    /// </summary>
    public RequestDelegate? Find(ReadOnlySpan<byte> method, ReadOnlySpan<byte> path, RouteValues values, out string? allow)
    {
        allow = null;
        foreach (Route route in _routes)
        {
            if (!route.TryMatch(path, values.Captures))
            {
                continue;
            }

            RequestDelegate? handler = route.Handler(method);
            if (handler is not null)
            {
                values.Route = route;
                return handler;
            }
            allow ??= route.Allow;
        }
        return null;
    }
}

internal sealed class Route
{
    private enum Kind : byte { Literal, Parameter, CatchAll }

    private readonly record struct Segment(Kind Kind, byte[] Literal, int Parameter);

    private readonly Segment[] _segments;
    private (byte[] Method, RequestDelegate Handler)[] _handlers = [];
    private RequestDelegate? _get;

    public Route(string pattern)
    {
        if (!pattern.StartsWith('/'))
        {
            throw new ArgumentException($"A route pattern starts with '/': \"{pattern}\".", nameof(pattern));
        }

        Pattern = pattern;
        var segments = new List<Segment>();
        var names = new List<string>();
        string[] parts = pattern.Length == 1 ? [] : pattern[1..].TrimEnd('/').Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length > 2 && part[0] == '{' && part[^1] == '}')
            {
                bool catchAll = part[1] == '*';
                string name = part[(catchAll ? 2 : 1)..^1];
                if (name.Length == 0 || names.Contains(name))
                {
                    throw new ArgumentException($"Route parameters need distinct names: \"{pattern}\".", nameof(pattern));
                }
                if (catchAll && i != parts.Length - 1)
                {
                    throw new ArgumentException($"A catch-all parameter comes last: \"{pattern}\".", nameof(pattern));
                }
                segments.Add(new Segment(catchAll ? Kind.CatchAll : Kind.Parameter, [], names.Count));
                names.Add(name);
            }
            else if (part.Length == 0 || part.Contains('{') || part.Contains('}'))
            {
                throw new ArgumentException($"Unsupported route segment \"{part}\" in \"{pattern}\".", nameof(pattern));
            }
            else
            {
                segments.Add(new Segment(Kind.Literal, Encoding.UTF8.GetBytes(part), -1));
            }
        }

        _segments = [.. segments];
        ParameterNames = [.. names];
        // The end of a pattern sorts after a parameter and before a catch-all, which also matches nothing at all.
        Precedence = string.Concat(_segments.Select(s => s.Kind switch { Kind.Literal => '0', Kind.Parameter => '1', _ => '3' })) + "2";
    }

    public string Pattern { get; }

    public string[] ParameterNames { get; }

    /// <summary>Sorts literal before parameter before catch-all, segment by segment.</summary>
    public string Precedence { get; }

    public string Allow { get; private set; } = "";

    public void AddHandler(string method, RequestDelegate handler)
    {
        if (_handlers.Any(h => h.Method.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(method))))
        {
            throw new InvalidOperationException($"{method} {Pattern} is mapped twice.");
        }
        _handlers = [.. _handlers, (Encoding.ASCII.GetBytes(method), handler)];
        if (method == "GET")
        {
            _get = handler;
        }
        Allow = string.Join(", ", _handlers.Select(h => Encoding.ASCII.GetString(h.Method)));
    }

    /// <summary>The handler for a method; a HEAD with no handler of its own is served by GET's, without the body.</summary>
    public RequestDelegate? Handler(ReadOnlySpan<byte> method)
    {
        foreach ((byte[] m, RequestDelegate handler) in _handlers)
        {
            if (method.SequenceEqual(m))
            {
                return handler;
            }
        }
        return method.SequenceEqual("HEAD"u8) ? _get : null;
    }

    /// <summary>Whether the path, as sent, fits the pattern; literals compare without case, and one trailing slash is ignored.</summary>
    public bool TryMatch(ReadOnlySpan<byte> path, (int Start, int Length)[] captures)
    {
        int end = path.Length;
        if (end > 1 && path[end - 1] == '/')
        {
            end--;
        }

        int pos = 1;
        bool exhausted = end <= 1;
        foreach (Segment segment in _segments)
        {
            if (segment.Kind == Kind.CatchAll)
            {
                captures[segment.Parameter] = exhausted ? (end, 0) : (pos, end - pos);
                return true;
            }
            if (exhausted)
            {
                return false;
            }

            int slash = path[pos..end].IndexOf((byte)'/');
            int next = slash < 0 ? end : pos + slash;
            ReadOnlySpan<byte> piece = path[pos..next];
            if (segment.Kind == Kind.Literal)
            {
                if (!Ascii.EqualsIgnoreCase(piece, segment.Literal))
                {
                    return false;
                }
            }
            else if (piece.IsEmpty)
            {
                return false;
            }
            else
            {
                captures[segment.Parameter] = (pos, piece.Length);
            }

            if (next >= end)
            {
                exhausted = true;
            }
            else
            {
                pos = next + 1;
            }
        }
        return exhausted;
    }
}
