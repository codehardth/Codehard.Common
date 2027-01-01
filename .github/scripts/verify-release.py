"""Verify the exact NuGet payload before staging anything for publication."""
import shutil
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZipFile


def require(condition, message):
    if not condition:
        raise ValueError(message)


def verify(path, package, version):
    generator = package == "Codehard.DomainModel.Generator"
    area = "Common" if generator else package.split(".")[1]
    readme = Path(f"src/Codehard.{area}/README.md").read_bytes()
    with ZipFile(path) as archive:
        names = archive.namelist()
        require(len(names) == len(set(names)), f"{package}: duplicate zip entry")
        require(archive.testzip() is None, f"{package}: invalid zip CRC")
        spec = ET.fromstring(archive.read(f"{package}.nuspec"))
        metadata = spec.find("{*}metadata")
        for key, expected in (("id", package), ("version", version),
                              ("license", "MIT"), ("readme", "README.md")):
            actual = metadata.findtext("{*}" + key)
            require(actual == expected, f"{package}: expected {key}={expected}, found {actual}")
        require(metadata.find("{*}license").get("type") == "expression",
                f"{package}: missing license expression")
        require(archive.read("README.md") == readme, f"{package}: wrong area README")
        prefix = "analyzers/dotnet/cs" if generator else "lib/net10.0"
        require(archive.getinfo(f"{prefix}/{package}.dll").file_size > 0, f"{package}: empty assembly")
        if generator:
            require(f"{prefix}/Scriban.dll" in names, f"{package}: missing generator dependency")
        if package == "Codehard.Functional.EntityFramework":
            deps = metadata.findall(".//{*}dependency")
            require(not any(d.get("id").startswith("Microsoft.CodeAnalysis") for d in deps),
                    f"{package}: unexpected runtime Roslyn dependency")
        print(f"Verified {path.name}")


def main(packed, version, stage):
    ids = Path(".github/consumer/packages.txt").read_text().split()
    require(len(ids) == len(set(ids)) == 14, "Expected 14 distinct release package IDs")
    for package in ids:
        verify(packed / f"{package}.{version}.nupkg", package, version)
    # Never upload other outputs from the solution (including sample apps).
    stage.mkdir()
    for package in ids:
        shutil.copyfile(packed / f"{package}.{version}.nupkg", stage / f"{package}.{version}.nupkg")
    print(f"Staged {len(ids)} packages at {version}")


if __name__ == "__main__":
    main(Path(sys.argv[1]), sys.argv[2], Path(sys.argv[3]))
