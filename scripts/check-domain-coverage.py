#!/usr/bin/env python3
"""Domain coverage gate: the domain assemblies must reach a minimum line coverage.

Reads the Cobertura report written by `dotnet test --coverlet` (TestResults/coverage.cobertura*.xml) and fails
(exit code 1) when the line coverage of the packages Pragma.Accounts.Domain.* is below the threshold.
The global threshold (90 %) is enforced separately by coverlet (tests/Pragma.Accounts.Tests/testconfig.json).

Usage: python3 scripts/check-domain-coverage.py [--threshold 90] [--results TestResults]
"""
import argparse
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

DOMAIN_PREFIX = "Pragma.Accounts.Domain."


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--threshold", type=float, default=90.0, help="minimum line coverage of the domain, in percent")
    parser.add_argument("--results", default="TestResults", help="folder with the coverage.cobertura*.xml report")
    args = parser.parse_args()

    workspace = Path.cwd().resolve()
    results = Path(args.results).resolve()
    if not results.is_relative_to(workspace):
        print(f"--results must be a folder inside {workspace}", file=sys.stderr)
        return 2
    reports = sorted(str(p) for p in results.glob("coverage.cobertura*.xml"))
    if not reports:
        print(f"no Cobertura report in {args.results}: run `dotnet test --solution Pragma.Accounts.slnx -c Release --coverlet` first", file=sys.stderr)
        return 2

    root = ET.parse(reports[-1]).getroot()
    covered = total = 0
    for package in root.iter("package"):
        if not package.get("name", "").startswith(DOMAIN_PREFIX):
            continue
        lines = {(c.get("filename"), line.get("number")): int(line.get("hits", "0")) > 0
                 for c in package.iter("class") for line in c.iter("line")}
        package_covered = sum(lines.values())
        covered += package_covered
        total += len(lines)
        rate = 100.0 * package_covered / len(lines) if lines else 100.0
        print(f"{package.get('name')}: {rate:.1f}% ({package_covered}/{len(lines)} lines)")

    if total == 0:
        print("the report contains no domain package", file=sys.stderr)
        return 2
    rate = 100.0 * covered / total
    print(f"domain: {rate:.1f}% (threshold {args.threshold:.0f}%)")
    if rate < args.threshold:
        print(f"domain coverage {rate:.1f}% is below the {args.threshold:.0f}% threshold", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
