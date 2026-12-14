"""Fetch verified build dependencies from their upstream release locations."""

from argparse import ArgumentParser
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import sys
import tarfile
from tempfile import NamedTemporaryFile
from urllib.request import Request, urlopen


ROOT = Path(__file__).resolve().parents[1]
OPENVR_URL = "https://raw.githubusercontent.com/ValveSoftware/openvr/v2.15.6/headers/openvr_driver.h"
OPENVR_SHA256 = "1036efe998d63e82d1d3db2b32a2f58df4a8eeaf5280f50aaf28220ff60a40ab"
VGAMEPAD_URL = (
    "https://files.pythonhosted.org/packages/8a/54/"
    "0eaddc33f84247963af078f364b37153d09fcd6cdc398f243ec3e8842c56/vgamepad-0.1.0.tar.gz"
)
VGAMEPAD_SHA256 = "57f6bd01aec0c172947517fb782d150ef9b285f7f4d524c317374fa5c24a89de"
VIGEM_MEMBER = "vgamepad-0.1.0/vgamepad/win/vigem/client/x64/ViGEmClient.dll"
VIGEM_SHA256 = "2bf0cb1d809039573c922737d298a1653d4dbc61408060ff45a9bcfde82e97d2"


def verify(data: bytes, expected: str, label: str) -> None:
    if sha256(data).hexdigest() != expected:
        raise ValueError(f"SHA-256 mismatch for {label}")


def download(url: str, expected: str) -> bytes:
    request = Request(url, headers={"User-Agent": "CF20-Controller dependency fetcher"})
    with urlopen(request, timeout=45) as response:
        data = response.read()
    verify(data, expected, url)
    return data


def fetch_vigem() -> bytes:
    archive = download(VGAMEPAD_URL, VGAMEPAD_SHA256)
    with tarfile.open(fileobj=BytesIO(archive), mode="r:gz") as package:
        member = package.getmember(VIGEM_MEMBER)
        if not member.isfile():
            raise ValueError(f"Invalid archive member {member.name}")
        with package.extractfile(member) as binary:
            return binary.read()


def ensure(relative: str, expected: str, fetch) -> None:
    target = ROOT / relative
    if target.exists():
        verify(target.read_bytes(), expected, relative)
        print(f"Verified {relative}")
        return

    data = fetch()
    verify(data, expected, relative)
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with NamedTemporaryFile(dir=target.parent, delete=False) as handle:
            temporary = Path(handle.name)
            handle.write(data)
        # If another invocation publishes the same file first, verify it as well.
        if target.exists():
            verify(target.read_bytes(), expected, relative)
        else:
            try:
                temporary.rename(target)
            except FileExistsError:
                verify(target.read_bytes(), expected, relative)
    finally:
        if temporary is not None and temporary.exists():
            temporary.unlink()
    print(f"Verified {relative}")


def main() -> int:
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("dependency", nargs="?", choices=("all", "openvr", "vigem"), default="all")
    args = parser.parse_args()
    try:
        if args.dependency in ("all", "openvr"):
            ensure("third_party/openvr/openvr_driver.h", OPENVR_SHA256,
                   lambda: download(OPENVR_URL, OPENVR_SHA256))
        if args.dependency in ("all", "vigem"):
            ensure("third_party/vigem/ViGEmClient.dll", VIGEM_SHA256, fetch_vigem)
    except (OSError, ValueError, KeyError, tarfile.TarError) as error:
        print(f"Dependency download failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
