"""Offline candidate for one audited Steam Frame 7.2 VRLink executable.

Only patches the V4L2 OUTPUT FourCC. This does not implement codec negotiation,
validate the decoder, or enable the live paired trial. Never run as root or
target a system/Steam installation. The user supplies their own executable.
"""
import argparse
import hashlib
import pathlib
import struct

STOCK = "8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f"
CANDIDATE = "3ed23485e6e187866e3f84eaaa3b0dfbd171f99d23396c7768b2a87c8e8f537a"
# Confirmed in the uploaded ARM64 build, SVLCodecV4L2::OutputSetup:
# mov w3,#0x4548; movk w3,#0x4356,lsl#16; store as VIDEO_OUTPUT_MPLANE
# pixelformat; ioctl VIDIOC_S_FMT (0xc0d05605).
PATCHES = (
    (0x35BD4, 0x5288A903, 0x528AC823),
    (0x35BE0, 0x72A86AC3, 0x72A62603),
)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def patch(original):
    if digest(original) != STOCK:
        raise ValueError("Unsupported VRLink fingerprint; nothing written")
    if original[:6] != b"\x7fELF\x02\x01" or struct.unpack_from("<H", original, 18)[0] != 183:
        raise ValueError("Expected little-endian AArch64 ELF64")
    phoff = struct.unpack_from("<Q", original, 32)[0]
    entry, count = struct.unpack_from("<HH", original, 54)
    if entry != 56 or phoff + entry * count > len(original):
        raise ValueError("Invalid ELF program headers")
    segments = []
    for index in range(count):
        off = phoff + index * entry
        kind, flags, offset, va, _, size = struct.unpack_from("<IIQQQQ", original, off)
        if kind == 1 and flags & 1:
            if offset + size > len(original):
                raise ValueError("Invalid executable load range")
            segments.append((offset, va, size))
    modified = bytearray(original)
    for va, before, after in PATCHES:
        offsets = [offset + va - start for offset, start, size in segments
                   if start <= va and va + 4 <= start + size]
        if len(offsets) != 1 or struct.unpack_from("<I", original, offsets[0])[0] != before:
            raise ValueError("Unexpected instruction layout")
        struct.pack_into("<I", modified, offsets[0], after)
    if digest(modified) != CANDIDATE:
        raise ValueError("Unexpected candidate fingerprint")
    return bytes(modified)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("original", type=pathlib.Path)
    parser.add_argument("output", type=pathlib.Path)
    args = parser.parse_args()
    if args.original.resolve() == args.output.resolve():
        parser.error("In-place patching forbidden")
    if args.output.exists() or args.output.is_symlink():
        parser.error("Output already exists; no overwrites")
    candidate = patch(args.original.read_bytes())
    with args.output.open("xb") as out:
        out.write(candidate)
    print("Offline candidate:", args.output)
    print("SHA256:", digest(candidate))
    print("NOT installed, executed, or validated on the Frame.")


if __name__ == "__main__":
    main()
