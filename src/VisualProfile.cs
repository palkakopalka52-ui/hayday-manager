using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;

namespace FarmDesk
{
    public sealed class VisualRegion
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }

        public static VisualRegion FromRectangle(Rectangle area, int width, int height)
        {
            return new VisualRegion
            {
                X = (double)area.X / width, Y = (double)area.Y / height,
                Width = (double)area.Width / width, Height = (double)area.Height / height
            };
        }

        public Rectangle ToRectangle(int width, int height)
        {
            var area = new Rectangle((int)Math.Round(X * width), (int)Math.Round(Y * height),
                (int)Math.Round(Width * width), (int)Math.Round(Height * height));
            if (area.Width < 3 || area.Height < 3 || !new Rectangle(0, 0, width, height).Contains(area))
                throw new CycleStop("Область калибровки выходит за видимую рамку.");
            return area;
        }
    }

    public sealed class VisualMarker
    {
        public VisualRegion Region { get; set; }
        public int[] Rgb { get; set; }
    }

    public sealed class FieldArea
    {
        public VisualRegion Left { get; set; }
        public VisualRegion Top { get; set; }
        public VisualRegion Bottom { get; set; }
        public int Step { get; set; }

        internal Point[] Sweep(int width, int height)
        {
            if (Left == null || Top == null || Bottom == null || Step < 10 || Step > 80)
                throw new CycleStop("Отметь три угла участка и задай шаг от 10 до 80 пикселей.");
            Point left = ScreenVision.Center(Left.ToRectangle(width, height));
            Point top = ScreenVision.Center(Top.ToRectangle(width, height));
            Point bottom = ScreenVision.Center(Bottom.ToRectangle(width, height));
            var right = new Point(top.X + bottom.X - left.X, top.Y + bottom.Y - left.Y);
            if (top.X <= left.X || bottom.X <= left.X || top.Y >= left.Y || bottom.Y <= left.Y ||
                !new Rectangle(0, 0, width, height).Contains(right))
                throw new CycleStop("Отметь левый, верхний и нижний углы поля в этом порядке.");

            double pitch = Step * (double)width / DesktopSurface.FrameWidth;
            int columns = Math.Max(1, (int)Math.Round((top.X - left.X) / pitch));
            int rows = Math.Max(1, (int)Math.Round((bottom.X - left.X) / pitch));
            var points = new List<Point>();
            for (int column = 0; column < columns; column++)
            {
                double along = (column + 0.5) / columns;
                for (int index = 0; index < rows; index++)
                {
                    int row = column % 2 == 0 ? index : rows - 1 - index;
                    double across = (row + 0.5) / rows;
                    points.Add(new Point(
                        (int)Math.Round(left.X + along * (top.X - left.X) + across * (bottom.X - left.X)),
                        (int)Math.Round(left.Y + along * (top.Y - left.Y) + across * (bottom.Y - left.Y))));
                }
            }
            return points.ToArray();
        }
    }

    public sealed class FarmCalibration
    {
        public VisualRegion Viewport { get; set; }
        public Dictionary<string, VisualMarker> Markers { get; set; }
        public Dictionary<string, VisualRegion> Counters { get; set; }
        public List<VisualRegion> Plots { get; set; }
        public List<VisualRegion> Slots { get; set; }
        public FieldArea Field { get; set; }
        internal double FieldTemplateScale;

        public FarmCalibration()
        {
            Markers = new Dictionary<string, VisualMarker>();
            Counters = new Dictionary<string, VisualRegion>();
            Plots = new List<VisualRegion>();
            Slots = new List<VisualRegion>();
        }

        public void Normalize()
        {
            if (Markers == null) Markers = new Dictionary<string, VisualMarker>();
            if (Counters == null) Counters = new Dictionary<string, VisualRegion>();
            if (Plots == null) Plots = new List<VisualRegion>();
            if (Slots == null) Slots = new List<VisualRegion>();
        }

        public string[] Missing(bool requireField = true)
        {
            var missing = new List<string>();
            if (requireField && Viewport == null) missing.Add("Область Android");
            if (requireField && Field == null && Plots.Count == 0) missing.Add("Область грядок");
            if (Slots.Count == 0) missing.Add("Места в киоске");
            missing.AddRange(CalibrationCatalog.Items.Where(item =>
                item.Required
                && (item.Kind == MarkerKind.Marker && !Markers.ContainsKey(item.Key)
                    || item.Kind == MarkerKind.Counter && !Counters.ContainsKey(item.Key)))
                .Select(item => item.Name));
            return missing.ToArray();
        }

        internal Point[] PlotPoints()
        {
            return Field != null ? Field.Sweep(DesktopSurface.FrameWidth, DesktopSurface.FrameHeight) : Plots.Select(plot =>
                ScreenVision.Center(plot.ToRectangle(DesktopSurface.FrameWidth, DesktopSurface.FrameHeight))).ToArray();
        }

        internal string[] MissingForRun(bool repeat, bool requireField = true)
        {
            string[] missing = Missing(requireField);
            return repeat && !Markers.ContainsKey("shopClose")
                ? missing.Concat(new[] { "Закрыть киоск" }).ToArray() : missing;
        }

        internal void ValidateShared()
        {
            if (Field == null) throw new CycleStop("Для общего шаблона отметь участок целиком по трём углам.");
            string[] missing = Missing();
            if (missing.Length != 0) throw new CycleStop("Дополни разметку · " + String.Join(", ", missing.Take(5)) + ".");
            if (!Markers.ContainsKey("shopClose") || !Markers.ContainsKey("listingClose"))
                throw new CycleStop("Для общего шаблона отметь крестики киоска и формы продажи.");
            PlotPoints();
        }
    }

    internal enum MarkerKind { Viewport, Field, Marker, Counter, Slot }

    internal sealed class MarkerItem
    {
        public readonly string Key, Name, Hint;
        public readonly MarkerKind Kind;
        public readonly bool Required, Advanced;

        public MarkerItem(string key, string name, string hint, MarkerKind kind, bool required, bool advanced = false)
        {
            Key = key; Name = name; Hint = hint; Kind = kind; Required = required; Advanced = advanced;
        }

        public override string ToString() { return Name; }
    }

    internal sealed class CalibrationSection
    {
        public readonly string Name;
        public readonly MarkerItem[] Items;

        public CalibrationSection(string name, params MarkerItem[] items)
        {
            Name = name;
            Items = items;
        }

        public override string ToString() { return Name; }
    }

    internal static class CalibrationCatalog
    {
        private static MarkerItem Mark(string key, string name, string hint, bool required = true, bool advanced = false)
        {
            return new MarkerItem(key, name, hint, MarkerKind.Marker, required, advanced);
        }

        private static MarkerItem Counter(string key, string name, string hint, bool required = true, bool advanced = false)
        {
            return new MarkerItem(key, name, hint, MarkerKind.Counter, required, advanced);
        }

        public static readonly CalibrationSection[] Sections =
        {
            new CalibrationSection("Поле и камера",
                new MarkerItem("viewport", "Границы игры", "Обведи изображение игры целиком без рамок BlueStacks.", MarkerKind.Viewport, true),
                Mark("farm", "Признак экрана фермы", "Обведи постоянную кнопку, видимую с меню семян и серпа. Избегай счётчиков."),
                Mark("anchor", "Ориентир камеры", "Обведи неподвижную деталь. Оставь в кадре поле и киоск."),
                new MarkerItem("field", "Участок целиком", "Отметь левый, верхний и нижний углы участка. Программа сама расставит точки прохода.", MarkerKind.Field, true),
                Mark("stall", "Киоск на ферме", "Обведи киоск так, чтобы его можно было открыть нажатием по центру."),
                Mark("clearSelection", "Закрыть меню грядки", "Обведи свободный участок земли, нажатие на который закрывает меню.", false, true)),
            new CalibrationSection("Посев и сбор",
                Mark("empty", "Пустая грядка", "Обведи центральную часть пустой грядки."),
                Mark("seeded", "Молодой посев", "Обведи тот же участок на недавно засеянной грядке."),
                Mark("ripe", "Спелая пшеница", "Обведи тот же участок на созревшей грядке."),
                Mark("seed", "Иконка семян", "Открой выбор семян на пустой грядке и отметь иконку пшеницы."),
                Mark("sickle", "Иконка серпа", "Открой меню спелой пшеницы и отметь серп."),
                Mark("growing", "Подросшая пшеница", "Обведи зелёную пшеницу незадолго до созревания.", false, true),
                Mark("seedTarget", "Грядка под меню семян", "На кадре с семенами отметь центр грядки, на которой открыто меню.", false, true),
                Counter("seedStock", "Число семян", "Обведи число на иконке пшеницы для проверки запаса.", false, true),
                Mark("sickleTarget", "Грядка под меню серпа", "На кадре с серпом отметь центр грядки, на которой открыто меню.", false, true)),
            new CalibrationSection("Киоск",
                Mark("shop", "Заголовок киоска", "Обведи постоянный элемент заголовка внутри своего киоска."),
                Mark("shopClose", "Закрыть киоск", "Обведи крестик киоска. Он нужен для повторения цикла.", false),
                new MarkerItem("slot", "Места для товара", "Кликни по центру каждого места, которое будет проверять программа.", MarkerKind.Slot, true),
                Mark("free", "Значок пустого места", "Обведи значок в центре свободного места."),
                Mark("sold", "Значок получения монет", "Обведи значок в центре проданной партии.", false),
                Mark("soldAlt", "Другой вид значка продажи", "Обведи альтернативный значок в центре проданной партии.", false, true),
                Mark("occupied", "Выставленная пшеница", "Обведи пшеницу по центру уже выставленной партии.", false, true)),
            new CalibrationSection("Продажа",
                Mark("listing", "Заголовок формы", "Обведи постоянный элемент формы продажи."),
                Mark("listingClose", "Закрыть форму", "Обведи крестик, который возвращает из формы в киоск.", false),
                Mark("wheat", "Иконка пшеницы", "Обведи иконку пшеницы, на которую нужно нажать в форме."),
                Mark("selected", "Пшеница выбрана", "Обведи элемент, который появляется после выбора пшеницы."),
                Counter("stock", "Пшеница в наличии", "Обведи только число единиц пшеницы в силосе."),
                Counter("amount", "Размер партии", "Обведи только число единиц в партии."),
                Counter("price", "Цена партии", "Обведи только цену в монетах."),
                Mark("amountUp", "Количество +", "Обведи кнопку увеличения количества."),
                Mark("amountDown", "Количество −", "Обведи кнопку уменьшения количества."),
                Mark("priceUp", "Цена +", "Обведи кнопку повышения цены в монетах."),
                Mark("priceDown", "Цена −", "Обведи кнопку снижения цены."),
                Mark("priceMin", "Минимальная цена", "Обведи кнопку с двумя стрелками влево под ценой.", false),
                Mark("submit", "Выставить за монеты", "Обведи кнопку выставления товара за монеты."),
                Mark("coins", "Значок монеты", "Обведи значок монеты рядом с ценой."),
                Counter("silo", "Заполненность силоса", "Обведи числа через дробь над списком культур в форме.", false, true)),
            new CalibrationSection("Реклама",
                Mark("adOff", "Реклама выключена", "Обведи выключенный переключатель. Эта метка нужна и для продажи без рекламы."),
                Mark("adFree", "Доступно бесплатно", "Обведи заголовок объявления и строку под ним, когда реклама бесплатна.", false),
                Mark("adFreePanel", "Условие объявления", "На том же кадре обведи область, где указана стоимость или время ожидания.", false),
                Mark("adOn", "Реклама включена", "Обведи включённый переключатель бесплатного объявления.", false),
                Mark("adUnavailable", "Реклама недоступна", "Обведи неактивную кнопку вместе с фоном после публикации.", false, true)),
            new CalibrationSection("Сбои",
                Mark("full", "Силос заполнен", "Обведи неизменную часть этого сообщения.", false, true),
                Mark("noSeeds", "Нет семян", "Обведи неизменную часть сообщения об отсутствии семян.", false, true),
                Mark("offline", "Нет соединения", "Обведи сообщение о соединении.", false, true),
                Mark("reconnect", "Переподключиться", "Обведи обычную кнопку переподключения.", false, true),
                Mark("loading", "Загрузка игры", "Обведи логотип на экране загрузки.", false, true))
        };

        public static readonly MarkerItem[] Items = Sections.SelectMany(section => section.Items).ToArray();
    }

    internal static class ScreenVision
    {
        private const int Samples = 8;

        public static VisualMarker Make(Bitmap image, Rectangle selection)
        {
            var marker = new VisualMarker { Region = VisualRegion.FromRectangle(selection, image.Width, image.Height) };
            marker.Rgb = PixelSamples(image, selection);
            return marker;
        }

        public static double Distance(Bitmap image, VisualMarker marker, Rectangle location)
        {
            if (marker == null || marker.Rgb == null || marker.Rgb.Length != Samples * Samples
                || !new Rectangle(0, 0, image.Width, image.Height).Contains(location)) return Double.PositiveInfinity;
            int index = 0;
            int difference = 0;
            for (int y = 0; y < Samples; y++)
                for (int x = 0; x < Samples; x++)
                {
                    int expected = marker.Rgb[index++];
                    Color pixel = image.GetPixel(location.X + (2 * x + 1) * location.Width / (2 * Samples),
                        location.Y + (2 * y + 1) * location.Height / (2 * Samples));
                    difference += Math.Abs(pixel.R - ((expected >> 16) & 255));
                    difference += Math.Abs(pixel.G - ((expected >> 8) & 255));
                    difference += Math.Abs(pixel.B - (expected & 255));
                }
            return (double)difference / (Samples * Samples * 3);
        }

        public static bool Matches(Bitmap image, VisualMarker marker, int limit)
        {
            return marker != null && Distance(image, marker, Base(image, marker)) <= limit;
        }

        internal static bool MatchesShop(Bitmap image, FarmCalibration profile)
        {
            VisualMarker awning, frame;
            if (!profile.Markers.TryGetValue("shopAwning", out awning) ||
                !profile.Markers.TryGetValue("shopFrame", out frame))
            {
                VisualMarker title;
                return profile.Markers.TryGetValue("shop", out title) && Matches(image, title, 17);
            }

            // The coin animation crosses the close button after a sale is collected.
            return new[] { awning, frame }.All(part =>
                Matches(image, part, 18) || Locate(image, part, Base(image, part), 2, 18).HasValue);
        }

        public static Rectangle Base(Bitmap image, VisualMarker marker) { return marker.Region.ToRectangle(image.Width, image.Height); }

        public static Rectangle At(Bitmap image, VisualMarker marker, Point point)
        {
            Rectangle area = Base(image, marker);
            return new Rectangle(point.X - area.Width / 2, point.Y - area.Height / 2, area.Width, area.Height);
        }

        public static Point Center(Rectangle area) { return new Point(area.Left + area.Width / 2, area.Top + area.Height / 2); }

        public static Rectangle? Locate(Bitmap image, VisualMarker marker, Rectangle expected, int radius, int limit)
        {
            if (marker == null || marker.Rgb == null || marker.Rgb.Length != Samples * Samples) return null;
            double best = limit + 0.01;
            Rectangle? match = null;
            int step = radius >= 45 ? 4 : radius <= 6 ? 1 : 2;
            double original = Distance(image, marker, expected);
            if (original == 0) return expected;
            if (original <= limit) { best = original; match = expected; }
            PixelSearch pixels = radius >= 45 ? new PixelSearch(image, marker, expected.Size) : null;
            int firstY = Math.Max(-radius, -expected.Top);
            int lastY = Math.Min(radius, image.Height - expected.Bottom);
            int firstX = Math.Max(-radius, -expected.Left);
            int lastX = Math.Min(radius, image.Width - expected.Right);
            for (int dy = firstY; dy <= lastY; dy += step)
                for (int dx = firstX; dx <= lastX; dx += step)
                {
                    var candidate = new Rectangle(expected.X + dx, expected.Y + dy, expected.Width, expected.Height);
                    double distance = pixels == null ? Distance(image, marker, candidate) : pixels.Distance(candidate, best);
                    if (distance < best)
                    {
                        best = distance;
                        match = candidate;
                    }
                }
            if (match.HasValue)
            {
                Rectangle coarse = match.Value;
                for (int dy = 1 - step; dy < step; dy++)
                    for (int dx = 1 - step; dx < step; dx++)
                    {
                        Rectangle candidate = coarse;
                        candidate.Offset(dx, dy);
                        double distance = Distance(image, marker, candidate);
                        if (distance < best)
                        {
                            best = distance;
                            match = candidate;
                        }
                    }
            }
            return match;
        }

        internal static byte[] CopyPixels(Bitmap image)
        {
            int stride = image.Width * 3;
            var pixels = new byte[stride * image.Height];
            BitmapData data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                for (int y = 0; y < image.Height; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * stride, stride);
            }
            finally { image.UnlockBits(data); }
            return pixels;
        }

        internal sealed class PixelSearch
        {
            private readonly byte[] bgr;
            private readonly int stride;
            private readonly int[] offsets = new int[Samples * Samples];
            private readonly int[] sample;

            public PixelSearch(Bitmap image, VisualMarker marker, Size size)
                : this(CopyPixels(image), image.Width * 3, marker, size)
            {
            }

            public PixelSearch(byte[] pixels, int stride, VisualMarker marker, Size size)
            {
                this.stride = stride;
                bgr = pixels;
                sample = marker.Rgb;
                for (int y = 0; y < Samples; y++)
                    for (int x = 0; x < Samples; x++)
                        offsets[y * Samples + x] = (2 * y + 1) * size.Height / (2 * Samples) * stride
                            + (2 * x + 1) * size.Width / (2 * Samples) * 3;
            }

            public double Distance(Rectangle candidate, double best)
            {
                int sum = 0;
                int limit = (int)(best * Samples * Samples * 3);
                int origin = candidate.Y * stride + candidate.X * 3;
                for (int i = 0; i < sample.Length; i++)
                {
                    int position = origin + offsets[i];
                    int color = sample[i];
                    sum += Math.Abs(bgr[position] - (color & 255)) +
                        Math.Abs(bgr[position + 1] - ((color >> 8) & 255)) +
                        Math.Abs(bgr[position + 2] - ((color >> 16) & 255));
                    if (sum > limit) return Double.PositiveInfinity;
                }
                return (double)sum / (Samples * Samples * 3);
            }
        }

        private static int[] PixelSamples(Bitmap image, Rectangle location)
        {
            var data = new int[Samples * Samples];
            int index = 0;
            for (int y = 0; y < Samples; y++)
                for (int x = 0; x < Samples; x++)
                    data[index++] = image.GetPixel(location.X + (2 * x + 1) * location.Width / (2 * Samples),
                        location.Y + (2 * y + 1) * location.Height / (2 * Samples)).ToArgb() & 0xffffff;
            return data;
        }
    }
}
