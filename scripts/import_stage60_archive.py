"""Import a locally supplied TIYA Stage60 archive into this Git checkout.
Run from repository root: python scripts/import_stage60_archive.py /path/to/archive.zip
No credentials are required; review changes before committing.
"""
import argparse
import hashlib
import pathlib
import re
import zipfile

EXPECTED = "828eef76970761cccec5a85af4faf5760518e74c8eec0fa43bdb4ac42ffcb02f"
SKIP = {"README.md", ".gitignore"}
PATCH_FILES = {"SalesService.cs", "ShiftService.cs", "ReturnsService.cs", "ReportsService.cs", "InventoryService.cs"}
def patched(path, data):
    if path.parent.name != "Services":
        return data
    if path.name in PATCH_FILES:
        return re.sub(rb'\.LastInsertRowId\b(?!\s*\()', b'.LastInsertRowId()', data)
    if path.name == "BackupService.cs":
        old = b'Path.GetFileName(f).StartsWith("TIYA_AUTO_"'
        new = b'f.Name.StartsWith("TIYA_AUTO_"'
        if data.count(old) == 1:
            return data.replace(old, new)
        if data.count(new) == 1:
            return data
        raise SystemExit("Unexpected BackupService archive content; refusing patch")
    return data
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
            raw = z.read(info)
            data = patched(path, raw)
            if target.exists() and target.read_bytes() not in (raw, data):
                existing = target.read_bytes()
                if info.filename == "src/TiyaPos.Desktop/Services/AuthService.cs":
                    guard = "        using var existing = db.CreateCommand(); existing.Transaction = tx;\n        existing.CommandText = \"SELECT EXISTS(SELECT 1 FROM app_users WHERE username=$u COLLATE NOCASE)\";\n        existing.Parameters.AddWithValue(\"$u\", username.Trim());\n        if (Convert.ToInt64(existing.ExecuteScalar()) != 0) throw new InvalidOperationException(\"نام کاربری قبلاً ثبت شده است.\");".encode("utf-8")
                    matches = [guard + eol for eol in (b"\n", b"\r\n") if existing.count(guard + eol) == 1 and existing.replace(guard + eol, b"", 1) == raw]
                    if matches:
                        continue
                raise SystemExit("Existing file differs: " + info.filename)
            if not target.exists() or target.read_bytes() != data:
                target.write_bytes(data)
                count += 1
    print(f"Imported {count} new files; existing matching files preserved.")
if __name__ == "__main__":
    main()
