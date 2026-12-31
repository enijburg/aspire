using System.Net.WebSockets;

namespace GatewaySimulation.Api;

internal static class GatewayV2Fixture
{
    internal static void Map(WebApplication app)
    {
        var healthy = 1;
        app.UseWebSockets();
        app.MapPost("/synthetic-body", EchoBodyAsync);
        app.MapPost("/synthetic-detection/body", EchoBodyAsync);
        app.MapGet("/synthetic-backend-error", (HttpContext context) =>
        {
            SetSyntheticCookies(context);
            return Results.Text("Synthetic backend error.", statusCode: 502);
        });
        app.MapGet("/synthetic-affinity-cookie", (HttpContext context) =>
        {
            SetSyntheticCookies(context);
            return Results.Ok();
        });
        app.MapGet("/synthetic-drain-stream", async (HttpContext context) =>
        {
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("synthetic-start", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await Task.Delay(TimeSpan.FromSeconds(8), context.RequestAborted);
            await context.Response.WriteAsync("synthetic-end", context.RequestAborted);
        });
        app.MapGet("/synthetic-ws", async (HttpContext context) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[4096];
            while (socket.State == WebSocketState.Open)
            {
                var message = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
                if (message.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "synthetic-close", context.RequestAborted);
                    break;
                }
                await socket.SendAsync(buffer.AsMemory(0, message.Count), message.MessageType, message.EndOfMessage,
                    context.RequestAborted);
            }
        });
        app.MapGet("/synthetic-health", () => Volatile.Read(ref healthy) == 1
            ? Results.Text("synthetic-ready") : Results.StatusCode(503));
        app.MapPut("/synthetic-health/{value:int}", (int value) =>
        {
            Volatile.Write(ref healthy, value == 1 ? 1 : 0);
            return Results.NoContent();
        });
        app.MapGet("/synthetic-slow", async (HttpContext context) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(4), context.RequestAborted);
            return Results.Ok();
        });
        app.MapGet("/{**path}", (HttpContext context) =>
        {
            context.Response.Headers["X-Synthetic-Response"] = "synthetic-origin";
            return Results.Json(new
            {
                instance = app.Configuration["SyntheticFixture:Instance"],
                path = context.Request.Path.Value,
                query = context.Request.QueryString.Value,
                host = context.Request.Host.Value,
                protocol = context.Request.Protocol,
                originalHost = context.Request.Headers["X-Original-Host"].ToString(),
                originalUrl = context.Request.Headers["X-Original-URL"].ToString(),
                trace = context.Request.Headers["X-AppGW-Trace-Id"].ToString(),
                forwarded = context.Request.Headers["X-Forwarded-For"].ToString(),
                verified = context.Request.Headers["X-Synthetic-Verification"].ToString(),
                subject = context.Request.Headers["X-Synthetic-Subject"].ToString(),
                certificateKey = context.Request.Headers["X-Synthetic-Certificate-Key"].ToString()
            });
        });
    }

    private static void SetSyntheticCookies(HttpContext context)
    {
        context.Response.Cookies.Append("ApplicationGatewayAffinity", "synthetic-spoof");
        context.Response.Cookies.Append("applicationgatewayaffinitycors", "synthetic-spoof");
        context.Response.Cookies.Append("SyntheticApplication", "synthetic-value");
    }

    private static async Task EchoBodyAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(await reader.ReadToEndAsync(context.RequestAborted), context.RequestAborted);
    }
}
