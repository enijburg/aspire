using Aspire.ApplicationGatewaySimulator.Features.Configuration;

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration.GetSection("Gateway:ApplicationGateway").Exists())
{
    await ApplicationGatewayRuntime.RunAsync(builder);
}
else
{
    await LegacyGateway.RunAsync(args);
}
