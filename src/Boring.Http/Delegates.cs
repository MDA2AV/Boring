namespace Boring.Http;

/// <summary>Handles one request, on a thread pool thread.</summary>
public delegate ValueTask RequestDelegate(HttpContext context);

/// <summary>Runs around the rest of the pipeline: call <paramref name="next"/> to go on, or answer here and don't.</summary>
public delegate ValueTask MiddlewareDelegate(HttpContext context, RequestDelegate next);
