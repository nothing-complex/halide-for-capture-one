"""Export the approved Spektrafilm PNG to a multi-resolution Windows icon."""

from pathlib import Path

from PIL import Image, ImageOps

assets = Path(__file__).resolve().parent.parent / "assets"
with Image.open(assets / "Spektrafilm.png") as mark:
    if mark.mode != "RGBA":
        raise ValueError("The Spektrafilm mark must be a transparent RGBA PNG.")
    edge = max(mark.size)
    square = ImageOps.pad(mark, (edge, edge), color=(0, 0, 0, 0))
    sizes = [(edge, edge) for edge in (16, 24, 32, 48, 64, 128, 256)]
    square.save(assets / "Spektrafilm.ico", sizes=sizes)
