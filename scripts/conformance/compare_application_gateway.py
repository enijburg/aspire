"""Opt-in synthetic HTTPS differential contract checks; no Azure provisioning."""
import argparse
import http.client
import json
import ssl
import sys
from pathlib import Path
from urllib.parse import urlsplit

MANIFEST = Path(__file__).with_name("application_gateway_synthetic.json")
MAX_RESPONSE_BYTES = 1024 * 1024


def endpoint(value):
    parsed = urlsplit(value)
    if (parsed.scheme != "https" or not parsed.hostname or parsed.username or parsed.password
            or parsed.path not in ("", "/") or parsed.query or parsed.fragment):
        raise argparse.ArgumentTypeError("Specify an HTTPS origin without credentials, path or query.")
    return parsed.hostname, parsed.port or 443


def observe(origin, ca, client_cert, client_key, case):
    context = ssl.create_default_context(cafile=ca)
    version = case.get("tls")
    if version:
        context.minimum_version = context.maximum_version = getattr(ssl.TLSVersion, version)
    if client_cert:
        context.load_cert_chain(client_cert, client_key)
    connection = http.client.HTTPSConnection(*origin, context=context, timeout=15)
    try:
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
        }
    except (OSError, http.client.HTTPException) as exc:
        # Never output request/response data or exception strings.
        return {"error": type(exc).__name__}
    finally:
        connection.close()


def passed(case, result):
    if case.get("handshakeRejected"):
        return result == {"handshakeRejected": True}
    return (result.get("status") == case["status"]
            and result.get("bodyMatches") is True
            and ("expectedTls" not in case or result.get("tls") == case["expectedTls"]))


def compare(cases, simulator, azure, simulator_args, azure_args):
    results = []
    for case in cases:
        local = observe(simulator, *simulator_args, case)
        remote = observe(azure, *azure_args, case)
        results.append({"case": case["name"], "passed": passed(case, local) and passed(case, remote),
                        "simulator": local, "azure": remote})
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--simulator-url", type=endpoint, required=True)
    parser.add_argument("--azure-url", type=endpoint, required=True)
    parser.add_argument("--simulator-ca")
    parser.add_argument("--azure-ca")
    parser.add_argument("--client-cert", required=True, help="Synthetic client certificate trusted by both gateways.")
    parser.add_argument("--client-key", required=True)
    args = parser.parse_args()
    cases = json.loads(MANIFEST.read_text(encoding="utf-8"))
    results = compare(cases, args.simulator_url, args.azure_url,
                      (args.simulator_ca, args.client_cert, args.client_key),
                      (args.azure_ca, args.client_cert, args.client_key))
    print(json.dumps(results, indent=2))
    return 0 if all(row["passed"] for row in results) else 1


if __name__ == "__main__":
    sys.exit(main())
