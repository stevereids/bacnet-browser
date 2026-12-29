"""Fails if a NuGet package that ships in the app is not covered by THIRD-PARTY-NOTICES.txt.

Usage: python tools/check-notices.py [path to project.assets.json]
Run it after building or publishing the app.
"""
import json
import re
import sys
from fnmatch import fnmatchcase
from pathlib import Path

root = Path(__file__).resolve().parent.parent
assets = Path(sys.argv[1]) if len(sys.argv) > 1 else root / "src/BacnetBrowser.App/obj/project.assets.json"

notices = (root / "THIRD-PARTY-NOTICES.txt").read_text(encoding="utf-8")
covered = [p.strip().lower() for line in re.findall(r"^NuGet packages: (.+)$", notices, re.M) for p in line.split(",")]

shipped = set()
for target in json.loads(assets.read_text(encoding="utf-8-sig"))["targets"].values():
    for name, library in target.items():
        files = [f for kind in ("runtime", "native", "runtimeTargets", "resource") for f in library.get(kind, {})]
        if library.get("type") == "package" and any(not f.endswith("_._") for f in files):
            shipped.add(name.split("/")[0])

missing = sorted(p for p in shipped if not any(fnmatchcase(p.lower(), c) for c in covered))
if not shipped or missing:
    # The ::error:: prefix makes GitHub show the message on the build page.
    print("::error::" + (f"Add to THIRD-PARTY-NOTICES.txt: {', '.join(missing)}" if missing else "No packages found to check"))
    sys.exit(1)
print(f"All {len(shipped)} shipped packages have notices: {', '.join(sorted(shipped))}")
