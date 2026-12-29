"""Fetch the pinned Windows client for DevelopmentClient.ps1 -Download."""

import gzip
import hashlib
import http.client
import io
import re
import ssl
import sys
import threading
import time
import zlib
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from tempfile import NamedTemporaryFile

BINARIES = "binaries.eveonline.com"
RESOURCES = "resources.eveonline.com"
MANIFEST = "eveonline_3662168.txt"
# SHA-256 of CCP's uncompressed build manifest, including the resource index checksums.
MANIFEST_SIZE = 32349
MANIFEST_SHA256 = "b180f67a5bc214df1da6964d065c536758934466bb4fb2fd93461c7dac5bb684"
INDEXES = ("resfileindex.txt", "resfileindex_Windows.txt", "resfileindex_prefetch.txt")
TLS = ssl.create_default_context()
worker = threading.local()


def fetch(host, remote, destination, size, algorithm, expected):
    for attempt in range(5):
        connection = getattr(worker, "connection", None)
        if connection is None or connection.host != host:
            if connection:
                connection.close()
            connection = worker.connection = http.client.HTTPSConnection(host, timeout=90, context=TLS)
        try:
            connection.request("GET", "/" + remote, headers={"Accept-Encoding": "gzip"})
            with connection.getresponse() as response:
                if response.status != 200:
                    raise OSError(f"HTTP {response.status}")
                compressed = response.getheader("Content-Encoding") == "gzip"
                if response.length != size and response.peek(2).startswith(b"\x1f\x8b"):
                    compressed = True
                stream = gzip.GzipFile(fileobj=response) if compressed else response
                digest = hashlib.new(algorithm)
                destination.seek(0)
                destination.truncate()
                while block := stream.read(1024 * 1024):
                    if destination.tell() + len(block) > size:
                        raise ValueError("File exceeds expected size")
                    destination.write(block)
                    digest.update(block)
                if destination.tell() != size or digest.hexdigest() != expected:
                    raise ValueError("File size or checksum mismatch")
                return
        except (OSError, EOFError, zlib.error, http.client.HTTPException, ValueError) as error:
            connection.close()
            if attempt == 4:
                raise RuntimeError(f"Failed to download https://{host}/{remote}: {error}") from error
            time.sleep(2**attempt)


def entries(lines, binary=False):
    for line in lines:
        if not line.strip():
            continue
        uri, remote, checksum, size, *_ = line.strip().split(",")
        if not re.fullmatch(r"[a-f0-9]{2}/[a-f0-9_]+", remote):
            raise ValueError(f"Invalid CDN path: {remote}")
        if binary:
            if not uri.startswith("app:/") or "\\" in uri or ":" in uri[5:] or ".." in uri.split("/"):
                raise ValueError(f"Invalid client path: {uri}")
            yield "tq/" + uri[5:], (BINARIES, remote, int(size), checksum)
        else:
            yield "ResFiles/" + remote, (RESOURCES, remote, int(size), checksum)


def download(root, files):
    def save(name):
        host, remote, size, checksum = files[name]
        path = (root / name).resolve()
        if not path.is_relative_to(root):
            raise ValueError(f"Path outside development folder: {name}")
        if path.is_file() and path.stat().st_size == size:
            with path.open("rb") as source:
                if hashlib.file_digest(source, "md5").hexdigest() == checksum:
                    return
        output = NamedTemporaryFile(dir=path.parent, delete=False)
        temporary = Path(output.name)
        try:
            with output:
                fetch(host, remote, output, size, "md5", checksum)
            temporary.replace(path)
        finally:
            temporary.unlink(missing_ok=True)

    names = list(files)
    for folder in {Path(name).parent for name in names}:
        directory = (root / folder).resolve()
        if not directory.is_relative_to(root):
            raise ValueError(f"Path outside development folder: {folder}")
        directory.mkdir(parents=True, exist_ok=True)
    print(f"Checking {len(names)} files ({sum(item[2] for item in files.values()) / 2**30:.2f} GiB)", flush=True)
    with ThreadPoolExecutor(max_workers=12) as pool:
        for start in range(0, len(names), 500):
            batch = names[start:start + 500]
            list(pool.map(save, batch))
            print(f"Verified {start + len(batch)}/{len(names)}", flush=True)


def main(root):
    if (root / ".eden-build-3662168").read_text() != "3662168":
        raise ValueError("Run DevelopmentClient.ps1 -Download with a dedicated development folder.")
    with io.BytesIO() as manifest:
        fetch(BINARIES, MANIFEST, manifest, MANIFEST_SIZE, "sha256", MANIFEST_SHA256)
        manifest.seek(0)
        download(root, dict(entries(manifest.read().decode("utf-8-sig").splitlines(), binary=True)))
    resources = {}
    for name in INDEXES:
        with (root / "tq" / name).open(encoding="utf-8-sig") as index:
            resources.update(entries(index))
    download(root, resources)


if __name__ == "__main__":
    if len(sys.argv) != 2 or sys.version_info < (3, 11):
        sys.exit("Use DevelopmentClient.ps1 -Download with Python 3.11 or later.")
    try:
        main(Path(sys.argv[1]).resolve())
    except (OSError, RuntimeError, ValueError) as error:
        sys.exit(str(error))
