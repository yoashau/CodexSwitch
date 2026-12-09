"""Build unified multi-resolution icons from design/icon.svg without external dependencies.

All physical sizes share 1-epx monoline strokes on a 16-epx grid, pixel-hinted
on horizontal guide strokes so every taskbar DPI renders crisply alongside
Windows 11 native volume and network icons.
"""
from __future__ import annotations

import math
import re
import struct
import zlib
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "design" / "icon.svg"
ASSET_DIR = ROOT / "assets"
# Every integer tray/taskbar pixel size 16..64 (100%..400% DPI + fractional scales)
# plus standard Shell/Explorer large sizes up to 256px.
SIZES = (16, 20, 24, 28, 32, 36, 40, 48, 56, 64, 72, 80, 96, 128, 256)
ICON_SIZES = tuple(sorted(set(SIZES) | set(range(16, 65))))
THEMES = (
    ("CodexSwitch.ico", "CodexSwitch.png", (0, 0, 0), 228),
    ("CodexSwitch-dark.ico", "CodexSwitch-dark.png", (255, 255, 255), 255),
)


def _strip_ns(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def _segments(size: int, root: ET.Element):
    guides = tuple(
        tuple(float(v) for v in root.attrib.get(f"data-snap-{axis}", "").split())
        for axis in ("x", "y")
    )

    def hint(value: float, axis: int) -> float:
        levels = guides[axis]
        width = size / 16.0
        if value in levels:
            return (math.floor(value * width - width / 2 + 0.5) + width / 2) / width
        return value

    for element in root:
        tag = _strip_ns(element.tag)
        if tag == "circle":
            cx = hint(float(element.attrib["cx"]), 0)
            cy = hint(float(element.attrib["cy"]), 1)
            r = float(element.attrib["r"])
            steps = 72
            pts = [
                (cx + r * math.cos(2 * math.pi * i / steps),
                 cy + r * math.sin(2 * math.pi * i / steps))
                for i in range(steps + 1)
            ]
            for a, b in zip(pts, pts[1:]):
                yield element, a, b
        elif tag == "path":
            tokens = iter(re.findall(r"[MLQZ]|-?\d+(?:\.\d+)?", element.attrib["d"]))
            point = start = (0.0, 0.0)
            for cmd in tokens:
                if cmd == "Z":
                    yield element, point, start
                    point = start
                    continue
                end = (hint(float(next(tokens)), 0), hint(float(next(tokens)), 1))
                if cmd == "M":
                    point = start = end
                elif cmd == "L":
                    yield element, point, end
                    point = end
                elif cmd == "Q":
                    ctrl = end
                    end = (hint(float(next(tokens)), 0), hint(float(next(tokens)), 1))
                    origin = point
                    for step in range(1, 33):
                        t = step / 32.0
                        sample = (
                            (1 - t) ** 2 * origin[0] + 2 * (1 - t) * t * ctrl[0] + t * t * end[0],
                            (1 - t) ** 2 * origin[1] + 2 * (1 - t) * t * ctrl[1] + t * t * end[1],
                        )
                        yield element, point, sample
                        point = sample
                else:
                    raise ValueError(f"Unsupported SVG command {cmd}")


def render(size: int, color: tuple[int, int, int], *, opacity: int, samples: int | None = None) -> bytes:
    """Supersample and union all strokes into a straight-alpha RGBA bitmap."""
    if samples is None:
        samples = 12 if size <= 48 else (6 if size <= 96 else 4)
    side = size * samples
    scale = side / 16.0
    mask = bytearray(side * side)
    root = ET.parse(SOURCE).getroot()
    default_stroke_width = float(root.attrib.get("stroke-width", "1"))

    for element, a, b in _segments(size, root):
        stroke_width = float(element.attrib.get("stroke-width", default_stroke_width))
        radius = stroke_width * scale / 2.0
        r2 = radius * radius
        ax, ay = a[0] * scale, a[1] * scale
        bx, by = b[0] * scale, b[1] * scale
        dx, dy = bx - ax, by - ay
        length2 = dx * dx + dy * dy
        y0 = max(0, math.floor(min(ay, by) - radius))
        y1 = min(side, math.ceil(max(ay, by) + radius))
        x0 = max(0, math.floor(min(ax, bx) - radius))
        x1 = min(side, math.ceil(max(ax, bx) + radius))
        for y in range(y0, y1):
            py = y + 0.5 - ay
            row = y * side
            for x in range(x0, x1):
                px = x + 0.5 - ax
                t = max(0.0, min(1.0, (px * dx + py * dy) / length2)) if length2 else 0.0
                ex = px - t * dx
                ey = py - t * dy
                if ex * ex + ey * ey <= r2:
                    mask[row + x] = 1

    rgba = bytearray(size * size * 4)
    denom = samples * samples
    for y in range(size):
        for x in range(size):
            cover = 0
            for sy in range(y * samples, (y + 1) * samples):
                row = sy * side + x * samples
                cover += sum(mask[row : row + samples])
            alpha = round(opacity * cover / denom)
            offset = (y * size + x) * 4
            rgba[offset : offset + 4] = bytes((*color, alpha))
    return bytes(rgba)


def encode_png(width: int, height: int, rgba: bytes) -> bytes:
    def chunk(tag: bytes, payload: bytes) -> bytes:
        return (
            struct.pack(">I", len(payload))
            + tag
            + payload
            + struct.pack(">I", zlib.crc32(tag + payload) & 0xFFFFFFFF)
        )

    raw = bytearray()
    stride = width * 4
    for y in range(height):
        raw.append(0)
        raw.extend(rgba[y * stride : (y + 1) * stride])
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
        + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
        + chunk(b"IEND", b"")
    )


def bmp_entry(size: int, rgba: bytes) -> bytes:
    xor = bytearray()
    for y in range(size - 1, -1, -1):
        row = y * size * 4
        for x in range(size):
            red, green, blue, alpha = rgba[row + x * 4 : row + x * 4 + 4]
            xor.extend((blue, green, red, alpha))
    mask_stride = ((size + 31) // 32) * 4
    and_mask = bytes(mask_stride * size)
    header = struct.pack(
        "<IIIHHIIIIII",
        40,
        size,
        size * 2,
        1,
        32,
        0,
        len(xor) + len(and_mask),
        0,
        0,
        0,
        0,
    )
    return header + bytes(xor) + and_mask


def write_ico(path: Path, images: list[tuple[int, bytes]]) -> None:
    count = len(images)
    header = struct.pack("<HHH", 0, 1, count)
    entries = bytearray()
    payload = bytearray()
    offset = 6 + 16 * count
    for size, rgba in images:
        # Use 32-bit DIB BMP for tray/small sizes <= 64px (universal GDI/shell support)
        # and lossless PNG for large sizes > 64px (compact & standard Vista+ ICO format).
        blob = bmp_entry(size, rgba) if size <= 64 else encode_png(size, size, rgba)
        entries.extend(
            struct.pack(
                "<BBBBHHII",
                size if size < 256 else 0,
                size if size < 256 else 0,
                0,
                0,
                1,
                32,
                len(blob),
                offset,
            )
        )
        payload.extend(blob)
        offset += len(blob)
    path.write_bytes(header + bytes(entries) + bytes(payload))


def build() -> None:
    ASSET_DIR.mkdir(parents=True, exist_ok=True)
    for icon_name, png_name, color, opacity in THEMES:
        images = [(size, render(size, color, opacity=opacity)) for size in ICON_SIZES]
        write_ico(ASSET_DIR / icon_name, images)
        png_rgba = dict(images)[256]
        (ASSET_DIR / png_name).write_bytes(encode_png(256, 256, png_rgba))
        print(f"wrote {icon_name} ({(ASSET_DIR / icon_name).stat().st_size} bytes) and {png_name}")


if __name__ == "__main__":
    build()
