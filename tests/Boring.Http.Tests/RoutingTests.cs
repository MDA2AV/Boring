namespace Boring.Http.Tests;

internal static class RoutingTests
{
    public static void Register(Runner runner)
    {
        runner.Test("routing: a literal beats a parameter and a parameter a catch-all, in whatever order they were mapped", () =>
        {
            HttpApp app = Apps.Start(a =>
            {
                a.MapGet("/files/{*path}", ctx => ctx.Response.Text("rest:" + ctx.Request.RouteValues.GetString("path")));
                a.MapGet("/users/{id}", ctx => ctx.Response.Text("user:" + ctx.Request.RouteValues.GetString("id")));
                a.MapGet("/users/me", ctx => ctx.Response.Text("me"));
                a.MapGet("/", ctx => ctx.Response.Text("root"));
            });
            using Http http = Http.Connect(app);
            Check.Equal("me", http.Get("/users/me").Text, "/users/me");
            Check.Equal("user:42", http.Get("/users/42").Text, "/users/42");
            Check.Equal("user:a b", http.Get("/users/a%20b").Text, "a parameter, decoded");
            Check.Equal("me", http.Get("/USERS/me/").Text, "literals ignore case and one trailing slash");
            Check.Equal("rest:a/b/c.txt", http.Get("/files/a/b/c.txt").Text, "a catch-all");
            Check.Equal("rest:", http.Get("/files").Text, "an empty catch-all");
            Check.Equal("root", http.Get("/").Text, "/");
            Check.Equal(404, http.Get("/users").Status, "/users");
            Check.Equal(404, http.Get("/users/1/2").Status, "/users/1/2");
        });

        runner.Test("routing: a path with no handler for the method is a 405 with Allow, and HEAD is GET without the body", () =>
        {
            HttpApp app = Apps.Start(a =>
            {
                a.MapGet("/thing", ctx => ctx.Response.Text("thing"));
                a.MapPut("/thing", ctx => ctx.Response.Text("put"));
            });
            using Http http = Http.Connect(app);
            http.Send("DELETE /thing HTTP/1.1\r\nHost: test\r\n\r\n");
            Response deleted = http.Read();
            Check.Equal(405, deleted.Status, "DELETE");
            Check.Equal("GET, PUT", deleted.Header("Allow"), "Allow");

            http.Send("HEAD /thing HTTP/1.1\r\nHost: test\r\n\r\n");
            Response head = http.Read(head: true);
            Check.Equal(200, head.Status, "HEAD");
            Check.Equal("5", head.Header("Content-Length"), "HEAD's Content-Length");
            // Read right only if no body bytes followed the HEAD's answer.
            Check.Equal("thing", http.Get("/thing").Text, "a GET after it, on the same connection");
        });

        runner.Test("routing: query parameters and route values parse and decode", () =>
        {
            HttpApp app = Apps.Start(a => a.MapGet("/sum/{x}", ctx =>
            {
                bool parsed = ctx.Request.RouteValues.TryGetInt64("x", out long x) & ctx.Request.Query.TryGetInt32("y", out int y);
                bool notNumber = !ctx.Request.Query.TryGetInt32("z", out _);
                ctx.Response.Text($"{parsed} {notNumber} {x + y} {ctx.Request.Query.GetString("name")} {ctx.Request.Path}");
            }));
            using Http http = Http.Connect(app);
            Check.Equal("True True 5 a b+c /sum/2", http.Get("/sum/2?y=3&z=x&name=a+b%2Bc").Text, "the answer");
        });

        runner.Test("routing: the same method and pattern mapped twice is refused, and so is mapping after Start", () =>
        {
            var app = new HttpApp();
            app.MapGet("/a", ctx => ctx.Response.Text("a"));
            Throws<InvalidOperationException>(() => app.MapGet("/a", ctx => ctx.Response.Text("again")), "a second GET /a");
            Throws<ArgumentException>(() => app.MapGet("a", ctx => { }), "a pattern without its leading slash");
            Throws<ArgumentException>(() => app.MapGet("/{*rest}/more", ctx => { }), "a catch-all that isn't last");

            HttpApp started = Apps.Start(a => a.MapGet("/b", ctx => { }));
            Throws<InvalidOperationException>(() => started.MapGet("/c", ctx => { }), "mapping after Start");
        });
    }

    private static void Throws<TException>(Action action, string what) where TException : Exception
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
