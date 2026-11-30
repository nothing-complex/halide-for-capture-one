"""Restore the separately supplied spectral data for a local development build."""

import argparse
import hashlib
import json
from pathlib import Path


ROOT = Path(__file__).resolve().parent
DATA_DIRS = (
    ROOT / "upstream-ofx/Resources/data",
    ROOT / "upstream-spektrafilm/src/spektrafilm/data",
)


def digest(path):
    data = path.read_bytes()
    if path.suffix == ".csv":
        data = data.replace(b"\r\n", b"\n")
    return hashlib.sha256(data).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("data", type=Path, help="Local data folder containing filters and luts")
    args = parser.parse_args()
    files = json.loads((ROOT / "qa/local-spectral-inputs.json").read_text(encoding="utf-8"))
    pending = []
    for name, expected in files.items():
        src = args.data / name
        if not src.is_file() or digest(src) != expected:
            parser.exit(1, f"Missing or different input: {src}\nSee THIRD-PARTY.md for the source revisions.\n")
        for folder in DATA_DIRS:
            dest = folder / name
            if dest.exists():
                if not dest.is_file() or digest(dest) != expected:
                    parser.exit(1, f"Existing local input differs: {dest}\n")
            else:
                pending.append((src, dest))
    for src, dest in pending:
        dest.parent.mkdir(parents=True, exist_ok=True)
        with dest.open("xb") as target:
            target.write(src.read_bytes())
    print(f"Verified {len(files)} spectral inputs. Restored {len(pending)} local copies.")


if __name__ == "__main__":
    main()
