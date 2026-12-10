#!/usr/bin/env python3
"""Writes dist/SparringMeitou/SparringMeitou-source.zip: the corresponding source for the GPL, from this folder.

Run after a build (the build fills the rest of dist/SparringMeitou). Takes every .cs, .csproj and .py file of the mod and its checks, and the
manifest, .mod, README and LICENSE; never bin, obj or dist. The zip is the same for the same files (fixed order and dates)."""
import os, sys, zipfile

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(HERE, "dist", "SparringMeitou", "SparringMeitou-source.zip")
KEEP = (".cs", ".csproj", ".py")
NAMED = ("meitou.json", "SparringMeitou.mod", "README.txt", "LICENSE", ".gitignore")
SKIP = {"bin", "obj", "dist"}


def files():
    for root, dirs, names in os.walk(HERE):
        dirs[:] = sorted(d for d in dirs if d not in SKIP and not d.startswith("."))
        for name in sorted(names):
            if name.endswith(KEEP) or (root == HERE and name in NAMED):
                full = os.path.join(root, name)
                yield full, os.path.relpath(full, HERE).replace(os.sep, "/")


def main():
    listed = list(files())
    for need in ("SparringMod.cs", "SparringApi.cs", "SparringMeitou.csproj", "meitou.json", "LICENSE", "SparringMeitouCheck/Program.cs"):
        if need not in {name for _, name in listed}:
            sys.exit(f"missing from the source: {need}")
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    temp = OUT + ".new"
    with zipfile.ZipFile(temp, "w", zipfile.ZIP_DEFLATED) as z:
        for full, name in listed:
            info = zipfile.ZipInfo(name, date_time=(2026, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            with open(full, "rb") as f:
                z.writestr(info, f.read())
    os.replace(temp, OUT)
    print(f"{OUT}: {len(listed)} files")
    for _, name in listed:
        print("  " + name)


if __name__ == "__main__":
    main()
