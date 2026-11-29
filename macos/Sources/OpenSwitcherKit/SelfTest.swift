import Foundation

/// Автотест детектора (порт SelfTest.cs 1:1): статические карты ЙЦУКЕН/QWERTY,
/// без хуков и реальных раскладок.
public enum SelfTest {
    public struct Case {
        public let typed: String
        public let typedIsRu: Bool
        public let expectConvert: Bool
        public let note: String
        /// Ожидаемый точный текст цели (`decision.bestText`) при `expectConvert == true`; nil — не сверяем.
        public let expectText: String?
        /// Разделитель, закрывший слово (по умолчанию пробел).
        public let resendKey: Int
        public let resendShift: Bool
        /// Слово в accepted.txt (выученная пара).
        public let acceptedWord: Bool

        public init(_ typed: String, ru typedIsRu: Bool, _ expectConvert: Bool, _ note: String,
                    expect expectText: String? = nil, sep resendKey: Int = KeyCodeMap.space,
                    sepShift resendShift: Bool = false, accepted acceptedWord: Bool = false) {
            self.typed = typed; self.typedIsRu = typedIsRu; self.expectConvert = expectConvert; self.note = note
            self.expectText = expectText; self.resendKey = resendKey; self.resendShift = resendShift
            self.acceptedWord = acceptedWord
        }
    }

    /// Прогон набранного через НАСТОЯЩЕЕ ядро решения `Engine.evaluateWord` (как в `tryConvertWord`)
    /// на статических картах ЙЦУКЕН/QWERTY. nil — символ вне карт.
    static func evaluate(_ typed: String, typedIsRu: Bool, resendKey: Int = KeyCodeMap.space,
                         resendShift: Bool = false, acceptedWord: Bool = false,
                         sensitivity: Double = 1.0) -> (bestText: String, decision: Engine.WordDecision)? {
        let keys = buildKeys(typed, isRu: typedIsRu)
        if keys.isEmpty { return nil }
        let curLang = typedIsRu ? 0 : 1
        let bestLang = typedIsRu ? 1 : 0
        let bestText = CharMaps.mapText(typed, toRu: !typedIsRu)
        let curLetters = LanguageTables.lettersOnly(typed)
        let bestLetters = LanguageTables.lettersOnly(bestText)
        // паритет LayoutService.renderAll + tryConvertWord: язык кандидата — по его буквам
        if curLetters.isEmpty || LanguageTables.langOf(curLetters) != curLang {
            return (bestText, Engine.WordDecision(convert: false, reason: "cur unknown", bestText: bestText, fuzzy: nil, notes: []))
        }
        if bestLetters.isEmpty || LanguageTables.langOf(bestLetters) != bestLang {
            return (bestText, Engine.WordDecision(convert: false, reason: "no candidate", bestText: bestText, fuzzy: nil, notes: []))
        }
        let d = Engine.evaluateWord(keys, curText: typed, curLang: curLang,
                                    curScore: LanguageTables.score(curLetters, curLang),
                                    bestText: bestText, bestLang: bestLang,
                                    bestScore: LanguageTables.score(bestLetters, bestLang),
                                    resendKey: resendKey, resendShift: resendShift, wordStartClean: true,
                                    manual: false, acceptedWord: acceptedWord, minWordLen: 3,
                                    sensitivity: sensitivity)
        return (bestText, d)
    }

    public static func run(_ outPath: String) -> Int {
        let cases = [
            // базовый набор (исторический), теперь — через реальный Engine.evaluateWord
            Case("ghbdtn", ru: false, true,  "привет", expect: "привет"),
            Case("руддщ",  ru: true,  true,  "hello", expect: "hello"),
            Case("hello",  ru: false, false, "уже английское"),
            Case("привет", ru: true,  false, "уже русское"),
            Case("ntcn",   ru: false, true,  "тест", expect: "тест"),
            Case("црщ",    ru: true,  true,  "who", expect: "who"),
            Case("world",  ru: false, false, "уже английское"),
            Case("знает",  ru: true,  false, "уже русское"),
            Case("qwerty", ru: false, false, "EN-ядро 'qwerty' защищено (формула-дубль до 1.3.1 ждала convert)"),
            Case("qwe",    ru: false, false, "двусмысленно, коротко"),
            Case("bd",     ru: false, false, "слишком коротко (не в белом списке 2-букв)"),
            Case("quit",   ru: false, false, "настоящее английское слово"),
            Case("дадут",  ru: true,  false, "русское слово не превращать в lflen"),
            Case("муд",    ru: true,  false, "'vel' не словарное — не трогаем"),
            Case("что",    ru: true,  false, "частое русское: цель 'xnj' не словарная, не трогаем"),
            Case("xnj",    ru: false, true,  "цель 'что' словарная, набранное нет — словарь сильнее скоринга", expect: "что"),
            Case("кфп",    ru: true,  true,  "мусор (rag в EN) -> словарное 'rag': короткий гейт пускает", expect: "rag"),
            // v1.3.1 §2.5.1 — регрессия на все 11 классов багов аудита
            // 1) RU -> EN частые (Запрет №3: никакого possibleWord набранного)
            Case("руддщ",  ru: true,  true,  "RU->EN частое", expect: "hello"),
            Case("еру",    ru: true,  true,  "RU->EN частое", expect: "the"),
            Case("црфе",   ru: true,  true,  "RU->EN частое", expect: "what"),
            Case("сфе",    ru: true,  true,  "RU->EN частое ('сфе' в v3Removed)", expect: "cat"),
            // 2) Huge dict-over-score и IT-лексика
            Case("сфддифсл", ru: true, true, "Huge/IT", expect: "callback"),
            Case("вщслук",   ru: true, true, "Huge/IT", expect: "docker"),
            Case("срфепзе",  ru: true, true, "Huge/IT", expect: "chatgpt"),
            Case("gthreccbz", ru: false, true, "Huge RU", expect: "перкуссия"),
            Case("fzf",      ru: false, false, "IT-слово в EN — не трогаем"),
            // 3) слова с «ю» ('.') — не домены
            Case("c.lf",   ru: false, true,  "ю: не домен", expect: "сюда"),
            Case("k.lb",   ru: false, true,  "ю: не домен", expect: "люди"),
            Case("ltkf.n", ru: false, true,  "ю: не домен", expect: "делают"),
            Case("gk.c",   ru: false, true,  "ю: '.c' при цели из ядра RU — слово", expect: "плюс"),
            // 4) домены и файлы
            Case("main.py",   ru: false, false, "файл"),
            Case("vk.ru",     ru: false, false, "домен"),
            Case("index.tsx", ru: false, false, "файл"),
            Case("main.c",    ru: false, false, "Си-файл ('ьфшт' не в ядре RU)"),
            // 5) знаки-двойники внутри слова и EN-апострофы
            Case("to`",     ru: false, true,  "знак-двойник ё", expect: "ещё"),
            Case(",elm",    ru: false, true,  "ведущий знак-двойник б", expect: "будь"),
            Case(",elen",   ru: false, true,  "ведущий знак-двойник б", expect: "будут"),
            Case(",tub",    ru: false, true,  "ведущий знак-двойник б", expect: "беги"),
            Case(";len",    ru: false, true,  "ведущий знак-двойник ж", expect: "ждут"),
            Case("cerf",    ru: false, true,  "Huge EN против ядра RU", expect: "сука"),
            Case("don't",   ru: false, false, "EN-сокращение"),
            Case("it's",    ru: false, false, "EN-сокращение"),
            Case("gj'njve", ru: false, true,  "э внутри слова", expect: "поэтому"),
            Case("here.",   ru: false, false, "EN-ядро + точка в хвосте"),
            Case("her,",    ru: false, false, "EN-ядро + запятая в хвосте"),
            // 6) хвосты, многоточие и 2-буквенные
            Case("crkjybhjdfk,", ru: false, true, "несловарная форма + запятая", expect: "склонировал,"),
            Case("ghbdtn...",    ru: false, true, "многоточие", expect: "привет..."),
            Case("lf",  ru: false, true, "2-букв + голый '/' (= русская '.')", expect: "да", sep: KeyCodeMap.slash),
            Case("jr",  ru: false, true, "2-букв 'ок' (паритет Mac/Win)", expect: "ок"),
            // 7) accepted.txt не обходит isDomainOrFileName и targetShapeOk
            Case("main.py", ru: false, false, "accepted: домен/файл всё равно защищён", accepted: true),
            Case("уебу",    ru: true,  false, "accepted: мусорная цель 'et,e' (targetShapeOk)", accepted: true),
        ]

        var sb = ""
        var fails = 0
        for c in cases {
            guard let r = evaluate(c.typed, typedIsRu: c.typedIsRu, resendKey: c.resendKey,
                                   resendShift: c.resendShift, acceptedWord: c.acceptedWord) else {
                fails += 1
                sb += "FAIL: '\(c.typed)' — символ вне статических карт !!\n"
                continue
            }
            let d = r.decision
            var pass = d.convert == c.expectConvert
            if pass && c.expectConvert, let want = c.expectText, d.bestText != want { pass = false }
            if !pass { fails += 1 }
            let shown = d.convert ? d.bestText : r.bestText
            sb += "\(pass ? "PASS" : "FAIL"): '\(c.typed)' (\(c.typedIsRu ? "ru" : "en")\(c.acceptedWord ? ", accepted" : "")) -> '\(shown)' "
                + "[\(d.convert ? "CONVERT" : "keep: " + d.reason)] \(pass ? "" : "!! want \(c.expectConvert ? "'" + (c.expectText ?? "?") + "'" : "keep") ")"
                + "(\(c.note))\n"
        }

        // --- v1.3.1: санитизация accepted.txt (чистая функция, без диска) ---
        let dirty = ["pf,sk", "crkjybheq", "rfr", "ytn", "main.py", "here", "руку", "qwx", "  QWX  ", ""]
        let cleaned = Engine.sanitizeAcceptedLines(dirty)
        let accChecks: [(String, Bool)] = [
            ("accepted: мусор удалён, 'qwx' сохранён и дедуплицирован", cleaned == ["qwx"]),
            ("accepted: 'pf,sk' — знак внутри", !Engine.shouldKeepAcceptedEntry("pf,sk")),
            ("accepted: 'crkjybheq' — детектор и так конвертирует", !Engine.shouldKeepAcceptedEntry("crkjybheq")),
            ("accepted: 'rfr' — детектор и так конвертирует", !Engine.shouldKeepAcceptedEntry("rfr")),
            ("accepted: 'ytn' — детектор и так конвертирует", !Engine.shouldKeepAcceptedEntry("ytn")),
            ("accepted: 'main.py' — не буквы", !Engine.shouldKeepAcceptedEntry("main.py")),
            ("accepted: 'here' — словарное EN", !Engine.shouldKeepAcceptedEntry("here")),
            ("accepted: 'руку' — словарное RU", !Engine.shouldKeepAcceptedEntry("руку")),
            ("accepted: 'qwx' — валидное несловарное, детектор не трогает", Engine.shouldKeepAcceptedEntry("qwx")),
            // фактические настройки пользователя: при minWordLen 4 детектор 'rfr' не трогает — запись нужна
            ("accepted: 'rfr' сохранён при minWordLen 4",
             Engine.sanitizeAcceptedLines(["rfr"], minWordLen: 4, sensitivity: 1.0) == ["rfr"]),
            ("accepted: 'rfr' удалён при minWordLen 3",
             Engine.sanitizeAcceptedLines(["rfr"], minWordLen: 3, sensitivity: 1.0).isEmpty),
        ]
        for (name, got) in accChecks {
            if !got { fails += 1 }
            sb += "\(got ? "PASS" : "FAIL"): [accepted] \(name)\(got ? "" : " !!")\n"
        }
        // файловая обёртка — только на временном файле (живой accepted.txt не трогаем)
        let tmp = NSTemporaryDirectory() + "os_selftest_accepted_\(getpid()).txt"
        try? "pf,sk\nqwx\nrfr\nqwx\n".write(toFile: tmp, atomically: true, encoding: .utf8)
        let removed = Engine.sanitizeAcceptedFile(atPath: tmp)
        let after = (try? String(contentsOfFile: tmp, encoding: .utf8)) ?? "<read error>"
        let again = Engine.sanitizeAcceptedFile(atPath: tmp)
        try? FileManager.default.removeItem(atPath: tmp)
        let fileOk = removed == 3 && after == "qwx\n" && again == 0
        if !fileOk { fails += 1 }
        sb += "\(fileOk ? "PASS" : "FAIL"): [accepted] файл: переписан один раз, осталось 'qwx'\(fileOk ? "" : " !! removed=\(String(describing: removed)) again=\(String(describing: again)) after='\(after)'")\n"

        // --- SPEC v3: словность одиночных букв и PossibleWord из корпуса ---
        let v3checks: [(String, Bool, Bool)] = [
            ("singles: 'а' — слово RU",        WordDict.hasSingleLetterWord("а", 0), true),
            ("singles: 'я' — слово RU",        WordDict.hasSingleLetterWord("я", 0), true),
            ("singles: 'f' — не слово RU",     WordDict.hasSingleLetterWord("f", 0), false),
            ("singles: 'a' — слово EN",        WordDict.hasSingleLetterWord("a", 1), true),
            ("singles: 'q' — не слово EN",     WordDict.hasSingleLetterWord("q", 1), false),
            ("possible: 'нажимал' (корпус)",   LanguageTables.possibleWord("нажимал", 0), true),
            ("possible: 'запусти' (корпус)",   LanguageTables.possibleWord("запусти", 0), true),
            ("possible: 'что' (корпус)",       LanguageTables.possibleWord("что", 0), true),
            // NB: спека §11 обещает отсечение 'каая'/'воо', но в корпусе 55k есть
            // 'аа' ('аарон') и 'оо' ('вообще') — код C# v3 их тоже пропускает;
            // порт сверяется с КОДОМ (норматив), а не с прозой спеки
            ("possible: 'каая' = код C# v3",   LanguageTables.possibleWord("каая", 0), true),
            ("possible: 'воо' = код C# v3",    LanguageTables.possibleWord("воо", 0), true),
            ("possible: 'кшмрре' — мусор",     LanguageTables.possibleWord("кшмрре", 0), false),
            // известный дефект v3 (порт и C# одинаково): 'тб' есть в корпусе (×28),
            // поэтому twin-ветка не выбирает «привет,» и критерий приёмки №2 даёт
            // «приветб» — задокументировано, чинить только синхронно с оригиналом
            ("possible: 'приветб' = true (дефект v3)", LanguageTables.possibleWord("приветб", 0), true),
            ("possible: 'pfgectnb' EN-пар",    LanguageTables.possibleWord("pfgectnb", 1), true),
            ("dict v3: 'нажимал' в корпусе",   WordDict.has("нажимал", 0), true),
            ("dict v3: 'iban' удалён",         WordDict.has("iban", 1), false),
            // умный режим (решение владельца 01.11): цель с опечаткой 1-2 буквы
            ("fuzzy: 'смоьри' dist1 сосед",      WordDict.dictNeighbor("смоьри", 0, maxSubs: 2)?.dist == 1, true),
            ("fuzzy: 'hellp' dist1 сосед",       WordDict.dictNeighbor("hellp", 1, maxSubs: 2)?.dist == 1, true),
            ("fuzzy: 'првиет' dist2 (транспоз)", WordDict.dictNeighbor("првиет", 0, maxSubs: 2)?.dist == 2, true),
            ("fuzzy: пропуск буквы ('смотри' недожал 'и')", WordDict.dictNeighbor("смотр", 0, maxSubs: 2)?.dist == 1, true),
            ("fuzzy: лишняя буква ('смоотри' дважды нажал 'о')", WordDict.dictNeighbor("смоотри", 0, maxSubs: 2)?.dist == 1, true),
            ("fuzzy: 'пкивед' (2 произв. замены) отклонён O(L)", WordDict.dictNeighbor("пкивед", 0, maxSubs: 2) == nil, true),
            ("fuzzy: dist2 не ищется при maxSubs=1", WordDict.dictNeighbor("првиет", 0, maxSubs: 1) == nil, true),
            ("fuzzy: dist1-поиск не находит dist2-слово", WordDict.dictNeighbor("пкивед", 0, maxSubs: 1) == nil, true),
            // защиты Фазы 4: core-словарь, 2-буквенный whitelist, ALL_CAPS, camelCase, цифры
            ("dict v4: 'gemin' удалён из EN",     WordDict.has("gemin", 1), false),
            ("dict v4: 'api' добавлен в EN",      WordDict.hasCore("api", 1), true),
            ("dict v4: 'перкуссия' только в Huge (не в hasCore)", WordDict.hasCore("перкуссия", 0), false),
            ("2-let: 'lf' -> 'да' разрешён",      WordDict.isAllowedTwoLetterAuto(curText: "lf", bestCore: "да", curLang: 1, bestLang: 0), true),
            ("2-let: 'LF' (CAPS) запрещён",       WordDict.isAllowedTwoLetterAuto(curText: "LF", bestCore: "да", curLang: 1, bestLang: 0), false),
            ("2-let: 'tv' -> 'ем' запрещён",      WordDict.isAllowedTwoLetterAuto(curText: "tv", bestCore: "ем", curLang: 1, bestLang: 0), false),
            ("2-let: 'in' -> 'шт' запрещён",      WordDict.isAllowedTwoLetterAuto(curText: "in", bestCore: "шт", curLang: 1, bestLang: 0), false),
            ("caps: 'TV' (Shift+T,V) = акроним",  Engine.isAllCapsAcronym(buildKeys("TV", isRu: false)), true),
            ("caps: 'Ghbdtn' != акроним",         Engine.isAllCapsAcronym(buildKeys("Ghbdtn", isRu: false)), false),
            ("camel: 'JoeSnow' = camelCase",      Engine.hasCamelCaseTransition(buildKeys("JoeSnow", isRu: false)), true),
            ("camel: 'iPhone' = camelCase",       Engine.hasCamelCaseTransition(buildKeys("iPhone", isRu: false)), true),
            ("camel: 'GHbdtn' != camelCase",      Engine.hasCamelCaseTransition(buildKeys("GHbdtn", isRu: false)), false),
            ("sep: голая цифра '7' не сепаратор", KeyCodeMap.isSeparatorKey(0x1A, shift: false), false),
            ("sep: Shift+'7' ('?'/'&') сепаратор", KeyCodeMap.isSeparatorKey(0x1A, shift: true), true),
            // дискриминатор умного режима: опечатка СВОЕГО языка ('hellp') —
            // possible → НЕ трогается; чужеродный мусор ('cvjmhb') — невозможен
            // → переворот разрешён
            ("fuzzy-дискр: 'hellp' possible EN", LanguageTables.possibleWord("hellp", 1), true),
            ("fuzzy-дискр: 'cvjmhb' не possible", LanguageTables.possibleWord("cvjmhb", 1), false),
            ("fuzzy-дискр: 'смоьри' не possible", LanguageTables.possibleWord("смоьри", 0), false),
            // расширенное членство (ADR-003): редкие слова — в Huge, НЕ в старом топе
            ("huge: 'перкуссия' в словаре",      WordDict.has("перкуссия", 0), true),
            ("huge: 'каллиграфия' в словаре",    WordDict.has("каллиграфия", 0), true),
            ("huge: 'callback' в словаре",       WordDict.has("callback", 1), true),
            ("huge: 'перкуссия' НЕ в старом топе", !WordDict.ruBig.contains("перкуссия"), true),
            ("huge: возможное не сломано ('кшмрре')", LanguageTables.possibleWord("кшмрре", 0), false),
            // P0-2 / P1-1 / P1-5 / P2-3: пунктуация на конце, домены, двубуквенные, CAPS/CapsLock
            ("punct: 'here.' ядро в EN словаре",   WordDict.has(LanguageTables.lettersOnly("here."), 1), true),
            ("punct: 'keys.' ядро в EN словаре",   WordDict.has(LanguageTables.lettersOnly("keys."), 1), true),
            ("punct: 'her,' ядро в EN словаре",    WordDict.has(LanguageTables.lettersOnly("her,"), 1), true),
            ("2-let: 'it.' защищено",              WordDict.isAllowedTwoLetterAuto(curText: "it", bestCore: "ше", curLang: 1, bestLang: 0), false),
            ("2-let: 'vs.' защищено",              WordDict.isAllowedTwoLetterAuto(curText: "vs", bestCore: "мы", curLang: 1, bestLang: 0), false),
            ("2-let: 'Lf!' -> 'Да!' допустимо",    WordDict.isAllowedTwoLetterAuto(curText: "Lf", bestCore: "Да", curLang: 1, bestLang: 0) && Engine.targetShapeOk("Да!"), true),
            ("domain: 'main.py' защищён",          Engine.isDomainOrFileName("main.py"), true),
            ("domain: 'vk.ru' защищён",            Engine.isDomainOrFileName("vk.ru"), true),
            ("domain: 'ghbdtn.' не домен",         Engine.isDomainOrFileName("ghbdtn."), false),
            ("caps: 'XNJ' RU-ядро 'что' без EN 'xnj'", WordDict.hasCore("что", 0) && !WordDict.hasCore("xnj", 1), true),
            ("caps: 'YTN' RU-ядро 'нет' без EN 'ytn'", WordDict.hasCore("нет", 0) && !WordDict.hasCore("ytn", 1), true),
            ("caps: 'GJRF' RU-ядро 'пока' без EN 'gjrf'", WordDict.hasCore("пока", 0) && !WordDict.hasCore("gjrf", 1), true),
            ("caps: 'API' акроним EN без RU ядра",  Engine.isAllCapsAcronym(buildKeys("API", isRu: false)) && WordDict.hasCore("api", 1) && !WordDict.hasCore("фзш", 0), true),
            ("caps: 'SQL' акроним EN без RU ядра",  Engine.isAllCapsAcronym(buildKeys("SQL", isRu: false)) && !WordDict.hasCore("ыйд", 0), true),
        ]
        for (name, got, want) in v3checks {
            let pass = got == want
            if !pass { fails += 1 }
            sb += "\(pass ? "PASS" : "FAIL"): [v3] \(name)\(pass ? "" : " !!")\n"
        }

        // --- keycode-карта букв (раунд 7): kVK_ANSI_X=0x07, kVK_ANSI_Y=0x10,
        // 0x19 — это «9», а не «y»; «ч»/«н» набираются клавишами X/Y ---
        let xychecks: [(String, Bool)] = [
            ("keycode: 'x' = 0x07 (kVK_ANSI_X)",  CharMaps.keyCode(ofChar: "x", fromRu: false) == 0x07),
            ("keycode: 'y' = 0x10 (kVK_ANSI_Y)",  CharMaps.keyCode(ofChar: "y", fromRu: false) == 0x10),
            ("keycode: 'ч' → клавиша X (0x07)",   CharMaps.keyCode(ofChar: "ч", fromRu: true) == 0x07),
            ("keycode: 'н' → клавиша Y (0x10)",   CharMaps.keyCode(ofChar: "н", fromRu: true) == 0x10),
            ("keycode: '9' — не буква",           KeyCodeMap.ansiCode(ofLatin: "9") == -1),
            ("keycode: '9' цифрой (0x19)",        KeyCodeMap.digits.contains(0x19)),
            ("keycode: вся латиница a..z в карте", "abcdefghijklmnopqrstuvwxyz".allSatisfy { CharMaps.keyCode(ofChar: $0, fromRu: false) >= 0 }),
            ("keycode: вся кириллица в карте",    CharMaps.ru.allSatisfy { CharMaps.keyCode(ofChar: $0, fromRu: true) >= 0 }),
        ]
        for (name, got) in xychecks {
            if !got { fails += 1 }
            sb += "\(got ? "PASS" : "FAIL"): [xy] \(name)\(got ? "" : " !!")\n"
        }

        // --- ретро-флип одиночной буквы перед сконвертированным словом ('f␣ns' -> «а ты»),
        // паритет C# SelfTest: только «не-слово своего языка» -> «однобуквенное слово цели» ---
        let retro: [(String, Int, String, Int, Bool, String)] = [
            ("f", 1, "а", 0, true,  "f -> союз а"),
            ("F", 1, "А", 0, true,  "заглавная в начале фразы"),
            ("b", 1, "и", 0, true,  "b -> союз и"),
            ("d", 1, "в", 0, true,  "d -> предлог в"),
            ("z", 1, "я", 0, true,  "z -> я"),
            ("x", 1, "ч", 0, false, "ч — не слово"),
            ("a", 1, "ф", 0, false, "a — английское слово, неприкосновенно"),
            ("i", 1, "ш", 0, false, "i — английское слово, неприкосновенно"),
            ("ф", 0, "a", 1, true,  "ф -> a"),
            ("ш", 0, "i", 1, true,  "ш -> i"),
            ("в", 0, "d", 1, false, "в — русское слово, неприкосновенно"),
            (",", 1, "б", 0, false, "знак — не буква"),
        ]
        for (typed, tl, target, gl, want, note) in retro {
            let got = Engine.retroFlipLetterOk(typed, tl, target, gl)
            let pass = got == want
            if !pass { fails += 1 }
            sb += "\(pass ? "PASS" : "FAIL"): retro '\(typed)' -> '\(target)' [\(got ? "FLIP" : "keep")] \(pass ? "" : "!!")(\(note))\n"
        }

        // --- форма цели авто-замены (паритет C#): буквы ИЛИ буквы + один знак в конце ИЛИ дефисные слова ---
        let shapes: [(String, Bool, String)] = [
            ("привет", true, "только буквы"), ("привет,", true, "буквы + знак в конце"),
            ("тебя.", true, "хвост-двойник точкой"), ("какой-то", true, "валидное дефисное слово"),
            ("--help", false, "ведущий CLI-флаг отклонён"), ("-rf", false, "ведущий дефис отклонён"),
            ("et,e", false, "знак внутри — мусор"),
            ("le,rf[", false, "знаки внутри и в конце"), ("e,,", false, "два знака в конце"),
            (",", false, "без букв"),
        ]
        for (t, want, note) in shapes {
            let got = Engine.targetShapeOk(t)
            let pass = got == want
            if !pass { fails += 1 }
            sb += "\(pass ? "PASS" : "FAIL"): shape '\(t)' [\(got ? "ok" : "reject")] \(pass ? "" : "!!")(\(note))\n"
        }

        // --- Shift-символы, инвертированный CapsLock ('gHBDTN') и переполнение WordBuffer ---
        let capsKeys: [KeyRec] = Array("ghbdtn").enumerated().map { idx, ch in
            KeyRec(CharMaps.keyCode(ofChar: ch, fromRu: false), idx == 0, true)
        }
        let wb = WordBuffer()
        for _ in 0..<40 { wb.push(KeyRec(0x00, false, false)) }
        let wbAt40 = wb.count == 40 && !wb.overflowed
        wb.push(KeyRec(0x00, false, false))
        let wbAt41 = wb.count == 0 && wb.overflowed
        wb.clear()
        let wbCleared = wb.count == 0 && !wb.overflowed

        let extraChecks: [(String, Bool)] = [
            ("shift-map: :<>\"{}~ -> ЖБЮЭХЪЁ", CharMaps.mapText(":<>\"{}~", toRu: true) == "ЖБЮЭХЪЁ"),
            ("shift-map: ЖБЮЭХЪЁ -> :<>\"{}~", CharMaps.mapText("ЖБЮЭХЪЁ", toRu: false) == ":<>\"{}~"),
            ("keycode: 'б' -> kVK_ANSI_Comma (0x2B)", CharMaps.keyCode(ofChar: "б", fromRu: true) == 0x2B),
            ("keycode: ':' -> kVK_ANSI_Semicolon (0x29)", CharMaps.keyCode(ofChar: ":", fromRu: false) == 0x29),
            ("camel: 'gHBDTN' (Caps+Shift) != camelCase", !Engine.hasCamelCaseTransition(capsKeys)),
            ("buffer: overflow на >40 клавиш и сброс", wbAt40 && wbAt41 && wbCleared),
        ]
        for (name, got) in extraChecks {
            if !got { fails += 1 }
            sb += "\(got ? "PASS" : "FAIL"): [p0-p2] \(name)\(got ? "" : " !!")\n"
        }

        // ---- Онбординг v1.3.2 (SPEC §23.3 п.1): ровно 6 обязательных проверок.
        let panelUrlOk = PermissionPanels.inputMonitoring.absoluteString ==
            "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?Privacy_ListenEvent"
            && PermissionPanels.accessibility.absoluteString ==
            "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?Privacy_Accessibility"
            && PermissionPanels.inputMonitoringLegacy.absoluteString.hasSuffix("?Privacy_ListenEvent")
            && PermissionPanels.accessibilityLegacy.absoluteString.hasSuffix("?Privacy_Accessibility")
            && ![PermissionPanels.inputMonitoring, PermissionPanels.inputMonitoringLegacy,
                 PermissionPanels.accessibility, PermissionPanels.accessibilityLegacy]
                .contains { $0.absoluteString.contains("Privacy_InputMonitoring") }

        func isOther(_ loc: InstallLocationStatus) -> Bool {
            if case .other = loc { return true }
            return false
        }
        let locApps = AppInstallLocation.classify(bundlePath: "/Applications/OpenSwitcher.app")
        let locUserApps = AppInstallLocation.classify(bundlePath: "~/Applications/OpenSwitcher.app")
        let locFirmlink = AppInstallLocation.classify(bundlePath: "/System/Volumes/Data/Applications/OpenSwitcher.app")
        let locUserAppsOld = AppInstallLocation.classify(bundlePath: "~/ApplicationsOld/OpenSwitcher.app")
        let locDataBackup = AppInstallLocation.classify(bundlePath: "/System/Volumes/DataBackup/Applications/OpenSwitcher.app")
        let locTranslocated = AppInstallLocation.classify(bundlePath: "/private/var/folders/ab/cd/T/AppTranslocation/1234/d/OpenSwitcher.app")
        let locExternalDev = AppInstallLocation.classify(bundlePath: "/Volumes/ExternalSSD/repo/macos/build/OpenSwitcher.app")
        let locDmg = AppInstallLocation.classify(bundlePath: "/Volumes/OpenSwitcher/OpenSwitcher.app")
        let locDownloads = AppInstallLocation.classify(bundlePath: "~/Downloads/OpenSwitcher.app")
        let locationClassifyOk = locApps == .applications && !locApps.needsMove
            && locUserApps == .applications && !locUserApps.needsMove
            && locFirmlink == .applications && !locFirmlink.needsMove
            && isOther(locUserAppsOld) && locUserAppsOld.needsMove
            && isOther(locDataBackup) && locDataBackup.needsMove
            && locTranslocated == .translocated && locTranslocated.needsMove
            && locExternalDev == .devBuild && !locExternalDev.needsMove
            && locDmg == .diskImage && locDmg.needsMove
            && isOther(locDownloads) && locDownloads.needsMove

        let onbDenied = OnboardingAssessment.evaluate(
            location: .other("/tmp/Downloads"), accessibilityGranted: false,
            listenGranted: false, tapAlive: false)
        let onbRestartAxOn = OnboardingAssessment.evaluate(
            location: .applications, accessibilityGranted: true,
            listenGranted: false, tapAlive: true)
        let onbRestartAxOff = OnboardingAssessment.evaluate(
            location: .applications, accessibilityGranted: false,
            listenGranted: false, tapAlive: true)
        let onbReady = OnboardingAssessment.evaluate(
            location: .applications, accessibilityGranted: true,
            listenGranted: true, tapAlive: true)
        let onbDevReady = OnboardingAssessment.evaluate(
            location: .devBuild, accessibilityGranted: true,
            listenGranted: true, tapAlive: false)
        let onbDevDenied = OnboardingAssessment.evaluate(
            location: .devBuild, accessibilityGranted: false,
            listenGranted: false, tapAlive: false)
        let onbMoveGranted = OnboardingAssessment.evaluate(
            location: .diskImage, accessibilityGranted: true,
            listenGranted: true, tapAlive: true)
        let onbMoveRestart = OnboardingAssessment.evaluate(
            location: .translocated, accessibilityGranted: true,
            listenGranted: false, tapAlive: true)

        let onboardingChecks: [(String, Bool)] = [
            ("onboarding: якоря PermissionPanels Privacy_ListenEvent + Privacy_Accessibility (без Privacy_InputMonitoring)",
             panelUrlOk),
            ("onboarding: классификация AppInstallLocation (firmlink, ~/Applications, границы слэша, внешний devBuild)",
             locationClassifyOk),
            ("onboarding: 3 шага при denied + .other",
             onbDenied.listenState == .denied && !onbDenied.needsRestart
                 && !onbDenied.allReady && onbDenied.remainingStepsCount == 3),
            ("onboarding: .needsRestart при tapAlive=true и кеше listenGranted=false (любой порядок тумблеров)",
             onbRestartAxOn.listenState == .needsRestart && onbRestartAxOn.needsRestart
                 && onbRestartAxOn.remainingStepsCount == 1
                 && onbRestartAxOff.listenState == .needsRestart && onbRestartAxOff.needsRestart
                 && onbRestartAxOff.remainingStepsCount == 2),
            ("onboarding: allReady и пересчёт remainingStepsCount (.applications / .devBuild)",
             onbReady.allReady && onbReady.remainingStepsCount == 0
                 && onbDevReady.allReady && onbDevReady.listenState == .granted
                 && onbDevReady.remainingStepsCount == 0
                 && !onbDevDenied.allReady && onbDevDenied.remainingStepsCount == 2),
            ("onboarding: инвариант — needsRestart или needsMove ⇒ allReady == false",
             !onbRestartAxOn.allReady && !onbRestartAxOff.allReady
                 && !onbMoveGranted.allReady && onbMoveGranted.remainingStepsCount == 1
                 && !onbMoveRestart.allReady && onbMoveRestart.needsRestart
                 && onbMoveRestart.remainingStepsCount == 2),
        ]
        for (name, got) in onboardingChecks {
            if !got { fails += 1 }
            sb += "\(got ? "PASS" : "FAIL"): [p1] \(name)\(got ? "" : " !!")\n"
        }

        sb += fails == 0 ? "ALL TESTS PASSED\n" : "\(fails) TEST(S) FAILED\n"
        try? sb.write(toFile: outPath, atomically: true, encoding: .utf8)
        print(sb, terminator: "")
        return fails == 0 ? 0 : 1
    }

    /// «--simtest ghbdtn» / «--simtest руддщ»: прогон строки через настоящие установленные раскладки
    /// и НАСТОЯЩЕЕ ядро решения `Engine.evaluateWord` (как при пробеле после слова).
    /// Раскладка ввода — по буквам строки (кириллица = набрано в RU).
    public static func simulate(_ typed: String, sensitivity: Double) -> Int {
        let typedIsRu = LanguageTables.langOf(typed) == 0
        let keys = buildKeys(typed, isRu: typedIsRu)
        if keys.isEmpty {
            print("unknown characters")
            return 2
        }
        let layouts = LayoutService.getLayouts()
        print("layouts: \(layouts.count)")
        let cands = LayoutService.renderAll(keys, layouts)
        for c in cands {
            print(String(format: "  %@: '%@' lang=%d score=%.3f", c.name, c.text, c.lang, c.score))
        }
        if cands.count < 2 {
            print("only one layout installed - nothing to decide")
            return 0
        }
        // текущая — раскладка языка ввода (иначе на EN-first системе 'руддщ' дало бы cur = 'hello')
        let wantLang = typedIsRu ? 0 : 1
        let cur = cands.first(where: { $0.lang == wantLang }) ?? cands[0]
        if cur.lang < 0 {
            print("DECISION: keep '\(cur.text)' (cur unknown)")
            return 0
        }
        guard let best = cands.filter({ $0.layoutID != cur.layoutID && $0.lang >= 0 }).max(by: { $0.score < $1.score }) else {
            print("DECISION: keep '\(cur.text)' (no candidate)")
            return 0
        }
        let d = Engine.evaluateWord(keys, curText: cur.text, curLang: cur.lang, curScore: cur.score,
                                    bestText: best.text, bestLang: best.lang, bestScore: best.score,
                                    resendKey: KeyCodeMap.space, resendShift: false, wordStartClean: true,
                                    manual: false, acceptedWord: false, minWordLen: 3, sensitivity: sensitivity)
        for note in d.notes { print(note) }
        print(d.convert ? "DECISION: convert '\(cur.text)' -> '\(d.bestText)' (\(best.name))"
                        : "DECISION: keep '\(cur.text)' (\(d.reason))")
        return 0
    }

    /// Клавиши строки в раскладке ввода; Shift — у заглавных и Shift-знаков (`:<>"{}~`).
    static func buildKeys(_ typed: String, isRu: Bool) -> [KeyRec] {
        Engine.keysOfText(typed, fromRu: isRu)
    }
}
