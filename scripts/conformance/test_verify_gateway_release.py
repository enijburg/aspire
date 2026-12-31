import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from verify_gateway_release import verify_package


class ReleasePackageTests(unittest.TestCase):
    def test_package_identity_and_documentation_are_required(self):
        name = "Aspire.Hosting.SyntheticSimulator"
        version = "0.1.0"
        aspire_version = "17.0.2"
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / f"{name}.{version}.nupkg"

            def write_package(readme=True):
                with zipfile.ZipFile(path, "w") as archive:
                    archive.writestr(f"{name}.nuspec", f'''<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                      <metadata><id>{name}</id><version>{version}</version><readme>README.md</readme>
                      <dependencies><group targetFramework="net10.0"><dependency id="Aspire.Hosting" version="{aspire_version}"/>
                      </group></dependencies></metadata></package>''')
                    archive.writestr(f"lib/net10.0/{name}.dll", b"synthetic-dll")
                    archive.writestr(f"lib/net10.0/{name}.xml", b"<doc />")
                    if readme:
                        archive.writestr("README.md", "Synthetic development-only package.")

            write_package()
            result = verify_package(path, name, version, aspire_version)
            self.assertEqual(path.name, result["file"])
            self.assertEqual(64, len(result["sha256"]))
            with self.assertRaises(ValueError):
                verify_package(path, name, "9.0.0", aspire_version)
            with self.assertRaises(ValueError):
                verify_package(path, name, version, "99.0.0")
            write_package(readme=False)
            with self.assertRaises(ValueError):
                verify_package(path, name, version, aspire_version)


if __name__ == "__main__":
    unittest.main()
