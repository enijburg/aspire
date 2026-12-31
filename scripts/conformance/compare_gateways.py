"""Opt-in synthetic HTTPS differential contract checks; no Azure provisioning."""
import argparse
import http.client
import json
import ssl
import sys
from pathlib import Path
from urllib.parse import urlsplit

MANIFESTS = {
    "application-gateway": Path(__file__).with_name("application_gateway_synthetic.json"),
    "api-management": Path(__file__).with_name("api_management_synthetic.json"),
}
MAX_RESPONSE_BYTES = 1024 * 1024


def endpoint(value):
    try:
        parsed = urlsplit(value)
        if (parsed.scheme != "https" or not parsed.hostname
                or parsed.username is not None or parsed.password is not None
                or parsed.path not in ("", "/") or parsed.query or parsed.fragment
                or parsed.port == 0):
            raise ValueError()
        return parsed.hostname, parsed.port or 443
    except ValueError:
        raise argparse.ArgumentTypeError("Specify an HTTPS origin without credentials, path or query.") from None


def observe(origin, ca, client_cert, client_key, case):
    connection = None
    try:
        context = ssl.create_default_context(cafile=ca)
        version = case.get("tls")
        if version:
            context.minimum_version = context.maximum_version = getattr(ssl.TLSVersion, version)
        if client_cert:
            context.load_cert_chain(client_cert, client_key)
        connection = http.client.HTTPSConnection(*origin, context=context, timeout=15)
        try:
            connection.connect()
        except ssl.SSLCertVerificationError:
            return {"error": "CertificateVerificationFailed"}
        except ssl.SSLError:
            return {"handshakeRejected": True}
        negotiated = connection.sock.version()
        if case.get("handshakeRejected"):
            return {"handshakeRejected": False}
        connection.request(case["method"], case["path"],
                           body=case.get("body"), headers=case.get("headers", {}))
        response = connection.getresponse()
        data = response.read(MAX_RESPONSE_BYTES + 1)
        if len(data) > MAX_RESPONSE_BYTES:
            return {"error": "ResponseTooLarge"}
        return {
            "status": response.status,
            "tls": negotiated,
            "bodyMatches": ("expectedBody" not in case or
                            data == case["expectedBody"].encode("utf-8")),
            "headersMatch": all(
                response.headers.get_all(name) == [value]
                for name, value in case.get("expectedHeaders", {}).items()),
        }
    except (OSError, http.client.HTTPException) as exc:
        # Never output request/response data or exception strings.
        return {"error": type(exc).__name__}
    finally:
        if connection is not None:
            connection.close()


def passed(case, result):
    if case.get("handshakeRejected"):
        return result == {"handshakeRejected": True}
    return (result.get("status") == case["status"]
            and result.get("bodyMatches") is True
            and result.get("headersMatch") is True
            and ("expectedTls" not in case or result.get("tls") == case["expectedTls"]))


def compare(cases, simulator, azure, simulator_args, azure_args):
    results = []
    for case in cases:
        local = observe(simulator, *simulator_args, case)
        row = {"case": case["name"], "passed": passed(case, local), "simulator": local}
        if azure is not None:
            remote = observe(azure, *azure_args, case)
            row["azure"] = remote
            row["passed"] = row["passed"] and passed(case, remote)
        results.append(row)
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--service", choices=MANIFESTS, required=True)
    parser.add_argument("--simulator-url", type=endpoint, required=True)
    parser.add_argument("--azure-url", type=endpoint, help="Omit for simulator-only contract qualification.")
    parser.add_argument("--simulator-ca")
    parser.add_argument("--azure-ca")
    parser.add_argument("--client-cert", help="Synthetic client certificate trusted by both gateways.")
    parser.add_argument("--client-key")
    args = parser.parse_args()
    if bool(args.client_cert) != bool(args.client_key):
        parser.error("Provide both client certificate and key, or neither.")
    if args.service == "application-gateway" and not args.client_cert:
        parser.error("Application Gateway contract requires synthetic mutual TLS.")
    if args.azure_ca and not args.azure_url:
        parser.error("Azure CA requires an Azure HTTPS origin.")
    manifest = MANIFESTS[args.service]
    cases = json.loads(manifest.read_text(encoding="utf-8"))
    results = compare(cases, args.simulator_url, args.azure_url,
                      (args.simulator_ca, args.client_cert, args.client_key),
                      (args.azure_ca, args.client_cert, args.client_key))
    print(json.dumps({
        "service": args.service,
        "mode": "live-comparison" if args.azure_url else "simulator-only",
        "passed": all(row["passed"] for row in results),
        "cases": results,
    }, indent=2))
    return 0 if all(row["passed"] for row in results) else 1


if __name__ == "__main__":
    sys.exit(main())
