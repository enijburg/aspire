FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props NuGet.config ./
COPY src/Aspire.GatewaySimulators.Core/ src/Aspire.GatewaySimulators.Core/
COPY playground/GatewaySimulation/GatewaySimulation.Api/ playground/GatewaySimulation/GatewaySimulation.Api/
RUN dotnet publish playground/GatewaySimulation/GatewaySimulation.Api/GatewaySimulation.Api.csproj -c Release -o /app --no-self-contained
FROM mcr.microsoft.com/dotnet/aspnet:10.0
# Local test containers need to read owner-only, read-only bind-mounted keys.
USER root
WORKDIR /app
COPY --from=build /app .
EXPOSE 8443 8080
ENTRYPOINT ["dotnet", "GatewaySimulation.Api.dll"]
