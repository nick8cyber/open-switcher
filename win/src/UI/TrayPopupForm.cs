using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using OpenSwitcher.Core;

namespace OpenSwitcher.UI
{
    /// <summary>
    /// v1.4.0 (§24.5 п. 1): безрамочное окно трея 308 px (с DPI), открывается левым кликом по
    /// иконке, закрывается по Deactivate. Ровно 4 блока: шапка, сегмент раскладки, карточка
    /// последней замены, карточка текущей программы. Без WS_EX_NOACTIVATE: окно активируется,
    /// поэтому UndoRecentFromUi()/BanRecentWordFromUi() вызываются строго ДО Hide(), пока окно
    /// трея владеет правом перевода foreground-фокуса.
    /// </summary>
    public class TrayPopupForm : Form
    {
        private const int PopupW = 308;
        private const int PadL = 16;
        private const int GapL = 12;
        private const int HeaderL = 48;
        private const int SegL = 38;
        private const int ConvFullL = 116;
        private const int ConvShortL = 76;
        private const int ConvEmptyL = 56;
        private const int AppL = 76;

        private static readonly Color[] BadgePalette = new Color[]
        {
            Color.FromArgb(0x36, 0x71, 0xF6), Color.FromArgb(0x8B, 0x5C, 0xF6), Color.FromArgb(0x1F, 0xA4, 0x63),
            Color.FromArgb(0xE0, 0x7B, 0x2E), Color.FromArgb(0xD9, 0x4F, 0x8A), Color.FromArgb(0x23, 0x9C, 0xBE)
        };

        private readonly Engine _engine;
        private readonly float _dpiScale;

        private ToggleSwitch _tMain;
        private IconButton _btnGear;
        private ChoiceSeg _segLayout;
        private RoundedButton _btnUndo;
        private RoundedButton _btnBan;
        private ToggleSwitch _tApp;
        private ToolTip _tip;
        private Timer _clock;

        private bool _syncing;
        private bool _anchorBottom;
        private int _lastHiddenTick;
        private bool _hiddenOnce;

        private Rectangle _rHeader;
        private Rectangle _rConv;
        private Rectangle _rApp;

        private bool _paused;
        private LastConversion _lc;
        private string _appKey = "";
        private string _appDisplay = "";
        private bool _appExcluded;

        private static string _ownExe;

        /// <summary>Нажата шестерёнка ⚙: окно трея уже скрыто, нужно открыть настройки.</summary>
        public event Action SettingsRequested;

        public TrayPopupForm(Engine engine)
        {
            _engine = engine;
            _dpiScale = UiTheme.UiScale;
            Text = "OpenSwitcher";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = UiTheme.Bg;
            Font = UiTheme.Font(9.5f, false);
            ClientSize = new Size(Sc(PopupW), Sc(360));

            BuildUi();

            _clock = new Timer();
            _clock.Interval = 15000;
            _clock.Tick += OnClockTick;

            _engine.StateChanged += OnEngineStateChanged;
        }

        private int Sc(int px) { return (int)Math.Round(px * _dpiScale); }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: без кнопки на панели задач и в Alt+Tab (НЕ NOACTIVATE)
                return cp;
            }
        }

        // ---------------------------------------------------------------- построение

        private void BuildUi()
        {
            _tMain = new ToggleSwitch();
            _tMain.CheckedChanged += OnMainToggle;
            Controls.Add(_tMain);

            _btnGear = new IconButton();
            _btnGear.Glyph = "gear";
            _btnGear.Click += OnGearClick;
            Controls.Add(_btnGear);

            _tip = new ToolTip();
            _tip.SetToolTip(_btnGear, "Открыть настройки");
            _tip.SetToolTip(_tMain, "Автозамена включена / на паузе");

            _segLayout = new ChoiceSeg();
            _segLayout.Items = new string[] { "Русская", "English" };
            _segLayout.Badges = new string[] { "RU", "EN" };
            _segLayout.SelectedIndex = -1;
            _segLayout.Height = Sc(SegL);
            _segLayout.SelectedChanged += OnLayoutPicked;
            Controls.Add(_segLayout);

            _btnUndo = new RoundedButton();
            _btnUndo.Kind = RoundedButton.KindSoft;
            _btnUndo.Text = "↩ Вернуть";
            _btnUndo.Height = Sc(30);
            _btnUndo.Visible = false;
            _btnUndo.Click += OnUndoClick;
            Controls.Add(_btnUndo);

            _btnBan = new RoundedButton();
            _btnBan.Kind = RoundedButton.KindSoft;
            _btnBan.Text = "+ В словарь";
            _btnBan.Height = Sc(30);
            _btnBan.Visible = false;
            _btnBan.Click += OnBanClick;
            Controls.Add(_btnBan);
            _tip.SetToolTip(_btnBan, "Больше никогда не исправлять это слово");

            _tApp = new ToggleSwitch();
            _tApp.Visible = false;
            _tApp.CheckedChanged += OnAppToggle;
            Controls.Add(_tApp);

            ApplyTheme();
            LayoutUi();
        }

        // ---------------------------------------------------------------- показ / скрытие

        /// <summary>Окно скрыли меньше ms миллисекунд назад (антидребезг повторного левого клика).</summary>
        public bool HiddenRecently(int ms)
        {
            if (!_hiddenOnce) return false;
            int age = unchecked(Environment.TickCount - _lastHiddenTick);
            return age >= 0 && age < ms;
        }

        /// <summary>Показать окно у точки клика по иконке трея.</summary>
        public void ShowNear(Point anchor)
        {
            ApplyTheme();
            RefreshState();
            PlaceNear(anchor);
            if (!Visible) Show();
            Activate();
            try { Native.SetForegroundWindow(Handle); }
            catch (Exception) { }
        }

        private void PlaceNear(Point anchor)
        {
            Screen scr = Screen.FromPoint(anchor);
            Rectangle wa = scr.WorkingArea;
            Rectangle b = scr.Bounds;
            int w = Width, h = Height, gap = Sc(10);
            int x = anchor.X - w / 2;
            int y;
            _anchorBottom = false;
            if (wa.Bottom < b.Bottom) { y = wa.Bottom - h - gap; _anchorBottom = true; }   // панель задач снизу
            else if (wa.Top > b.Top) y = wa.Top + gap;                                       // сверху
            else { y = anchor.Y - h - gap; _anchorBottom = true; }
            if (wa.Left > b.Left) x = wa.Left + gap;                                         // слева
            else if (wa.Right < b.Right) x = wa.Right - w - gap;                             // справа
            x = Math.Max(wa.Left + gap, Math.Min(x, wa.Right - w - gap));
            y = Math.Max(wa.Top + gap, Math.Min(y, wa.Bottom - h - gap));
            Location = new Point(x, y);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (Visible) Hide();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible)
            {
                if (_clock != null) _clock.Start();
            }
            else
            {
                _lastHiddenTick = Environment.TickCount;
                _hiddenOnce = true;
                if (_clock != null) _clock.Stop();
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                Hide();
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _engine.TrayPopupHandle = Handle;
            try
            {
                int pref = Native.DWMWCP_ROUND;
                Native.DwmSetWindowAttribute(Handle, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, 4);
            }
            catch (Exception) { }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (_engine.TrayPopupHandle == Handle) _engine.TrayPopupHandle = IntPtr.Zero;
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _engine.StateChanged -= OnEngineStateChanged;
                _engine.TrayPopupHandle = IntPtr.Zero;
                if (_clock != null)
                {
                    _clock.Stop();
                    _clock.Tick -= OnClockTick;
                    _clock.Dispose();
                    _clock = null;
                }
                if (_tip != null)
                {
                    _tip.Dispose();
                    _tip = null;
                }
            }
            base.Dispose(disposing);
        }

        // ---------------------------------------------------------------- состояние

        private void OnEngineStateChanged()
        {
            if (IsDisposed || Disposing) return;
            if (InvokeRequired)
            {
                if (IsHandleCreated) BeginInvoke(new MethodInvoker(OnEngineStateChanged));
                return;
            }
            if (Visible) RefreshState();
        }

        private void OnClockTick(object sender, EventArgs e)
        {
            if (Visible) RefreshState();
        }

        private static string OwnExe
        {
            get
            {
                if (_ownExe == null)
                {
                    string n = "";
                    try
                    {
                        using (Process p = Process.GetCurrentProcess())
                            n = (p.ProcessName ?? "").ToLowerInvariant();
                    }
                    catch (Exception) { n = ""; }
                    _ownExe = n;
                }
                return _ownExe;
            }
        }

        /// <summary>Ключ внешней программы; своё окно (запасной путь _fgProc) не показываем.</summary>
        private string ExternalAppKey()
        {
            string n = (_engine.LastExternalAppName ?? "").Trim();
            if (n.Length == 0) return "";
            string low = n.ToLowerInvariant();
            string own = OwnExe;
            if (own.Length > 0 && (low == own || low == own + ".exe")) return "";
            return n;
        }

        /// <summary>Имя процесса без «.exe» с заглавной первой буквой.</summary>
        public static string DisplayAppName(string procName)
        {
            string s = (procName ?? "").Trim();
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
            if (s.Length == 0) return "";
            return char.ToUpperInvariant(s[0]).ToString() + s.Substring(1);
        }

        private static string AgoText(DateTime at)
        {
            double sec = (DateTime.Now - at).TotalSeconds;
            if (sec < 60) return "только что";
            int min = (int)Math.Floor(sec / 60.0);
            return min.ToString() + " мин назад";
        }

        /// <summary>Перечитать состояние движка (без побочных эффектов: события контролов не вызываются).</summary>
        public void RefreshState()
        {
            if (IsDisposed) return;
            _syncing = true;
            try
            {
                _paused = _engine.S.Paused;
                _tMain.Checked = !_paused;

                int lang = _engine.GetExternalLayoutLang();
                _segLayout.SelectedIndex = lang == 0 ? 0 : (lang == 1 ? 1 : -1);

                _lc = _engine.LastConversion;
                bool canUndo = _lc != null && _lc.CanUndo && !_lc.Undone;
                bool canBan = _lc != null && _lc.WordToBan != null;
                _btnUndo.Visible = canUndo;
                _btnUndo.Enabled = canUndo;
                _btnBan.Visible = canBan;
                if (canBan)
                {
                    bool added = _lc.AddedToStopList;
                    _btnBan.Text = added ? "✓ В словаре" : "+ В словарь";
                    _btnBan.Enabled = !added;
                }

                _appKey = ExternalAppKey();
                _appDisplay = DisplayAppName(_appKey);
                _appExcluded = _appKey.Length > 0 && _engine.IsLastExternalAppExcluded();
                _tApp.Checked = !_appExcluded;
                _tApp.Visible = _appKey.Length > 0;
            }
            finally { _syncing = false; }
            LayoutUi();
            Invalidate();
        }

        // ---------------------------------------------------------------- действия

        private void OnMainToggle(object sender, EventArgs e)
        {
            if (_syncing) return;
            bool wantActive = _tMain.Checked;
            if (wantActive == _engine.S.Paused) _engine.ToggleAuto();
            _paused = _engine.S.Paused;
            _tMain.Checked = !_paused;
            Invalidate();
        }

        private void OnGearClick(object sender, EventArgs e)
        {
            Hide();
            var h = SettingsRequested;
            if (h != null) h();
        }

        private void OnLayoutPicked(object sender, EventArgs e)
        {
            if (_syncing) return;
            int idx = _segLayout.SelectedIndex;
            // окно трея НЕ закрывается: раскладка меняется у последнего внешнего окна
            if (idx == 0 || idx == 1) _engine.SwitchLayoutExplicit(idx);
        }

        private void OnUndoClick(object sender, EventArgs e)
        {
            LastConversion lc = _engine.LastConversion;
            if (lc == null || !lc.CanUndo || lc.Undone)
            {
                RefreshState();
                return;
            }
            // СТРОГО ДО Hide(): движок переводит фокус в окно отката, пока право
            // перевода foreground-фокуса ещё у окна трея
            _engine.UndoRecentFromUi();
            Hide();
        }

        private void OnBanClick(object sender, EventArgs e)
        {
            LastConversion lc = _engine.LastConversion;
            if (lc == null || lc.WordToBan == null)
            {
                RefreshState();
                return;
            }
            // СТРОГО ДО возможного Hide(): при живой точке отката движок вернёт фокус в её окно
            _engine.BanRecentWordFromUi();
            bool rollback = lc != null && lc.CanUndo && !lc.Undone &&
                            (DateTime.Now - lc.At).TotalSeconds <= 30.0;
            if (rollback)
            {
                Hide();
                return;
            }
            _btnBan.Text = "✓ В словаре";
            _btnBan.Enabled = false;
            LayoutUi();
            Invalidate();
        }

        private void OnAppToggle(object sender, EventArgs e)
        {
            if (_syncing) return;
            if (ExternalAppKey().Length == 0)
            {
                RefreshState();
                return;
            }
            _engine.ToggleLastExternalAppExclusion();
            RefreshState();
        }

        // ---------------------------------------------------------------- тема и раскладка

        public void ApplyTheme()
        {
            BackColor = UiTheme.Bg;
            if (_tMain != null) _tMain.BackColor = UiTheme.Bg;
            if (_btnGear != null) _btnGear.BackColor = UiTheme.Bg;
            if (_segLayout != null) _segLayout.BackColor = UiTheme.Bg;
            if (_btnUndo != null) _btnUndo.BackColor = UiTheme.Card;
            if (_btnBan != null) _btnBan.BackColor = UiTheme.Card;
            if (_tApp != null) _tApp.BackColor = UiTheme.Card;
            Invalidate(true);
        }

        private void LayoutUi()
        {
            if (_tMain == null) return;
            int pad = Sc(PadL);
            int gap = Sc(GapL);
            int w = Sc(PopupW);
            int inner = w - pad * 2;
            int y = pad;

            // (1) шапка
            int hh = Sc(HeaderL);
            _rHeader = new Rectangle(pad, y, inner, hh);
            _btnGear.Location = new Point(w - pad - _btnGear.Width + Sc(4), y + (hh - _btnGear.Height) / 2);
            _tMain.Location = new Point(_btnGear.Left - Sc(8) - _tMain.Width, y + (hh - _tMain.Height) / 2);
            y += hh + gap;

            // (2) сегмент раскладки
            _segLayout.SetBounds(pad, y, inner, Sc(SegL));
            y += Sc(SegL) + gap;

            // (3) последняя замена
            bool anyBtn = _btnUndo.Visible || _btnBan.Visible;
            int convH = _lc == null ? Sc(ConvEmptyL) : (anyBtn ? Sc(ConvFullL) : Sc(ConvShortL));
            _rConv = new Rectangle(pad, y, inner, convH);
            if (_lc != null && anyBtn)
            {
                int bh = Sc(30);
                int by = _rConv.Bottom - Sc(14) - bh;
                int bx = _rConv.X + Sc(14);
                if (_btnUndo.Visible)
                {
                    _btnUndo.FitWidth(96);
                    _btnUndo.SetBounds(bx, by, _btnUndo.Width, bh);
                    bx += _btnUndo.Width + Sc(8);
                }
                if (_btnBan.Visible)
                {
                    _btnBan.FitWidth(112);
                    _btnBan.SetBounds(bx, by, Math.Min(_btnBan.Width, _rConv.Right - Sc(14) - bx), bh);
                }
            }
            y += convH + gap;

            // (4) текущая программа
            int appH = Sc(AppL);
            _rApp = new Rectangle(pad, y, inner, appH);
            _tApp.Location = new Point(_rApp.Right - Sc(14) - _tApp.Width, y + (appH - _tApp.Height) / 2);
            y += appH + pad;

            if (ClientSize.Height != y)
            {
                int delta = y - ClientSize.Height;
                ClientSize = new Size(w, y);
                if (Visible && _anchorBottom) Top -= delta;
            }
        }

        // ---------------------------------------------------------------- отрисовка

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var border = new Pen(UiTheme.CardBorder))
                g.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);

            PaintHeader(g);
            PaintConvCard(g);
            PaintAppCard(g);
            base.OnPaint(e);
        }

        private void PaintCard(Graphics g, Rectangle r)
        {
            using (var p = UiTheme.RoundRect(r, Sc(12)))
            {
                using (var b = new SolidBrush(UiTheme.Card)) g.FillPath(b, p);
                using (var pen = new Pen(UiTheme.CardBorder)) g.DrawPath(pen, p);
            }
        }

        private void PaintHeader(Graphics g)
        {
            int bs = Sc(34);
            var badge = new Rectangle(_rHeader.X, _rHeader.Y + (_rHeader.Height - bs) / 2, bs, bs);
            UiTheme.DrawAppBadge(g, badge);

            int tx = badge.Right + Sc(10);
            int tw = Math.Max(Sc(40), _tMain.Left - Sc(8) - tx);
            Font fTitle = UiTheme.Font(11f, true);
            Font fStatus = UiTheme.Font(8.5f, false);
            int titleH = TextRenderer.MeasureText("OpenSwitcher", fTitle).Height;
            int statusH = TextRenderer.MeasureText("Работает", fStatus).Height;
            int top = badge.Y + (bs - titleH - statusH) / 2;
            TextRenderer.DrawText(g, "OpenSwitcher", fTitle, new Rectangle(tx, top, tw, titleH), UiTheme.Text,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);

            Color sc = _paused ? UiTheme.Amber : UiTheme.Ok;
            string st = _paused ? "На паузе" : "Работает";
            int dot = Sc(7);
            int sy = top + titleH;
            using (var b = new SolidBrush(sc))
                g.FillEllipse(b, tx, sy + (statusH - dot) / 2, dot, dot);
            TextRenderer.DrawText(g, st, fStatus, new Rectangle(tx + dot + Sc(6), sy, tw - dot - Sc(6), statusH), sc,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
        }

        private void PaintConvCard(Graphics g)
        {
            PaintCard(g, _rConv);
            int px = Sc(14);
            var inner = new Rectangle(_rConv.X + px, _rConv.Y, _rConv.Width - px * 2, _rConv.Height);
            if (_lc == null)
            {
                TextRenderer.DrawText(g, "Последних замен пока нет", UiTheme.Font(9.5f, false), inner, UiTheme.Dim,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }
            Font fCap = UiTheme.Font(8.5f, false);
            Font fMain = UiTheme.Font(11f, true);
            int capH = TextRenderer.MeasureText("Ag", fCap).Height;
            int mainH = TextRenderer.MeasureText("Ag", fMain).Height;
            int y = _rConv.Y + Sc(12);
            string caption = _lc.Undone ? "Последняя замена · возвращено" : "Последняя замена";
            string ago = AgoText(_lc.At);
            int agoW = TextRenderer.MeasureText(ago, fCap, Size.Empty, TextFormatFlags.NoPadding).Width + Sc(2);
            TextRenderer.DrawText(g, caption, fCap, new Rectangle(inner.X, y, inner.Width - agoW - Sc(8), capH),
                UiTheme.Dim, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, ago, fCap, new Rectangle(inner.Right - agoW, y, agoW, capH),
                UiTheme.Dim, TextFormatFlags.NoPadding | TextFormatFlags.Right);
            y += capH + Sc(4);
            string pair = _lc.From + "  →  " + _lc.To;
            TextRenderer.DrawText(g, pair, fMain, new Rectangle(inner.X, y, inner.Width, mainH),
                UiTheme.Text, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }

        private void PaintAppCard(Graphics g)
        {
            PaintCard(g, _rApp);
            int px = Sc(14);
            int bs = Sc(38);
            var badge = new Rectangle(_rApp.X + px, _rApp.Y + (_rApp.Height - bs) / 2, bs, bs);
            bool has = _appKey.Length > 0;
            Color bc = has ? BadgePalette[BadgeIndex(_appKey)] : UiTheme.ChipBg;
            using (var p = UiTheme.Squircle(badge))
            using (var b = new SolidBrush(bc))
                g.FillPath(b, p);
            if (has)
            {
                string letter = _appDisplay.Length > 0 ? _appDisplay.Substring(0, 1) : "?";
                TextRenderer.DrawText(g, letter, UiTheme.Font(13f, true), badge, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            else
            {
                int gp = Sc(10);
                Glyphs.Draw(g, "block", new Rectangle(badge.X + gp, badge.Y + gp, bs - gp * 2, bs - gp * 2), UiTheme.Dim);
            }

            int tx = badge.Right + Sc(12);
            int right = has ? _tApp.Left - Sc(10) : _rApp.Right - px;
            int tw = Math.Max(Sc(40), right - tx);
            if (!has)
            {
                TextRenderer.DrawText(g, "Переключитесь в любое окно, чтобы управлять им здесь",
                    UiTheme.Font(9f, false), new Rectangle(tx, _rApp.Y, tw, _rApp.Height), UiTheme.Dim,
                    TextFormatFlags.WordBreak | TextFormatFlags.VerticalCenter);
                return;
            }
            Font fTitle = UiTheme.Font(9.5f, true);
            Font fSub = UiTheme.Font(8.5f, false);
            int th = TextRenderer.MeasureText("Ag", fTitle).Height;
            int sh = TextRenderer.MeasureText("Ag", fSub).Height;
            int top = _rApp.Y + (_rApp.Height - th - sh - Sc(2)) / 2;
            TextRenderer.DrawText(g, "Автозамена в „" + _appDisplay + "“", fTitle, new Rectangle(tx, top, tw, th),
                UiTheme.Text, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            string sub = _appExcluded ? "Отключено для этой программы" : "Сейчас открыто это окно";
            TextRenderer.DrawText(g, sub, fSub, new Rectangle(tx, top + th + Sc(2), tw, sh),
                _appExcluded ? UiTheme.Amber : UiTheme.Dim,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }

        private static int BadgeIndex(string key)
        {
            int hsh = 17;
            string k = (key ?? "").ToLowerInvariant();
            for (int i = 0; i < k.Length; i++) hsh = unchecked(hsh * 31 + k[i]);
            int idx = hsh % BadgePalette.Length;
            return idx < 0 ? -idx : idx;
        }
    }
}
