# Regenerates src/MannyConnect.App/Assets/MannyConnect.png and .ico (needs Pillow). Run from this folder, then copy the outputs.
from PIL import Image, ImageDraw
S = 1024
def grad(w, h):
    g = Image.new("RGBA", (w, h))
    top, bot = (59, 130, 246), (124, 58, 237)
    for y in range(h):
        t = y / (h - 1)
        c = tuple(int(top[i] + (bot[i] - top[i]) * t) for i in range(3)) + (255,)
        ImageDraw.Draw(g).line([(0, y), (w, y)], fill=c)
    return g

bg = grad(S, S)
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([32, 32, S - 32, S - 32], radius=200, fill=255)
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
img.paste(bg, (0, 0), mask)
d = ImageDraw.Draw(img)
W = 40  # stroke width

# back screen (offset up-right, translucent)
back = Image.new("RGBA", (S, S), (0, 0, 0, 0))
ImageDraw.Draw(back).rounded_rectangle([330, 190, 830, 520], radius=44, outline=(255, 255, 255, 150), width=W)
img.alpha_composite(back)

# front screen: occlude the back one with background, then outline
fx0, fy0, fx1, fy1 = 194, 330, 714, 670
occl = Image.new("L", (S, S), 0)
ImageDraw.Draw(occl).rounded_rectangle([fx0, fy0, fx1, fy1], radius=48, fill=255)
img.paste(bg, (0, 0), occl)
d = ImageDraw.Draw(img)
d.rounded_rectangle([fx0, fy0, fx1, fy1], radius=48, outline="white", width=W)
# stand
d.rectangle([434, fy1, 474, 770], fill="white")
d.rounded_rectangle([324, 760, 584, 800], radius=20, fill="white")

# fan-out: one node connecting to three (many connections)
src = (330, 500)
dsts = [(578, 410), (578, 500), (578, 590)]
for p in dsts:
    d.line([src, p], fill="white", width=26)
r = 40
d.ellipse([src[0] - r, src[1] - r, src[0] + r, src[1] + r], fill="white")
for x, y in dsts:
    d.ellipse([x - 32, y - 32, x + 32, y + 32], fill="white")

img.save("MannyConnect-1024.png")
img.resize((512, 512), Image.LANCZOS).save("MannyConnect.png")
sizes = [16, 24, 32, 48, 64, 128, 256]
img.resize((256, 256), Image.LANCZOS).save("MannyConnect.ico", sizes=[(s, s) for s in sizes])
for s in (16, 32, 48):
    img.resize((s, s), Image.LANCZOS).resize((s * 8, s * 8), Image.NEAREST).save(f"preview-{s}.png")

# simplified art for 16/24 px: thicker strokes, no fan-out lines
sm = Image.new("RGBA", (S, S), (0, 0, 0, 0)); sm.paste(bg, (0, 0), mask)
ImageDraw.Draw(back := Image.new("RGBA", (S, S), (0, 0, 0, 0))).rounded_rectangle([360, 170, 860, 500], radius=50, outline=(255, 255, 255, 170), width=80)
sm.alpha_composite(back)
o2 = Image.new("L", (S, S), 0); ImageDraw.Draw(o2).rounded_rectangle([164, 340, 724, 700], radius=50, fill=255)
sm.paste(bg, (0, 0), o2)
ds = ImageDraw.Draw(sm)
ds.rounded_rectangle([164, 340, 724, 700], radius=50, outline="white", width=80)
ds.rectangle([404, 700, 484, 790], fill="white")
ds.rounded_rectangle([284, 770, 604, 850], radius=40, fill="white")
for x in (330, 444, 558):
    ds.ellipse([x - 44, 476, x + 44, 564], fill="white")
small = {s: sm.resize((s, s), Image.LANCZOS) for s in (16, 24)}
large = {s: img.resize((s, s), Image.LANCZOS) for s in (32, 48, 64, 128, 256)}
frames = [small[16], small[24]] + [large[s] for s in (32, 48, 64, 128, 256)]
frames[-1].save("MannyConnect.ico", sizes=[f.size for f in frames], append_images=frames[:-1])
for s in (16, 24):
    small[s].resize((s * 8, s * 8), Image.NEAREST).save(f"preview-{s}.png")
