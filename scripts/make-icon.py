#!/usr/bin/env python3
"""Resize the approved AI Account Manager artwork for Windows and Linux (requires Pillow).

    python3 scripts/make-icon.py --preview packaging/linux/dsh-account-manager.png
"""
import argparse
from pathlib import Path
from PIL import Image

SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)
MASTER = Path(__file__).resolve().parents[1] / "packaging" / "app-icon.png"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", default="src/AccountManager.App/Assets/app.ico")
    parser.add_argument("--preview", default=None)
    args = parser.parse_args()
    with Image.open(MASTER) as master:
        frames = [master.resize((s, s), Image.Resampling.LANCZOS) for s in SIZES]
    frames[-1].save(args.out, format="ICO", sizes=[(s, s) for s in SIZES], append_images=frames[:-1])
    if args.preview: frames[-1].save(args.preview, format="PNG")
    print("wrote", args.out)


if __name__ == "__main__":
    main()
