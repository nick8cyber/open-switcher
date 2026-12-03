using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using OpenSwitcher.Core;
using OpenSwitcher.UI;

namespace OpenSwitcher
{
    internal static class Program
    {
        public static Engine Engine;
        public static TrayService Tray;

        private static void WriteCrashLog(string content)
        {
            try
            {
                Directory.CreateDirectory(SettingsStore.Dir);
                File.WriteAllText(Path.Combine(SettingsStore.Dir, "os_crash.log"), content);
            }
            catch (Exception)
            {
                try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "openswitcher_crash.log"), content); } catch (Exception) { }
            }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                WriteCrashLog(e.ExceptionObject != null ? e.ExceptionObject.ToString() : "unknown");
            };
            try
            {
                RunMain(args);
            }
            catch (Exception ex)
            {
                WriteCrashLog(ex.ToString());
                Environment.Exit(3);
            }
        }

        private static void RunMain(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool selfTest = false, showSettings = false;
            string outPath = "selftest_result.txt";
            string simWord = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--selftest") selfTest = true;
                else if (args[i] == "--settings") showSettings = true;
                else if (args[i] == "--simtest") { if (i + 1 < args.Length) simWord = args[i + 1]; }
                else if (i > 0 && args[i - 1] == "--selftest") outPath = args[i];
            }

            if (selfTest)
            {
                Environment.Exit(SelfTest.Run(outPath));
                return;
            }
            if (simWord != null)
            {
                Environment.Exit(SelfTest.Simulate(simWord, 1.0));
                return;
            }

            bool created;
            var mux = new Mutex(true, "OpenSwitcher_7F3A_Mutex", out created);
            EventWaitHandle showEvent;
            if (!created)
            {
                // повторный запуск = «открой настройки» у уже работающей копии
                try
                {
                    showEvent = EventWaitHandle.OpenExisting("OpenSwitcher_7F3A_SHOW");
                    showEvent.Set();
                }
                catch (Exception) { }
                return;
            }
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "OpenSwitcher_7F3A_SHOW");

            var settings = SettingsStore.Load();
            UiTheme.ApplyMode(settings.ThemeMode); // тема до создания UI
            UiTheme.Changed += OnThemeChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += delegate
            {
                UiTheme.RefreshFromSystem();
            };

            Engine = new Engine(settings);
            if (Environment.GetEnvironmentVariable("OS_TEST_INJECT") == "1")
                Engine.TestInjectMode = true;
            Tray = new TrayService(Engine);
            Tray.Init();

            // второй запуск exe → открыть настройки (опрос события на UI-потоке)
            var showTimer = new System.Windows.Forms.Timer { Interval = 200 };
            showTimer.Tick += delegate { if (showEvent.WaitOne(0)) Tray.ShowSettings(); };
            showTimer.Start();

            if (showSettings) Tray.ShowSettings();
            try
            {
                Application.Run(new ApplicationContext());
            }
            finally
            {
                showTimer.Stop();
                showTimer.Dispose();
                if (Tray != null) Tray.Dispose();
                if (Engine != null) Engine.Dispose();
                showEvent.Close();
                mux.Close();
            }
        }

        /// <summary>Смена темы: перекрашиваются окно настроек, открытое окно трея и меню трея.</summary>
        private static void OnThemeChanged()
        {
            var forms = new System.Collections.Generic.List<Form>();
            foreach (Form f in Application.OpenForms) forms.Add(f);
            foreach (Form f in forms)
            {
                if (f.IsDisposed) continue;
                var s = f as OpenSwitcher.UI.SettingsForm;
                if (s != null) { s.ApplyTheme(); continue; }
                var popup = f as OpenSwitcher.UI.TrayPopupForm;
                if (popup != null) { popup.ApplyTheme(); continue; }
                f.Invalidate(true);
            }
            if (Tray != null) Tray.ApplyTheme();
        }

        public static void SetAutostart(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (k == null) return;
                    if (on)
                        k.SetValue("OpenSwitcher", "\"" + Assembly.GetExecutingAssembly().Location + "\"");
                    else
                        k.DeleteValue("OpenSwitcher", false);
                }
            }
            catch (Exception) { }
        }

        public static bool GetAutostart()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (k == null) return false;
                    return k.GetValue("OpenSwitcher") != null;
                }
            }
            catch (Exception) { return false; }
        }
    }
}
