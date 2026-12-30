using Aspire.GatewaySimulators;

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection("Gateway").Get<GatewayOptions>() ?? new();
if (!options.RequireClientCertificate || string.IsNullOrWhiteSpace(options.TrustedClientCertificate))
{
    throw new InvalidOperationException("The sample backend requires an authenticated, pinned gateway.");
}

using var tls = new GatewayTls();
tls.Configure(builder, options);
GatewayRuntime.ConfigureTelemetry(builder);

var app = builder.Build();
GatewayRuntime.UseHealthListener(app);
app.MapGet("/identity", (HttpContext context) =>
{
    var keys = context.Request.Headers["X-Synthetic-Key"];
    if (keys.Count != 1 || !SyntheticKey.IsValid(keys[0]))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    return Results.Json(new
    {
        SyntheticKey = keys[0],
        Policy = context.Request.Headers["X-Policy-Applied"].ToString(),
        Query = context.Request.QueryString.Value,
        Path = context.Request.Path.Value
    });
});
await app.RunAsync();
