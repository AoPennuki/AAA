"""Feed an existing native recording to AAA from disk without changing any segment."""

import argparse
from pathlib import Path
import struct
import time


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("recording", type=Path)
    parser.add_argument("stream", type=Path, help="New local file. Existing files are protected.")
    parser.add_argument("--stall-at", type=float, default=10, help="Replay time in seconds at which to hold the input.")
    parser.add_argument("--stall-for", type=float, default=4, help="Seconds to hold input.")
    args = parser.parse_args()
    if args.stall_at < 4 or args.stall_for < 0:
        parser.error("The stall must be at least four seconds into the replay, with a nonnegative duration.")

    source = args.recording.read_bytes()
    data_start = 876
    if (len(source) < data_start or source[:12] != b"FFXIVREPLAY\0"
            or struct.unpack_from("<H", source, 12)[0] != 5
            or struct.unpack_from("<i", source, 72)[0] != len(source) - data_start):
        parser.error("Select a complete native FFXIVREPLAY v5 recording.")

    segments = []
    offset = data_start
    last_ms = 0
    while offset < len(source):
        _, size, ms, _ = struct.unpack_from("<HHII", source, offset)
        offset += 12 + size
        if offset > len(source) or ms < last_ms:
            parser.error("The source recording has an invalid segment.")
        segments.append((ms, offset))
        last_ms = ms
    if not segments:
        parser.error("The recording contains no segments.")

    with args.stream.open("xb") as out:
        index = 0

        def make_visible(ms):
            nonlocal index
            start = out.tell()
            end = start
            while index < len(segments) and segments[index][0] <= ms:
                end = segments[index][1]
                index += 1
            if end > start:
                out.write(memoryview(source)[start:end])
                out.flush()

        out.write(source[:data_start])
        make_visible(3000)
        out.flush()
        input(f"Run /aaadutyreplay \"{args.stream.resolve()}\". Click Play on the matching native replay, then press Enter.\n")
        started = time.monotonic()
        delay = 0
        while index < len(segments):
            elapsed = time.monotonic() - started - delay
            if not delay and args.stall_for and elapsed + 3 >= args.stall_at:
                print(f"Holding replay input for {args.stall_for:g}s.", flush=True)
                time.sleep(args.stall_for)
                delay = args.stall_for
            make_visible(int((elapsed + 3) * 1000))
            if index < len(segments):
                time.sleep(0.05)
        print(f"Complete: {len(segments):,} original segments.", flush=True)


if __name__ == "__main__":
    main()
