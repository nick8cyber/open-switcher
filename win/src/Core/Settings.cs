using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace OpenSwitcher.Core
{
    /// <summary>Биты модификаторов для хоткеев.</summary>
    public static class HK
    {
        public const int CTRL = 1;
        public const int SHIFT = 2;
        public const int ALT = 4;
        public const int WIN = 8;
    }

    public class Settings
    {
        // --- автоправка (по умолчанию ВКЛ — как в Punto/Caramba; ручные хоткеи работают всегда) ---
        public bool FixOnEnter = true;            // проверять слово при голом Enter (как в Punto)
        public bool AutoConvertOnWordEnd = true;  // проверять слово при пробеле / знаке препинания
        public int MinWordLen = 3;
        public double Sensitivity = 1.0;          // 0.7 низкая / 1.0 средняя / 1.5 высокая

        // --- хоткеи ---
        public int HotUndoVk = 0x13;               // Break — отмена последней автозамены
        public int HotUndoMods = 0;
        public int HotFixWordVk = 0x20;            // Ctrl+Space
        public int HotFixWordMods = HK.CTRL;
        public int HotFixSelVk = 0x13;             // Shift+Break — как в Caramba
        public int HotFixSelMods = HK.SHIFT;
        public int HotRuVk = 0xA0;        // левый Shift -> РУС
        public int HotRuMods = 0;
        public int HotEnVk = 0xA1;        // правый Shift -> ENG
        public int HotEnMods = 0;
        public int HotAutoToggleVk = 0;            // пауза автоперевода — по умолчанию НЕ назначена
        public int HotAutoToggleMods = 0;
        public bool LockAutoAfterManualSwitch = true; // v1.4.1: ручной выбор языка — сессионный лок ManualSession (до Enter/смены поля/паузы 40 с)
        public bool DoubleShiftSwitch = true;      // двойной Shift = отмена последней замены (как в Caramba)
        public int InputMode = 0;                  // 0 = SendInput (по умолчанию), 1 = сообщения окна (обход HIPS)

        // --- система ---
        public bool ShowPopup = true;
        public bool RestoreClipboard = true;
        public bool DevLog = false;           // режим разработчика: вести журнал решений в файл
        public int SpaceDedupMs = 0;          // дедуп двойных пробелов: второй пробел подряд в пределах окна глотается (0 = выкл)
        public int TapMinMs = 0;              // тап короче N мс не переключает раскладку (случайный задев); 0 = выкл — жёсткий порог ел реальные тапы
        public bool StartWithWindows = false;
        public bool Paused = false;
        /// <summary>Поля, где авто-конверт идёт через выделение+вставку (без забоев):
        /// веб-приложения в Chromium — их обработчик ввода переигрывает BS-инжекции.
        /// mac-паритет 02.11 (PasteConvertApps); на вин SendInput упорядочен, но
        /// залипчивые поля существуют и тут.</summary>
        public string PasteConvertApps = "";
        public const string DefaultExclusions = "wt.exe,windowsterminal.exe,powershell.exe,pwsh.exe,cmd.exe,mintty.exe,alacritty.exe,wezterm-gui.exe,bitwarden.exe,1password.exe,keepass.exe,keepassxc.exe,cs2.exe,csgo.exe,dota2.exe,valorant-win64-shipping.exe,valorant.exe,fortniteclient-win64-shipping.exe,tslgame.exe,r5apex.exe,gta5.exe,gta5_enhanced.exe,rdr2.exe,rust.exe,escapefromtarkov.exe,overwatch.exe,call of duty.exe,modernwarfare.exe,league of legends.exe,rocketleague.exe,hl2.exe,hl.exe,wow.exe,aces.exe,wot.exe,worldoftanks.exe,genshinimpact.exe,yuanshen.exe,starrail.exe,bf2042.exe,bf6.exe,marvelrivals.exe,thefinals.exe,deadlock.exe";
        public string Exclusions = DefaultExclusions; // терминалы, менеджеры паролей и игры
        public int ThemeMode = 0; // 0 системная / 1 светлая / 2 тёмная
        public int DefaultsV = 11; // версия дефолтов (11 = LockAutoAfterManualSwitch вкл.; 10 = санитизация accepted.txt; 9 = SendInput дефолт; 8 = очистка PasteConvertApps)
    }

    public static class SettingsStore
    {
        /// <summary>v1.4.0 (§24.4): переопределение каталога настроек/словарей для изолированных
        /// SelfTest/UITest. Непустое значение подменяет реальный каталог пользователя.</summary>
        public static string OverrideDir;

        public static string Dir
        {
            get
            {
                if (!string.IsNullOrEmpty(OverrideDir)) return OverrideDir;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenSwitcher");
            }
        }

        private static string FilePath
        {
            get { return Path.Combine(Dir, "settings.ini"); }
        }

        public static Settings Load()
        {
            var s = new Settings();
            bool fileExists = false;
            try
            {
                if (File.Exists(FilePath))
                {
                    fileExists = true;
                    foreach (string line in File.ReadAllLines(FilePath)) ApplyLine(s, line);
                }
            }
            catch (Exception) { }
            // чистая установка: дефолты конструктора уже актуальны (DefaultsV = 11),
            // сохраняем их один раз и НЕ прогоняем через старые миграции
            if (!fileExists)
            {
                // settings.ini нет, но accepted.txt есть (апгрейд без сохранённых настроек):
                // однократная санитизация (миграция DefaultsV 10), Save фиксирует актуальную DefaultsV=11
                if (File.Exists(Path.Combine(Dir, "accepted.txt")))
                    Engine.SanitizeAcceptedFile(s.MinWordLen, s.Sensitivity);
                Save(s);
                return s;
            }
            // миграция на безопасные дефолты: старые настройки могли держать
            // автоисправление и double-shift включёнными
            if (s.DefaultsV < 2)
            {
                s.FixOnEnter = false;
                s.AutoConvertOnWordEnd = false;
                s.DoubleShiftSwitch = false;
                s.DefaultsV = 2;
            }
            // v3: хоткеи исправления без мёртвой клавиши Pause/Break (кастомные не трогаем)
            if (s.DefaultsV < 3)
            {
                if (s.HotFixWordVk == 0x13)
                {
                    s.HotFixWordVk = 0x20;
                    s.HotFixWordMods = HK.CTRL;
                }
                if (s.HotFixSelVk == 0x13)
                {
                    s.HotFixSelVk = 0x20;
                    s.HotFixSelMods = HK.CTRL | HK.SHIFT;
                }
                s.DefaultsV = 3;
                Save(s);
            }
            // v4: Break = отмена последней автозамены; пауза автоперевода без клавиши по умолчанию
            if (s.DefaultsV < 4)
            {
                if (s.HotAutoToggleVk == 0x13)
                {
                    s.HotAutoToggleVk = 0;
                    s.HotAutoToggleMods = 0;
                }
                s.HotUndoVk = 0x13;
                s.HotUndoMods = 0;
                s.DefaultsV = 4;
                Save(s);
            }
            // v5: конвертация выделенного — Shift+Break (как в Caramba); кастомные хоткеи не трогаем
            if (s.DefaultsV < 5)
            {
                if (s.HotFixSelVk == 0x20 && s.HotFixSelMods == (HK.CTRL | HK.SHIFT))
                {
                    s.HotFixSelVk = 0x13;
                    s.HotFixSelMods = HK.SHIFT;
                }
                s.DefaultsV = 5;
                Save(s);
            }
            // v6: автоправка включена по умолчанию — как в Punto/Caramba (однократно; кто выключил
            // в настройках после миграции — остаётся выключенной)
            if (s.DefaultsV < 6)
            {
                s.FixOnEnter = true;
                s.AutoConvertOnWordEnd = true;
                s.DefaultsV = 6;
                Save(s);
            }
            // v7: ввод сообщениями окна (обход HIPS-блокировки SendInput) включён по умолчанию.
            // COMODO/антивирусы глушат SendInput от неподписанных процессов — замена
            // «логировалась как успешная, а текст не менялся». Кто выключил тумблер
            // после миграции — остаётся на SendInput.
            if (s.DefaultsV < 7)
            {
                s.InputMode = 1;
                s.DefaultsV = 7;
                Save(s);
            }
            // v8: очистка устаревшего PasteConvertApps и добавление терминалов/менеджеров паролей
            if (s.DefaultsV < 8)
            {
                s.PasteConvertApps = "";
                if (string.IsNullOrEmpty(s.Exclusions) || s.Exclusions.StartsWith("cs2.exe,", StringComparison.OrdinalIgnoreCase))
                {
                    s.Exclusions = Settings.DefaultExclusions;
                }
                s.DefaultsV = 8;
                Save(s);
            }
            // v9: возврат SendInput (InputMode = 0) как надёжного системного дефолта (P0-3: PostMessage ломает Win32 EDIT)
            if (s.DefaultsV < 9)
            {
                s.InputMode = 0;
                s.DefaultsV = 9;
                Save(s);
            }
            // v10 (1.3.1): однократная санитизация accepted.txt от мусора старых версий
            // (слепой 15-с таймер): остаются только чистые буквенные несловарные слова,
            // которые штатный детектор сам НЕ конвертирует ('pf,sk', 'rfr', 'main.py', 'here' — удаляются)
            if (s.DefaultsV < 10)
            {
                // с фактическими MinWordLen/Sensitivity пользователя (SPEC §12)
                Engine.SanitizeAcceptedFile(s.MinWordLen, s.Sensitivity);
                s.DefaultsV = 10;
                Save(s);
            }
            // v11 (1.4.1, SPEC §6.3, §25): сессионный лок ManualSession снова включён по умолчанию
            if (s.DefaultsV < 11)
            {
                s.LockAutoAfterManualSwitch = true;
                s.DefaultsV = 11;
                Save(s);
            }
            return s;
        }

        private static void ApplyLine(Settings s, string line)
        {
            int i = line.IndexOf('=');
            if (i <= 0) return;
            string k = line.Substring(0, i).Trim();
            string v = line.Substring(i + 1).Trim();
            switch (k)
            {
                case "FixOnEnter": s.FixOnEnter = v == "1"; break;
                case "AutoConvertOnWordEnd": s.AutoConvertOnWordEnd = v == "1"; break;
                case "DoubleShiftSwitch": s.DoubleShiftSwitch = v == "1"; break;
                case "ShowPopup": s.ShowPopup = v == "1"; break;
                case "RestoreClipboard": s.RestoreClipboard = v == "1"; break;
                case "DevLog": s.DevLog = v == "1"; break;
                case "SpaceDedupMs": { int n; if (int.TryParse(v, out n)) s.SpaceDedupMs = Math.Max(0, Math.Min(3000, n)); break; }
                case "TapMinMs": { int n; if (int.TryParse(v, out n)) s.TapMinMs = Math.Max(0, Math.Min(500, n)); break; }
                case "StartWithWindows": s.StartWithWindows = v == "1"; break;
                case "Paused": s.Paused = v == "1"; break;
                case "MinWordLen": { int n; if (int.TryParse(v, out n)) s.MinWordLen = Math.Max(2, Math.Min(8, n)); break; }
                case "Sensitivity": { double d; if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) s.Sensitivity = d; break; }
                case "HotFixWordVk": { int n; if (int.TryParse(v, out n)) s.HotFixWordVk = n; break; }
                case "HotFixWordMods": { int n; if (int.TryParse(v, out n)) s.HotFixWordMods = n; break; }
                case "HotFixSelVk": { int n; if (int.TryParse(v, out n)) s.HotFixSelVk = n; break; }
                case "HotFixSelMods": { int n; if (int.TryParse(v, out n)) s.HotFixSelMods = n; break; }
                case "HotRuVk": { int n; if (int.TryParse(v, out n)) s.HotRuVk = n; break; }
                case "HotRuMods": { int n; if (int.TryParse(v, out n)) s.HotRuMods = n; break; }
                case "HotEnVk": { int n; if (int.TryParse(v, out n)) s.HotEnVk = n; break; }
                case "HotEnMods": { int n; if (int.TryParse(v, out n)) s.HotEnMods = n; break; }
                case "HotAutoToggleVk": { int n; if (int.TryParse(v, out n)) s.HotAutoToggleVk = n; break; }
                case "HotAutoToggleMods": { int n; if (int.TryParse(v, out n)) s.HotAutoToggleMods = n; break; }
                case "HotUndoVk": { int n; if (int.TryParse(v, out n)) s.HotUndoVk = n; break; }
                case "HotUndoMods": { int n; if (int.TryParse(v, out n)) s.HotUndoMods = n; break; }
                case "LockAutoAfterManualSwitch": s.LockAutoAfterManualSwitch = v == "1"; break;
                case "InputMode": { int n; if (int.TryParse(v, out n) && n >= 0 && n <= 1) s.InputMode = n; break; }
                case "PasteConvertApps": s.PasteConvertApps = v; break;
                case "Exclusions": s.Exclusions = v; break;
                case "ThemeMode": { int n; if (int.TryParse(v, out n) && n >= 0 && n <= 2) s.ThemeMode = n; break; }
                case "DefaultsV": { int n; if (int.TryParse(v, out n)) s.DefaultsV = n; break; }
            }
        }

        /// <summary>dir: явный каталог записи (поэкземплярный Engine._storageDir); null — SettingsStore.Dir.</summary>
        public static void Save(Settings s, string dir = null)
        {
            try
            {
                string targetDir = string.IsNullOrEmpty(dir) ? Dir : dir;
                Directory.CreateDirectory(targetDir);
                var sb = new StringBuilder();
                sb.AppendLine("FixOnEnter=" + (s.FixOnEnter ? "1" : "0"));
                sb.AppendLine("AutoConvertOnWordEnd=" + (s.AutoConvertOnWordEnd ? "1" : "0"));
                sb.AppendLine("DoubleShiftSwitch=" + (s.DoubleShiftSwitch ? "1" : "0"));
                sb.AppendLine("ShowPopup=" + (s.ShowPopup ? "1" : "0"));
                sb.AppendLine("RestoreClipboard=" + (s.RestoreClipboard ? "1" : "0"));
                sb.AppendLine("DevLog=" + (s.DevLog ? "1" : "0"));
                sb.AppendLine("SpaceDedupMs=" + s.SpaceDedupMs);
                sb.AppendLine("TapMinMs=" + s.TapMinMs);
                sb.AppendLine("StartWithWindows=" + (s.StartWithWindows ? "1" : "0"));
                sb.AppendLine("Paused=" + (s.Paused ? "1" : "0"));
                sb.AppendLine("MinWordLen=" + s.MinWordLen);
                sb.AppendLine("Sensitivity=" + s.Sensitivity.ToString("0.0", CultureInfo.InvariantCulture));
                sb.AppendLine("HotFixWordVk=" + s.HotFixWordVk);
                sb.AppendLine("HotFixWordMods=" + s.HotFixWordMods);
                sb.AppendLine("HotFixSelVk=" + s.HotFixSelVk);
                sb.AppendLine("HotFixSelMods=" + s.HotFixSelMods);
                sb.AppendLine("HotRuVk=" + s.HotRuVk);
                sb.AppendLine("HotRuMods=" + s.HotRuMods);
                sb.AppendLine("HotEnVk=" + s.HotEnVk);
                sb.AppendLine("HotEnMods=" + s.HotEnMods);
                sb.AppendLine("HotAutoToggleVk=" + s.HotAutoToggleVk);
                sb.AppendLine("HotAutoToggleMods=" + s.HotAutoToggleMods);
                sb.AppendLine("HotUndoVk=" + s.HotUndoVk);
                sb.AppendLine("HotUndoMods=" + s.HotUndoMods);
                sb.AppendLine("LockAutoAfterManualSwitch=" + (s.LockAutoAfterManualSwitch ? "1" : "0"));
                sb.AppendLine("InputMode=" + s.InputMode);
                sb.AppendLine("PasteConvertApps=" + s.PasteConvertApps);
                sb.AppendLine("Exclusions=" + s.Exclusions);
                sb.AppendLine("ThemeMode=" + s.ThemeMode);
                sb.AppendLine("DefaultsV=" + s.DefaultsV);
                File.WriteAllText(Path.Combine(targetDir, "settings.ini"), sb.ToString());
            }
            catch (Exception) { }
        }
    }
}
