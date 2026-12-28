"""Read Russian frequency data from the pinned wordfreq 3.1.1 wheel."""
import gzip
import hashlib
import re
import zipfile


def entries(wheel):
    with wheel.open("rb") as source:
        if hashlib.file_digest(source, "sha256").hexdigest() != (
            "4b1c6ecffc6198be3396d5cf871c4423ca71c907c231348d352dd54d62b97473"
        ):
            raise ValueError("Unexpected wordfreq wheel")
    with zipfile.ZipFile(wheel) as archive:
        data = gzip.decompress(archive.read("wordfreq/data/large_ru.msgpack.gz"))
    # Restricted cBpack reader for this pinned data only. No package import.
    header = b"\xdc\x03\x21\x82\xa6format\xa2cB\xa7version\x01"
    if not data.startswith(header):
        raise ValueError("Unexpected cBpack header")
    offset = len(header)

    def length(base, codes):
        nonlocal offset
        marker = data[offset]
        offset += 1
        if base <= marker < base + (32 if base == 0xA0 else 16):
            return marker - base
        size = codes[marker]
        offset += size
        return int.from_bytes(data[offset - size:offset], "big")

    for bucket in range(800):
        for _ in range(length(0x90, {0xDC: 2, 0xDD: 4})):
            n = length(0xA0, {0xD9: 1, 0xDA: 2, 0xDB: 4})
            word = data[offset:offset + n].decode("utf-8").replace("ё", "е")
            offset += n
            if re.fullmatch("[а-я]{4,}", word):
                yield word, 900 - bucket
    if offset != len(data):
        raise ValueError("Trailing bytes in cBpack")


def table_rows(wheel, threshold):
    rows = {}
    for word, frequency in entries(wheel):
        if frequency < threshold:
            break
        key = 0xCBF29CE484222325
        for ch in word:
            key = ((key ^ (ord(ch) - ord("а") + 1)) * 0x100000001B3) & 0xFFFFFFFFFFFFFFFF
        rows.setdefault(key & ~255, max(1, min(255, frequency - 200)))
    return rows
