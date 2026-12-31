"""Validate release package contents and record qualified artifact identities."""
import argparse
import hashlib
import json
import subprocess
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

COMPONENTS = {
    "ApplicationGatewaySimulator": ("aspire-application-gateway-simulator", "application-gateway"),
    "ApiManagementSimulator": ("aspire-api-management-simulator", "api-management"),
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def verify_package(path, name, version, aspire_version):
    with zipfile.ZipFile(path) as package:
        members = set(package.namelist())
        require(package.testzip() is None, "Package CRC verification failed.")
        require({"README.md", f"lib/net10.0/{name}.dll", f"lib/net10.0/{name}.xml",
                 f"{name}.nuspec"} <= members, "Incomplete package contents.")
        nuspec = ET.fromstring(package.read(f"{name}.nuspec"))
        metadata = nuspec.find("{*}metadata")
        require(metadata is not None, "Missing package metadata.")
        for field, expected in (("id", name), ("version", version), ("readme", "README.md")):
            require(metadata.findtext(f"{{*}}{field}") == expected, f"Unexpected NuGet {field}.")
        dependencies = metadata.findall(".//{*}dependency")
        require(any(dependency.get("id") == "Aspire.Hosting"
                    and dependency.get("version") == aspire_version for dependency in dependencies),
                "Unexpected Aspire dependency version.")
        require(b"development-only" in package.read("README.md"), "Package README lacks development-only scope.")
    return {"file": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}


def build_manifest(args):
    packages = []
    images = []
    contracts = []
    for component, (image, service) in COMPONENTS.items():
        name = f"Aspire.Hosting.{component}"
        packages.append(verify_package(args.packages / f"{name}.{args.version}.nupkg",
                                       name, args.version, args.aspire_version))
        tag = f"{image}:{args.version}"
        info = json.loads(subprocess.check_output(["docker", "image", "inspect", tag]))[0]
        labels = info["Config"]["Labels"]
        require(labels.get("org.opencontainers.image.version") == args.version
                and labels.get("org.opencontainers.image.revision") == args.revision,
                "Image metadata does not match the release candidate.")
        images.append({"tag": tag, "id": info["Id"]})
        report = args.reports / f"{service}.json"
        data = json.loads(report.read_text())
        require(data.get("service") == service and data.get("mode") == "simulator-only"
                and data.get("passed") is True and data.get("cases")
                and all(case.get("passed") is True for case in data["cases"]),
                "Missing or failed synthetic image contract.")
        manifest_path = Path(__file__).parent / "conformance" / (
            "application_gateway_synthetic.json" if service == "application-gateway" else "api_management_synthetic.json")
        expected = json.loads(manifest_path.read_text())
        require([case["case"] for case in data["cases"]] == [case["name"] for case in expected],
                "Incomplete synthetic contract report.")
        contracts.append({"service": service, "cases": len(expected), "file": report.name,
                          "sha256": hashlib.sha256(report.read_bytes()).hexdigest()})
    return {"revision": args.revision, "version": args.version, "aspireVersion": args.aspire_version,
            "packages": packages, "localImages": images, "contracts": contracts,
            "liveAzureQualified": False, "distribution": "local-images-only"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--packages", required=True, type=Path)
    parser.add_argument("--reports", required=True, type=Path)
    parser.add_argument("--version", required=True)
    parser.add_argument("--aspire-version", required=True)
    parser.add_argument("--revision", required=True)
    args = parser.parse_args()
    print(json.dumps(build_manifest(args), indent=2))


if __name__ == "__main__":
    main()
