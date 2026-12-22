"""Playlist covers: the franchise's name and the order, on a coloured background. Text and shapes
only, no artwork or logos, so nothing is spoiled and nothing is borrowed.

Usage: python3 tools/lists/covers.py [--all]     (needs Pillow; default: only the missing ones)
Writes src/Jellyfin.Plugin.WatchOrder/Covers/<playlist name slug>.jpg for every playlist.
Font: Oswald (SIL Open Font License, see fonts/OFL.txt).
"""
import colorsys
import hashlib
import os
import re
import sys

from PIL import Image, ImageDraw, ImageFont

HERE = os.path.dirname(os.path.abspath(__file__))
PLUGIN = os.path.join(HERE, "..", "..", "src", "Jellyfin.Plugin.WatchOrder")
SIZE = 600
MARGIN = 48
MCU = [f"MCU {o}{e}" for o in ("Release", "Chronological", "Sacred Timeline", "Hybrid") for e in ("", " Extended")]
ORDERS = ["Release", "Chronological", "Sacred Timeline", "Hybrid", "Fan Order", "Optimized", "Machete"]
# Franchise -> accent colour; any other gets one worked out from its name.
ACCENTS = {
    "Arrowverse": "#1f9d55", "MCU": "#d62828", "Alien & Predator": "#7cb518", "Avatar": "#1893c8",
    "Avatar: The Last Airbender": "#e0792b", "Batman TAS": "#c2410c", "Battlestar Galactica": "#8a5a44",
    "Breaking Bad": "#2f855a", "DCAU": "#2563eb", "DCEU": "#475f94", "DCU": "#1d4ed8", "Doctor Who": "#1e4fa3",
    "Fast & Furious": "#ea580c", "Final Destination": "#7f1d1d", "Harry Potter": "#8b1e3f", "Hunger Games": "#c98a12",
    "Indiana Jones": "#a8672a", "James Bond": "#9a7b2f", "John Wick": "#5b4bb7", "Jurassic Park": "#c0392b",
    "Mad Max": "#d97706", "Middle-earth": "#5a7d3a", "Mission: Impossible": "#b91c1c", "One Chicago": "#b4232c",
    "Rocky & Creed": "#b3261e", "Saved by the Bell": "#d6338a", "Star Trek": "#1f6fb2", "Star Wars": "#c9a40f",
    "Stargate": "#3b82a0", "The Boys": "#9f1239", "The Conjuring": "#5f5a52", "The Matrix": "#15803d",
    "The Wire": "#4b6a88", "Transformers": "#6d3fc0", "Wizarding World": "#5b3a86", "X-Men": "#caa017",
}


def slug(name):
    """Same as PlaylistCovers.Slug in the plugin."""
    return re.sub(r"[^a-z0-9]+", "-", name.lower().replace("'", "")).strip("-")


def playlists():
    names = ["Arrowverse", *MCU]
    folder = os.path.join(PLUGIN, "Lists")
    for f in sorted(os.listdir(folder)):
        if f.endswith(".txt"):
            names.append(next(l.split(":", 1)[1].strip() for l in open(os.path.join(folder, f), encoding="utf-8")
                              if l.startswith("playlist:")))
    return names


def split(name):
    """'MCU Release Extended' -> ('MCU', 'Release', True)."""
    extended = name.endswith(" Extended")
    base = name.removesuffix(" Extended")
    order = next((o for o in ORDERS if base.endswith(" " + o)), "")
    return base.removesuffix(" " + order) if order else base, order, extended


def rgb(accent, lightness):
    """The accent's hue at a given lightness (0-1)."""
    h, _, s = colorsys.rgb_to_hls(*(int(accent[i:i + 2], 16) / 255 for i in (1, 3, 5)))
    return tuple(round(c * 255) for c in colorsys.hls_to_rgb(h, lightness, min(s, .85)))


def font(size, bold=True):
    return ImageFont.truetype(os.path.join(HERE, "fonts", f"Oswald_{'700Bold' if bold else '500Medium'}.ttf"), size)


def fit(draw, text, width, height):
    """The largest type that fits, breaking the words over up to four lines."""
    words = text.split()
    for size in range(200, 30, -4):
        f, lines = font(size), [""]
        for w in words:
            trial = (lines[-1] + " " + w).strip()
            if draw.textlength(trial, f) <= width or not lines[-1]:
                lines[-1] = trial
            else:
                lines.append(w)
        if len(lines) <= 4 and all(draw.textlength(l, f) <= width for l in lines) and len(lines) * size * 1.12 <= height:
            return f, lines, size * 1.12
    raise ValueError(f"'{text}' doesn't fit")


def motif(draw, order, colour, faint):
    """A small picture of the order, across the foot of the cover."""
    left, right, y = MARGIN, SIZE - MARGIN, 440
    n = 9
    step = (right - left) / (n - 1)
    if order == "Release":          # steady steps upwards
        w = 34
        for i in range(n):
            x = left + i * (right - left - w) / (n - 1)
            draw.rectangle([x, y + 24 - 7 * i, x + w, y + 34], fill=colour if i % 2 == 0 else faint)
    elif order in ("Chronological", "Sacred Timeline"):   # points on a timeline
        draw.line([left, y, right, y], fill=faint, width=6)
        for i in range(n):
            r = 15 if i % 3 == 0 else 8
            x = min(max(left + i * step, left + r), right - r)
            draw.ellipse([x - r, y - r, x + r, y + r], fill=colour)
    else:                            # two strands woven together
        for i in range(n - 1):
            x = left + i * step
            a, b = (y - 22, y + 22) if i % 2 == 0 else (y + 22, y - 22)
            draw.line([x, b, x + step, a], fill=faint, width=6)
            draw.line([x, a, x + step, b], fill=colour, width=6)


def cover(name):
    franchise, order, extended = split(name)
    digest = hashlib.sha256(franchise.encode()).hexdigest()
    fallback = "#" + "".join(f"{round(c * 255):02x}" for c in colorsys.hls_to_rgb(int(digest[:4], 16) / 65535, .42, .6))
    accent = ACCENTS.get(franchise, fallback)
    top, bottom = rgb(accent, .30), rgb(accent, .09)
    image = Image.new("RGB", (SIZE, SIZE))
    draw = ImageDraw.Draw(image)
    for y in range(SIZE):
        t = y / SIZE
        draw.line([0, y, SIZE, y], fill=tuple(round(a + (b - a) * t) for a, b in zip(top, bottom)))
    bright = rgb(accent, .66)
    f, lines, height = fit(draw, franchise.upper(), SIZE - 2 * MARGIN, 330)
    y = 36
    for line in lines:
        draw.text((MARGIN - 3, y), line, font=f, fill="#ffffff", anchor="la")
        y += height
    motif(draw, order, bright, rgb(accent, .38))
    label = (order.upper() if order else "ALL SHOWS IN ORDER")
    if label in ("RELEASE", "CHRONOLOGICAL", "MACHETE", "HYBRID", "OPTIMIZED"):
        label += " ORDER"
    small = font(46, bold=False)
    draw.text((MARGIN, 552), label, font=small, fill=bright, anchor="ls")
    if extended:
        tag, tf = "EXTENDED", font(30)
        w = draw.textlength(tag, tf)
        x = MARGIN
        draw.rounded_rectangle([x, 336, x + w + 28, 384], 8, fill=bright)
        draw.text((x + 14, 360), tag, font=tf, fill=bottom, anchor="lm")
    return image


def main():
    out = os.path.join(PLUGIN, "Covers")
    os.makedirs(out, exist_ok=True)
    made = 0
    for name in playlists():
        path = os.path.join(out, slug(name) + ".jpg")
        if "--all" in sys.argv or not os.path.exists(path):
            cover(name).save(path, quality=88, optimize=True)
            made += 1
    print(f"Made {made} covers.")


if __name__ == "__main__":
    main()
