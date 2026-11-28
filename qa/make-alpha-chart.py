"""Make two small RGB16 originals with the same four straight-alpha bands."""

import argparse
import hashlib
import json
from pathlib import Path
import struct
import zlib


WIDTH, HEIGHT = 192, 128
ALPHA = (0, 16384, 40960, 65535)


def pixels(byte_order):
    return b"".join(
        struct.pack(byte_order + "HHHH", (x * 327) % 65536, (y * 499) % 65536,
                    8192 + ((x + y) % 128) * 321, ALPHA[x // (WIDTH // len(ALPHA))])
        for y in range(HEIGHT) for x in range(WIDTH)
    )


def make_tiff():
    entries = {
        256: (4, 1, WIDTH), 257: (4, 1, HEIGHT), 258: (3, 4, 0),
        259: (3, 1, 1), 262: (3, 1, 2), 273: (4, 1, 0), 274: (3, 1, 1),
        277: (3, 1, 4), 278: (4, 1, HEIGHT), 279: (4, 1, WIDTH * HEIGHT * 8),
        284: (3, 1, 1), 338: (3, 1, 2),  # Unassociated alpha.
    }
    bits = 8 + 2 + len(entries) * 12 + 4
    entries[258] = (3, 4, bits)
    entries[273] = (4, 1, bits + 8)
    directory = b"".join(struct.pack("<HHII", tag, *entry) for tag, entry in sorted(entries.items()))
    return b"II" + struct.pack("<HIH", 42, 8, len(entries)) + directory + struct.pack("<I4H", 0, 16, 16, 16, 16) + pixels("<")


def make_png():
    def chunk(name, data):
        return struct.pack(">I", len(data)) + name + data + struct.pack(">I", zlib.crc32(name + data))

    raw = pixels(">")
    stride = WIDTH * 8
    rows = b"".join(b"\0" + raw[start:start + stride] for start in range(0, len(raw), stride))
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", WIDTH, HEIGHT, 16, 6, 0, 0, 0)) + (
        chunk(b"sRGB", b"\0") + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b"")
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    args.output.mkdir(parents=True)
    hashes = {}
    for name, content in (("Alpha16.tif", make_tiff()), ("Alpha16.png", make_png())):
        (args.output / name).write_bytes(content)
        hashes[name] = hashlib.sha256(content).hexdigest()
    reference = {"width": WIDTH, "height": HEIGHT, "alphaCodes": ALPHA, "sha256": hashes}
    (args.output / "reference.json").write_text(json.dumps(reference, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
