#!/usr/bin/env bash
set -euo pipefail
feed=$(realpath "$1")
version=$2
baseline=4.0.0-preview.3
dir=$(mktemp -d)
trap 'rm -rf "$dir"' EXIT

# Download the previous release separately. It must never enter the consumer feed.
cp .github/consumer/packages.txt "$dir/"
cd "$dir"
dotnet tool install Microsoft.DotNet.ApiCompat.Tool --version 10.0.100 --tool-path tools
{
  echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>'
  while read -r id; do
    printf '<PackageDownload Include="%s" Version="[%s]" />\n' "$id" "$baseline"
  done < packages.txt
  echo '</ItemGroup></Project>'
} > Baseline.csproj
dotnet restore Baseline.csproj --source https://api.nuget.org/v3/index.json --packages "$dir/baseline"

while read -r id; do
  folder=lib/net10.0
  if [[ "$id" == Codehard.DomainModel.Generator ]]; then folder=analyzers/dotnet/cs; fi
  unzip -p "$feed/$id.$version.nupkg" "$folder/$id.dll" > "$id.dll"
  args=()
  if [[ "$id" == Codehard.Functional.EntityFramework ]]; then
    # #136 intentionally removed one public type. Inspect the reported targets,
    # rather than disabling missing-type diagnostics for the whole assembly.
    args=(--generate-suppression-file --suppression-output-file removed.xml)
  fi
  echo "Comparing $id from $baseline to $version"
  tools/apicompat -l "baseline/${id,,}/$baseline/$folder/$id.dll" -r "$id.dll" \
    --enable-rule-cannot-change-parameter-name "${args[@]}" < /dev/null
done < packages.txt

cat removed.xml
python3 - <<'PY'
import xml.etree.ElementTree as ET

changes = [(x.findtext("DiagnosticId"), x.findtext("Target"))
           for x in ET.parse("removed.xml").getroot().findall("Suppression")]
expected = [("CP0001", "T:Codehard.Functional.EntityFramework.Generators.EffDbContextGenerator")]
if changes != expected:
    raise SystemExit(f"Unexpected API differences: {changes}")
print("PASS: only the documented EffDbContextGenerator removal was found")
PY
