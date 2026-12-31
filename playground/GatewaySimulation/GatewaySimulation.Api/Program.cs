using Aspire.GatewaySimulators;
using GatewaySimulation.Api;

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection("Gateway").Get<GatewayListenerOptions>() ?? new();
var gatewayFixture = builder.Configuration.GetValue<bool>("SyntheticFixture:GatewayV2");
if (!gatewayFixture && (!options.RequireClientCertificate || string.IsNullOrWhiteSpace(options.TrustedClientCertificate)))
{
    throw new InvalidOperationException("The sample backend requires an authenticated, pinned gateway.");
}

using var tls = new GatewayTls();
tls.Configure(builder, options);
GatewayRuntime.ConfigureTelemetry(builder);

var app = builder.Build();
GatewayRuntime.UseHealthListener(app);
if (gatewayFixture)
{
    GatewayV2Fixture.Map(app);
    await app.RunAsync();
    return;
}
app.MapGet("/identity", (HttpContext context) =>
{
    // The sample backend authorizes against its own identity header, not the ingress name.
    var keys = context.Request.Headers["X-Backend-Key"];
    if (keys.Count != 1 || !SyntheticKey.IsValid(keys[0]))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    return Results.Json(new
    {
        SyntheticKey = context.Request.Headers["X-Synthetic-Key"].ToString(),
        BackendKey = keys[0],
        Policy = context.Request.Headers["X-Policy-Applied"].ToString(),
        Query = context.Request.QueryString.Value,
        Path = context.Request.Path.Value
    });
});
SyntheticPolicyFixtures.Map(app);
await app.RunAsync();
