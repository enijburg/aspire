using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Tokens;
using Aspire.GatewaySimulators;

namespace GatewaySimulation.Api;

// Entirely fictional services; no external resource, production credential or product contract.
internal static class SyntheticPolicyFixtures
{
    internal static void Map(WebApplication app)
    {
        var exchangeKey = Key(app.Configuration["SyntheticFixture:ExchangeKey"]);
        if (app.Configuration.GetValue<bool>("SyntheticFixture:Enabled"))
        {
            var identityKey = Key(app.Configuration["SyntheticFixture:IdentityKey"]);
            var logs = new ConcurrentDictionary<Guid, string>();
            var partialResponses = new ConcurrentDictionary<Guid, TaskCompletionSource>();
            app.MapGet("/synthetic/large", (HttpContext http) =>
                http.Request.Headers["X-Synthetic-Product"].ToString() == "synthetic-product" &&
                http.Request.Headers["X-Synthetic-Api"].ToString() == "synthetic-stream-api"
                    ? Results.Text(new string('s', 1024 * 1024 + 64), "text/plain")
                    : Results.StatusCode(403));
            app.MapGet("/synthetic/fail", () => Results.StatusCode(503));
            app.MapGet("/synthetic/partial", async (HttpContext http) =>
            {
                if (!Guid.TryParse(http.Request.Headers["X-Synthetic-Stream-Id"].ToString(), out var id))
                {
                    http.Response.StatusCode = 400;
                    return;
                }
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!partialResponses.TryAdd(id, release))
                {
                    http.Response.StatusCode = 409;
                    return;
                }
                try
                {
                    http.Response.ContentLength = 1024;
                    await http.Response.WriteAsync("synthetic-partial");
                    await http.Response.Body.FlushAsync(http.RequestAborted);
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(15), http.RequestAborted);
                    http.Abort();
                }
                finally { partialResponses.TryRemove(id, out _); }
            });
            app.MapPost("/synthetic/partial/{id:guid}/abort", (Guid id) =>
                partialResponses.TryGetValue(id, out var release) && release.TrySetResult()
                    ? Results.Ok() : Results.NotFound());
            app.MapPost("/synthetic/token", (HttpContext http, JsonObject request) =>
            {
                if (http.Request.Headers["X-Synthetic-Subscription"].ToString() != "synthetic-access" ||
                    request["clientCode"]?.ToString() != "synthetic-client" ||
                    http.Request.Headers.ContainsKey("Authorization") ||
                    http.Request.Headers.ContainsKey("X-Synthetic-Key"))
                    return Results.StatusCode(403);
                if (request["scenario"]?.ToString() == "failure")
                    return Results.Text("not-json", "text/plain");
                var now = DateTime.UtcNow;
                var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                    "synthetic-token-issuer", "urn:synthetic:backend",
                    [new Claim("sub", "synthetic-client")], now.AddSeconds(-1), now.AddMinutes(5),
                    new SigningCredentials(exchangeKey, SecurityAlgorithms.HmacSha256)));
                return Results.Json(new { token });
            });
            app.MapPut("/synthetic/logs/{id:guid}", async (Guid id, HttpContext http) =>
            {
                if (!Valid(http, identityKey, "synthetic-identity-issuer", "urn:synthetic:collector", "synthetic-gateway"))
                    return Results.Unauthorized();
                using var reader = new StreamReader(http.Request.Body);
                var value = await reader.ReadToEndAsync(http.RequestAborted);
                if (value.Length > 1024 * 1024 || logs.Count >= 256)
                    return Results.StatusCode(507);
                logs[id] = value;
                return Results.StatusCode(201);
            });
            // Read-only assertion endpoint, reachable only using the pinned development peer.
            app.MapGet("/synthetic/logs/{id:guid}", (Guid id) =>
                logs.TryGetValue(id, out var value) ? Results.Text(value, "application/json") : Results.NotFound());
        }
        else
        {
            app.MapMethods("/synthetic/validate", ["POST", "PUT"], async (HttpContext http) =>
            {
                if (!SyntheticKey.IsValid(http.Request.Headers["X-Backend-Key"].ToString()))
                    return Results.StatusCode(403);
                using var reader = new StreamReader(http.Request.Body);
                return Results.Json(new { body = await reader.ReadToEndAsync(http.RequestAborted),
                    reference = http.Request.Headers["X-Synthetic-Operation-Reference"].ToString() });
            });
            app.MapMethods("/exchange", ["GET", "POST"], async (HttpContext http) =>
            {
                if (!Valid(http, exchangeKey, "synthetic-token-issuer", "urn:synthetic:backend", "synthetic-client") ||
                    http.Request.Headers.ContainsKey("X-Synthetic-Subscription"))
                    return Results.Unauthorized();
                using var reader = new StreamReader(http.Request.Body);
                var body = await reader.ReadToEndAsync(http.RequestAborted);
                return Results.Json(new
                {
                    client = "synthetic-client",
                    body,
                    subscriptionHeaderPresent = http.Request.Headers.ContainsKey("X-Synthetic-Subscription")
                });
            });
        }
    }

    private static SymmetricSecurityKey Key(string? path) => new(Convert.FromBase64String(
        File.ReadAllText(path ?? throw new InvalidOperationException("Synthetic key file is required.")).Trim()));

    private static bool Valid(HttpContext http, SecurityKey key, string issuer, string audience, string subject)
    {
        var header = http.Request.Headers.Authorization;
        if (header.Count != 1 || header[0] is not { } raw || !raw.StartsWith("Bearer ", StringComparison.Ordinal))
            return false;
        try
        {
            var principal = new JwtSecurityTokenHandler { MapInboundClaims = false }.ValidateToken(raw[7..],
                new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true, IssuerSigningKey = key, ValidateIssuer = true, ValidIssuer = issuer,
                    ValidateAudience = true, ValidAudience = audience, ValidateLifetime = true,
                    RequireExpirationTime = true, RequireSignedTokens = true, ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ClockSkew = TimeSpan.Zero
                }, out _);
            return principal.FindFirst("sub")?.Value == subject;
        }
        catch (SecurityTokenException) { return false; }
        catch (ArgumentException) { return false; }
    }
}
