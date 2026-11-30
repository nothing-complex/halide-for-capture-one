"""Qualify a closed, self-contained 16.4 Windows Session from the licensed smoke fixture."""
import argparse
import contextlib
import hashlib
import json
import msvcrt
import os
from pathlib import Path, PureWindowsPath
import shutil
import sqlite3
import stat
import tempfile
import zipfile
import _winapi


def tree(root):
    entries = {}
    def visit(path):
        info = path.lstat()
        if info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError("Session contains a redirected path")
        if path != root:
            entries[path.relative_to(root)] = path.is_dir()
        if path.is_dir():
            for child in path.iterdir():
                visit(child)
        elif not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
            raise ValueError("Session contains an unsupported file link")
    visit(root)
    return entries


def read_lease(path):
    # Win32 FILE_SHARE_READ denies both writers and rename while the snapshot is open.
    handle = _winapi.CreateFile(str(path), _winapi.GENERIC_READ, 1, 0, _winapi.OPEN_EXISTING, 0, 0)
    return os.fdopen(msvcrt.open_osfhandle(handle, os.O_RDONLY | os.O_BINARY), "rb")


def inventory(root, database):
    with contextlib.closing(sqlite3.connect((root / database).as_uri() + "?mode=ro&immutable=1", uri=True)) as db:
        if db.execute("pragma integrity_check").fetchall() != [("ok",)]:
            raise ValueError("Invalid Session database")
        locations = {}
        for key, relative, windows, mac, raw in db.execute(
                "select Z_PK,ZISRELATIVE,ZWINROOT,ZMACROOT,ZRELATIVEPATH from ZPATHLOCATION"):
            path = PureWindowsPath(raw or "")
            if not relative or windows or mac or path.anchor or ".." in path.parts:
                raise ValueError("Session references an external location")
            if not (root / path).is_dir():
                raise ValueError("Session folder missing")
            locations[key] = path
        images = []
        for location, name, sidecar in db.execute("select ZIMAGELOCATION,ZIMAGEFILENAME,ZSIDECARPATH from ZIMAGE"):
            if location not in locations or not name or PureWindowsPath(name).name != name or sidecar:
                raise ValueError("Unresolved image or sidecar location")
            image = locations[location] / name
            if not (root / image).is_file():
                raise ValueError("Session original missing")
            images.append(image.as_posix())
        return {"originals": sorted(images), "variants": db.execute("select count(*) from ZVARIANT").fetchone()[0]}


def snapshot(root, archive):
    if archive.exists() or archive.is_relative_to(root):
        raise ValueError("Choose a new archive outside the Session")
    entries = tree(root)
    databases = [p for p in entries if len(p.parts) == 1 and p.suffix.lower() == ".cosessiondb"]
    if len(databases) != 1 or any(p.name.lower().endswith(("-wal", "-shm", "-journal")) for p in entries):
        raise ValueError("Expected one closed Session without SQLite transaction files")
    database = databases[0]
    manifest = {}
    with contextlib.ExitStack() as leases:
        files = {p: leases.enter_context(read_lease(root / p)) for p, directory in entries.items() if not directory}
        state = inventory(root, database)
        staging = Path(leases.enter_context(tempfile.TemporaryDirectory(dir=archive.parent))) / "session.zip"
        with zipfile.ZipFile(staging, "x", compression=zipfile.ZIP_STORED) as output:
            for path, directory in entries.items():
                if directory:
                    output.mkdir(path.as_posix())
                    continue
                digest = hashlib.sha256()
                with output.open(path.as_posix(), "w") as dest:
                    while block := files[path].read(1024 * 1024):
                        digest.update(block)
                        dest.write(block)
                manifest[path.as_posix()] = digest.hexdigest()
            if tree(root) != entries:
                raise ValueError("Session folder membership changed during backup")
        staging.rename(archive)  # Windows rejects replacement of an existing destination.
    return database, manifest, state


def check_donor(donor):
    if not (donor.parent / "disposable-catalog.marker").is_file() or donor.name != "Session":
        raise ValueError("Select the private Session created by the licensed session isolation fixture")
    before = tree(donor)
    if sum((donor / p).stat().st_size for p, directory in before.items() if not directory) > 80 * 1024**2:
        raise ValueError("Session exceeds this small qualification fixture's scratch budget")


def restore_copy(source, archive_path, restored):
    database, hashes, expected = snapshot(source, archive_path)
    with zipfile.ZipFile(archive_path) as archive:
        archive.extractall(restored)
    if tree(source) != tree(restored) or inventory(restored, database) != expected:
        raise ValueError("Restored Session inventory differs")
    for name, digest in hashes.items():
        with (restored / name).open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
                raise ValueError("Restored file differs: " + name)
    return database, hashes, expected


def native_roundtrip(donor, destination):
    check_donor(donor)
    if destination != donor.parent / "Restored Session" or destination.exists():
        raise ValueError("Expected a new private restored Session alongside the disposable donor")
    with tempfile.TemporaryDirectory(dir=donor.parent) as tmp:
        scratch = Path(tmp)
        staged = scratch / "restore"
        _, hashes, _ = restore_copy(donor, scratch / "session.zip", staged)
        settings = {p: digest for p, digest in hashes.items() if p.lower().endswith(".cos")}
        if not settings:
            raise ValueError("Capture One did not write a native settings sidecar")
        staged.rename(destination)
    print(json.dumps({"verifiedFiles": len(hashes), "nativeSettingsSha256": settings}))


def qualify(donor, results):
    if results.resolve().is_relative_to(donor):
        raise ValueError("Choose a results folder outside the donor")
    check_donor(donor)
    results.mkdir()
    with tempfile.TemporaryDirectory(dir=results) as tmp:
        scratch = Path(tmp)
        source = scratch / "source"
        # First take a leased snapshot of the actual closed donor. All subsequent
        # writes and fault cases operate only on its private copy.
        original_zip = scratch / "original.zip"
        _, donor_hashes, native = snapshot(donor, original_zip)
        with zipfile.ZipFile(original_zip) as archive:
            archive.extractall(source)
        original_zip.unlink()
        settings = source / "Capture" / "CaptureOne" / "Settings164"
        settings.mkdir(exist_ok=True)
        raw = Path(native["originals"][0])
        for suffix in (".cos", ".comask"):
            with (settings / ("Qualification sample" + suffix)).open("xb") as sample:
                sample.write(b"test adjustment " + suffix.encode())
        backup = scratch / "session.zip"
        restored = scratch / "restore"
        database, hashes, expected = restore_copy(source, backup, restored)
        def must_refuse(reason):
            try:
                snapshot(source, scratch / "rejected.zip")
            except (OSError, ValueError) as error:
                if reason not in str(error):
                    raise
            else:
                raise AssertionError("Unexpectedly accepted " + reason)
            if (scratch / "rejected.zip").exists():
                raise AssertionError("Published a rejected backup")
        wal = source / (database.name + "-wal")
        wal.touch()
        must_refuse("transaction files")
        wal.unlink()
        with (source / raw).open("r+b"):
            must_refuse("WinError 32")
        with contextlib.closing(sqlite3.connect(source / database)) as db:
            db.execute("update ZPATHLOCATION set ZISRELATIVE=0 where ZRELATIVEPATH='Capture'")
            db.commit()
        must_refuse("external location")
        for name, digest in donor_hashes.items():
            with (donor / name).open("rb") as stream:
                if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
                    raise ValueError("Source fixture changed")
        receipt = {"scope": "closed self-contained Windows 16.4 session", "native": native,
                   "donorFilesVerified": len(donor_hashes), "restoredHashes": hashes,
                   "emptyDirectoriesVerified": True, "syntheticAdjustmentSidecars": 2, "archiveBytes": backup.stat().st_size,
                   "rejected": ["SQLite sidecar", "open writer", "external session folder"]}
    (results / "session-backup.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
    print(f"Verified {len(hashes)} files, {expected['variants']} variant(s) and three refusal cases; temporary copies removed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("donor", type=Path)
    parser.add_argument("results", type=Path)
    parser.add_argument("--native-roundtrip", action="store_true")
    args = parser.parse_args()
    operation = native_roundtrip if args.native_roundtrip else qualify
    operation(args.donor.resolve(strict=True), args.results.absolute())
