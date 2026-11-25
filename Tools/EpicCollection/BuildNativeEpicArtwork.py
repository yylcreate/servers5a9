"""Localize the existing collection button states and pack compact epic resources."""
import argparse
from io import BytesIO
from pathlib import Path
import struct
import sys
import zlib

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont


ENTRY = "sprite/interface2/collectbox/95jp_epic_titles.img"

skins = [
    dict(level=85, name="刀剑神域", file="sao_ui", box=(9, 23, 94, 47), center=35,
         colors=("#b4f1ff", "#45bfec", "#227daa"), outline="#071820", highlight="#113c53"),
    dict(level=90, name="十二生肖", file="chinese_zodiac", box=(7, 22, 94, 50), center=35,
         colors=("#fff8d3", "#f8dc9a", "#c99136"), outline="#421909", highlight="#81541f"),
    dict(level=95, name="三国志", file="chn_three_kingdom_ui", box=(14, 21, 89, 51), center=34,
         colors=("#ffefab", "#f2c755", "#976121"), outline="#2b1e08", highlight="#6c4c18"),
]

def rgb(color):
    return tuple(int(color[position:position+2], 16) for position in (1, 3, 5))

def gradient(size, colors, start, end):
    segments = [rgb(color) for color in colors]
    picture = Image.new("RGB", size)
    pen = ImageDraw.Draw(picture)
    for y in range(size[1]):
        fraction = min(1.0, max(0.0, (y-start) / max(1, end-start))) * 2
        index = min(1, int(fraction))
        blend = fraction-index
        color = tuple(round(a + (b-a)*blend) for a, b in zip(segments[index], segments[index+1]))
        pen.line((0, y, size[0], y), fill=color)
    return picture

def repair(source, skin, font_path, disabled=False):
    original = source.convert("RGBA")
    left, top, right, bottom = skin["box"]
    base = np.array(original.convert("RGB"))
    red, green, blue = [base[top:bottom, left:right, i].astype(np.int16) for i in range(3)]
    if disabled:
        glyphs = (green > 137) & (blue > 137)
    elif skin["level"] == 85:
        glyphs = (blue - red > 54) & (blue > 112)
    else:
        glyphs = (green > 139) & (red > 170) & (blue > 31)
    mask = np.zeros(base.shape[:2], dtype=np.uint8)
    mask[top:bottom, left:right] = np.where(glyphs, 255, 0)
    mask = cv2.dilate(mask, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (7, 7)))
    allowed = np.zeros_like(mask)
    allowed[top:bottom, left:right] = 255
    mask = cv2.bitwise_and(mask, allowed)
    recovered = cv2.inpaint(base, mask, 3, cv2.INPAINT_TELEA)
    restored = Image.fromarray(recovered).convert("RGBA")
    restored.putalpha(original.getchannel("A"))

    scale = 4
    size = (original.width * scale, original.height * scale)
    face = ImageFont.truetype(str(font_path), (19 if skin["level"] == 85 else 18)*scale)
    label = f'{skin["level"]}级史诗'
    colors = ("#d2d2d2", "#b7b7b7", "#737373") if disabled else skin["colors"]
    outline = "#171717" if disabled else skin["outline"]
    highlight = "#4c4c4c" if disabled else skin["highlight"]
    center = (51*scale, skin["center"]*scale)
    fill_mask = Image.new("L", size)
    ImageDraw.Draw(fill_mask).text(center, label, font=face, anchor="mm", fill=255, stroke_width=1)
    type_layer = Image.new("RGBA", size)
    draw = ImageDraw.Draw(type_layer)
    draw.text((center[0]+scale, center[1]+scale), label, font=face, anchor="mm",
              fill=outline, stroke_width=2*scale, stroke_fill=outline)
    draw.text(center, label, font=face, anchor="mm", fill=outline,
              stroke_width=round(1.6*scale), stroke_fill=outline)
    draw.text(center, label, font=face, anchor="mm", fill=highlight,
              stroke_width=round(0.65*scale), stroke_fill=highlight)
    start, end = fill_mask.getbbox()[1::2]
    type_layer.paste(gradient(size, colors, start, end), mask=fill_mask)
    overlay = type_layer.resize(original.size, Image.Resampling.LANCZOS)
    cropped = overlay.crop((left, top, right, bottom))
    restored.alpha_composite(cropped, (left, top))
    diff = np.any(np.array(original) != np.array(restored), axis=2)
    assert np.count_nonzero(diff & (allowed == 0)) == 0
    return restored


def encode_img(frames):
    index = BytesIO()
    payload = BytesIO()
    for frame in frames:
        width, height = frame.size
        encoded = zlib.compress(frame.tobytes('raw', 'BGRA'), level=9)
        index.write(struct.pack('<9I', 16, 6, width, height, len(encoded), 0, 0, width, height))
        payload.write(encoded)
    return b'Neople Img File\x00' + struct.pack('<4I', len(index.getvalue()), 0, 2, len(frames)) + index.getvalue() + payload.getvalue()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--npk-codec", type=Path, required=True)
    parser.add_argument("--source-npk", type=Path, required=True)
    parser.add_argument("--font", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    if args.out.exists():
        parser.error("use a new output path")

    sys.path.insert(0, str(args.npk_codec.resolve().parent))
    import img_recode
    import img_preview
    import npk_merge

    original = {entry["name"]: entry["payload"] for entry in npk_merge.parse(args.source_npk)["entries"]}
    slot = Image.new("RGBA", (36, 36))
    ImageDraw.Draw(slot).rectangle((1, 1, 34, 34), fill=(12, 10, 7, 216), outline="#b38e49")
    frames = [slot]
    for skin in skins:
        path = f'sprite/interface2/collectbox/{skin["file"]}.img'
        _, source_frames = img_recode.parse(original[path])
        for state in range(1, 5):
            source = source_frames[state]
            size = (source["w"], source["h"])
            if size != (102, 70) or struct.unpack("<4i", source["fields"]) != (0, 0, *size):
                raise ValueError(f"Unexpected original layout for level {skin['level']} state {state}")
            payload = zlib.decompress(source["payload"]) if source["comp"] == 6 else source["payload"]
            pixels = img_preview.frame_rgba(source["type"], payload, *size)
            frame = Image.frombytes("RGBA", size, pixels)
            frames.append(repair(frame, skin, args.font, disabled=state == 4))

    image = encode_img(frames)
    raw_name = bytes(a ^ b for a, b in zip(ENTRY.encode("ascii").ljust(npk_merge.NAME, b"\x00"), npk_merge.KEY))
    npk_merge.write_pack({"entries": [{"name": ENTRY, "payload": image, "raw_name": raw_name}]}, {}, args.out)
    result = npk_merge.parse(args.out)
    if len(result["entries"]) != 1 or result["entries"][0]["name"] != ENTRY or result["entries"][0]["payload"] != image:
        raise ValueError("collection NPK did not round trip")
    print("PASS one compact slot and twelve localized button frames")


if __name__ == "__main__":
    main()
