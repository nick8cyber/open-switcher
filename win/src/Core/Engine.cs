using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace OpenSwitcher.Core
{
    /// <summary>v1.4.0 (§24.4): последняя замена для карточки окна трея. Объявлена на уровне
    /// пространства имён (вне class Engine), чтобы свойство Engine.LastConversion не
    /// конфликтовало с вложенным типом (CS0102). WordToBan — одиночное набранное слово без
    /// ретро-префикса (null для многословных флипов); CanUndo — была ли поставлена точка
    /// отката (false для FixOnEnter, !injOk и конвертации выделения).</summary>
    public sealed class LastConversion
    {
        public string From { get; private set; }
        public string To { get; private set; }
        public string WordToBan { get; private set; }
        public bool CanUndo { get; private set; }
        public DateTime At { get; private set; }
        public bool WasAuto { get; private set; }
        public bool Undone { get; set; }
        public bool AddedToStopList { get; set; }

        public LastConversion(string from, string to, string wordToBan, bool canUndo, bool wasAuto)
        {
            From = from ?? "";
            To = to ?? "";
            WordToBan = string.IsNullOrEmpty(wordToBan) ? null : wordToBan;
            CanUndo = canUndo;
            At = DateTime.Now;
            WasAuto = wasAuto;
        }
    }

    /// <summary>v1.4.1 (§6.3, §25): сессионный лок после ручного выбора языка. Объявлен на уровне
    /// пространства имён (вне class Engine), чтобы поле Engine не конфликтовало с типом (CS0102).
    /// Все методы принимают явный nowTick (Environment.TickCount) и считают интервалы через
    /// unchecked(nowTick - ...) — переполнение TickCount (~24.8 сут) безопасно, SelfTest — без Sleep.
    /// Фазы: Armed (!HasTyped) — клики/смена окна до первого символа в течение PreInputGraceMs
    /// лок сохраняют; Typing (HasTyped) — лок держится до Enter, внешнего клика/окна или паузы.</summary>
    public sealed class ManualSession
    {
        /// <summary>Скользящий порог простоя от последнего реального не-модификаторного keydown.</summary>
        public const int SessionPauseMs = 40000;
        /// <summary>Окно пред-ввода фазы Armed («нажал Shift → кликнул в поле → печатает»).</summary>
        public const int PreInputGraceMs = 5000;

        public bool Locked;
        public int ArmedTick;
        public int LastInputTick;
        public bool HasTyped;

        /// <summary>Взведение: часы ввода обновляются вместе с ArmedTick — первая буква после
        /// долгой паузы не снимает лок по устаревшему времени ввода.</summary>
        public void Arm(int nowTick)
        {
            Locked = true;
            ArmedTick = nowTick;
            LastInputTick = nowTick;
            HasTyped = false;
        }

        public void Unlock()
        {
            Locked = false;
            HasTyped = false;
        }

        /// <summary>Простой сессии достиг порога SessionPauseMs.</summary>
        public bool IsIdleExpired(int nowTick)
        {
            return Locked && unchecked(nowTick - LastInputTick) >= SessionPauseMs;
        }

        /// <summary>Фаза Armed и окно пред-ввода ещё не истекло.</summary>
        public bool InPreInputGrace(int nowTick)
        {
            return !HasTyped && unchecked(nowTick - ArmedTick) < PreInputGraceMs;
        }

        /// <summary>Внешний клик / переход в другое внешнее окно снимает лок только в фазе Typing
        /// или после окна пред-ввода.</summary>
        public bool ShouldUnlockOnExternalFocus(int nowTick)
        {
            return Locked && !InPreInputGrace(nowTick);
        }
    }

    /// <summary>
    /// Сердце программы: низкоуровневые хуки, буфер слова, детект неверной раскладки,
    /// исполнение исправлений (по Enter, по концу слова, хоткеями, double-Shift).
    /// </summary>
    public class Engine : IDisposable
    {
        public Settings S;

        private Native.HookProc _kbProc;
        private Native.HookProc _mouseProc;
        private Native.WinEventProc _winProc;
        private IntPtr _kbHook = IntPtr.Zero;
        private IntPtr _mouseHook = IntPtr.Zero;
        private IntPtr _winHook = IntPtr.Zero;

        private readonly WordBuffer _buf = new WordBuffer();
        private List<KeyRec> _lastWord = new List<KeyRec>();
        private int _lastWordAt;             // тикант снимка последнего слова
        private int _lastWordSepVk;          // разделитель сразу после последнего слова (0 = неизвестен/Enter)
        private bool _lastWordSepShift;      // ... набран с Shift ('?', '!', RU ',')
        // когда пробел оказался в тексте ПРЯМО ПЕРЕД кареткой (досыл замены или нажатие); 0 — перед
        // кареткой не наш пробел (после него была буква/знак/забой/Enter/клик...). Дедуп глотает
        // пробел только сразу после пробела — 'слово, дальше' пробел после запятой не теряет
        private int _spaceAtCaretTick;

        // Глотание клавиши в LL-хуке — ТОЛЬКО ненулевым возвратом. return IntPtr.Zero (без
        // CallNextHookEx) клавишу НЕ блокирует: она доходит до приложения ПОСЛЕ всего, что движок
        // успел инжектировать внутри колбэка (проверено экспериментом 29.09: F24 с return 0 дошла,
        // с return 1 — нет; инжекция из колбэка применяется раньше исходной клавиши). Так
        // «проглоченный» пробел конвертации приходил вслед за досланным — 'привет␣␣' после каждой
        // замены; дедуп, Backspace-отмена, gap-буфер и хоткеи тоже «глотали» мимо
        private static readonly IntPtr SwallowKey = (IntPtr)1;
        private IntPtr _lastWordHwnd;        // окно, где набрано последнее слово (0 = неизвестно)

        // ретро-флип одиночной буквы (§7): 'f␣ns' -> «а ты». Одиночная буква + ровно один пробел
        // прямо перед текущим словом; если слово конвертируется из ТОЙ ЖЕ раскладки — буква
        // переворачивается вместе с ним (сигнал намерения даёт следующее слово)
        private List<KeyRec> _prevSingle;    // null — кандидата нет
        private IntPtr _prevSingleHkl;       // раскладка, в которой набрана буква
        private IntPtr _prevSingleHwnd;
        private bool _boundaryClean = true;  // перед кареткой чистая граница слова (пробел/Enter/начало ввода)
        private bool _wordStartClean;        // слово в буфере началось после чистой границы ('b2b' — нет)
        private bool _wordTainted;           // токен содержит цифры, '_', '/', '@', '#' — не конвертировать до пробела/Enter

        private int _suppressUntil;          // тикант до которого игнорируем собственную инжекцию
        private int _lastDownVk;             // последний нажатый VK — для отсечения авторепита хоткеев
        private bool _isAutoRepeat;
        private int _lastShiftDown;
        private bool _anyKeySinceShift;
        private int _tapVk;                  // клавиша, чей «тап» отслеживается
        private int _tapTarget;              // 0 = РУС, 1 = ENG
        private int _tapDownTick;
        private int _lastTapDoneTick;        // когда прошлёл последний успешный тап-переключатель (для дребезг-фильтра)
        private bool _tapAlone;              // между нажатием и отпусканием не было других клавиш
        // v1.4.1 (§6.3, §25): сессионный лок ручного выбора языка — автодетект молчит на ВСЕХ словах
        // сессии до Enter, внешнего клика/окна (по фазам Armed/Typing) или паузы 40 с
        private readonly ManualSession _manualSession = new ManualSession();
        private int _lastInputTick;          // последний НЕмодификаторный keydown (без F8) — синхронен с _manualSession.LastInputTick
        private int _wdTicks;                // счётчик тиков watchdog'а (heartbeat раз в 10 тиков)
        private int _noFlipUntil;            // кулдаун после ручной правки: юзер чинит текст сам — не мешаем
        private int _markCount;              // счётчик пользовательских меток в журнале (Ctrl+F12)
        private string _lastConvertInfo = "-"; // последняя конвертация «было -> стало» — для снимка в метке
        private int _lastConvertTick;        // когда была последняя конвертация
        private int _lastConvertLang = -1;   // в какой язык конвертили последний раз (контекст для одиночных букв)
        private IntPtr _expectedHkl;         // раскладка, которую ожидаем в переднем окне
        private IntPtr _expectedHwnd;        // окно, для которого ожидаем _expectedHkl
        private bool _expectedValid;
        private int _expectGraceUntil;       // до этого тиканта смену HKL считаем «догоняет» PostMessage

        // точка отката последней автозамены
        private bool _undoPending;
        private bool _undoFromAuto;          // true = точка поставлена авто-конвертацией (для мгновенного Ctrl+Z)
        private bool _autoRejectEligible;    // живёт только до первой правки/ввода после автозамены
        private string _undoText = "";       // что было набрано (до замены)
        private int _undoLen;                // длина заменённого текста (сколько стирать)
        private string _undoPrefix = "";     // ретро-флип: исходная буква+пробел перед словом ('f␣'), вернуть при откате
        private int _undoPrefixLen;          // ... и длина напечатанного вместо неё («а␣» = 2)
        private string _undoSepText = "";    // разделитель после слова, как его напечатал юзер (в старой раскладке)
        private IntPtr _undoHkl;             // раскладка до замены
        private IntPtr _undoHwnd;            // окно, где была замена
        private IntPtr _undoFocus;           // поле ввода, где была замена (фокус внутри окна)
        private int _undoTick;
        private int _keysSinceUndoPoint;     // нажатий после замены: >0 — откат небезопасен
        public static bool TestInjectMode;   // ВРЕМЕННО: трактовать инжектированный ввод как настоящий
        private List<KeyRec> _undoTail = new List<KeyRec>(); // хвост: что юзер напечатал после замены
        private bool _undoTailBroken;        // хвост испорчен (enter/cap) — откат запрещён

        // v1.4.0 (§24.2): физическое (не-injected) состояние Ctrl и Z — для точного автоповтора
        // Ctrl+Z и восстановления удержанного Ctrl после отката
        private bool _physLCtrlDown;
        private bool _physRCtrlDown;
        private bool _physZDown;

        // компенсация лага смены раскладки после тапа Shift
        private bool _gapActive;
        private IntPtr _gapHkl;              // целевая раскладка
        private int _gapGen;                 // поколение gap-окна: таймер досыла от прошлого тапа не трогает новое
        private readonly List<KeyRec> _gapBuf = new List<KeyRec>();
        private int _gapDeadline;
        private System.Windows.Forms.Timer _hookWatchdog; // переустановка LL-хуков: Windows молча снимает их при таймаутах колбэка.
        // Только WinForms-таймер (UI-поток)! System.Threading.Timer ставит хуки из потока пула без
        // message loop — LL-колбэки туда не доставляются, и через 60 с после старта всё умирает молча.

        // обучение: слова, автозамену которых юзер отменил — больше не конвертировать
        private readonly HashSet<string> _rejected = new HashSet<string>();
        private const int RejectedCap = 1000;

        // обучение в другую сторону: слова, конвертацию которых юзер принял —
        // конвертировать даже при сомнительном скоринге
        private readonly HashSet<string> _accepted = new HashSet<string>();

        /// <summary>v1.4.0 (§24.4): рабочий каталог экземпляра, фиксируется при создании —
        /// все пути и отложенные записи (Defer) используют только его.</summary>
        private readonly string _storageDir = SettingsStore.Dir;
        private readonly bool _hooksInstalled;
        private readonly bool _manageAutostart;

        private string LearnedPath
        {
            get { return System.IO.Path.Combine(_storageDir, "learned.txt"); }
        }

        // состояние переднего окна
        private IntPtr _fgHwnd;
        private IntPtr _fgHkl;
        private IntPtr _fgFocus;
        private string _fgProc = "";
        private IntPtr _bufStartHkl;         // раскладка ПЕРВОЙ буквы слова: сменилась посреди — рендер буфера врёт (мac-паритет 'момогу')
        private readonly Dictionary<uint, string> _procCache = new Dictionary<uint, string>();

        // дескрипторы собственного UI (настройки): исключаем автоисправление вне "песочницы"
        public IntPtr UiFormHandle;
        public IntPtr SandboxHandle;
        /// <summary>v1.4.0: окно трея (TrayPopupForm) — клики и фокус в нём не ломают откат.</summary>
        public IntPtr TrayPopupHandle;

        // v1.4.0 (§24.4): последнее ВНЕШНЕЕ окно (не своё и не трей) — для карточки трея
        private IntPtr _lastExternalHwnd;
        private string _lastExternalProc = "";
        private IntPtr _ownCacheHwnd;
        private bool _ownCacheVal;
        private static readonly uint OwnPid = Native.GetCurrentProcessId();

        /// <summary>Последняя замена для карточки трея (null — замен ещё не было).</summary>
        public LastConversion LastConversion { get; private set; }

        // ---- PasswordGuard (порт с мак): авто-конвертация не заходит в парольные поля.
        // UIA-опрос IsPassword занимает десятки мс — вызывать из LL-колбэка НЕЛЬЗЯ (Windows
        // молча снимает хуки при таймауте колбэка, см. watchdog): синхронно в хуке живёт
        // только чтение кэша и стиль окна (ES_PASSWORD — одна syscall); UIA уезжает в Defer
        // (UI-поток, вне колбэка) и кладёт ответ в кэш к следующему нажатию
        private struct PwdCacheEntry { public bool IsPwd; public int Tick; }
        private readonly Dictionary<IntPtr, PwdCacheEntry> _pwdCache = new Dictionary<IntPtr, PwdCacheEntry>();
        private const int PwdCacheTtlMs = 300; // жизнь ответа: дольше — фокус уже мог уйти в другое поле

        /// <summary>(старый текст, новый текст) — для всплывашки.</summary>
        public event Action<string, string> Converted;
        /// <summary>Информационное сообщение без пары "было/стало".</summary>
        public event Action<string> Info;
        /// <summary>Настройки применились (обновить трей и т.п.).</summary>
        public event Action SettingsApplied;
        /// <summary>v1.4.0: изменилось состояние для UI (последняя замена, словарь, исключения,
        /// раскладка). Вызывается на UI-потоке (через Defer).</summary>
        public event Action StateChanged;

        public Engine(Settings settings) : this(settings, true, true) { }

        /// <summary>installHooks == false (SelfTest/UITest): без WH_KEYBOARD_LL / WH_MOUSE_LL /
        /// SetWinEventHook и watchdog. manageAutostart == false: сброс настроек не трогает автозапуск.</summary>
        public Engine(Settings settings, bool installHooks, bool manageAutostart)
        {
            S = settings;
            _hooksInstalled = installHooks;
            _manageAutostart = manageAutostart;
            _kbProc = KeyboardProc;
            _mouseProc = MouseProc;
            _winProc = WinEventProcHandler;

            if (installHooks)
            {
                _kbHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _kbProc, IntPtr.Zero, 0);
                _mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
                _winHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero, _winProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
                UpdateForeground();
            }
            LoadLearned();
            if (!installHooks) return;

            // watchdog: раз в 60 с переустанавливаем LL-хуки — Windows молча снимает их,
            // если колбэк хоть раз сработал медленнее таймаута (типичная «внезапная смерть»)
            _hookWatchdog = new System.Windows.Forms.Timer { Interval = 10000 };
            _hookWatchdog.Tick += delegate
            {
                try
                {
                    bool wasDead = _kbHook == IntPtr.Zero;
                    ReinstallHooks();
                    if (wasDead) Log("hook REVIVED after death");
                    else if (++_wdTicks % 10 == 0) Log("watchdog: heartbeat ok"); // раз в 100 с, не спамим
                }
                catch (Exception) { }
            };
            _hookWatchdog.Start();
        }

        private void ReinstallHooks()
        {
            if (!_hooksInstalled) return; // изолированный SelfTest/UITest — без хуков
            if (_kbHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_kbHook);
            if (_mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_mouseHook);
            _kbHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _kbProc, IntPtr.Zero, 0);
            _mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
            if (_kbHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
                Log("hooks FAILED: kb=" + (_kbHook != IntPtr.Zero) + " mouse=" + (_mouseHook != IntPtr.Zero));
        }

        private string AcceptedPath
        {
            get { return System.IO.Path.Combine(_storageDir, "accepted.txt"); }
        }

        private void LoadLearned()
        {
            try
            {
                if (System.IO.File.Exists(LearnedPath))
                    foreach (string line in System.IO.File.ReadAllLines(LearnedPath))
                    {
                        string w = line.Trim().ToLowerInvariant();
                        if (w.Length > 0) _rejected.Add(w);
                    }
                if (System.IO.File.Exists(AcceptedPath))
                    foreach (string line in System.IO.File.ReadAllLines(AcceptedPath))
                    {
                        string w = line.Trim().ToLowerInvariant();
                        if (w.Length > 0) _accepted.Add(w);
                    }
            }
            catch (Exception) { }
        }

        private void RememberRejected(string typed)
        {
            try
            {
                if (_rejected.Count >= RejectedCap) return;
                string w = typed.Trim().ToLowerInvariant();
                if (w.Length == 0 || !_rejected.Add(w)) return;
                _accepted.Remove(w);
                System.IO.Directory.CreateDirectory(_storageDir);
                System.IO.File.AppendAllText(LearnedPath, w + Environment.NewLine);
            }
            catch (Exception) { }
        }

        /// <summary>Снять отказ: слово снова в строю (юзер force-flip'нул его осознанно).
        /// Перезапись learned.txt обязательна — иначе после рестарта отказ возвращался.</summary>
        private void RemoveRejected(string typed)
        {
            try
            {
                string w = (typed ?? "").Trim().ToLowerInvariant();
                if (w.Length == 0 || !_rejected.Remove(w)) return;
                if (System.IO.File.Exists(LearnedPath))
                {
                    var keep = new List<string>();
                    foreach (string line in System.IO.File.ReadAllLines(LearnedPath))
                    {
                        string t = line.Trim().ToLowerInvariant();
                        if (t.Length > 0 && t != w) keep.Add(t);
                    }
                    System.IO.File.WriteAllLines(LearnedPath, keep);
                }
            }
            catch (Exception) { }
        }

        private void RememberAccepted(string typed)
        {
            try
            {
                if (_accepted.Count >= RejectedCap) return;
                string w = typed.Trim().ToLowerInvariant();
                if (w.Length == 0 || !_accepted.Add(w)) return;
                _rejected.Remove(w);
                System.IO.Directory.CreateDirectory(_storageDir);
                System.IO.File.AppendAllText(AcceptedPath, w + Environment.NewLine);
            }
            catch (Exception) { }
        }

        private void RemoveAccepted(string typed)
        {
            try
            {
                if (!_accepted.Remove(typed)) return;
                var keep = new List<string>(_accepted);
                System.IO.Directory.CreateDirectory(_storageDir);
                System.IO.File.WriteAllLines(AcceptedPath, keep.ToArray());
            }
            catch (Exception) { }
        }

        public void Apply(Settings settings)
        {
            S = settings;
            // v1.4.1 (§25.1 п.2): выключение настройки немедленно сбрасывает сессионный лок
            if (settings != null && !settings.LockAutoAfterManualSwitch) _manualSession.Unlock();
            if (SettingsApplied != null) SettingsApplied();
        }

        public void Dispose()
        {
            // §24.4: отложенные записи (learned.txt и т.п.) дописываем немедленно —
            // и без Application.Run (SelfTest), и при быстром выходе
            FlushDeferred();
            if (_deferTimer != null) { _deferTimer.Stop(); _deferTimer.Dispose(); _deferTimer = null; }
            if (_hookWatchdog != null) { _hookWatchdog.Stop(); _hookWatchdog.Dispose(); _hookWatchdog = null; }
            StopSelTimer();
            if (_clipTimer != null) { _clipTimer.Stop(); _clipTimer.Dispose(); _clipTimer = null; }
            if (_kbHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_kbHook);
            if (_mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_mouseHook);
            if (_winHook != IntPtr.Zero) Native.UnhookWinEvent(_winHook);
            _kbHook = _mouseHook = _winHook = IntPtr.Zero;
        }

        // ------------------------------------------------------------------Foreground

        private void UpdateForeground()
        {
            IntPtr prevHwnd = _fgHwnd;
            // v1.4.1 (§25.1 п.6): последнее внешнее окно ДО обновления _lastExternalHwnd —
            // возврат в него из своего UI сессионный лок не снимает
            IntPtr prevExternalHwnd = _lastExternalHwnd;
            _fgHwnd = Native.GetForegroundWindow();

            // Окно сменилось, а WinEvent мог не дойти (доставка EVENT_SYSTEM_FOREGROUND
            // ненадёжна: события теряются, когда система занята или хук отключён по
            // таймауту). Детектим смену окна сами — это та же «новая сессия ввода»:
            // сбрасываем состояние, как в WinEventProcHandler (сессионный лок — по фазам §25).
            if (_expectedValid && _fgHwnd != IntPtr.Zero && prevHwnd != IntPtr.Zero && prevHwnd != _fgHwnd)
            {
                if (TestInjectMode)
                    Log("window-switch: " + _fgHwnd.ToInt64().ToString("X") + " (was " + prevHwnd.ToInt64().ToString("X") + ")");
                NoteForegroundChangeForSession(_fgHwnd, prevExternalHwnd, Environment.TickCount);
                _wordTainted = false;
                _spaceAtCaretTick = 0; // окно дедупа пробела не переносится в другое окно
                // §24.4 п.4: своё окно/трей и возврат фокуса в окно отката точку отката не сбрасывают
                if (!IsOwnOrTrayHwnd(_fgHwnd) && !(_undoPending && _fgHwnd == _undoHwnd))
                {
                    _undoPending = false;
                    _undoTailBroken = true;
                }
                _autoRejectEligible = false;
                _buf.Clear();
                _tapAlone = false;
                _anyKeySinceShift = true;
                _gapActive = false; _gapBuf.Clear();
                _expectedValid = false;
            }
            uint pid;
            uint tid = Native.GetWindowThreadProcessId(_fgHwnd, out pid);
            _fgHkl = tid != 0 ? Native.GetKeyboardLayout(tid) : Native.GetKeyboardLayout(0);
            _fgFocus = IntPtr.Zero;
            var gti = new Native.GUITHREADINFO();
            gti.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.GUITHREADINFO));
            if (tid != 0 && Native.GetGUIThreadInfo(tid, ref gti))
            {
                _fgFocus = gti.hwndFocus != IntPtr.Zero ? gti.hwndFocus : gti.hwndActive;
            }
            if (!_procCache.TryGetValue(pid, out _fgProc) || string.IsNullOrEmpty(_fgProc))
            {
                _fgProc = ProcessNameOf(pid);
                if (!string.IsNullOrEmpty(_fgProc)) _procCache[pid] = _fgProc;
            }
            // §24.4: последнее внешнее окно — только не своё, не трей и не пустое
            if (_fgHwnd != IntPtr.Zero && !string.IsNullOrEmpty(_fgProc) && !IsOwnOrTrayHwnd(_fgHwnd))
            {
                _lastExternalHwnd = _fgHwnd;
                _lastExternalProc = _fgProc;
            }

            // раскладка поменялась вне движка (Alt+Shift / Win+Space / тап Shift) —
            // юзер задал язык явно: запираем автодетект до новой сессии ввода.
            // Сверяем только в том же окне, где ожидали раскладку — иначе ложный лок.
            // И только после grace-окна: сразу после нашего PostMessage старый HKL
            // читается ещё мгновение — нельзя лочить, пока «догоняет».
            if (_expectedValid && _fgHwnd == _expectedHwnd && _fgHkl != _expectedHkl
                && S.LockAutoAfterManualSwitch
                && unchecked(Environment.TickCount - _expectGraceUntil) >= 0)
            {
                ArmManualLock();
                if (TestInjectMode)
                    Log("auto-lock: hkl=" + _fgHkl.ToInt64().ToString("X8") +
                        " expected=" + _expectedHkl.ToInt64().ToString("X8") +
                        " hwnd=" + _fgHwnd.ToInt64().ToString("X"));
            }
            _expectedHkl = _fgHkl;
            _expectedHwnd = _fgHwnd;
            _expectedValid = true;
        }

        /// <summary>Зафиксировать ожидаемую раскладку после собственной смены (чтобы не ложного лока).</summary>
        private void ExpectLayout(IntPtr hkl)
        {
            _expectedHkl = hkl;
            _expectedHwnd = _fgHwnd;
            _expectedValid = true;
            _expectGraceUntil = Environment.TickCount + 1200;
        }

        /// <summary>v1.4.0 (§24.4): окно своего процесса (настройки, окно трея) или системного
        /// трея/панели задач Windows. Результат кэшируется по hwnd (дёшево для LL-хуков).</summary>
        public bool IsOwnOrTrayHwnd(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            if (hwnd == UiFormHandle || hwnd == TrayPopupHandle) return true;
            if (hwnd == _ownCacheHwnd) return _ownCacheVal;
            bool own = false;
            try
            {
                uint wpid;
                Native.GetWindowThreadProcessId(hwnd, out wpid);
                if (wpid != 0 && wpid == OwnPid) own = true;
                else
                {
                    IntPtr root = Native.GetAncestor(hwnd, Native.GA_ROOT);
                    if (root == IntPtr.Zero) root = hwnd;
                    if (root == UiFormHandle || root == TrayPopupHandle) own = true;
                    else
                    {
                        var sb = new StringBuilder(128);
                        Native.GetClassName(root, sb, sb.Capacity);
                        string cls = sb.ToString();
                        own = cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" ||
                              cls == "NotifyIconOverflowWindow" || cls == "TopLevelWindowForOverflowXamlIsland";
                    }
                }
            }
            catch (Exception) { own = false; }
            _ownCacheHwnd = hwnd;
            _ownCacheVal = own;
            return own;
        }

        private static string ProcessNameOf(uint pid)
        {
            if (pid == 0) return "";
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return "";
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (Native.QueryFullProcessImageName(h, 0, sb, ref size))
                {
                    string path = sb.ToString();
                    int slash = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
                    return slash >= 0 ? path.Substring(slash + 1).ToLowerInvariant() : path.ToLowerInvariant();
                }
            }
            catch (Exception) { }
            finally { Native.CloseHandle(h); }
            return "";
        }

        private bool IsExcludedHere()
        {
            // собственное окно настроек: исключаем всё, кроме "песочницы"
            if (UiFormHandle != IntPtr.Zero && _fgHwnd == UiFormHandle)
                return _fgFocus != SandboxHandle || SandboxHandle == IntPtr.Zero;
            string excl = S.Exclusions;
            if (string.IsNullOrEmpty(excl) || string.IsNullOrEmpty(_fgProc)) return false;
            foreach (string part in excl.ToLowerInvariant().Split(new[] { ',', ';' }))
            {
                string p = part.Trim();
                if (p.Length == 0) continue;
                if (_fgProc == p) return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ManualSession (v1.4.1, §6.3, §25)

        /// <summary>Состояние сессионного лока (SelfTest читает и задаёт фазы напрямую).</summary>
        internal ManualSession ManualSessionState
        {
            get { return _manualSession; }
        }

        /// <summary>Взвести сессионный лок (все 6 точек ручного/явного переключения и коррекции).</summary>
        internal void ArmManualLock()
        {
            ArmManualLock(Environment.TickCount);
        }

        internal void ArmManualLock(int nowTick)
        {
            if (!S.LockAutoAfterManualSwitch) return;
            _manualSession.Arm(nowTick);
            _lastInputTick = nowTick; // часы ввода обновляются при взведении (§25.1 п.1)
        }

        /// <summary>Снять сессионный лок (Enter, внешний клик/окно, простой 40 с).</summary>
        internal void UnlockManualSession(string reason)
        {
            bool was = _manualSession.Locked;
            _manualSession.Unlock();
            if (was) Log("auto-unlock: " + reason);
        }

        /// <summary>Свой UI (настройки/трей/панель задач) вне песочницы окна настроек: ввод там
        /// не переводит сессию в Typing и Enter лок внешнего окна не снимает.</summary>
        internal bool IsInOwnUiOutsideSandbox()
        {
            return IsOwnOrTrayHwnd(_fgHwnd) &&
                   !(_fgHwnd == UiFormHandle && SandboxHandle != IntPtr.Zero && _fgFocus == SandboxHandle);
        }

        /// <summary>Реальный keydown: сначала проверка простоя 40 с, затем часы ввода. Модификаторы
        /// и диагностическая метка F8 (0x77) часы не трогают — безусловно, и при DevLog.</summary>
        internal void NoteRealKeyDownForSession(int vk, int nowTick)
        {
            int v = vk & 0xFF;
            if (v == 0x77 || IsModifierVk((uint)v)) return;
            if (_manualSession.Locked && unchecked(nowTick - _lastInputTick) >= ManualSession.SessionPauseMs)
                UnlockManualSession("session idle >=40s");
            _lastInputTick = nowTick;
            _manualSession.LastInputTick = nowTick;
        }

        /// <summary>Клавиша набора текста: буква, цифра, Numpad-оператор, разделитель/пробел, Backspace.
        /// Стрелки, навигация, Esc, Tab и F-клавиши набором не считаются.</summary>
        internal static bool IsSessionTypingKey(int vk, bool shift)
        {
            return IsLetterVk(vk) || IsDigitVk(vk) || IsNumpadOpVk(vk) || IsSeparatorVk(vk, shift) || vk == 0x08;
        }

        /// <summary>Переход Armed → Typing и обработка Enter вне TryConvertWord (gap, suppress-ветка,
        /// исключённое приложение): Shift+Enter → HasTyped; голый Enter при HasTyped снимает лок,
        /// только если enterUnlocksNow. В своём UI вне песочницы и с Ctrl/Alt/Win — ничего.</summary>
        internal void NoteSessionKey(int vk, bool shift, bool heldMods, bool enterUnlocksNow)
        {
            if (!_manualSession.Locked || heldMods || IsInOwnUiOutsideSandbox()) return;
            if (vk == 0x0D)
            {
                if (shift) _manualSession.HasTyped = true;
                else if (enterUnlocksNow && _manualSession.HasTyped) UnlockManualSession("enter submitted");
                return;
            }
            if (IsSessionTypingKey(vk, shift)) _manualSession.HasTyped = true;
        }

        /// <summary>Enter в обычном пути OnKeyDown. СТРОГИЙ ПОРЯДОК (§25.1 п.5): сначала FixOnEnter-проверка
        /// последнего слова (лок ещё активен и защищает его), и ТОЛЬКО ПОСЛЕ неё — Shift+Enter (HasTyped)
        /// или снятие лока голым Enter. convert — TryConvertWord(word, 0x0D, false, false).</summary>
        internal bool HandleEnterForSession(List<KeyRec> word, bool shift, bool heldMods, Func<List<KeyRec>, bool> convert)
        {
            bool converted = false;
            if (!shift && !heldMods && S.FixOnEnter && convert != null)
                converted = convert(word);
            NoteSessionKey(0x0D, shift, heldMods, true);
            return converted;
        }

        /// <summary>Клик мышью: свой UI лок сохраняет; внешний клик снимает его в фазе Typing или
        /// после окна пред-ввода (в Armed &lt; 5 с — сохраняет).</summary>
        internal void NoteMouseDownForSession(bool clickOwnUi, int nowTick)
        {
            if (clickOwnUi || !_manualSession.Locked) return;
            if (_manualSession.ShouldUnlockOnExternalFocus(nowTick)) UnlockManualSession("external click");
        }

        /// <summary>Смена переднего окна. prevExternalHwnd — последнее внешнее окно ДО обновления
        /// _lastExternalHwnd. Свой UI/трей и возврат в то же внешнее окно лок сохраняют; переход
        /// в другое внешнее окно снимает его в фазе Typing или после окна пред-ввода.</summary>
        internal void NoteForegroundChangeForSession(IntPtr newHwnd, IntPtr prevExternalHwnd, int nowTick)
        {
            if (!_manualSession.Locked) return;
            if (IsOwnOrTrayHwnd(newHwnd)) return;
            if (prevExternalHwnd != IntPtr.Zero && newHwnd == prevExternalHwnd) return;
            if (_manualSession.ShouldUnlockOnExternalFocus(nowTick)) UnlockManualSession("window switch");
        }

        /// <summary>Шаг 3 ворот TryConvertWord (§5): до UpdateForeground/IsExcludedHere/GetLayouts.
        /// manual — всегда пропуск; при активном локе блокирует ВСЕ слова сессии, пока простой
        /// не достиг 40 с (тогда снимает лок и пропускает).</summary>
        internal bool CheckManualSessionGate(bool manual, int nowTick)
        {
            if (manual) return true;
            if (!S.LockAutoAfterManualSwitch || !_manualSession.Locked) return true;
            if (unchecked(nowTick - _manualSession.LastInputTick) >= ManualSession.SessionPauseMs)
            {
                UnlockManualSession("session idle >=40s (gate)");
                return true;
            }
            Log("convert skip: locked (typed=" + (_manualSession.HasTyped ? 1 : 0) +
                " hkl=" + _fgHkl.ToInt64().ToString("X8") + " hwnd=" + _fgHwnd.ToInt64().ToString("X") + ")");
            return false;
        }

        /// <summary>SelfTest (installHooks == false): симуляция активного собственного окна (настройки)
        /// с непустым _fgProc и пустым последним внешним приложением. sandboxFocused — фокус в песочнице.</summary>
        public void SetOwnForegroundForTesting(string procName, bool sandboxFocused)
        {
            if (UiFormHandle == IntPtr.Zero) UiFormHandle = new IntPtr(0x7E57A001);
            if (SandboxHandle == IntPtr.Zero) SandboxHandle = new IntPtr(0x7E57A003);
            _fgHwnd = UiFormHandle;
            _fgFocus = sandboxFocused ? SandboxHandle : IntPtr.Zero;
            _fgProc = procName ?? "";
            _lastExternalProc = "";
            _lastExternalHwnd = IntPtr.Zero;
        }

        /// <summary>SelfTest (installHooks == false): симуляция активного внешнего окна hwnd процесса
        /// procName (кэш IsOwnOrTrayHwnd заполняется заранее — без вызовов Win32 по фиктивному hwnd).</summary>
        public void SetExternalForegroundForTesting(IntPtr hwnd, string procName)
        {
            _ownCacheHwnd = hwnd;
            _ownCacheVal = false;
            _fgHwnd = hwnd;
            _fgFocus = hwnd;
            _fgProc = procName ?? "";
        }

        /// <summary>SelfTest: исключено ли приложение переднего окна (ворота IsExcludedHere).</summary>
        internal bool IsExcludedHereForTesting()
        {
            return IsExcludedHere();
        }

        // ------------------------------------------------------------------PasswordGuard

        /// <summary>Фокус в парольном поле — авто-конвертации там ВОВСЕ нет (порт с мак:
        /// буквы в пароле невидимы, флип раскладки посреди ввода ломает пароль целиком).
        /// Синхронная часть вызывается ИЗ LL-хука: только кэш и стиль окна; UIA (Chromium
        /// и современные приложения стиль ES не выставляют) — медленный, уходит в Defer.</summary>
        private bool IsPasswordField()
        {
            // каретка важнее переднего окна: фокус может лежать глубже в окне
            IntPtr hwnd = _fgFocus != IntPtr.Zero ? _fgFocus : _fgHwnd;
            if (hwnd == IntPtr.Zero) return false;

            PwdCacheEntry e;
            if (_pwdCache.TryGetValue(hwnd, out e) &&
                unchecked(Environment.TickCount - e.Tick) < PwdCacheTtlMs)
                return e.IsPwd; // свежий ответ — хук только читает

            // протухшие записи выкидываем, чтобы словарь не рос бесконечно за сеанс;
            // перебор 64 мелких записей дешевле, чем утечка на каждый просмотренный hwnd
            if (_pwdCache.Count > 64)
            {
                int nowT = Environment.TickCount;
                List<IntPtr> dead = new List<IntPtr>();
                foreach (var kv in _pwdCache)
                    if (unchecked(nowT - kv.Value.Tick) >= PwdCacheTtlMs) dead.Add(kv.Key);
                foreach (IntPtr k in dead) _pwdCache.Remove(k);
            }

            // нативные EDIT-поля видны по стилю: GetWindowLong — одна syscall, в хуке допустимо
            if ((Native.GetWindowLongW(hwnd, -16 /*GWL_STYLE*/) & 0x20 /*ES_PASSWORD*/) != 0)
            {
                e.IsPwd = true; e.Tick = Environment.TickCount; _pwdCache[hwnd] = e;
                return true;
            }

            // «не пароль» (насколько видно без UIA) кэшируем сразу — повторные нажатия
            // не дёргают тяжёлую проверку; UIA-ответ (может, всё-таки пароль) попадёт
            // в кэш к следующему нажатию — текущее слово решится по-старому, зато
            // хук не тормозит и не рискует быть снятым системой
            e.IsPwd = false; e.Tick = Environment.TickCount; _pwdCache[hwnd] = e;
            Defer(delegate { UiaCheckPassword(hwnd); });
            return false;
        }

        /// <summary>UIA-опрос IsPasswordProperty: ДЕСЯТКИ мс — только с UI-потока и вне
        /// LL-колбэка (иначе молчаливая смерть хуков). В кэш кладём лишь положительный
        /// ответ: «не пароль» уже лежит, а ложный «не пароль» от UIA просто истечёт по TTL.</summary>
        private void UiaCheckPassword(IntPtr hwnd)
        {
            try
            {
                System.Windows.Automation.AutomationElement el =
                    System.Windows.Automation.AutomationElement.FromHandle(hwnd);
                if (el == null) return;
                object v = el.GetCurrentPropertyValue(
                    System.Windows.Automation.AutomationElement.IsPasswordProperty, true);
                if (v is bool && (bool)v)
                {
                    _pwdCache[hwnd] = new PwdCacheEntry { IsPwd = true, Tick = Environment.TickCount };
                    Log("password guard: UIA flagged hwnd=" + hwnd.ToInt64().ToString("X"));
                }
            }
            catch (Exception) { } // окно умерло / UIA-прокси нет — не беда, кэш уже «не пароль»
        }

        // ------------------------------------------------------------------ Hook

        private IntPtr KeyboardProc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                int msg = wParam.ToInt32();
                var k = (Native.KBDLLHOOKSTRUCT)System.Runtime.InteropServices.Marshal.PtrToStructure(
                    lParam, typeof(Native.KBDLLHOOKSTRUCT));
                bool injected = (k.flags & 0x10) != 0;
                // Три класса ввода:
                //  1) реальный пользовательский — обрабатываем всегда;
                //  2) в тест-режиме (OS_TEST_INJECT) инжектированный ИЗВНЕ — обрабатываем
                //     как настоящий (иначе тест не может гонять движок без человека);
                //  3) СОБСТВЕННАЯ инжекция движка (SendCombo/SendUnicode/...) — игнорируем
                //     даже в тест-режиме, иначе движок реагирует на себя: фантомные тапы
                //     от Shift в комбинациях, захват собственных клавиш gap-буфером.
                bool selfInject = TestInjectMode && TextConverter.SelfInjectDepth > 0;
                bool treatAsReal = !selfInject && (!injected || TestInjectMode);

                // F8 (VK_F8 = 0x77) — метка проблемы в журнале: юзер жмёт, когда что-то пошло не так
                // (лишние символы, кривая замена), в лог падает снимок состояния —
                // потом кейс ищется по строке USER MARK. Работает всегда, включая
                // suppress-окно; НЕ глотается — F8 продолжает работать в приложении.
                if (msg == Native.WM_KEYDOWN && (k.vkCode & 0xFF) == 0x77)
                {
                    _markCount++;
                    UpdateForeground();
                    string mBuf = _buf.Count > 0 ? LayoutService.Render(_fgHkl, _buf.Snapshot()) : "";
                    string mLastWord = _lastWord.Count > 0 ? LayoutService.Render(_fgHkl, _lastWord) : "";
                    Log("================ USER MARK #" + _markCount + " ================");
                    if (!S.DevLog)
                    {
                        FireInfo("Журнал отключён — включите «Режим разработчика»");
                        return Native.CallNextHookEx(_kbHook, code, wParam, lParam); // F8 — дальше в приложение
                    }
                    Log("mark: proc=" + (_fgProc ?? "?") +
                        " hwnd=" + _fgHwnd.ToInt64().ToString("X") +
                        " hkl=" + _fgHkl.ToInt64().ToString("X8") +
                        " buf='" + mBuf + "'" +
                        " lastWord='" + mLastWord + "' (" + unchecked(Environment.TickCount - _lastWordAt) / 1000.0 + "s ago)" +
                        " undo=" + (_undoPending
                            ? "pending (" + unchecked(Environment.TickCount - _undoTick) / 1000.0 + "s, '" + _undoText + "'" +
                              (_undoTailBroken ? ", tail broken" : "") + ")"
                            : "no") +
                        " locked=" + (_manualSession.Locked ? (_manualSession.HasTyped ? "typing" : "armed") : "no") +
                        " retroCand=" + (_prevSingle != null ? "'" + LayoutService.Render(_prevSingleHkl, _prevSingle) + "'" : "-") +
                        " suppress=" + (Environment.TickCount < _suppressUntil ? "yes" : "no") +
                        " mode=" + (TextConverter.InjectMode == 1 ? "msg" : "sendinput") +
                        " lastConvert=" + (_lastConvertInfo == "-"
                            ? "none"
                            : _lastConvertInfo + " (" + unchecked(Environment.TickCount - _lastConvertTick) / 1000.0 + "s ago)"));
                    FireInfo("Метка #" + _markCount + " записана в лог");
                }

                // дедуп двойных пробелов (SpaceDedupMs): пробел СРАЗУ ПОСЛЕ пробела (досланного
                // заменой или нажатого, между ними — ничего) в пределах окна глотается.
                // Любая другая клавиша снимает окно: пробел после запятой/цифры/буквы — законный
                // (раньше условие «пустой буфер» ело бы пробел в 'слово, дальше' — не ело только
                // потому, что глотание не работало вовсе). Инжекция движка сюда не попадает
                // (treatAsReal=false) — тик ставят сами места, где пробел уходит в текст
                if (msg == Native.WM_KEYDOWN && treatAsReal && !IsModifierVk(k.vkCode))
                {
                    // тик последнего РЕАЛЬНОГО нажатия: sel-флоу по нему детектит
                    // «юзер печатает во время конверта» (мак-паритет seq-гварда;
                    // ТОЛЬКО keyDown — keyUp триггера прибывает позже и ложно рвал бы)
                    _lastRealKeyDownTick = Environment.TickCount;
                    int dv = (int)(k.vkCode & 0xFF);
                    if (dv == 0x20 && !HeldCmdMods(k) && !S.Paused && S.SpaceDedupMs > 0 && _buf.Count == 0 &&
                        _spaceAtCaretTick != 0 &&
                        unchecked(Environment.TickCount - _spaceAtCaretTick) < S.SpaceDedupMs)
                    {
                        Log("space: dedup swallowed");
                        return SwallowKey;
                    }
                    // не пробел (F8-метка текст не трогает) — перед кареткой больше не наш пробел;
                    // хоткей отката/переворота, вернув 'слово␣', поставит тик сам
                    if (dv != 0x20 && dv != 0x77) _spaceAtCaretTick = 0;
                }

                // guard отката: считаем ЛЮБЫЕ реальные нажатия — даже в suppress-окне
                // после автозамены (иначе Break после быстрой печати портит текст).
                // Исключения: модификаторы (они не «набор»), сам хоткей отката,
                // хоткей «исправить слово» и мгновенный Ctrl+Z при ожидающемся откате
                // (иначе системное Undo никогда не распознаётся). Без исключения
                // хоткея Ctrl+Space его собственное нажатие засчитывалось как
                // «набор после слова», и точный путь (каретка сразу после слова)
                // никогда не срабатывал — всегда шло выделение слева.
                bool isCtrlZ = (k.vkCode & 0xFF) == 0x5A &&
                               (Native.GetAsyncKeyState(0x11) & 0x8000) != 0 &&
                               (Native.GetAsyncKeyState(0x10) & 0x8000) == 0 &&
                               (k.flags & Native.LLKHF_ALTDOWN) == 0;
                if (msg == Native.WM_KEYDOWN && treatAsReal && !IsModifierVk(k.vkCode) && !IsUndoHotkey(k) &&
                    !IsFixWordHotkey(k) && !(_undoPending && isCtrlZ))
                    _keysSinceUndoPoint++;

                // v1.4.1 (§25.1 п.3): сессионный лок живёт, пока простой меньше 40 с: сначала
                // проверка простоя (>= 40 с — снять лок), затем часы ввода. F8 (0x77) исключена
                // безусловно (и при DevLog) — метка в журнале не продлевает сессию
                if (msg == Native.WM_KEYDOWN && treatAsReal && !IsModifierVk(k.vkCode))
                    NoteRealKeyDownForSession((int)(k.vkCode & 0xFF), Environment.TickCount);

                if (treatAsReal)
                {
                    int rvk = (int)(k.vkCode & 0xFF);
                    if (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN)
                    {
                        if (rvk == 0xA2) _physLCtrlDown = true;
                        else if (rvk == 0xA3) _physRCtrlDown = true;
                        // Z считаем удержанной до её физического отпускания: повтор Ctrl+Z
                        // (в т.ч. после нашей инжекции) — автоповтор, а не новый Undo
                        bool zRepeat = rvk == 0x5A && _physZDown;
                        if (rvk == 0x5A) _physZDown = true;
                        _isAutoRepeat = (!IsModifierVk(k.vkCode) && rvk == _lastDownVk) || zRepeat;
                        _lastDownVk = rvk;
                    }
                    else if (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP)
                    {
                        if (rvk == 0xA2) _physLCtrlDown = false;
                        else if (rvk == 0xA3) _physRCtrlDown = false;
                        else if (rvk == 0x5A) _physZDown = false;
                        if (rvk == _lastDownVk) _lastDownVk = 0;
                        _isAutoRepeat = false;
                    }
                }

                if (Environment.TickCount >= _suppressUntil)
                {
                    if (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN)
                    {
                        if (treatAsReal && !OnKeyDown(k)) return SwallowKey; // проглотить (см. SwallowKey)
                    }
                    else if (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP)
                    {
                        if (treatAsReal && !OnKeyUp(k)) return SwallowKey; // проглотить (Caps Lock и т.п.)
                    }
                }
                else if (treatAsReal && (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN))
                {
                    int svk = (int)(k.vkCode & 0xFF);
                    bool sctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                    // v1.4.1 (§25.1 п.3, п.5): быстрый ввод в suppress-окне (после отката/замены) тоже
                    // переводит сессию в Typing; голый Enter снимает лок сразу (TryConvertWord тут не вызывается)
                    if (!IsModifierVk(k.vkCode))
                        NoteSessionKey(svk, (Native.GetAsyncKeyState(0x10) & 0x8000) != 0, HeldCmdMods(k), true);
                    // P1-6: Break или Ctrl+Z внутри suppress-окна не должны блокироваться, иначе юзер не может мгновенно откатить
                    if (!IsModifierVk(k.vkCode) && (svk == S.HotUndoVk || (sctrl && svk == 0x5A) || IsUndoHotkey(k)))
                    {
                        _suppressUntil = 0;
                        if (!OnKeyDown(k)) return SwallowKey;
                    }
                    else if (!IsModifierVk(k.vkCode) && TrySwallowGapKey(svk,
                             (Native.GetAsyncKeyState(0x10) & 0x8000) != 0,
                             (Native.GetAsyncKeyState(0x14) & 0x0001) != 0,
                             HeldCmdMods(k)))
                    {
                        return SwallowKey;
                    }
                    else if (!IsModifierVk(k.vkCode) && IsLetterVk(svk))
                    {
                        // suppress-окно: конвертация запрещена, но БУФЕР синхронизируем —
                        // иначе следующая конвертация сотрёт меньше, чем юзер успел набрать тут
                        if (HeldCmdMods(k))
                        {
                            _buf.Clear();
                            _lastWordSepVk = 0;
                            _prevSingle = null; _boundaryClean = false;
                            _autoRejectEligible = false;
                            if (_undoPending) _undoTailBroken = true;
                        }
                        else
                        {
                            bool sh = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                            bool cp = (Native.GetAsyncKeyState(0x14) & 0x0001) != 0;
                            _autoRejectEligible = false;
                            if ((sh && svk == 0xBD) || (svk == 0xBD && _buf.Count == 0)) // '_' или ведущий '-' (-rf, --help)
                            {
                                _buf.Clear();
                                _wordTainted = true;
                                _lastWordSepVk = 0;
                                _prevSingle = null; _boundaryClean = false;
                                if (_undoPending && !_undoTailBroken)
                                {
                                    if (_undoTail.Count < 16) _undoTail.Add(new KeyRec(svk, sh, cp));
                                    else _undoTailBroken = true;
                                }
                            }
                            else
                            {
                                var recS = new KeyRec(svk, sh, cp);
                                if (_buf.Count == 0) { _wordStartClean = _boundaryClean && !_wordTainted; _bufStartHkl = _fgHkl; }
                                _buf.Push(recS);
                                if (_buf.Overflowed) { _wordTainted = true; _prevSingle = null; }
                                if (_undoPending && !_undoTailBroken)
                                {
                                    if (_undoTail.Count < 16) _undoTail.Add(recS);
                                    else _undoTailBroken = true;
                                }
                            }
                        }
                    }
                    else if (!IsModifierVk(k.vkCode) && IsDigitVk(svk) && (Native.GetAsyncKeyState(0x10) & 0x8000) == 0)
                    {
                        bool cp = (Native.GetAsyncKeyState(0x14) & 0x0001) != 0;
                        _buf.Clear();
                        if (!HeldCmdMods(k)) { _wordTainted = true; _autoRejectEligible = false; }
                        _lastWordSepVk = 0;
                        _prevSingle = null; _boundaryClean = false;
                        if (!HeldCmdMods(k) && _undoPending && !_undoTailBroken)
                        {
                            if (_undoTail.Count < 16) _undoTail.Add(new KeyRec(svk, false, cp));
                            else _undoTailBroken = true;
                        }
                    }
                    else if (!IsModifierVk(k.vkCode) &&
                             IsSeparatorVk(svk, (Native.GetAsyncKeyState(0x10) & 0x8000) != 0))
                    {
                        bool sh = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                        bool cp = (Native.GetAsyncKeyState(0x14) & 0x0001) != 0;
                        if (_buf.Count > 0)
                        {
                            _lastWord = _buf.Snapshot();
                            _lastWordAt = Environment.TickCount;
                            _lastWordHwnd = IntPtr.Zero;
                        }
                        _lastWordSepVk = 0;
                        _autoRejectEligible = false;
                        if (!HeldCmdMods(k) && _undoPending && !_undoTailBroken)
                        {
                            if (_undoTail.Count < 16) _undoTail.Add(new KeyRec(svk, sh, cp));
                            else _undoTailBroken = true;
                        }
                        if (svk == 0x20 && !HeldCmdMods(k)) _spaceAtCaretTick = Environment.TickCount;
                        _prevSingle = null;
                        bool plainSp = svk == 0x20 && !sh && !HeldCmdMods(k);
                        if (plainSp) _wordTainted = false;
                        _boundaryClean = plainSp;
                        _buf.Clear();
                    }
                    else if (svk == 0x08) // Backspace: даём OnKeyDown единую обработку редактирования и хвоста
                    {
                        if (_undoPending && _undoFromAuto && _autoRejectEligible)
                        {
                            if (!OnKeyDown(k)) return SwallowKey;
                        }
                        else if (HeldCmdMods(k))
                        {
                            _buf.Clear();
                            _lastWordSepVk = 0;
                            _prevSingle = null; _boundaryClean = false;
                            _autoRejectEligible = false;
                            if (_undoPending) _undoTailBroken = true;
                        }
                        else
                        {
                            if (_buf.Count == 0) { _lastWordSepVk = 0; _prevSingle = null; _boundaryClean = false; }
                            _buf.Pop();
                            if (_undoPending && !_undoTailBroken)
                            {
                                if (_undoTail.Count > 0) _undoTail.RemoveAt(_undoTail.Count - 1);
                                else _undoTailBroken = true;
                            }
                        }
                    }
                    else if (svk == 0x0D) // Enter (P1-6: очищаем буфер, чтобы слова не склеивались между сообщениями)
                    {
                        _buf.Clear();
                        _lastWordSepVk = 0;
                        _prevSingle = null; _boundaryClean = true; _wordTainted = false;
                        _autoRejectEligible = false;
                        if (_undoPending) _undoTailBroken = true;
                    }
                    else if (svk == 0x09 || svk == 0x1B || (svk >= 0x21 && svk <= 0x28) || svk == 0x2D || svk == 0x2E || (svk >= 0x70 && svk <= 0x87))
                    {
                        // P1-6: Tab / Esc / стрелки / Home / End / Del внутри suppress тоже обязаны чистить буфер
                        _buf.Clear();
                        _lastWordSepVk = 0;
                        _wordTainted = false;
                        _prevSingle = null; _boundaryClean = false;
                        _autoRejectEligible = false;
                        if (_undoPending) _undoTailBroken = true;
                    }
                }
            }
            return Native.CallNextHookEx(_kbHook, code, wParam, lParam);
        }

        private void FlushGap()
        {
            if (_gapBuf.Count == 0) return;
            // режим и окно фокуса обязаны выставляться в точке инжекции — иначе
            // тут остаются значения с прошлой замены (чужое окно / SendInput)
            TextConverter.InjectMode = S.InputMode;
            TextConverter.FocusHwnd = _fgFocus != IntPtr.Zero ? _fgFocus : _fgHwnd;
            TextConverter.ReleaseModifiers();
            string s = LayoutService.Render(_gapHkl, _gapBuf);
            TextConverter.SendUnicode(s);
            Log("gap: flushed " + _gapBuf.Count + " keys as '" + s + "'");
            // досланные буквы — часть текущего слова и хвоста отката: без этого следующая
            // конвертация/откат стирали на столько символов меньше
            foreach (KeyRec rec in _gapBuf)
            {
                if (_buf.Count == 0) { _wordStartClean = _boundaryClean; _bufStartHkl = _gapHkl; }
                _buf.Push(rec);
                if (_undoPending && !_undoTailBroken)
                {
                    if (_undoTail.Count < 16) _undoTail.Add(rec);
                    else _undoTailBroken = true;
                }
            }
            _spaceAtCaretTick = 0;
            _gapBuf.Clear();
        }

        /// <summary>Обработать клавишу в окне лага раскладки. true — клавиша проглочена
        /// в gap-буфер; false — gap не активен, уже закрыт или эта клавиша должна пройти дальше.</summary>
        private bool TrySwallowGapKey(int vk, bool shift, bool caps, bool heldMods)
        {
            if (!_gapActive) return false;
            UpdateForeground();
            if (!_gapActive) return false;
            if (_fgHkl == _gapHkl || unchecked(Environment.TickCount - _gapDeadline) >= 0)
            {
                FlushGap();
                _gapActive = false;
                return false;
            }
            if (IsLetterVk(vk) && !(shift && vk == 0xBD))
            {
                // Ctrl/Alt/Win+буква в лаге смены раскладки — команда: в отложенные буквы не пишем
                if (heldMods)
                {
                    FlushGap();
                    _gapActive = false;
                    return false;
                }
                _gapBuf.Add(new KeyRec(vk, shift, caps));
                // v1.4.1 (§25.1 п.3): буква, проглоченная в gap, — тоже набор (Armed → Typing)
                NoteSessionKey(vk, shift, heldMods, false);
                return true;
            }
            if (vk == 0x08)
            {
                if (_gapBuf.Count == 0)
                {
                    _gapActive = false;
                    return false;
                }
                _gapBuf.RemoveAt(_gapBuf.Count - 1);
                NoteSessionKey(vk, shift, heldMods, false);
                return true;
            }
            FlushGap();
            _gapActive = false;
            return false;
        }

        /// <summary>Досыл gap-буфера по дедлайну, не дожидаясь следующей клавиши: буквы
        /// в просвете теперь реально глотаются (SwallowKey) — без таймера последняя из них
        /// висела бы невидимой до следующего нажатия.</summary>
        private void ArmGapFlushTimer()
        {
            int gen = ++_gapGen;
            int flushDelay = Math.Max(50, unchecked(_gapDeadline - Environment.TickCount) + 50);
            var t = new System.Windows.Forms.Timer { Interval = flushDelay };
            t.Tick += delegate
            {
                t.Stop();
                t.Dispose();
                if (gen != _gapGen || !_gapActive) return; // новый тап / окно сменилось / уже досланы
                UpdateForeground();
                if (!_gapActive) return;
                FlushGap();
                _gapActive = false;
            };
            t.Start();
        }

        /// <summary>Модификатор ли это (не считаем модификаторы «набором после слова»).</summary>
        private static bool IsModifierVk(uint vkRaw)
        {
            int vk = (int)(vkRaw & 0xFF);
            return vk == 0x10 || vk == 0x11 || vk == 0x12 || vk == 0x5B || vk == 0x5C ||
                   (vk >= 0xA0 && vk <= 0xA5);
        }

        /// <summary>Цифровая клавиша верхнего ряда 0..9 или Numpad 0..9.</summary>
        public static bool IsDigitVk(int vk)
        {
            return (vk >= 0x30 && vk <= 0x39) || (vk >= 0x60 && vk <= 0x69);
        }

        public static bool IsNumpadOpVk(int vk)
        {
            return vk >= 0x6A && vk <= 0x6F; // *, +, Sep, -, ., /
        }

        /// <summary>Разделитель конца слова: пробел, '=', '/', '\' и Shift+цифра ('!', '?', '"', ';', ':').
        /// Голые цифры 0..9 НЕ считаются разделителями конца слова, чтобы не ломать 'snow7', 'gpt4', 'v2'.</summary>
        public static bool IsSeparatorVk(int vk, bool shift)
        {
            if (IsDigitVk(vk)) return shift;
            return vk == 0x20 || vk == 0xBB || vk == 0xBF || vk == 0xDC;
        }

        /// <summary>Зажаты Ctrl/Alt/Win — сочетание-команда, текст оно не вставляет
        /// (Shift сюда не входит: Shift+знак — это текст).</summary>
        private static bool HeldCmdMods(Native.KBDLLHOOKSTRUCT k)
        {
            return (Native.GetAsyncKeyState(0x11) & 0x8000) != 0 ||
                   (k.flags & Native.LLKHF_ALTDOWN) != 0 || (Native.GetAsyncKeyState(0x12) & 0x8000) != 0 ||
                   (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
        }

        /// <summary>Это нажатие — хоткей отката? (сам Break не должен ломить счётчик)</summary>
        private bool IsUndoHotkey(Native.KBDLLHOOKSTRUCT k)
        {
            int vk = (int)(k.vkCode & 0xFF);
            if (S.HotUndoVk == 0 || vk != S.HotUndoVk) return false;
            bool shift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool alt = (k.flags & Native.LLKHF_ALTDOWN) != 0 || (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool win = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
            return MatchHot(vk, ctrl, shift, alt, win, S.HotUndoVk, S.HotUndoMods);
        }

        /// <summary>Это нажатие — хоткей «исправить последнее слово»? (само нажатие
        /// не должно засчитываться как набор после слова)</summary>
        private bool IsFixWordHotkey(Native.KBDLLHOOKSTRUCT k)
        {
            int vk = (int)(k.vkCode & 0xFF);
            if (S.HotFixWordVk == 0 || vk != S.HotFixWordVk) return false;
            bool shift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool alt = (k.flags & Native.LLKHF_ALTDOWN) != 0 || (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool win = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
            return MatchHot(vk, ctrl, shift, alt, win, S.HotFixWordVk, S.HotFixWordMods);
        }

        // OnKeyDown возвращает true — пропустить клавишу дальше, false — проглотить.

        private bool OnKeyDown(Native.KBDLLHOOKSTRUCT k)
        {
            UpdateForeground();
            int vk = (int)(k.vkCode & 0xFF);

            bool shift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool alt = (k.flags & Native.LLKHF_ALTDOWN) != 0 || (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool win = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
            bool caps = (Native.GetAsyncKeyState(0x14) & 0x0001) != 0;
            bool heldMods = ctrl || alt || win;

            if (vk == 0xA0 || vk == 0xA1) // левый / правый Shift
            {
                int now = Environment.TickCount;
                // двойной Shift работает только если тап-переключение НЕ висит на самих
                // Shift'ах: иначе второй тап съедался двойным срабатыванием (тап -> ENG,
                // double-shift -> обратно RU) и «правый шифт не отрабатывал как надо»
                bool shiftIsTapKey = (S.HotRuMods == 0 && (S.HotRuVk == 0xA0 || S.HotRuVk == 0xA1)) ||
                                     (S.HotEnMods == 0 && (S.HotEnVk == 0xA0 || S.HotEnVk == 0xA1));
                if (!_anyKeySinceShift && !shiftIsTapKey && unchecked(now - _lastShiftDown) >= 0 &&
                    unchecked(now - _lastShiftDown) < 400 && S.DoubleShiftSwitch)
                {
                    _lastShiftDown = 0;
                    _anyKeySinceShift = true;
                    _tapAlone = false;
                    SwitchToOtherLayout();
                    _noFlipUntil = Environment.TickCount + 450;
                    return true;
                }
                _lastShiftDown = now;
                _anyKeySinceShift = false;
                if ((S.HotRuMods == 0 && S.HotRuVk == vk) || (S.HotEnMods == 0 && S.HotEnVk == vk))
                {
                    // дребезг/авторепит: тап быстрее 200 мс после предыдущего тапа
                    // не армится (двойное переключение «туда-обратно» рвёт слово посреди
                    // набора: 'bиижрет' из боя 17:00)
                    if (_lastTapDoneTick != 0 && unchecked(now - _lastTapDoneTick) < 200)
                    {
                        Log("tap debounce: too soon after previous tap");
                    }
                    else
                    {
                        _tapVk = vk;
                        _tapTarget = S.HotRuVk == vk ? 0 : 1;
                        _tapDownTick = now;
                        _tapAlone = true;
                    }
                }
                return true;
            }

            _anyKeySinceShift = true;
            _tapAlone = false;

            if (vk == 0x11 || vk == 0x12 || vk == 0x5B || vk == 0x5C || vk == 0xA2 || vk == 0xA4)
            {
                _buf.Clear();
                // дальше — сочетание (Ctrl+V/Ctrl+Z...): текст перед кареткой неизвестен
                _prevSingle = null; _boundaryClean = false;
                return true;
            }

            // пауза автоперевода — глобальный тумблер, работает в любом окне (авторепит игнорируем)
            if (!_isAutoRepeat && S.HotAutoToggleVk != 0 && MatchHot(vk, ctrl, shift, alt, win, S.HotAutoToggleVk, S.HotAutoToggleMods))
            {
                ToggleAuto();
                return false;
            }

            // ---- ручные действия: работают всегда (и в паузе, и в исключённых приложениях)

            // отмена последней автозамены (Break по умолчанию)
            if (!_isAutoRepeat && S.HotUndoVk != 0 && MatchHot(vk, ctrl, shift, alt, win, S.HotUndoVk, S.HotUndoMods))
            {
                _prevSingle = null; // ручная правка текста — ретро-кандидат недостоверен
                string undoBlock = UndoBlockReason();
                if (undoBlock == null)
                {
                    Log("hotkey: undo");
                    _noFlipUntil = Environment.TickCount + 5000; // откат = «не так» — движок молчит 5 с
                    UndoLastConversion();
                }
                else
                {
                    Log("hotkey: undo -> " + undoBlock + ", force flip");
                    if (!ForceFlipLastWord())
                        FireInfo(_undoPending ? UndoBlockMessage(undoBlock)
                                              : "Курсор не сразу после слова — выдели его и нажми Shift+Break");
                }
                return false;
            }
            if (!_isAutoRepeat && S.HotFixWordVk != 0 && MatchHot(vk, ctrl, shift, alt, win, S.HotFixWordVk, S.HotFixWordMods))
            {
                Log("hotkey: fix-last-word");
                _prevSingle = null;
                DoFixLastWord();
                return false;
            }
            if (!_isAutoRepeat && S.HotFixSelVk != 0 && MatchHot(vk, ctrl, shift, alt, win, S.HotFixSelVk, S.HotFixSelMods))
            {
                Log("hotkey: fix-selection");
                _prevSingle = null; _boundaryClean = false;
                BeginFixSelection();
                return false;
            }
            // клавиши раскладок: сочетания с модификаторами — срабатывают по нажатию
            if (!_isAutoRepeat && S.HotRuMods != 0 && S.HotRuVk != 0 && MatchHot(vk, ctrl, shift, alt, win, S.HotRuVk, S.HotRuMods))
            {
                Log("hotkey: layout RU (combo)");
                SwitchToLanguage(0);
                return false;
            }
            if (!_isAutoRepeat && S.HotEnMods != 0 && S.HotEnVk != 0 && MatchHot(vk, ctrl, shift, alt, win, S.HotEnVk, S.HotEnMods))
            {
                Log("hotkey: layout EN (combo)");
                SwitchToLanguage(1);
                return false;
            }
            // клавиши раскладок: тап-режим (Caps Lock, Scroll Lock, Insert, F-клавиши).
            // с зажатыми Ctrl/Alt/Win пропускаем — это уже чужое сочетание
            if (!_isAutoRepeat && ((S.HotRuMods == 0 && S.HotRuVk != 0 && vk == S.HotRuVk) ||
                (S.HotEnMods == 0 && S.HotEnVk != 0 && vk == S.HotEnVk)))
            {
                if (heldMods) return true;
                _tapVk = vk;
                _tapTarget = (S.HotRuMods == 0 && vk == S.HotRuVk) ? 0 : 1;
                _tapDownTick = Environment.TickCount;
                _tapAlone = true;
                Log("tap armed: vk=" + vk + " lang=" + _tapTarget);
                return !IsSwallowableTap(vk); // не-модификаторы глотаем, чтобы не делали своего
            }

            // ---- компенсация лага смены раскладки: буквы, набранные в просвете
            // до применения смены, перехватываем и доставим уже в целевой раскладке
            if (TrySwallowGapKey(vk, shift, caps, heldMods))
                return false; // глотаем: доставим после применения раскладки

            // ---- дальше — только авто-логика; в исключённых приложениях глушим.
            //      v1.4.1 (§25.1 п.3): набор и Enter во внешнем исключённом приложении (терминал)
            //      всё равно ведут сессионный лок (HasTyped / снятие голым Enter); в своём UI вне
            //      песочницы NoteSessionKey ничего не делает
            if (IsExcludedHere())
            {
                NoteSessionKey(vk, shift, heldMods, true);
                _buf.Clear();
                return true;
            }

            // v1.4.1: обычные клавиши набора переводят сессию в Typing; Enter — строго после
            // TryConvertWord (ниже, HandleEnterForSession)
            if (vk != 0x0D) NoteSessionKey(vk, shift, heldMods, false);

            // ---- v1.4.0 (§24.2): мгновенный Ctrl+Z сразу после автозамены (без промежуточного ввода)
            //      — полный откат движком: текст + исходная раскладка + слово в rejected (Запрет №7);
            //      физический Z глотаем, удержанный Ctrl восстанавливаем. Иначе Ctrl+Z уходит в приложение.
            if (vk == 0x5A && ctrl && !shift && !alt && !win)
            {
                if (!_isAutoRepeat && _undoPending && _undoFromAuto && _autoRejectEligible && !_undoTailBroken &&
                    _keysSinceUndoPoint == 0 && unchecked(Environment.TickCount - _undoTick) < 8000 &&
                    UndoBlockReason() == null)
                {
                    Log("auto-reject via Ctrl+Z: full undo '" + _undoText + "'");
                    UndoLastConversion(false, true);
                    return false;
                }
                _autoRejectEligible = false;
                _buf.Clear();
                _lastWordSepVk = 0;
                _prevSingle = null; _boundaryClean = false;
                if (_undoPending) _undoTailBroken = true;
                return true;
            }

            if (IsLetterVk(vk))
            {
                // Ctrl/Alt/Win+буква — сочетание-команда, а не текст (Ctrl+A/V/C/X/T/W):
                // после него текст у каретки ненадёжен — буфер под ноль и ломаем откат.
                if (heldMods)
                {
                    _buf.Clear();
                    _lastWordSepVk = 0;
                    _prevSingle = null; _boundaryClean = false;
                    _autoRejectEligible = false;
                    if (_undoPending) { _undoPending = false; _undoTailBroken = true; }
                    return true;
                }
                _autoRejectEligible = false;
                // Shift + '-' = '_' (snake_case) или ведущий '-' (-rf, --help): помечаем токен кодом
                if ((shift && vk == 0xBD) || (vk == 0xBD && _buf.Count == 0))
                {
                    _buf.Clear();
                    _wordTainted = true;
                    _lastWordSepVk = 0;
                    _prevSingle = null; _boundaryClean = false;
                    if (_undoPending && !_undoTailBroken)
                    {
                        if (_undoTail.Count < 16) _undoTail.Add(new KeyRec(vk, shift, caps));
                        else _undoTailBroken = true;
                    }
                    return true;
                }
                KeyRec rec = new KeyRec(vk, shift, caps);
                if (_buf.Count == 0) { _wordStartClean = _boundaryClean && !_wordTainted; _bufStartHkl = _fgHkl; }
                _buf.Push(rec);
                if (_buf.Overflowed) { _wordTainted = true; _prevSingle = null; }

                // хвост отката: запоминаем, что юзер напечатал после замены
                if (_undoPending && !_undoTailBroken && !ctrl && !alt && !win)
                {
                    if (_undoTail.Count < 16) _undoTail.Add(rec);
                    else _undoTailBroken = true;
                }
                return true;
            }

            // Голые цифры 0..9 + Numpad 0..9 и Numpad-операторы (* + - . /):
            // НЕ конвертируем предшествующий кусок слова ('snow7', 'gpt4', 'v2'), помечаем токен смешанным
            if (IsDigitVk(vk) && (!shift || (vk >= 0x60 && vk <= 0x69)))
            {
                if (heldMods)
                {
                    _buf.Clear();
                    _lastWordSepVk = 0;
                    _prevSingle = null; _boundaryClean = false;
                    _autoRejectEligible = false;
                    if (_undoPending) _undoTailBroken = true;
                    return true;
                }
                _buf.Clear();
                _wordTainted = true;
                _autoRejectEligible = false;
                _lastWordSepVk = 0;
                _prevSingle = null; _boundaryClean = false;
                if (_undoPending && !_undoTailBroken)
                {
                    if (_undoTail.Count < 16) _undoTail.Add(new KeyRec(vk, false, caps));
                    else _undoTailBroken = true;
                }
                return true;
            }

            if (IsNumpadOpVk(vk))
            {
                _buf.Clear();
                _wordTainted = true;
                _autoRejectEligible = false;
                _lastWordSepVk = 0;
                _prevSingle = null; _boundaryClean = false;
                if (_undoPending) _undoTailBroken = true;
                return true;
            }

            if (vk == 0x08) // Backspace: обычное редактирование текста (Запрет №7 — не отмена конвертации)
            {
                if (ctrl || alt || win) // Ctrl+Backspace = удалить слово (обычное редактирование, Запрет №7)
                {
                    _autoRejectEligible = false;
                    _buf.Clear();
                    _lastWordSepVk = 0;
                    _prevSingle = null; _boundaryClean = false;
                    if (_undoPending) { _undoPending = false; _undoTailBroken = true; }
                    return true;
                }
                if (_buf.Count == 0) { _lastWordSepVk = 0; _prevSingle = null; _boundaryClean = false; }
                _buf.Pop();
                if (_undoPending)
                {
                    _autoRejectEligible = false;
                    if (!_undoTailBroken && _undoTail.Count > 0)
                    {
                        _undoTail.RemoveAt(_undoTail.Count - 1);
                    }
                    else
                    {
                        _undoTailBroken = true;
                    }
                }
                return true;
            }

            if (vk == 0x0D) // Enter — проверка последнего слова перед отправкой (фича Punto)
            {
                // ТОЛЬКО голый Enter: Shift/Ctrl/Alt+Enter (перенос строки, команды) не трогаем
                bool modified = ctrl || alt || win || shift;
                bool converted = false;
                List<KeyRec> word = _buf.Snapshot();
                if (word.Count > 0 && !modified)
                {
                    _lastWord = word;          // слово запомнится и без проверки (для Ctrl+Space)
                    _lastWordAt = Environment.TickCount;
                    _lastWordHwnd = _fgHwnd;
                }
                _lastWordSepVk = 0;
                // v1.4.1 (§25.1 п.5): FixOnEnter-проверка последнего слова идёт ПЕРВОЙ (лок ещё
                // активен и защищает его), снятие лока голым Enter — только ПОСЛЕ неё
                converted = HandleEnterForSession(word, shift, ctrl || alt || win,
                    delegate(List<KeyRec> enterWord) { return TryConvertWord(enterWord, 0x0D, false, false); });
                _prevSingle = null; _boundaryClean = true; _wordTainted = false;
                _undoTailBroken = true;
                _autoRejectEligible = false;
                _buf.Clear();
                return !converted; // проглотить Enter, если конвертнули (перешлём свой)
            }

            if (vk == 0x09 || vk == 0x1B) // Tab / Esc
            {
                _buf.Clear(); _lastWordSepVk = 0; _wordTainted = false;
                _prevSingle = null; _boundaryClean = false; // что перед кареткой — неизвестно
                _autoRejectEligible = false;
                if (_undoPending) _undoTailBroken = true;
                return true;
            }

            // настоящие разделители — пробел, '=', '/', '\' и Shift+цифра ('!', '?', '"', ';', ':').
            if (IsSeparatorVk(vk, shift))
            {
                bool cmdMods = ctrl || alt || win;
                bool modified = cmdMods || shift;
                bool converted = false;
                int bufWas = _buf.Count;

                // Префиксы команд/упоминаний/путей при пустом буфере ('/plan', '@nick', '#tag', '$var')
                bool isSlashPrefix = (vk == 0xBF && !shift && _buf.Count == 0);
                // Открывающая скобка/кавычка при пустом буфере ('(', '[', '"', '«'): граница слова остаётся
                // чистой — работают '(да)', '(не надо)' и ретро-флип '(а ты)' (v1.3.1)
                bool isOpeningMark = false;
                if (!cmdMods && shift && _buf.Count == 0)
                {
                    List<KeyRec> markKeys = new List<KeyRec>();
                    markKeys.Add(new KeyRec(vk, shift, false));
                    string markCh = LayoutService.Render(_fgHkl, markKeys);
                    isOpeningMark = markCh == "(" || markCh == "[" || markCh == "\"" || markCh == "«";
                }
                bool isMentionPrefix = !isOpeningMark && (shift && _buf.Count == 0 && (vk == 0x32 || vk == 0x33 || vk == 0x34));
                if (isSlashPrefix || isMentionPrefix) _wordTainted = true;

                if (!converted && !cmdMods && S.AutoConvertOnWordEnd && _buf.Count > 0)
                {
                    List<KeyRec> word = _buf.Snapshot();
                    converted = TryConvertWord(word, vk, shift, false);
                }
                if (!converted && vk == 0xBF && !shift && !cmdMods)
                {
                    _wordTainted = true; // 'fix/branch', 'https://site/path' — остаток пути не трогаем
                }
                if (_buf.Count > 0 && !cmdMods)
                {
                    _lastWord = _buf.Snapshot();
                    _lastWordAt = Environment.TickCount;
                    _lastWordHwnd = _fgHwnd; _lastWordSepVk = vk;
                    _lastWordSepShift = shift;
                }
                else
                {
                    _lastWordSepVk = 0;
                }
                if (!(ctrl || alt || win) && !converted && _undoPending && !_undoTailBroken && vk != 0x09)
                {
                    if (_undoTail.Count < 16) _undoTail.Add(new KeyRec(vk, shift, caps));
                    else _undoTailBroken = true;
                }
                if (vk == 0x20 && !(ctrl || alt || win) && !converted) _spaceAtCaretTick = Environment.TickCount;
                if (vk == 0x20 && !modified)
                {
                    Log("space: " + (converted ? "flip+resend" : "pass") +
                        " bufWas=" + _buf.Count);
                }
                bool plainSpace = vk == 0x20 && !modified;
                if (plainSpace && !converted && _buf.Count == 1 && _wordStartClean && !_wordTainted)
                {
                    _prevSingle = _buf.Snapshot();
                    _prevSingleHkl = _fgHkl;
                    _prevSingleHwnd = _fgHwnd;
                }
                else _prevSingle = null;
                if (!converted) _autoRejectEligible = false;
                if (cmdMods && _undoPending) _undoTailBroken = true;
                // Shift+Space (задержанный мизинец на Shift) — тоже чистая граница слова (v1.3.1)
                bool shiftSpace = vk == 0x20 && shift && !cmdMods;
                if (plainSpace || shiftSpace) _wordTainted = false;
                bool keepCleanForOpening = isOpeningMark && bufWas == 0 && _boundaryClean;
                _boundaryClean = plainSpace || shiftSpace || keepCleanForOpening;
                _buf.Clear();
                return !converted; // заменили — разделитель дослали внутри
            }

            if ((vk >= 0x70 && vk <= 0x87) || (vk >= 0x21 && vk <= 0x28) ||
                vk == 0x2D || vk == 0x2E) // F-клавиши, навигация, Ins/Del
            {
                _buf.Clear();
                // навигация/Del сдвигают каретку или правят текст — хвост отката невоспроизводим,
                // и каретка больше не за [слово+разд]
                _lastWordSepVk = 0;
                _prevSingle = null; _boundaryClean = false;
                _autoRejectEligible = false;
                if (_undoPending) _undoTailBroken = true;
                return true;
            }

            return true;
        }

        private IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == Native.WM_LBUTTONDOWN || msg == Native.WM_RBUTTONDOWN)
                {
                // §24.4 п.4: клик по окну трея / системному трею не ломает точку отката;
                // v1.4.1 (§25.1 п.6): и не снимает сессионный лок ручного выбора языка
                bool clickOwnUi = false;
                if (_undoPending || _manualSession.Locked)
                {
                    var ms = (Native.MSLLHOOKSTRUCT)System.Runtime.InteropServices.Marshal.PtrToStructure(
                        lParam, typeof(Native.MSLLHOOKSTRUCT));
                    clickOwnUi = IsOwnOrTrayHwnd(Native.WindowFromPoint(ms.pt));
                }
                if (_buf.Count > 0) { _lastWord = _buf.Snapshot(); } _lastWordSepVk = 0; _lastWordHwnd = IntPtr.Zero;
                _buf.Clear();
                _wordTainted = false;
                _tapAlone = false;        // клик между нажатием и отпусканием отменяет тап
                _prevSingle = null;       // каретка переехала: 'f␣' уже не перед словом
                _spaceAtCaretTick = 0;    // и что перед ней — неизвестно (дедуп пробела снят)
                _boundaryClean = true;    // клик в поле — как начало ввода
                _autoRejectEligible = false;
                if (!clickOwnUi)
                {
                    _keysSinceUndoPoint++;    // клик мог сдвинуть каретку — откат отменяем
                    if (_undoPending) _undoTailBroken = true; // клик ломает откат (контракт)
                }
                // внешний клик снимает лок в фазе Typing или после окна пред-ввода 5 с
                NoteMouseDownForSession(clickOwnUi, Environment.TickCount);
                }
            }
            return Native.CallNextHookEx(_mouseHook, code, wParam, lParam);
        }

        private void WinEventProcHandler(IntPtr hHook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (TestInjectMode)
                Log("fg-event: hwnd=" + hwnd.ToInt64().ToString("X") + " (was " + _fgHwnd.ToInt64().ToString("X") + ")");
            // §24.4 п.4: пустое окно (переходное состояние) ничего не сбрасывает
            if (hwnd == IntPtr.Zero) return;
            // своё окно / трей и возврат фокуса в окно отката сохраняют точку отката
            bool keepUndo = IsOwnOrTrayHwnd(hwnd) || (_undoPending && hwnd == _undoHwnd);
            if (_buf.Count > 0) { _lastWord = _buf.Snapshot(); } _lastWordSepVk = 0; _lastWordHwnd = IntPtr.Zero;
            _spaceAtCaretTick = 0; // окно дедупа не переносится в другое окно
            _buf.Clear();
            _wordTainted = false;
            _prevSingle = null; _boundaryClean = true; // новое окно — начало ввода
            _anyKeySinceShift = true;
            _tapAlone = false;
            if (!keepUndo)
            {
                _undoPending = false; // сменилось окно — откатывать нечего/небезопасно
                _undoTailBroken = true;
            }
            _autoRejectEligible = false;
            _gapActive = false; _gapBuf.Clear(); // буквы из другого окна не переносим
            // v1.4.1 (§25.1 п.6): последнее внешнее окно — ДО обновления _lastExternalHwnd
            IntPtr prevExternalHwnd = _lastExternalHwnd;
            _expectedValid = false;
            UpdateForeground();
            // свой UI/трей и возврат в то же внешнее окно лок сохраняют; другое внешнее окно —
            // снимает его в фазе Typing или после окна пред-ввода (Armed < 5 с — сохраняет)
            NoteForegroundChangeForSession(_fgHwnd != IntPtr.Zero ? _fgHwnd : hwnd, prevExternalHwnd, Environment.TickCount);
            NotifyStateChanged();
        }

        /// <summary>Не-модификаторные тап-клавиши глотаются (Caps Lock не включает капс и т.п.).</summary>
        private static bool IsSwallowableTap(int vk)
        {
            return vk != 0xA0 && vk != 0xA1 && vk != 0xA2 && vk != 0xA3 && vk != 0xA4 && vk != 0xA5;
        }

        /// <summary>KEYUP: завершение тапа клавиши раскладки. Возвращает false, если событие надо проглотить.</summary>
        private bool OnKeyUp(Native.KBDLLHOOKSTRUCT k)
        {
            int vk = (int)(k.vkCode & 0xFF);
            if (_tapVk == 0 || vk != _tapVk) return true;

            int armedVk = _tapVk;
            _tapVk = 0;

            int now = Environment.TickCount;
            int minHold = Math.Max(15, S.TapMinMs);
            int heldMs = unchecked(now - _tapDownTick);
            if (heldMs >= 0 && heldMs < minHold)
            {
                Log("tap too short: " + heldMs + " ms");
                _tapAlone = false;
            }
            // Защита от зажатого второго Shift'а и чужих модификаторов (Ctrl/Alt/Win)
            bool otherShift = (armedVk == 0xA0 && (Native.GetAsyncKeyState(0xA1) & 0x8000) != 0) ||
                              (armedVk == 0xA1 && (Native.GetAsyncKeyState(0xA0) & 0x8000) != 0);
            bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
            bool alt = (k.flags & Native.LLKHF_ALTDOWN) != 0 || (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
            bool win = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
            bool alone = _tapAlone && !otherShift && !ctrl && !alt && !win &&
                         heldMs >= 0 && heldMs < 400;
            if (alone)
            {
                Log("tap fired: lang=" + _tapTarget);
                _lastTapDoneTick = Environment.TickCount;
                UpdateForeground();
                SwitchToLanguage(_tapTarget);
            }
            return !IsSwallowableTap(armedVk);
        }

        /// <summary>Переключить раскладку переднего окна на конкретный язык (0 ру, 1 эн).</summary>
        public void SwitchToLanguage(int lang)
        {
            UpdateForeground();
            _prevSingle = null; // юзер выбрал язык явно — букву до переключения не трогаем
            IntPtr target = LayoutService.FindLayoutByLang(lang);
            if (target == IntPtr.Zero)
            {
                FireInfo(lang == 0 ? "Русская раскладка не найдена" : "Английская раскладка не найдена");
                return;
            }
            LayoutService.SwitchForegroundTo(_fgHwnd, target);
            ExpectLayout(target);
            ArmManualLock(); // v1.4.1 (§25.1 п.1): при LockAutoAfterManualSwitch
            // 450 мс никаких авто-конвертаций: пока ОС применяет новую раскладку,
            // движок видит СТАРУЮ и переворачивает свеженабранное в обратную
            // сторону ('ith'->«шер» сразу после тапа на EN) — бой 23:26:01
            _noFlipUntil = Environment.TickCount + 450;
            // компенсация лага: буквы в просвете доставим в целевой раскладке
            _gapActive = true; _gapHkl = target; _gapBuf.Clear();
            _gapDeadline = Environment.TickCount + 800;
            ArmGapFlushTimer();
            FireInfo(lang == 0 ? "РУС" : "ENG");
            VerifySwitch(_fgHwnd, target);
        }
        /// <summary>Switch lag check: verify layout applied after 400ms,
        /// else synchronous fallback AttachThreadInput + ActivateKeyboardLayout.</summary>
        private void VerifySwitch(IntPtr fgHwnd, IntPtr target)
        {
            var t = new System.Windows.Forms.Timer { Interval = 400 };
            t.Start();
            t.Tick += delegate
            {
                t.Stop();
                t.Dispose();
                try
                {
                    IntPtr cur = LayoutService.GetForegroundHkl(fgHwnd);
                    if (cur == target) return;
                    Log("switch lag/ignored -> ActivateKeyboardLayout fallback");
                    // AttachThreadInput к зависшему приложению вешает и наш UI-поток:
                    // зависшее окно — fallback не делаем
                    if (Native.IsHungAppWindow(fgHwnd))
                    {
                        Log("switch fallback skipped: target hung");
                        return;
                    }
                    uint pid;
                    uint tid = Native.GetWindowThreadProcessId(fgHwnd, out pid);
                    uint mine = Native.GetCurrentThreadId();
                    bool attached = false;
                    if (tid != 0 && tid != mine) attached = Native.AttachThreadInput(mine, tid, true);
                    Native.ActivateKeyboardLayout(target, 0);
                    if (attached) Native.AttachThreadInput(mine, tid, false);
                    IntPtr now = LayoutService.GetForegroundHkl(fgHwnd);
                    Log("switch fallback: " + (now == target ? "applied" : "did not apply"));
                }
                catch (Exception) { }
            };
        }

        private static bool MatchHot(int vkEvent, bool ctrl, bool shift, bool alt, bool win, int vkHot, int modsHot)
        {
            if (vkHot == 0 || vkEvent != vkHot) return false;
            if (((modsHot & HK.CTRL) != 0) != ctrl) return false;
            if (((modsHot & HK.SHIFT) != 0) != shift) return false;
            if (((modsHot & HK.ALT) != 0) != alt) return false;
            if (((modsHot & HK.WIN) != 0) != win) return false;
            return true;
        }

        // ------------------------------------------------------------------ Действия

        /// <summary>Буквенная ли клавиша: латиница + РУССКИЕ БУКВЫ НА ЗНАКОВЫХ КЛАВИШАХ
        /// (б=0xBC ',', ю=0xBE '.', ж=0xBA ';', э=0xDE ''', х=0xDB '[', ъ=0xDC ']', ё=0xC0 '`',
        /// плюс минус 0xBD — он рендерится '-' в обеих раскладках и держит «какой-то» целым).
        /// В чужой раскладке они выглядят разделителями и рвут слово посередине
        /// («вообще» = "djj,ot" разваливалось на «воо» + б + "ot"); по решению — буквы,
        /// рендер по фактической раскладке (как в Caramba: пунктуация в языковой модели).</summary>
        private static bool IsLetterVk(int vk)
        {
            return (vk >= 0x41 && vk <= 0x5A) || vk == 0xBA || vk == 0xBC || vk == 0xBD ||
                   vk == 0xBE || vk == 0xC0 || vk == 0xDB || vk == 0xDD || vk == 0xDE;
        }

        /// <summary>Знаковая клавиша-«двойник» русской буквы (б=',', ю='.', ж=';', э=''').
        /// Хвост такой клавиши в перевороте остаётся ЗНАКОМ: «z,» -> «я,», а не «яб».</summary>
        private static bool IsPunctTwinVk(int vk)
        {
            return vk == 0xBA || vk == 0xBC || vk == 0xBE || vk == 0xDE;
        }

        /// <summary>Есть ли в набранном знак-двойник б/ю/ж/э (сигнал «русский текст в EN-раскладке»).</summary>
        private static bool ContainsPunctTwinChar(string s)
        {
            return s != null && s.IndexOfAny(new[] { ',', '.', ';', '\'' }) >= 0;
        }

        /// <summary>Знак, печатаемый клавишей-«двойником» в EN-раскладке (для хвоста переворота).</summary>
        private static char PunctCharOfVk(int vk)
        {
            switch (vk)
            {
                case 0xBC: return ',';
                case 0xBE: return '.';
                case 0xBA: return ';';
                case 0xDE: return '\'';
                default: return '\0';
            }
        }

        /// <summary>Что печатает клавиша в данной раскладке (для досылки/отката разделителей).</summary>
        private static string RenderKeyChar(int vk, IntPtr hkl, bool shift)
        {
            var ks = new byte[256];
            if (shift) ks[0x10] = 0x80;
            var sb = new System.Text.StringBuilder(8);
            uint sc = Native.MapVirtualKeyEx((uint)vk, Native.MAPVK_VK_TO_VSC, hkl);
            int n = Native.ToUnicodeEx((uint)vk, sc, ks, sb, sb.Capacity, 0, hkl);
            return n > 0 ? sb.ToString(0, n) : "";
        }

        /// <summary>Знак-разделитель в раскладке hkl (цели): тот же физический знак, каким его
        /// задумали пальцы. Пусто/мёртвая клавиша/не один символ — оставить набранный typed.</summary>
        private static string SepInLayout(int vk, bool shift, IntPtr hkl, string typed)
        {
            if (string.IsNullOrEmpty(typed)) return "";
            string t = RenderKeyChar(vk, hkl, shift);
            return t.Length == 1 ? t : typed;
        }

        /// <summary>Есть ли переход строчная -> ЗАГЛАВНАЯ внутри слова ('JoeSnow', 'iPhone', 'OpenSwitcher').</summary>
        public static bool HasCamelCaseTransition(List<KeyRec> keys)
        {
            if (keys == null || keys.Count < 2) return false;
            // P2-3: инвертированный CapsLock ('gHBDTN' -> 'пРИВЕТ': Caps ON + Shift только на 1-й букве) — не camelCase
            if (keys[0].Caps && keys[0].Shift)
            {
                bool restCapsNoShift = true;
                for (int i = 1; i < keys.Count; i++)
                {
                    if (!IsLetterVk(keys[i].Vk) || keys[i].Vk == 0xBD) continue;
                    if (keys[i].Shift || !keys[i].Caps) { restCapsNoShift = false; break; }
                }
                if (restCapsNoShift) return false;
            }
            bool prevUpper = keys[0].Shift != keys[0].Caps;
            for (int i = 1; i < keys.Count; i++)
            {
                if (!IsLetterVk(keys[i].Vk) || keys[i].Vk == 0xBD) continue;
                bool curUpper = keys[i].Shift != keys[i].Caps;
                if (!prevUpper && curUpper) return true;
                prevUpper = curUpper;
            }
            return false;
        }

        /// <summary>v1.4.2 (§26.1): защита camelCase/PascalCase с единственным URL-исключением в RU -> EN
        /// ('реезЖ' -> 'http:', 'реезыЖ' -> 'https:' при хвостовой Shift+; без CapsLock и чистом префиксе).</summary>
        public static bool IsBlockedByCamelCase(List<KeyRec> word, int curLang, string bestText, int bestLang)
        {
            if (!HasCamelCaseTransition(word)) return false;
            if (curLang == 0 && bestLang == 1 && word != null && word.Count >= 2 && !string.IsNullOrEmpty(bestText))
            {
                KeyRec last = word[word.Count - 1];
                if (last.Vk == 0xBA && last.Shift && !last.Caps)
                {
                    string low = bestText.ToLowerInvariant();
                    if (low == "http:" || low == "https:")
                    {
                        List<KeyRec> prefix = word.GetRange(0, word.Count - 1);
                        if (!HasCamelCaseTransition(prefix)) return false;
                    }
                }
            }
            return true;
        }

        /// <summary>Аббревиатура ALL_CAPS, набранная с Shift (при выключенном CapsLock), 2..5 латинских клавиш:
        /// 'TV', 'PR', 'UI', 'API', 'SDK', 'VIP' — авто-конвертация их не трогает.</summary>
        public static bool IsAllCapsAcronym(List<KeyRec> keys)
        {
            if (keys == null || keys.Count < 2 || keys.Count > 5) return false;
            for (int i = 0; i < keys.Count; i++)
            {
                KeyRec kr = keys[i];
                if (!kr.Shift || kr.Caps || kr.Vk < 0x41 || kr.Vk > 0x5A) return false;
            }
            return true;
        }

        /// <summary>v1.4.0 (§24.1): закрытый белый список русских слов, которые реально набирают
        /// с зажатым Shift (ALL_CAPS). Только они пробивают ворота IsAllCapsAcronym (вместо всего
        /// ядра RU: 'LTV' -> «ДЕМ», 'KYB' -> «ЛНИ» больше не конвертируются).</summary>
        public static readonly HashSet<string> RuShiftCapsAllowed = new HashSet<string> {
            "что", "нет", "как", "кто", "где", "все", "всё", "так", "тут", "там", "уже", "еще", "ещё", "или", "пока", "давай", "срочно", "важно", "стоп", "хватит", "ладно", "точно", "можно", "нужно", "зачем", "почему", "когда", "куда", "привет"
        };

        /// <summary>Попытка конвертации слова; manual=true — вызов явным хоткеем (игнорирует лок).
        /// resendVk — проглоченный разделитель (пробел/OEM) или Enter, который надо дослать после.</summary>
        private bool TryConvertWord(List<KeyRec> word, int resendVk, bool resendShift, bool manual)
        {
            string why = null;
            if (S.Paused) why = "paused";
            else if (!manual && IsPasswordField()) why = "password field";
            else if (!manual && _wordTainted) why = "tainted token (code/digits/path)";
            else if (word == null || word.Count < 2)
                why = "too-short (" + (word == null ? 0 : word.Count) +
                      (word != null && word.Count == 1 ? " '" + LayoutService.Render(_fgHkl, word) + "'" : "") + ")";
            if (why != null) { Log("convert skip: " + why); return false; }

            // шаг 3 (§5, v1.4.1): сессионный лок ManualSession — ДО UpdateForeground/IsExcludedHere/
            // GetLayouts; блокирует все слова сессии (без пробития со 2-го слова и 10-с потолка)
            if (!CheckManualSessionGate(manual, Environment.TickCount)) return false;

            UpdateForeground();
            if (IsExcludedHere()) { Log("convert skip: excluded app"); return false; }

            List<IntPtr> layouts = LayoutService.GetLayouts();
            if (layouts.Count < 2) { Log("convert skip: one layout"); return false; }
            List<LayoutCandidate> cands = LayoutService.RenderAll(word, layouts);

            LayoutCandidate cur = null;
            foreach (LayoutCandidate c in cands) if (c.Hkl == _fgHkl) { cur = c; break; }
            if (cur == null || cur.Lang < 0) { Log("convert skip: cur unknown"); return false; }

            // РАСКЛАДКА СМЕНИЛАСЬ ПОСРЕДИ СЛОВА (мac-паритет 'момогу')
            if (!manual && _bufStartHkl != IntPtr.Zero && _bufStartHkl != _fgHkl)
            {
                Log("convert skip: layout changed mid-word");
                return false;
            }

            string typedLow = cur.Text.ToLowerInvariant();

            if (!manual && _rejected.Contains(typedLow))
            {
                Log("convert skip: learned-rejected '" + cur.Text + "'");
                return false;
            }
            bool acceptedWord = !manual && _accepted.Contains(typedLow);

            LayoutCandidate best = null;
            foreach (LayoutCandidate c in cands)
            {
                if (c.Hkl == _fgHkl || c.Lang < 0) continue;
                if (best == null || c.Score > best.Score) best = c;
            }
            if (best == null) { Log("convert skip: no candidate"); return false; }

            // шаг 9* (v1.4.2, §26.1): защита camelCase/PascalCase после выбора best ради URL-исключения ('реезЖ' -> 'http:')
            if (!manual && IsBlockedByCamelCase(word, cur.Lang, best.Text, best.Lang))
            {
                Log("convert skip: camelCase ('" + cur.Text + "')");
                return false;
            }

            // Кулдаун после ручной правки (до оценки слова)
            // v1.3.1: выученное слово (accepted.txt) НЕ пробивает кулдаун после ручного отката/смены
            if (!manual && unchecked(Environment.TickCount - _noFlipUntil) < 0)
            {
                Log("convert skip: cool-down after manual fix");
                return false;
            }

            // v1.3.1: все алгоритмические ворота — в чистой детерминированной Engine.EvaluateWord
            // (одна функция для движка и тестов; паритет с Engine.evaluateWord в Engine.swift)
            WordDecision decision = EvaluateWord(word, cur.Text, cur.Lang, cur.Score,
                                                 best.Text, best.Lang, best.Score,
                                                 resendVk, resendShift, _wordStartClean, manual,
                                                 acceptedWord, S.MinWordLen, S.Sensitivity);
            for (int ni = 0; ni < decision.Notes.Count; ni++) Log(decision.Notes[ni]);
            if (!decision.Convert)
            {
                Log("convert skip: " + decision.Reason);
                return false;
            }
            best.Text = decision.BestText;

            // юзер мог держать Shift/Ctrl (хоткей же с модификатором) — инжекция
            // с зажатыми модификаторами даёт Ctrl+Shift+C и управляющие символы
            TextConverter.ReleaseModifiers();
            TextConverter.InjectMode = S.InputMode;
            // ВАЖНО: без fallback на _fgHwnd (когда GetGUIThreadInfo не дал hwndFocus)
            // FocusHwnd оставался Zero — канал сообщений молча отключался, и всё
            // уходило через SendInput, который гасит COMODO HIPS.
            TextConverter.FocusHwnd = _fgFocus != IntPtr.Zero ? _fgFocus : _fgHwnd;
            if (_fgFocus == IntPtr.Zero)
                Log("convert warn: no hwndFocus, messages go to fg window");

            // ретро-флип одиночной буквы перед словом ('f␣ns' -> «а ты», бой 28.09 16:54:44 —
            // 'f' в начале сообщения осталась латиницей): только авто-замена по разделителю/Enter,
            // буква набрана в той же раскладке и окне, между ней и словом ровно один пробел
            string retroFrom = null, retroTo = null;
            if (!manual && resendVk != 0 && _prevSingle != null && _prevSingleHwnd == _fgHwnd && _prevSingleHkl == cur.Hkl)
            {
                string pCur = LayoutService.Render(cur.Hkl, _prevSingle);
                string pBest = LayoutService.Render(best.Hkl, _prevSingle);
                if (RetroFlipLetterOk(pCur, cur.Lang, pBest, best.Lang)) { retroFrom = pCur; retroTo = pBest; }
                else Log("retro-flip skip: '" + pCur + "' -> '" + pBest + "' (not a one-letter word pair)");
            }
            _prevSingle = null;
            string retroText = retroFrom != null ? retroTo + " " : "";

            // разделитель досылаем СИМВОЛОМ РАСКЛАДКИ ЦЕЛИ: слово набрано не в той раскладке —
            // значит, и знак после него пальцы жали под целевую ('проверь' в EN + Shift+7 = '&',
            // а хотел '?'; '/' -> '.'; Shift+2 '@' <-> '"'; Shift+/ '?' <-> ','). Откат вернёт знак
            // как набран (_undoSepText — в старой раскладке)
            string typedSep = (resendVk != 0 && resendVk != 0x0D) ? RenderKeyChar(resendVk, _fgHkl, resendShift) : "";
            string sentSep = SepInLayout(resendVk, resendShift, best.Hkl, typedSep);

            Log("convert OK: '" + cur.Text + "' -> '" + best.Text + "'" +
                (retroFrom != null ? " (+retro '" + retroFrom + "' -> '" + retroTo + "')" : "") +
                (sentSep != typedSep ? " (sep '" + typedSep + "' -> '" + sentSep + "')" : "") +
                " (resend=" + resendVk +
                ", mode=" + (TextConverter.InjectMode == 1 ? "msg" : "sendinput") + ")");
            _lastConvertInfo = "'" + (retroFrom != null ? retroFrom + " " : "") + cur.Text + "' -> '" + retroText + best.Text + "'";
            _lastConvertTick = Environment.TickCount;
            _lastWord = word;
            Suppress(200);
            TextConverter.SendBackspaces(word.Count + (retroFrom != null ? retroFrom.Length + 1 : 0));
            TextConverter.SendUnicode(retroText + best.Text);
            if (TextConverter.LastSendInputRequested > 0)
                Log("inj: sendinput accepted " + TextConverter.LastSendInputResult + "/" +
                    TextConverter.LastSendInputRequested +
                    (TextConverter.LastSendInputResult == 0 ? " — BLOCKED (HIPS/антивирус?)" : ""));
            if (resendVk != 0)
            {
                if (resendVk == 0x0D) TextConverter.SendKey(0x0D, false, false);
                else TextConverter.SendUnicode(sentSep);
            }
            if (resendVk == 0x20) _spaceAtCaretTick = Environment.TickCount; // досланный пробел — перед кареткой (дедуп)
            bool sureFix = acceptedWord || WordDict.Has(LanguageTables.LettersOnly(best.Text), best.Lang);
            if (resendVk != 0x0D || sureFix)
            {
                LayoutService.SwitchForegroundTo(_fgHwnd, best.Hkl);
                ExpectLayout(best.Hkl);
                VerifySwitch(_fgHwnd, best.Hkl);
                _gapActive = true; _gapHkl = best.Hkl; _gapBuf.Clear();
                _gapDeadline = Environment.TickCount + 550;
                ArmGapFlushTimer();
            }

            bool injOk = TextConverter.LastSendInputRequested == 0 || TextConverter.LastSendInputResult > 0;
            _lastConvertLang = best.Lang;
            _undoPending = resendVk != 0x0D && injOk;
            _undoFromAuto = !manual;
            _autoRejectEligible = !manual && _undoPending;
            _undoText = cur.Text;
            _undoLen = best.Text.Length + sentSep.Length;
            _undoPrefix = retroFrom != null ? retroFrom + " " : "";
            _undoPrefixLen = retroText.Length;
            _undoSepText = typedSep; // вернуть знак как набран
            _undoHkl = cur.Hkl;
            _undoHwnd = _fgHwnd;
            _undoFocus = _fgFocus;
            _undoTick = Environment.TickCount;
            _keysSinceUndoPoint = 0;
            _undoTail.Clear();
            _undoTailBroken = false;

            // §24.4 п.2: карточка трея — CanUndo = _undoPending (false для Enter и !injOk),
            // WordToBan — набранное слово без ретро-префикса
            LastConversion = new OpenSwitcher.Core.LastConversion(
                (retroFrom != null ? retroFrom + " " : "") + cur.Text, retroText + best.Text,
                cur.Text.ToLowerInvariant(), _undoPending, !manual);
            NotifyStateChanged();

            // Слепая авто-запись в accepted.txt по 15-секундному таймеру удалена:
            // она навсегда цементировала случайные срабатывания, исправленные юзером вручную.
            FireConverted((retroFrom != null ? retroFrom + " " : "") + cur.Text, retroText + best.Text);
            return true;
        }

        // ------------------------------------------------------------------ v1.3.1: чистое ядро решения
        // ВНИМАНИЕ: строгий C# 5 (csc .NET 4.0) — без кортежей, out var, ?., $"" и expression-bodied членов.

        /// <summary>Решение по слову, принятое чистой функцией EvaluateWord (без побочных эффектов).</summary>
        public sealed class WordDecision
        {
            /// <summary>Конвертировать ли слово.</summary>
            public bool Convert;
            /// <summary>Причина отказа (для лога «convert skip: …») или CONVERT.</summary>
            public string Reason = "";
            /// <summary>Итоговый текст цели (с учётом хвоста-двойника / многоточия).</summary>
            public string BestText = "";
            /// <summary>Словарный сосед цели (умный режим), если цель несловарная; иначе null.</summary>
            public string FuzzyNeighbor;
            /// <summary>Дистанция соседа (1 или 2); 2 — если соседа нет.</summary>
            public int FuzzyDist = 2;
            /// <summary>Промежуточные пометки для лога (dict-over-score, fuzzy-target, …).</summary>
            public List<string> Notes = new List<string>();
        }

        /// <summary>Хвосты английских сокращений с апострофом (don't, it's, you're, we'll).</summary>
        private static readonly string[] EnContractionTails = new[] { "'s", "'t", "'m", "'d", "'re", "'ve", "'ll" };

        /// <summary>Продуктивные окончания русских словоформ на «-ю» (играю, знаю, делаю, стою, люблю).</summary>
        private static readonly string[] RuYuEndings = new[] { "аю", "яю", "ею", "ию", "ою", "ую", "ью", "лю", "рю", "ню" };

        /// <summary>Закрытый список реальных TLD и файловых расширений (v1.3.1, KNOWN_EXTS).
        /// Всё, что не в списке ('c.lf' = «сюда», 'k.lb' = «люди»), — НЕ домен и НЕ файл.</summary>
        private static readonly HashSet<string> KnownExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // TLD
            "com", "org", "net", "edu", "gov", "io", "ai", "dev", "app", "co", "me", "ru", "su", "by", "kz", "ua",
            "uk", "de", "fr", "nl", "eu", "us", "ca", "au", "jp", "cn", "in", "br", "it", "es", "pl", "cz", "ch", "se",
            "no", "fi", "dk", "be", "at", "il", "tr", "kr", "tw", "hk", "sg", "nz", "xyz", "top", "pro", "info", "biz",
            "tech", "cloud", "online", "site", "store", "blog", "gg", "tv", "cc", "ly", "gl", "to", "fm", "sh", "rs",
            // расширения файлов
            "py", "js", "ts", "jsx", "tsx", "cs", "swift", "go", "rb", "php", "java", "kt", "kts", "c", "h", "cpp",
            "hpp", "m", "mm", "sql", "json", "yaml", "yml", "toml", "xml", "html", "htm", "css", "scss", "less",
            "md", "txt", "log", "ini", "cfg", "conf", "env", "lock", "plist", "sln", "csproj", "xcodeproj", "gradle",
            "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "csv", "tsv", "zip", "tar", "gz", "tgz", "7z", "rar",
            "dmg", "pkg", "exe", "dll", "so", "dylib", "apk", "ipa", "deb", "rpm", "iso", "img", "bin",
            "png", "jpg", "jpeg", "gif", "webp", "svg", "ico", "icns", "mp3", "wav", "ogg", "flac", "mp4", "mov", "mkv",
            "avi", "webm", "ttf", "otf", "woff", "woff2", "pem", "crt", "key", "pub", "cer", "p12", "pfx", "bak", "tmp"
        };

        /// <summary>Правдоподобная английская «поверхность» набранного: чистые буквы, EN-сокращение с апострофом
        /// при чисто буквенной основе (don't, it's) или знаки ,.;'? СТРОГО в хвосте (here., her,).
        /// Знак-двойник в начале/середине (',elm', 'to`', 'c.lf') — это русский текст, не EN-слово.</summary>
        public static bool IsPlausibleEnSurface(string curText, string curCore)
        {
            if (curText == null || curCore == null) return false;
            if (curText == curCore) return true;
            string low = curText.ToLowerInvariant();
            for (int i = 0; i < EnContractionTails.Length; i++)
            {
                string tail = EnContractionTails[i];
                if (!low.EndsWith(tail, StringComparison.Ordinal)) continue;
                string stem = curText.Substring(0, curText.Length - tail.Length);
                if (stem.Length > 0 && LanguageTables.LettersOnly(stem) == stem) return true;
            }
            if (curCore.Length > 0 && curText.Length > curCore.Length && curText.StartsWith(curCore, StringComparison.Ordinal))
            {
                for (int i = curCore.Length; i < curText.Length; i++)
                {
                    if (",.;'?".IndexOf(curText[i]) < 0) return false;
                }
                return true;
            }
            return false;
        }

        /// <summary>Явная защита EN-сокращений (don't, it's, can't, let's): основа или ядро — в словаре EN.</summary>
        private static bool IsProtectedEnContraction(string curText, string curCore)
        {
            if (string.IsNullOrEmpty(curText)) return false;
            string low = curText.ToLowerInvariant();
            bool hasTail = false;
            for (int i = 0; i < EnContractionTails.Length; i++)
            {
                if (low.EndsWith(EnContractionTails[i], StringComparison.Ordinal)) { hasTail = true; break; }
            }
            if (!hasTail) return false;
            int ap = curText.LastIndexOf('\'');
            if (ap <= 0) return false;
            string stem = curText.Substring(0, ap);
            if (LanguageTables.LettersOnly(stem) != stem) return false;
            return WordDict.Has(stem, 1) || stem.Equals("i", StringComparison.OrdinalIgnoreCase) || WordDict.Has(curCore, 1);
        }

        private static bool HasProductiveRuYuEnding(string core)
        {
            if (string.IsNullOrEmpty(core)) return false;
            string low = core.ToLowerInvariant();
            for (int i = 0; i < RuYuEndings.Length; i++)
            {
                if (low.EndsWith(RuYuEndings[i], StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>v1.4.2 (§26.2): оканчивается ли строка на знак пунктуации ,.;:!?"'.</summary>
        public static bool HasTrailingPunct(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return ",.;:!?\"'".IndexOf(text[text.Length - 1]) >= 0;
        }

        /// <summary>v1.4.2 (§26.2): физическая совместимость клавиши-разделителя с целью и направлением перевода.
        /// Блокирует двойную пунктуацию (кроме закрывающей RU '"' на Shift+2 в EN -> RU) и чисто русские
        /// разделители в направлении RU -> EN (голый '/' и Shift+2..8), с URL-исключением http:/https: + '/'.</summary>
        public static bool IsPlausibleWordEnd(string bestText, string bestCore, int curLang, int bestLang,
                                              int resendVk, bool resendShift)
        {
            if (resendVk == 0 || resendVk == 0x20) return true;
            if (!resendShift && resendVk == 0x0D) return true;
            if (resendShift && resendVk == 0x30) return true;
            // URL-протокол в RU -> EN ('реезЖ' + '/' -> 'http:/', 'реезыЖ' + '/' -> 'https:/') — строго до HasTrailingPunct
            if (curLang == 0 && bestLang == 1 && !resendShift && resendVk == 0xBF)
            {
                string bLow = (bestText ?? "").ToLowerInvariant();
                if (bLow == "http:" || bLow == "https:") return true;
            }
            // Запрет двойной пунктуации при хвостовом знаке цели (допускается только RU '"' на Shift+2 в EN -> RU)
            if (HasTrailingPunct(bestText))
            {
                return curLang == 1 && bestLang == 0 && resendShift && resendVk == 0x32;
            }
            // Запрет чисто русских разделителей конца слова в RU -> EN (голый '/' и Shift+2..8)
            if (curLang == 0 && bestLang == 1)
            {
                if (!resendShift && resendVk == 0xBF) return false;
                if (resendShift && resendVk >= 0x32 && resendVk <= 0x38) return false;
            }
            return true;
        }

        /// <summary>v1.4.2 (§26.1): разрешённый разделитель после 2-буквенного слова без хвостового знака:
        /// пробел (при любом Shift), голый Enter, голый '/' (= русская '.'), Shift+1/2/4/5/6/7/8/0/'/', и ,.;'.</summary>
        public static bool TwoLetterAllowedEnd(int resendVk, bool resendShift)
        {
            if (resendVk == 0) return false;
            if (resendVk == 0x20) return true;                          // Space при любом Shift ('Lf' + Shift+Space -> 'Да')
            if (!resendShift && resendVk == 0x0D) return true;          // голый Enter
            if (!resendShift && resendVk == 0xBF) return true;          // голый '/' = русская '.'
            if (resendShift && (resendVk == 0x31 /* ! */ || resendVk == 0x32 /* " */ ||
                                resendVk == 0x34 /* ; */ || resendVk == 0x35 /* % / : */ ||
                                resendVk == 0x36 /* : */ || resendVk == 0x37 /* ? / & */ ||
                                resendVk == 0x38 /* * / ; */ || resendVk == 0x30 /* ) */ ||
                                resendVk == 0xBF /* ? */))
                return true;
            return resendVk == 0xBC /* , */ || resendVk == 0xBE /* . */ ||
                   resendVk == 0xBA /* ; */ || resendVk == 0xDE /* ' */;
        }

        /// <summary>Хвост-двойник и многоточие (v1.3.1, общий для авто- и ручного флипа):
        /// EN -> RU '..'/'...': 'ghbdtn...' -> «привет...», если основа словарная/возможная;
        /// EN -> RU одиночные ', ; '' (б/ж/э): знак, если основа с буквой НЕсловарная ('crkjybhjdfk,' -> «склонировал,»);
        /// EN -> RU одиночная '.' (ю): «ю» остаётся только у словарных форм или продуктивных окончаний (-аю, -ую…);
        /// RU -> EN хвост бюжэ: знак ,.;' если altCore в словаре EN, а основа — нет.</summary>
        public static string ApplyPunctTail(List<KeyRec> word, string curText, int curLang, string bestText, int bestLang)
        {
            if (word == null || string.IsNullOrEmpty(curText) || string.IsNullOrEmpty(bestText)) return bestText;
            if (curLang == 1 && bestLang == 0 && curText.EndsWith("..", StringComparison.Ordinal))
            {
                int dots = curText.EndsWith("...", StringComparison.Ordinal) ? 3 : 2;
                if (bestText.Length <= dots) return bestText;
                string stem = bestText.Substring(0, bestText.Length - dots);
                string stemCore = LanguageTables.LettersOnly(stem);
                if (WordDict.Has(stemCore, 0) || (stemCore.Length >= 3 && LanguageTables.PossibleWord(stemCore, 0)))
                    return stem + new string('.', dots);
                return bestText;
            }
            if (word.Count <= 1 || bestText.Length <= 1 || !IsPunctTwinVk(word[word.Count - 1].Vk)) return bestText;
            char pc = PunctCharOfVk(word[word.Count - 1].Vk);
            if (pc == '\0') return bestText;
            string alt = bestText.Substring(0, bestText.Length - 1) + pc;
            string altCore = LanguageTables.LettersOnly(alt);
            string baseCore = LanguageTables.LettersOnly(bestText);
            if (curLang == 1 && bestLang == 0)
            {
                bool altDict = WordDict.Has(altCore, 0), baseDict = WordDict.Has(baseCore, 0);
                bool altValid = altDict || (altCore.Length >= 3 && LanguageTables.PossibleWord(altCore, 0));
                bool baseValid;
                if (pc == '.')
                    baseValid = baseDict || (baseCore.Length >= 3 && LanguageTables.PossibleWord(baseCore, 0) &&
                                             HasProductiveRuYuEnding(baseCore));
                else
                    baseValid = baseDict; // несловарные русские формы не оканчиваются на б/ж/э
                if (altValid && (!baseValid || (altDict && !baseDict))) return alt;
                return bestText;
            }
            if (curLang == 0 && bestLang == 1)
            {
                if (WordDict.Has(altCore, 1) && !WordDict.Has(baseCore, 1)) return alt;
                return bestText;
            }
            return bestText;
        }

        /// <summary>Чистая детерминированная оценка слова (v1.3.1): все ворота детектора без побочных эффектов.
        /// Вызывается из TryConvertWord; кулдаун, лок, learned-списки и инжекция остаются снаружи.</summary>
        public static WordDecision EvaluateWord(List<KeyRec> word, string curText, int curLang, double curScore,
                                                string inBestText, int bestLang, double bestScore,
                                                int resendVk, bool resendShift, bool wordStartClean,
                                                bool manual, bool acceptedWord, int minWordLen, double sensitivity)
        {
            WordDecision d = new WordDecision();
            d.BestText = inBestText;
            bool gated = !manual && !acceptedWord;
            int wordCount = word == null ? 0 : word.Count;

            // 1. Буквенное ядро набранного
            string curCore = LanguageTables.LettersOnly(curText);

            // 2. EN-сокращения с апострофом ('don't', 'it's', 'can't', 'let's', 'I'm', 'I'd')
            if (gated && curLang == 1 && IsProtectedEnContraction(curText, curCore))
            {
                d.Reason = "en-contraction ('" + curText + "')";
                return d;
            }

            // 3. Ранний разбор хвостовой пунктуации и многоточия (v1.4.2, §26.1)
            if (gated)
            {
                d.BestText = ApplyPunctTail(word, curText, curLang, inBestText, bestLang);
            }
            string bestText = d.BestText;
            string bestCore = LanguageTables.LettersOnly(bestText);

            // 4. Порог минимальной длины строго по буквенному ядру цели + 2-буквенный белый список (v1.4.2, §26.1)
            if (gated && bestCore.Length < minWordLen)
            {
                bool endOk = HasTrailingPunct(bestText)
                    ? IsPlausibleWordEnd(bestText, bestCore, curLang, bestLang, resendVk, resendShift)
                    : TwoLetterAllowedEnd(resendVk, resendShift);
                if (!(bestCore.Length == 2 && curCore.Length == 2 && wordStartClean && endOk &&
                      WordDict.IsAllowedTwoLetterAuto(curCore, bestCore, curLang, bestLang)))
                {
                    d.Reason = "below MinWordLen ('" + curText + "' -> '" + bestText + "')";
                    return d;
                }
            }

            // 5. Физическая совместимость клавиши-разделителя (v1.4.2, §26.2)
            if (gated && !IsPlausibleWordEnd(bestText, bestCore, curLang, bestLang, resendVk, resendShift))
            {
                d.Reason = "incompatible-sep ('" + curText + "' -> '" + bestText + "')";
                return d;
            }

            // 6. РУ -> EN авто-переворот коротких (<5 букв ядра цели): ДО 3 букв — всегда нет (v1.4.2, §26.1)
            if (gated && curLang == 0 && bestLang == 1 && bestCore.Length < 5 &&
                (bestCore.Length < 3 || WordDict.Has(curCore, 0)))
            {
                d.Reason = "ru->en short ('" + curText + "' -> '" + bestText + "')";
                return d;
            }

            // 7. РУ -> EN: защищаем ТОЛЬКО реальные слова словаря (Запрет №3: никакого PossibleWord набранного)
            if (gated && curLang == 0 && bestLang == 1 && WordDict.Has(curCore, 0))
            {
                d.Reason = "cur is real ru word ('" + curText + "' -> '" + bestText + "')";
                return d;
            }

            // Поверхность набранного и членство в словарях (одни и те же флаги во всех воротах ниже)
            bool curSurfaceOk;
            if (curLang == 1)
                curSurfaceOk = IsPlausibleEnSurface(curText, curCore);
            else
                curSurfaceOk = curText == curCore ||
                               (curText.StartsWith(curCore, StringComparison.Ordinal) && curText.Length == curCore.Length + 1);
            bool curInCore = curSurfaceOk && WordDict.HasCore(curCore, curLang);
            bool curInAnyDict = curSurfaceOk && WordDict.Has(curCore, curLang);

            if (gated)
            {
                // Цель: словарь; несловарная «возможная» форма — ТОЛЬКО для русской цели (морфология).
                // Для английской цели — словарь или словарный сосед (иначе 'мышку' -> 'vsire').
                bool targetValid = WordDict.Has(bestCore, bestLang) ||
                                   (bestLang == 0 && bestCore.Length >= 3 && LanguageTables.PossibleWord(bestCore, 0));
                if (!targetValid)
                {
                    if (bestCore.Length >= 4 && !curInAnyDict &&
                        !(curSurfaceOk && curCore.Length >= 3 && LanguageTables.PossibleWord(curCore, curLang)))
                    {
                        int dist;
                        d.FuzzyNeighbor = WordDict.DictNeighbor(bestCore, bestLang, 2, out dist);
                        if (d.FuzzyNeighbor != null) d.FuzzyDist = dist;
                    }
                    if (d.FuzzyNeighbor == null)
                    {
                        d.Reason = "target-not-in-dict ('" + curText + "' -> '" + d.BestText + "')";
                        return d;
                    }
                    d.Notes.Add("convert: fuzzy-target ('" + d.BestText + "' ~= '" + d.FuzzyNeighbor + "' dist" + d.FuzzyDist + ")");
                }
            }

            // форма цели (§5.11): только буквы, буквы + ОДИН знак в конце или многоточие
            if (!manual && !TargetShapeOk(bestText))
            {
                d.Reason = "target-not-letters ('" + curText + "' -> '" + bestText + "')";
                return d;
            }

            double bestScoreEff = bestText == inBestText ? bestScore : LanguageTables.Score(bestCore, bestLang);

            bool pass = LanguageTables.ShouldConvert(curText, curLang, curScore,
                                                     bestCore, bestLang, bestScoreEff, sensitivity);
            // выученная пара (accepted) пробивает скоринг, но только если цель — чистые буквы
            if (!pass && acceptedWord && bestText == bestCore) pass = true;

            // P2-3 / v1.4.0 §24.1: аббревиатуры (TV, API, SQL, LTV, KYB) защищаем; русские слова в
            // ALL_CAPS без английских гласных ("aeiou", БЕЗ 'y': Y = Н, YTN -> НЕТ) разрешаем
            // к автоконвертации ТОЛЬКО по закрытому списку RuShiftCapsAllowed (XNJ -> ЧТО, YTN -> НЕТ)
            if (!manual && curLang == 1 && IsAllCapsAcronym(word))
            {
                string cLowEn = curCore.ToLowerInvariant();
                bool hasEnVowel = false;
                for (int i = 0; i < cLowEn.Length; i++)
                {
                    char c = cLowEn[i];
                    if (c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u') { hasEnVowel = true; break; }
                }
                bool isRuCapsWord = wordCount >= 3 && bestLang == 0 && !hasEnVowel &&
                    d.FuzzyNeighbor == null && !curInAnyDict && RuShiftCapsAllowed.Contains(bestCore.ToLowerInvariant());
                if (!isRuCapsWord)
                {
                    d.Reason = "all-caps acronym ('" + curText + "')";
                    return d;
                }
                d.Notes.Add("convert: ru all-caps word ('" + curText + "' -> '" + bestText + "')");
            }

            // v1.3.1: домены/файлы защищены и для выученных слов (accepted.txt не обходит эти ворота)
            if (!manual && curLang == 1 && IsDomainOrFileName(curText, bestCore))
            {
                d.Reason = "domain/filename ('" + curText + "')";
                return d;
            }

            // Защита EN-слов: ядро EN — всегда ('here.', 'her,', 'herb'); Huge EN — только если
            // цель НЕ из ядра RU ('cerf' -> «сука», ',elm' -> «будь» конвертируются)
            if (gated && curLang == 1 && bestLang == 0)
            {
                if (curInCore)
                {
                    d.Reason = "en-word protected ('" + curText + "' -> '" + bestText + "')";
                    return d;
                }
                if (curInAnyDict && !WordDict.HasCore(bestCore, 0))
                {
                    d.Reason = "en-word protected (huge) ('" + curText + "' -> '" + bestText + "')";
                    return d;
                }
            }

            if (gated && curLang == 1 && curText.IndexOf('-') >= 0)
            {
                string[] parts = curText.Split('-');
                if (parts.Length >= 2)
                {
                    bool allEnWords = true;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (!WordDict.Has(parts[i], 1)) { allEnWords = false; break; }
                    }
                    if (allEnWords)
                    {
                        d.Reason = "en compound word ('" + curText + "')";
                        return d;
                    }
                }
            }

            // dict-over-score: цель из ядра словаря против набранного вне ядра
            if (!pass && !acceptedWord && WordDict.HasCore(bestCore, bestLang) && !curInCore)
            {
                pass = true;
                d.Notes.Add("convert: dict-over-score ('" + curText + "' -> '" + bestText + "')");
            }

            // Huge dict-over-score (350k WordDataHuge / WordDataWritten): цель от 4 букв в словаре, набранное — ни в одном
            // словаре, у цели есть гласная и разумный скор по чистому ядру ('сфддифсл' -> 'callback')
            if (!pass && !acceptedWord && bestCore.Length >= 4 && WordDict.Has(bestCore, bestLang) && !curInAnyDict &&
                LanguageTables.HasVowel(bestCore, bestLang) && bestScoreEff >= -0.75 && bestScoreEff >= curScore - 0.15)
            {
                pass = true;
                d.Notes.Add("convert: huge dict-over-score ('" + curText + "' -> '" + bestText + "')");
            }

            // twin-surface dict (v1.4.2, §26.3): знак-двойник в начале/середине искажает curScore
            // (';e.' -> 'жую', ';he' -> 'жру', 'h;e' -> 'ржу', ''he' -> 'эру', ',eh' -> 'бур', '`hi' -> 'ёрш', 'o`r' -> 'щёк');
            // валидные EN-поверхности с хвостом ('dm.', 'he,', 'at.', 'her,') имеют curSurfaceOk == true и сюда не попадают
            if (!pass && !acceptedWord && curLang == 1 && bestLang == 0 && !curSurfaceOk &&
                bestText == bestCore && bestCore.Length >= 3 &&
                WordDict.Has(bestCore, 0) && LanguageTables.HasVowel(bestCore, 0))
            {
                pass = true;
                d.Notes.Add("convert: twin-surface dict ('" + curText + "' -> '" + bestText + "')");
            }

            // ЗНАК-ДВОЙНИК ВНУТРИ НАБРАННОГО ('buhf.cm': '.' — это «ю» в RU)
            if (!pass && !acceptedWord && curLang == 1 && bestLang == 0 &&
                ContainsPunctTwinChar(curText) &&
                bestText == bestCore &&
                LanguageTables.PossibleWord(bestCore, 0) &&
                !curInAnyDict &&
                bestCore.Length >= 5)
            {
                pass = true;
                d.Notes.Add("convert: punct-twin signal ('" + curText + "' -> '" + bestText + "')");
            }

            // цель не словарная: двойной запас скора (dist1 умного режима — одинарный)
            if (pass && !acceptedWord && !WordDict.Has(bestCore, bestLang))
            {
                double need = (d.FuzzyDist == 1 ? 1 : 2) * LanguageTables.BaseMargin / Math.Max(0.3, sensitivity);
                if (bestScoreEff - curScore < need)
                {
                    d.Reason = "non-dict margin ('" + curText + "' -> '" + bestText + "')";
                    return d;
                }
            }

            // набранное — словарное слово (с правдоподобной поверхностью), цель — нет: не трогаем
            if (pass && !acceptedWord && curInAnyDict && !WordDict.Has(bestCore, bestLang))
            {
                d.Reason = "cur-in-dict, target-not ('" + curText + "' -> '" + bestText + "')";
                return d;
            }
            if (!pass)
            {
                d.Reason = "score ('" + curText + "' -> '" + bestText + "')";
                return d;
            }
            d.Convert = true;
            d.Reason = "CONVERT";
            return d;
        }

        /// <summary>Цель авто-замены по форме: только буквы, буквы + ровно один знак В КОНЦЕ, многоточие '..'/'...'
        /// (v1.3.1) либо валидные дефисные слова (P1-3).</summary>
        public static bool TargetShapeOk(string t)
        {
            if (string.IsNullOrEmpty(t)) return false;
            string core = LanguageTables.LettersOnly(t);
            if (core.Length == 0) return false;
            if (t == core || (t.Length == core.Length + 1 && t.StartsWith(core, StringComparison.Ordinal)))
                return true;
            // Многоточие после слова: «привет..», «привет...» (v1.3.1)
            if (t == core + ".." || t == core + "...")
                return true;

            // Разрешаем дефисные слова: "какой-то", "из-за", "кто-нибудь" (P1-3)
            string wordPart = (t.Length > 0 && ",.;:!?\"'".IndexOf(t[t.Length - 1]) >= 0) ? t.Substring(0, t.Length - 1) : t;
            if (wordPart.IndexOf('-') >= 0 && !wordPart.StartsWith("-") && !wordPart.EndsWith("-") && wordPart.IndexOf("--") < 0)
            {
                string[] parts = wordPart.Split('-');
                if (parts.Length >= 2)
                {
                    bool allLetters = true;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (string.IsNullOrEmpty(parts[i]) || LanguageTables.LettersOnly(parts[i]) != parts[i])
                        {
                            allLetters = false;
                            break;
                        }
                    }
                    if (allLetters) return true;
                }
            }
            return false;
        }

        public static bool IsDomainOrFileName(string text)
        {
            return IsDomainOrFileName(text, null);
        }

        /// <summary>Домен или имя файла: хвост после последней точки — из закрытого списка KnownExts.
        /// Однобуквенные Си-расширения (.c, .h, .m) — файл ТОЛЬКО если bestCore не из ядра
        /// русского словаря ('main.c' — файл, 'gk.c' = «плюс» — слово).</summary>
        public static bool IsDomainOrFileName(string text, string bestCore)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('.') < 0) return false;
            string[] parts = text.Split('.');
            if (parts.Length < 2) return false;
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                if (string.IsNullOrEmpty(p)) return false;
                if (i == parts.Length - 1)
                {
                    if (!KnownExts.Contains(p)) return false;
                    if (p.Length == 1 && !string.IsNullOrEmpty(bestCore) && WordDict.HasCore(bestCore, 0)) return false;
                }
                else
                {
                    for (int j = 0; j < p.Length; j++)
                    {
                        char c = p[j];
                        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                            return false;
                    }
                }
            }
            return true;
        }

        // ------------------------------------------------------------------ v1.3.1: санитизация accepted.txt
        // ВНИМАНИЕ: строгий C# 5 (csc .NET 4.0).

        /// <summary>Клавиши слова, набранного в ru/en раскладке по статическим картам ЙЦУКЕН/QWERTY
        /// (Shift — у заглавных букв и Shift-знаков :&lt;&gt;"{}~). Пустой список — символ вне карт.</summary>
        public static List<KeyRec> KeysOfText(string text, bool fromRu)
        {
            var keys = new List<KeyRec>();
            if (string.IsNullOrEmpty(text)) return keys;
            string upper = fromRu ? CharMaps.RuUpper : CharMaps.EnUpper;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                int vk = CharMaps.VkOfChar(ch, fromRu);
                if (vk == 0) return new List<KeyRec>();
                keys.Add(new KeyRec(vk, upper.IndexOf(ch) >= 0, false));
            }
            return keys;
        }

        /// <summary>Оставить ли запись accepted.txt (миграция DefaultsV 10). Запись живёт, ТОЛЬКО если она:
        /// 2…24 чистых буквы одного языка; не словарное слово своего языка; цель проходит TargetShapeOk;
        /// для RU-набора — canLearnAccepted (не PossibleWord RU и цель из ядра EN); и штатный
        /// EvaluateWord её НЕ конвертирует (иначе запись не нужна и лишь обходит ворота).</summary>
        public static bool ShouldKeepAcceptedEntry(string raw)
        {
            return ShouldKeepAcceptedEntry(raw, 3, 1.0);
        }

        /// <summary>ShouldKeepAcceptedEntry с фактическими MinWordLen/Sensitivity пользователя.</summary>
        public static bool ShouldKeepAcceptedEntry(string raw, int minWordLen, double sensitivity)
        {
            string w = (raw ?? "").Trim().ToLowerInvariant();
            if (w.Length < 2 || w.Length > 24) return false;
            if (w != LanguageTables.LettersOnly(w)) return false;
            int curLang = LanguageTables.LangOf(w);
            if (curLang < 0 || WordDict.Has(w, curLang)) return false;
            int bestLang = curLang == 1 ? 0 : 1;
            string bestText = CharMaps.MapText(w, curLang == 1);
            if (!TargetShapeOk(bestText)) return false;
            string bestCore = LanguageTables.LettersOnly(bestText);
            if (LanguageTables.LangOf(bestCore) != bestLang) return false;
            if (curLang == 0 && (bestCore.Length < 3 || LanguageTables.PossibleWord(w, 0) || !WordDict.HasCore(bestCore, 1))) return false;
            List<KeyRec> keys = KeysOfText(w, curLang == 0);
            if (keys.Count != w.Length) return false;
            WordDecision d = EvaluateWord(keys, w, curLang, LanguageTables.Score(w, curLang),
                                          bestText, bestLang, LanguageTables.Score(bestCore, bestLang),
                                          0x20, false, true, false, false, minWordLen, sensitivity);
            return !d.Convert;
        }

        /// <summary>Чистая фильтрация строк accepted.txt (без диска): Trim + ToLowerInvariant,
        /// ShouldKeepAcceptedEntry, дедупликация с сохранением порядка.</summary>
        public static List<string> SanitizeAcceptedLines(IEnumerable<string> lines)
        {
            return SanitizeAcceptedLines(lines, 3, 1.0);
        }

        /// <summary>SanitizeAcceptedLines с фактическими MinWordLen/Sensitivity пользователя.</summary>
        public static List<string> SanitizeAcceptedLines(IEnumerable<string> lines, int minWordLen, double sensitivity)
        {
            var seen = new HashSet<string>();
            var output = new List<string>();
            if (lines == null) return output;
            foreach (string line in lines)
            {
                string w = (line ?? "").Trim().ToLowerInvariant();
                if (w.Length == 0 || !seen.Add(w)) continue;
                if (ShouldKeepAcceptedEntry(w, minWordLen, sensitivity)) output.Add(w);
            }
            return output;
        }

        /// <summary>Однократная санитизация файла accepted.txt (миграция DefaultsV 10) по умолчанию
        /// в SettingsStore.Dir. Файл переписывается атомарно и ТОЛЬКО при изменении; ошибки I/O гасятся.
        /// Возвращает число удалённых записей (-1 — файла нет или чтение/запись не удались).</summary>
        public static int SanitizeAcceptedFile()
        {
            return SanitizeAcceptedFile(System.IO.Path.Combine(SettingsStore.Dir, "accepted.txt"), 3, 1.0);
        }

        /// <summary>Санитизация accepted.txt в SettingsStore.Dir с фактическими MinWordLen/Sensitivity.</summary>
        public static int SanitizeAcceptedFile(int minWordLen, double sensitivity)
        {
            return SanitizeAcceptedFile(System.IO.Path.Combine(SettingsStore.Dir, "accepted.txt"), minWordLen, sensitivity);
        }

        public static int SanitizeAcceptedFile(string path)
        {
            return SanitizeAcceptedFile(path, 3, 1.0);
        }

        /// <summary>Явный путь к accepted.txt; null/пустой путь или отсутствие файла — -1.</summary>
        public static int SanitizeAcceptedFile(string path, int minWordLen, double sensitivity)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return -1;
                string[] lines = System.IO.File.ReadAllLines(path);
                var original = new List<string>();
                for (int i = 0; i < lines.Length; i++)
                {
                    string w = lines[i].Trim().ToLowerInvariant();
                    if (w.Length > 0) original.Add(w);
                }
                List<string> kept = SanitizeAcceptedLines(lines, minWordLen, sensitivity);
                bool same = kept.Count == original.Count;
                for (int i = 0; same && i < kept.Count; i++)
                    if (kept[i] != original[i]) same = false;
                if (same) return 0;
                var sb = new StringBuilder();
                for (int i = 0; i < kept.Count; i++) sb.Append(kept[i]).Append(Environment.NewLine);
                string tmp = path + ".tmp";
                System.IO.File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                try
                {
                    System.IO.File.Replace(tmp, path, null);
                }
                catch (Exception)
                {
                    System.IO.File.Copy(tmp, path, true);
                    System.IO.File.Delete(tmp);
                }
                return original.Count - kept.Count;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>Ретро-флип одиночной буквы (§7): переворачивается, только если набранное —
        /// НЕ однобуквенное слово своего языка ('f'), а прочтение в языке цели — однобуквенное
        /// слово (а/и/в/к/о/с/у/я, a/i). «а», «в», 'a', 'i' как набраны — неприкосновенны.</summary>
        public static bool RetroFlipLetterOk(string typed, int typedLang, string target, int targetLang)
        {
            return typed != null && target != null && typed.Length == 1 && target.Length == 1 &&
                   typedLang >= 0 && targetLang >= 0 && typedLang != targetLang &&
                   LanguageTables.LangOf(typed) == typedLang && LanguageTables.LangOf(target) == targetLang &&
                   !WordDict.HasSingleLetterWord(typed, typedLang) &&
                   WordDict.HasSingleLetterWord(target, targetLang);
        }

        /// <summary>Глобальная пауза автоперевода (как Break в Caramba).</summary>
        public void ToggleAuto()
        {
            S.Paused = !S.Paused;
            // v1.4.1 (§25.1 п.2): снятие паузы немедленно сбрасывает сессионный лок
            if (!S.Paused) _manualSession.Unlock();
            bool paused = S.Paused;
            Defer(delegate
            {
                SettingsStore.Save(S, _storageDir);
                Apply(S); // обновит тултип трея и статус-карточку
                NotifyStateChanged();
            });
            FireInfo(paused ? "Автоисправление выключено" : "Автоисправление включено");
        }

        /// <summary>Можно ли откатить последнюю замену прямо сейчас: null — да, иначе причина
        /// ("nothing pending", "tail broken", "other window", "other focus", "stale").</summary>
        private string UndoBlockReason()
        {
            return UndoBlockReason(15000);
        }

        private string UndoBlockReason(int maxAgeMs)
        {
            if (!_undoPending) return "nothing pending";
            // хвост знает всё, что напечатано после замены (до 16 клавиш) —
            // откат корректен, пока хвост не «сломан» (Enter/переполнение)
            if (_undoTailBroken) return "tail broken";
            UpdateForeground();
            if (_undoHwnd != _fgHwnd) return "other window";
            // то же окно, но другой фокус ввода (второе поле формы) — откат уйдёт в чужое поле
            if (_undoFocus != IntPtr.Zero && _fgFocus != IntPtr.Zero && _undoFocus != _fgFocus) return "other focus";
            int age = unchecked(Environment.TickCount - _undoTick);
            if (age < 0 || age > maxAgeMs) return "stale";
            return null;
        }

        private static string UndoBlockMessage(string reason)
        {
            switch (reason)
            {
                case "tail broken": return "Слишком много набрано после";
                case "other window": return "Уже в другом окне";
                case "other focus": return "Уже в другом поле";
                case "stale": return "Слишком поздно";
                default: return "Нечего отменять";
            }
        }

        /// <summary>Отмена последней замены: вернуть исходное слово и раскладку.
        /// skipLearn — не писать в learned.txt («Возвращено: …»); restoreHeldCtrl — после
        /// инжекции вернуть KEYDOWN физически удержанного Ctrl (Ctrl+Z, InputMode == 0);
        /// maxAgeMs — окно жизни точки отката (UI — 30 с); fromUi/silentOnBlock — текст отказа
        /// для окна трея / тихий отказ.</summary>
        public void UndoLastConversion(bool skipLearn = false, bool restoreHeldCtrl = false, int maxAgeMs = 15000,
                                       bool fromUi = false, bool silentOnBlock = false)
        {
            string block = UndoBlockReason(maxAgeMs);
            if (block != null)
            {
                Log("undo skip: " + block);
                if (!silentOnBlock)
                    FireInfo(fromUi ? "Нельзя вернуть: текст или окно изменились" : UndoBlockMessage(block));
                return;
            }

            _autoRejectEligible = false;
            _undoPending = false;
            _noFlipUntil = Environment.TickCount + 5000;
            if (LastConversion != null) LastConversion.Undone = true;

            TextConverter.ReleaseModifiers();
            TextConverter.InjectMode = S.InputMode;
            TextConverter.FocusHwnd = _fgFocus != IntPtr.Zero ? _fgFocus : _fgHwnd;
            // префикс — буква ретро-флипа ('а␣' -> 'f␣'): её переворот держался только на слове
            int bs = _undoPrefixLen + _undoLen + _undoTail.Count; // _undoLen уже с досланным знаком (раньше force-flip считал его дважды и съедал символ перед словом)
            string restore = _undoPrefix + _undoText + _undoSepText +
                             (_undoTail.Count > 0 ? LayoutService.Render(_undoHkl, _undoTail) : "");
            Suppress(200);
            TextConverter.SendBackspaces(bs);
            TextConverter.SendUnicode(restore);
            _prevSingle = null;
            if (restore.EndsWith(" ")) _spaceAtCaretTick = Environment.TickCount; // 'слово␣' — перед кареткой пробел
            LayoutService.SwitchForegroundTo(_fgHwnd, _undoHkl);
            ExpectLayout(_undoHkl);
            VerifySwitch(_fgHwnd, _undoHkl);
            _gapActive = true; _gapHkl = _undoHkl; _gapBuf.Clear();
            _gapDeadline = Environment.TickCount + 550;
            ArmGapFlushTimer();
            ArmManualLock(); // v1.4.1 (§25.1 п.1): при LockAutoAfterManualSwitch
            // §24.2: ReleaseModifiers отпустил Ctrl логически — возвращаем удержанный физически,
            // иначе следующее Z при зажатом Ctrl впечатается голой 'z'/'я'
            if (restoreHeldCtrl && S.InputMode == 0 && (_physLCtrlDown || _physRCtrlDown))
                TextConverter.RestoreHeldControl(_physLCtrlDown, _physRCtrlDown);
            if (!skipLearn)
            {
                string learned = _undoText;
                Defer(delegate { RememberRejected(learned); RemoveAccepted(learned); }); // слово больше не автозаменяем
                if (LastConversion != null) LastConversion.AddedToStopList = true;
                FireInfo("Отменено: " + restore + " · больше не исправлять");
            }
            else
            {
                FireInfo("Возвращено: " + restore);
            }
            NotifyStateChanged();
        }

        /// <summary>Забыть изученные слова (accepted/rejected).</summary>
        public void ForgetAllWords()
        {
            _rejected.Clear();
            _accepted.Clear();
            try
            {
                System.IO.Directory.CreateDirectory(_storageDir);
                System.IO.File.WriteAllText(LearnedPath, "");
                System.IO.File.WriteAllText(AcceptedPath, "");
            }
            catch (Exception) { }
            FireInfo("Память слов очищена");
        }

        public void DoFixLastWord()
        {
            UpdateForeground();

            // каретка сразу после слова (после пробела ничего не нажимали) —
            // точный путь: backspace'ы + перенабор
            if (_keysSinceUndoPoint == 0 && _lastWord.Count > 0)
            {
                Log("fix-last-word: exact path");
                var word = new List<KeyRec>(_lastWord);
                if (!ForceConvertWord(word, _lastWordSepVk, _lastWordSepShift))
                    FireInfo("Раскладка уже верная");
                return;
            }

            // каретка уже ушла вперёд — выделяем слово слева от каретки
            // и конвертируем его как выделенный текст (сценарий «красное слово»:
            // клик сразу после слова → Ctrl+Space)
            Log("fix-last-word: select-left path (keysSince=" + _keysSinceUndoPoint + ")");
            TextConverter.InjectMode = S.InputMode;
            TextConverter.FocusHwnd = _fgFocus != IntPtr.Zero ? _fgFocus : _fgHwnd;
            // ТОЛЬКО SendInput (allowMessages=false): posted-комбинации модификаторов
            // чужие приложения обрабатывают нестабильно (WinUI-блокнот то выделяет,
            // то двигает каретку) — а без выделения copy/paste цепочка ломается.
            // Для стрелок это безопасно даже при блокировке SendInput.
            TextConverter.SendCombo(0x11, 0x10, 0x25, true, false);
            BeginFixSelection(true);
        }

        /// <summary>Break при нечего-отменять: детектор слово не сконвертировал, а юзер настаивает.
        /// Переворачиваем ПОСЛЕДНЕЕ НАБРАННОЕ слово: либо ещё не отправленное (буфер жив),
        /// либо только что завершённое — с точным учётом разделителя после него.
        /// Вслепую выделять текст левее каретки НЕЛЬЗЯ: выделение ловило 1-2 символа
        /// и переворачивало не то слово (жалобы 'sel: got 2 chars' ×5 подряд).
        /// false — свежего слова у каретки нет (плашку отказа показывает вызывающий).</summary>
        public bool ForceFlipLastWord()
        {
            UpdateForeground();
            // 1) каретка прямо после ещё не отправленного слова — буфер ещё жив
            if (_buf.Count >= 2)
            {
                Log("force-flip: current buffer (" + _buf.Count + " keys)");
                ForceConvertWord(_buf.Snapshot(), 0, false);
                _buf.Clear(); // флип живого буфера — буфер отработал
                return true;
            }
            // 2) слово только что завершилось, известен и разделитель после него,
            //    каретка стоит сразу за разделителем — точный переворот куском [слово+разд]
            if (_buf.Count == 0 && _lastWord.Count > 0 && _lastWordSepVk != 0 && _lastWordHwnd == _fgHwnd &&
                unchecked(Environment.TickCount - _lastWordAt) < 10000)
            {
                Log("force-flip: exact path (last word, sep=0x" + _lastWordSepVk.ToString("X") + (_lastWordSepShift ? "+shift" : "") + ")");
                ForceConvertWord(new List<KeyRec>(_lastWord), _lastWordSepVk, _lastWordSepShift);
                return true;
            }
            // 3) слово не найти точно — честный отказ вместо порчи текста
            Log("force-flip skip: no fresh word at caret");
            return false;
        }

        /// <summary>Безусловный переворот слова: cur -> лучший кандидат другой раскладки.
        /// trailSepVk — разделитель сразу после слова, уже дошедший до приложения:
        // его тоже стираем и перепечатываем (иначе переворот съедает пробел/запятую).
        /// Точка отката: повторный Break вернёт как было; пара запоминается в accepted.</summary>
        private bool ForceConvertWord(List<KeyRec> word, int trailSepVk, bool trailSepShift)
        {
            UpdateForeground();
            bool instantAutoReject = _undoPending && _undoFromAuto && !_undoTailBroken &&
                                     _keysSinceUndoPoint == 0 && UndoBlockReason() == null;
            string instantRejectText = _undoText;
            if (IsExcludedHere()) { Log("force-flip skip: excluded app"); return false; }
            List<IntPtr> layouts = LayoutService.GetLayouts();
            if (layouts.Count < 2) { Log("force-flip skip: one layout"); return false; }
            List<LayoutCandidate> cands = LayoutService.RenderAll(word, layouts);

            LayoutCandidate cur = null;
            foreach (LayoutCandidate c in cands) if (c.Hkl == _fgHkl) { cur = c; break; }
            if (cur == null || cur.Lang < 0) { Log("force-flip skip: cur unknown"); return false; }
            string curLow = cur.Text.ToLowerInvariant();
            bool wasRejected = _rejected.Contains(curLow);

            LayoutCandidate best = null;
            foreach (LayoutCandidate c in cands)
            {
                if (c.Hkl == _fgHkl || c.Lang < 0) continue;
                if (best == null || c.Score > best.Score) best = c;
            }
            if (best == null || best.Text == cur.Text) { Log("force-flip skip: no other reading"); return false; }

            // P2-5: правило хвостового знака-двойника и многоточия и в ручном флипе
            // ('ghbdtn,' -> 'привет,', 'ghbdtn...' -> 'привет...'; общий Engine.ApplyPunctTail, v1.3.1)
            string targetText = ApplyPunctTail(word, cur.Text, cur.Lang, best.Text, best.Lang);

            TextConverter.ReleaseModifiers();
            TextConverter.InjectMode = S.InputMode;
            TextConverter.FocusHwnd = _fgFocus != IntPtr.Zero ? _fgFocus : _fgHwnd;
            Log("force-flip: '" + cur.Text + "' -> '" + targetText + "'");
            _lastConvertInfo = "force '" + cur.Text + "' -> '" + targetText + "'";
            _lastConvertTick = Environment.TickCount;
            // осознанный Break сильнее прошлых отказов: слово возвращаем в строй
            // (иначе один случайный откат блокировал слово НАВСЕГДА — и авто,
            // и ручной переворот; бой 27.09 23:20: 'free' не получить никаким путём).
            // Если юзер снова отменит — undo положит его в rejected обратно
            if (wasRejected)
            {
                RemoveRejected(curLow);
                Log("force-flip: unrejected '" + curLow + "'");
            }

            Suppress(200);
            // хвост-разделитель после слова уже в тексте приложения — стираем вместе
            // со словом и перепечатываем (иначе переворот съедает пробел/запятую)
            int trailLen = trailSepVk != 0 ? 1 : 0;
            // знак после слова — в раскладке цели, как и при авто-замене ('ghbdtn/' -> 'привет.');
            // откат вернёт набранный (_undoSepText ниже)
            string trailTyped = trailSepVk != 0 ? RenderKeyChar(trailSepVk, _fgHkl, trailSepShift) : "";
            string trailSent = SepInLayout(trailSepVk, trailSepShift, best.Hkl, trailTyped);
            TextConverter.SendBackspaces(word.Count + trailLen);
            TextConverter.SendUnicode(targetText);
            if (trailSent.Length > 0)
                TextConverter.SendUnicode(trailSent);
            if (trailSepVk == 0x20) _spaceAtCaretTick = Environment.TickCount; // перепечатанный пробел — перед кареткой
            // раскладку переключаем только при перевороте СЛОВА: одиночная буква
            // ('А'->'F' в «F8») — правка одного символа, юзер продолжает в своём языке
            if (word.Count > 1)
            {
                LayoutService.SwitchForegroundTo(_fgHwnd, best.Hkl);
                ExpectLayout(best.Hkl);
                VerifySwitch(_fgHwnd, best.Hkl);
                _gapActive = true; _gapHkl = best.Hkl; _gapBuf.Clear();
                _gapDeadline = Environment.TickCount + 550;
                ArmGapFlushTimer();
            }

            // точка отката: повторный Break вернёт исходное слово + разделитель;
            // отмена занесёт его в rejected — «самообучение» в обратную сторону
            _undoPending = true;
            _undoFromAuto = false;
            _autoRejectEligible = false;
            _undoText = cur.Text;
            _undoLen = targetText.Length + trailSent.Length; // всё напечатанное: слово + перепечатанный знак
            _undoPrefix = ""; _undoPrefixLen = 0; // force-flip ретро-букву не трогает
            _prevSingle = null;
            _undoSepText = trailTyped; // вернуть знак как набран
            _undoHkl = cur.Hkl;
            _undoHwnd = _fgHwnd;
            _undoFocus = _fgFocus;
            _undoTick = Environment.TickCount;
            _keysSinceUndoPoint = 0;
            _undoTail.Clear();
            _undoTailBroken = false;
            _lastWord = new List<KeyRec>(word);
            _lastWordAt = _undoTick;
            _lastWordHwnd = _fgHwnd;
            _lastWordSepVk = trailSepVk;
            _lastWordSepShift = trailSepShift;
            LastConversion = new OpenSwitcher.Core.LastConversion(cur.Text, targetText, cur.Text.ToLowerInvariant(), true, false);
            NotifyStateChanged();

            if (instantAutoReject)
            {
                string rejectedFlip = instantRejectText;
                _noFlipUntil = Environment.TickCount + 5000;
                Defer(delegate { RememberRejected(rejectedFlip); RemoveAccepted(rejectedFlip); });
                FireInfo("Отменено: " + rejectedFlip + " · больше не исправлять");
            }

            // самообучение безопасное + P2-5/v1.4.2 защита RU->EN в RememberAccepted (минимум 3 буквы цели)
            string toCore = LanguageTables.LettersOnly(targetText);
            bool canLearnAccepted = (cur.Lang == 1) ||
                (toCore.Length >= 3 && !LanguageTables.PossibleWord(cur.Text, 0) && WordDict.HasCore(toCore, 1));
            if (!instantAutoReject && canLearnAccepted && cur.Text.Length >= 2 && cur.Text == LanguageTables.LettersOnly(cur.Text) &&
                !WordDict.Has(cur.Text, cur.Lang))
            {
                string learned = cur.Text.ToLowerInvariant();
                Defer(delegate { RememberAccepted(learned); });
                FireInfo("Заучено: " + cur.Text + " → " + targetText);
            }
            return true;
        }

        // --- двухфазная конвертация выделенного текста ---
        // Фаза 1 (в хуке): только Ctrl+C и выход. Фаза 2 (таймер, вне хука): чтение
        // буфера, конвертация, вставка. Иначе инжектированный Ctrl+C не успевает
        // отработать, в буфере остаётся СТАРЫЙ текст и он вставится поверх выделения.

        private System.Windows.Forms.Timer _selTimer;
        private IntPtr _selFgHwnd;
        private IntPtr _selFocusHwnd;        // окно с фокусом ввода — ему шлём WM_COPY/WM_PASTE
        private int _selTries;
        private int _selPhase;               // 0 = ждём отпускания модификаторов, 1 = ждём буфер
        private bool _selFromFixWord;        // выделение слева от каретки (Ctrl+Space) — с ретраем
        private bool _selRetried;
        private int _selMethod;              // чем копировали: 0 = wm_copy, 1 = Ctrl+C инжекция
        private string _selBaseline;         // буфер до Ctrl+C
        private int _selResendVk;            // разделитель, проглоченный ради паст-конверта (0 = нет)
        private bool _selResendShift;        // ...и его Shift (досылается после вставки)
        private string _selExpect;           // ожидаемое слово паст-конверта (null = sel-флоу без сверки: ручное выделение)
        private uint _selBaseSeq;            // sequence number буфера до Ctrl+C
        private int _lastRealKeyDownTick;    // тик последнего РЕАЛЬНОГО keyDown (хук, без модификаторов)
        private int _selStartRealKeyTick;    // тик триггера sel-флоу: расхождение = юзер печатает
        /// <summary>Юзер ввёл что-то во время sel-флоу: нажал клавишу (тик
        /// разошёлся) ИЛИ кликнул мышью (клик замещает выделение так же, как
        /// удар клавиши — мак-гвард считает мышь в inputSeq, тут паритет через
        /// GetAsyncKeyState LSB «нажата после прошлого вызова»; flush в
        /// BeginFixSelection отсекает клики ДО флоу). Клик в окне флоу сдвинул
        /// бы каретку/заменил выделение — вставка и cleanup отменяются.</summary>
        private bool SelUserInputDetected()
        {
            if (_lastRealKeyDownTick != _selStartRealKeyTick) return true;
            return (Native.GetAsyncKeyState(0x01) & 0x8001) != 0 ||   // VK_LBUTTON
                   (Native.GetAsyncKeyState(0x02) & 0x8001) != 0;     // VK_RBUTTON
        }

        public void BeginFixSelection()
        {
            BeginFixSelection(false);
        }

        public void BeginFixSelection(bool fromFixWord)
        {
            UpdateForeground();
            _selFgHwnd = _fgHwnd;
            _selFocusHwnd = _fgFocus != IntPtr.Zero ? _fgFocus : _fgHwnd;
            _selFromFixWord = fromFixWord;
            _selRetried = false;
            _selExpect = null;
            _selResendVk = 0;      // stale-сепаратор прошлого флоу не должен утекать
            _selResendShift = false; // (аудит 06.11, дефект 3: прерванный paste-флоу оставлял vk жить)
            _selStartRealKeyTick = _lastRealKeyDownTick; // триггер уже учтён хуком (keyDown до OnKeyDown)
            Native.GetAsyncKeyState(0x01); // flush «была нажата после прошлого вызова» для кнопок мыши:
            Native.GetAsyncKeyState(0x02); // дальше LSB ловит только клики ВНУТРИ флоу (SelUserInputDetected)
            if (_clipTimer != null && _pendingClipRestoreText != null)
            {
                _selBaseline = _pendingClipRestoreText;
                _clipTimer.Stop();
                _clipTimer.Dispose();
                _clipTimer = null;
            }
            else
            {
                _selBaseline = TextConverter.GetClipboardTextOnce();
            }
            _selBaseSeq = Native.GetClipboardSequenceNumber();
            _selPhase = 0;
            _selTries = 0;
            RestartSelTimer();
            Log("sel: started (baseline " + (_selBaseline != null ? _selBaseline.Length + " ch" : "empty") + ")");
        }

        private void StopSelTimer()
        {
            if (_selTimer != null) { _selTimer.Stop(); _selTimer.Dispose(); _selTimer = null; }
        }

        /// <summary>Перезапуск опроса буфера. Обязателен после каждого fallback-шага:
        /// раньше таймер уничтожался ДО fallback-веток, и цепочка
        /// wm_copy -> Ctrl+C -> ретрай умирала молча (Shift+Break не работал вовсе).</summary>
        private void RestartSelTimer()
        {
            StopSelTimer();
            _selTimer = new System.Windows.Forms.Timer();
            _selTimer.Interval = 60;
            _selTimer.Tick += SelPollTick;
            _selTimer.Start();
        }

        // буквенное сочетание шлём ТОЛЬКО SendInput (allowMessages=false):
        // posted Ctrl+C без обновлённого key-state чужое приложение может
        // прочитать как букву 'c' поверх выделения
        private void SelCopyByCtrlC()
        {
            TextConverter.ReleaseModifiers();
            TextConverter.InjectMode = S.InputMode;
            TextConverter.FocusHwnd = _selFocusHwnd;
            TextConverter.SendCombo(0x11, 0, 0x43, false, false);
        }

        private static string WindowClassOf(IntPtr hwnd)
        {
            var sb = new System.Text.StringBuilder(64);
            return Native.GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
        }

        /// <summary>Гашение выделения, созданного ДВИЖКОМ (fix-word/paste-конверт).
        /// Ctrl+Shift+Left выделяет слева от каретки: VK_RIGHT схлопывает выделение
        /// в его конец = исходная позиция каретки (голый LEFT/отсутствие гашения
        /// смещали каретку/оставляли выделение съедать следующий удар юзера —
        /// мак-бой 02:08/03:02 06.11, вин-паритет). Выделение юзера не трогаем.</summary>
        private void SelDeselectOurs()
        {
            if (!_selFromFixWord && _selExpect == null) return; // выделение юзера — его собственность
            TextConverter.ReleaseModifiers();
            TextConverter.InjectMode = S.InputMode;
            TextConverter.FocusHwnd = _selFocusHwnd;
            TextConverter.SendCombo(0, 0, 0x27, true, false); // VK_RIGHT (extended)
        }

        /// <summary>Досыл разделителя, проглоченного ради паст-конверта: на отказе
        /// слова обязаны НЕ склеиваться. Чистит состояние (stale-пробел в следующий
        /// sel-флоу — баг: sep жил в поле и после отказа).</summary>
        private void SelResendSeparator()
        {
            if (_selResendVk == 0) return;
            TextConverter.InjectMode = S.InputMode;
            TextConverter.FocusHwnd = _selFocusHwnd;
            // БЫЛО SendKey(vk, _selResendShift): Shift уходил в параметр extended —
            // '?' (Shift+/) пересылался как '/' без шифта
            TextConverter.SendKey(_selResendVk, false, _selResendShift);
            Log("sel: resent sep vk=0x" + _selResendVk.ToString("X") + " (refusal path)");
            _selResendVk = 0;
        }

        /// <summary>Сверка скопированного с ожидаемым словом паст-конверта.
        /// null-ожидание = ручное выделение (сверять не с чем). Чистая функция для SelfTest.</summary>
        public static bool SelMatchesExpect(string text, string expect)
        {
            if (expect == null) return true;
            if (text == null) return false;
            return text.Contains(expect);
        }

        private void SelPollTick(object sender, EventArgs e)
        {
            if (_selPhase == 0)
            {
                // ждём, пока юзер отпустит модификаторы хоткея (иначе будет
                // Ctrl+Shift+C вместо Ctrl+C — «копирование форматирования»)
                bool shift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;
                bool ctrl = (Native.GetAsyncKeyState(0x11) & 0x8000) != 0;
                bool alt = (Native.GetAsyncKeyState(0x12) & 0x8000) != 0;
                bool win = (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
                _selTries++;
                if ((shift || ctrl || alt || win) && _selTries < 10) return; // до ~0.6 c
                TextConverter.ReleaseModifiers();
                _selPhase = 1;
                _selTries = 0;
                // сначала WM_COPY (не блокируется HIPS); не сработает — перейдём на Ctrl+C.
                // Хромиум-окна (Chrome_WidgetWin_1: Opera/Chrome/Edge/Electron) WM_COPY
                // не обрабатывают никогда — начинаем сразу с Ctrl+C, иначе каждое
                // исправление в браузере сгорает ~0.4 с на заведомо мёртвую попытку
                if (WindowClassOf(_selFocusHwnd) == "Chrome_WidgetWin_1")
                {
                    _selMethod = 1;
                    SelCopyByCtrlC();
                    RestartSelTimer();
                    Log("sel: chromium -> ctrl+c directly");
                    return;
                }
                _selMethod = 0;
                Native.PostMessage(_selFocusHwnd, Native.WM_COPY, IntPtr.Zero, IntPtr.Zero);
                Log("sel: wm_copy sent");
                return;
            }

            string text = TextConverter.GetClipboardTextOnce();
            bool seqChanged = Native.GetClipboardSequenceNumber() != _selBaseSeq;
            _selTries++;
            bool isNew = !string.IsNullOrEmpty(text) && (seqChanged || text != _selBaseline);
            // wm_copy либо отвечает за пару тиков, либо никогда (хромиум) —
            // на мёртвую попытку тратим не больше ~0.4 с; Ctrl+C-инжекции даём ~1.2 с
            int maxTries = _selMethod == 0 ? 7 : 20;
            if (!isNew && _selTries < maxTries) return;
            StopSelTimer(); // опрос завершён (успех или срок); fallback-ветки перезапустят

            if (string.IsNullOrEmpty(text) || !seqChanged)
            {
                // цепочка копирования: wm_copy -> Ctrl+C (инжекция) -> расширить до 2 слов -> сдаёмся
                if (_selMethod == 0)
                {
                    _selMethod = 1; // fallback: инжекция Ctrl+C
                    _selTries = 0;
                    SelCopyByCtrlC();
                    RestartSelTimer();
                    Log("sel: wm_copy failed -> ctrl+c injection");
                    return;
                }
                if (_selFromFixWord && !_selRetried)
                {
                    _selRetried = true;
                    _selPhase = 0;
                    _selTries = 0;
                    _selMethod = 0;
                    TextConverter.InjectMode = S.InputMode;
                    TextConverter.FocusHwnd = _selFocusHwnd;
                    // как и первая попытка — только SendInput (posted-комбо нестабильны)
                    TextConverter.SendCombo(0x11, 0x10, 0x25, true, false);
                    TextConverter.SendCombo(0x11, 0x10, 0x25, true, false);
                    RestartSelTimer();
                    Log("sel: retry with 2 words left");
                    return;
                }
                // буфер не обновился — выделение не скопировалось; вставлять старьё нельзя
                Log("sel: no new clipboard (seqChanged=" + seqChanged + ")");
                if (!SelUserInputDetected())
                {
                    SelDeselectOurs();     // висящее выделение движка съест следующий удар юзера
                    SelResendSeparator();  // проглоченный сепаратор возвращаем — слова не склеиваются
                }
                else
                {
                    // юзер печатает: его удар уже заменил выделение — Right сдвинул бы
                    // его каретку, сепаратор воткнулся бы в живой ввод (мак-бой 02:08)
                    Log("sel: refuse cleanup skipped — юзер печатает, клавиш не шлю");
                }
                FireInfo("Не удалось скопировать выделение в этом приложении");
                return;
            }
            Log("sel: got " + text.Length + " chars (method=" + (_selMethod == 0 ? "wm_copy" : "ctrl+c") + ")");

            // ЮЗЕР ПЕЧАТАЕТ ВО ВРЕМЯ ФЛОУ: его удар заменил выделение (слово уже
            // съедено этим ударом) — вставлять НЕЛЬЗЯ (воткнётся в чужое место),
            // гасить/досылять НЕЛЬЗЯ (каретка уже его). Мак-паритет seq-гварда.
            if (SelUserInputDetected())
            {
                Log("sel REFUSED: юзер печатает во время конверта — вставку и клавиши отменяю");
                FireInfo("Печатаешь — конвертация отменена");
                _selExpect = null;
                return;
            }

            // сверка с ожидаемым словом (паст-конверт): гонка печати/реплей поля даёт
            // чужой текст в выделении — конвертить и вставлять его НЕЛЬЗЯ
            if (!SelMatchesExpect(text, _selExpect))
            {
                Log("sel REFUSED: выделение '" + (text.Length > 16 ? text.Substring(0, 16) : text)
                    + "' != ожидаемому '" + _selExpect + "' — отмена, каретка на месте");
                SelDeselectOurs();
                SelResendSeparator();
                FireInfo("Слово не удержалось в выделении — повтори");
                _selExpect = null;
                return;
            }
            _selExpect = null; // сверено (или ручной sel-флоу без ожидания)

            int lang = LanguageTables.LangOf(LanguageTables.LettersOnly(text));
            if (lang < 0)
            {
                Log("sel: lang unknown");
                if (!SelUserInputDetected())
                {
                    SelDeselectOurs();
                    SelResendSeparator();
                }
                FireInfo("Не удалось определить язык");
                return;
            }
            string converted = CharMaps.MapText(text, lang == 1);
            TextConverter.SetClipboardTextSafe(converted);
            // вставляем тем же способом, которым удалось скопировать
            if (_selMethod == 1)
            {
                TextConverter.ReleaseModifiers();
                TextConverter.InjectMode = S.InputMode;
                TextConverter.FocusHwnd = _selFocusHwnd;
                TextConverter.SendCombo(0x11, 0, 0x56, false, false); // Ctrl+V (только SendInput)
            }
            else
            {
                Native.PostMessage(_selFocusHwnd, Native.WM_PASTE, IntPtr.Zero, IntPtr.Zero);
            }
            Log("sel: pasted converted (" + lang + ", method=" + (_selMethod == 0 ? "wm" : "inj") + ")");
            _lastConvertInfo = "sel '" + text + "' -> '" + converted + "'";
            _lastConvertTick = Environment.TickCount;
            // досыл разделителя, проглоченного ради паст-конверта (PasteConvertApps)
            if (_selResendVk != 0)
            {
                TextConverter.InjectMode = S.InputMode;
                TextConverter.FocusHwnd = _selFocusHwnd;
                // Shift — третьим аргументом (2-арг overload принимает extended, не шифт)
                TextConverter.SendKey(_selResendVk, false, _selResendShift);
                Log("sel: resent sep vk=0x" + _selResendVk.ToString("X"));
                _selResendVk = 0;
            }

            // самообучение (Ctrl+Space / Break-flip): P2-5/v1.4.2 защита RU->EN в RememberAccepted (минимум 3 буквы цели)
            string convCore = LanguageTables.LettersOnly(converted);
            bool canLearnSel = (lang == 1) || (convCore.Length >= 3 && !LanguageTables.PossibleWord(text, 0) && WordDict.HasCore(convCore, 1));
            if (_selFromFixWord && canLearnSel && text.Length >= S.MinWordLen && text.Length <= 24 &&
                text == LanguageTables.LettersOnly(text) && !WordDict.Has(text, lang))
            {
                string learnedSel = text.ToLowerInvariant();
                Defer(delegate { RememberAccepted(learnedSel); });
            }

            IntPtr target = LayoutService.FindLayoutByLang(lang == 1 ? 0 : 1);
            if (target != IntPtr.Zero)
            {
                LayoutService.SwitchForegroundTo(_selFgHwnd, target);
                ExpectLayout(target);
                VerifySwitch(_selFgHwnd, target);
                _gapActive = true; _gapHkl = target; _gapBuf.Clear();
                _gapDeadline = Environment.TickCount + 550;
                ArmGapFlushTimer();
            }
            ArmManualLock(); // v1.4.1 (§25.1 п.1): при LockAutoAfterManualSwitch

            // P0-5: восстанавливаем ИСХОДНЫЙ _selBaseline, а не text (выделенное слово)!
            if (S.RestoreClipboard && _selBaseline != null) ScheduleClipboardRestore(_selBaseline);

            if (converted != text)
            {
                FireConverted(text, converted);
                // §24.4 п.2: однострочное выделение <= 60 символов — в карточку трея (без отката)
                if (text.Length <= 60 && text.IndexOf('\n') < 0 && text.IndexOf('\r') < 0)
                {
                    string selTrim = text.Trim();
                    bool singleWord = selTrim.Length > 0;
                    for (int wi = 0; wi < selTrim.Length && singleWord; wi++)
                        if (char.IsWhiteSpace(selTrim[wi])) singleWord = false;
                    LastConversion = new OpenSwitcher.Core.LastConversion(text, converted,
                        singleWord ? selTrim.ToLowerInvariant() : null, false, false);
                    NotifyStateChanged();
                }
            }
            else FireInfo("Раскладка уже верная");
        }

        private System.Windows.Forms.Timer _clipTimer;
        private string _pendingClipRestoreText;
        private uint _pendingClipRestoreSeq;

        private void ScheduleClipboardRestore(string original)
        {
            if (_clipTimer != null) { _clipTimer.Stop(); _clipTimer.Dispose(); }
            _pendingClipRestoreText = original;
            _pendingClipRestoreSeq = Native.GetClipboardSequenceNumber();
            _clipTimer = new System.Windows.Forms.Timer();
            _clipTimer.Interval = 800;
            _clipTimer.Tick += delegate
            {
                _clipTimer.Stop();
                _clipTimer.Dispose();
                _clipTimer = null;
                if (_pendingClipRestoreText != null && Native.GetClipboardSequenceNumber() == _pendingClipRestoreSeq)
                {
                    TextConverter.SetClipboardTextSafe(_pendingClipRestoreText);
                }
                _pendingClipRestoreText = null;
            };
            _clipTimer.Start();
        }

        public void SwitchToOtherLayout()
        {
            UpdateForeground();
            _prevSingle = null;
            List<IntPtr> layouts = LayoutService.GetLayouts();
            IntPtr other = IntPtr.Zero;
            foreach (IntPtr hkl in layouts)
                if (hkl != _fgHkl) { other = hkl; break; }
            if (other == IntPtr.Zero) return;

            // имя целевой раскладки для попапа
            var probe = new List<KeyRec>();
            probe.Add(new KeyRec(0x41, false, false));
            string sample = LayoutService.Render(other, probe);
            string name = LanguageTables.LangOf(sample) == 0 ? "РУС" : "ENG";
            LayoutService.SwitchForegroundTo(_fgHwnd, other);
            ExpectLayout(other);
            ArmManualLock(); // v1.4.1 (§25.1 п.1): при LockAutoAfterManualSwitch
            // компенсация лага: буквы в просвете доставим в целевой раскладке
            _gapActive = true; _gapHkl = other; _gapBuf.Clear();
            _gapDeadline = Environment.TickCount + 800;
            ArmGapFlushTimer();
            FireInfo("Раскладка: " + name);
        }

        // ------------------------------------------------------------------ Вспомогательное

        private void Suppress(int ms)
        {
            int until = Environment.TickCount + ms;
            if (until > _suppressUntil) _suppressUntil = until;
        }

        /// <summary>Точка экрана возле каретки ввода (для всплывашки).</summary>
        public System.Drawing.Point CaretPoint()
        {
            uint pid;
            uint tid = Native.GetWindowThreadProcessId(_fgHwnd, out pid);
            var gti = new Native.GUITHREADINFO();
            gti.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.GUITHREADINFO));
            if (tid != 0 && Native.GetGUIThreadInfo(tid, ref gti) && gti.hwndCaret != IntPtr.Zero)
            {
                var p = new Native.POINT();
                p.X = gti.rcCaret.Left;
                p.Y = gti.rcCaret.Bottom;
                if (Native.ClientToScreen(gti.hwndCaret, ref p))
                    return new System.Drawing.Point(p.X, p.Y);
            }
            if (gti.hwndFocus != IntPtr.Zero)
            {
                var p2 = new Native.POINT();
                p2.X = gti.rcCaret.Left;
                p2.Y = gti.rcCaret.Bottom;
                if (Native.ClientToScreen(gti.hwndFocus, ref p2))
                    return new System.Drawing.Point(p2.X, p2.Y);
            }
            return Cursor.Position;
        }


        // ------------------------------------------------------------------ v1.4.0: публичный UI API (§24.4)

        /// <summary>Уведомить UI (StateChanged) на UI-потоке вне колбэков хуков.</summary>
        private void NotifyStateChanged()
        {
            Defer(delegate
            {
                var d = StateChanged;
                if (d != null) d();
            });
        }

        /// <summary>Основной ключ (имя процесса с .exe) последнего внешнего окна.</summary>
        public string LastExternalAppName
        {
            get
            {
                if (!string.IsNullOrEmpty(_lastExternalProc)) return _lastExternalProc;
                // v1.4.1 (§25.1 п.7): до первого внешнего окна не показываем собственный процесс
                return IsOwnOrTrayHwnd(_fgHwnd) ? "" : (_fgProc ?? "");
            }
        }

        private static string NormalizeAppKey(string s)
        {
            return (s ?? "").Trim().ToLowerInvariant();
        }

        private static List<string> ParseExclusions(string raw)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(raw)) return list;
            foreach (string part in raw.ToLowerInvariant().Split(new[] { ',', ';' }))
            {
                string p = part.Trim();
                if (p.Length > 0 && !list.Contains(p)) list.Add(p);
            }
            return list;
        }

        public bool IsAppExcluded(string procName)
        {
            string key = NormalizeAppKey(procName);
            if (key.Length == 0) return false;
            return ParseExclusions(S.Exclusions).Contains(key);
        }

        public void SetAppExcluded(string procName, bool excluded)
        {
            string key = NormalizeAppKey(procName);
            if (key.Length == 0) return;
            List<string> list = ParseExclusions(S.Exclusions);
            list.Remove(key);
            if (excluded) list.Add(key);
            S.Exclusions = string.Join(",", list.ToArray());
            SettingsStore.Save(S, _storageDir);
            Apply(S);
            NotifyStateChanged();
        }

        public bool IsLastExternalAppExcluded()
        {
            return IsAppExcluded(LastExternalAppName);
        }

        /// <summary>Переключает исключение последнего внешнего приложения; возвращает новое
        /// состояние (true — автозамена в нём выключена).</summary>
        public bool ToggleLastExternalAppExclusion()
        {
            string key = NormalizeAppKey(LastExternalAppName);
            if (key.Length == 0) return false;
            bool next = !IsAppExcluded(key);
            SetAppExcluded(key, next);
            return next;
        }

        /// <summary>Отсортированная копия личного стоп-словаря (learned.txt).</summary>
        public List<string> GetRejectedWords()
        {
            var list = new List<string>(_rejected);
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        public void AddRejectedWord(string word)
        {
            string w = (word ?? "").Trim().ToLowerInvariant();
            if (w.Length == 0) return;
            _rejected.Add(w);
            _accepted.Remove(w);
            WriteLearnedFiles(true);
            NotifyStateChanged();
        }

        public void RemoveRejectedWord(string word)
        {
            string w = (word ?? "").Trim().ToLowerInvariant();
            if (w.Length == 0) return;
            if (_rejected.Remove(w)) WriteLearnedFiles(false);
            NotifyStateChanged();
        }

        /// <summary>Синхронная атомарная перезапись learned.txt (и accepted.txt) в _storageDir.</summary>
        private void WriteLearnedFiles(bool withAccepted)
        {
            try
            {
                System.IO.Directory.CreateDirectory(_storageDir);
                WriteAllLinesAtomic(LearnedPath, GetRejectedWords());
                if (withAccepted)
                {
                    var acc = new List<string>(_accepted);
                    acc.Sort(StringComparer.Ordinal);
                    WriteAllLinesAtomic(AcceptedPath, acc);
                }
            }
            catch (Exception) { }
        }

        private static void WriteAllLinesAtomic(string path, List<string> lines)
        {
            string tmp = path + ".tmp";
            System.IO.File.WriteAllLines(tmp, lines.ToArray());
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
            System.IO.File.Move(tmp, path);
        }

        /// <summary>«↩ Вернуть» в окне трея. Вызывать ДО TrayPopupForm.Hide(), пока окно трея
        /// владеет правом перевода фокуса: возвращает фокус в окно отката, через ~70 мс
        /// откатывает текст и раскладку без записи в learned.txt.</summary>
        public void UndoRecentFromUi()
        {
            RefocusUndoWindow();
            RunAfter(70, delegate { UndoLastConversion(true, false, 30000, true, false); });
        }

        /// <summary>«+ В словарь»: слово всегда уходит в стоп-словарь; если точка отката ещё
        /// жива (≤ 30 с) — дополнительно тихо откатывает текст и раскладку. Вызывать до Hide().</summary>
        public void BanRecentWordFromUi()
        {
            LastConversion lc = LastConversion;
            if (lc == null || string.IsNullOrEmpty(lc.WordToBan)) return;
            AddRejectedWord(lc.WordToBan);
            lc.AddedToStopList = true;
            NotifyStateChanged();
            if (!lc.CanUndo || lc.Undone) return;
            int age = unchecked(Environment.TickCount - _undoTick);
            if (!_undoPending || _undoTailBroken || age < 0 || age > 30000 || _undoHwnd == IntPtr.Zero ||
                !Native.IsWindow(_undoHwnd))
                return;
            RefocusUndoWindow();
            RunAfter(70, delegate { UndoLastConversion(true, false, 30000, true, true); });
        }

        private void RefocusUndoWindow()
        {
            if (_undoPending && _undoHwnd != IntPtr.Zero && Native.IsWindow(_undoHwnd))
                Native.SetForegroundWindow(_undoHwnd);
        }

        /// <summary>Однократный WinForms-таймер (UI-поток).</summary>
        private static void RunAfter(int ms, Action action)
        {
            var t = new System.Windows.Forms.Timer { Interval = Math.Max(1, ms) };
            t.Tick += delegate
            {
                t.Stop();
                t.Dispose();
                try { action(); }
                catch (Exception) { }
            };
            t.Start();
        }

        private IntPtr ExternalTargetHwnd()
        {
            if (_lastExternalHwnd != IntPtr.Zero && Native.IsWindow(_lastExternalHwnd)) return _lastExternalHwnd;
            return _fgHwnd;
        }

        /// <summary>Язык раскладки последнего внешнего окна: 0 = РУС, 1 = ENG, -1 = неизвестно.</summary>
        public int GetExternalLayoutLang()
        {
            IntPtr hwnd = ExternalTargetHwnd();
            IntPtr hkl = LayoutService.GetForegroundHkl(hwnd);
            if (hkl == IntPtr.Zero) return -1;
            var probe = new List<KeyRec>();
            probe.Add(new KeyRec(0x41, false, false));
            return LanguageTables.LangOf(LayoutService.Render(hkl, probe));
        }

        /// <summary>Явное переключение раскладки из окна трея (0 = РУС, 1 = ENG) — для последнего
        /// внешнего окна, без закрытия окна трея; повторный StateChanged через ~80 мс.</summary>
        public void SwitchLayoutExplicit(int lang)
        {
            IntPtr target = LayoutService.FindLayoutByLang(lang);
            if (target == IntPtr.Zero)
            {
                FireInfo(lang == 0 ? "Русская раскладка не найдена" : "Английская раскладка не найдена");
                return;
            }
            IntPtr hwnd = ExternalTargetHwnd();
            LayoutService.SwitchForegroundTo(hwnd, target);
            if (hwnd == _fgHwnd) ExpectLayout(target);
            _noFlipUntil = Environment.TickCount + 450;
            ArmManualLock(); // v1.4.1 (§25.1 п.1): при LockAutoAfterManualSwitch
            NotifyStateChanged();
            RunAfter(80, delegate { NotifyStateChanged(); });
        }

        /// <summary>Сброс к заводским настройкам: learned.txt, accepted.txt и Exclusions сохраняются.</summary>
        public void ResetSettingsToDefaults()
        {
            Settings cur = S;
            var d = new Settings();
            d.Exclusions = cur.Exclusions;
            d.DefaultsV = cur.DefaultsV;
            if (_manageAutostart && cur.StartWithWindows != d.StartWithWindows)
                OpenSwitcher.Program.SetAutostart(d.StartWithWindows);
            SettingsStore.Save(d, _storageDir);
            Apply(d);
            NotifyStateChanged();
        }

        // отложенная очередь: хук не должен заниматься плашками/файлами/сохранением,
        // иначе Windows режет события клавиатуры («работает через раз»)
        private readonly Queue<Action> _deferred = new Queue<Action>();
        private System.Windows.Forms.Timer _deferTimer;

        private void Defer(Action action)
        {
            _deferred.Enqueue(action);
            if (_deferTimer == null)
            {
                _deferTimer = new System.Windows.Forms.Timer { Interval = 50 };
                _deferTimer.Tick += delegate { FlushDeferred(); };
                _deferTimer.Start();
            }
        }

        /// <summary>Немедленно выполнить отложенную очередь (Dispose, SelfTest).</summary>
        public void FlushDeferred()
        {
            while (_deferred.Count > 0)
            {
                Action a = _deferred.Dequeue();
                try { a(); }
                catch (Exception) { }
            }
        }

        /// <summary>SelfTest (installHooks == false): детерминированно задать последнее внешнее
        /// приложение для LastExternalAppName / ToggleLastExternalAppExclusion. Пустое — сброс.</summary>
        public void SetLastExternalAppForTesting(string procName)
        {
            _lastExternalProc = (procName ?? "").Trim();
            _lastExternalHwnd = IntPtr.Zero;
        }

        private void FireConverted(string oldText, string newText)
        {
            string o = oldText, n = newText;
            Defer(delegate
            {
                var d = Converted;
                if (d != null) d(o, n);
            });
        }

        private void FireInfo(string msg)
        {
            Defer(delegate
            {
                var d = Info;
                if (d != null) d(msg);
            });
        }

        // --- диагностика: журнал решений (пишется вне хука) ---
        private readonly List<string> _logBuf = new List<string>();

        private void Log(string line)
        {
            // журнал ведётся только в режиме разработчика (настройка DevLog):
            // для открытой версии — никаких записей о нажатиях пользователя
            if (!S.DevLog) return;
            _logBuf.Add(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + line);
            Defer(FlushLog);
        }

        private void FlushLog()
        {
            if (_logBuf.Count == 0) return;
            try
            {
                System.IO.Directory.CreateDirectory(_storageDir);
                string p = System.IO.Path.Combine(_storageDir, "log.txt");
                if (System.IO.File.Exists(p) && new System.IO.FileInfo(p).Length > 2 * 1024 * 1024)
                    System.IO.File.WriteAllText(p, "");
                System.IO.File.AppendAllLines(p, _logBuf);
            }
            catch (Exception) { }
            _logBuf.Clear();
        }
    }
}
