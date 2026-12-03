using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;
using OpenSwitcher.Core;

namespace OpenSwitcher.UI
{
    /// <summary>Палитра и типографика. Светлая/тёмная темы + автосмена от системной.</summary>
    public static class UiTheme
    {
        /// <summary>0 = как в системе, 1 = светлая, 2 = тёмная.</summary>
        public static int Mode;

        private static bool _light;
        public static bool IsLight { get { return _light; } }

        public static event Action Changed;

        public static Color Bg;
        public static Color SidebarBg;
        public static Color Card;
        public static Color CardBorder;
        public static Color Input;
        public static Color InputBorder;
        public static Color ChipBg;
        public static Color Text;
        public static Color Dim;
        public static Color Accent;
        public static Color AccentHover;
        public static Color AccentPressed;
        public static Color AccentSoft;
        public static Color Hero1;
        public static Color Hero2;
        public static Color Paused1;
        public static Color Paused2;
        public static Color Ok;
        public static Color Warn;
        public static Color Danger;
        public static Color TrackOff;
        public static Color RowHover;
        /// <summary>v1.4.0: подложка сегментов (ChoiceSeg) и приподнятая таблетка выбора.</summary>
        public static Color SegTrack;
        public static Color SegThumb;
        /// <summary>Цвет мягкой тени (альфа задаётся при рисовании).</summary>
        public static Color Shadow;
        /// <summary>Янтарный статус «На паузе».</summary>
        public static Color Amber;

        /// <summary>Версия для подписи в окне настроек.</summary>
        public const string AppVersion = "1.4.0";

        private const string KeyPersonalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

        static UiTheme()
        {
            Apply(ReadSystemLight(), true);
        }

        public static void ApplyMode(int mode)
        {
            Mode = mode;
            Apply(mode == 1 ? true : (mode == 2 ? false : ReadSystemLight()), true);
        }

        /// <summary>Вызывается при смене темы Windows; действует только в режиме «системная».</summary>
        public static void RefreshFromSystem()
        {
            if (Mode == 0) Apply(ReadSystemLight(), false);
        }

        public static bool ReadSystemLight()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(KeyPersonalize))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("AppsUseLightTheme");
                        if (v is int) return ((int)v) != 0;
                        if (v != null) return v.ToString() != "0";
                    }
                }
            }
            catch (Exception) { }
            return false;
        }

        private static void Apply(bool light, bool force)
        {
            if (!force && light == _light) return;
            _light = light;
            if (light)
            {
                Bg = FromHex("#F4F5F8");
                SidebarBg = FromHex("#EAECF1");
                Card = FromHex("#FFFFFF");
                CardBorder = FromHex("#E2E4EA");
                Input = FromHex("#FFFFFF");
                InputBorder = FromHex("#D6DAE2");
                ChipBg = FromHex("#F0F2F6");
                Text = FromHex("#191B1F");
                Dim = FromHex("#6E747E");
                Accent = FromHex("#3671F6");
                AccentHover = FromHex("#2861E4");
                AccentPressed = FromHex("#2153C6");
                AccentSoft = FromHex("#E8EFFF");
                Hero1 = FromHex("#3D74F5");
                Hero2 = FromHex("#8B5CF6");
                Paused1 = FromHex("#B4BAC5");
                Paused2 = FromHex("#8B919D");
                Ok = FromHex("#1FA463");
                Warn = FromHex("#C78A12");
                Danger = FromHex("#D93A3F");
                TrackOff = FromHex("#CDD2DB");
                RowHover = FromHex("#F2F4F8");
                SegTrack = FromHex("#E7E9EF");
                SegThumb = FromHex("#FFFFFF");
                Shadow = FromHex("#1A2233");
                Amber = FromHex("#D08A0E");
            }
            else
            {
                Bg = FromHex("#141519");
                SidebarBg = FromHex("#101114");
                Card = FromHex("#1C1E24");
                CardBorder = FromHex("#2A2D35");
                Input = FromHex("#121317");
                InputBorder = FromHex("#31353F");
                ChipBg = FromHex("#22252C");
                Text = FromHex("#E9EAEE");
                Dim = FromHex("#969DA8");
                Accent = FromHex("#628FFF");
                AccentHover = FromHex("#7AA0FF");
                AccentPressed = FromHex("#4A79E8");
                AccentSoft = FromHex("#26304A");
                Hero1 = FromHex("#4A7CF8");
                Hero2 = FromHex("#7C5CFF");
                Paused1 = FromHex("#4B4F59");
                Paused2 = FromHex("#35383F");
                Ok = FromHex("#3FBF7F");
                Warn = FromHex("#E8B341");
                Danger = FromHex("#E5484D");
                TrackOff = FromHex("#3A3E48");
                RowHover = FromHex("#22252C");
                SegTrack = FromHex("#111216");
                SegThumb = FromHex("#30343E");
                Shadow = FromHex("#000000");
                Amber = FromHex("#F0B43C");
            }
            var h = Changed;
            if (h != null) h();
        }

        public static Color FromHex(string hex)
        {
            return Color.FromArgb(
                Convert.ToInt32(hex.Substring(1, 2), 16),
                Convert.ToInt32(hex.Substring(3, 2), 16),
                Convert.ToInt32(hex.Substring(5, 2), 16));
        }

        public static Color Lerp(Color a, Color b, float t)
        {
            if (t < 0) t = 0; if (t > 1) t = 1;
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        private static bool _varChecked;
        private static string _family;
        public static string Family
        {
            get
            {
                if (!_varChecked)
                {
                    _varChecked = true;
                    try
                    {
                        using (var f = new Font("Segoe UI Variable Display", 10f))
                            _family = f.Name == "Segoe UI Variable Display" ? f.Name : "Segoe UI";
                    }
                    catch (Exception) { _family = "Segoe UI"; }
                }
                return _family;
            }
        }

        private static readonly Dictionary<string, Font> _fontCache = new Dictionary<string, Font>();
        private static readonly object _fontLock = new object();
        private static bool _dpiApiMissing;

        /// <summary>Кэш GDI-шрифтов (вызывается из OnPaint — без утечки HFONT на каждом перерисовывании).</summary>
        public static Font Font(float size, bool bold)
        {
            string fam = Family;
            string key = fam + "|" + size.ToString(CultureInfo.InvariantCulture) + "|" + (bold ? "B" : "R");
            lock (_fontLock)
            {
                Font f;
                if (_fontCache.TryGetValue(key, out f)) return f;
                f = new Font(fam, size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
                _fontCache[key] = f;
                return f;
            }
        }

        public static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        /// <summary>Коэффициент DPI без .NET 4.7 DeviceDpi и с безопасным откатом для Win 8.1.</summary>
        public static float GetDpiScale(Control c)
        {
            if (!_dpiApiMissing)
            {
                try
                {
                    IntPtr hwnd = (c != null && c.IsHandleCreated) ? c.Handle : IntPtr.Zero;
                    if (hwnd != IntPtr.Zero)
                    {
                        uint d = Native.GetDpiForWindow(hwnd);
                        if (d > 0) return d / 96f;
                    }
                }
                catch (EntryPointNotFoundException) { _dpiApiMissing = true; }
                catch (DllNotFoundException) { _dpiApiMissing = true; }
                catch (Exception) { }
            }
            try
            {
                using (var g = (c != null && c.IsHandleCreated) ? c.CreateGraphics() : Graphics.FromHwnd(IntPtr.Zero))
                    return g.DpiX > 0 ? g.DpiX / 96f : 1f;
            }
            catch (Exception) { return 1f; }
        }

        /// <summary>Пиксели -> DevicePixel (для чёткости на масштабах >100%).</summary>
        public static int Dp(Control c, int px)
        {
            return (int)Math.Round(px * GetDpiScale(c));
        }

        private static float _uiScale;

        /// <summary>v1.4.0: системный DPI-коэффициент (manifest dpiAware=true — один на процесс).
        /// Окна UI v2 строятся сразу в масштабированных пикселях через Px().</summary>
        public static float UiScale
        {
            get
            {
                if (_uiScale <= 0f)
                {
                    float k = 1f;
                    try
                    {
                        using (var g = Graphics.FromHwnd(IntPtr.Zero))
                            if (g.DpiX > 0) k = g.DpiX / 96f;
                    }
                    catch (Exception) { k = 1f; }
                    _uiScale = k < 1f ? 1f : k;
                }
                return _uiScale;
            }
        }

        /// <summary>Логические 96-dpi пиксели -> реальные.</summary>
        public static int Px(int logical)
        {
            return (int)Math.Round(logical * UiScale);
        }

        public static float PxF(float logical)
        {
            return logical * UiScale;
        }

        /// <summary>Squircle-приближение: скругление ~30% стороны.</summary>
        public static GraphicsPath Squircle(Rectangle r)
        {
            int rad = (int)Math.Round(Math.Min(r.Width, r.Height) * 0.30);
            return RoundRect(r, Math.Max(2, rad));
        }

        /// <summary>Мягкая тень под приподнятым элементом (несколько полупрозрачных слоёв).</summary>
        public static void FillSoftShadow(Graphics g, Rectangle r, int radius, int spread)
        {
            if (spread < 1) spread = 1;
            int baseAlpha = IsLight ? 14 : 40;
            for (int i = spread; i >= 1; i--)
            {
                var sr = new Rectangle(r.X - i + 1, r.Y - i + 2, r.Width + (i - 1) * 2, r.Height + (i - 1) * 2);
                int a = baseAlpha * (spread - i + 1) / spread;
                using (var p = RoundRect(sr, radius + i - 1))
                using (var b = new SolidBrush(Color.FromArgb(a, Shadow)))
                    g.FillPath(b, p);
            }
        }

        /// <summary>Цветной squircle-значок приложения со стрелками ⇄.</summary>
        public static void DrawAppBadge(Graphics g, Rectangle r)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Squircle(r))
            using (var brush = new LinearGradientBrush(new Rectangle(r.X, r.Y, r.Width + 1, r.Height + 1),
                Accent, Color.FromArgb(0x7C, 0x5C, 0xFF), 60f))
                g.FillPath(brush, path);
            float s = r.Width;
            float x = r.X, y = r.Y;
            using (var pen = new Pen(Color.White, Math.Max(1.4f, s / 13f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                float l = x + s * 0.24f, rr = x + s * 0.76f, a = s * 0.15f;
                float y1 = y + s * 0.38f, y2 = y + s * 0.64f;
                g.DrawLine(pen, l, y1, rr, y1);
                g.DrawLine(pen, rr, y1, rr - a, y1 - a);
                g.DrawLine(pen, rr, y1, rr - a, y1 + a);
                g.DrawLine(pen, rr, y2, l, y2);
                g.DrawLine(pen, l, y2, l + a, y2 - a);
                g.DrawLine(pen, l, y2, l + a, y2 + a);
            }
        }
    }

    /// <summary>Векторные пиктограммы (штриховые, скруглённые).</summary>
    public static class Glyphs
    {
        public static void Draw(Graphics g, string name, Rectangle r, Color c)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(c, 1.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                int cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
                int rad = Math.Min(r.Width, r.Height) / 2 - 1;

                if (name == "fix") // круговые стрелки
                {
                    g.DrawArc(pen, cx - rad, cy - rad, rad * 2, rad * 2, -50, 150);
                    g.DrawArc(pen, cx - rad, cy - rad, rad * 2, rad * 2, 130, 150);
                    int s = Math.Max(3, rad / 3);
                    g.DrawLine(pen, cx + rad - s - 1, cy - rad + s - 2, cx + rad, cy - rad + s + 1);
                    g.DrawLine(pen, cx + rad, cy - rad + s + 1, cx + rad - s + 1, cy - rad + s + 3);
                    g.DrawLine(pen, cx - rad + s + 1, cy + rad - s - 2, cx - rad, cy + rad - s + 1);
                    g.DrawLine(pen, cx - rad, cy + rad - s + 1, cx - rad + s - 1, cy + rad - s - 3);
                }
                else if (name == "keys") // клавиатура
                {
                    var body = new Rectangle(cx - rad, cy - rad + 2, rad * 2, rad * 2 - 4);
                    using (var p2 = UiTheme.RoundRect(body, 4)) g.DrawPath(pen, p2);
                    int ky = cy - 1;
                    g.DrawLine(pen, cx - rad + 4, ky, cx + rad - 4, ky);
                    using (var dot = new Pen(c, 1.4f))
                        foreach (int dx in new int[] { -rad + 5, -2, rad - 5 })
                            g.DrawLine(dot, cx + dx, cy - rad + 5, cx + dx, cy - rad + 5);
                }
                else if (name == "look") // полукруг — тема
                {
                    g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2, rad * 2);
                    using (var b = new SolidBrush(c))
                        g.FillPie(b, cx - rad, cy - rad, rad * 2, rad * 2, 90, 180);
                }
                else if (name == "block") // «не в этой программе»
                {
                    g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2, rad * 2);
                    double d = rad * 0.707;
                    g.DrawLine(pen, (float)(cx - d), (float)(cy - d), (float)(cx + d), (float)(cy + d));
                }
                else if (name == "dict") // книга — словарь и программы
                {
                    var page = new Rectangle(cx - rad + 1, cy - rad + 1, rad * 2 - 2, rad * 2 - 2);
                    using (var p2 = UiTheme.RoundRect(page, 3)) g.DrawPath(pen, p2);
                    g.DrawLine(pen, cx, page.Y + 2, cx, page.Bottom - 2);
                    g.DrawLine(pen, page.X + 3, cy - 2, cx - 3, cy - 2);
                    g.DrawLine(pen, cx + 3, cy - 2, page.Right - 3, cy - 2);
                    g.DrawLine(pen, page.X + 3, cy + 2, cx - 3, cy + 2);
                }
                else if (name == "sys" || name == "gear") // шестерёнка
                {
                    g.DrawEllipse(pen, cx - rad + 4, cy - rad + 4, (rad - 4) * 2, (rad - 4) * 2);
                    double r0 = (rad - 4), r1 = rad;
                    for (int a = 0; a < 8; a++)
                    {
                        double ang = a * Math.PI / 4.0;
                        g.DrawLine(pen,
                            (float)(cx + r0 * Math.Cos(ang)), (float)(cy + r0 * Math.Sin(ang)),
                            (float)(cx + r1 * Math.Cos(ang)), (float)(cy + r1 * Math.Sin(ang)));
                    }
                }
            }
        }
    }
}
