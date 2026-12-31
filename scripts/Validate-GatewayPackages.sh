#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
version=$(python3 -c 'import xml.etree.ElementTree as ET; print(ET.parse("Directory.Build.props").findtext(".//GatewaySimulatorVersion"))')
aspire_version=$(python3 -c 'import xml.etree.ElementTree as ET; print(next(p.attrib["Version"] for p in ET.parse("Directory.Packages.props").iter("PackageVersion") if p.attrib["Include"] == "Aspire.Hosting.AppHost"))')
output="${1:-}"
revision=$(git rev-parse HEAD)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/packages" "$work/consumer" "$work/reports"
for component in ApplicationGatewaySimulator ApiManagementSimulator; do
  dotnet pack "src/Aspire.Hosting.$component/Aspire.Hosting.$component.csproj" -c Release -o "$work/packages"
  test -f "$work/packages/Aspire.Hosting.$component.$version.nupkg"
done
docker build --label "org.opencontainers.image.revision=$revision" --label "org.opencontainers.image.version=$version" -f src/Aspire.ApplicationGatewaySimulator/Dockerfile -t "aspire-application-gateway-simulator:$version" .
docker build --label "org.opencontainers.image.revision=$revision" --label "org.opencontainers.image.version=$version" -f src/Aspire.ApiManagementSimulator/Dockerfile -t "aspire-api-management-simulator:$version" .
docker image inspect "aspire-application-gateway-simulator:$version" "aspire-api-management-simulator:$version" >/dev/null

cat > "$work/consumer/Consumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <RestoreAdditionalProjectSources>$work/packages</RestoreAdditionalProjectSources>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Aspire.Hosting.AppHost" Version="$aspire_version" />
    <PackageReference Include="Aspire.Hosting.ApplicationGatewaySimulator" Version="$version" />
    <PackageReference Include="Aspire.Hosting.ApiManagementSimulator" Version="$version" />
  </ItemGroup>
</Project>
EOF
cat > "$work/consumer/Program.cs" <<'EOF'
using Aspire.Hosting;
using Aspire.Hosting.ApplicationGatewaySimulator;
using Aspire.Hosting.ApiManagementSimulator;

var builder = DistributedApplication.CreateBuilder(args);
var apim = builder.AddApiManagementSimulator("apim").WithBackend("https://backend:8443");
builder.AddApplicationGatewaySimulator("appgw")
    .WithListener("secure", "synthetic.pem", "synthetic.key", authentication: "Strict", tlsPolicy: "synthetic-policy")
    .WithTlsPolicy("synthetic-policy", "AppGwSslPolicy20220101S")
    .WithListenerTrust("secure", "synthetic-ca.pem")
    .WithBackendDestination("apim", "primary", apim.GetEndpoint("https"))
    .WithBackendSettings("https", hostSelection: "BackendAddress")
    .WithRoutingRule("apim", "secure", 100, "apim", "https");
EOF
dotnet build "$work/consumer/Consumer.csproj" --nologo

# Exercise the packaged image pair through the checked-in contracts, not only a mock HTTP server.
bash scripts/conformance/qualify_local_gateways.sh "$version" "$work/reports"
python3 scripts/verify_gateway_release.py --packages "$work/packages" --reports "$work/reports"   --version "$version" --aspire-version "$aspire_version" --revision "$revision" > "$work/release-manifest.json"
cat "$work/release-manifest.json"

if [[ -n "$output" ]]; then
  mkdir -p "$output"
  if [[ -n "$(ls -A "$output")" ]]; then
    echo "Release evidence output directory must be empty." >&2
    exit 1
  fi
  cp -r "$work/packages" "$work/reports" "$work/release-manifest.json" "$output/"
fi
