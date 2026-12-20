"""Иконка приложения: скруглённый квадрат, красная шапка, число дня.

Метафора взята из календарей macOS и iOS, но графика своя — иконку Apple
использовать нельзя. Скрипт лежит в репозитории, чтобы иконку можно было
пересобрать, а не хранить как непонятно откуда взявшийся бинарник.

    python assets/make-icon.py
"""
from PIL import Image, ImageDraw, ImageFont

OUT = "assets/app.ico"
SIZES = [16, 24, 32, 48, 64, 128, 256]

RED = (255, 59, 48)
WHITE = (255, 255, 255)
GREY = (60, 60, 67)

# Рисуем крупно и уменьшаем: так края получаются гладкими без ручного сглаживания
BASE = 1024


def draw_icon() -> Image.Image:
    img = Image.new("RGBA", (BASE, BASE), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    pad = int(BASE * 0.05)
    radius = int(BASE * 0.19)
    head_h = int(BASE * 0.25)          # красная шапка; должна быть выше скругления
    left_x, right_x = pad, BASE - pad
    top_y, bottom_y = pad, BASE - pad

    # белый лист целиком
    d.rounded_rectangle((left_x, top_y, right_x, bottom_y), radius=radius, fill=WHITE)

    # шапка: скруглённая сверху, прямая снизу
    d.rounded_rectangle((left_x, top_y, right_x, top_y + 2 * radius), radius=radius, fill=RED)
    d.rectangle((left_x, top_y + radius, right_x, top_y + head_h), fill=RED)

    # число дня по центру белого поля
    try:
        font = ImageFont.truetype("assets/fonts/Inter-Variable.ttf", int(BASE * 0.44))
    except OSError:
        font = ImageFont.load_default()

    text = "29"
    l, t, r, b = d.textbbox((0, 0), text, font=font)
    field_top, field_bottom = top_y + head_h, bottom_y
    d.text((left_x + (right_x - left_x - (r - l)) / 2 - l,
            field_top + (field_bottom - field_top - (b - t)) / 2 - t),
           text, font=font, fill=GREY)

    return img


def main() -> None:
    # Сохраняем из полноразмерного кадра: если отдать PIL уже уменьшенную
    # картинку, все размеры в файле получатся из неё, и мелкие станут кашей
    draw_icon().save(OUT, format="ICO", sizes=[(s, s) for s in SIZES])
    print(f"{OUT}: размеры {SIZES}")


if __name__ == "__main__":
    main()
