using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using OpenSwitcher.Core;

namespace OpenSwitcher.UI
{
    /// <summary>Контрол, высота которого зависит от ширины (чипы, переносы).</summary>
    public interface IFlexHeight
    {
        int MeasureHeight(int width);
        event EventHandler FlexChanged;
    }

    /// <summary>Анимированный переключатель (UI v2: позитивный — ON = функция включена).</summary>
    public class ToggleSwitch : Control
    {
        private bool _checked;
        private float _anim;           // 0..1
        private Timer _tmr;

        public event EventHandler CheckedChanged;

        /// <summary>Программная установка: CheckedChanged НЕ вызывается.</summary>
        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked == value) return;
                _checked = value;
                StartAnim();
            }
        }

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = UiTheme.Card;
            Cursor = Cursors.Hand;
            Size = new Size(UiTheme.Px(42), UiTheme.Px(24));
            _anim = 0f;
            _tmr = new Timer();
            _tmr.Interval = 15;
            _tmr.Tick += OnAnimTick;
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            float target = _checked ? 1f : 0f;
            _anim += (target - _anim) * 0.35f;
            if (Math.Abs(target - _anim) < 0.02f) { _anim = target; _tmr.Stop(); }
            Invalidate();
        }

        private void StartAnim()
        {
            if (_tmr == null) return;
            if (!IsHandleCreated || !Visible)
            {
                _anim = _checked ? 1f : 0f;
                Invalidate();
                return;
            }
            _tmr.Stop();
            _tmr.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _tmr != null)
            {
                _tmr.Stop();
                _tmr.Tick -= OnAnimTick;
                _tmr.Dispose();
                _tmr = null;
            }
            base.Dispose(disposing);
        }

        protected override void OnClick(EventArgs e)
        {
            _checked = !_checked;
            StartAnim();
            var h = CheckedChanged;
            if (h != null) h(this, EventArgs.Empty);
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var track = new Rectangle(0, 0, Width - 1, Height - 1);
            Color on = Enabled ? UiTheme.Accent : UiTheme.Lerp(UiTheme.Accent, UiTheme.TrackOff, 0.6f);
            using (var p = UiTheme.RoundRect(track, Height / 2))
            using (var b = new SolidBrush(UiTheme.Lerp(UiTheme.TrackOff, on, _anim)))
                e.Graphics.FillPath(b, p);
            int pad = Math.Max(2, UiTheme.Px(2));
            int knob = Height - pad * 2;
            float x = pad + (Width - knob - pad * 2) * _anim;
            using (var sb = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
                e.Graphics.FillEllipse(sb, x, pad + 1, knob, knob);
            using (var b = new SolidBrush(Color.White))
                e.Graphics.FillEllipse(b, x, pad, knob, knob);
        }
    }

    /// <summary>Поле захвата сочетания: кейкапы клавиш + кнопка «×» очистки.</summary>
    public class HotkeyBox : Control
    {
        private bool _capture;
        private string _error;
        private bool _hoverX;

        public int Vk;
        public int Mods;

        /// <summary>Пользователь изменил сочетание (захват, Backspace или «×»).</summary>
        public event EventHandler HotkeyChanged;

        /// <summary>Поле сейчас в режиме захвата (чтобы Esc не закрыл всё окно).</summary>
        public bool Capturing { get { return _capture; } }

        public HotkeyBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = UiTheme.Card;
            Cursor = Cursors.Hand;
            Size = new Size(UiTheme.Px(220), UiTheme.Px(34));
            TabStop = true;
        }

        /// <summary>Программная установка без события.</summary>
        public void SetHotkey(int vk, int mods)
        {
            if (Vk == vk && Mods == mods) return;
            Vk = vk;
            Mods = mods;
            _error = null;
            Invalidate();
        }

        private Rectangle ClearRect()
        {
            int w = UiTheme.Px(28);
            return new Rectangle(Width - w - UiTheme.Px(2), 0, w, Height);
        }

        private bool ClearVisible { get { return Vk != 0 && !_capture; } }

        private void Fire()
        {
            var h = HotkeyChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            bool hx = ClearVisible && ClearRect().Contains(e.Location);
            if (hx != _hoverX) { _hoverX = hx; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hoverX) { _hoverX = false; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && ClearVisible && ClearRect().Contains(e.Location))
            {
                Vk = 0; Mods = 0; _error = null; _hoverX = false;
                Invalidate();
                Fire();
                base.OnMouseDown(e);
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                if (Focused) { _capture = true; _error = null; Invalidate(); }
                else Focus();
            }
            base.OnMouseDown(e);
        }

        protected override void OnGotFocus(EventArgs e) { _capture = true; _error = null; Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { _capture = false; Invalidate(); base.OnLostFocus(e); }
        protected override bool IsInputKey(Keys keyData) { return true; }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (!_capture) { base.OnKeyDown(e); return; }
            Keys code = e.KeyCode;
            if (code == Keys.Escape) { _capture = false; Invalidate(); base.OnKeyDown(e); return; }
            if (code == Keys.Back && e.Modifiers == Keys.None)
            {
                Vk = 0; Mods = 0; _capture = false; Invalidate();
                Fire();
                base.OnKeyDown(e);
                return;
            }
            // одиночный левый/правый Shift — самостоятельный хоткей (переключение раскладки)
            if (code == Keys.LShiftKey || code == Keys.RShiftKey)
            {
                Vk = code == Keys.LShiftKey ? 0xA0 : 0xA1;
                Mods = 0;
                _error = null;
                _capture = false;
                Invalidate();
                Fire();
                base.OnKeyDown(e);
                return;
            }
            int vk = (int)code;
            if (code == Keys.ControlKey || code == Keys.ShiftKey || code == Keys.Menu ||
                code == Keys.LWin || code == Keys.RWin || code == Keys.LControlKey ||
                code == Keys.RControlKey || code == Keys.LMenu || code == Keys.RMenu)
            {
                base.OnKeyDown(e);
                return;
            }
            // ВАЖНО: Win-модификатор читается из e.Modifiers, а не побитовой маской по KeyCode
            int mods = (e.Control ? HK.CTRL : 0) | (e.Shift ? HK.SHIFT : 0) | (e.Alt ? HK.ALT : 0) |
                       ((e.Modifiers & (Keys)0x40000) != 0 ? HK.WIN : 0);
            bool textKey = (vk >= 'A' && vk <= 'Z') || (vk >= '0' && vk <= '9') || vk == 0x20;
            if (textKey && (mods & (HK.CTRL | HK.ALT | HK.WIN)) == 0)
            {
                _error = "Нужен Ctrl или Alt";
                Invalidate();
                base.OnKeyDown(e);
                return;
            }
            Vk = vk; Mods = mods; _error = null; _capture = false;
            Invalidate();
            Fire();
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var p = UiTheme.RoundRect(r, UiTheme.Px(9)))
            {
                using (var b = new SolidBrush(UiTheme.Input)) g.FillPath(b, p);
                using (var pen = new Pen(_capture ? UiTheme.Accent : UiTheme.InputBorder, _capture ? 1.6f : 1f))
                    g.DrawPath(pen, p);
            }
            Font f = UiTheme.Font(9f, false);
            int padX = UiTheme.Px(10);
            if (_capture)
            {
                TextRenderer.DrawText(g, "Нажмите сочетание…", f,
                    new Rectangle(padX, 0, Width - padX * 2, Height),
                    UiTheme.Accent, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }
            if (_error != null)
            {
                TextRenderer.DrawText(g, _error, f,
                    new Rectangle(padX, 0, Width - padX * 2, Height),
                    UiTheme.Danger, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }
            if (Vk == 0)
            {
                TextRenderer.DrawText(g, "Не задано", f,
                    new Rectangle(padX, 0, Width - padX * 2, Height),
                    UiTheme.Dim, TextFormatFlags.VerticalCenter);
                return;
            }
            // кейкапы
            int chipH = Height - UiTheme.Px(12);
            int x = UiTheme.Px(8);
            int y = (Height - chipH) / 2;
            int limit = ClearRect().X - UiTheme.Px(2);
            if ((Mods & HK.CTRL) != 0) x = DrawKeycap(g, "Ctrl", x, y, chipH, f, limit) + UiTheme.Px(4);
            if ((Mods & HK.SHIFT) != 0) x = DrawKeycap(g, "Shift", x, y, chipH, f, limit) + UiTheme.Px(4);
            if ((Mods & HK.ALT) != 0) x = DrawKeycap(g, "Alt", x, y, chipH, f, limit) + UiTheme.Px(4);
            if ((Mods & HK.WIN) != 0) x = DrawKeycap(g, "Win", x, y, chipH, f, limit) + UiTheme.Px(4);
            DrawKeycap(g, KeyName(Vk), x, y, chipH, UiTheme.Font(9f, true), limit);

            // «×» очистки
            Rectangle xr = ClearRect();
            int cs = UiTheme.Px(18);
            var circle = new Rectangle(xr.X + (xr.Width - cs) / 2, (Height - cs) / 2, cs, cs);
            if (_hoverX)
            {
                using (var hb = new SolidBrush(UiTheme.RowHover)) g.FillEllipse(hb, circle);
            }
            using (var pen = new Pen(_hoverX ? UiTheme.Text : UiTheme.Dim, 1.5f))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                int cx = circle.X + cs / 2, cy = circle.Y + cs / 2, s = UiTheme.Px(4);
                g.DrawLine(pen, cx - s, cy - s, cx + s, cy + s);
                g.DrawLine(pen, cx + s, cy - s, cx - s, cy + s);
            }
        }

        private static int DrawKeycap(Graphics g, string text, int x, int y, int h, Font f, int limit)
        {
            Size t = TextRenderer.MeasureText(text, f);
            int w = t.Width + UiTheme.Px(12);
            if (x + w > limit) return x; // не влезло
            var r = new Rectangle(x, y, w, h);
            var shadowR = new Rectangle(x, y + UiTheme.Px(2), w, h);
            using (var ps = UiTheme.RoundRect(shadowR, UiTheme.Px(6)))
            using (var bs = new SolidBrush(UiTheme.InputBorder))
                g.FillPath(bs, ps);
            using (var p = UiTheme.RoundRect(r, UiTheme.Px(6)))
            {
                using (var b = new SolidBrush(UiTheme.ChipBg)) g.FillPath(b, p);
                using (var pen = new Pen(UiTheme.InputBorder)) g.DrawPath(pen, p);
            }
            TextRenderer.DrawText(g, text, f, r, UiTheme.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            return x + w;
        }

        private static string KeyName(int vk)
        {
            if (vk == 0xA0) return "Левый Shift";
            if (vk == 0xA1) return "Правый Shift";
            if (vk == 0x13) return "Pause (Break)";
            if (vk == 0x14) return "Caps Lock";
            if (vk == 0x2C) return "Print Screen";
            if (vk == 0x20) return "Пробел";
            try { return new KeysConverter().ConvertToString((Keys)vk); }
            catch (Exception) { return ((Keys)vk).ToString(); }
        }

        public static string HotkeyText(int vk, int mods)
        {
            string s = "";
            if ((mods & HK.CTRL) != 0) s += "Ctrl+";
            if ((mods & HK.SHIFT) != 0) s += "Shift+";
            if ((mods & HK.ALT) != 0) s += "Alt+";
            if ((mods & HK.WIN) != 0) s += "Win+";
            return s + KeyName(vk);
        }
    }

    /// <summary>Сегментный выбор: приподнятая таблетка с мягкой тенью, без синей обводки.
    /// SelectedIndex == -1 — ничего не выбрано (например, неизвестная раскладка).</summary>
    public class ChoiceSeg : Control
    {
        private string[] _items = new string[0];
        private string[] _badges;
        private int _index;
        private int _hover = -1;
        public event EventHandler SelectedChanged;

        public string[] Items
        {
            get { return _items; }
            set
            {
                _items = value ?? new string[0];
                if (_index >= _items.Length) _index = _items.Length > 0 ? 0 : -1;
                Invalidate();
            }
        }

        /// <summary>Необязательные приглушённые метки справа от текста (например, «RU» / «EN»).</summary>
        public string[] Badges
        {
            get { return _badges; }
            set { _badges = value; Invalidate(); }
        }

        /// <summary>Программная установка: SelectedChanged НЕ вызывается.</summary>
        public int SelectedIndex
        {
            get { return _index; }
            set
            {
                int v = value < 0 ? -1 : Math.Min(_items.Length - 1, value);
                if (v == _index) return;
                _index = v;
                Invalidate();
            }
        }

        public ChoiceSeg()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = UiTheme.Card;
            Cursor = Cursors.Hand;
            Size = new Size(UiTheme.Px(264), UiTheme.Px(32));
        }

        private int HitSeg(int x)
        {
            if (_items.Length == 0 || Width <= 0) return -1;
            return Math.Max(0, Math.Min(_items.Length - 1, x * _items.Length / Width));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = HitSeg(e.X);
            if (h != _hover) { _hover = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = -1; Invalidate(); base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            int seg = HitSeg(e.X);
            if (e.Button == MouseButtons.Left && seg >= 0 && seg != _index)
            {
                _index = seg;
                Invalidate();
                var h = SelectedChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
            base.OnMouseClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int rad = Math.Min(UiTheme.Px(10), Height / 2);
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var p = UiTheme.RoundRect(r, rad))
            using (var b = new SolidBrush(UiTheme.SegTrack))
                g.FillPath(b, p);
            if (_items.Length == 0) return;
            int inset = UiTheme.Px(3);
            float segW = (Width - inset * 2) / (float)_items.Length;
            Font f = UiTheme.Font(9f, false);
            Font fb = UiTheme.Font(9f, true);
            Font fBadge = UiTheme.Font(7.5f, true);
            for (int i = 0; i < _items.Length; i++)
            {
                var seg = new Rectangle(inset + (int)Math.Round(i * segW), inset,
                    (int)Math.Round(segW) - 1, Height - inset * 2 - 1);
                bool sel = i == _index;
                if (sel)
                {
                    UiTheme.FillSoftShadow(g, seg, Math.Max(2, rad - inset), UiTheme.Px(3));
                    using (var p2 = UiTheme.RoundRect(seg, Math.Max(2, rad - inset)))
                    using (var b = new SolidBrush(UiTheme.SegThumb))
                        g.FillPath(b, p2);
                }
                else if (i == _hover)
                {
                    using (var p2 = UiTheme.RoundRect(seg, Math.Max(2, rad - inset)))
                    using (var b = new SolidBrush(Color.FromArgb(UiTheme.IsLight ? 90 : 60, UiTheme.SegThumb)))
                        g.FillPath(b, p2);
                }
                string badge = (_badges != null && i < _badges.Length) ? _badges[i] : null;
                Color tc = sel ? UiTheme.Text : UiTheme.Dim;
                Font tf = sel ? fb : f;
                if (string.IsNullOrEmpty(badge))
                {
                    TextRenderer.DrawText(g, _items[i], tf, seg, tc,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                }
                else
                {
                    Size ts = TextRenderer.MeasureText(_items[i], tf, Size.Empty, TextFormatFlags.NoPadding);
                    Size bs = TextRenderer.MeasureText(badge, fBadge, Size.Empty, TextFormatFlags.NoPadding);
                    int gap = UiTheme.Px(6);
                    int total = ts.Width + gap + bs.Width;
                    int x0 = seg.X + Math.Max(0, (seg.Width - total) / 2);
                    TextRenderer.DrawText(g, _items[i], tf,
                        new Rectangle(x0, seg.Y, ts.Width + 1, seg.Height), tc,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    TextRenderer.DrawText(g, badge, fBadge,
                        new Rectangle(x0 + ts.Width + gap, seg.Y, bs.Width + 1, seg.Height),
                        sel ? UiTheme.Accent : UiTheme.Dim,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }
        }
    }

    /// <summary>Кнопка UI v2: акцентная, нейтральная, красная или мягкая таблетка.</summary>
    public class RoundedButton : Control
    {
        public const int KindAccent = 0;
        public const int KindGhost = 1;
        public const int KindDanger = 2;
        public const int KindSoft = 3;

        private int _kind = KindAccent;
        private bool _hover;
        private bool _down;

        public int Kind
        {
            get { return _kind; }
            set { _kind = value; Invalidate(); }
        }

        public RoundedButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = UiTheme.Card;
            Cursor = Cursors.Hand;
            Size = new Size(UiTheme.Px(110), UiTheme.Px(32));
        }

        /// <summary>Подогнать ширину под текст.</summary>
        public void FitWidth(int minLogical)
        {
            Size t = TextRenderer.MeasureText(Text ?? "", FontFor());
            Width = Math.Max(UiTheme.Px(minLogical), t.Width + UiTheme.Px(28));
        }

        private Font FontFor()
        {
            return UiTheme.Font(9.5f, _kind == KindAccent || _kind == KindDanger);
        }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
        protected override void OnEnabledChanged(EventArgs e)
        {
            _hover = false; _down = false;
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
            base.OnEnabledChanged(e);
        }
        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            int rad = _kind == KindSoft ? Height / 2 : UiTheme.Px(9);
            bool en = Enabled;
            Color fill, text, border = Color.Empty;
            if (!en)
            {
                fill = UiTheme.ChipBg;
                text = UiTheme.Dim;
            }
            else if (_kind == KindAccent)
            {
                fill = _down ? UiTheme.AccentPressed : (_hover ? UiTheme.AccentHover : UiTheme.Accent);
                text = Color.White;
            }
            else if (_kind == KindDanger)
            {
                fill = _down ? UiTheme.Lerp(UiTheme.Danger, Color.Black, 0.15f)
                             : (_hover ? UiTheme.Lerp(UiTheme.Danger, Color.White, 0.1f) : UiTheme.Danger);
                text = Color.White;
            }
            else if (_kind == KindSoft)
            {
                fill = _down || _hover ? UiTheme.Lerp(UiTheme.AccentSoft, UiTheme.Accent, 0.15f) : UiTheme.AccentSoft;
                text = UiTheme.IsLight ? UiTheme.AccentPressed : UiTheme.AccentHover;
            }
            else
            {
                fill = _hover || _down ? UiTheme.RowHover : UiTheme.Input;
                text = UiTheme.Text;
                border = UiTheme.InputBorder;
            }
            using (var p = UiTheme.RoundRect(r, rad))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                if (border != Color.Empty)
                    using (var pen = new Pen(border)) g.DrawPath(pen, p);
            }
            TextRenderer.DrawText(g, Text, FontFor(), r, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>Круглая кнопка-пиктограмма (например, шестерёнка ⚙ в окне трея).</summary>
    public class IconButton : Control
    {
        public string Glyph = "gear";
        private bool _hover;

        public IconButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = UiTheme.Bg;
            Cursor = Cursors.Hand;
            Size = new Size(UiTheme.Px(30), UiTheme.Px(30));
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_hover)
            {
                using (var b = new SolidBrush(UiTheme.RowHover))
                    g.FillEllipse(b, 0, 0, Width - 1, Height - 1);
            }
            int pad = UiTheme.Px(6);
            Glyphs.Draw(g, Glyph, new Rectangle(pad, pad, Width - pad * 2, Height - pad * 2),
                _hover ? UiTheme.Text : UiTheme.Dim);
        }
    }

    /// <summary>Кнопки заголовка окна: крестик и свернуть.</summary>
    public class TitleButton : Control
    {
        public string Kind = "close"; // close | min
        private bool _hover;

        public TitleButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = UiTheme.Bg;
            Cursor = Cursors.Hand;
            Size = new Size(UiTheme.Px(44), UiTheme.Px(34));
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_hover)
            {
                using (var b = new SolidBrush(Kind == "close" ? UiTheme.Danger : UiTheme.RowHover))
                    e.Graphics.FillRectangle(b, 0, 0, Width, Height);
            }
            using (var pen = new Pen(_hover && Kind == "close" ? Color.White : UiTheme.Dim, 1.5f))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                int cx = Width / 2, cy = Height / 2;
                int s = UiTheme.Px(5);
                if (Kind == "close")
                {
                    e.Graphics.DrawLine(pen, cx - s, cy - s, cx + s, cy + s);
                    e.Graphics.DrawLine(pen, cx + s, cy - s, cx - s, cy + s);
                }
                else
                {
                    e.Graphics.DrawLine(pen, cx - s, cy, cx + s, cy);
                }
            }
        }
    }

    /// <summary>Рамка-поле для TextBox без бордюра (скруглённая, с подсветкой фокуса).</summary>
    public class InputPanel : Panel
    {
        private readonly TextBox _tb;

        public TextBox Box { get { return _tb; } }

        public InputPanel(TextBox tb, int height)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            _tb = tb;
            BackColor = UiTheme.Card;
            Height = height;
            Cursor = Cursors.IBeam;
            tb.BorderStyle = BorderStyle.None;
            tb.BackColor = UiTheme.Input;
            tb.ForeColor = UiTheme.Text;
            tb.Parent = this;
            tb.GotFocus += OnBoxFocus;
            tb.LostFocus += OnBoxFocus;
            LayoutBox();
        }

        private void OnBoxFocus(object sender, EventArgs e) { Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (_tb != null && !_tb.IsDisposed) _tb.Focus();
            base.OnMouseDown(e);
        }

        private void LayoutBox()
        {
            if (_tb == null) return;
            int padX = UiTheme.Px(10);
            if (_tb.Multiline)
                _tb.SetBounds(padX, UiTheme.Px(8), Math.Max(UiTheme.Px(50), Width - padX * 2), Height - UiTheme.Px(16));
            else
                _tb.SetBounds(padX, (Height - _tb.Height) / 2, Math.Max(UiTheme.Px(50), Width - padX * 2), _tb.Height);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutBox();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _tb != null)
            {
                _tb.GotFocus -= OnBoxFocus;
                _tb.LostFocus -= OnBoxFocus;
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            bool focus = _tb != null && _tb.Focused;
            using (var p = UiTheme.RoundRect(r, UiTheme.Px(9)))
            {
                using (var b = new SolidBrush(UiTheme.Input)) e.Graphics.FillPath(b, p);
                using (var pen = new Pen(focus ? UiTheme.Accent : UiTheme.InputBorder, focus ? 1.6f : 1f))
                    e.Graphics.DrawPath(pen, p);
            }
        }
    }

    /// <summary>Карточка UI v2: вертикальный стек строк (заголовок + описание + контрол справа)
    /// и строк на всю ширину; сама считает высоту и переносы описаний.</summary>
    public class PageCard : Panel
    {
        public class Row
        {
            public string Title;
            public string Desc;
            public Control Ctrl;
            public int MinH;          // логические пиксели
            public bool Full;
            public bool Visible = true;
            public bool SeparatorAbove = true;
            public Label TitleLabel;
            public Label DescLabel;
            public int Top;
            public int Height;
        }

        private readonly List<Row> _rows = new List<Row>();
        private bool _inLayout;

        public PageCard()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = UiTheme.Bg;
            Height = UiTheme.Px(20);
        }

        private static int Pad { get { return UiTheme.Px(16); } }

        /// <summary>Строка: заголовок, описание (может быть null) и контрол справа (может быть null).</summary>
        public Row AddRow(string title, string desc, Control ctrl, int minH)
        {
            var row = new Row();
            row.Title = title;
            row.Desc = desc;
            row.Ctrl = ctrl;
            row.MinH = minH;
            row.TitleLabel = MkLabel(title ?? "", false);
            Controls.Add(row.TitleLabel);
            row.DescLabel = MkLabel(desc ?? "", true);
            row.DescLabel.Visible = !string.IsNullOrEmpty(desc);
            Controls.Add(row.DescLabel);
            if (ctrl != null) Controls.Add(ctrl);
            _rows.Add(row);
            Relayout();
            return row;
        }

        /// <summary>Строка на всю ширину (поле ввода, чипы, кнопки).</summary>
        public Row AddFull(Control ctrl, int minH, bool separatorAbove)
        {
            var row = new Row();
            row.Ctrl = ctrl;
            row.MinH = minH;
            row.Full = true;
            row.SeparatorAbove = separatorAbove;
            Controls.Add(ctrl);
            var flex = ctrl as IFlexHeight;
            if (flex != null) flex.FlexChanged += OnFlexChanged;
            _rows.Add(row);
            Relayout();
            return row;
        }

        private void OnFlexChanged(object sender, EventArgs e) { Relayout(); }

        public void SetDesc(Row row, string desc)
        {
            if (row == null || row.Desc == desc) return;
            row.Desc = desc;
            row.DescLabel.Text = desc ?? "";
            Relayout();
        }

        public void SetTitle(Row row, string title)
        {
            if (row == null || row.Title == title) return;
            row.Title = title;
            row.TitleLabel.Text = title ?? "";
            Relayout();
        }

        public void SetRowVisible(Row row, bool visible)
        {
            if (row == null || row.Visible == visible) return;
            row.Visible = visible;
            Relayout();
        }

        private static Label MkLabel(string text, bool dim)
        {
            var lbl = new Label();
            lbl.Text = text;
            lbl.Font = UiTheme.Font(dim ? 8.75f : 10f, false);
            lbl.ForeColor = dim ? UiTheme.Dim : UiTheme.Text;
            lbl.BackColor = Color.Transparent;
            lbl.AutoSize = false;
            lbl.UseMnemonic = false;
            if (dim) lbl.Tag = "dim";
            return lbl;
        }

        private static int MeasureWrapped(string text, Font f, int width)
        {
            if (string.IsNullOrEmpty(text) || width <= 0) return 0;
            Size s = TextRenderer.MeasureText(text, f, new Size(width, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            return s.Height + UiTheme.Px(2);
        }

        public void Relayout()
        {
            if (_inLayout) return;
            _inLayout = true;
            try
            {
                int pad = Pad;
                int y = UiTheme.Px(4);
                foreach (Row row in _rows)
                {
                    if (!row.Visible)
                    {
                        if (row.TitleLabel != null) row.TitleLabel.Visible = false;
                        if (row.DescLabel != null) row.DescLabel.Visible = false;
                        if (row.Ctrl != null) row.Ctrl.Visible = false;
                        row.Height = 0;
                        continue;
                    }
                    row.Top = y;
                    if (row.Full)
                    {
                        int w = Math.Max(UiTheme.Px(40), Width - pad * 2);
                        var flex = row.Ctrl as IFlexHeight;
                        int h = flex != null ? flex.MeasureHeight(w) : row.Ctrl.Height;
                        int vpad = UiTheme.Px(8);
                        int rowH = Math.Max(UiTheme.Px(row.MinH), h + vpad * 2);
                        row.Ctrl.SetBounds(pad, y + (rowH - h) / 2, w, h);
                        row.Ctrl.Visible = true;
                        row.Height = rowH;
                    }
                    else
                    {
                        int ctrlW = row.Ctrl != null ? row.Ctrl.Width : 0;
                        int gap = row.Ctrl != null ? UiTheme.Px(14) : 0;
                        int textW = Math.Max(UiTheme.Px(60), Width - pad * 2 - ctrlW - gap);
                        Font tf = row.TitleLabel.Font;
                        Font df = row.DescLabel.Font;
                        int th = Math.Max(MeasureWrapped(row.Title, tf, textW), UiTheme.Px(18));
                        bool hasDesc = !string.IsNullOrEmpty(row.Desc);
                        int dh = hasDesc ? MeasureWrapped(row.Desc, df, textW) : 0;
                        int content = th + (hasDesc ? UiTheme.Px(2) + dh : 0);
                        int ctrlH = row.Ctrl != null ? row.Ctrl.Height : 0;
                        int rowH = Math.Max(UiTheme.Px(row.MinH), Math.Max(content + UiTheme.Px(20), ctrlH + UiTheme.Px(16)));
                        int ty = y + (rowH - content) / 2;
                        row.TitleLabel.SetBounds(pad, ty, textW, th);
                        row.TitleLabel.Visible = true;
                        if (hasDesc)
                        {
                            row.DescLabel.SetBounds(pad, ty + th + UiTheme.Px(2), textW, dh);
                            row.DescLabel.Visible = true;
                        }
                        else row.DescLabel.Visible = false;
                        if (row.Ctrl != null)
                        {
                            row.Ctrl.Location = new Point(Width - pad - ctrlW, y + (rowH - ctrlH) / 2);
                            row.Ctrl.Visible = true;
                        }
                        row.Height = rowH;
                    }
                    y += row.Height;
                }
                int total = y + UiTheme.Px(4);
                if (Height != total) Height = total;
            }
            finally { _inLayout = false; }
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!_inLayout) Relayout();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (Row row in _rows)
                {
                    var flex = row.Ctrl as IFlexHeight;
                    if (flex != null) flex.FlexChanged -= OnFlexChanged;
                }
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var p = UiTheme.RoundRect(r, UiTheme.Px(12)))
            {
                using (var b = new SolidBrush(UiTheme.Card)) g.FillPath(b, p);
                using (var pen = new Pen(UiTheme.CardBorder)) g.DrawPath(pen, p);
            }
            bool first = true;
            using (var pen = new Pen(UiTheme.CardBorder))
            {
                foreach (Row row in _rows)
                {
                    if (!row.Visible) continue;
                    if (!first && row.SeparatorAbove)
                        g.DrawLine(pen, Pad, row.Top, Width - Pad, row.Top);
                    first = false;
                }
            }
            base.OnPaint(e);
        }
    }

    /// <summary>Прокручиваемая страница: вертикальный стек элементов с отступами.</summary>
    public class PagePanel : Panel
    {
        private class Item
        {
            public Control Ctrl;
            public int Gap;     // логические пиксели над элементом
            public bool Shown = true;
            public bool FixedWidth;
        }

        private readonly List<Item> _items = new List<Item>();
        private bool _inLayout;

        public PagePanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            AutoScroll = true;
            BackColor = UiTheme.Bg;
        }

        public int PadX = 24;
        public int PadTop = 4;
        public int PadBottom = 20;

        /// <summary>Добавить элемент; fixedWidth — не растягивать на ширину страницы.</summary>
        public void AddItem(Control c, int gapBefore, bool fixedWidth)
        {
            var it = new Item();
            it.Ctrl = c;
            it.Gap = gapBefore;
            it.FixedWidth = fixedWidth;
            _items.Add(it);
            Controls.Add(c);
            c.SizeChanged += OnItemSizeChanged;
            Relayout();
        }

        public void SetItemShown(Control c, bool shown)
        {
            foreach (Item it in _items)
            {
                if (it.Ctrl == c && it.Shown != shown)
                {
                    it.Shown = shown;
                    Relayout();
                    return;
                }
            }
        }

        private void OnItemSizeChanged(object sender, EventArgs e)
        {
            if (!_inLayout) Relayout();
        }

        public void Relayout()
        {
            if (_inLayout) return;
            // появление/скрытие полосы прокрутки меняет ClientSize — один повторный проход
            for (int pass = 0; pass < 2; pass++)
            {
                int before = ClientSize.Width;
                LayoutOnce();
                if (ClientSize.Width == before) break;
            }
        }

        private void LayoutOnce()
        {
            _inLayout = true;
            try
            {
                int padX = UiTheme.Px(PadX);
                int w = Math.Max(UiTheme.Px(120), ClientSize.Width - padX * 2);
                int y = UiTheme.Px(PadTop);
                int scrollY = AutoScrollPosition.Y;
                foreach (Item it in _items)
                {
                    if (!it.Shown)
                    {
                        it.Ctrl.Visible = false;
                        continue;
                    }
                    y += UiTheme.Px(it.Gap);
                    int cw = it.FixedWidth ? it.Ctrl.Width : w;
                    it.Ctrl.SetBounds(padX, y + scrollY, cw, it.Ctrl.Height);
                    it.Ctrl.Visible = true;
                    y += it.Ctrl.Height;
                }
                AutoScrollMinSize = new Size(0, y + UiTheme.Px(PadBottom));
            }
            finally { _inLayout = false; }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Relayout();
        }

        protected override void OnClientSizeChanged(EventArgs e)
        {
            base.OnClientSizeChanged(e);
            Relayout();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (Item it in _items) it.Ctrl.SizeChanged -= OnItemSizeChanged;
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Теги-чипы с «×» и переносом строк (слова-исключения, программы).</summary>
    public class ChipFlow : Control, IFlexHeight
    {
        private readonly List<string> _items = new List<string>();
        private readonly List<Rectangle> _chips = new List<Rectangle>();
        private readonly List<Rectangle> _xs = new List<Rectangle>();
        private int _hoverX = -1;
        private string _emptyText = "";

        public event Action<string> ChipRemoved;
        public event EventHandler FlexChanged;

        public string EmptyText
        {
            get { return _emptyText; }
            set { _emptyText = value ?? ""; Invalidate(); }
        }

        public int Count { get { return _items.Count; } }

        public ChipFlow()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = UiTheme.Card;
            Height = UiTheme.Px(30);
        }

        /// <summary>Заменить набор чипов (без пересоздания контролов и без мигания при совпадении).</summary>
        public void SetItems(IList<string> items)
        {
            bool same = items != null && items.Count == _items.Count;
            if (same)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (!string.Equals(_items[i], items[i], StringComparison.Ordinal)) { same = false; break; }
                }
            }
            if (same) return;
            _items.Clear();
            if (items != null) _items.AddRange(items);
            _hoverX = -1;
            ComputeLayout(Width, true);
            Invalidate();
            var h = FlexChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        private static Font ChipFont { get { return UiTheme.Font(9f, false); } }

        private int ChipH { get { return UiTheme.Px(28); } }

        public int MeasureHeight(int width)
        {
            return ComputeLayout(width, false);
        }

        private int ComputeLayout(int width, bool store)
        {
            if (store) { _chips.Clear(); _xs.Clear(); }
            int chipH = ChipH;
            if (_items.Count == 0)
            {
                Size es = TextRenderer.MeasureText(_emptyText, ChipFont, new Size(Math.Max(1, width), int.MaxValue),
                    TextFormatFlags.WordBreak);
                return Math.Max(chipH, es.Height);
            }
            int gap = UiTheme.Px(6);
            int xw = UiTheme.Px(20);
            int x = 0, y = 0;
            Font f = ChipFont;
            foreach (string it in _items)
            {
                Size ts = TextRenderer.MeasureText(it, f, Size.Empty, TextFormatFlags.NoPadding);
                int w = Math.Min(Math.Max(1, width), UiTheme.Px(12) + ts.Width + UiTheme.Px(6) + xw);
                if (x > 0 && x + w > width)
                {
                    x = 0;
                    y += chipH + gap;
                }
                if (store)
                {
                    var cr = new Rectangle(x, y, w, chipH);
                    _chips.Add(cr);
                    _xs.Add(new Rectangle(cr.Right - xw - UiTheme.Px(4), cr.Y, xw, chipH));
                }
                x += w + gap;
            }
            return y + chipH;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ComputeLayout(Width, true);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int hit = -1;
            for (int i = 0; i < _xs.Count; i++)
                if (_xs[i].Contains(e.Location)) { hit = i; break; }
            if (hit != _hoverX)
            {
                _hoverX = hit;
                Cursor = hit >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hoverX != -1) { _hoverX = -1; Cursor = Cursors.Default; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                for (int i = 0; i < _xs.Count && i < _items.Count; i++)
                {
                    if (_xs[i].Contains(e.Location))
                    {
                        string item = _items[i];
                        var h = ChipRemoved;
                        if (h != null) h(item);
                        break;
                    }
                }
            }
            base.OnMouseClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Font f = ChipFont;
            if (_items.Count == 0)
            {
                TextRenderer.DrawText(g, _emptyText, f, new Rectangle(0, 0, Width, Height), UiTheme.Dim,
                    TextFormatFlags.WordBreak | TextFormatFlags.VerticalCenter);
                return;
            }
            for (int i = 0; i < _chips.Count && i < _items.Count; i++)
            {
                Rectangle cr = _chips[i];
                using (var p = UiTheme.RoundRect(new Rectangle(cr.X, cr.Y, cr.Width - 1, cr.Height - 1), cr.Height / 2))
                {
                    using (var b = new SolidBrush(UiTheme.ChipBg)) g.FillPath(b, p);
                    using (var pen = new Pen(UiTheme.CardBorder)) g.DrawPath(pen, p);
                }
                Rectangle xr = _xs[i];
                var tr = new Rectangle(cr.X + UiTheme.Px(12), cr.Y, Math.Max(1, xr.X - cr.X - UiTheme.Px(12)), cr.Height);
                TextRenderer.DrawText(g, _items[i], f, tr, UiTheme.Text,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                int cs = UiTheme.Px(16);
                var circle = new Rectangle(xr.X + (xr.Width - cs) / 2, xr.Y + (xr.Height - cs) / 2, cs, cs);
                bool hov = i == _hoverX;
                if (hov)
                {
                    using (var hb = new SolidBrush(UiTheme.RowHover)) g.FillEllipse(hb, circle);
                }
                using (var pen = new Pen(hov ? UiTheme.Danger : UiTheme.Dim, 1.4f))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                    int cx = circle.X + cs / 2, cy = circle.Y + cs / 2, s = UiTheme.Px(3);
                    g.DrawLine(pen, cx - s, cy - s, cx + s, cy + s);
                    g.DrawLine(pen, cx + s, cy - s, cx - s, cy + s);
                }
            }
        }
    }

    /// <summary>Сворачиваемый заголовок блока («Дополнительные жесты Shift»).</summary>
    public class DisclosureRow : Control
    {
        private bool _expanded;
        private bool _hover;

        public event EventHandler ExpandedChanged;

        public bool Expanded
        {
            get { return _expanded; }
            set { if (_expanded != value) { _expanded = value; Invalidate(); } }
        }

        public DisclosureRow()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = UiTheme.Bg;
            Cursor = Cursors.Hand;
            Height = UiTheme.Px(34);
        }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            _expanded = !_expanded;
            Invalidate();
            var h = ExpandedChanged;
            if (h != null) h(this, EventArgs.Empty);
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color c = _hover ? UiTheme.Text : UiTheme.Dim;
            int cx = UiTheme.Px(8), cy = Height / 2, s = UiTheme.Px(4);
            using (var pen = new Pen(c, 1.6f))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                if (_expanded)
                {
                    g.DrawLine(pen, cx - s, cy - s / 2, cx, cy + s / 2);
                    g.DrawLine(pen, cx, cy + s / 2, cx + s, cy - s / 2);
                }
                else
                {
                    g.DrawLine(pen, cx - s / 2, cy - s, cx + s / 2, cy);
                    g.DrawLine(pen, cx + s / 2, cy, cx - s / 2, cy + s);
                }
            }
            TextRenderer.DrawText(g, Text, UiTheme.Font(9.5f, true),
                new Rectangle(UiTheme.Px(20), 0, Width - UiTheme.Px(20), Height), c,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>Сайдбар UI v2: значок и имя приложения, вкладки, подпись версии внизу.</summary>
    public class SidebarPanel : Panel
    {
        private readonly string[] _titles;
        private readonly string[] _icons;
        private int _active;
        private int _hover = -1;

        public event Action<int> PageActivated;

        public SidebarPanel(string[] titles, string[] icons, int active)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            _titles = titles;
            _icons = icons;
            _active = active;
            BackColor = UiTheme.SidebarBg;
        }

        public int Active
        {
            get { return _active; }
            set { if (value != _active) { _active = value; Invalidate(); } }
        }

        private Rectangle ItemRect(int i)
        {
            int h = UiTheme.Px(36);
            int y = UiTheme.Px(64) + i * (h + UiTheme.Px(4));
            return new Rectangle(UiTheme.Px(10), y, Width - UiTheme.Px(20), h);
        }

        private int Hit(Point p)
        {
            for (int i = 0; i < _titles.Length; i++)
                if (ItemRect(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h != _hover)
            {
                _hover = h;
                Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = -1; Invalidate(); base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && Hit(e.Location) < 0)
            {
                // перетаскивание безрамочного окна за пустую часть сайдбара
                Form f = FindForm();
                if (f != null && f.IsHandleCreated)
                {
                    Native.ReleaseCapture();
                    Native.SendMessage(f.Handle, Native.WM_NCLBUTTONDOWN, (IntPtr)Native.HTCAPTION, IntPtr.Zero);
                    return;
                }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (e.Button == MouseButtons.Left && h >= 0 && h != _active)
            {
                _active = h;
                Invalidate();
                var d = PageActivated;
                if (d != null) d(h);
            }
            base.OnMouseClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // значок + имя
            int badge = UiTheme.Px(26);
            var br = new Rectangle(UiTheme.Px(16), UiTheme.Px(18), badge, badge);
            UiTheme.DrawAppBadge(g, br);
            TextRenderer.DrawText(g, "OpenSwitcher", UiTheme.Font(10.5f, true),
                new Rectangle(br.Right + UiTheme.Px(10), br.Y, Width - br.Right - UiTheme.Px(14), badge),
                UiTheme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            Font f = UiTheme.Font(9.5f, false);
            Font fb = UiTheme.Font(9.5f, true);
            for (int i = 0; i < _titles.Length; i++)
            {
                var r = ItemRect(i);
                bool act = i == _active;
                if (act || i == _hover)
                {
                    using (var p = UiTheme.RoundRect(r, UiTheme.Px(9)))
                    using (var b = new SolidBrush(act ? UiTheme.AccentSoft : UiTheme.RowHover))
                        g.FillPath(b, p);
                }
                int ic = UiTheme.Px(18);
                var iconR = new Rectangle(r.X + UiTheme.Px(10), r.Y + (r.Height - ic) / 2, ic, ic);
                Glyphs.Draw(g, _icons[i], iconR, act ? UiTheme.Accent : UiTheme.Dim);
                var textR = new Rectangle(iconR.Right + UiTheme.Px(10), r.Y, r.Right - iconR.Right - UiTheme.Px(12), r.Height);
                TextRenderer.DrawText(g, _titles[i], act ? fb : f, textR, act ? UiTheme.Text : UiTheme.Dim,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }

            // подпись версии
            var vr = new Rectangle(UiTheme.Px(18), Height - UiTheme.Px(40), Width - UiTheme.Px(28), UiTheme.Px(24));
            TextRenderer.DrawText(g, "Версия " + UiTheme.AppVersion, UiTheme.Font(8.5f, false), vr, UiTheme.Dim,
                TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    /// <summary>Перекраска дерева контролов UI v2 под текущую тему.</summary>
    public static class ThemeWalker
    {
        public static Color LabelColor(Label l)
        {
            string tag = l.Tag as string;
            if (tag == "dim") return UiTheme.Dim;
            if (tag == "ok") return UiTheme.Ok;
            if (tag == "amber") return UiTheme.Amber;
            if (tag == "danger") return UiTheme.Danger;
            if (tag == "accent") return UiTheme.Accent;
            return UiTheme.Text;
        }

        /// <summary>surface — цвет подложки, на которой лежат дочерние элементы root.</summary>
        public static void Apply(Control root, Color surface)
        {
            foreach (Control c in root.Controls)
            {
                if (c is PageCard)
                {
                    c.BackColor = surface;
                    Apply(c, UiTheme.Card);
                }
                else if (c is InputPanel)
                {
                    c.BackColor = surface;
                    foreach (Control t in c.Controls)
                    {
                        t.BackColor = UiTheme.Input;
                        t.ForeColor = UiTheme.Text;
                    }
                }
                else if (c is TextBox)
                {
                    c.BackColor = UiTheme.Input;
                    c.ForeColor = UiTheme.Text;
                }
                else if (c is Label)
                {
                    c.BackColor = Color.Transparent;
                    c.ForeColor = LabelColor((Label)c);
                }
                else if (c is SidebarPanel)
                {
                    c.BackColor = UiTheme.SidebarBg;
                }
                else if (c is Panel)
                {
                    c.BackColor = surface;
                    Apply(c, surface);
                }
                else
                {
                    c.BackColor = surface;
                    c.ForeColor = UiTheme.Text;
                }
                c.Invalidate();
            }
        }
    }
}
