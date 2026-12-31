#!/usr/bin/env bash
# Exercise the exact local image tags through real HTTPS requests, without an AppHost.
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
cd "$root"
version="${1:?Specify the locally built simulator image version}"
reports="${2:?Specify an output directory}"
mkdir -p "$reports"
reports="$(cd "$reports" && pwd)"
work="$(mktemp -d)"
network="synthetic-gateway-$(basename "$work" | tr '[:upper:]' '[:lower:]' | tr -cd '[:alnum:]')"
containers=()
cleanup() {
  local result=$?
  trap - EXIT
  if ((result != 0)); then
    # Synthetic data-plane logs only; never inspect environment variables or key files.
    for container in "${containers[@]}"; do docker logs --tail 80 "$container" >&2 || true; done
  fi
  for container in "${containers[@]}"; do docker rm -f "$container" >/dev/null 2>&1 || true; done
  docker network rm "$network" >/dev/null 2>&1 || true
  rm -rf "$work"
  exit "$result"
}
trap cleanup EXIT
mkdir "$work/appgw" "$work/apim" "$work/backend"
umask 077
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -sha256 -subj '/CN=Synthetic Release CA' \
  -addext 'basicConstraints=critical,CA:TRUE' -addext 'keyUsage=critical,keyCertSign,cRLSign' \
  -keyout "$work/ca.key" -out "$work/ca.pem" >/dev/null 2>&1

leaf() {
  local name="$1" eku="$2" san="$3" directory="$4"
  openssl req -new -newkey rsa:2048 -nodes -subj "/CN=$name" -keyout "$directory/$name.key" \
    -out "$work/$name.csr" >/dev/null 2>&1
  printf 'basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\nextendedKeyUsage=%s\nsubjectAltName=%s\n' \
    "$eku" "$san" > "$work/$name.ext"
  openssl x509 -req -in "$work/$name.csr" -CA "$work/ca.pem" -CAkey "$work/ca.key" \
    -CAcreateserial -CAserial "$work/ca.srl" -days 1 -sha256 -extfile "$work/$name.ext" \
    -out "$directory/$name.pem" >/dev/null 2>&1
}
leaf appgw serverAuth DNS:localhost "$work/appgw"
leaf apim serverAuth DNS:localhost "$work/apim"
leaf backend serverAuth DNS:synthetic-backend "$work/backend"
leaf client clientAuth DNS:synthetic-client "$work"
for component in appgw apim backend; do cp "$work/ca.pem" "$work/$component/ca.pem"; done
cp scripts/conformance/synthetic-appgw-topology.json "$work/appgw/topology.json"
cp scripts/conformance/synthetic-apim-policy.xml "$work/apim/policy.xml"
cp playground/GatewaySimulation/GatewaySimulation.AppHost/synthetic-waf-strict.json "$work/appgw/strict.json"
cp playground/GatewaySimulation/GatewaySimulation.AppHost/synthetic-waf-detection.json "$work/appgw/detection.json"

docker network create "$network" >/dev/null
docker build -f playground/GatewaySimulation/GatewaySimulation.Api/Dockerfile -t "aspire-gateway-release-fixture:$version" .
backend="$network-backend"
apim="$network-apim"
appgw="$network-appgw"
containers+=("$backend" "$apim" "$appgw")
docker run -d --name "$backend" --network "$network" --network-alias synthetic-backend \
  -v "$work/backend:/synthetic:ro" \
  -e Gateway__ServerCertificate=/synthetic/backend.pem -e Gateway__ServerKey=/synthetic/backend.key \
  -e SyntheticFixture__GatewayV2=true -e SyntheticFixture__Instance=synthetic-release \
  "aspire-gateway-release-fixture:$version" >/dev/null

docker run -d --name "$apim" --network "$network" -p 127.0.0.1::8443 \
  -v "$work/apim:/synthetic:ro" \
  -e Gateway__ServerCertificate=/synthetic/apim.pem -e Gateway__ServerKey=/synthetic/apim.key \
  -e Gateway__BackendAddress=https://synthetic-backend:8443 -e Gateway__BackendCa=/synthetic/ca.pem \
  -e Gateway__PolicyFile=/synthetic/policy.xml -e Gateway__RoutePrefix=/contract \
  "aspire-api-management-simulator:$version" >/dev/null

docker run -d --name "$appgw" --network "$network" -p 127.0.0.1::8443 \
  -v "$work/appgw:/synthetic:ro" \
  -e Gateway__ApplicationGateway__DefinitionFile=/synthetic/topology.json \
  "aspire-application-gateway-simulator:$version" >/dev/null

origin() {
  local binding
  binding="$(docker port "$1" 8443/tcp)"
  echo "https://localhost:${binding##*:}"
}
wait_ready() {
  local url="$1"
  shift
  for _ in {1..40}; do
    if curl --silent --fail --max-time 2 --cacert "$work/ca.pem" "$@" "$url" >/dev/null; then return; fi
    sleep 1
  done
  echo "Synthetic gateway did not become ready." >&2
  return 1
}
apim_url="$(origin "$apim")"
appgw_url="$(origin "$appgw")"
wait_ready "$appgw_url/ready" --cert "$work/client.pem" --key "$work/client.key"
wait_ready "$apim_url/contract/ready" -H 'X-Synthetic-Client: synthetic-allowed'

python3 scripts/conformance/compare_gateways.py --service application-gateway \
  --simulator-url "$appgw_url" --simulator-ca "$work/ca.pem" \
  --client-cert "$work/client.pem" --client-key "$work/client.key" | tee "$reports/application-gateway.json"
python3 scripts/conformance/compare_gateways.py --service api-management \
  --simulator-url "$apim_url" --simulator-ca "$work/ca.pem" | tee "$reports/api-management.json"
