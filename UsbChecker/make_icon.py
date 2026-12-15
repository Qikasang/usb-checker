"""生成程序图标：app.ico（Windows）和 ../mac/AppIcon.icns（macOS）。图案是一个 USB-C 口。"""
from pathlib import Path
from PIL import Image, ImageDraw

S = 1024
DARK, WHITE, BLUE = (17, 20, 28, 255), (255, 255, 255, 255), (77, 184, 255, 255)


def draw(small=False):
    """small：给 32 像素以下用的版本，留白更少、线条更粗。"""
    pad, (x, y), stroke, half = (16, (84, 264), 88, 150) if small else (64, (176, 336), 60, 132)
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((pad, pad, S - pad, S - pad), 210, fill=DARK)
    d.rounded_rectangle((x, y, S - x, S - y), S // 2 - y, outline=WHITE, width=stroke)
    d.rounded_rectangle((512 - half - stroke / 2, 512 - stroke / 2, 512 + half + stroke / 2, 512 + stroke / 2), stroke / 2, fill=BLUE)
    return img


big, little = draw(), draw(small=True)
here = Path(__file__).parent
sizes = (256, 128, 64, 48, 40, 32, 24, 20, 16)
frames = [(little if n < 40 else big).resize((n, n), Image.LANCZOS) for n in sizes]
frames[0].save(here / "app.ico", sizes=[(n, n) for n in sizes], append_images=frames[1:])
mac = here.parent / "mac"
mac.mkdir(exist_ok=True)
big.save(mac / "AppIcon.icns")
docs = here.parent / "docs"
docs.mkdir(exist_ok=True)
big.resize((256, 256), Image.LANCZOS).save(docs / "logo.png")
