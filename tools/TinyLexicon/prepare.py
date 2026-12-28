"""Generate the pinned Russian spelling table from a local wordfreq 3.1.1 wheel."""
import argparse
import hashlib
from pathlib import Path

from build import table_rows

TABLE_HASH = "2b31a0ffcbb05d6ee943e824f87ce039247585965613cf08b3355acd9691acfe"


def prepare(wheel: Path, output: Path) -> None:
    rows = table_rows(wheel, 100)
    data = b"".join((key | tier).to_bytes(8, "little") for key, tier in sorted(rows.items()))
    if hashlib.sha256(data).hexdigest() != TABLE_HASH:
        raise ValueError("Unexpected vocabulary hash")
    with output.open("xb") as out:
        out.write(data)
    print(f"entries={len(rows)} bytes={len(data)}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wheel", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    prepare(args.wheel, args.output)
