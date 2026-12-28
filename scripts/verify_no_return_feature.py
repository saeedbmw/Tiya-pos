#!/usr/bin/env python3
"""Fail CI if the removed returns/exchanges feature reappears in active project files."""
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
SELF = Path(__file__).resolve()
SCAN_ROOTS = ("src", "config", "scripts", "docs", "tests")
ROOT_FILES = ("README.md",)
TEXT_SUFFIXES = {".cs", ".xaml", ".json", ".sql", ".ps1", ".py", ".md", ".html", ".js", ".css", ".yml", ".yaml"}
EXCLUDED_PARTS = {".git", "bin", "obj", "artifacts", "__pycache__", "archive", "handoff"}
FORBIDDEN = (
    "returnsandexchanges",
    "sales_returns",
    "sales_return",
    "return_settlements",
    "returnsservice",
    "returnwindow",
    "returnmodels",
    "returned_value_toman",
    "reportreturns",
    "مرجوعی",
    "تعویض",
    "بازپرداخت",
)

def main() -> int:
    violations = []
    scanned = 0
    candidates = [ROOT / name for name in ROOT_FILES]
    for root_name in SCAN_ROOTS:
        root = ROOT / root_name
        if root.exists():
            candidates.extend(root.rglob("*"))
    for path in candidates:
            if not path.exists():
                continue
        if not path.is_file() or path == SELF or path.suffix.lower() not in TEXT_SUFFIXES:
                continue
        if any(part.lower() in EXCLUDED_PARTS for part in path.relative_to(ROOT).parts):
                continue
        scanned += 1
        relative = path.relative_to(ROOT).as_posix()
        name = relative.lower()
        for token in FORBIDDEN:
            if token in name:
                violations.append((relative, 0, token))
        try:
            content = path.read_text(encoding="utf-8-sig")
        except UnicodeDecodeError:
            violations.append((relative, 0, "non-UTF8 text file"))
            continue
        for line_number, line in enumerate(content.splitlines(), 1):
            lowered = line.lower()
            for token in FORBIDDEN:
                if token in lowered:
                    violations.append((relative, line_number, token))
    if violations:
        for path, line, token in violations:
            print(f"FAIL | {path}:{line} | forbidden reference: {token}")
        print(f"SUMMARY FAIL | {len(violations)} references across {scanned} files")
        return 1
    print(f"PASS | No removed returns/exchanges feature references found across {scanned} active text files")
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
