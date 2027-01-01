#!/usr/bin/env bash
set -euo pipefail
feed=$(realpath "$1")
version=$2
dir=$(mktemp -d)
trap 'rm -rf "$dir"' EXIT
mkdir "$dir/app"
cp .github/consumer/{*.cs,Consumer.csproj,NuGet.Config,packages.txt} "$dir/app/"
cd "$dir/app"
ln -s "$feed" feed
export NUGET_PACKAGES="$dir/packages"
export NUGET_HTTP_CACHE_PATH="$dir/http-cache"

# Use exact versions even if a higher package is available on another source.
{
  echo '<Project><ItemGroup>'
  while read -r id; do
    printf '  <PackageReference Include="%s" Version="[%s]" />\n' "$id" "$version"
  done < packages.txt
  echo '</ItemGroup></Project>'
} > Packages.props

dotnet restore Consumer.csproj --configfile NuGet.Config --no-http-cache
python3 - "$version" <<'PY'
import hashlib
import json
import os
import sys
from pathlib import Path

version = sys.argv[1]
assets = json.loads(Path("obj/project.assets.json").read_text())["libraries"]
expected = {f"{name}/{version}" for name in Path("packages.txt").read_text().split()}
found = {key for key in assets if key.lower().startswith("codehard.")}
if found != expected:
    sys.exit(f"Unexpected restore: {found ^ expected}")
for key in sorted(expected):
    name, _ = key.split("/")
    package = assets[key]
    if package["type"] != "package":
        sys.exit(f"{key} did not resolve from a package")
    filename = f"{name}.{version}.nupkg"
    restored = Path(os.environ["NUGET_PACKAGES"]) / package["path"] / filename.lower()
    if hashlib.sha256(restored.read_bytes()).digest() != hashlib.sha256((Path("feed") / filename).read_bytes()).digest():
        sys.exit(f"{key} differs from the staged artifact")
print(f"Matched all {len(found)} restored packages to the local feed")
PY
dotnet run --project Consumer.csproj --configuration Release --no-restore
test -s Initial.cs && test -s Initial.Designer.cs && test -s ModelSnapshot.cs || exit 1
dotnet build Consumer.csproj --configuration Release --no-restore
echo "PASS: migration, designer and model snapshot compiled"
