"""Draws Storage Cleaner's icon: a small treemap (the app's signature view) on a dark rounded tile.

Run:  python tools/make_icon.py   ->  src/StorageCleaner.App/Assets/StorageCleaner.ico
Small sizes use fewer, larger tiles so they stay readable.
"""
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "src" / "StorageCleaner.App" / "Assets"

BG = (31, 36, 48, 255)
BORDER = (70, 80, 100, 255)
# Colours from Controls/CategoryPalette.cs (video, documents, images, archives, audio, code)
VIDEO, DOC, IMAGE, ARCHIVE, AUDIO, CODE = (0xE8, 0x61, 0x8C), (0x5A, 0xA9, 0xF0), (0x5B, 0xC0, 0x7A), (0xEE, 0x8A, 0x4E), (0xA9, 0x8B, 0xF0), (0x3C, 0xC6, 0xC4)

# Tiles in a unit square: (x0, y0, x1, y1, colour). A squarified-looking layout, largest first.
DETAILED = [
    (0.00, 0.00, 0.58, 0.62, VIDEO),
    (0.58, 0.00, 1.00, 0.38, DOC),
    (0.58, 0.38, 1.00, 0.62, IMAGE),
    (0.00, 0.62, 0.40, 1.00, ARCHIVE),
    (0.40, 0.62, 0.72, 1.00, AUDIO),
    (0.72, 0.62, 1.00, 1.00, CODE),
]
SIMPLE = [
    (0.00, 0.00, 0.58, 0.60, VIDEO),
    (0.58, 0.00, 1.00, 0.60, DOC),
    (0.00, 0.60, 0.50, 1.00, ARCHIVE),
    (0.50, 0.60, 1.00, 1.00, IMAGE),
]


def draw(size: int) -> Image.Image:
    scale = 8 if size < 64 else 4  # supersample, then downscale for smooth edges
    s = size * scale
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    radius = s * 0.20
    d.rounded_rectangle((0, 0, s - 1, s - 1), radius=radius, fill=BG, outline=BORDER, width=max(1, int(s * 0.02)))
    tiles = SIMPLE if size <= 24 else DETAILED
    pad = s * (0.16 if size > 24 else 0.14)
    gap = s * (0.035 if size > 24 else 0.06)
    inner = s - 2 * pad
    for x0, y0, x1, y1, col in tiles:
        box = (pad + x0 * inner + gap / 2, pad + y0 * inner + gap / 2, pad + x1 * inner - gap / 2, pad + y1 * inner - gap / 2)
        d.rounded_rectangle(box, radius=s * 0.03, fill=col + (255,))
    return img.resize((size, size), Image.LANCZOS)


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
    images = [draw(n) for n in sizes]
    images[-1].save(OUT / "StorageCleaner.ico", format="ICO", sizes=[(n, n) for n in sizes], append_images=images[:-1])
    print("wrote", OUT / "StorageCleaner.ico")


if __name__ == "__main__":
    main()
