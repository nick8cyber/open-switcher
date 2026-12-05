# ADR-005: Механика ввода, изоляция отката, потокобезопасность и фокус UI (1.3.0–1.4.1)

Статус: принято (релиз 1.3.0), обновлено в 1.3.1, 1.4.0 и 1.4.1. Платформы: macOS + Windows.

## Контекст

Комплексный архитектурный аудит версии 1.2 выявил класс системных сбоев при
реальной печати (фантомное стирание соседних слов, сбои в Chromium/Electron,
отравление `learned.txt`, гонки потоков на macOS и утечка GDI/краш DPI на Windows):

1. На Windows по умолчанию стоял `InputMode=1` (`WM_CHAR` + `WM_KEYDOWN(VK_BACK)`),
   который не работает в Chromium/Electron и части современных редакторов, а
   `BackspaceOnce` слал виртуальное нажатие вместо `\b`. Длинное окно `Suppress(600)`
   «глотало» или ломало быстрые `Enter`/`Tab`/`Backspace` сразу после конвертации.
2. Флаг автоматического обучения отказов мог переживать промежуточный ввод и
   навигацию: запоздалое нажатие `Ctrl+Z` или правка текста с последующим стиранием
   отправляли неверно отменённое слово в `learned.txt`. На Windows дополнительно
   счётчик `_keysSinceUndoPoint++` срабатывал до диспетчера `Ctrl+Z` в `OnKeyDown`.
3. На macOS потоки `CGEventTap`, `main` и `DistributedNotificationCenter` без
   блокировок обращались к общим настройкам (`Settings`), состоянию переднего окна
   (`_fg*`), AX-боксам (`TailCheckBox` / `SelectedTextBox`) и асинхронной записи
   файлов обучения (`learned.txt` / `accepted.txt`), а `single-instance` через
   `/tmp/com.openswitcher.pid` был подвержен TOCTOU-гонкам и reuse PID.
4. Детектор формы ложно срабатывал на словах с конечной пунктуацией (`here.`),
   именах файлов/доменах (`main.py`, `vk.ru`), CLI-флагах (`-rf`, `--help`),
   инвертированном `CapsLock` (`gHBDTN`), а на русских раскладках путались
   IME/UA/BY источники и парные Shift-символы (`:<>"{}~` ⇄ `ЖБЮЭХЪЁ`).

## Решение

1. **Канал ввода и `suppress` на Windows (`Settings.cs`, `TextConverter.cs`, `Engine.cs`):**
   - Дефолт переключён на `InputMode = 0` (`SendInput` + `KEYEVENTF_UNICODE`) с
     однократной миграцией `DefaultsV = 9`. Режим `InputMode = 1` остаётся как
     явная опция в настройках для систем со строгим HIPS; внутри `WM_CHAR`-режима
     `BackspaceOnce` для `Edit`/`RichEdit` контролов шлёт `PostChar(hwnd, '\b')`.
   - Окно `Suppress` сокращено с `600` до `200 мс`; внутри окна `Enter`, `Tab`,
     `Esc`, навигация, `Break`, `Ctrl+Z` и `Backspace` корректно обновляют буфер
     и состояние отката вместо потери событий.
2. **Строгая изоляция отката и обучения (`autoRejectEligible`):**
   - `autoRejectEligible` взводится только после автозамены и мгновенно сбрасывается
     при любом не-BS вводе, `Enter`, навигации, клике мыши, смене фокуса/окна и
     модификаторах (кроме чистого `Ctrl+Z` / `Cmd+Z`).
   - В Windows `KeyboardProc` исключение сделано для чистого `Ctrl+Z` (рядом с
     `VK_BACK`), чтобы счётчик `_keysSinceUndoPoint` не ломал откат до `OnKeyDown`.
   - `WordDict` запоминает `accepted` (RU→EN ручной переворот) только если исходное
     слово не является возможным русским, а целевое есть в `hasCore`/`HasCore`.
3. **Защита от ложных срабатываний, карты и раскладки:**
   - Введены `curCore = lettersOnly(cur.text)`, защита доменов/файлов
     (`IsDomainOrFileName` / `isDomainOrFileName`), поддержка дефисных слов с
     отклонением ведущих `-` (`-rf`, `--help`), двунаправленная карта Shift-символов
     (`:<>"{}~` ⇄ `ЖБЮЭХЪЁ`) + корректные OEM VK-коды (`VkOfChar`), фильтр
     инвертированного `CapsLock` (`gHBDTN`) и разделение RU `ALL_CAPS` (`XNJ`→`ЧТО`)
     и EN-акронимов (`API`, `SQL`).
   - На macOS и Windows фильтруются IME и соседние кириллические раскладки (UA/BY),
     нормализуются `Ë`/`ё` на русской раскладке, добавлен флаг `flags = 4u` для
     `ToUnicodeEx` на Win10+, фильтрация автоповтора и поддержка Numpad-клавиш.
4. **Потокобезопасность macOS, UI/DPI Windows и CI:**
   - `Engine.swift`: добавлены `stateLock` (защищает `_s`, `_fg*`, `_lastExternalProc`,
     `_switchSerial`, `_exclusionList`, `_uiSettingsActive`, `_sandboxFocused`),
     `Settings.clone()`, сериализация дисковых операций на `ioQueue`, подписки
     `DistributedNotificationCenter` строго на `queue: .main`, а `main.swift` переведён
     на `flock(LOCK_EX | LOCK_NB)` файла `openswitcher.lock`.
   - `UiTheme.cs` / `SettingsForm.cs` / `Program.cs`: кэширование GDI `Font`, DPI-масштабирование
     без `.NET 4.7 DeviceDpi` и с фоллбэком для Win 8.1, перенос `os_crash.log` в
     `SettingsStore.Dir` и полный `Dispose()` хуков и таймеров.
   - `.github/workflows/release.yml`: сборка Windows и macOS артефактов разделена от
     единого финального job `release` (устранена гонка публикаций в GitHub Releases).

## Следствия

- Windows `OpenSwitcher.exe` работает «из коробки» во всех современных браузерах,
  мессенджерах и редакторах без проблем `WM_CHAR`.
- Отказ по `Ctrl+Z` / `Backspace` работает предсказуемо и не отравляет пользовательский
  словарь `learned.txt` при обычном редактировании текста.
- macOS-демон не содержит гонок ARC/потоков между `CGEventTap`, `main` и фоновыми очередями.

## Обновление 1.3.1

1. **Запрет №7 восстановлен (СПЕКА §0.0, §4, §12):** обычный `Backspace`, `Opt+BS`,
   `Cmd+BS`, `Ctrl+BS` после автозамены — редактирование текста, а не отказ от замены;
   запись в `learned.txt` (`rememberRejected` / `RememberRejected`) из этих веток удалена.
   В `rejected` пишут только явные откаты: Break / хоткей отката, мгновенный `Option`-тап
   сразу после автозамены (macOS) и мгновенный `Cmd+Z`/`Ctrl+Z` без промежуточного ввода
   (≤ 8 с) — всегда с плашкой «Отменено: … · больше не исправлять», без «невидимого бана».
   Эти забои (`Backspace`, `Opt+BS`, `Cmd+BS`, `Ctrl+BS`) также сбрасывают
   `autoRejectEligible` / `_autoRejectEligible` — последующий `Cmd+Z`/`Ctrl+Z` уже не
   считается мгновенным откатом без промежуточного ввода и в `rejected` не пишет.
   Следствие 1.3.0 «отказ по `Backspace` работает предсказуемо» заменяется: `Backspace`
   отказом не является вовсе.
2. **`Tab`/`Esc` и `injectorQueue` (macOS):** при `inFlightInjections > 0` (без Cmd-модификаторов)
   `Tab`/`Esc` отправляются хвостом той же serial-очереди (`TextConverter.sendTab` /
   `sendEsc`), физическое нажатие глотается — фокус не уходит в соседнее поле раньше
   `Backspace × N + Unicode`.
3. **`injectionEpoch` (macOS):** навигация и клик мыши инкрементируют эпоху; задача
   инжекции сверяет её до и после 60-мс AX-проверки и при расхождении отменяется
   (досылая только проглоченный разделитель и очищая gap/undo-состояние). Мёртвое поле
   `suppressUntil` удалено.
4. **`LayoutService.refreshOnMain()` (macOS)** вызывается синхронно в `foregroundChanged()` и
   в колбэке `AXObserver` — после `Cmd+Tab`/клика нет 250-мс окна протухшего кэша раскладки.
5. **Windows `VerifySwitch` + `ArmGapFlushTimer`:** после `SwitchForegroundTo` в
   `TryConvertWord`/`ForceConvertWord`/`UndoLastConversion`/`SelPollTick` проверяется
   фактическое переключение и армируется gap-компенсация (550 мс); gap работает внутри
   `Suppress(200)`. Чистая установка `Settings.cs` не прогоняет старые миграции.
6. **Санитизация `accepted.txt` и ворота для `acceptedWord`:** однократно при
   `defaultsV 13` (macOS) / `DefaultsV 10` (Windows) `sanitizeAcceptedFile` атомарно
   переписывает файл, удаляя мусор слепого 15-с таймера 1.2.x; выученное слово больше не
   обходит кулдаун `noFlipUntil`, `isDomainOrFileName` и `targetShapeOk`.
7. **Единый `SelfTest`:** `--selftest` и `--simtest` используют тот же `Engine.evaluateWord` /
   `Engine.EvaluateWord`, что и движок, — ложнозелёные тесты на формуле-дубле исключены.

## Обновление 1.4.0

1. **Защита `ALL_CAPS`-аббревиатур (P0-A, §24.1):** исключение для русского `Shift`-набора
   сужено от 55-тысячного словаря к закрытому белому списку `ruShiftCapsAllowed` из 29 явных слов,
   проверка EN-гласных остаётся строго `"aeiou"` (без `'y'`, так как на ЙЦУКЕН `Y` = `Н` и `YTN`
   конвертируется в `НЕТ`), `"дем"`/`"лни"` удалены через `v3Removed`, а в ядро EN добавлены
   40 бизнес/тех-акронимов (`saas`, `ltv`, `kyb`, `tls`, `llm`, `mcp` и др.). При `CapsLock == true`
   русский капс по-прежнему не ограничивается.
2. **Реальный откат по `Cmd+Z` / `Ctrl+Z` (P0-B, §24.2):** мгновенный системный Undo
   (`< 8 с`, `keysSinceUndoPoint == 0`, `!isAutoRepeat`, `undoBlockReason() == nil`) перехватывается
   движком и запускает полный откат (стирание введённого, возврат исходного слова и исходной
   раскладки, запись в `learned.txt`), чтобы `Cmd+Я` в переключённой русской раскладке и
   половинный откат редактора не ломали текст. На macOS при несовпадении AX-хвоста поверх `fromCmdZ`
   синтетический `Cmd+Z` пробрасывается в приложение через приватный источник; на Windows после
   `ReleaseModifiers()` при физически зажатом `Ctrl` и `InjectMode == 0` восстанавливается `KEYDOWN`
   `Ctrl` внутри `SelfInjectDepth`, чтобы серия `Ctrl+Z, Z` не впечатывала `'z'`/`'я'`.
3. **Переворот выделения по `Option` в браузерах/Electron (P0-C, §24.3):** `PasswordGuard.selectedText()`
   при пустом AX на внешнем контейнере проверяет `childEl`, возвращая `""` при пустом AX-ответе
   (сохраняя §17 п. 24 `deselectIfOursOnMain`) и `nil` только при отсутствии AX; `carambaFlip`
   сначала пробует чистый `Cmd+C` (4 тика = 200 мс) по живому выделению, отклоняет line-copy
   пустого выделения редакторов (`vscode-editor-data` `isFromEmptySelection`, `com.sublimetext.fullLine`,
   `com.jetbrains.emptySelection`, хвост `\n`/`\r`) и лишь при отсутствии выделения откатывается к
   `Option+Shift+Left`; отказ по `liveSel` срабатывает только при непустом trimmed-расхождении.
4. **Потокобезопасное UI API, изоляция тестов, фокус поповера и возврат фокуса (§24.4):**
   - Добавлены `LastConversion` (вне `class Engine` на Windows во избежание `CS0102`) с отдельными
     `wordToBan` (без `retroPrefix`) и `canUndo = undoPending` (`false` для `Enter` и `!injOk`;
     `stateLock` на macOS), публичное управление `learned.txt` (`getRejectedWords` / `addRejectedWord` /
     `removeRejectedWord` под `learnedLock`), управление исключениями (`isAppExcluded` / `setAppExcluded` +
     снятие всех ключей `proc`/`exec`/`bundle` на macOS), `switchLayoutExplicit` / `GetExternalLayoutLang`
     (с повторной нотификацией после ~80 мс) и безопасный `resetSettingsToDefaults` (без удаления словаря и исключений).
   - Для кнопок поповера (`↩ Вернуть`, `+ В словарь`) клики по иконке трея / телу поповера
     (`protectedUiRects` под `stateLock` с обновлением при `initItem()`, по `didMove`/`didResize`, сразу после
     `popover.show`/`popoverDidShow` и при `popoverDidClose` + 200 мс антидребезг toggle, `TrayPopupHandle` /
     `Shell_TrayWnd` / `NotifyIconOverflowWindow` / `TopLevelWindowForOverflowXamlIsland` на Windows без
     `WS_EX_NOACTIVATE` с закрытием по `Deactivate`), фокус поповера, **обратный возврат фокуса** в
     `undoApp` / `_undoHwnd` (на Windows UI вызывает `UndoRecentFromUi`/`BanRecentWordFromUi` строго до `Hide()`,
     когда ещё активно право перевода foreground-фокуса), сохранение `AXObserver` при переходе в свой UI с
     проверкой хэшей окна/элемента (снимаемых на `main` через `DispatchQueue.main.async`), логическое `&&` в
     `requestSessionReset(preserveUndo:)` и дренаж `consumeSessionReset()` в `performOnTapThread`
     не разрушают точку отката и не перезаписывают `_lastExternal*`. Обновление `_lastConversion` и
     `undone = true` на macOS выполняется в `injectorQueue` строго после прохождения экран-гейта.
   - Для прогона `SelfTest` и `UITest` добавлена полная изоляция: поэкземплярное поле `storageDir`/`_storageDir`
     (без чтения глобального `SettingsStore.dir` в `ioQueue`/`Defer`), `SettingsStore.overrideDir` / `OverrideDir`
     (задаётся в `UITest` до `SettingsStore.load()`), `installHooks: false, manageAutostart: false`,
     `setLastExternalAppForTesting` / `SetLastExternalAppForTesting`, `flushIoForTesting()` (macOS) и
     `FlushDeferred()` перед проверкой файлов и `Engine.Dispose()` (Windows) до удаления временной папки.

## Обновление 1.4.1

1. **Единая конечная машина `ManualSession` (`Engine.swift`, `Engine.cs`, §6.3, §25):**
   - Взведение (`lockAutoSwitch()` / `ArmManualLock()`) **обязательно обновляет `lastInputAt` / `_lastInputTick`** одновременно с `armedAt`, чтобы первая буква после долгой паузы (`> 40 с`) никогда не попадала под ложный сброс по устаревшему времени ввода.
   - Удалены обход со 2-го слова (`autoLockedWordsTyped`, `unambiguousForgotSwitch`) и жёсткий 10-секундный потолок от `autoLockedAt`: пока сессия активна, автоконвертация пропускает все слова до истечения **скользящего порога простоя `40 с` (`40000 мс`)** от последней не-модификаторной клавиши (исключая диагностический маркер `F8` и учитывая символы в окне gap-компенсации), либо до раннего завершения сессии.
   - Разделены фазы `Armed` (`!hasTyped`, защита пред-ввода `< 5 с` от кликов и смены фокуса при сценарии «Shift → клик в поле») и `Typing` (`hasTyped == true`): внешний клик и смена внешнего окна/поля снимают лок только после начала набора или по истечении `>= 5 с`, тогда как стрелки навигации и посещение собственного UI OpenSwitcher с возвратом в то же внешнее окно (`prevExternalPid` / `_lastExternalHwnd`) сохраняют лок. На macOS видимое окно настроек добавляется в `_protectedUiRects` (`StatusItem.updateProtectedRects`), сброс `ManualSession` из `apply(_:)` и `toggleAuto()` выполняется строго через `performOnTapThread` (inline в `SelfTest`, на Windows синхронно в `Apply`/`ToggleAuto`), а `requestSessionReset(preserveUndo:preserveManualLock:at:)` объединяет флаги через `&&` и сохраняет `max` временной метки внешнего перехода до дренажа. Обновление `hasTyped` и обработка `Enter`/`Shift+Enter` выполняются также внутри внешних исключённых приложений и парольных полей (на macOS голый `Enter` там разблокирует синхронно на потоке тапа без `asyncAfter(0.08)` и AX-опроса), но пропускаются в собственном UI OpenSwitcher вне песочницы.
   - На Windows в `KeyboardProc` учтены и ветка `suppress` (`Environment.TickCount < _suppressUntil` для `HasTyped`/`Enter`/`Shift+Enter`), и безусловное исключение `F8` (`0x77` даже при `DevLog == true`), а в `OnKeyDown` разблокировка `UnlockManualSession("enter submitted")` по голому `Enter` выполняется строго после `TryConvertWord` (чтобы `FixOnEnter` не переворачивал финальное слово сессии). В обеих платформах проверка `ManualSession` поднята в `tryConvertWord` / `TryConvertWord` на шаг 3 (до `updateForeground`/`isExcludedHere`/`getLayouts`) в изолированный метод `checkManualSessionGate` / `CheckManualSessionGate` для чистого `SelfTest` без инжекций `TextConverter`.
2. **Потокобезопасная проверка `Enter` по AX на macOS (`PasswordGuard.focusedFieldInfo`, `autoLockGen`):**
   - В обычных (неисключённых и непарольных) полях после голого `Enter` / `KeypadEnter` в фазе `Typing` `Engine` сохраняет поколение `autoLockGen` на потоке тапа и через `80 мс` на `main` запрашивает `PasswordGuard.focusedFieldInfo()` (значение и `kAXRoleAttribute` того же фокусного элемента с таймаутом `0.05` с). Решение `ManualSession.shouldUnlockAfterEnter(fieldInfo:)` исполняется обратно на потоке тапа через `performOnTapThread`, снимая лок при пустом тексте (отправка в чате), однострочных ролях (`AXTextField`, `AXSearchField`, `AXComboBox`) или недоступном AX (`nil`), и сохраняя лок при оставшемся тексте в многострочном редакторе (`AXTextArea`, `AXWebArea`). Во внешних исключённых приложениях (например `Terminal.app`, чей `AXTextArea` всегда непуст) и парольных полях (`!isInOwnUiOutsideSandbox()`) голый `Enter`/`KeypadEnter` на macOS снимает лок синхронно на потоке тапа без `asyncAfter(0.08)` и AX-опроса. `Shift+Enter` и на Windows голый `Enter` завершают/сохраняют сессию детерминированно без кросс-поточного опроса.
3. **Дефолт и детерминированное тестирование:** `LockAutoAfterManualSwitch = true` по умолчанию возвращён миграциями `defaultsV = 14` (macOS) и `DefaultsV = 11` (Windows); проверка `ManualSession` и миграций в `SelfTest` не использует `sleep` благодаря явному параметру времени `now`.
