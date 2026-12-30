"""Ensure the provider filter ran the nullable query and update regressions."""
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

expected = {
    "NullableNamesGroupInSqlAndPreserveEmptyStrings",
    "NullableNameJoinsMatchNativeNullableKeys",
    "NullableNameAggregatesUseServerMinAndMax",
    "NullableReferencesResolveInheritedFieldsAcrossMappingStrategies",
    "ExecuteUpdateWritesDefaultsAndNullsInOneCommand",
    "ExecuteUpdateUsesExistingValuesAndRollsBack",
    "ExecuteUpdateSupportsConvertedEnumsAndInheritedFields",
}
prefix = "Codehard.Functional.EntityFramework.Tests.OptionQueryTests."
passed = set()
for report in Path(sys.argv[1]).glob("*.trx"):
    for result in ET.parse(report).iterfind(".//{*}UnitTestResult"):
        name = result.get("testName", "")
        if name.startswith(prefix) and result.get("outcome") == "Passed":
            passed.add(name.removeprefix(prefix))

if missing := expected - passed:
    raise SystemExit(f"Missing or unsuccessful Option tests: {sorted(missing)}")
print(f"Verified {len(expected)} required Option tests")
