"""Bounded, read-only access to packed ASAR files; never extracts files to disk."""
import hashlib
import json
from pathlib import Path
import struct

MAX_HEADER = 16 * 1024 * 1024
MAX_ASSET = 8 * 1024 * 1024
MAX_SCAN_ASSETS = 4096
MAX_SCAN_BYTES = 128 * 1024 * 1024


def _is_packed_asset(item):
    return "link" not in item and "files" not in item and item.get("unpacked", False) is False


def _packed_range(item, header_size, archive_size):
    if not isinstance(item, dict) or not _is_packed_asset(item):
        raise ValueError("Sprite must be a packed regular ASAR entry")
    size = item.get("size")
    offset = item.get("offset")
    # ASAR offsets are decimal strings. Reject signs, fractions and coercions.
    if (type(size) is not int or not 1 <= size <= MAX_ASSET or
            not isinstance(offset, str) or not offset.isascii() or not offset.isdecimal()):
        raise ValueError("Invalid sprite range")
    absolute = 8 + header_size + int(offset)
    if absolute + size > archive_size:
        raise ValueError("Sprite exceeds ASAR bounds")
    return absolute, size


def _read_entry(stream, absolute, size):
    stream.seek(absolute)
    content = stream.read(size)
    if len(content) != size:
        raise ValueError("Truncated sprite")
    return content


def read_sprite(archive, expected_hash):
    """Match one packed sprite across all accepted SHA-256 fingerprints."""
    if isinstance(expected_hash, str):
        expected_hash = (expected_hash,)
    try:
        hashes = frozenset(expected_hash)
    except TypeError as error:
        raise ValueError("Invalid expected sprite fingerprint") from error
    if not hashes or any(not isinstance(digest, str) or len(digest) != 64 or
                         any(c not in "0123456789abcdef" for c in digest) for digest in hashes):
        raise ValueError("Invalid expected sprite fingerprint")
    archive = Path(archive)
    with archive.open("rb") as stream:
        prefix = stream.read(16)
        if len(prefix) != 16:
            raise ValueError("Truncated ASAR header")
        size_payload, header_size, pickle_size, json_size = struct.unpack("<4I", prefix)
        if (size_payload != 4 or not 8 <= header_size <= MAX_HEADER or
                pickle_size + 4 != header_size or not 1 <= json_size <= header_size - 8):
            raise ValueError("Invalid ASAR header")
        raw = stream.read(json_size)
        if len(raw) != json_size:
            raise ValueError("Truncated ASAR JSON")
        header = json.loads(raw.decode("utf-8"))
        assets = header["files"]["webview"]["files"]["assets"]["files"]
        named = {name: item for name, item in assets.items()
                 if name.startswith("null-signal-spritesheet-") and name.endswith(".webp")}
        archive_size = archive.stat().st_size

        # Named sprites can include several sizes. Match only the supported
        # fingerprint. Search all packed WebPs only when names are hashed.
        candidates = []
        total_bytes = 0
        for name, item in (named or assets).items():
            if not name.endswith(".webp"):
                continue
            if not named and isinstance(item, dict) and not _is_packed_asset(item):
                continue
            absolute, size = _packed_range(item, header_size, archive_size)
            candidates.append((name, absolute, size))
            total_bytes += size
            if len(candidates) > MAX_SCAN_ASSETS or total_bytes > MAX_SCAN_BYTES:
                raise ValueError("Sprite discovery scan limit exceeded")

        matched = None
        for name, absolute, size in candidates:
            content = _read_entry(stream, absolute, size)
            if hashlib.sha256(content).hexdigest() not in hashes:
                continue
            if matched is not None:
                raise ValueError("Ambiguous compatible Null Signal sprite")
            matched = name, content
        if matched is None:
            raise ValueError("No compatible Null Signal sprite fingerprint found")
        return matched


def find_archive(location):
    """Accept an explicit ASAR, desktop executable, or installation directory."""
    path = Path(location).expanduser().resolve(strict=True)
    names = ("webview.asar", "app.asar")
    if path.is_file():
        if path.name.lower() in names:
            return path
        path = path.parent
    found = []
    for resources in (path / "resources", path / "app" / "resources"):
        for name in names:
            candidate = resources / name
            if candidate.is_file():
                found.append(candidate)
                break
    if len(found) != 1:
        raise ValueError("Could not identify one desktop installation with webview.asar or app.asar under the supplied path")
    return found[0]
