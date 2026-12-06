using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using OpenSwitcher.Core;

namespace OpenSwitcher
{
    /// <summary>
    /// Автотест детектора: запускается через "OpenSwitcher.exe --selftest out.txt",
    /// не требует хуков и реальных раскладок (статические карты ЙЦУКЕН/QWERTY).
    /// </summary>
    public static class SelfTest
    {
        private class Case
        {
            public string Typed;      // что реально набрано на клавиатуре (символы текущей раскладки)
            public bool TypedIsRu;    // раскладка, в которой это набрано
            public bool ExpectConvert;
            public string Note;
            public string ExpectText; // точный decision.BestText при ExpectConvert (null — не сверяем)
            public int ResendVk;      // разделитель, закрывший слово (по умолчанию пробел)
            public bool ResendShift;
            public bool Accepted;     // слово в accepted.txt (выученная пара)

            public Case(string typed, bool isRu, bool expect, string note)
                : this(typed, isRu, expect, note, null, 0x20, false, false) { }

            public Case(string typed, bool isRu, bool expect, string note, string expectText)
                : this(typed, isRu, expect, note, expectText, 0x20, false, false) { }

            public Case(string typed, bool isRu, bool expect, string note, string expectText,
                        int resendVk, bool resendShift, bool accepted)
            {
                Typed = typed; TypedIsRu = isRu; ExpectConvert = expect; Note = note;
                ExpectText = expectText; ResendVk = resendVk; ResendShift = resendShift; Accepted = accepted;
            }
        }

        public static int Run(string outPath)
        {
            try
            {
                return RunInner(outPath);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText("os_selftest_crash.log", ex.ToString()); } catch (Exception) { }
                return 2;
            }
        }

        /// <summary>
        /// "OpenSwitcher.exe --simtest ghbdtn" / "--simtest руддщ" — прогон строки через НАСТОЯЩИЕ
        /// установленные раскладки (ToUnicodeEx) и НАСТОЯЩЕЕ ядро решения Engine.EvaluateWord
        /// (как при пробеле после слова). Раскладка ввода — по буквам строки (кириллица = RU).
        /// Без хуков и без инжекции ввода.
        /// </summary>
        public static int Simulate(string typed, double sensitivity)
        {
            bool typedIsRu = LanguageTables.LangOf(typed) == 0;
            List<KeyRec> keys = BuildKeys(typed, typedIsRu);
            if (keys.Count == 0)
            {
                Console.WriteLine("unknown characters");
                return 2;
            }
            List<IntPtr> layouts = LayoutService.GetLayouts();
            Console.WriteLine("layouts: " + layouts.Count);
            List<LayoutCandidate> cands = LayoutService.RenderAll(keys, layouts);
            foreach (LayoutCandidate c in cands)
                Console.WriteLine(string.Format("  {0}: '{1}' lang={2} score={3:F3}",
                    c.Name, c.Text, c.Lang, c.Score));
            if (cands.Count < 2)
            {
                Console.WriteLine("only one layout installed - nothing to decide");
                return 0;
            }
            // текущая — раскладка языка ввода (иначе на EN-first системе 'руддщ' дало бы cur = 'hello')
            int wantLang = typedIsRu ? 0 : 1;
            LayoutCandidate cur = null;
            foreach (LayoutCandidate c in cands)
            {
                if (c.Lang == wantLang) { cur = c; break; }
            }
            if (cur == null) cur = cands[0];
            if (cur.Lang < 0)
            {
                Console.WriteLine("DECISION: keep '" + cur.Text + "' (cur unknown)");
                return 0;
            }
            LayoutCandidate best = null;
            foreach (LayoutCandidate c in cands)
            {
                if (c.Hkl == cur.Hkl || c.Lang < 0) continue;
                if (best == null || c.Score > best.Score) best = c;
            }
            if (best == null)
            {
                Console.WriteLine("DECISION: keep '" + cur.Text + "' (no candidate)");
                return 0;
            }
            Engine.WordDecision d = Engine.EvaluateWord(keys, cur.Text, cur.Lang, cur.Score,
                                                        best.Text, best.Lang, best.Score,
                                                        0x20, false, true, false, false, 3, sensitivity);
            for (int i = 0; i < d.Notes.Count; i++) Console.WriteLine(d.Notes[i]);
            Console.WriteLine(d.Convert
                ? "DECISION: convert '" + cur.Text + "' -> '" + d.BestText + "' (" + best.Name + ")"
                : "DECISION: keep '" + cur.Text + "' (" + d.Reason + ")");
            return 0;
        }

        /// <summary>Прогон набранного через НАСТОЯЩЕЕ ядро решения Engine.EvaluateWord (как в
        /// TryConvertWord) на статических картах ЙЦУКЕН/QWERTY. null — символ вне карт.</summary>
        private static Engine.WordDecision Evaluate(string typed, bool typedIsRu, int resendVk, bool resendShift,
                                                    bool accepted, out string mappedText)
        {
            int curLang = typedIsRu ? 0 : 1;
            int bestLang = typedIsRu ? 1 : 0;
            mappedText = CharMaps.MapText(typed, !typedIsRu);
            List<KeyRec> keys = BuildKeys(typed, typedIsRu);
            if (keys.Count == 0) return null;
            string curLetters = LanguageTables.LettersOnly(typed);
            string bestLetters = LanguageTables.LettersOnly(mappedText);
            // паритет LayoutService.RenderAll + TryConvertWord: язык кандидата — по его буквам
            if (curLetters.Length == 0 || LanguageTables.LangOf(curLetters) != curLang)
            {
                Engine.WordDecision u = new Engine.WordDecision();
                u.BestText = mappedText;
                u.Reason = "cur unknown";
                return u;
            }
            if (bestLetters.Length == 0 || LanguageTables.LangOf(bestLetters) != bestLang)
            {
                Engine.WordDecision n = new Engine.WordDecision();
                n.BestText = mappedText;
                n.Reason = "no candidate";
                return n;
            }
            return Engine.EvaluateWord(keys, typed, curLang, LanguageTables.Score(curLetters, curLang),
                                       mappedText, bestLang, LanguageTables.Score(bestLetters, bestLang),
                                       resendVk, resendShift, true, false, accepted, 3, 1.0);
        }

        private static int RunInner(string outPath)
        {
            var cases = new List<Case>
            {
                // базовый набор (исторический), теперь — через реальный Engine.EvaluateWord
                new Case("ghbdtn", false, true,  "привет", "привет"),
                new Case("руддщ",  true,  true,  "hello", "hello"),
                new Case("hello",  false, false, "уже английское"),
                new Case("привет", true,  false, "уже русское"),
                new Case("ntcn",   false, true,  "тест", "тест"),
                new Case("црщ",    true,  true,  "who", "who"),
                new Case("world",  false, false, "уже английское"),
                new Case("знает",  true,  false, "уже русское"),
                new Case("qwerty", false, false, "EN-ядро 'qwerty' защищено (формула-дубль до 1.3.1 ждала convert)"),
                new Case("qwe",    false, false, "двусмысленно, коротко"),
                new Case("bd",     false, false, "слишком коротко (не в белом списке 2-букв)"),
                new Case("quit",   false, false, "настоящее английское слово"),
                new Case("дадут",  true,  false, "русское слово не превращать в lflen"),
                new Case("муд",    true,  false, "'vel' не словарное — не трогаем"),
                new Case("что",    true,  false, "частое русское: цель 'xnj' не словарная, не трогаем"),
                new Case("xnj",    false, true,  "цель 'что' словарная, набранное нет — словарь сильнее скоринга", "что"),
                new Case("кфп",    true,  true,  "мусор (rag в EN) -> словарное 'rag': короткий гейт пускает", "rag"),
                new Case("еще",    true,  false, "короткое правильное русское — гейт не пускает"),
                // v1.3.1 §2.5.1 — регрессия на все 11 классов багов аудита
                // 1) RU -> EN частые (Запрет №3: никакого PossibleWord набранного)
                new Case("еру",    true,  true,  "RU->EN частое", "the"),
                new Case("црфе",   true,  true,  "RU->EN частое", "what"),
                new Case("сфе",    true,  true,  "RU->EN частое ('сфе' в V3Removed)", "cat"),
                // 2) Huge dict-over-score и IT-лексика
                new Case("сфддифсл",  true,  true,  "Huge/IT", "callback"),
                new Case("вщслук",    true,  true,  "Huge/IT", "docker"),
                new Case("срфепзе",   true,  true,  "Huge/IT", "chatgpt"),
                new Case("gthreccbz", false, true,  "Huge RU", "перкуссия"),
                new Case("fzf",       false, false, "IT-слово в EN — не трогаем"),
                // 3) слова с «ю» ('.') — не домены
                new Case("c.lf",   false, true,  "ю: не домен", "сюда"),
                new Case("k.lb",   false, true,  "ю: не домен", "люди"),
                new Case("ltkf.n", false, true,  "ю: не домен", "делают"),
                new Case("gk.c",   false, true,  "ю: '.c' при цели из ядра RU — слово", "плюс"),
                // 4) домены и файлы
                new Case("main.py",   false, false, "файл"),
                new Case("vk.ru",     false, false, "домен"),
                new Case("index.tsx", false, false, "файл"),
                new Case("main.c",    false, false, "Си-файл ('ьфшт' не в ядре RU)"),
                // 5) знаки-двойники внутри слова и EN-апострофы
                new Case("to`",     false, true,  "знак-двойник ё", "ещё"),
                new Case(",elm",    false, true,  "ведущий знак-двойник б", "будь"),
                new Case(",elen",   false, true,  "ведущий знак-двойник б", "будут"),
                new Case(",tub",    false, true,  "ведущий знак-двойник б", "беги"),
                new Case(";len",    false, true,  "ведущий знак-двойник ж", "ждут"),
                new Case("cerf",    false, true,  "Huge EN против ядра RU", "сука"),
                new Case("don't",   false, false, "EN-сокращение"),
                new Case("it's",    false, false, "EN-сокращение"),
                new Case("gj'njve", false, true,  "э внутри слова", "поэтому"),
                new Case("here.",   false, false, "EN-ядро + точка в хвосте"),
                new Case("her,",    false, false, "EN-ядро + запятая в хвосте"),
                // 6) хвосты, многоточие и 2-буквенные
                new Case("crkjybhjdfk,", false, true, "несловарная форма + запятая", "склонировал,"),
                new Case("ghbdtn...",    false, true, "многоточие", "привет..."),
                new Case("lf", false, true, "2-букв + голый '/' (VK_OEM_2 = русская '.')", "да", 0xBF, false, false),
                new Case("jr", false, true, "2-букв 'ок' (паритет Mac/Win)", "ок"),
                // 7) accepted.txt не обходит IsDomainOrFileName и TargetShapeOk
                new Case("main.py", false, false, "accepted: домен/файл всё равно защищён", null, 0x20, false, true),
                new Case("уебу",    true,  false, "accepted: мусорная цель 'et,e' (TargetShapeOk)", null, 0x20, false, true),
                // v1.4.0 §24.1 / §19 п.36: ALL_CAPS-аббревиатуры (Shift, без CapsLock) и их строчные формы не трогаем
                new Case("LTV",    false, false, "P0-A: акроним LTV (не «ДЕМ»)"),
                new Case("ltv",    false, false, "P0-A: строчный ltv в ядре EN"),
                new Case("KYB",    false, false, "P0-A: акроним KYB (не «ЛНИ»)"),
                new Case("kyb",    false, false, "P0-A: строчный kyb в ядре EN"),
                new Case("TLS",    false, false, "P0-A: акроним TLS"),
                new Case("tls",    false, false, "P0-A: строчный tls в ядре EN"),
                new Case("CRM",    false, false, "P0-A: акроним CRM"),
                new Case("crm",    false, false, "P0-A: строчный crm в ядре EN"),
                new Case("BCN",    false, false, "P0-A: акроним BCN (вне белого списка RU)"),
                new Case("ARR",    false, false, "P0-A: акроним ARR"),
                new Case("KPI",    false, false, "P0-A: акроним KPI"),
                new Case("MVP",    false, false, "P0-A: акроним MVP"),
                new Case("MCP",    false, false, "P0-A: акроним MCP"),
                new Case("GPT",    false, false, "P0-A: акроним GPT"),
                new Case("LLM",    false, false, "P0-A: акроним LLM"),
                new Case("CTR",    false, false, "P0-A: акроним CTR"),
                new Case("EBITDA", false, false, "P0-A: акроним EBITDA (6 букв, ядро EN)"),
                new Case("API",    false, false, "P0-A: акроним API"),
                new Case("SQL",    false, false, "P0-A: акроним SQL"),
                // закрытый белый список RU Shift-капса: конвертируются
                new Case("XNJ",    false, true,  "P0-A: белый список RU Shift-капса", "ЧТО"),
                new Case("YTN",    false, true,  "P0-A: белый список ('y' не гласная гейта)", "НЕТ"),
                new Case("RFR",    false, true,  "P0-A: белый список RU Shift-капса", "КАК"),
                new Case("NFR",    false, true,  "P0-A: белый список RU Shift-капса", "ТАК")
            };

            var sb = new StringBuilder();
            int fails = 0;
            foreach (Case c in cases)
            {
                string mapped;
                Engine.WordDecision d = Evaluate(c.Typed, c.TypedIsRu, c.ResendVk, c.ResendShift, c.Accepted, out mapped);
                if (d == null)
                {
                    fails++;
                    sb.AppendLine("FAIL: '" + c.Typed + "' — символ вне статических карт !!");
                    continue;
                }
                bool pass = d.Convert == c.ExpectConvert;
                if (pass && c.ExpectConvert && c.ExpectText != null && d.BestText != c.ExpectText) pass = false;
                if (!pass) fails++;
                string want = c.ExpectConvert ? "'" + (c.ExpectText ?? "?") + "'" : "keep";
                sb.AppendLine(string.Format("{0}: '{1}' ({2}{3}) -> '{4}' [{5}] {6}({7})",
                    pass ? "PASS" : "FAIL", c.Typed, c.TypedIsRu ? "ru" : "en", c.Accepted ? ", accepted" : "",
                    d.Convert ? d.BestText : mapped, d.Convert ? "CONVERT" : "keep: " + d.Reason,
                    pass ? "" : "!! want " + want + " ", c.Note));
            }

            // v1.3.1: санитизация accepted.txt (чистая функция, без диска)
            List<string> cleaned = Engine.SanitizeAcceptedLines(new[]
                { "pf,sk", "crkjybheq", "rfr", "ytn", "main.py", "here", "руку", "qwx", "  QWX  ", "" });
            List<string> rfr4 = Engine.SanitizeAcceptedLines(new[] { "rfr" }, 4, 1.0);
            List<string> rfr3 = Engine.SanitizeAcceptedLines(new[] { "rfr" }, 3, 1.0);
            var accChecks = new[]
            {
                new object[] { "мусор удалён, 'qwx' сохранён и дедуплицирован", cleaned.Count == 1 && cleaned[0] == "qwx" },
                new object[] { "'pf,sk' — знак внутри", !Engine.ShouldKeepAcceptedEntry("pf,sk") },
                new object[] { "'crkjybheq' — детектор и так конвертирует", !Engine.ShouldKeepAcceptedEntry("crkjybheq") },
                new object[] { "'rfr' — детектор и так конвертирует", !Engine.ShouldKeepAcceptedEntry("rfr") },
                new object[] { "'ytn' — детектор и так конвертирует", !Engine.ShouldKeepAcceptedEntry("ytn") },
                new object[] { "'main.py' — не буквы", !Engine.ShouldKeepAcceptedEntry("main.py") },
                new object[] { "'here' — словарное EN", !Engine.ShouldKeepAcceptedEntry("here") },
                new object[] { "'руку' — словарное RU", !Engine.ShouldKeepAcceptedEntry("руку") },
                new object[] { "'qwx' — валидное несловарное, детектор не трогает", Engine.ShouldKeepAcceptedEntry("qwx") },
                // фактические настройки пользователя: при MinWordLen 4 детектор 'rfr' не трогает — запись нужна
                new object[] { "'rfr' сохранён при MinWordLen 4", rfr4.Count == 1 && rfr4[0] == "rfr" },
                new object[] { "'rfr' удалён при MinWordLen 3", rfr3.Count == 0 }
            };
            foreach (object[] r in accChecks)
            {
                bool got = (bool)r[1];
                if (!got) fails++;
                sb.AppendLine(string.Format("{0}: [accepted] {1} {2}", got ? "PASS" : "FAIL", r[0], got ? "" : "!!"));
            }
            // файловая обёртка — только на временном файле (живой accepted.txt не трогаем)
            string tmpAcc = Path.Combine(Path.GetTempPath(), "os_selftest_accepted_" +
                System.Diagnostics.Process.GetCurrentProcess().Id + ".txt");
            int removedAcc = -2, againAcc = -2;
            string afterAcc = "<read error>";
            try
            {
                File.WriteAllText(tmpAcc, "pf,sk\r\nqwx\r\nrfr\r\nqwx\r\n");
                removedAcc = Engine.SanitizeAcceptedFile(tmpAcc);
                afterAcc = File.ReadAllText(tmpAcc);
                againAcc = Engine.SanitizeAcceptedFile(tmpAcc);
                File.Delete(tmpAcc);
            }
            catch (Exception) { }
            bool fileOk = removedAcc == 3 && afterAcc == "qwx" + Environment.NewLine && againAcc == 0;
            if (!fileOk) fails++;
            sb.AppendLine(string.Format("{0}: [accepted] файл: переписан один раз, осталось 'qwx' {1}",
                fileOk ? "PASS" : "FAIL",
                fileOk ? "" : "!! removed=" + removedAcc + " again=" + againAcc + " after='" + afterAcc + "'"));

            // ретро-флип одиночной буквы перед сконвертированным словом ('f␣ns' -> «а ты»):
            // только «не-слово своего языка» -> «однобуквенное слово языка цели»
            var retro = new[]
            {
                new object[] { "f", 1, "а", 0, true,  "f -> союз а" },
                new object[] { "F", 1, "А", 0, true,  "заглавная в начале фразы" },
                new object[] { "b", 1, "и", 0, true,  "b -> союз и" },
                new object[] { "d", 1, "в", 0, true,  "d -> предлог в" },
                new object[] { "z", 1, "я", 0, true,  "z -> я" },
                new object[] { "x", 1, "ч", 0, false, "ч — не слово" },
                new object[] { "a", 1, "ф", 0, false, "a — английское слово, неприкосновенно" },
                new object[] { "i", 1, "ш", 0, false, "i — английское слово, неприкосновенно" },
                new object[] { "ф", 0, "a", 1, true,  "ф -> a" },
                new object[] { "ш", 0, "i", 1, true,  "ш -> i" },
                new object[] { "в", 0, "d", 1, false, "в — русское слово, неприкосновенно" },
                new object[] { ",", 1, "б", 0, false, "знак — не буква" }
            };
            foreach (object[] r in retro)
            {
                bool got = Engine.RetroFlipLetterOk((string)r[0], (int)r[1], (string)r[2], (int)r[3]);
                bool pass = got == (bool)r[4];
                if (!pass) fails++;
                sb.AppendLine(string.Format("{0}: retro '{1}' -> '{2}' [{3}] {4} ({5})",
                    pass ? "PASS" : "FAIL", r[0], r[2], got ? "FLIP" : "keep", pass ? "" : "!!", r[5]));
            }

            // форма цели авто-замены: буквы ИЛИ буквы + один знак в конце; знак внутри — мусор
            var shapes = new[]
            {
                new object[] { "привет",  true,  "только буквы" },
                new object[] { "привет,", true,  "буквы + знак в конце" },
                new object[] { "тебя.",   true,  "хвост-двойник точкой" },
                new object[] { "et,e",    false, "знак внутри (русское слово с «б») — мусор" },
                new object[] { "le,rf[",  false, "знаки внутри и в конце" },
                new object[] { "e,,",     false, "два знака в конце" },
                new object[] { ",",       false, "без букв" }
            };
            foreach (object[] r in shapes)
            {
                bool got = Engine.TargetShapeOk((string)r[0]);
                bool pass = got == (bool)r[1];
                if (!pass) fails++;
                sb.AppendLine(string.Format("{0}: shape '{1}' [{2}] {3} ({4})",
                    pass ? "PASS" : "FAIL", r[0], got ? "ok" : "reject", pass ? "" : "!!", r[2]));
            }

            // словарь членства (ADR-003) + deny-list v3/v4 + умный режим (СПЕКА §5 11а)
            var dictChecks = new[]
            {
                new object[] { "перкуссия", 0, true,  "huge: редкое RU-слово в словаре" },
                new object[] { "callback",  1, true,  "huge: редкое EN-слово в словаре" },
                new object[] { "iban",      1, false, "deny-list v3: RU-прочтение с клавиш = «шифт»" },
                new object[] { "gemin",     1, false, "deny-list v4: шум из субтитров" },
                new object[] { "vel",       1, false, "3-буквенный мусор субтитров — не член (мин. 4 буквы)" }
            };
            foreach (object[] r in dictChecks)
            {
                bool got = WordDict.Has((string)r[0], (int)r[1]);
                bool pass = got == (bool)r[2];
                if (!pass) fails++;
                sb.AppendLine(string.Format("{0}: dict '{1}' [{2}] {3} ({4})",
                    pass ? "PASS" : "FAIL", r[0], got ? "в словаре" : "нет", pass ? "" : "!!", r[3]));
            }
            int fuzzyDist;
            string fuzzyNeighbor = WordDict.DictNeighbor("смоьри", 0, 2, out fuzzyDist);
            bool fuzzyPass = fuzzyNeighbor != null && fuzzyDist == 1;
            if (!fuzzyPass) fails++;
            sb.AppendLine(string.Format("{0}: fuzzy 'смоьри' ~= '{1}' dist{2} ({3})",
                fuzzyPass ? "PASS" : "FAIL", fuzzyNeighbor ?? "-", fuzzyDist, "умный режим: сосед на дистанции 1"));
            int transDist;
            string transNeighbor = WordDict.DictNeighbor("првиет", 0, 2, out transDist);
            bool transPass = transNeighbor != null && transDist == 2;
            if (!transPass) fails++;
            sb.AppendLine(string.Format("{0}: fuzzy 'првиет' ~= '{1}' dist{2} ({3})",
                transPass ? "PASS" : "FAIL", transNeighbor ?? "-", transDist, "смежная транспозиция = 2 замены"));
            int arb2Dist;
            string arb2Neighbor = WordDict.DictNeighbor("пкивед", 0, 2, out arb2Dist);
            bool arb2Pass = arb2Neighbor == null;
            if (!arb2Pass) fails++;
            sb.AppendLine(string.Format("{0}: fuzzy 'пкивед' == null ({1})",
                arb2Pass ? "PASS" : "FAIL", "2 произв. замены отклонены O(L)"));
            int skipDist;
            string skipNeighbor = WordDict.DictNeighbor("смотр", 0, 2, out skipDist);
            bool skipPass = skipNeighbor != null && skipDist == 1;
            if (!skipPass) fails++;
            sb.AppendLine(string.Format("{0}: fuzzy 'смотр' ~= '{1}' dist{2} ({3})",
                skipPass ? "PASS" : "FAIL", skipNeighbor ?? "-", skipDist, "пропуск буквы = вставка"));
            int extraDist;
            string extraNeighbor = WordDict.DictNeighbor("смоотри", 0, 2, out extraDist);
            bool extraPass = extraNeighbor != null && extraDist == 1;
            if (!extraPass) fails++;
            sb.AppendLine(string.Format("{0}: fuzzy 'смоотри' ~= '{1}' dist{2} ({3})",
                extraPass ? "PASS" : "FAIL", extraNeighbor ?? "-", extraDist, "лишняя буква = удаление"));

            // защиты Фазы 4: HasCore, 2-буквенный whitelist, ALL_CAPS, camelCase, цифры
            var v4Checks = new[]
            {
                new object[] { "core: 'api' в HasCore", WordDict.HasCore("api", 1), true },
                new object[] { "core: 'перкуссия' НЕ в HasCore", WordDict.HasCore("перкуссия", 0), false },
                new object[] { "2-let: 'lf' -> 'да' разрешён", WordDict.IsAllowedTwoLetterAuto("lf", "да", 1, 0), true },
                new object[] { "2-let: 'LF' (CAPS) запрещён", WordDict.IsAllowedTwoLetterAuto("LF", "да", 1, 0), false },
                new object[] { "2-let: 'tv' -> 'ем' запрещён", WordDict.IsAllowedTwoLetterAuto("tv", "ем", 1, 0), false },
                new object[] { "2-let: 'in' -> 'шт' запрещён", WordDict.IsAllowedTwoLetterAuto("in", "шт", 1, 0), false },
                new object[] { "caps: 'TV' = акроним", Engine.IsAllCapsAcronym(BuildKeys("TV", false)), true },
                new object[] { "caps: 'Ghbdtn' != акроним", Engine.IsAllCapsAcronym(BuildKeys("Ghbdtn", false)), false },
                new object[] { "camel: 'JoeSnow' = camelCase", Engine.HasCamelCaseTransition(BuildKeys("JoeSnow", false)), true },
                new object[] { "camel: 'iPhone' = camelCase", Engine.HasCamelCaseTransition(BuildKeys("iPhone", false)), true },
                new object[] { "camel: 'GHbdtn' != camelCase", Engine.HasCamelCaseTransition(BuildKeys("GHbdtn", false)), false },
                new object[] { "sep: голая '7' не сепаратор", Engine.IsSeparatorVk(0x37, false), false },
                new object[] { "sep: Shift+'7' сепаратор", Engine.IsSeparatorVk(0x37, true), true },
                new object[] { "punct: 'here.' в EN словаре", WordDict.Has(LanguageTables.LettersOnly("here."), 1), true },
                new object[] { "punct: 'keys.' в EN словаре", WordDict.Has(LanguageTables.LettersOnly("keys."), 1), true },
                new object[] { "punct: 'her,' в EN словаре", WordDict.Has(LanguageTables.LettersOnly("her,"), 1), true },
                new object[] { "2-let: 'it.' защищено", WordDict.IsAllowedTwoLetterAuto("it", "ше", 1, 0), false },
                new object[] { "2-let: 'vs.' защищено", WordDict.IsAllowedTwoLetterAuto("vs", "мы", 1, 0), false },
                new object[] { "2-let: 'Lf!' -> 'Да!' допустимо", WordDict.IsAllowedTwoLetterAuto("Lf", "Да", 1, 0) && Engine.TargetShapeOk("Да!"), true },
                new object[] { "domain: 'main.py' защищён", Engine.IsDomainOrFileName("main.py"), true },
                new object[] { "domain: 'vk.ru' защищён", Engine.IsDomainOrFileName("vk.ru"), true },
                new object[] { "domain: 'ghbdtn.' не домен", Engine.IsDomainOrFileName("ghbdtn."), false },
                new object[] { "shape: 'какой-то' валидно", Engine.TargetShapeOk("какой-то"), true },
                new object[] { "shape: '--help' отклонён", Engine.TargetShapeOk("--help"), false },
                new object[] { "shape: '-rf' отклонён", Engine.TargetShapeOk("-rf"), false },
                new object[] { "shift-map: :<>\"{}~ -> ЖБЮЭХЪЁ", CharMaps.MapText(":<>\"{}~", true) == "ЖБЮЭХЪЁ", true },
                new object[] { "shift-map: ЖБЮЭХЪЁ -> :<>\"{}~", CharMaps.MapText("ЖБЮЭХЪЁ", false) == ":<>\"{}~", true },
                new object[] { "vk: 'б' -> 0xBC", CharMaps.VkOfChar('б', true) == 0xBC, true },
                new object[] { "caps: 'XNJ' RU-ядро 'что'", WordDict.HasCore("что", 0) && !WordDict.HasCore("xnj", 1), true },
                new object[] { "caps: 'YTN' RU-ядро 'нет'", WordDict.HasCore("нет", 0) && !WordDict.HasCore("ytn", 1), true },
                new object[] { "caps: 'GJRF' RU-ядро 'пока'", WordDict.HasCore("пока", 0) && !WordDict.HasCore("gjrf", 1), true },
                new object[] { "caps: 'API' EN акроним", Engine.IsAllCapsAcronym(BuildKeys("API", false)) && WordDict.HasCore("api", 1) && !WordDict.HasCore("фзш", 0), true },
                new object[] { "caps: 'SQL' EN акроним", Engine.IsAllCapsAcronym(BuildKeys("SQL", false)) && !WordDict.HasCore("ыйд", 0), true }
            };
            foreach (object[] r in v4Checks)
            {
                bool got = (bool)r[1];
                bool pass = got == (bool)r[2];
                if (!pass) fails++;
                sb.AppendLine(string.Format("{0}: [v4] {1} {2}",
                    pass ? "PASS" : "FAIL", r[0], pass ? "" : "!!"));
            }

            // Инвертированный CapsLock ('gHBDTN') и переполнение WordBuffer (>40)
            var capsKeys = new List<KeyRec>();
            string capsSample = "ghbdtn";
            for (int i = 0; i < capsSample.Length; i++)
                capsKeys.Add(new KeyRec(CharMaps.VkOfChar(capsSample[i], false), i == 0, true));
            bool capsPass = !Engine.HasCamelCaseTransition(capsKeys);
            if (!capsPass) fails++;
            sb.AppendLine(string.Format("{0}: camel 'gHBDTN' (Caps+Shift) != camelCase {1}",
                capsPass ? "PASS" : "FAIL", capsPass ? "" : "!!"));

            var wb = new WordBuffer();
            for (int i = 0; i < 40; i++) wb.Push(new KeyRec(0x41, false, false));
            bool wb40 = wb.Count == 40 && !wb.Overflowed;
            wb.Push(new KeyRec(0x41, false, false));
            bool wb41 = wb.Count == 0 && wb.Overflowed;
            wb.Clear();
            bool wbClr = wb.Count == 0 && !wb.Overflowed;
            bool wbPass = wb40 && wb41 && wbClr;
            if (!wbPass) fails++;
            sb.AppendLine(string.Format("{0}: WordBuffer overflow >40 & clear {1}",
                wbPass ? "PASS" : "FAIL", wbPass ? "" : "!!"));

            // сверка скопированного с ожидаемым словом паст-конверта (бой 02:08/03:02 06.11:
            // гонка печати/реплея подсовывает чужой текст — вставлять нельзя)
            var selExpectChecks = new[]
            {
                new object[] { "lf ",  "lf", true,  "своё слово с хвостовым пробелом" },
                new object[] { "да ",  "lf", false, "чужой текст (десинк раскладки) — отказ" },
                new object[] { null,   "lf", false, "пустое чтение — отказ" },
                new object[] { "lf",   null, true,  "ручной sel-флоу без ожидания — сверять не с чем" }
            };
            foreach (object[] r in selExpectChecks)
            {
                bool got = Engine.SelMatchesExpect((string)r[0], (string)r[1]);
                bool pass = got == (bool)r[2];
                if (!pass) fails++;
                sb.AppendLine(string.Format("{0}: sel-expect '{1}' vs '{2}' [{3}] {4} ({5})",
                    pass ? "PASS" : "FAIL", r[0] ?? "-", r[1] ?? "-", got ? "ok" : "reject", pass ? "" : "!!", r[3]));
            }

            // v1.4.0 §24.1 / §24.4 / §24.6 п.1: словари P0-A и изолированный UI API Engine
            fails += RunP0aDictChecks(sb);
            fails += RunUiApiChecks(sb);
            // v1.4.1 §25.2 п.3: сессионный лок ManualSession (40 с) и миграция DefaultsV 11
            fails += RunManualSessionChecks(sb);
            // v1.4.2 §26.4: буквенная длина, физика разделителя, WordDataWritten и twin-surface dict
            fails += RunV142Checks(sb);

            sb.AppendLine(fails == 0 ? "ALL TESTS PASSED" : fails + " TEST(S) FAILED");
            try
            {
                File.WriteAllText(outPath, sb.ToString());
            }
            catch (Exception) { }
            // winexe без консоли (CI/старт из explorer): первый Write бросает
            // IOException «handle is invalid» и валил самотест ДО записи файла —
            // гейт build.cmd видел exit 2 без единой строки диагностики
            try { Console.Write(sb.ToString()); } catch (Exception) { }
            return fails == 0 ? 0 : 1;
        }

        private static int Report(StringBuilder sb, string tag, List<KeyValuePair<string, bool>> checks)
        {
            int failed = 0;
            foreach (KeyValuePair<string, bool> kv in checks)
            {
                if (!kv.Value) failed++;
                sb.AppendLine(string.Format("{0}: [{1}] {2}{3}", kv.Value ? "PASS" : "FAIL", tag, kv.Key, kv.Value ? "" : " !!"));
            }
            return failed;
        }

        private static void Check(List<KeyValuePair<string, bool>> checks, string name, bool ok)
        {
            checks.Add(new KeyValuePair<string, bool>(name, ok));
        }

        private static bool SameList(List<string> got, params string[] want)
        {
            if (got == null || got.Count != want.Length) return false;
            for (int k = 0; k < want.Length; k++)
                if (got[k] != want[k]) return false;
            return true;
        }

        /// <summary>§24.1 / §19 п.36: 40 акронимов в ядре EN, 'дем'/'лни' удалены, белый список RU Shift-капса.</summary>
        private static int RunP0aDictChecks(StringBuilder sb)
        {
            string[] acronyms40 =
            {
                "saas", "paas", "iaas", "b2b", "b2c", "ltv", "cac", "mrr", "arr", "nps",
                "ctr", "cpc", "cpm", "cpa", "cpl", "roi", "kpi", "okr", "sla", "nda",
                "kyc", "kyb", "aml", "gmv", "arpu", "ebitda", "mvp", "crm", "erp", "cms",
                "cdn", "dns", "vpn", "tls", "tcp", "udp", "llm", "gpt", "mcp", "rag"
            };
            var distinct = new HashSet<string>(acronyms40);
            var missing = new List<string>();
            foreach (string a in acronyms40)
                if (!WordDict.HasCore(a, 1)) missing.Add(a);
            HashSet<string> allowed = Engine.RuShiftCapsAllowed;

            var checks = new List<KeyValuePair<string, bool>>();
            Check(checks, "P0-A: все 40 акронимов в ядре EN (HasCore)" +
                  (missing.Count == 0 ? "" : " нет: " + string.Join(",", missing.ToArray())),
                  acronyms40.Length == 40 && distinct.Count == 40 && missing.Count == 0);
            Check(checks, "P0-A: 'дем' удалён из RU (V3Removed)", !WordDict.HasCore("дем", 0) && !WordDict.Has("дем", 0));
            Check(checks, "P0-A: 'лни' удалён из RU (V3Removed)", !WordDict.HasCore("лни", 0) && !WordDict.Has("лни", 0));
            Check(checks, "P0-A: белый список RU Shift-капса — 29 слов", allowed.Count == 29);
            Check(checks, "P0-A: белый список содержит что/нет/как/так",
                  allowed.Contains("что") && allowed.Contains("нет") && allowed.Contains("как") && allowed.Contains("так"));
            Check(checks, "P0-A: белый список без 'дем'/'лни'", !allowed.Contains("дем") && !allowed.Contains("лни"));
            Check(checks, "P0-A: 'LTV'/'KYB'/'TLS'/'CRM' — ALL_CAPS-акронимы",
                  Engine.IsAllCapsAcronym(BuildKeys("LTV", false)) && Engine.IsAllCapsAcronym(BuildKeys("KYB", false))
                  && Engine.IsAllCapsAcronym(BuildKeys("TLS", false)) && Engine.IsAllCapsAcronym(BuildKeys("CRM", false)));
            Check(checks, "P0-A: 'YTN'/'XNJ' — ALL_CAPS-гейт ('y' не гласная)",
                  Engine.IsAllCapsAcronym(BuildKeys("YTN", false)) && Engine.IsAllCapsAcronym(BuildKeys("XNJ", false)));
            return Report(sb, "p0a", checks);
        }

        /// <summary>§24.4 / §24.6 п.1: изолированный UI API Engine во временном каталоге
        /// (OverrideDir → Engine(s, false, false) → API → FlushDeferred → файлы → Dispose → очистка).</summary>
        private static int RunUiApiChecks(StringBuilder sb)
        {
            var checks = new List<KeyValuePair<string, bool>>();
            string tmpDir = Path.Combine(Path.GetTempPath(), "os_selftest_ui_" + Guid.NewGuid().ToString("N"));
            Engine engine = null;
            try
            {
                Directory.CreateDirectory(tmpDir);
                SettingsStore.OverrideDir = tmpDir;
                string learnedFile = Path.Combine(tmpDir, "learned.txt");
                string acceptedFile = Path.Combine(tmpDir, "accepted.txt");
                string iniFile = Path.Combine(tmpDir, "settings.ini");

                var st = new Settings();
                st.Exclusions = "bitwarden.exe";
                engine = new Engine(st, false, false);

                // (a) личный стоп-словарь
                bool emptyStart = engine.GetRejectedWords().Count == 0;
                engine.AddRejectedWord("  LTV ");
                engine.AddRejectedWord("kyb");
                engine.AddRejectedWord("   ");
                List<string> afterAdd = engine.GetRejectedWords();
                engine.FlushDeferred();
                List<string> learnedAfterAdd = ReadLines(learnedFile);
                bool acceptedWritten = File.Exists(acceptedFile);
                engine.RemoveRejectedWord(" LTV");
                List<string> afterRemove = engine.GetRejectedWords();
                engine.FlushDeferred();
                List<string> learnedAfterRemove = ReadLines(learnedFile);
                Check(checks, "ui-api (a): стоп-лист Add/Get (trim+lowercase, пустое игнорируется)",
                      emptyStart && SameList(afterAdd, "kyb", "ltv"));
                Check(checks, "ui-api (a): learned.txt + accepted.txt записаны во временный каталог",
                      SameList(learnedAfterAdd, "kyb", "ltv") && acceptedWritten);
                Check(checks, "ui-api (a): RemoveRejectedWord + перезапись learned.txt",
                      SameList(afterRemove, "kyb") && SameList(learnedAfterRemove, "kyb"));

                // (b) тумблер исключения текущего (последнего внешнего) приложения
                engine.SetLastExternalAppForTesting("WindowsTerminal.exe");
                Check(checks, "ui-api (b): SetLastExternalAppForTesting задаёт LastExternalAppName",
                      engine.LastExternalAppName == "WindowsTerminal.exe" && !engine.IsLastExternalAppExcluded());
                bool offNow = engine.ToggleLastExternalAppExclusion();
                engine.FlushDeferred();
                List<string> iniAfterOff = ReadLines(iniFile);
                Check(checks, "ui-api (b): Toggle выключает автозамену и сохраняет settings.ini",
                      offNow && engine.IsAppExcluded("windowsterminal.exe") && engine.IsLastExternalAppExcluded()
                      && iniAfterOff.Contains("Exclusions=bitwarden.exe,windowsterminal.exe"));
                bool onNow = engine.ToggleLastExternalAppExclusion();
                engine.FlushDeferred();
                List<string> iniAfterOn = ReadLines(iniFile);
                Check(checks, "ui-api (b): повторный Toggle включает обратно (settings.ini без процесса)",
                      !onNow && !engine.IsAppExcluded("windowsterminal.exe") && engine.IsAppExcluded("bitwarden.exe")
                      && !engine.IsLastExternalAppExcluded() && iniAfterOn.Contains("Exclusions=bitwarden.exe"));
                engine.SetAppExcluded(" Telegram.EXE ", true);
                bool tgOn = engine.IsAppExcluded("telegram.exe");
                engine.SetAppExcluded("telegram.exe", false);
                Check(checks, "ui-api (b): SetAppExcluded / IsAppExcluded (нормализация имени)",
                      tgOn && !engine.IsAppExcluded("telegram.exe") && engine.S.Exclusions == "bitwarden.exe");
                bool offAgain = engine.ToggleLastExternalAppExclusion();
                engine.SetLastExternalAppForTesting("");
                Check(checks, "ui-api (b): пустое имя сбрасывает внешнее приложение, Toggle — без изменений",
                      offAgain && engine.LastExternalAppName == "" && !engine.ToggleLastExternalAppExclusion()
                      && engine.S.Exclusions == "bitwarden.exe,windowsterminal.exe");

                // (c) сброс к заводским настройкам (Exclusions и learned.txt сохраняются)
                engine.S.ThemeMode = 2;
                engine.S.ShowPopup = false;
                engine.S.DevLog = true;
                engine.S.MinWordLen = 5;
                engine.S.DoubleShiftSwitch = false;
                engine.S.StartWithWindows = true;
                engine.ResetSettingsToDefaults();
                engine.FlushDeferred();
                var def = new Settings();
                Settings res = engine.S;
                List<string> ini = ReadLines(iniFile);
                Check(checks, "ui-api (c): ResetSettingsToDefaults — тумблеры/тема/длина по умолчанию",
                      res.ThemeMode == def.ThemeMode && res.ShowPopup == def.ShowPopup && res.DevLog == def.DevLog
                      && res.MinWordLen == def.MinWordLen && res.DoubleShiftSwitch == def.DoubleShiftSwitch
                      && res.StartWithWindows == def.StartWithWindows && res.DefaultsV == def.DefaultsV);
                Check(checks, "ui-api (c): Exclusions и стоп-лист сохранены",
                      res.Exclusions == "bitwarden.exe,windowsterminal.exe" && SameList(engine.GetRejectedWords(), "kyb")
                      && SameList(ReadLines(learnedFile), "kyb"));
                Check(checks, "ui-api (c): сброс сохранён в settings.ini временного каталога",
                      ini.Contains("ThemeMode=" + def.ThemeMode) && ini.Contains("ShowPopup=1") && ini.Contains("DevLog=0")
                      && ini.Contains("MinWordLen=" + def.MinWordLen)
                      && ini.Contains("Exclusions=bitwarden.exe,windowsterminal.exe"));

                engine.Dispose();
                engine = null;
            }
            catch (Exception ex)
            {
                Check(checks, "ui-api: исключение " + ex.GetType().Name + ": " + ex.Message, false);
            }
            finally
            {
                if (engine != null)
                {
                    try { engine.Dispose(); } catch (Exception) { }
                }
                SettingsStore.OverrideDir = null;
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch (Exception) { }
            }
            Check(checks, "ui-api: OverrideDir = null и временный каталог удалён",
                  SettingsStore.OverrideDir == null && !Directory.Exists(tmpDir));
            return Report(sb, "ui-api", checks);
        }

        /// <summary>Сложение тиков с переполнением (паритет Environment.TickCount).</summary>
        private static int Tick(int baseTick, int deltaMs)
        {
            return unchecked(baseTick + deltaMs);
        }

        /// <summary>v1.4.1 §25.2 п.3: детерминированные проверки ManualSession — явный nowTick
        /// (без Thread.Sleep), база времени у границы переполнения TickCount. Engine — строго во
        /// временном OverrideDir, заданном ДО конструктора; FlushDeferred + Dispose до удаления
        /// каталога, прежний OverrideDir восстанавливается в finally.</summary>
        private static int RunManualSessionChecks(StringBuilder sb)
        {
            var checks = new List<KeyValuePair<string, bool>>();
            string prevOverride = SettingsStore.OverrideDir;
            string tmpDir = Path.Combine(Path.GetTempPath(), "os_selftest_ms_" + Guid.NewGuid().ToString("N"));
            Engine engine = null;
            try
            {
                Directory.CreateDirectory(tmpDir);
                SettingsStore.OverrideDir = tmpDir;
                string iniFile = Path.Combine(tmpDir, "settings.ini");

                var st = new Settings();
                st.Exclusions = "windowsterminal.exe";
                engine = new Engine(st, false, false);
                engine.UiFormHandle = new IntPtr(0x7E57A001);
                engine.SandboxHandle = new IntPtr(0x7E57A003);
                ManualSession ms = engine.ManualSessionState;
                IntPtr extA = new IntPtr(0x7E57B001);
                IntPtr extB = new IntPtr(0x7E57B003);
                int t0 = int.MaxValue - 20000; // интервалы пересекают переполнение TickCount

                Check(checks, "константы 40000/5000, дефолт LockAutoAfterManualSwitch=1, DefaultsV=11",
                      ManualSession.SessionPauseMs == 40000 && ManualSession.PreInputGraceMs == 5000
                      && st.LockAutoAfterManualSwitch && st.DefaultsV == 11 && !ms.Locked);

                engine.SetExternalForegroundForTesting(extA, "telegram.exe");

                // (1) взведение после долгого простоя обновляет часы ввода — первая буква лок не снимает
                engine.NoteRealKeyDownForSession(0x41, t0);
                int tArm1 = Tick(t0, 100000);
                engine.ArmManualLock(tArm1);
                bool armClocks = ms.Locked && !ms.HasTyped && ms.ArmedTick == tArm1 && ms.LastInputTick == tArm1;
                engine.NoteRealKeyDownForSession(0x47, Tick(tArm1, 300));
                engine.NoteSessionKey(0x47, false, false, false);
                Check(checks, "(1) взведение после простоя >40 с: часы ввода = момент взведения, первая буква лок держит",
                      armClocks && ms.Locked && ms.HasTyped && ms.LastInputTick == Tick(tArm1, 300));

                // (2) несколько слов подряд (и спустя >10 с от взведения) блокируются воротами шага 3
                int tArm2 = Tick(t0, 200000);
                engine.ArmManualLock(tArm2);
                string[] sessionWords = { "ghbdtn", "vbh", "ntcn" };
                int tWord = tArm2;
                bool allBlocked = true;
                foreach (string sw in sessionWords)
                {
                    for (int ci = 0; ci <= sw.Length; ci++) // буквы + пробел
                    {
                        tWord = Tick(tWord, 1500);
                        engine.NoteRealKeyDownForSession(ci < sw.Length ? 0x41 : 0x20, tWord);
                        engine.NoteSessionKey(ci < sw.Length ? 0x41 : 0x20, false, false, false);
                    }
                    if (engine.CheckManualSessionGate(false, tWord)) allBlocked = false;
                }
                string mapped1, mapped2;
                Engine.WordDecision dPrivet = Evaluate("ghbdtn", false, 0x20, false, false, out mapped1);
                Engine.WordDecision dTest = Evaluate("ntcn", false, 0x20, false, false, out mapped2);
                bool evalWouldConvert = dPrivet != null && dPrivet.Convert && dTest != null && dTest.Convert;
                Check(checks, "(2) 'ghbdtn','vbh','ntcn' подряд заблокированы (и спустя " +
                      unchecked(tWord - tArm2) / 1000 + " с > 10 с от взведения), EvaluateWord их конвертирует",
                      allBlocked && ms.Locked && unchecked(tWord - tArm2) > 10000 && evalWouldConvert);
                Check(checks, "(2) manual: true ворота не блокируют, лок остаётся",
                      engine.CheckManualSessionGate(true, Tick(tWord, 100)) && ms.Locked);

                // (3) пауза 35 с держит лок, 40 с снимает; F8 и модификаторы таймер не продлевают
                int tArm3 = Tick(t0, 300000);
                engine.ArmManualLock(tArm3);
                engine.NoteRealKeyDownForSession(0x41, Tick(tArm3, 1000));
                bool keep35 = !engine.CheckManualSessionGate(false, Tick(tArm3, 36000)) && ms.Locked;
                bool keep39 = !engine.CheckManualSessionGate(false, Tick(tArm3, 40999)) && ms.Locked;
                bool off40 = engine.CheckManualSessionGate(false, Tick(tArm3, 41000)) && !ms.Locked;
                Check(checks, "(3) ворота: пауза 35 с держит лок, 40.0 с снимает и пропускает слово",
                      keep35 && keep39 && off40);

                int tArm4 = Tick(t0, 400000);
                engine.ArmManualLock(tArm4);
                engine.NoteRealKeyDownForSession(0x77, Tick(tArm4, 30000)); // F8
                engine.NoteRealKeyDownForSession(0xA0, Tick(tArm4, 31000)); // левый Shift
                bool f8NoClock = ms.LastInputTick == tArm4 && ms.Locked;
                bool f8Gate = engine.CheckManualSessionGate(false, Tick(tArm4, 40000)) && !ms.Locked;
                Check(checks, "(3) F8 и модификаторы не продлевают таймер 40 с", f8NoClock && f8Gate);

                int tArm5 = Tick(t0, 500000);
                engine.ArmManualLock(tArm5);
                engine.NoteRealKeyDownForSession(0x41, Tick(tArm5, 39999));
                bool keyKeep = ms.Locked;
                engine.NoteRealKeyDownForSession(0x41, Tick(tArm5, 79999));
                bool keyOff = !ms.Locked && ms.LastInputTick == Tick(tArm5, 79999);
                Check(checks, "(3) keydown после простоя >= 40 с снимает лок, < 40 с — держит", keyKeep && keyOff);

                // (4) Armed vs Typing: клик мышью
                int tM = Tick(t0, 600000);
                engine.ArmManualLock(tM);
                engine.NoteMouseDownForSession(false, Tick(tM, 1000));
                bool mArmedKeep = ms.Locked;
                engine.NoteMouseDownForSession(false, Tick(tM, 5000));
                bool mArmedOff = !ms.Locked;
                engine.ArmManualLock(tM);
                engine.NoteSessionKey(0x41, false, false, false);
                engine.NoteMouseDownForSession(true, Tick(tM, 100));
                bool mOwnKeep = ms.Locked;
                engine.NoteMouseDownForSession(false, Tick(tM, 200));
                bool mTypingOff = !ms.Locked;
                Check(checks, "(4) клик: Armed < 5 с держит, >= 5 с снимает; свой UI держит, Typing — снимает",
                      mArmedKeep && mArmedOff && mOwnKeep && mTypingOff);

                // (4) смена окна: Armed/Typing, свой UI, возврат в то же внешнее окно
                int tW = Tick(t0, 700000);
                engine.SetExternalForegroundForTesting(extB, "notepad.exe");
                engine.ArmManualLock(tW);
                engine.NoteForegroundChangeForSession(extB, extA, Tick(tW, 1000));
                bool wArmedKeep = ms.Locked;
                engine.NoteForegroundChangeForSession(extB, extA, Tick(tW, 5000));
                bool wArmedOff = !ms.Locked;
                engine.SetExternalForegroundForTesting(extA, "telegram.exe");
                engine.ArmManualLock(tW);
                engine.NoteSessionKey(0x41, false, false, false);
                engine.NoteForegroundChangeForSession(engine.UiFormHandle, extA, Tick(tW, 100));
                bool wOwnKeep = ms.Locked;
                engine.NoteForegroundChangeForSession(extA, extA, Tick(tW, 200));
                bool wReturnKeep = ms.Locked;
                engine.SetExternalForegroundForTesting(extB, "notepad.exe");
                engine.NoteForegroundChangeForSession(extB, extA, Tick(tW, 300));
                bool wTypingOff = !ms.Locked;
                Check(checks, "(4) смена окна: Armed < 5 с держит, >= 5 с снимает; свой UI и возврат в то же окно держат, Typing — снимает",
                      wArmedKeep && wArmedOff && wOwnKeep && wReturnKeep && wTypingOff);

                // (4) стрелки/навигация/Esc/Tab/F-клавиши и Ctrl+буква — не набор; Backspace и Shift-знак — набор
                int tN = Tick(t0, 800000);
                engine.ArmManualLock(tN);
                int[] navKeys = { 0x25, 0x26, 0x27, 0x28, 0x21, 0x22, 0x24, 0x23, 0x1B, 0x09, 0x74 };
                int tNav = tN;
                foreach (int nk in navKeys)
                {
                    tNav = Tick(tNav, 300);
                    engine.NoteRealKeyDownForSession(nk, tNav);
                    engine.NoteSessionKey(nk, false, false, false);
                }
                engine.NoteSessionKey(0x41, false, true, false); // Ctrl+A
                bool navKeep = ms.Locked && !ms.HasTyped;
                engine.NoteSessionKey(0x08, false, false, false);
                bool bsTyped = ms.Locked && ms.HasTyped;
                engine.ArmManualLock(tN);
                engine.NoteSessionKey(0x31, true, false, false); // Shift+1 = '!'
                bool sepTyped = ms.HasTyped;
                Check(checks, "(4) стрелки/навигация/Esc/Tab/F5/Ctrl+A лок держат без HasTyped; Backspace и '!' — Typing",
                      navKeep && bsTyped && sepTyped);

                // (4) внешнее исключённое приложение: набор → Typing, голый Enter снимает лок
                int tE = Tick(t0, 900000);
                engine.SetExternalForegroundForTesting(extA, "windowsterminal.exe");
                bool exclHere = engine.IsExcludedHereForTesting() && !engine.IsInOwnUiOutsideSandbox();
                engine.ArmManualLock(tE);
                engine.NoteSessionKey(0x4C, false, false, true);
                bool exTyped = ms.Locked && ms.HasTyped;
                engine.NoteSessionKey(0x0D, false, false, true);
                bool exEnterOff = !ms.Locked;
                Check(checks, "(4) исключённое приложение: набор переводит в Typing, голый Enter снимает лок",
                      exclHere && exTyped && exEnterOff);

                // (4) свой UI вне песочницы: набор и Enter пропускаются (лок внешнего окна цел)
                engine.ArmManualLock(tE);
                engine.SetOwnForegroundForTesting("openswitcher.exe", false);
                bool ownOutside = engine.IsInOwnUiOutsideSandbox() && engine.IsExcludedHereForTesting();
                engine.NoteSessionKey(0x4C, false, false, true);
                bool ownNoTyped = ms.Locked && !ms.HasTyped;
                ms.HasTyped = true;
                engine.NoteSessionKey(0x0D, false, false, true);
                bool ownEnterKeep = ms.Locked;
                engine.ArmManualLock(tE);
                engine.SetOwnForegroundForTesting("openswitcher.exe", true);
                bool inSandbox = !engine.IsInOwnUiOutsideSandbox() && !engine.IsExcludedHereForTesting();
                engine.NoteSessionKey(0x4C, false, false, false);
                bool sandboxTyped = ms.Locked && ms.HasTyped;
                Check(checks, "(4) свой UI вне песочницы: набор и Enter не трогают лок; в песочнице набор — Typing",
                      ownOutside && ownNoTyped && ownEnterKeep && inSandbox && sandboxTyped);

                // (4) Enter: снятие лока строго ПОСЛЕ ворот CheckManualSessionGate / TryConvertWord (FixOnEnter)
                int tH = Tick(t0, 1000000);
                engine.SetExternalForegroundForTesting(extB, "notepad.exe");
                engine.S.FixOnEnter = true;
                engine.ArmManualLock(tH);
                engine.NoteSessionKey(0x41, false, false, false);
                bool convertCalled = false;
                bool lockedAtConvert = false;
                bool typedAtConvert = false;
                bool gateAtConvert = true;
                Engine gateEngine = engine;
                ManualSession gateMs = ms;
                bool enterConverted = engine.HandleEnterForSession(BuildKeys("ghbdtn", false), false, false,
                    delegate(List<KeyRec> enterWord)
                    {
                        convertCalled = enterWord != null && enterWord.Count == 6;
                        lockedAtConvert = gateMs.Locked;
                        typedAtConvert = gateMs.HasTyped;
                        gateAtConvert = gateEngine.CheckManualSessionGate(false, Tick(tH, 2000));
                        return gateAtConvert;
                    });
                Check(checks, "(4) голый Enter: FixOnEnter-ворота видят активный лок (слово не перевёрнуто), лок снят ПОСЛЕ",
                      convertCalled && lockedAtConvert && typedAtConvert && !gateAtConvert && !enterConverted && !ms.Locked);

                engine.ArmManualLock(tH);
                bool shiftConvertCalled = false;
                engine.HandleEnterForSession(BuildKeys("ghbdtn", false), true, false,
                    delegate(List<KeyRec> shiftWord) { shiftConvertCalled = true; return false; });
                bool shiftEnterKeep = !shiftConvertCalled && ms.Locked && ms.HasTyped;
                engine.HandleEnterForSession(BuildKeys("ghbdtn", false), false, true,
                    delegate(List<KeyRec> ctrlWord) { return false; });
                bool ctrlEnterKeep = ms.Locked;
                Check(checks, "(4) Shift+Enter держит лок и переводит в Typing; Ctrl+Enter лок не трогает",
                      shiftEnterKeep && ctrlEnterKeep);

                engine.ArmManualLock(tH);
                engine.HandleEnterForSession(new List<KeyRec>(), false, false,
                    delegate(List<KeyRec> armedWord) { return false; });
                bool armedEnterKeep = ms.Locked && !ms.HasTyped;
                engine.S.FixOnEnter = false;
                bool noFixCalled = false;
                engine.NoteSessionKey(0x41, false, false, false);
                engine.HandleEnterForSession(BuildKeys("ghbdtn", false), false, false,
                    delegate(List<KeyRec> noFixWord) { noFixCalled = true; return false; });
                bool noFixOff = !noFixCalled && !ms.Locked;
                engine.S.FixOnEnter = true;
                Check(checks, "(4) голый Enter в фазе Armed лок держит; при FixOnEnter=0 снимает без проверки слова",
                      armedEnterKeep && noFixOff);

                // (4) Apply с выключенной настройкой и снятие паузы ToggleAuto немедленно сбрасывают лок
                int tS = Tick(t0, 1100000);
                engine.ArmManualLock(tS);
                engine.NoteSessionKey(0x41, false, false, false);
                engine.S.LockAutoAfterManualSwitch = false;
                engine.Apply(engine.S);
                bool applyOff = !ms.Locked && !ms.HasTyped;
                engine.ArmManualLock(tS);
                bool armDisabled = !ms.Locked;
                engine.S.LockAutoAfterManualSwitch = true;
                engine.Apply(engine.S);
                engine.ArmManualLock(tS);
                bool applyOnKeep = ms.Locked;
                Check(checks, "(4) Apply(LockAutoAfterManualSwitch=0) сбрасывает лок и не взводит; =1 не трогает",
                      applyOff && armDisabled && applyOnKeep);

                engine.S.Paused = true;
                engine.ArmManualLock(tS);
                bool pausedLocked = ms.Locked;
                engine.ToggleAuto();
                bool unpausedOff = !engine.S.Paused && !ms.Locked;
                engine.FlushDeferred();
                Check(checks, "(4) ToggleAuto: снятие паузы сбрасывает лок, settings.ini во временном каталоге",
                      pausedLocked && unpausedOff && ReadLines(iniFile).Contains("Paused=0"));

                // (5) миграция DefaultsV=10, LockAutoAfterManualSwitch=0 → 11 / 1 (изолированный каталог)
                File.WriteAllText(iniFile, "DefaultsV=10\r\nLockAutoAfterManualSwitch=0\r\n");
                Settings migrated = SettingsStore.Load();
                List<string> iniMigrated = ReadLines(iniFile);
                Check(checks, "(5) миграция DefaultsV=10 + Lock=0 → DefaultsV=11 + Lock=1 (сохранено в settings.ini)",
                      migrated.DefaultsV == 11 && migrated.LockAutoAfterManualSwitch
                      && iniMigrated.Contains("DefaultsV=11") && iniMigrated.Contains("LockAutoAfterManualSwitch=1"));
                File.WriteAllText(iniFile, "DefaultsV=11\r\nLockAutoAfterManualSwitch=0\r\n");
                Settings kept = SettingsStore.Load();
                Check(checks, "(5) DefaultsV=11: выбор пользователя Lock=0 сохраняется (миграция однократная)",
                      kept.DefaultsV == 11 && !kept.LockAutoAfterManualSwitch);
                string cleanDir = Path.Combine(tmpDir, "clean");
                Directory.CreateDirectory(cleanDir);
                SettingsStore.OverrideDir = cleanDir;
                Settings fresh = SettingsStore.Load();
                SettingsStore.OverrideDir = tmpDir;
                Check(checks, "(5) чистая установка: DefaultsV=11, Lock=1, settings.ini создан",
                      fresh.DefaultsV == 11 && fresh.LockAutoAfterManualSwitch
                      && File.Exists(Path.Combine(cleanDir, "settings.ini")));

                // (5) LastExternalAppName: своё окно с непустым _fgProc → "", внешнее → его процесс
                engine.SetOwnForegroundForTesting("openswitcher.exe", false);
                bool ownName = engine.LastExternalAppName == "";
                engine.SetExternalForegroundForTesting(extB, "notepad.exe");
                bool extName = engine.LastExternalAppName == "notepad.exe";
                Check(checks, "(5) LastExternalAppName: своё окно ('openswitcher.exe') → \"\", внешнее → 'notepad.exe'",
                      ownName && extName);

                engine.FlushDeferred();
                engine.Dispose();
                engine = null;
            }
            catch (Exception ex)
            {
                Check(checks, "исключение " + ex.GetType().Name + ": " + ex.Message, false);
            }
            finally
            {
                if (engine != null)
                {
                    try { engine.FlushDeferred(); engine.Dispose(); } catch (Exception) { }
                }
                SettingsStore.OverrideDir = prevOverride;
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch (Exception) { }
            }
            Check(checks, "OverrideDir восстановлен и временный каталог удалён",
                  SettingsStore.OverrideDir == prevOverride && !Directory.Exists(tmpDir));
            return Report(sb, "manual-session", checks);
        }

        /// <summary>v1.4.2 §26.4: регрессии и модульные проверки всех трёх столпов (буквенная длина,
        /// физика разделителя, слой WordDataWritten и правило twin-surface dict). Строгий C# 5.</summary>
        private static int RunV142Checks(StringBuilder sb)
        {
            var checks = new List<KeyValuePair<string, bool>>();

            // 1. IsBlockedByCamelCase + URL-исключение
            List<KeyRec> kHttp = BuildKeys("реезЖ", true);
            List<KeyRec> kHttps = BuildKeys("реезыЖ", true);
            List<KeyRec> kHttpCaps = new List<KeyRec>(kHttp);
            kHttpCaps[kHttpCaps.Count - 1] = new KeyRec(0xBA, false, true);
            Check(checks, "camel: 'реезЖ' -> 'http:' URL-исключение пропускается",
                  !Engine.IsBlockedByCamelCase(kHttp, 0, "http:", 1));
            Check(checks, "camel: 'реезыЖ' -> 'https:' URL-исключение пропускается",
                  !Engine.IsBlockedByCamelCase(kHttps, 0, "https:", 1));
            Check(checks, "camel: 'реезЖ' с CapsLock на 'Ж' блокируется",
                  Engine.IsBlockedByCamelCase(kHttpCaps, 0, "http:", 1));
            Check(checks, "camel: 'РеЕзЖ' (camelCase в префиксе) блокируется",
                  Engine.IsBlockedByCamelCase(BuildKeys("РеЕзЖ", true), 0, "Http:", 1));
            Check(checks, "camel: 'тестЖ' (не http:/https:) блокируется",
                  Engine.IsBlockedByCamelCase(BuildKeys("тестЖ", true), 0, "ntcn:", 1));
            Check(checks, "camel: 'key:val' блокируется",
                  Engine.IsBlockedByCamelCase(BuildKeys("key:val", false), 1, "лунЖмфд", 0));
            Check(checks, "camel: 'JoeSnow' блокируется",
                  Engine.IsBlockedByCamelCase(BuildKeys("JoeSnow", false), 1, "ОщуЫтщц", 0));

            // 2. HasTrailingPunct
            Check(checks, "trailing-punct: ,.;:!?\"' распознаются, чистые буквы/пусто — нет",
                  Engine.HasTrailingPunct("привет,") && Engine.HasTrailingPunct("hello.") &&
                  Engine.HasTrailingPunct("http:") && Engine.HasTrailingPunct("да;") &&
                  Engine.HasTrailingPunct("да!") && Engine.HasTrailingPunct("да?") &&
                  Engine.HasTrailingPunct("да\"") && Engine.HasTrailingPunct("да'") &&
                  !Engine.HasTrailingPunct("привет") && !Engine.HasTrailingPunct("") &&
                  !Engine.HasTrailingPunct(null) && !Engine.HasTrailingPunct("какой-то"));

            // 3. IsPlausibleWordEnd + TwoLetterAllowedEnd
            Check(checks, "sep: Space (с/без Shift), голый Enter, ')' и 0 всегда допустимы",
                  Engine.IsPlausibleWordEnd("привет,", "привет", 1, 0, 0, false) &&
                  Engine.IsPlausibleWordEnd("привет,", "привет", 1, 0, 0x20, false) &&
                  Engine.IsPlausibleWordEnd("привет,", "привет", 1, 0, 0x20, true) &&
                  Engine.IsPlausibleWordEnd("привет,", "привет", 1, 0, 0x0D, false) &&
                  Engine.IsPlausibleWordEnd("привет,", "привет", 1, 0, 0x30, true));
            Check(checks, "sep: URL http:/https: + голый '/' в RU -> EN допустим (до HasTrailingPunct)",
                  Engine.IsPlausibleWordEnd("http:", "http", 0, 1, 0xBF, false) &&
                  Engine.IsPlausibleWordEnd("https:", "https", 0, 1, 0xBF, false));
            Check(checks, "sep: двойная пунктуация — только RU '\"' (Shift+2) в EN -> RU",
                  Engine.IsPlausibleWordEnd("привет,", "привет", 1, 0, 0x32, true) &&
                  !Engine.IsPlausibleWordEnd("привет,", "привет", 1, 0, 0xBF, true) &&
                  !Engine.IsPlausibleWordEnd("hello,", "hello", 0, 1, 0x32, true) &&
                  !Engine.IsPlausibleWordEnd("hello,", "hello", 0, 1, 0xBF, true) &&
                  !Engine.IsPlausibleWordEnd("hello,", "hello", 0, 1, 0xBF, false));
            Check(checks, "sep: RU -> EN блокирует голый '/' и Shift+2..8 (включая Shift+5/8), пропускает Shift+'/'",
                  !Engine.IsPlausibleWordEnd("what", "what", 0, 1, 0xBF, false) &&
                  !Engine.IsPlausibleWordEnd("what", "what", 0, 1, 0x32, true) &&
                  !Engine.IsPlausibleWordEnd("what", "what", 0, 1, 0x33, true) &&
                  !Engine.IsPlausibleWordEnd("what", "what", 0, 1, 0x34, true) &&
                  !Engine.IsPlausibleWordEnd("what", "what", 0, 1, 0x35, true) &&
                  !Engine.IsPlausibleWordEnd("what", "what", 0, 1, 0x36, true) &&
                  !Engine.IsPlausibleWordEnd("what", "what", 0, 1, 0x37, true) &&
                  !Engine.IsPlausibleWordEnd("what", "what", 0, 1, 0x38, true) &&
                  Engine.IsPlausibleWordEnd("what", "what", 0, 1, 0xBF, true));
            Check(checks, "2-let-end: Space(с/без Shift), Enter, '/', Shift+1/2/4/5/6/7/8/0/'/', ,.;'",
                  !Engine.TwoLetterAllowedEnd(0, false) &&
                  Engine.TwoLetterAllowedEnd(0x20, false) && Engine.TwoLetterAllowedEnd(0x20, true) &&
                  Engine.TwoLetterAllowedEnd(0x0D, false) && !Engine.TwoLetterAllowedEnd(0x0D, true) &&
                  Engine.TwoLetterAllowedEnd(0xBF, false) && Engine.TwoLetterAllowedEnd(0xBF, true) &&
                  Engine.TwoLetterAllowedEnd(0x31, true) && Engine.TwoLetterAllowedEnd(0x32, true) &&
                  !Engine.TwoLetterAllowedEnd(0x33, true) && Engine.TwoLetterAllowedEnd(0x34, true) &&
                  Engine.TwoLetterAllowedEnd(0x35, true) && Engine.TwoLetterAllowedEnd(0x36, true) &&
                  Engine.TwoLetterAllowedEnd(0x37, true) && Engine.TwoLetterAllowedEnd(0x38, true) &&
                  Engine.TwoLetterAllowedEnd(0x30, true) &&
                  Engine.TwoLetterAllowedEnd(0xBC, false) && Engine.TwoLetterAllowedEnd(0xBE, false) &&
                  Engine.TwoLetterAllowedEnd(0xBA, false) && Engine.TwoLetterAllowedEnd(0xDE, false));

            // 4. Регрессии EvaluateWord: буквенная длина, I'm/I'd, разделители, URL, ГОСТ/IT, twin-surface dict
            string m;
            Engine.WordDecision dRubSpace = Evaluate("руб", true, 0x20, false, false, out m);
            Engine.WordDecision dRubQ = Evaluate("руб", true, 0xBF, true, false, out m);
            Engine.WordDecision dFeyu = Evaluate("фею", true, 0x20, false, false, out m);
            Engine.WordDecision dVs1 = Evaluate("vs,", false, 0x20, false, false, out m);
            Engine.WordDecision dVs2 = Evaluate("vs..", false, 0x20, false, false, out m);
            Engine.WordDecision dVs3 = Evaluate("vs...", false, 0x20, false, false, out m);
            Engine.WordDecision dTvComma = Evaluate("tv,", false, 0x20, false, false, out m);
            Check(checks, "len: 'руб', 'руб'+?, 'фею', 'vs,', 'vs..', 'vs...', 'tv,' -> below MinWordLen",
                  dRubSpace != null && !dRubSpace.Convert && dRubSpace.Reason.StartsWith("below MinWordLen", StringComparison.Ordinal) &&
                  dRubQ != null && !dRubQ.Convert && dRubQ.Reason.StartsWith("below MinWordLen", StringComparison.Ordinal) &&
                  dFeyu != null && !dFeyu.Convert && dFeyu.Reason.StartsWith("below MinWordLen", StringComparison.Ordinal) &&
                  dVs1 != null && !dVs1.Convert && dVs1.Reason.StartsWith("below MinWordLen", StringComparison.Ordinal) &&
                  dVs2 != null && !dVs2.Convert && dVs2.Reason.StartsWith("below MinWordLen", StringComparison.Ordinal) &&
                  dVs3 != null && !dVs3.Convert && dVs3.Reason.StartsWith("below MinWordLen", StringComparison.Ordinal) &&
                  dTvComma != null && !dTvComma.Convert && dTvComma.BestText == "ем," &&
                  dTvComma.Reason.StartsWith("below MinWordLen", StringComparison.Ordinal));

            Engine.WordDecision dHeComma = Evaluate("he,", false, 0x20, false, false, out m);
            Engine.WordDecision dAtDot = Evaluate("at.", false, 0x20, false, false, out m);
            Engine.WordDecision dDmDot = Evaluate("dm.", false, 0x20, false, false, out m);
            Check(checks, "protect: 'he,'/'at.' -> en-word protected, 'dm.' ('вью') -> score",
                  dHeComma != null && !dHeComma.Convert && dHeComma.Reason.StartsWith("en-word protected", StringComparison.Ordinal) &&
                  dAtDot != null && !dAtDot.Convert && dAtDot.Reason.StartsWith("en-word protected", StringComparison.Ordinal) &&
                  dDmDot != null && !dDmDot.Convert && dDmDot.BestText == "вью" &&
                  dDmDot.Reason.StartsWith("score", StringComparison.Ordinal));

            Engine.WordDecision dIm = Evaluate("I'm", false, 0x20, false, false, out m);
            Engine.WordDecision dId = Evaluate("I'd", false, 0x20, false, false, out m);
            Check(checks, "en-contraction: \"I'm\" и \"I'd\" отклоняются с причиной en-contraction",
                  dIm != null && !dIm.Convert && dIm.Reason.StartsWith("en-contraction", StringComparison.Ordinal) &&
                  dId != null && !dId.Convert && dId.Reason.StartsWith("en-contraction", StringComparison.Ordinal));

            Engine.WordDecision dLfDots = Evaluate("lf..", false, 0x20, false, false, out m);
            Engine.WordDecision dYtComma = Evaluate("yt,", false, 0x20, false, false, out m);
            Engine.WordDecision dDj = Evaluate("dj", false, 0x20, false, false, out m);
            Engine.WordDecision dDjDots = Evaluate("dj..", false, 0x20, false, false, out m);
            Engine.WordDecision dDjDot = Evaluate("dj.", false, 0x20, false, false, out m);
            Engine.WordDecision dLfQuote = Evaluate("lf", false, 0x32, true, false, out m);
            Engine.WordDecision dLfShiftSp = Evaluate("Lf", false, 0x20, true, false, out m);
            Check(checks, "2-let+tail: lf..->да.., yt,->не,, dj->во, dj..->во.., dj.->вою, lf+Shift+2->да, Lf+Shift+Space->Да",
                  dLfDots != null && dLfDots.Convert && dLfDots.BestText == "да.." &&
                  dYtComma != null && dYtComma.Convert && dYtComma.BestText == "не," &&
                  dDj != null && dDj.Convert && dDj.BestText == "во" &&
                  dDjDots != null && dDjDots.Convert && dDjDots.BestText == "во.." &&
                  dDjDot != null && dDjDot.Convert && dDjDot.BestText == "вою" &&
                  dLfQuote != null && dLfQuote.Convert && dLfQuote.BestText == "да" &&
                  dLfShiftSp != null && dLfShiftSp.Convert && dLfShiftSp.BestText == "Да");

            Engine.WordDecision dHelloCommaSp = Evaluate("руддщб", true, 0x20, false, false, out m);
            Engine.WordDecision dHelloCommaQ = Evaluate("руддщб", true, 0xBF, true, false, out m);
            Engine.WordDecision dHelloCommaSl = Evaluate("руддщб", true, 0xBF, false, false, out m);
            Engine.WordDecision dPrivetQuote = Evaluate("ghbdtn,", false, 0x32, true, false, out m);
            Engine.WordDecision dSekSl = Evaluate("сек", true, 0xBF, false, false, out m);
            Engine.WordDecision dSek5 = Evaluate("сек", true, 0x35, true, false, out m);
            Engine.WordDecision dSek8 = Evaluate("сек", true, 0x38, true, false, out m);
            Engine.WordDecision dSek6 = Evaluate("сек", true, 0x36, true, false, out m);
            Engine.WordDecision dSek4 = Evaluate("сек", true, 0x34, true, false, out m);
            Engine.WordDecision dSek7 = Evaluate("сек", true, 0x37, true, false, out m);
            Engine.WordDecision dWhatQ = Evaluate("црфе", true, 0xBF, true, false, out m);
            Engine.WordDecision dWhat7 = Evaluate("црфе", true, 0x37, true, false, out m);
            Engine.WordDecision dWhatSl = Evaluate("црфе", true, 0xBF, false, false, out m);
            Engine.WordDecision dHttp = Evaluate("реезЖ", true, 0xBF, false, false, out m);
            Engine.WordDecision dHttps = Evaluate("реезыЖ", true, 0xBF, false, false, out m);
            Check(checks, "sep-eval: 'руддщб'+Space->hello,, +? и +/ -> incompatible-sep; 'ghbdtn,'+Shift+2->привет,",
                  dHelloCommaSp != null && dHelloCommaSp.Convert && dHelloCommaSp.BestText == "hello," &&
                  dHelloCommaQ != null && !dHelloCommaQ.Convert && dHelloCommaQ.Reason.StartsWith("incompatible-sep", StringComparison.Ordinal) &&
                  dHelloCommaSl != null && !dHelloCommaSl.Convert && dHelloCommaSl.Reason.StartsWith("incompatible-sep", StringComparison.Ordinal) &&
                  dPrivetQuote != null && dPrivetQuote.Convert && dPrivetQuote.BestText == "привет,");
            Check(checks, "sep-eval: 'сек'+(/,Shift+4/5/6/7/8) -> keep; 'црфе'+Shift+'/'->what, +Shift+7/+bare '/' -> incompatible-sep",
                  dSekSl != null && !dSekSl.Convert && dSek5 != null && !dSek5.Convert &&
                  dSek8 != null && !dSek8.Convert && dSek6 != null && !dSek6.Convert &&
                  dSek4 != null && !dSek4.Convert && dSek7 != null && !dSek7.Convert &&
                  dWhatQ != null && dWhatQ.Convert && dWhatQ.BestText == "what" &&
                  dWhat7 != null && !dWhat7.Convert && dWhat7.Reason.StartsWith("incompatible-sep", StringComparison.Ordinal) &&
                  dWhatSl != null && !dWhatSl.Convert && dWhatSl.Reason.StartsWith("incompatible-sep", StringComparison.Ordinal));
            Check(checks, "url-eval: 'реезЖ'+'/' -> 'http:', 'реезыЖ'+'/' -> 'https:'",
                  dHttp != null && dHttp.Convert && dHttp.BestText == "http:" &&
                  dHttps != null && dHttps.Convert && dHttps.BestText == "https:");

            // 5. Нетавтологичный тест accepted.txt ('тщб' -> 'no,')
            Check(checks, "accepted: !PossibleWord('тщб', 0) && HasCore('no', 1) && !ShouldKeepAcceptedEntry('тщб')",
                  !LanguageTables.PossibleWord("тщб", 0) && WordDict.HasCore("no", 1) &&
                  !Engine.ShouldKeepAcceptedEntry("тщб"));

            // 6. Слой WordDataWritten (1475), изоляция Has vs HasCore, 28 ГОСТ + 5 двубуквенных, V3Removed
            string[] coreAdded = { "руб", "сек", "тыс", "млн", "млрд", "стр", "ндс", "инн", "фио", "гост", "ем", "во", "ко", "ох", "со" };
            bool allCoreAdded = true;
            for (int i = 0; i < coreAdded.Length; i++)
                if (!WordDict.HasCore(coreAdded[i], 0)) { allCoreAdded = false; break; }
            Check(checks, "dict: WordDict.RuWritten.Count == 1475; 'жую'/'вью'/'созвон'/'промпт' только в Has (не HasCore)",
                  WordDict.RuWritten.Count == 1475 &&
                  WordDict.Has("жую", 0) && !WordDict.HasCore("жую", 0) &&
                  WordDict.Has("вью", 0) && !WordDict.HasCore("вью", 0) &&
                  WordDict.Has("созвон", 0) && !WordDict.HasCore("созвон", 0) &&
                  WordDict.Has("промпт", 0) && !WordDict.HasCore("промпт", 0));
            Check(checks, "dict: ГОСТ-сокращения и 'ем/во/ко/ох/со' в HasCore; 'дем'/'лни'/'сфе' не возвращаются",
                  allCoreAdded &&
                  !WordDict.Has("дем", 0) && !WordDict.HasCore("дем", 0) && !WordDict.RuWritten.Contains("дем") &&
                  !WordDict.Has("лни", 0) && !WordDict.HasCore("лни", 0) && !WordDict.RuWritten.Contains("лни") &&
                  !WordDict.Has("сфе", 0) && !WordDict.HasCore("сфе", 0) && !WordDict.RuWritten.Contains("сфе"));

            // 7. Конвертации ГОСТ/IT и twin-surface dict / -ю
            var convPairs = new[]
            {
                new[] { "nsc", "тыс" },
                new[] { "vky", "млн" },
                new[] { "vkhl", "млрд" },
                new[] { "cnh", "стр" },
                new[] { "ylc", "ндс" },
                new[] { "byy", "инн" },
                new[] { "abj", "фио" },
                new[] { "cjpdjy", "созвон" },
                new[] { "ghjvgn", "промпт" },
                new[] { ";e.", "жую" },
                new[] { ";he", "жру" },
                new[] { "h;e", "ржу" },
                new[] { "'he", "эру" },
                new[] { ",eh", "бур" },
                new[] { "`hi", "ёрш" },
                new[] { "o`r", "щёк" },
                new[] { "hj.", "рою" },
                new[] { "kf.", "лаю" }
            };
            bool allConvOk = true;
            string badConv = "";
            for (int i = 0; i < convPairs.Length; i++)
            {
                Engine.WordDecision dc = Evaluate(convPairs[i][0], false, 0x20, false, false, out m);
                if (dc == null || !dc.Convert || dc.BestText != convPairs[i][1])
                {
                    allConvOk = false;
                    badConv += convPairs[i][0] + "->" + (dc == null ? "null" : (dc.Convert ? dc.BestText : "keep:" + dc.Reason)) + " ";
                }
            }
            Check(checks, "conv: ГОСТ/IT + twin-surface dict (18 пар: nsc..abj, созвон, промпт, жую..лаю)" +
                  (allConvOk ? "" : " FAIL: " + badConv), allConvOk);

            // 8. Версия 1.4.2
            Check(checks, "version: UiTheme.AppVersion == \"1.4.2\"", OpenSwitcher.UI.UiTheme.AppVersion == "1.4.2");

            return Report(sb, "v1.4.2", checks);
        }

        private static List<string> ReadLines(string path)
        {
            var list = new List<string>();
            try
            {
                if (File.Exists(path))
                    foreach (string line in File.ReadAllLines(path)) list.Add(line);
            }
            catch (Exception) { }
            return list;
        }

        /// <summary>Клавиши строки в раскладке ввода; Shift — у заглавных и Shift-знаков (:&lt;&gt;"{}~).</summary>
        private static List<KeyRec> BuildKeys(string typed, bool isRu)
        {
            return Engine.KeysOfText(typed, isRu);
        }
    }
}
