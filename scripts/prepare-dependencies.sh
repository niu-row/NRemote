#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
python3 - "$root" <<'PY'
import json, pathlib, subprocess, sys
root=pathlib.Path(sys.argv[1])
cache=root/"artifacts/dependencies"
cache.mkdir(parents=True, exist_ok=True)
def git(*args):
    return subprocess.check_output(["git",*map(str,args)], text=True).strip()
for dep in json.loads((root/"scripts/native-dependencies.json").read_text()):
    name, path=dep["name"],cache/dep["name"]
    if not (path/".git").exists():
        if path.exists(): raise SystemExit(f"Unexpected dependency directory: {path}")
        subprocess.run(["git","clone","--branch",dep["tag"],"--depth","1","--recurse-submodules","--shallow-submodules",dep["url"],str(path)],check=True)
    if git("-C",path,"rev-parse","HEAD")!=dep["commit"]:
        raise SystemExit(f"{name} source revision differs from pinned commit")
    status=git("-C",path,"submodule","status","--recursive")
    if any(line.startswith(("-","+","U")) for line in status.splitlines()):
        subprocess.run(["git","-C",str(path),"submodule","update","--init","--recursive","--depth","1"],check=True)
    if git("-C",path,"status","--porcelain","--untracked-files=no","--ignore-submodules=none"):
        raise SystemExit(f"{name} has modified source files")
    print(name,dep["commit"],flush=True)
PY
