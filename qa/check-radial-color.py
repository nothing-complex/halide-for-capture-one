"""Check the saved native Viewer and 16-bit recipe observations of a mild radial warp.

Run after Run-HostSmoke.ps1 -NativeIndependentOptics -RadialOpticsSource on a
fixture containing enough smooth midtone patches (the cropped trial RAF does).
"""
import argparse
import json
from pathlib import Path

import numpy as np
from PIL import Image


def compare(folder, native_name, radial_name):
    def rgb(name):
        # Measure in equivalent 8-bit display codes. HostSmoke separately checks
        # actual TIFF depth and compares the 16-bit samples.
        with Image.open(folder / name) as image:
            return np.asarray(image.convert("RGB"), dtype=np.float32)

    native = rgb(native_name)
    radial = rgb(radial_name)
    if native.shape != radial.shape:
        raise ValueError("The native and radial observations must have the same framing.")
    height, width = native.shape[:2]
    changes = []
    for y in range(height // 7, height * 6 // 7, 7):
        for x in range(width // 7, width * 6 // 7, 7):
            area = np.s_[y-5:y+6, x-5:x+6]
            patch = native[area]
            mean = patch.mean(axis=(0, 1))
            if mean.min() < 18 or mean.max() > 242 or patch.std(axis=(0, 1)).max() > 4:
                continue
            changes.append(radial[area].mean(axis=(0, 1)) - mean)
    if len(changes) < 100:
        raise ValueError("Too few smooth midtone patches for the radial comparison.")
    errors = np.median(np.abs(changes), axis=0)
    return {"patches": len(changes), "median_absolute_rgb": errors.tolist(),
            "passed": bool(errors.max() < 2)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("evidence", type=Path)
    folder = parser.parse_args().evidence
    checks = {"viewer": compare(folder, "Native viewer.png", "Radial viewer.png"),
              "export": compare(folder, "Native optics reference.tif", "Lens only.tif")}
    result = json.dumps(checks, indent=2)
    (folder / "radial-color.json").write_text(result + "\n", encoding="utf-8")
    print(result)
    return 0 if all(check["passed"] for check in checks.values()) else 1


if __name__ == "__main__":
    raise SystemExit(main())
