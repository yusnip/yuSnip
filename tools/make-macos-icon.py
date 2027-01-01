#!/usr/bin/env python3
"""Generate the macOS app icon (AppIcon.icns) for yuSnip from the Windows AppIcon.ico.

The Windows icon (src/ScreenCaptureTool/Assets/Black.ico, shipped in the app as
Contents/Resources/AppIcon.ico) contains the purple 3D "XU" brand artwork at up to 256px.
macOS wants a multi-resolution .icns; the icon is upsampled to 1024px and sliced into the
standard iconset (16..512 @1x/@2x), then packed with iconutil.

Usage: tools/make-macos-icon.py [source.ico] [output.icns]
  defaults: src/ScreenCaptureTool/Assets/Black.ico
            -> src/ScreenCaptureTool.Mac/Assets/AppIcon.icns
"""
import os
import shutil
import subprocess
import sys
import tempfile

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DEFAULT_SRC = os.path.join(ROOT, "src", "ScreenCaptureTool", "Assets", "Black.ico")
DEFAULT_OUT = os.path.join(ROOT, "src", "ScreenCaptureTool.Mac", "Assets", "AppIcon.icns")


def load_source(path):
    img = Image.open(path)
    # Pick the largest frame embedded in the .ico (typically 256x256).
    if hasattr(img, "ico") and img.ico is not None:
        sizes = sorted(img.ico.sizes(), key=lambda s: s[0] * s[1])
        if sizes:
            img = img.ico.getimage(sizes[-1])
    return img.convert("RGBA")


def main():
    src = sys.argv[1] if len(sys.argv) > 1 else DEFAULT_SRC
    out = sys.argv[2] if len(sys.argv) > 2 else DEFAULT_OUT
    art = load_source(src)
    # Upsample to 1024 on a transparent canvas (macOS icon grid); keep artwork proportions.
    base = Image.new("RGBA", (1024, 1024), (0, 0, 0, 0))
    art_1024 = art.resize((1024, 1024), Image.LANCZOS)
    base.alpha_composite(art_1024)

    work = tempfile.mkdtemp(prefix="yusnip-icon-")
    try:
        iconset = os.path.join(work, "AppIcon.iconset")
        os.makedirs(iconset)
        for points, scale in [(16, 1), (16, 2), (32, 1), (32, 2), (128, 1), (128, 2),
                              (256, 1), (256, 2), (512, 1), (512, 2)]:
            px = points * scale
            name = f"icon_{points}x{points}{'@2x' if scale == 2 else ''}.png"
            img = base if px == 1024 else base.resize((px, px), Image.LANCZOS)
            img.save(os.path.join(iconset, name))
        os.makedirs(os.path.dirname(out), exist_ok=True)
        if os.path.exists(out):
            os.unlink(out)
        subprocess.check_call(["iconutil", "-c", "icns", iconset, "-o", out])
    finally:
        shutil.rmtree(work, ignore_errors=True)
    print(out)


if __name__ == "__main__":
    main()
