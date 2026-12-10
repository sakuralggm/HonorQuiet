"""Render our SVG's geometry into a multi-size Windows icon (requires Pillow).

The SVG and this renderer share the same cubic paths; no downloaded artwork.
Normal app builds use the checked-in ICO and need no Python dependency.
"""
import math
from pathlib import Path
from PIL import Image, ImageDraw

root = Path(__file__).resolve().parents[1]
scale = 4
canvas = Image.new('RGBA', (256 * scale, 256 * scale))
draw = ImageDraw.Draw(canvas)
draw.rounded_rectangle(tuple(v * scale for v in (12, 12, 244, 244)), radius=52 * scale, fill='#e8f8ff', outline='#b3deed', width=3 * scale)
points = [(120, 111)]
for p1, p2, p3 in [((100, 93), (100, 51), (130, 41)), ((160, 31), (185, 57), (179, 82)), ((173, 105), (146, 120), (131, 120))]:
    p0 = points[-1]
    for i in range(1, 81):
        t = i / 80
        points.append(tuple((1-t)**3 * p0[j] + 3*(1-t)**2*t*p1[j] + 3*(1-t)*t*t*p2[j] + t**3*p3[j] for j in (0, 1)))
for angle in (0, 120, 240):
    c, s = math.cos(math.radians(angle)), math.sin(math.radians(angle))
    rotated = [((128 + (x-128)*c - (y-128)*s)*scale, (128 + (x-128)*s + (y-128)*c)*scale) for x, y in points]
    draw.polygon(rotated, fill='#158f9d')
for radius, color in [(19, '#ffffff'), (8, '#246275')]:
    draw.ellipse(tuple(v * scale for v in (128-radius, 128-radius, 128+radius, 128+radius)), fill=color)
icon = canvas.resize((256, 256), Image.Resampling.LANCZOS)
icon.save(root / 'assets/HonorQuiet.png')
sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
icon.save(root / 'assets/HonorQuiet.ico', sizes=[(n, n) for n in sizes])
sheet = Image.new('RGB', (560, 150), '#edf2f8')
pen = ImageDraw.Draw(sheet)
x = 16
for n in [16, 24, 32, 48, 64, 128]:
    scaled = icon.resize((n, n), Image.Resampling.LANCZOS)
    sheet.paste(scaled, (x, 8), scaled)
    pen.text((x, 136), str(n), fill='#102b46')
    x += n + 22
(root / 'work').mkdir(exist_ok=True)
sheet.save(root / 'work/icon-sizes.png')
print('Generated PNG and ICO:', sizes)
