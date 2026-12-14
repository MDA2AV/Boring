using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Boring.Http.Tests;

internal static class MiddlewareTests
{
    public static void Register(Runner runner)
    {
        runner.Test("middleware: runs in the order added, around the handler, and can answer without calling next", () =>
        {
            HttpApp app = Apps.Start(a =>
            {
                a.Use(async (ctx, next) =>
                {
                    ctx.Items["trace"] = "outer>";
                    await next(ctx);
                    ctx.Response.AddHeader("X-Trace", (string)ctx.Items["trace"]! + "<outer");
                });
                a.Use((ctx, next) =>
                {
                    if (ctx.Request.Headers.Contains("X-Stop"))
                    {
                        ctx.Response.Text("stopped", 403);
                        return default;
                    }
                    ctx.Items["trace"] += "inner>";
                    return next(ctx);
                });
                a.MapGet("/", ctx =>
                {
                    ctx.Items["trace"] += "handler";
                    ctx.Response.Text("ok");
                });
            });
            using Http http = Http.Connect(app);
            Response through = http.Get("/");
            Check.Equal("ok", through.Text, "the handler's answer");
            Check.Equal("outer>inner>handler<outer", through.Header("X-Trace"), "the order");

            Response stopped = http.Get("/", "X-Stop: 1\r\n");
            Check.Equal(403, stopped.Status, "short-circuited");
            Check.Equal("outer><outer", stopped.Header("X-Trace"), "the outer one still ran around it");
            Check.Equal(404, http.Get("/nowhere").Status, "middleware runs before the 404 too");
        });

        runner.Test("errors: a throw is a 500 reported to OnError, an HttpStatusException its own status, and the connection serves on", () =>
        {
            HttpApp app = Apps.Start(a =>
            {
                a.MapGet("/throw", ctx =>
                {
                    ctx.Response.Text("half an answer");
                    throw new InvalidOperationException("boom");
                });
                a.MapGet("/throw-later", async ctx =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("later");
                });
                a.MapGet("/teapot", ctx => throw new HttpStatusException(418));
                a.MapGet("/crlf", ctx => ctx.Response.AddHeader("X-Bad", "a\r\nInjected: yes"));
                a.MapGet("/", ctx => ctx.Response.Text("ok"));
            });
            using Http http = Http.Connect(app);
            Response thrown = http.Get("/throw");
            Check.Equal(500, thrown.Status, "a throw");
            Check.Equal(0, thrown.Body.Length, "what it wrote before is dropped");
            Check.Equal(500, http.Get("/throw-later").Status, "a throw after an await");
            Check.Equal(418, http.Get("/teapot").Status, "HttpStatusException");
            Response crlf = http.Get("/crlf");
            Check.Equal(500, crlf.Status, "a header with CR LF is refused");
            Check.True(crlf.Header("Injected") is null, "nothing injected");
            Check.Equal("ok", http.Get("/").Text, "the same connection, after all of them");

            List<Exception> errors = Apps.TakeErrors();
            Check.Equal(3, errors.Count, "errors reported (not the HttpStatusException)");
        });

        runner.Test("json: typed bodies and documents round-trip, and a body that isn't JSON is a 400", () =>
        {
            HttpApp app = Apps.Start(a =>
            {
                a.MapPost("/point", ctx =>
                {
                    Point point = ctx.Request.ReadJson(TestJson.Default.Point)!;
                    ctx.Response.Json(point with { X = point.X + 1 }, TestJson.Default.Point);
                });
                a.MapPost("/node", ctx =>
                {
                    JsonNode node = ctx.Request.ReadJsonNode()!;
                    node["seen"] = true;
                    ctx.Response.Json(node);
                });
            });
            using Http http = Http.Connect(app);
            http.Send(Post("/point", "{\"x\":1,\"y\":2}"));
            Response point = http.Read();
            Check.Equal("{\"x\":2,\"y\":2}", point.Text, "typed");
            Check.Equal("application/json", point.Header("Content-Type"), "Content-Type");

            http.Send(Post("/node", "{\"big\":9007199254740991}"));
            Check.Equal("{\"big\":9007199254740991,\"seen\":true}", http.Read().Text, "a document, its integer as it came");

            http.Send(Post("/node", "{nope"));
            Check.Equal(400, http.Read().Status, "not JSON");
        });
    }

    private static string Post(string target, string json) =>
        $"POST {target} HTTP/1.1\r\nHost: test\r\nContent-Type: application/json\r\nContent-Length: {System.Text.Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}";
}

internal sealed record Point(int X, int Y);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Point))]
internal sealed partial class TestJson : JsonSerializerContext;
