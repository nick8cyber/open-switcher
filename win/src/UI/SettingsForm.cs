using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using OpenSwitcher.Core;

namespace OpenSwitcher.UI
{
    /// <summary>
    /// Окно настроек UI v2 (§24.5 п. 2): 680×520 (минимум 660×480, с DPI), сайдбар 180 px
    /// на 4 вкладки, мгновенное автосохранение с индикатором «✓ Сохранено», без футера
    /// «Сбросить / Сохранить» и без вопроса «Закрыть без сохранения?».
    /// </summary>
    public class SettingsForm : Form
    {
        private const int FormW = 680;
        private const int FormH = 520;
        private const int MinW = 660;
        private const int MinH = 480;
        private const int SidebarW = 180;
        private const int HeaderH = 64;
        private const int SavedMs = 1500;

        private static readonly string[] PageTitles = new string[]
        {
            "Основное", "Клавиши", "Словарь и программы", "Система"
        };

        private readonly Engine _engine;
        private readonly float _dpiScale;
        private bool _built;
        private bool _reloading;

        private SidebarPanel _sidebar;
        private Label _lblTitle;
        private Label _lblSaved;
        private TitleButton _btnMin;
        private TitleButton _btnClose;
        private PagePanel[] _pages;
        private Timer _savedTimer;

        // «Основное»
        private PageCard _cardMain;
        private PageCard.Row _rowSens;
        private ToggleSwitch _tAuto, _tEnter, _tLock, _tPopup;
        private ChoiceSeg _segSens;
        private TextBox _tbSandbox;

        // «Клавиши»
        private HotkeyBox _hkWord, _hkSel, _hkUndo, _hkRu, _hkEn, _hkAuto;
        private DisclosureRow _discShift;
        private PageCard _cardShift;
        private PageCard.Row _rowDouble;
        private ToggleSwitch _tDouble;

        // «Словарь и программы»
        private ChipFlow _chipsWords;
        private ChipFlow _chipsApps;
        private TextBox _tbAddWord;
        private RoundedButton _btnAddWord;
        private Panel _appBtnRow;
        private RoundedButton _btnAddCurrent;
        private RoundedButton _btnPickApp;
        private string _currentAppKey = "";

        // «Система»
        private PageCard _cardSys;
        private PageCard.Row _rowOpenLog;
        private ChoiceSeg _segTheme;
        private ToggleSwitch _tRun, _tClip, _tInputMode, _tDevLog;
        private RoundedButton _btnOpenLog;
        private Panel _resetRow;
        private Label _lblResetAsk;
        private RoundedButton _btnReset, _btnResetConfirm, _btnResetCancel, _btnQuit;
        private bool _confirmReset;

        private static string _ownExe;

        public IntPtr SandboxHandle
        {
            get { return _tbSandbox != null && _tbSandbox.IsHandleCreated ? _tbSandbox.Handle : IntPtr.Zero; }
        }

        public SettingsForm(Engine engine)
        {
            _engine = engine;
            _dpiScale = UiTheme.UiScale;
            Text = "OpenSwitcher — настройки";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            BackColor = UiTheme.Bg;
            Font = UiTheme.Font(10f, false);
            KeyPreview = true;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None; // всё строится сразу в масштабированных пикселях

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int w = Math.Min(Sc(FormW), Math.Max(Sc(MinW), wa.Width - Sc(40)));
            int h = Math.Min(Sc(FormH), Math.Max(Sc(MinH), wa.Height - Sc(40)));
            ClientSize = new Size(w, h);
            MinimumSize = new Size(Math.Min(Sc(MinW), w), Math.Min(Sc(MinH), h));

            _savedTimer = new Timer();
            _savedTimer.Interval = SavedMs;
            _savedTimer.Tick += OnSavedTimerTick;

            BuildUi();
            _built = true;
            ReloadModel();

            _engine.StateChanged += OnEngineStateChanged;
        }

        private int Sc(int px) { return (int)Math.Round(px * _dpiScale); }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x20000; // CS_DROPSHADOW — тень у безрамочного окна
                return cp;
            }
        }

        // ---------------------------------------------------------------- построение

        private void BuildUi()
        {
            int cw = ClientSize.Width, ch = ClientSize.Height;
            int sideW = Sc(SidebarW);

            _sidebar = new SidebarPanel(PageTitles, new string[] { "fix", "keys", "dict", "sys" }, 0);
            _sidebar.SetBounds(0, 0, sideW, ch);
            _sidebar.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
            _sidebar.PageActivated += ActivatePage;
            Controls.Add(_sidebar);

            _btnClose = new TitleButton();
            _btnClose.Kind = "close";
            _btnClose.Location = new Point(cw - _btnClose.Width, 0);
            _btnClose.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnClose.Click += delegate { Close(); };
            Controls.Add(_btnClose);

            _btnMin = new TitleButton();
            _btnMin.Kind = "min";
            _btnMin.Location = new Point(_btnClose.Left - _btnMin.Width, 0);
            _btnMin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnMin.Click += delegate { WindowState = FormWindowState.Minimized; };
            Controls.Add(_btnMin);

            _lblTitle = new Label();
            _lblTitle.AutoSize = false;
            _lblTitle.UseMnemonic = false;
            _lblTitle.Font = UiTheme.Font(15f, true);
            _lblTitle.ForeColor = UiTheme.Text;
            _lblTitle.BackColor = Color.Transparent;
            _lblTitle.TextAlign = ContentAlignment.MiddleLeft;
            _lblTitle.SetBounds(sideW + Sc(24), Sc(16), Math.Max(Sc(100), _btnMin.Left - Sc(140) - sideW - Sc(24)), Sc(36));
            _lblTitle.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _lblTitle.MouseDown += OnDragMouseDown;
            Controls.Add(_lblTitle);

            _lblSaved = new Label();
            _lblSaved.AutoSize = false;
            _lblSaved.UseMnemonic = false;
            _lblSaved.Text = "✓ Сохранено";
            _lblSaved.Tag = "ok";
            _lblSaved.Font = UiTheme.Font(9f, true);
            _lblSaved.ForeColor = UiTheme.Ok;
            _lblSaved.BackColor = Color.Transparent;
            _lblSaved.TextAlign = ContentAlignment.MiddleRight;
            _lblSaved.SetBounds(_btnMin.Left - Sc(130), Sc(22), Sc(122), Sc(24));
            _lblSaved.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _lblSaved.Visible = false;
            _lblSaved.MouseDown += OnDragMouseDown;
            Controls.Add(_lblSaved);

            _pages = new PagePanel[4];
            for (int i = 0; i < _pages.Length; i++)
            {
                var pg = new PagePanel();
                // отступ Sc(4) справа и снизу оставляет зону для изменения размера окна
                pg.SetBounds(sideW, Sc(HeaderH), cw - sideW - Sc(4), ch - Sc(HeaderH) - Sc(4));
                pg.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
                pg.Visible = false;
                Controls.Add(pg);
                _pages[i] = pg;
            }

            BuildMainPage(_pages[0]);
            BuildKeysPage(_pages[1]);
            BuildDictPage(_pages[2]);
            BuildSystemPage(_pages[3]);

            ActivatePage(0);
            ApplyTheme();
        }

        private ToggleSwitch MkToggle()
        {
            var t = new ToggleSwitch();
            t.CheckedChanged += OnAnyChanged;
            return t;
        }

        private HotkeyBox MkHotkey()
        {
            var hk = new HotkeyBox();
            hk.HotkeyChanged += OnHotkeyChanged;
            return hk;
        }

        private Label MkSection(string text)
        {
            var l = new Label();
            l.AutoSize = false;
            l.UseMnemonic = false;
            l.Text = text;
            l.Tag = "dim";
            l.Font = UiTheme.Font(9f, true);
            l.ForeColor = UiTheme.Dim;
            l.BackColor = Color.Transparent;
            l.TextAlign = ContentAlignment.BottomLeft;
            l.Height = Sc(22);
            return l;
        }

        private TextBox MkTextBox()
        {
            var tb = new TextBox();
            tb.BorderStyle = BorderStyle.None;
            tb.BackColor = UiTheme.Input;
            tb.ForeColor = UiTheme.Text;
            tb.Font = UiTheme.Font(10.5f, false);
            return tb;
        }

        private RoundedButton MkButton(string text, int kind, int minLogicalW)
        {
            var b = new RoundedButton();
            b.Kind = kind;
            b.Text = text;
            b.Height = Sc(32);
            b.FitWidth(minLogicalW);
            return b;
        }

        // ---------------- «Основное»

        private void BuildMainPage(PagePanel p)
        {
            _cardMain = new PageCard();
            p.AddItem(_cardMain, 0, false);

            _tAuto = MkToggle();
            _cardMain.AddRow("Автоматически исправлять раскладку",
                "Слово в неверной раскладке исправится после пробела или знака препинания", _tAuto, 56);
            _tEnter = MkToggle();
            _cardMain.AddRow("Исправлять перед отправкой по Enter",
                "Последнее слово проверяется до того, как сообщение уйдёт", _tEnter, 56);
            _tLock = MkToggle();
            _cardMain.AddRow("Не вмешиваться после ручного выбора языка",
                "После нажатия Shift автозамена ждёт конца сообщения, смены поля или паузы 40 с", _tLock, 56);
            _segSens = new ChoiceSeg();
            _segSens.Items = new string[] { "Точно", "Баланс", "Максимум" };
            _segSens.Width = Sc(222);
            _segSens.SelectedChanged += OnSensChanged;
            _rowSens = _cardMain.AddRow("Чувствительность", SensHint(1), _segSens, 60);
            _tPopup = MkToggle();
            _cardMain.AddRow("Показывать подсказку у курсора",
                "Плашка «ghbdtn → привет» рядом с местом ввода", _tPopup, 56);

            var cardTry = new PageCard();
            p.AddItem(cardTry, 14, false);
            cardTry.AddRow("Проверить работу", "Напечатайте ghbdtn и пробел — слово исправится сразу", null, 52);
            _tbSandbox = MkTextBox();
            _tbSandbox.HandleCreated += OnSandboxHandleCreated;
            var sand = new InputPanel(_tbSandbox, Sc(36));
            cardTry.AddFull(sand, 0, false);
        }

        private void OnSandboxHandleCreated(object sender, EventArgs e)
        {
            _engine.SandboxHandle = _tbSandbox.Handle;
        }

        private static int SensIndex(double v)
        {
            return v <= 0.85 ? 0 : (v >= 1.25 ? 2 : 1);
        }

        private static double SensValue(int idx, double current)
        {
            if (SensIndex(current) == idx) return current; // точное значение из INI не теряем
            return idx == 0 ? 0.7 : (idx == 2 ? 1.5 : 1.0);
        }

        private static string SensHint(int idx)
        {
            if (idx == 0) return "Исправляет только явные ошибки — меньше ложных срабатываний";
            if (idx == 2) return "Исправляет даже короткие и редкие слова — может ошибаться чаще";
            return "Оптимально для большинства: уверенные исправления без лишних";
        }

        private void OnSensChanged(object sender, EventArgs e)
        {
            _cardMain.SetDesc(_rowSens, SensHint(_segSens.SelectedIndex));
            AutoSave();
        }

        // ---------------- «Клавиши»

        private void BuildKeysPage(PagePanel p)
        {
            p.AddItem(MkSection("Переворот и отмена"), 0, false);
            var c1 = new PageCard();
            p.AddItem(c1, 6, false);
            _hkWord = MkHotkey();
            c1.AddRow("Перевернуть последнее слово", "Исправит слово даже после пробела или Enter", _hkWord, 56);
            _hkSel = MkHotkey();
            c1.AddRow("Перевернуть выделенный текст", "Конвертирует выделение и переключает раскладку", _hkSel, 56);
            _hkUndo = MkHotkey();
            c1.AddRow("Отменить автозамену", "Вернёт слово и раскладку, которые были до замены", _hkUndo, 56);

            p.AddItem(MkSection("Быстрое переключение языка"), 18, false);
            var c2 = new PageCard();
            p.AddItem(c2, 6, false);
            _hkRu = MkHotkey();
            c2.AddRow("Включить Русский", "Одиночное нажатие клавиши или сочетание с Ctrl", _hkRu, 56);
            _hkEn = MkHotkey();
            c2.AddRow("Включить English", null, _hkEn, 52);
            _hkAuto = MkHotkey();
            c2.AddRow("Поставить на паузу / возобновить", "По умолчанию не назначено", _hkAuto, 56);

            _discShift = new DisclosureRow();
            _discShift.Text = "Дополнительные жесты Shift";
            p.AddItem(_discShift, 14, false);
            _cardShift = new PageCard();
            p.AddItem(_cardShift, 4, false);
            _tDouble = MkToggle();
            _rowDouble = _cardShift.AddRow("Двойное нажатие Shift меняет язык", DoubleShiftHint(), _tDouble, 56);
            p.SetItemShown(_cardShift, false);
            _discShift.ExpandedChanged += OnShiftDisclosure;
        }

        private void OnShiftDisclosure(object sender, EventArgs e)
        {
            _pages[1].SetItemShown(_cardShift, _discShift.Expanded);
        }

        private static bool IsSingleShift(int vk, int mods)
        {
            return mods == 0 && (vk == 0xA0 || vk == 0xA1);
        }

        private string DoubleShiftHint()
        {
            bool taken = _hkRu != null && _hkEn != null &&
                         (IsSingleShift(_hkRu.Vk, _hkRu.Mods) || IsSingleShift(_hkEn.Vk, _hkEn.Mods));
            if (taken)
                return "Сейчас не сработает: одиночный Shift уже включает язык. Очистите Shift в полях «Включить Русский» и «Включить English» выше";
            return "Два быстрых нажатия любого Shift переключают раскладку";
        }

        private void OnHotkeyChanged(object sender, EventArgs e)
        {
            _cardShift.SetDesc(_rowDouble, DoubleShiftHint());
            AutoSave();
        }

        // ---------------- «Словарь и программы»

        private void BuildDictPage(PagePanel p)
        {
            p.AddItem(MkSection("Слова-исключения (никогда не исправляются)"), 0, false);
            var cw = new PageCard();
            p.AddItem(cw, 6, false);
            _chipsWords = new ChipFlow();
            _chipsWords.EmptyText = "Пока пусто. Добавьте слово, которое не нужно исправлять, — например, ник или термин";
            _chipsWords.ChipRemoved += OnWordChipRemoved;
            cw.AddFull(_chipsWords, 0, false);

            var addPanel = new Panel();
            addPanel.BackColor = UiTheme.Card;
            addPanel.Height = Sc(34);
            _tbAddWord = MkTextBox();
            _tbAddWord.KeyDown += OnAddWordKeyDown;
            var addInput = new InputPanel(_tbAddWord, Sc(34));
            _btnAddWord = MkButton("+ В словарь", RoundedButton.KindAccent, 110);
            _btnAddWord.Height = Sc(34);
            _btnAddWord.Click += delegate { AddWordFromBox(); };
            addPanel.Controls.Add(addInput);
            addPanel.Controls.Add(_btnAddWord);
            addPanel.Resize += delegate
            {
                int bw = _btnAddWord.Width;
                addInput.SetBounds(0, 0, Math.Max(Sc(60), addPanel.Width - bw - Sc(8)), addPanel.Height);
                _btnAddWord.Location = new Point(addPanel.Width - bw, 0);
            };
            cw.AddFull(addPanel, 0, true);

            p.AddItem(MkSection("Программы, где автозамена выключена"), 18, false);
            var ca = new PageCard();
            p.AddItem(ca, 6, false);
            _chipsApps = new ChipFlow();
            _chipsApps.EmptyText = "Автозамена работает во всех программах";
            _chipsApps.ChipRemoved += OnAppChipRemoved;
            ca.AddFull(_chipsApps, 0, false);

            _appBtnRow = new Panel();
            _appBtnRow.BackColor = UiTheme.Card;
            _appBtnRow.Height = Sc(32);
            _btnAddCurrent = MkButton("+ Добавить", RoundedButton.KindGhost, 120);
            _btnAddCurrent.Click += OnAddCurrentApp;
            _btnPickApp = MkButton("Выбрать программу…", RoundedButton.KindGhost, 150);
            _btnPickApp.Click += OnPickApp;
            _appBtnRow.Controls.Add(_btnAddCurrent);
            _appBtnRow.Controls.Add(_btnPickApp);
            _appBtnRow.Resize += delegate { LayoutAppButtons(); };
            ca.AddFull(_appBtnRow, 0, true);
        }

        private void OnAddWordKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                AddWordFromBox();
            }
        }

        private void AddWordFromBox()
        {
            string w = (_tbAddWord.Text ?? "").Trim();
            if (w.Length == 0) return;
            _engine.AddRejectedWord(w);
            _tbAddWord.Text = "";
            _chipsWords.SetItems(_engine.GetRejectedWords());
            FlashSaved();
        }

        private void OnWordChipRemoved(string word)
        {
            _engine.RemoveRejectedWord(word);
            _chipsWords.SetItems(_engine.GetRejectedWords());
            FlashSaved();
        }

        private void OnAppChipRemoved(string app)
        {
            // исключения меняются ТОЛЬКО через движок: живой engine.S.Exclusions
            _engine.SetAppExcluded(app, false);
            ReloadModel();
            FlashSaved();
        }

        private void OnAddCurrentApp(object sender, EventArgs e)
        {
            string key = CurrentExternalApp();
            if (key.Length == 0) return;
            _engine.SetAppExcluded(key, true);
            ReloadModel();
            FlashSaved();
        }

        private void OnPickApp(object sender, EventArgs e)
        {
            string key = null;
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "Выберите программу";
                dlg.Filter = "Программы (*.exe)|*.exe";
                dlg.CheckFileExists = true;
                dlg.Multiselect = false;
                try { dlg.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles); }
                catch (Exception) { }
                if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.FileName))
                    key = Path.GetFileName(dlg.FileName).ToLowerInvariant();
            }
            if (string.IsNullOrEmpty(key)) return;
            _engine.SetAppExcluded(key, true);
            ReloadModel();
            FlashSaved();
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
                        using (Process pr = Process.GetCurrentProcess())
                            n = (pr.ProcessName ?? "").ToLowerInvariant();
                    }
                    catch (Exception) { n = ""; }
                    _ownExe = n;
                }
                return _ownExe;
            }
        }

        /// <summary>Имя процесса последнего внешнего окна (своё окно не предлагаем).</summary>
        private string CurrentExternalApp()
        {
            string n = (_engine.LastExternalAppName ?? "").Trim();
            if (n.Length == 0) return "";
            string low = n.ToLowerInvariant();
            string own = OwnExe;
            if (own.Length > 0 && (low == own || low == own + ".exe")) return "";
            return n;
        }

        private static List<string> ParseExclusions(string raw)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(raw)) return list;
            foreach (string part in raw.ToLowerInvariant().Split(new char[] { ',', ';' }))
            {
                string t = part.Trim();
                if (t.Length > 0 && !list.Contains(t)) list.Add(t);
            }
            return list;
        }

        private void LayoutAppButtons()
        {
            if (_appBtnRow == null) return;
            int x = 0;
            if (_btnAddCurrent.Visible)
            {
                int maxW = Math.Max(Sc(80), _appBtnRow.Width - _btnPickApp.Width - Sc(8));
                _btnAddCurrent.FitWidth(120);
                if (_btnAddCurrent.Width > maxW) _btnAddCurrent.Width = maxW;
                _btnAddCurrent.SetBounds(0, 0, _btnAddCurrent.Width, _appBtnRow.Height);
                x = _btnAddCurrent.Right + Sc(8);
            }
            _btnPickApp.SetBounds(x, 0, _btnPickApp.Width, _appBtnRow.Height);
        }

        private void UpdateAddCurrentButton(List<string> excluded)
        {
            _currentAppKey = CurrentExternalApp();
            bool show = _currentAppKey.Length > 0 && !excluded.Contains(_currentAppKey.ToLowerInvariant());
            if (show) _btnAddCurrent.Text = "+ Добавить «" + _currentAppKey + "»";
            _btnAddCurrent.Visible = show;
            LayoutAppButtons();
        }

        // ---------------- «Система»

        private void BuildSystemPage(PagePanel p)
        {
            _cardSys = new PageCard();
            p.AddItem(_cardSys, 0, false);
            _segTheme = new ChoiceSeg();
            _segTheme.Items = new string[] { "Авто", "Светлое", "Тёмное" };
            _segTheme.Width = Sc(222);
            _segTheme.SelectedChanged += OnThemeSegChanged;
            _cardSys.AddRow("Оформление", null, _segTheme, 52);
            _tRun = MkToggle();
            _cardSys.AddRow("Запускать при входе в систему", "OpenSwitcher будет стартовать вместе с Windows", _tRun, 56);
            _tClip = MkToggle();
            _cardSys.AddRow("Сохранять буфер обмена",
                "После переворота выделенного текста вернуть прежнее содержимое буфера", _tClip, 56);
            _tInputMode = MkToggle();
            _cardSys.AddRow("Совместимость с антивирусами",
                "Печатать через сообщения окна вместо SendInput. Включайте, только если антивирус (например, COMODO HIPS) мешает замене. Может не работать в Chromium и играх",
                _tInputMode, 56);
            _tDevLog = MkToggle();
            _cardSys.AddRow("Подробный отчёт для диагностики",
                "Записывать решения автозамены в файл log.txt — пригодится для поиска ошибок", _tDevLog, 56);
            _btnOpenLog = MkButton("Открыть журнал", RoundedButton.KindGhost, 130);
            _btnOpenLog.Click += OnOpenLog;
            _rowOpenLog = _cardSys.AddRow("Журнал", "Файл log.txt в папке настроек", _btnOpenLog, 52);

            _resetRow = new Panel();
            _resetRow.BackColor = UiTheme.Bg;
            _resetRow.Height = Sc(34);
            _btnReset = MkButton("Вернуть заводские настройки…", RoundedButton.KindGhost, 200);
            _btnReset.Click += delegate { SetConfirmReset(true); };
            _btnResetConfirm = MkButton("Подтвердить сброс", RoundedButton.KindDanger, 150);
            _btnResetConfirm.Click += OnResetConfirmed;
            _btnResetCancel = MkButton("Отмена", RoundedButton.KindGhost, 90);
            _btnResetCancel.Click += delegate { SetConfirmReset(false); };
            _btnQuit = MkButton("Выключить OpenSwitcher", RoundedButton.KindDanger, 170);
            _btnQuit.Click += OnQuit;
            _lblResetAsk = new Label();
            _lblResetAsk.AutoSize = false;
            _lblResetAsk.UseMnemonic = false;
            _lblResetAsk.Text = "Переключатели, клавиши и оформление вернутся к заводским. Словарь и исключения программ сохранятся.";
            _lblResetAsk.Tag = "dim";
            _lblResetAsk.Font = UiTheme.Font(8.75f, false);
            _lblResetAsk.ForeColor = UiTheme.Dim;
            _lblResetAsk.BackColor = Color.Transparent;
            _resetRow.Controls.Add(_btnReset);
            _resetRow.Controls.Add(_btnResetConfirm);
            _resetRow.Controls.Add(_btnResetCancel);
            _resetRow.Controls.Add(_btnQuit);
            _resetRow.Controls.Add(_lblResetAsk);
            _resetRow.Resize += delegate { LayoutResetRow(); };
            p.AddItem(_resetRow, 16, false);
            SetConfirmReset(false);
        }

        private void SetConfirmReset(bool confirm)
        {
            _confirmReset = confirm;
            _btnReset.Visible = !confirm;
            _btnResetConfirm.Visible = confirm;
            _btnResetCancel.Visible = confirm;
            _lblResetAsk.Visible = confirm;
            if (!confirm && _resetRow.Height != Sc(34)) _resetRow.Height = Sc(34);
            LayoutResetRow();
        }

        private void LayoutResetRow()
        {
            if (_resetRow == null) return;
            int w = _resetRow.Width;
            int bh = Sc(34);
            _btnQuit.SetBounds(w - _btnQuit.Width, 0, _btnQuit.Width, bh);
            int leftMax = Math.Max(Sc(80), _btnQuit.Left - Sc(12));
            if (!_confirmReset)
            {
                _btnReset.SetBounds(0, 0, Math.Min(_btnReset.Width, leftMax), bh);
                return;
            }
            // высота пояснения — по реальному переносу строк (при ширине окна 660 px текст
            // занимает 3 строки и не должен подрезаться)
            Size ask = TextRenderer.MeasureText(_lblResetAsk.Text, _lblResetAsk.Font,
                new Size(leftMax, int.MaxValue), TextFormatFlags.WordBreak);
            int askH = Math.Max(bh, ask.Height);
            _lblResetAsk.SetBounds(0, 0, leftMax, askH);
            int by = askH + Sc(8);
            _btnResetConfirm.SetBounds(0, by, _btnResetConfirm.Width, bh);
            _btnResetCancel.SetBounds(_btnResetConfirm.Right + Sc(8), by, _btnResetCancel.Width, bh);
            int rowH = by + bh;
            if (_resetRow.Height != rowH) _resetRow.Height = rowH;
        }

        private void OnResetConfirmed(object sender, EventArgs e)
        {
            // learned.txt, accepted.txt и исключения программ движок сохраняет
            _engine.ResetSettingsToDefaults();
            SetConfirmReset(false);
            ReloadModel();
            FlashSaved();
        }

        private void OnQuit(object sender, EventArgs e)
        {
            if (OpenSwitcher.Program.Tray != null) OpenSwitcher.Program.Tray.Shutdown();
            else Application.Exit();
        }

        private void OnOpenLog(object sender, EventArgs e)
        {
            try
            {
                string dir = SettingsStore.Dir;
                string path = Path.Combine(dir, "log.txt");
                Process pr;
                if (File.Exists(path))
                {
                    pr = Process.Start(path);
                }
                else
                {
                    Directory.CreateDirectory(dir);
                    pr = Process.Start("explorer.exe", "\"" + dir + "\"");
                }
                if (pr != null) pr.Dispose();
            }
            catch (Exception) { }
        }

        private void OnThemeSegChanged(object sender, EventArgs e)
        {
            if (_reloading) return;
            int idx = Math.Max(0, _segTheme.SelectedIndex);
            UiTheme.ApplyMode(idx); // Program.OnThemeChanged перекрасит окна
            AutoSave();
        }

        // ---------------------------------------------------------------- модель и автосохранение

        private void OnAnyChanged(object sender, EventArgs e)
        {
            if (sender == _tDevLog) _cardSys.SetRowVisible(_rowOpenLog, _tDevLog.Checked);
            AutoSave();
        }

        private void OnEngineStateChanged()
        {
            if (IsDisposed || Disposing) return;
            if (InvokeRequired)
            {
                if (IsHandleCreated) BeginInvoke(new MethodInvoker(OnEngineStateChanged));
                return;
            }
            ReloadModel();
        }

        private static void SetHk(HotkeyBox hk, int vk, int mods)
        {
            // активный захват сочетания не сбрасываем
            if (hk.Capturing) return;
            hk.SetHotkey(vk, mods);
        }

        /// <summary>Перечитать модель из живого engine.S. Флаг _reloading подавляет автосохранение
        /// и индикатор «✓ Сохранено»; поля «+ В словарь» / «Проверить работу» и активный захват
        /// хоткея не трогаются.</summary>
        public void ReloadModel()
        {
            if (!_built || IsDisposed) return;
            _reloading = true;
            try
            {
                Settings s = _engine.S;
                _tAuto.Checked = s.AutoConvertOnWordEnd;
                _tEnter.Checked = s.FixOnEnter;
                _tLock.Checked = s.LockAutoAfterManualSwitch;
                int si = SensIndex(s.Sensitivity);
                _segSens.SelectedIndex = si;
                _cardMain.SetDesc(_rowSens, SensHint(si));
                _tPopup.Checked = s.ShowPopup;

                SetHk(_hkWord, s.HotFixWordVk, s.HotFixWordMods);
                SetHk(_hkSel, s.HotFixSelVk, s.HotFixSelMods);
                SetHk(_hkUndo, s.HotUndoVk, s.HotUndoMods);
                SetHk(_hkRu, s.HotRuVk, s.HotRuMods);
                SetHk(_hkEn, s.HotEnVk, s.HotEnMods);
                SetHk(_hkAuto, s.HotAutoToggleVk, s.HotAutoToggleMods);
                _tDouble.Checked = s.DoubleShiftSwitch;
                _cardShift.SetDesc(_rowDouble, DoubleShiftHint());

                _chipsWords.SetItems(_engine.GetRejectedWords());
                List<string> excl = ParseExclusions(s.Exclusions);
                _chipsApps.SetItems(excl);
                UpdateAddCurrentButton(excl);

                int tm = s.ThemeMode < 0 || s.ThemeMode > 2 ? 0 : s.ThemeMode;
                _segTheme.SelectedIndex = tm;
                _tRun.Checked = s.StartWithWindows;
                _tClip.Checked = s.RestoreClipboard;
                _tInputMode.Checked = s.InputMode == 1;
                _tDevLog.Checked = s.DevLog;
                _cardSys.SetRowVisible(_rowOpenLog, s.DevLog);

                if (UiTheme.Mode != tm) UiTheme.ApplyMode(tm);
            }
            finally { _reloading = false; }
        }

        /// <summary>Мгновенное автосохранение: значения окна + скрытые INI-ключи; Exclusions и
        /// Paused ВСЕГДА из живого engine.S (не из кэша окна).</summary>
        private void AutoSave()
        {
            if (_reloading || !_built || IsDisposed) return;
            Settings cur = _engine.S;
            var s = new Settings();

            // скрытые INI-ключи — без изменений
            s.MinWordLen = cur.MinWordLen;
            s.SpaceDedupMs = cur.SpaceDedupMs;
            s.TapMinMs = cur.TapMinMs;
            s.PasteConvertApps = cur.PasteConvertApps;
            s.DefaultsV = cur.DefaultsV;

            // живое состояние движка (окно трея могло изменить их при открытых настройках)
            s.Exclusions = cur.Exclusions;
            s.Paused = cur.Paused;

            // «Основное»
            s.AutoConvertOnWordEnd = _tAuto.Checked;
            s.FixOnEnter = _tEnter.Checked;
            s.LockAutoAfterManualSwitch = _tLock.Checked;
            s.Sensitivity = SensValue(_segSens.SelectedIndex, cur.Sensitivity);
            s.ShowPopup = _tPopup.Checked;

            // «Клавиши»
            s.HotFixWordVk = _hkWord.Vk;
            s.HotFixWordMods = _hkWord.Mods;
            s.HotFixSelVk = _hkSel.Vk;
            s.HotFixSelMods = _hkSel.Mods;
            s.HotUndoVk = _hkUndo.Vk;
            s.HotUndoMods = _hkUndo.Mods;
            s.HotRuVk = _hkRu.Vk;
            s.HotRuMods = _hkRu.Mods;
            s.HotEnVk = _hkEn.Vk;
            s.HotEnMods = _hkEn.Mods;
            s.HotAutoToggleVk = _hkAuto.Vk;
            s.HotAutoToggleMods = _hkAuto.Mods;
            s.DoubleShiftSwitch = _tDouble.Checked;

            // «Система»
            s.ThemeMode = Math.Max(0, _segTheme.SelectedIndex);
            s.StartWithWindows = _tRun.Checked;
            s.RestoreClipboard = _tClip.Checked;
            s.InputMode = _tInputMode.Checked ? 1 : 0;
            s.DevLog = _tDevLog.Checked;

            bool autostartChanged = s.StartWithWindows != cur.StartWithWindows;
            SettingsStore.Save(s);
            if (autostartChanged) OpenSwitcher.Program.SetAutostart(s.StartWithWindows);
            _engine.Apply(s);
            FlashSaved();
        }

        private void FlashSaved()
        {
            if (_reloading || _lblSaved == null || _savedTimer == null) return;
            _lblSaved.Visible = true;
            _lblSaved.BringToFront();
            _savedTimer.Stop();
            _savedTimer.Start();
        }

        private void OnSavedTimerTick(object sender, EventArgs e)
        {
            if (_savedTimer != null) _savedTimer.Stop();
            if (_lblSaved != null) _lblSaved.Visible = false;
        }

        // ---------------------------------------------------------------- страницы и тема

        private void ActivatePage(int index)
        {
            if (_pages == null || index < 0 || index >= _pages.Length) return;
            for (int i = 0; i < _pages.Length; i++) _pages[i].Visible = i == index;
            _pages[index].BringToFront();
            _pages[index].Relayout();
            _lblTitle.Text = PageTitles[index];
            _sidebar.Active = index;
        }

        public void ApplyTheme()
        {
            if (IsDisposed) return;
            BackColor = UiTheme.Bg;
            ThemeWalker.Apply(this, UiTheme.Bg);
            Invalidate(true);
        }

        // ---------------------------------------------------------------- окно

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            try
            {
                int pref = Native.DWMWCP_ROUND;
                Native.DwmSetWindowAttribute(Handle, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, 4);
            }
            catch (Exception) { }
            _engine.UiFormHandle = Handle;
            _engine.SandboxHandle = SandboxHandle;
            ReloadModel();
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            // переход из другого внешнего окна в уже открытые Настройки: имя в «+ Добавить «…»» — актуальное
            if (IsDisposed || Disposing || !_built || _engine == null) return;
            UpdateAddCurrentButton(ParseExclusions(_engine.S.Exclusions));
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _engine.StateChanged -= OnEngineStateChanged;
            if (_engine.UiFormHandle == Handle) _engine.UiFormHandle = IntPtr.Zero;
            _engine.SandboxHandle = IntPtr.Zero;
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _engine.StateChanged -= OnEngineStateChanged;
                if (_savedTimer != null)
                {
                    _savedTimer.Stop();
                    _savedTimer.Tick -= OnSavedTimerTick;
                    _savedTimer.Dispose();
                    _savedTimer = null;
                }
                if (_tbSandbox != null) _tbSandbox.HandleCreated -= OnSandboxHandleCreated;
            }
            base.Dispose(disposing);
        }

        private bool AnyHotkeyCapturing()
        {
            HotkeyBox[] all = new HotkeyBox[] { _hkWord, _hkSel, _hkUndo, _hkRu, _hkEn, _hkAuto };
            foreach (HotkeyBox hk in all)
                if (hk != null && hk.Capturing) return true;
            return false;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                // Esc во время захвата хоткея отменяет захват, иначе окно закрывается сразу
                if (AnyHotkeyCapturing())
                {
                    base.OnKeyDown(e);
                    return;
                }
                e.Handled = true;
                Close();
                return;
            }
            base.OnKeyDown(e);
        }

        private void OnDragMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            Native.ReleaseCapture();
            Native.SendMessage(Handle, Native.WM_NCLBUTTONDOWN, (IntPtr)Native.HTCAPTION, IntPtr.Zero);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && e.Y < Sc(HeaderH))
            {
                Native.ReleaseCapture();
                Native.SendMessage(Handle, Native.WM_NCLBUTTONDOWN, (IntPtr)Native.HTCAPTION, IntPtr.Zero);
                return;
            }
            base.OnMouseDown(e);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x84;
            base.WndProc(ref m);
            if (m.Msg != WM_NCHITTEST || WindowState != FormWindowState.Normal) return;
            if ((int)m.Result != 1) return; // только HTCLIENT
            int lp = unchecked((int)(long)m.LParam);
            var pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
            int grip = Sc(6);
            bool right = pt.X >= ClientSize.Width - grip;
            bool bottom = pt.Y >= ClientSize.Height - grip;
            bool left = pt.X < grip;
            bool top = pt.Y < grip;
            int hit = 0;
            if (bottom && right) hit = 17;      // HTBOTTOMRIGHT
            else if (bottom && left) hit = 16;  // HTBOTTOMLEFT
            else if (top && right) hit = 14;    // HTTOPRIGHT
            else if (top && left) hit = 13;     // HTTOPLEFT
            else if (right) hit = 11;           // HTRIGHT
            else if (bottom) hit = 15;          // HTBOTTOM
            else if (left) hit = 10;            // HTLEFT
            else if (top) hit = 12;             // HTTOP
            if (hit != 0) m.Result = (IntPtr)hit;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (var pen = new Pen(UiTheme.CardBorder))
            {
                int sideW = Sc(SidebarW);
                e.Graphics.DrawLine(pen, sideW - 1, 0, sideW - 1, ClientSize.Height);
                e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            }
            base.OnPaint(e);
        }
    }
}
