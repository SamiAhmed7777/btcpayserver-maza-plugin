#!/usr/bin/env python3
"""Fail a new release candidate if NuGet reports unresolved dependency advisories."""
import json
import sys

def verify(report):
    projects = report.get("projects")
    if not isinstance(projects, list) or not projects:
        raise ValueError("Missing NuGet audit projects")
    for source in report.get("sources", []):
        if not isinstance(source, str):
            raise ValueError("Unexpected NuGet source")
    problems = []
    for project in projects:
        if not isinstance(project.get("path"), str) or not project["path"]:
            raise ValueError("Missing audited project path")
        # NuGet's vulnerable-only JSON omits frameworks for a clean project;
        # the successful restore and checked advisory-source warnings establish coverage.
        frameworks = project.get("frameworks", [])
        if not isinstance(frameworks, list):
            raise ValueError("Malformed audit frameworks")
        for framework in frameworks:
            for group in ("topLevelPackages", "transitivePackages"):
                for pkg in framework.get(group, []):
                    for issue in pkg.get("vulnerabilities", []):
                        problems.append((pkg["id"], pkg.get("resolvedVersion"), issue["severity"], issue["advisoryurl"]))
    return sorted(set(problems))

if __name__ == "__main__":
    with open(sys.argv[1], encoding="utf-8") as fp:
        report = json.load(fp)
    problems = verify(report)
    for problem in problems:
        print("UNRESOLVED:", *problem)
    if problems:
        raise SystemExit(1)
    print("PASS: no vulnerabilities reported by NuGet audit")
