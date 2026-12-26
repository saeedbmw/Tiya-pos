"""Import a locally supplied TIYA Stage60 archive into this Git checkout.
Run from repository root: python scripts/import_stage60_archive.py /path/to/archive.zip
No credentials are required; review changes before committing.
"""
import argparse
import hashlib
import pathlib
import zipfile

EXPECTED = "828eef76970761cccec5a85af4faf5760518e74c8eec0fa43bdb4ac42ffcb02f"
SKIP = {"README.md", ".gitignore"}
def main():
    p = argparse.ArgumentParser()
    p.add_argument("archive", type=pathlib.Path)
    args = p.parse_args()
    root = pathlib.Path.cwd().resolve()
    if not (root / ".git").exists():
        raise SystemExit("Run from the repository root")
    if hashlib.sha256(args.archive.read_bytes()).hexdigest() != EXPECTED:
        raise SystemExit("Unexpected archive SHA-256; refusing import")
    count = 0
    with zipfile.ZipFile(args.archive) as z:
        if z.testzip() is not None:
            raise SystemExit("Archive CRC failed")
        for info in z.infolist():
            path = pathlib.PurePosixPath(info.filename)
            if info.is_dir() or info.filename in SKIP:
                continue
            if path.is_absolute() or ".." in path.parts or "\\" in info.filename:
                raise SystemExit("Unsafe archive path: " + info.filename)
            target = root.joinpath(*path.parts)
            target.parent.mkdir(parents=True, exist_ok=True)
            data = z.read(info)
            if target.exists() and target.read_bytes() != data:
                raise SystemExit("Existing file differs: " + info.filename)
            if not target.exists():
                target.write_bytes(data)
                count += 1
    print(f"Imported {count} new files; existing matching files preserved.")
if __name__ == "__main__":
    main()
