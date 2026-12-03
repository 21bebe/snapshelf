"""Draws the Snapshelf app icon (gradient squircle + stacked photo cards) and writes .ico / .png."""
import sys
from PIL import Image, ImageDraw, ImageFilter

S = 2048  # working resolution, downsampled later for crisp edges


def lerp(a, b, t):
    return tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(len(a)))


def gradient(size, stops, diagonal=True):
    w, h = size
    img = Image.new("RGBA", size)
    px = img.load()
    for y in range(h):
        for x in range(w):
            t = ((x / w) + (y / h)) / 2 if diagonal else y / h
            for i in range(len(stops) - 1):
                p0, c0 = stops[i]
                p1, c1 = stops[i + 1]
                if p0 <= t <= p1:
                    px[x, y] = lerp(c0, c1, (t - p0) / (p1 - p0)) + (255,)
                    break
    return img


def small_gradient(size, stops, diagonal=True):
    # Build at low res and upscale: same look, far faster than per-pixel at 2048.
    g = gradient((256, 256), stops, diagonal)
    return g.resize(size, Image.BICUBIC)


def rounded_mask(size, radius):
    m = Image.new("L", size, 0)
    ImageDraw.Draw(m).rounded_rectangle([0, 0, size[0] - 1, size[1] - 1], radius=radius, fill=255)
    return m


def background(size, margin):
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    inner = size - margin * 2
    bg = small_gradient((inner, inner), [
        (0.0, (99, 102, 241)),   # indigo
        (0.55, (168, 85, 247)),  # violet
        (1.0, (236, 72, 153)),   # pink
    ])
    # soft light from the top
    gloss = small_gradient((inner, inner), [(0.0, (255, 255, 255)), (1.0, (255, 255, 255))], diagonal=False)
    gloss_alpha = small_gradient((inner, inner), [(0.0, (70, 70, 70)), (0.5, (0, 0, 0)), (1.0, (0, 0, 0))], diagonal=False).convert("L")
    gloss.putalpha(gloss_alpha)
    bg = Image.alpha_composite(bg, gloss)
    canvas.paste(bg, (margin, margin), rounded_mask((inner, inner), int(inner * 0.235)))
    return canvas


def photo_card(w, h, border, radius, with_picture=True, fill=(255, 255, 255, 255)):
    card = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    card.paste(Image.new("RGBA", (w, h), fill), (0, 0), rounded_mask((w, h), radius))
    if not with_picture:
        return card
    pw, ph = w - border * 2, h - border * 2
    pic = small_gradient((pw, ph), [
        (0.0, (253, 230, 138)),  # warm yellow sky
        (0.6, (251, 146, 60)),   # orange
        (1.0, (244, 114, 182)),  # pink horizon
    ], diagonal=False)
    d = ImageDraw.Draw(pic)
    # sun
    r = int(pw * 0.11)
    cx, cy = int(pw * 0.70), int(ph * 0.33)
    d.ellipse([cx - r, cy - r, cx + r, cy + r], fill=(255, 251, 235, 255))
    # mountains
    d.polygon([(-pw * 0.05, ph), (pw * 0.33, ph * 0.42), (pw * 0.62, ph)], fill=(67, 56, 202, 255))
    d.polygon([(pw * 0.30, ph), (pw * 0.68, ph * 0.55), (pw * 1.05, ph)], fill=(49, 46, 129, 255))
    card.paste(pic, (border, border), rounded_mask((pw, ph), max(1, int(radius * 0.55))))
    return card


def place(canvas, card, angle, center, shadow=True):
    rot = card.rotate(angle, resample=Image.BICUBIC, expand=True)
    x = int(center[0] - rot.width / 2)
    y = int(center[1] - rot.height / 2)
    if shadow:
        sh = Image.new("RGBA", rot.size, (30, 10, 60, 0))
        sh.putalpha(rot.getchannel("A").point(lambda a: int(a * 0.45)))
        sh = sh.filter(ImageFilter.GaussianBlur(S * 0.018))
        canvas.alpha_composite(sh, (x, y + int(S * 0.022)))
    canvas.alpha_composite(rot, (x, y))


def full_icon():
    c = background(S, int(S * 0.055))
    cw, ch = int(S * 0.50), int(S * 0.40)
    # back card: translucent, tilted left
    back = photo_card(cw, ch, 0, int(S * 0.045), with_picture=False, fill=(255, 255, 255, 110))
    place(c, back, 12, (S * 0.45, S * 0.43), shadow=False)
    # front card: the photo, tilted right
    front = photo_card(cw, ch, int(S * 0.028), int(S * 0.045))
    place(c, front, -7, (S * 0.54, S * 0.57))
    return c


def simple_icon():
    # For 16-32 px: no back card, no tilt, bigger shapes so it stays readable.
    c = background(S, int(S * 0.03))
    front = photo_card(int(S * 0.66), int(S * 0.52), int(S * 0.045), int(S * 0.07))
    place(c, front, 0, (S * 0.5, S * 0.52), shadow=False)
    return c


def main(out_dir):
    full = full_icon()
    simple = simple_icon()
    sizes = [256, 128, 64, 48, 40, 32, 24, 20, 16]
    frames = [(simple if s <= 32 else full).resize((s, s), Image.LANCZOS) for s in sizes]
    frames[0].save(f"{out_dir}/AppIcon.ico", format="ICO", sizes=[(s, s) for s in sizes], append_images=frames[1:])
    full.resize((256, 256), Image.LANCZOS).save(f"{out_dir}/AppIcon.png")
    # preview sheet: large + small sizes on dark and light backgrounds
    sheet = Image.new("RGBA", (900, 420), (32, 32, 32, 255))
    sheet.paste((243, 243, 243, 255), (0, 210, 900, 420))
    for row, y in enumerate((20, 230)):
        x = 20
        for s in (170, 64, 48, 32, 24, 16):
            img = frames[sizes.index(s)] if s in sizes else full.resize((s, s), Image.LANCZOS)
            sheet.alpha_composite(img, (x, y + (170 - s) // 2))
            x += s + 40
    sheet.save(f"{out_dir}/icon_preview.png")


if __name__ == "__main__":
    main(sys.argv[1])
