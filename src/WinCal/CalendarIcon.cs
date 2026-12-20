using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Media.Imaging;

// System.Drawing и System.Windows.Media спорят за Color, FontFamily и прочее.
// Рисуем через System.Drawing, а из Media нужен только тип значка окна.
using ImageSource = System.Windows.Media.ImageSource;

namespace WinCal;

/// <summary>
/// Значок с текущим числом — как иконка Calendar в macOS. Рисуется на ходу:
/// нарисованное в файле число врёт каждый день, кроме одного.
///
/// Пропорции сняты с assets/app.ico, но в мелких размерах шапка тоньше, а
/// число крупнее: в 16 пикселях иконка работает пиктограммой, и двузначное
/// число по оригинальным пропорциям там просто не читается.
/// </summary>
internal static class CalendarIcon
{
    /// <summary>Цвет шапки — тот же, что у линии текущего времени в вёрстке.</summary>
    private static readonly Color HeadColor = Color.FromArgb(0xFF, 0x3B, 0x30);
    private static readonly Color DigitColor = Color.FromArgb(0x23, 0x23, 0x2B);

    /// <summary>Размеры, которые Windows просит у значка в трее и на кнопках.</summary>
    private static readonly int[] Sizes = [16, 20, 24, 32, 48, 64];

    /// <summary>Значок для области уведомлений — сразу во всех размерах.</summary>
    public static Icon Tray(int day)
    {
        using var stream = new MemoryStream(Ico(day, Sizes));
        return new Icon(stream);
    }

    /// <summary>
    /// Размеры для значка-файла: ярлык панели задач Windows масштабирует и под
    /// увеличенный DPI, и под список переходов, поэтому нужны кадры крупнее.
    /// </summary>
    private static readonly int[] FileSizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];

    /// <summary>
    /// Значок с числом в виде .ico-файла — для ярлыков, которым нужен путь,
    /// а не готовый объект. Файл на каждое число свой: Проводник кэширует
    /// значок по пути, и перезапись одного файла он бы не заметил.
    /// </summary>
    public static string SaveFile(int day, string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"day-{day:00}.ico");
        File.WriteAllBytes(path, Ico(day, FileSizes));
        return path;
    }

    /// <summary>Значок окна: WPF берёт ImageSource, хватит одного крупного кадра.</summary>
    public static ImageSource ForWindow(int day)
    {
        using var bitmap = Frame(day, 64);
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        png.Position = 0;

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;   // иначе поток нужен и после Init
        image.StreamSource = png;
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>Собирает .ico из PNG-кадров: так Windows сама берёт нужный размер.</summary>
    private static byte[] Ico(int day, int[] sizes)
    {
        var frames = sizes.Select(size =>
        {
            using var bitmap = Frame(day, size);
            using var png = new MemoryStream();
            bitmap.Save(png, ImageFormat.Png);
            return (Size: size, Data: png.ToArray());
        }).ToList();

        using var ico = new MemoryStream();
        using var writer = new BinaryWriter(ico);

        writer.Write((short)0);              // reserved
        writer.Write((short)1);              // тип: значок
        writer.Write((short)frames.Count);

        // Данные идут после каталога, поэтому смещения считаем заранее
        var offset = 6 + frames.Count * 16;
        foreach (var frame in frames)
        {
            writer.Write((byte)(frame.Size >= 256 ? 0 : frame.Size));   // 0 означает 256
            writer.Write((byte)(frame.Size >= 256 ? 0 : frame.Size));
            writer.Write((byte)0);           // палитры нет
            writer.Write((byte)0);           // reserved
            writer.Write((short)1);          // плоскостей
            writer.Write((short)32);         // бит на пиксель
            writer.Write(frame.Data.Length);
            writer.Write(offset);
            offset += frame.Data.Length;
        }

        foreach (var frame in frames) writer.Write(frame.Data);

        writer.Flush();
        return ico.ToArray();
    }

    private static Bitmap Frame(int day, int size)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Чем мельче значок, тем меньше в нём украшений и тем крупнее число:
        // в 16 пикселях он работает пиктограммой, в 48 — миниатюрой иконки.
        // Пропорции меняются плавно, иначе на стыке размеров число прыгает.
        var t = Math.Clamp((size - 16f) / 32f, 0f, 1f);

        var pad = size * (0.02f + 0.027f * t);
        var card = new RectangleF(pad, pad, size - pad * 2, size - pad * 2);
        var radius = card.Width * (0.14f + 0.04f * t);

        using (var path = Rounded(card, radius, topOnly: false))
        using (var white = new SolidBrush(Color.White))
            g.FillPath(white, path);

        // Вдвое тоньше, чем в app.ico: там шапка занимает 43% и нависает над
        // числом — в мелком значке это читается как красная клякса с обрезком
        // цифры под ней
        var headHeight = card.Height * (0.16f + 0.055f * t);
        using (var head = Rounded(new RectangleF(card.X, card.Y, card.Width, headHeight), radius, topOnly: true))
        using (var red = new SolidBrush(HeadColor))
            g.FillPath(red, head);

        DrawDay(g, day, card, headHeight, size, t);
        return bitmap;
    }

    /// <summary>
    /// Число вписываем по фактическим границам глифов, а не по метрикам шрифта:
    /// цифры не заполняют em-квадрат, и центровка по нему уводит их вниз.
    /// </summary>
    private static void DrawDay(Graphics g, int day, RectangleF card, float headHeight, int size, float t)
    {
        var text = day.ToString();

        using var family = Family(small: size < 24);
        using var path = new GraphicsPath();
        path.AddString(text, family, (int)FontStyle.Regular, 100, PointF.Empty, StringFormat.GenericTypographic);

        var glyphs = path.GetBounds();
        if (glyphs.Width <= 0 || glyphs.Height <= 0) return;

        // Число стоит по центру белого поля, а не всего значка: центр значка
        // лежит выше — шапка съедает верх поля, и число из-за неё кажется
        // задранным. Высота считается от карточки, чтобы правка шапки не
        // меняла кегль.
        var digitHeight = card.Height * (0.50f - 0.09f * t);
        var field = new RectangleF(card.X, card.Y + headHeight, card.Width, card.Height - headHeight);
        var box = new RectangleF(
            field.X + field.Width * 0.06f,
            field.Y + (field.Height - digitHeight) / 2,
            field.Width * 0.88f,
            digitHeight);

        var scale = Math.Min(box.Width / glyphs.Width, box.Height / glyphs.Height);
        using var transform = new Matrix();
        transform.Translate(
            box.X + (box.Width - glyphs.Width * scale) / 2 - glyphs.X * scale,
            box.Y + (box.Height - glyphs.Height * scale) / 2 - glyphs.Y * scale);
        transform.Scale(scale, scale, MatrixOrder.Prepend);
        path.Transform(transform);

        using var brush = new SolidBrush(DigitColor);
        g.FillPath(brush, path);
    }

    /// <summary>
    /// В мелких размерах штрих обычного начертания вырождается в один бледный
    /// пиксель, поэтому там начертание плотнее. Жирное не берём — двузначное
    /// число им слипается.
    /// </summary>
    private static FontFamily Family(bool small)
    {
        foreach (var name in small ? ["Segoe UI Semibold", "Segoe UI"] : new[] { "Segoe UI" })
        {
            try { return new FontFamily(name); }
            catch (ArgumentException) { /* нет такого семейства — пробуем следующее */ }
        }
        return FontFamily.GenericSansSerif;
    }

    private static GraphicsPath Rounded(RectangleF rect, float radius, bool topOnly)
    {
        var path = new GraphicsPath();
        var d = radius * 2;

        path.AddArc(rect.X, rect.Y, d, d, 180, 90);                            // левый верх
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);                    // правый верх

        if (topOnly)
        {
            // Низ шапки прямой: она примыкает к белому полю
            path.AddLine(rect.Right, rect.Bottom, rect.X, rect.Bottom);
        }
        else
        {
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);         // правый низ
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);                // левый низ
        }

        path.CloseFigure();
        return path;
    }
}
