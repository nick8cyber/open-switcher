using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using OpenSwitcher.Core;

namespace OpenSwitcher.UI
{
    /// <summary>Трей UI v2: левый клик — окно трея (toggle), правый — компактное меню.</summary>
    public class TrayService : IDisposable
    {
        /// <summary>Антидребезг повторного левого клика по иконке (§24.5 п. 1).</summary>
        private const int ToggleDebounceMs = 200;

        private readonly Engine _engine;
        private NotifyIcon _icon;
        private Icon _iconImage;
        private IntPtr _hIcon = IntPtr.Zero;
        private ContextMenuStrip _menu;
        private ToolStripMenuItem _miPause;
        private SettingsForm _form;
        private TrayPopupForm _popup;
        private bool _disposed;

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public TrayService(Engine engine)
        {
            _engine = engine;
        }

        public void Init()
        {
            _icon = new NotifyIcon();
            _iconImage = MakeIcon(out _hIcon);
            _icon.Icon = _iconImage;
            _icon.Text = "OpenSwitcher";
            _icon.Visible = true;
            _menu = BuildMenu();
            _icon.ContextMenuStrip = _menu;
            _icon.MouseClick += OnIconMouseClick;
            UpdateTooltip();
            _engine.SettingsApplied += UpdateTooltip;
            _engine.Converted += OnConverted;
            _engine.Info += OnInfo;
        }

        private void OnConverted(string o, string n)
        {
            if (_engine.S.ShowPopup) ConvertPopup.Show(_engine.CaretPoint(), o, n);
        }

        private void OnInfo(string msg)
        {
            if (_engine.S.ShowPopup) ConvertPopup.Show(_engine.CaretPoint(), msg, "");
        }

        private void OnIconMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) TogglePopup();
        }

        /// <summary>Левый клик: открыть окно трея или закрыть уже открытое.</summary>
        public void TogglePopup()
        {
            if (_disposed) return;
            if (_popup != null && !_popup.IsDisposed)
            {
                if (_popup.Visible)
                {
                    _popup.Hide();
                    return;
                }
                // нажатие на иконку уже закрыло окно через Deactivate — не открывать снова
                if (_popup.HiddenRecently(ToggleDebounceMs)) return;
            }
            EnsurePopup();
            _popup.ShowNear(Cursor.Position);
        }

        private void EnsurePopup()
        {
            if (_popup != null && !_popup.IsDisposed) return;
            _popup = new TrayPopupForm(_engine);
            _popup.SettingsRequested += ShowSettings;
        }

        public void UpdateTooltip()
        {
            if (_icon == null) return;
            _icon.Text = "OpenSwitcher — " + (_engine.S.Paused ? "на паузе" : "работает");
        }

        private ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip();
            menu.Renderer = new DarkMenuRenderer();
            menu.BackColor = UiTheme.Card;
            menu.ForeColor = UiTheme.Text;
            menu.ShowImageMargin = false;
            menu.Font = UiTheme.Font(10f, false);

            var miSettings = new ToolStripMenuItem("Настройки…");
            miSettings.Font = UiTheme.Font(10f, true);
            miSettings.Click += delegate { ShowSettings(); };

            _miPause = new ToolStripMenuItem("Пауза");
            _miPause.Click += delegate { _engine.ToggleAuto(); };

            var miExit = new ToolStripMenuItem("Выключить OpenSwitcher");
            miExit.Click += delegate { Shutdown(); };

            menu.Items.Add(miSettings);
            menu.Items.Add(_miPause);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miExit);
            menu.Opening += delegate { RefreshMenu(); };
            return menu;
        }

        private void RefreshMenu()
        {
            if (_popup != null && !_popup.IsDisposed && _popup.Visible) _popup.Hide();
            if (_miPause != null)
                _miPause.Text = _engine.S.Paused ? "Продолжить" : "Пауза";
            ApplyTheme();
        }

        /// <summary>Перекрасить меню трея под текущую тему (окна обновляет Program.OnThemeChanged).</summary>
        public void ApplyTheme()
        {
            if (_menu == null) return;
            _menu.BackColor = UiTheme.Card;
            _menu.ForeColor = UiTheme.Text;
            foreach (ToolStripItem it in _menu.Items) it.ForeColor = UiTheme.Text;
            _menu.Invalidate();
        }

        public void ShowSettings()
        {
            if (_disposed) return;
            if (_popup != null && !_popup.IsDisposed && _popup.Visible) _popup.Hide();
            if (_form != null && !_form.IsDisposed)
            {
                if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
                _form.Activate();
                return;
            }
            _form = new SettingsForm(_engine);
            _form.Show();
            _form.Activate();
        }

        /// <summary>«Выключить OpenSwitcher» (меню трея и окно настроек).</summary>
        public void Shutdown()
        {
            if (_icon != null) _icon.Visible = false;
            if (_popup != null && !_popup.IsDisposed) _popup.Hide();
            Application.Exit();
        }

        private static Icon MakeIcon(out IntPtr hIcon)
        {
            hIcon = IntPtr.Zero;
            try
            {
                using (var bmp = new Bitmap(32, 32))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (var path = UiTheme.RoundRect(new Rectangle(1, 1, 30, 30), 9))
                        using (var brush = new LinearGradientBrush(new Rectangle(0, 0, 32, 32),
                            UiTheme.Accent, Color.FromArgb(0x7C, 0x5C, 0xFF), 70f))
                            g.FillPath(brush, path);
                        using (var pen = new Pen(Color.White, 2.6f))
                        {
                            pen.StartCap = LineCap.Round;
                            pen.EndCap = LineCap.Round;
                            g.DrawLine(pen, 8, 12, 22, 12);
                            g.DrawLine(pen, 22, 12, 18, 8);
                            g.DrawLine(pen, 22, 12, 18, 16);
                            g.DrawLine(pen, 24, 21, 10, 21);
                            g.DrawLine(pen, 10, 21, 14, 17);
                            g.DrawLine(pen, 10, 21, 14, 25);
                        }
                    }
                    hIcon = bmp.GetHicon();
                    return Icon.FromHandle(hIcon);
                }
            }
            catch (Exception)
            {
                hIcon = IntPtr.Zero;
                return SystemIcons.Application;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _engine.SettingsApplied -= UpdateTooltip;
            _engine.Converted -= OnConverted;
            _engine.Info -= OnInfo;
            if (_popup != null)
            {
                _popup.SettingsRequested -= ShowSettings;
                if (!_popup.IsDisposed) _popup.Dispose();
                _popup = null;
            }
            if (_icon != null)
            {
                _icon.MouseClick -= OnIconMouseClick;
                _icon.Visible = false;
                _icon.ContextMenuStrip = null;
                _icon.Dispose();
                _icon = null;
            }
            if (_menu != null)
            {
                _menu.Dispose();
                _menu = null;
            }
            if (_iconImage != null && _hIcon != IntPtr.Zero)
            {
                _iconImage.Dispose();
                DestroyIcon(_hIcon);
            }
            _iconImage = null;
            _hIcon = IntPtr.Zero;
        }
    }

    /// <summary>Рендерер меню трея в цветах текущей темы.</summary>
    public class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkMenuColors()) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected)
            {
                var r = new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
                using (var p = UiTheme.RoundRect(r, 6))
                using (var b = new SolidBrush(UiTheme.RowHover))
                    e.Graphics.FillPath(b, p);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = UiTheme.Text;
            base.OnRenderItemText(e);
        }
    }

    public class DarkMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return UiTheme.Card; } }
        public override Color ImageMarginGradientBegin { get { return UiTheme.Card; } }
        public override Color ImageMarginGradientMiddle { get { return UiTheme.Card; } }
        public override Color ImageMarginGradientEnd { get { return UiTheme.Card; } }
        public override Color MenuBorder { get { return UiTheme.CardBorder; } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
        public override Color SeparatorDark { get { return UiTheme.CardBorder; } }
        public override Color SeparatorLight { get { return UiTheme.CardBorder; } }
    }
}
