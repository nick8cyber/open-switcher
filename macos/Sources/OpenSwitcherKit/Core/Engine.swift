import Foundation
import AppKit
import ApplicationServices
import CoreGraphics
import QuartzCore

/// v1.4.0 (§24.4): последняя замена для карточки поповера меню-бара.
/// `wordToBan` — одиночное набранное слово без `retroPrefix` (nil для многословных флипов);
/// `canUndo` — была ли поставлена точка отката (`undoPending`): false для `FixOnEnter`,
/// `!injOk` и конвертации выделения.
public struct LastConversion: Equatable {
    public let from: String
    public let to: String
    public let wordToBan: String?
    public let canUndo: Bool
    public let at: Date
    public let wasAuto: Bool
    public var undone: Bool
    public var addedToStopList: Bool

    public init(from: String, to: String, wordToBan: String?, canUndo: Bool, at: Date = Date(),
                wasAuto: Bool, undone: Bool = false, addedToStopList: Bool = false) {
        self.from = from
        self.to = to
        self.wordToBan = wordToBan
        self.canUndo = canUndo
        self.at = at
        self.wasAuto = wasAuto
        self.undone = undone
        self.addedToStopList = addedToStopList
    }
}

/// v1.4.1 (§6.3, §25.1): сессионный лок автопереключения после ручного выбора языка.
/// Чистая конечная машина с явным временем `now` (детерминированный SelfTest без `sleep`).
/// Внутри `Engine` живёт только на потоке тапа (или inline при `installHooks == false`).
/// - `Armed` (`!hasTyped`): в окне `preInputGraceSec` клик и смена окна/поля лок сохраняют;
/// - `Typing` (`hasTyped`): лок держится до голого `Enter`, внешнего клика/смены поля
///   или простоя `manualSessionIdleSec` от последней не-модификаторной клавиши.
public struct ManualSession: Equatable {
    /// Скользящий порог простоя сессии (с) от последнего реального не-модификаторного `keyDown`.
    public static let manualSessionIdleSec: TimeInterval = 40.0
    /// Окно пред-ввода фазы `Armed` (с).
    public static let preInputGraceSec: TimeInterval = 5.0
    /// Однострочные роли AX: голый `Enter` в них — отправка/подтверждение поля.
    public static let singleLineRoles: Set<String> = ["AXTextField", "AXSearchField", "AXComboBox"]

    public var locked = false
    public var armedAt: TimeInterval = 0
    public var lastInputAt: TimeInterval = 0
    public var hasTyped = false
    /// Поколение взведения: отложенная AX-проверка после `Enter` действует только в своём поколении.
    public var generation: UInt64 = 0

    public init() {}

    /// Взведение (`lockAutoSwitch()`): часы ввода обновляются вместе с `armedAt`.
    public mutating func arm(now: TimeInterval) {
        locked = true
        armedAt = now
        lastInputAt = now
        hasTyped = false
        generation &+= 1
    }

    /// Снятие лока (простой, `Enter`, клик, смена поля, настройка, снятие паузы).
    public mutating func reset() {
        locked = false
        hasTyped = false
    }

    /// Истёк ли порог простоя сессии к моменту `now`.
    public func isIdleExpired(now: TimeInterval) -> Bool {
        locked && (now - max(lastInputAt, armedAt)) >= ManualSession.manualSessionIdleSec
    }

    /// Нужно ли снять лок при внешнем клике / переходе в другое окно или поле в момент `at`:
    /// в `Typing` — всегда, в `Armed` — только по истечении окна пред-ввода.
    public func shouldUnlockOnExternalTransition(at: TimeInterval) -> Bool {
        locked && (hasTyped || (at - armedAt) >= ManualSession.preInputGraceSec)
    }

    /// Решение после голого `Enter` по AX-снимку фокусного поля (через 80 мс):
    /// `nil`, пустой текст или однострочная роль — отправка (снять лок);
    /// непустой многострочный редактор (`AXTextArea` / `AXWebArea`) — новый абзац (сохранить).
    public static func shouldUnlockAfterEnter(fieldInfo info: (text: String, role: String)?) -> Bool {
        guard let info = info else { return true }
        if info.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return true }
        return singleLineRoles.contains(info.role)
    }
}

/// Сердце программы: неблокирующий `CGEventTap`, буфер слова, детект неверной
/// раскладки, конвейерная инжекция исправлений (`injectorQueue`), самообучение
/// и безопасный откат автозамен.
public final class Engine {
    private let stateLock = NSLock()
    private var _s: Settings
    public var s: Settings {
        get { stateLock.lock(); defer { stateLock.unlock() }; return _s }
        set { stateLock.lock(); _s = newValue; stateLock.unlock() }
    }

    // `_tap` / `_tapRunLoop` читаются и пишутся с main и потока OpenSwitcherTap — только под stateLock.
    private var _tap: CFMachPort?
    private var tapThread: Thread?
    private var _tapRunLoop: CFRunLoop?
    private var tap: CFMachPort? {
        get { stateLock.lock(); defer { stateLock.unlock() }; return _tap }
        set { stateLock.lock(); _tap = newValue; stateLock.unlock() }
    }
    private var tapRunLoop: CFRunLoop? {
        get { stateLock.lock(); defer { stateLock.unlock() }; return _tapRunLoop }
        set { stateLock.lock(); _tapRunLoop = newValue; stateLock.unlock() }
    }

    /// Единая последовательная очередь синтетического ввода: гарантирует строгий
    /// FIFO-порядок `Backspace × N -> 25 мс settle -> посимвольный Unicode + sep`
    /// и никогда не блокирует поток `CGEventTap`.
    private let injectorQueue = DispatchQueue(label: "os.injector", qos: .userInteractive)
    /// Сколько задач сейчас выполняется в `injectorQueue` (читается и меняется на потоке тапа).
    private var inFlightInjections = 0

    private let buf = WordBuffer()
    private var lastWord: [KeyRec] = []
    private var lastWordAt: TimeInterval = 0
    private var lastWordSepKey = 0        // разделитель сразу после последнего слова (0 = неизвестен/Enter)
    private var lastWordSepShift = false  // ... набран с Shift ('?', '!', RU ',')
    private var lastWordApp: pid_t = 0    // приложение, где набрано последнее слово
    private var lastBsAt: TimeInterval = 0
    private var lastPasteAt: TimeInterval = 0

    /// Токен помечен как код/логин/URL/путь (встретилась цифра, '_', '/', '@', '#') —
    /// авто-конвертация его не трогает до следующей чистой границы (пробел / Enter).
    private var wordTainted = false

    // ретро-флип одиночной буквы (§7): 'f␣ns' -> «а ты»
    private var prevSingle: [KeyRec]? = nil
    private var prevSingleLayoutID: String? = nil
    private var prevSingleApp: pid_t = 0
    private var boundaryClean = true
    private var wordStartClean = false
    private var wordStartLayoutID: String? = nil

    private var noFlipUntil: TimeInterval = 0
    private var markCount = 0
    private var wdTicks = 0

    // тап-клавиши смены раскладки (Shift / CapsLock / др.) и двойной Shift
    private var lastShiftDown: TimeInterval = 0
    private var anyKeySinceShift = true
    private var tapVk = 0
    private var lastTapDoneAt: TimeInterval = 0
    private var tapTarget = 0              // 0 = РУС, 1 = ENG
    private var tapDownAt: TimeInterval = 0
    private var tapAlone = false

    // Option-тап «как в Caramba» (принудительный переворот слова / быстрый откат ложной автозамены)
    private var optTapVk = 0
    private var optTapDownAt: TimeInterval = 0
    private var shiftPairClean = false

    /// v1.4.1 (§25.1): сессионный лок после ручного выбора языка. Только поток тапа
    /// (или inline без тапа); SelfTest читает напрямую.
    private(set) var manualSession = ManualSession()
    /// Поколение, для которого на macOS запланирована отложенная AX-проверка `Enter` (SelfTest).
    private(set) var pendingEnterCheckGen: UInt64?

    /// Время последнего реального не-модификаторного `keyDown` (синхронно с `manualSession.lastInputAt`).
    private var lastInputAt: TimeInterval = 0
    private var lastLetterAt: TimeInterval = 0
    private var lastSpaceTextTick: TimeInterval = 0

    /// Физические клавиши, чей `keyDown` мы проглотили: их парный `keyUp` тоже глотаем,
    /// чтобы в React/Electron/Telegram не прилетал осиротевший `Space`/`Enter` keyUp.
    private var swallowedKeys: Set<Int> = []

    private var layoutRefreshTimer: Timer?

    // точка отката последней замены. Сброс в false обнуляет `_undoAppPid` (§24.4 п.4):
    // возврат фокуса в приложение отката сохраняет точку, только пока она жива.
    private var undoPending = false {
        didSet { if !undoPending && oldValue { setUndoAppPid(0) } }
    }
    private var undoFromAuto = false       // true = точка поставлена АВТО-конвертацией (для авто-отказа по Cmd+Z / Option-тапу)
    private var autoRejectEligible = false // Запрет №7: выживает ТОЛЬКО для мгновенного Cmd+Z без промежуточного ввода
    private var undoText = ""
    private var undoConvertedTail = ""     // P0-7: реально напечатанный у каретки хвост (для AX-гейта отката)
    private var undoLen = 0
    private var undoPrefix = ""
    private var undoPrefixLen = 0
    private var undoSepText = ""
    private var undoLayout: LayoutService.LayoutData?
    private var undoApp: pid_t = 0
    private var undoAt: TimeInterval = 0
    private var keysSinceUndoPoint = 0
    private var undoTail: [KeyRec] = []
    private var undoTailBroken = false
    private var lastConvertInfo = "-"

    // ожидаемая раскладка и компенсация TIS-лага
    private var expectedLayoutID: String?
    private var expectedApp: pid_t = 0
    private var expectGraceUntil: TimeInterval = 0
    private var _switchSerial = 0
    private var switchSerial: Int {
        get { stateLock.lock(); defer { stateLock.unlock() }; return _switchSerial }
        set { stateLock.lock(); _switchSerial = newValue; stateLock.unlock() }
    }

    /// Компенсация лага `TISSelectInputSource`: пока фактическая раскладка ОС не догнала
    /// `gapLayout` (до `gapDeadline`), нажатые клавиши переводятся в `gapLayout` и
    /// отправляются через `injectorQueue` без задержки отображения и без перестановки букв.
    private var gapActive = false
    private var gapLayout: LayoutService.LayoutData?
    private var gapDeadline: TimeInterval = 0

    // самообучение
    private var rejected = Set<String>()
    private var accepted = Set<String>()
    private let rejectedCap = 1000
    private let learnedLock = NSLock()

    // состояние переднего приложения и AXObserver его окон/фокуса (синхронизировано через stateLock)
    private var _fgApp: pid_t = 0
    private var _fgProc = ""
    private var _lastExternalProc = ""
    private var _fgExec = ""
    private var _fgBundle = ""
    private var _fgIsOwnApp = false
    private var fgApp: pid_t { stateLock.lock(); defer { stateLock.unlock() }; return _fgApp }
    private var fgProc: String { stateLock.lock(); defer { stateLock.unlock() }; return _fgProc }
    private var fgExec: String { stateLock.lock(); defer { stateLock.unlock() }; return _fgExec }
    private var fgBundle: String { stateLock.lock(); defer { stateLock.unlock() }; return _fgBundle }
    private var fgIsOwnApp: Bool { stateLock.lock(); defer { stateLock.unlock() }; return _fgIsOwnApp }
    private var procCache: [pid_t: (proc: String, exec: String, bundle: String)] = [:]
    private var axObserver: AXObserver?
    private var axObservedPid: pid_t = 0
    private var lastFocusedElementHash: CFHashCode = 0   // только main
    private var lastFocusedWindowHash: CFHashCode = 0    // только main

    // v1.4.0 (§24.4): внешнее приложение для карточки поповера и исключений (под stateLock)
    private var _lastExternalDisplayName = ""
    private var _lastExternalExec = ""
    private var _lastExternalPid: pid_t = 0
    private var _lastExternalBundle = ""
    /// pid приложения живой точки отката (0 — точки нет); под stateLock, читается с main.
    private var _undoAppPid: pid_t = 0
    /// Экранные прямоугольники своего UI (статус-кнопка и поповер) в Quartz-координатах.
    private var _protectedUiRects: [CGRect] = []
    /// Последняя замена для UI (под stateLock).
    private var _lastConversion: LastConversion?

    /// Рабочий каталог экземпляра (фиксируется при init; §24.4 п.1) — все пути движка
    /// и асинхронные записи `ioQueue` используют только его.
    private let storageDir: String = SettingsStore.dir
    private let hooksInstalled: Bool
    private let manageAutostart: Bool

    private var _uiSettingsActive = false
    private var _sandboxFocused = false
    private var _inputSeq: UInt64 = 0
    private func bumpInputSeq() { stateLock.lock(); _inputSeq &+= 1; stateLock.unlock() }
    private var currentInputSeq: UInt64 { stateLock.lock(); defer { stateLock.unlock() }; return _inputSeq }
    /// Атомарная эпоха инжекции: инкрементируется на навигацию (стрелки/Home/End) и клик мыши,
    /// чтобы отменять отложенную задачу в `injectorQueue` до отправки Backspaces, если курсор уже ушёл.
    private var _injectionEpoch: UInt64 = 0
    private func bumpInjectionEpoch() { stateLock.lock(); _injectionEpoch &+= 1; stateLock.unlock() }
    private var injectionEpoch: UInt64 { stateLock.lock(); defer { stateLock.unlock() }; return _injectionEpoch }
    public var uiSettingsActive: Bool {
        get { stateLock.lock(); defer { stateLock.unlock() }; return _uiSettingsActive }
        set { stateLock.lock(); _uiSettingsActive = newValue; stateLock.unlock() }
    }
    public var sandboxFocused: Bool {
        get { stateLock.lock(); defer { stateLock.unlock() }; return _sandboxFocused }
        set { stateLock.lock(); _sandboxFocused = newValue; stateLock.unlock() }
    }

    private var onboardingAutoShown = false
    private var readyInfoFired = false

    public static var showOnboardingHook: (() -> Void)?

    static func showOnboarding() {
        DispatchQueue.main.async { showOnboardingHook?() }
    }

    public var onConverted: ((String, String) -> Void)?
    public var onInfo: ((String) -> Void)?
    public var onSettingsApplied: (() -> Void)?

    static let ms: () -> TimeInterval = { CACurrentMediaTime() }

    /// `installHooks == false` (SelfTest/UITest): без CGEventTap, таймера раскладки,
    /// подписок NSWorkspace/AX и онбординга. `manageAutostart == false`: сброс настроек
    /// не трогает LaunchAgent.
    public init(_ settings: Settings, installHooks: Bool = true, manageAutostart: Bool = true) {
        _s = settings
        hooksInstalled = installHooks
        self.manageAutostart = manageAutostart
        _exclusionList = Engine.parseExclusions(settings.exclusions)
        _ = WordDict.ruBig
        _ = WordDict.enBig
        LanguageTables.ensureBigSets()
        _ = LanguageTables.possibleWord("тест", 0)
        _ = LanguageTables.possibleWord("test", 1)
        loadLearned()
        guard installHooks else { return }
        startLayoutRefreshTimer()
        if ProcessInfo.processInfo.environment["OS_DISABLE_TAP"] != "1" {
            startTap()
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
                self?.checkConflictingSwitchersOnMain()
            }
        }
        watchForeground()
    }

    deinit {
        layoutRefreshTimer?.invalidate()
        teardownAxObserverOnMain()
        stopTap()
    }

    private func startLayoutRefreshTimer() {
        layoutRefreshTimer?.invalidate()
        LayoutService.refreshOnMain()
        PasswordGuard.refreshOnMain()
        let t = Timer(timeInterval: 0.25, repeats: true) { _ in
            LayoutService.refreshOnMain()
            PasswordGuard.refreshOnMain()
        }
        RunLoop.main.add(t, forMode: .common)
        layoutRefreshTimer = t
    }

    public func apply(_ settings: Settings) {
        let parsed = Engine.parseExclusions(settings.exclusions)
        stateLock.lock()
        _s = settings
        _exclusionList = parsed
        stateLock.unlock()
        // §25.1 п.2: выключение настройки немедленно снимает лок — строго на потоке тапа (ADR-005)
        if !settings.lockAutoAfterManualSwitch {
            performOnTapThread { [weak self] in self?.unlockManualSession("setting disabled") }
        }
        if Thread.isMainThread {
            onSettingsApplied?()
        } else {
            DispatchQueue.main.async { [weak self] in self?.onSettingsApplied?() }
        }
    }

    // --------------------------------------------------------- детектор конфликтов

    private static let conflictingBundles: [(id: String, name: String)] = [
        ("tech.caramba.switcher", "Caramba Switcher"),
        ("ru.yandex.desktop.PuntoSwitcher", "Punto Switcher"),
    ]

    private func checkConflictingSwitchersOnMain() {
        dispatchPrecondition(condition: .onQueue(.main))
        for app in NSWorkspace.shared.runningApplications where !app.isTerminated {
            let bid = app.bundleIdentifier ?? ""
            let lname = (app.localizedName ?? "").lowercased()
            if let hit = Self.conflictingBundles.first(where: { $0.id == bid }) {
                logLine("CONFLICT: обнаружен запущенный \(hit.name) (pid=\(app.processIdentifier))")
                fireInfo("Конфликт: запущен \(hit.name) — закройте его, иначе ввод будет ломаться")
                return
            }
            if lname.contains("caramba switcher") || lname.contains("punto switcher") {
                let title = app.localizedName ?? "другой свитчер"
                logLine("CONFLICT: обнаружен запущенный \(title) (pid=\(app.processIdentifier))")
                fireInfo("Конфликт: запущен \(title) — закройте его")
                return
            }
        }
    }

    // ------------------------------------------------------------------ хук (CGEventTap)

    private func createTapPort() -> CFMachPort? {
        let mask = (1 << CGEventType.keyDown.rawValue)
            | (1 << CGEventType.keyUp.rawValue)
            | (1 << CGEventType.flagsChanged.rawValue)
            | (1 << CGEventType.leftMouseDown.rawValue)
            | (1 << CGEventType.rightMouseDown.rawValue)
            | (1 << CGEventType.otherMouseDown.rawValue)
        return CGEvent.tapCreate(tap: .cgSessionEventTap, place: .headInsertEventTap,
                                 options: .defaultTap, eventsOfInterest: CGEventMask(mask),
                                 callback: { proxy, type, event, refcon in
            guard let refcon = refcon else { return Unmanaged.passUnretained(event) }
            let me = Unmanaged<Engine>.fromOpaque(refcon).takeUnretainedValue()
            return me.tapCallback(proxy: proxy, type: type, event: event)
        }, userInfo: Unmanaged.passUnretained(self).toOpaque())
    }

    /// Пока бандл не в «Программах» (Загрузки, DMG, карантин), тап не создаётся,
    /// чтобы macOS не запоминал временный путь в TCC.
    private var tapCreationBlocked: Bool {
        AppInstallLocation.current().needsMove
    }

    private func startTap() {
        if tapCreationBlocked {
            logLine("tap SKIPPED: приложение не в «Программах» — сначала перенос")
            ensureTapThread()
            DispatchQueue.main.async { [weak self] in self?.onboardingCheckOnMain() }
            return
        }
        guard let port = createTapPort() else {
            logLine("tap FAILED: нет разрешения («Универсальный доступ»)")
            onboardingAutoShown = true
            Self.showOnboarding()
            ensureTapThread()
            return
        }
        tap = port
        ensureTapThread(initialPort: port)
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.0) { [weak self] in self?.onboardingCheckOnMain() }
    }

    /// Создаёт тап на текущем (tap-)потоке, если его ещё нет и перенос не требуется.
    /// Вызывается только на потоке OpenSwitcherTap (10-секундный таймер и `retryTapIfNeeded`).
    private func createTapOnTapThreadIfNeeded() {
        guard !tapCreationBlocked, tap == nil else { return }
        guard let port = createTapPort() else { return }
        tap = port
        CFRunLoopAddSource(CFRunLoopGetCurrent(),
                           CFMachPortCreateRunLoopSource(kCFAllocatorDefault, port, 0), .commonModes)
        resetTapState()
        logLine("tap CREATED after permission grant")
        onboardingCheckAsync()
    }

    private func ensureTapThread(initialPort: CFMachPort? = nil) {
        guard tapThread == nil else { return }
        let port = initialPort
        let thread = Thread { [weak self] in
            let rlCF = RunLoop.current.getCFRunLoop()
            self?.tapRunLoop = rlCF
            if let port = port ?? self?.tap {
                CFRunLoopAddSource(rlCF, CFMachPortCreateRunLoopSource(kCFAllocatorDefault, port, 0), .commonModes)
            }
            CFRunLoopTimerCreateWithHandler(kCFAllocatorDefault, 0, 60, 0, 0) { _ in
                DispatchQueue.main.async { [weak self] in
                    guard let self = self else { return }
                    let post = CGPreflightPostEventAccess()
                    let listen = CGPreflightListenEventAccess()
                    let ax = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: false] as CFDictionary)
                    let tapAlive = self.tap != nil
                    self.logLine(String(format: "perms: post=%d listen=%d ax=%d tapAlive=%d", post ? 1 : 0, listen ? 1 : 0, ax ? 1 : 0, tapAlive ? 1 : 0))
                }
            }.map { CFRunLoopAddTimer(rlCF, $0, .commonModes) }

            CFRunLoopAddTimer(rlCF, CFRunLoopTimerCreateWithHandler(kCFAllocatorDefault, 0, 10, 0, 0) { [weak self] _ in
                guard let self = self else { return }
                if let t = self.tap {
                    if !CGEvent.tapIsEnabled(tap: t) {
                        CGEvent.tapEnable(tap: t, enable: true)
                        self.resetTapState()
                        self.logLine("tap REVIVED after death")
                    } else if self.wdTicks % 10 == 9 {
                        self.logLine("watchdog: heartbeat ok")
                    }
                    self.wdTicks += 1
                    self.onboardingCheckAsync()
                } else {
                    self.createTapOnTapThreadIfNeeded()
                }
            }, .commonModes)
            RunLoop.current.run()
        }
        thread.name = "OpenSwitcherTap"
        thread.qualityOfService = .userInteractive
        thread.start()
        tapThread = thread
    }

    private func stopTap() {
        stateLock.lock()
        let t = _tap
        _tap = nil
        stateLock.unlock()
        if let t = t { CFMachPortInvalidate(t) }
    }

    /// Немедленно пытается создать event tap на tap-потоке, если разрешения только что выданы
    /// (вызывается 1-секундным тиком окна онбординга). Пока нужен перенос — ничего не делает.
    public func retryTapIfNeeded() {
        stateLock.lock()
        let rl = _tapRunLoop
        let hasTap = _tap != nil
        stateLock.unlock()
        guard let rl = rl, !hasTap, !tapCreationBlocked else { return }
        CFRunLoopPerformBlock(rl, CFRunLoopMode.commonModes.rawValue) { [weak self] in
            self?.createTapOnTapThreadIfNeeded()
        }
        CFRunLoopWakeUp(rl)
    }

    public var currentAppName: String { fgProc }
    /// Основной ключ внешнего приложения для `exclusions` (как в `isExcludedHere`).
    /// v1.4.1 (§25.1 п.7): до первого внешнего окна собственный процесс не показывается.
    public var lastExternalAppName: String {
        stateLock.lock()
        defer { stateLock.unlock() }
        return _lastExternalProc.isEmpty ? (_fgIsOwnApp ? "" : _fgProc) : _lastExternalProc
    }
    /// Человеческое имя (`localizedName` без `.app`) для карточки поповера.
    public var lastExternalAppDisplayName: String {
        stateLock.lock()
        defer { stateLock.unlock() }
        if !_lastExternalDisplayName.isEmpty { return _lastExternalDisplayName }
        return _lastExternalProc.isEmpty ? (_fgIsOwnApp ? "" : _fgProc) : _lastExternalProc
    }
    /// Имя исполняемого файла без `.app` в нижнем регистре.
    public var lastExternalAppExec: String {
        stateLock.lock()
        defer { stateLock.unlock() }
        return _lastExternalExec
    }
    public var lastExternalAppPid: pid_t {
        stateLock.lock()
        defer { stateLock.unlock() }
        return _lastExternalPid
    }
    public var lastExternalAppBundleId: String {
        stateLock.lock()
        defer { stateLock.unlock() }
        return _lastExternalBundle
    }

    public var learnedCounts: (rejected: Int, accepted: Int) {
        learnedLock.lock()
        defer { learnedLock.unlock() }
        return (rejected.count, accepted.count)
    }

    public static func openInEditor(_ path: String) {
        let exists = FileManager.default.fileExists(atPath: path)
        if !exists { FileManager.default.createFile(atPath: path, contents: nil) }
        NSWorkspace.shared.open(URL(fileURLWithPath: path))
    }

    public func bumpSwitchSerial() {
        switchSerial += 1
    }

    private func switchLayoutOnMain(_ data: LayoutService.LayoutData, source: String) {
        let from = LayoutService.currentLayout()?.id.prefix(8) ?? "?"
        let to = data.id.prefix(8)
        logLine("layout switch: \(from) -> \(to) (\(source))")
        DispatchQueue.main.async { LayoutService.switchTo(data) }
    }

    private func verifySwitch(target: LayoutService.LayoutData) {
        let serial = switchSerial
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.35) { [weak self] in
            guard let self = self, self.switchSerial == serial else { return }
            LayoutService.refreshOnMain()
            if LayoutService.currentLayout()?.id == target.id { return }
            self.logLine("switch lag/ignored -> TISSelect retry")
            _ = LayoutService.switchTo(target)
        }
    }

    private func resetTapState() {
        swallowedKeys.removeAll()
        tapVk = 0
        tapAlone = false
        optTapVk = 0
        shiftPairClean = false
    }

    // ------------------------------------------------------- онбординг разрешений

    public func permissionsState() -> (tap: Bool, accessibility: Bool) {
        (tap != nil, accessibilityTrusted(prompt: false))
    }

    private func onboardingCheckAsync() {
        DispatchQueue.main.async { [weak self] in self?.onboardingCheckOnMain() }
    }

    private func onboardingCheckOnMain() {
        guard onboardingAllowed else { return }
        let tapOk = tap != nil
        let axOk = accessibilityTrusted(prompt: false)
        let assessment = OnboardingAssessment.evaluate(
            location: AppInstallLocation.current(),
            accessibilityGranted: axOk,
            listenGranted: Permissions.listenEventGranted(),
            tapAlive: tapOk
        )
        if !assessment.allReady {
            if !onboardingAutoShown {
                onboardingAutoShown = true
                Self.showOnboarding()
            }
            return
        }
        if !readyInfoFired {
            readyInfoFired = true
            fireInfo("Работаю! Напечатайте ghbdtn и пробел")
        }
    }

    public func fireReadyInfoFromOnboarding() {
        guard !readyInfoFired else { return }
        readyInfoFired = true
        fireInfo("Работаю! Напечатайте ghbdtn и пробел")
    }

    private var onboardingAllowed: Bool {
        hooksInstalled && ProcessInfo.processInfo.environment["OS_DISABLE_TAP"] != "1"
    }

    // ------------------------------------------------------- фильтрация событий тапа

    /// Проверка: несёт ли событие `virtualKey == 0` кастомную Unicode-строку (диктовка,
    /// эмодзи-панель, текстовые замены, синтетический юникод сторонних утилит), чтобы
    /// не принять `0x00` за физическую клавишу 'a' / 'ф'.
    private static func isCustomUnicodeKeyZero(_ event: CGEvent, code: Int) -> Bool {
        guard code == 0x00 else { return false }
        let flags = event.flags
        if flags.contains(.maskCommand) || flags.contains(.maskControl) || flags.contains(.maskAlternate) {
            return false
        }
        var len = 0
        var chars = [UniChar](repeating: 0, count: 8)
        event.keyboardGetUnicodeString(maxStringLength: 8, actualStringLength: &len, unicodeString: &chars)
        guard len > 0 else { return false }
        if len > 1 { return true }
        let s = String(utf16CodeUnits: chars, count: 1).lowercased()
        // в RU/EN раскладках клавиша 0x00 даёт 'a' или 'ф'
        return s != "a" && s != "ф"
    }

    private func tapCallback(proxy: CGEventTapProxy, type: CGEventType, event: CGEvent) -> Unmanaged<CGEvent>? {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            logLine("tap DISABLED by system (\(type == .tapDisabledByTimeout ? "timeout" : "user input")) — reviving")
            if let t = tap { CGEvent.tapEnable(tap: t, enable: true) }
            resetTapState()
            return Unmanaged.passUnretained(event)
        }
        // 1) Собственная инжекция — пропускаем мгновенно
        if event.getIntegerValueField(TextConverter.userField) == TextConverter.selfMagic {
            return Unmanaged.passUnretained(event)
        }
        drainSessionReset()

        // 2) Чужая синтетика (сторонние утилиты, автозаполнение паролей, текстовые экспандеры):
        //    у реального HID-ввода eventSourceUnixProcessID == 0.
        let srcPid = event.getIntegerValueField(.eventSourceUnixProcessID)
        if srcPid != 0 {
            if s.devLog, type == .keyDown {
                let kc = Int(event.getIntegerValueField(.keyboardEventKeycode))
                logLine(String(format: "ev-foreign: pid=%lld code=0x%02X (ignored, buffer cleared)", srcPid, kc))
            }
            if type == .keyDown {
                buf.clear()
                lastWordSepKey = 0
                prevSingle = nil
                boundaryClean = false
                wordTainted = true
                autoRejectEligible = false
                if undoPending { undoTailBroken = true }
            }
            return Unmanaged.passUnretained(event)
        }

        if s.devLog, type == .keyDown || type == .keyUp || type == .flagsChanged {
            let kc = Int(event.getIntegerValueField(.keyboardEventKeycode))
            let fl = event.flags
            var f = ""
            if fl.contains(.maskShift) { f += "S" }
            if fl.contains(.maskCommand) { f += "C" }
            if fl.contains(.maskAlternate) { f += "A" }
            if fl.contains(.maskControl) { f += "^" }
            if fl.contains(.maskAlphaShift) { f += "caps" }
            logLine(String(format: "ev: type=%d code=0x%02X flags=[%@]", type.rawValue, kc, f))
        }

        switch type {
        case .keyDown:
            let code = Int(event.getIntegerValueField(.keyboardEventKeycode))
            if Self.isCustomUnicodeKeyZero(event, code: code) {
                buf.clear()
                lastWordSepKey = 0
                prevSingle = nil
                boundaryClean = false
                if undoPending { undoTailBroken = true }
                return Unmanaged.passUnretained(event)
            }
            if !onKeyDown(event) {
                swallowedKeys.insert(code)
                return nil
            }
            swallowedKeys.remove(code)
        case .keyUp:
            let code = Int(event.getIntegerValueField(.keyboardEventKeycode))
            let wasSwallowed = swallowedKeys.remove(code) != nil
            let passUp = onKeyUp(event)
            if wasSwallowed || !passUp { return nil }
        case .flagsChanged:
            if !onFlagsChanged(event) { return nil }
        case .leftMouseDown, .rightMouseDown, .otherMouseDown:
            onMouseDown(event)
        default: break
        }
        return Unmanaged.passUnretained(event)
    }

    private func currentFlags(_ event: CGEvent) -> CGEventFlags { event.flags }

    private func heldMods(_ event: CGEvent) -> (ctrl: Bool, alt: Bool, cmd: Bool) {
        let f = event.flags
        return (f.contains(.maskControl), f.contains(.maskAlternate), f.contains(.maskCommand))
    }

    // ------------------------------------------------------------------ переднее окно и AXObserver

    private var fgObserver: NSObjectProtocol?
    private var launchObserver: NSObjectProtocol?

    private func watchForeground() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.fgObserver = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.didActivateApplicationNotification, object: nil, queue: .main
            ) { [weak self] _ in
                self?.foregroundChanged()
            }
            self.launchObserver = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.didLaunchApplicationNotification, object: nil, queue: .main
            ) { [weak self] _ in
                self?.checkConflictingSwitchersOnMain()
            }
            self.syncForegroundFromWorkspace()
        }
    }

    private let resetLock = NSLock()
    private var pendingResetFlag = false
    private var pendingResetPreserveUndo = false
    private var pendingResetPreserveManualLock = false
    /// Момент самого позднего ВНЕШНЕГО перехода (`preserveManualLock == false`) до дренажа.
    private var pendingResetAt: TimeInterval = 0

    /// `preserveUndo == true` (переход в свой UI / возврат фокуса в приложение отката):
    /// чистим буфер и ретро-кандидата, но сохраняем точку отката. Несколько запросов
    /// до дренажа объединяются через `&&`: цепочка `A -> B (false) -> поповер (true)`
    /// без HID-событий всё равно сбрасывает откат (§24.4 п.4).
    /// v1.4.1 (§25.1 п.6): `preserveManualLock` объединяется так же (`&&`), а для внешних
    /// переходов хранится `max` временной метки `at` — фаза `Armed` (< 5 с) в дренаже
    /// оценивается от реального момента смены фокуса, а не от следующего нажатия.
    func requestSessionReset(preserveUndo: Bool = false, preserveManualLock: Bool = false,
                             at: TimeInterval = Engine.ms()) {
        resetLock.lock()
        if pendingResetFlag {
            pendingResetPreserveUndo = pendingResetPreserveUndo && preserveUndo
            pendingResetPreserveManualLock = pendingResetPreserveManualLock && preserveManualLock
        } else {
            pendingResetFlag = true
            pendingResetPreserveUndo = preserveUndo
            pendingResetPreserveManualLock = preserveManualLock
            pendingResetAt = 0
        }
        if !preserveManualLock {
            pendingResetAt = max(pendingResetAt, at)
        }
        resetLock.unlock()
    }

    private func consumeSessionReset() -> (pending: Bool, preserveUndo: Bool, preserveManualLock: Bool, at: TimeInterval) {
        resetLock.lock()
        defer { resetLock.unlock() }
        if pendingResetFlag {
            pendingResetFlag = false
            let r = (true, pendingResetPreserveUndo, pendingResetPreserveManualLock, pendingResetAt)
            pendingResetPreserveUndo = false
            pendingResetPreserveManualLock = false
            pendingResetAt = 0
            return r
        }
        return (false, false, false, 0)
    }

    /// Только на потоке тапа (или inline без тапа).
    func drainSessionReset() {
        let r = consumeSessionReset()
        if r.pending {
            resetSession(preserveUndo: r.preserveUndo, preserveManualLock: r.preserveManualLock, at: r.at)
        }
    }

    private func setUndoAppPid(_ pid: pid_t) {
        stateLock.lock()
        _undoAppPid = pid
        stateLock.unlock()
    }

    private func currentUndoAppPid() -> pid_t {
        stateLock.lock()
        defer { stateLock.unlock() }
        return _undoAppPid
    }

    private func resetSession(preserveUndo: Bool = false, preserveManualLock: Bool = true,
                              at: TimeInterval = 0) {
        if buf.count > 0 { lastWord = buf.snapshot() }
        lastWordSepKey = 0
        lastWordApp = 0
        buf.clear()
        wordTainted = false
        prevSingle = nil
        boundaryClean = true
        anyKeySinceShift = true
        tapAlone = false
        optTapVk = 0
        autoRejectEligible = false
        if !preserveUndo {
            undoPending = false
            undoTailBroken = true
        }
        gapActive = false
        gapLayout = nil
        // §25.1 п.6: внешний переход снимает лок в `Typing` или по истечении окна пред-ввода;
        // свой UI и возврат в то же внешнее окно (`preserveManualLock`) лок сохраняют
        if !preserveManualLock && manualSession.shouldUnlockOnExternalTransition(at: at) {
            unlockManualSession("focus changed")
        }
        expectedLayoutID = nil
        lastSpaceTextTick = 0
    }

    private func foregroundChanged(alwaysReset: Bool = false) {
        let prevApp = fgApp
        let prevExternalPid = syncForegroundFromWorkspace()
        LayoutService.refreshOnMain()
        PasswordGuard.forceRefreshOnMain()
        guard alwaysReset || (fgApp != 0 && prevApp != 0 && prevApp != fgApp) else { return }
        bumpInjectionEpoch()
        handleForegroundTransition(curApp: fgApp, isOwn: fgIsOwnApp, prevExternalPid: prevExternalPid,
                                   at: Engine.ms())
        notifyStateChanged()
    }

    /// Решение о сбросе сессии при смене переднего приложения (main; SelfTest — напрямую).
    /// §24.4 п.4: свой UI (поповер/настройки) и возврат фокуса в приложение отката
    /// не разрушают точку отката; переход в ДРУГОЕ внешнее приложение — сбрасывает.
    /// §25.1 п.6: свой UI и возврат в то же внешнее приложение (`prevExternalPid`)
    /// сохраняют `ManualSession`; иной внешний переход оценивается в дренаже по `at`.
    func handleForegroundTransition(curApp: pid_t, isOwn: Bool, prevExternalPid: pid_t, at: TimeInterval) {
        let undoPid = currentUndoAppPid()
        let preserveLock = isOwn || (prevExternalPid != 0 && curApp == prevExternalPid)
        if isOwn || (undoPid != 0 && curApp == undoPid) {
            requestSessionReset(preserveUndo: true, preserveManualLock: preserveLock, at: at)
        } else {
            setUndoAppPid(0)
            requestSessionReset(preserveUndo: false, preserveManualLock: preserveLock, at: at)
        }
    }

    /// Возвращает `prevExternalPid` — pid последнего внешнего приложения ДО перезаписи `_lastExternalPid`.
    @discardableResult
    private func syncForegroundFromWorkspace() -> pid_t {
        dispatchPrecondition(condition: .onQueue(.main))
        let front = NSWorkspace.shared.frontmostApplication
        let appPid = front?.processIdentifier ?? 0
        var bundle = (front?.bundleIdentifier ?? "").lowercased()
        let isOwn = bundle == "com.openswitcher.app" || bundle.hasPrefix("com.openswitcher")
        var name: String
        var exec: String
        var display = front?.localizedName ?? ""
        if display.lowercased().hasSuffix(".app") { display.removeLast(4) }
        if let cached = procCache[appPid], !cached.proc.isEmpty {
            name = cached.proc
            exec = cached.exec
            bundle = cached.bundle
        } else {
            var n = (front?.localizedName ?? bundle).lowercased()
            if n.hasSuffix(".app") { n.removeLast(4) }
            var e = (front?.executableURL?.lastPathComponent ?? "").lowercased()
            if e.hasSuffix(".app") { e.removeLast(4) }
            name = n
            exec = e
            if procCache.count > 200 { procCache.removeAll() }
            if appPid != 0 && !name.isEmpty {
                procCache[appPid] = (name, exec, bundle)
            }
        }
        stateLock.lock()
        let prevExternalPid = _lastExternalPid
        _fgApp = appPid
        _fgProc = name
        _fgExec = exec
        _fgBundle = bundle
        _fgIsOwnApp = isOwn
        if !isOwn && !name.isEmpty {
            _lastExternalProc = name
            _lastExternalDisplayName = display.isEmpty ? name : display
            _lastExternalExec = exec
            _lastExternalPid = appPid
            _lastExternalBundle = bundle
        }
        stateLock.unlock()
        // §24.4 п.4: временный фокус своего UI НЕ сносит AXObserver целевого приложения —
        // при возврате в то же окно и поле точка отката не сбрасывается.
        if !isOwn { installAxObserverOnMain(for: appPid) }
        return prevExternalPid
    }

    /// Подписка на смену активного окна и поля ввода внутри переднего приложения
    /// (заменяет неработавший локальный `NSWindow.didBecomeKeyNotification`).
    private func installAxObserverOnMain(for pid: pid_t) {
        dispatchPrecondition(condition: .onQueue(.main))
        if pid == axObservedPid && axObserver != nil { return }
        teardownAxObserverOnMain()
        guard pid > 0, !fgIsOwnApp, accessibilityTrusted(prompt: false) else { return }
        var obs: AXObserver?
        let err = AXObserverCreate(pid, { _, element, notification, refcon in
            guard let refcon = refcon else { return }
            let me = Unmanaged<Engine>.fromOpaque(refcon).takeUnretainedValue()
            let notif = notification as String
            LayoutService.refreshOnMain()
            PasswordGuard.forceRefreshOnMain()
            if notif == (kAXFocusedWindowChangedNotification as String) {
                // возврат в то же окно (после поповера) — не смена окна
                let wh = CFHash(element)
                if wh != me.lastFocusedWindowHash {
                    me.lastFocusedWindowHash = wh
                    me.bumpInjectionEpoch()
                    me.requestSessionReset()
                }
            } else if notif == (kAXFocusedUIElementChangedNotification as String) {
                let h = CFHash(element)
                if h != me.lastFocusedElementHash {
                    me.lastFocusedElementHash = h
                    // Не рвём буфер во время живой печати (автокомплит-попапы меняют элемент
                    // через 10–50 мс после буквы), но сбрасываем при переходе в другое поле
                    if Engine.ms() - me.lastLetterAt > 0.25 {
                        me.requestSessionReset()
                    }
                }
            }
        }, &obs)
        guard err == .success, let observer = obs else { return }
        let axApp = AXUIElementCreateApplication(pid)
        refreshFocusHashesOnMain(axApp: axApp)
        let ptr = Unmanaged.passUnretained(self).toOpaque()
        AXObserverAddNotification(observer, axApp, kAXFocusedWindowChangedNotification as CFString, ptr)
        AXObserverAddNotification(observer, axApp, kAXFocusedUIElementChangedNotification as CFString, ptr)
        CFRunLoopAddSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(observer), .commonModes)
        axObserver = observer
        axObservedPid = pid
    }

    /// Снимает хэши активного окна и фокусного элемента приложения (только main).
    private func refreshFocusHashesOnMain(axApp: AXUIElement) {
        dispatchPrecondition(condition: .onQueue(.main))
        AXUIElementSetMessagingTimeout(axApp, 0.05)
        var win: CFTypeRef?
        if AXUIElementCopyAttributeValue(axApp, kAXFocusedWindowAttribute as CFString, &win) == .success,
           let w = win {
            lastFocusedWindowHash = CFHash(w)
        }
        var el: CFTypeRef?
        if AXUIElementCopyAttributeValue(axApp, kAXFocusedUIElementAttribute as CFString, &el) == .success,
           let e = el {
            lastFocusedElementHash = CFHash(e)
        }
    }

    /// Вызывается с потока тапа при постановке точки отката: AX-вызовы — строго на main async.
    private func scheduleFocusHashRefresh(pid: pid_t) {
        guard hooksInstalled, pid > 0 else { return }
        DispatchQueue.main.async { [weak self] in
            guard let self = self, self.axObservedPid == pid, self.axObserver != nil else { return }
            self.refreshFocusHashesOnMain(axApp: AXUIElementCreateApplication(pid))
        }
    }

    private func teardownAxObserverOnMain() {
        if let obs = axObserver {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(obs), .commonModes)
            axObserver = nil
        }
        axObservedPid = 0
    }

    // ------------------------------------------------------------------ ManualSession (§6.3, §25)

    /// Взведение сессионного лока во всех 6 точках ручного/явного переключения
    /// (`updateForeground`, `switchToLanguageOnTap`, `switchToOtherLayoutOnTap`,
    /// `undoLastConversionOnTap`, `selPollTickOnMain` → поток тапа, `switchLayoutExplicit` → поток тапа).
    /// Часы ввода обновляются вместе с `armedAt`: первая буква после долгой паузы лок не снимает.
    func lockAutoSwitch(now: TimeInterval = Engine.ms()) {
        guard s.lockAutoAfterManualSwitch else { return }
        manualSession.arm(now: now)
        lastInputAt = now
        pendingEnterCheckGen = nil
        logLine("manual-session: armed (gen=\(manualSession.generation))")
    }

    /// Снятие лока (поток тапа или inline без тапа).
    func unlockManualSession(_ reason: String) {
        guard manualSession.locked || manualSession.hasTyped else { return }
        manualSession.reset()
        pendingEnterCheckGen = nil
        logLine("auto-unlock: \(reason)")
    }

    /// SelfTest: детерминированная подмена `PasswordGuard.isSecureFocused` (системный Secure Input
    /// хоста) в ветке исключений `onKeyDown`. nil — живое значение.
    var secureFocusOverrideForTesting: Bool?
    private var secureFocusedNow: Bool { secureFocusOverrideForTesting ?? PasswordGuard.isSecureFocused }

    /// Свой UI OpenSwitcher вне песочницы настроек: ввод там не влияет на сессию внешнего окна.
    func isInOwnUiOutsideSandbox() -> Bool {
        stateLock.lock()
        defer { stateLock.unlock() }
        return _fgIsOwnApp && !(_uiSettingsActive && _sandboxFocused)
    }

    /// §25.1 п.3: проверка простоя 40 с и обновление часов ввода на каждом реальном
    /// не-модификаторном `keyDown` (`F8` сюда не попадает — отсекается раньше).
    private func manualSessionClockTick(now: TimeInterval) {
        if manualSession.isIdleExpired(now: now) {
            let idle = now - max(manualSession.lastInputAt, manualSession.armedAt)
            manualSession.reset()
            pendingEnterCheckGen = nil
            logLine(String(format: "auto-unlock: session idle >=40s (%.0f ms)", idle * 1000))
        }
        manualSession.lastInputAt = now
        lastInputAt = now
    }

    /// Переход `Armed → Typing` (символ набора, пробел/разделитель, `Backspace`, `Shift+Enter`).
    private func markManualSessionTyped() {
        if manualSession.locked { manualSession.hasTyped = true }
    }

    private static func isEnterKey(_ code: Int) -> Bool {
        code == KeyCodeMap.enter || code == KeyCodeMap.keypadEnter
    }

    /// Ветка внешнего исключённого приложения / парольного поля (§25.1 п.3, п.5):
    /// `hasTyped` и голый `Enter` (синхронное снятие лока, без AX-опроса) — кроме своего UI вне песочницы.
    private func manualSessionKeyInExcludedOrSecure(code: Int, shift: Bool, cmdMods: Bool, backslashYo: Bool) {
        guard manualSession.locked, !isInOwnUiOutsideSandbox() else { return }
        if Self.isEnterKey(code) {
            if cmdMods { return }
            if shift {
                markManualSessionTyped()
            } else if manualSession.hasTyped {
                unlockManualSession("enter submitted")
            }
            return
        }
        if cmdMods { return }
        if KeyCodeMap.isLetterKey(code, allowBackslashYo: backslashYo) || KeyCodeMap.isDigitKey(code) ||
            KeyCodeMap.isSeparatorKey(code, shift: shift, allowBackslashYo: backslashYo) ||
            code == KeyCodeMap.backspace {
            markManualSessionTyped()
        }
    }

    /// Обычное поле, голый `Enter` в `Typing` (после `tryConvertWord`): через 80 мс AX-снимок на `main`,
    /// решение `ManualSession.shouldUnlockAfterEnter` — обратно на потоке тапа с проверкой поколения.
    private func scheduleEnterUnlockCheck() {
        let gen = manualSession.generation
        pendingEnterCheckGen = gen
        // SelfTest (`installHooks == false`): без живого AX и `main`-таймеров — решение
        // проверяется напрямую через `completeEnterUnlockCheck(gen:fieldInfo:)`.
        guard hooksInstalled else { return }
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.08) { [weak self] in
            guard let self = self else { return }
            let info = PasswordGuard.focusedFieldInfo()
            guard ManualSession.shouldUnlockAfterEnter(fieldInfo: info) else {
                self.logLine("manual-session: enter kept (multiline '\(info?.role ?? "?")')")
                return
            }
            self.performOnTapThread { [weak self] in
                self?.completeEnterUnlockCheck(gen: gen, fieldInfo: info)
            }
        }
    }

    /// Завершение отложенной проверки `Enter` на потоке тапа (inline в SelfTest).
    func completeEnterUnlockCheck(gen: UInt64, fieldInfo: (text: String, role: String)?) {
        if pendingEnterCheckGen == gen { pendingEnterCheckGen = nil }
        guard manualSession.locked, manualSession.generation == gen,
              ManualSession.shouldUnlockAfterEnter(fieldInfo: fieldInfo) else { return }
        unlockManualSession("enter submitted")
    }

    /// §5 шаг 3 / §25.1 п.4: изолированные ворота сессионного лока (без `updateForeground`,
    /// исключений, раскладок и инжекций). `true` — автоконвертации можно продолжать.
    func checkManualSessionGate(manual: Bool, now: TimeInterval) -> Bool {
        if manual { return true }
        guard s.lockAutoAfterManualSwitch, manualSession.locked else { return true }
        if manualSession.isIdleExpired(now: now) {
            unlockManualSession("session idle >=40s")
            return true
        }
        logLine("convert skip: locked")
        return false
    }

    private func updateForeground() {
        guard let cur = LayoutService.currentLayout() else { return }
        if let expected = expectedLayoutID, fgApp == expectedApp, cur.id != expected,
           Engine.ms() >= expectGraceUntil {
            lockAutoSwitch()
            noFlipUntil = max(noFlipUntil, Engine.ms() + 0.45)
        }
        expectedLayoutID = cur.id
        expectedApp = fgApp
        TextConverter.targetPid = fgApp
    }

    private func expectLayout(_ data: LayoutService.LayoutData) {
        expectedLayoutID = data.id
        expectedApp = fgApp
        expectGraceUntil = Engine.ms() + 1.2
        switchSerial += 1
    }

    /// Эффективная текущая раскладка с учётом активного окна `gapActive`:
    /// если мы сами переключили раскладку и досылаем нажатия в `gapLayout`,
    /// то текст на экране находится именно в `gapLayout`.
    private func effectiveCurrentLayout() -> LayoutService.LayoutData? {
        if gapActive, let gl = gapLayout {
            if LayoutService.currentLayout()?.id == gl.id || Engine.ms() >= gapDeadline {
                gapActive = false
                gapLayout = nil
            } else {
                return gl
            }
        }
        return LayoutService.currentLayout()
    }

    /// Нужно ли переводить и отправлять текущую клавишу через `injectorQueue`
    /// (пока выполняется замена ИЛИ система ещё не применила новую раскладку).
    private var shouldForwardViaInjector: Bool {
        if inFlightInjections > 0 { return true }
        if gapActive, let gl = gapLayout {
            if LayoutService.currentLayout()?.id == gl.id || Engine.ms() >= gapDeadline {
                gapActive = false
                gapLayout = nil
                return false
            }
            return true
        }
        return false
    }

    private func enqueueForwardedUnicode(_ text: String) {
        guard !text.isEmpty else { return }
        inFlightInjections += 1
        injectorQueue.async { [weak self] in
            TextConverter.sendUnicode(text, interCharDelayUs: 0)
            self?.performOnTapThread { [weak self] in
                guard let self = self else { return }
                self.inFlightInjections = max(0, self.inFlightInjections - 1)
            }
        }
    }

    private func enqueueForwardedBackspace() {
        inFlightInjections += 1
        injectorQueue.async { [weak self] in
            TextConverter.sendBackspaces(1, delayUs: 0)
            self?.performOnTapThread { [weak self] in
                guard let self = self else { return }
                self.inFlightInjections = max(0, self.inFlightInjections - 1)
            }
        }
    }

    private func enqueueForwardedEnter(shift: Bool) {
        inFlightInjections += 1
        injectorQueue.async { [weak self] in
            TextConverter.sendEnter(shift: shift)
            self?.performOnTapThread { [weak self] in
                guard let self = self else { return }
                self.inFlightInjections = max(0, self.inFlightInjections - 1)
            }
        }
    }

    private func enqueueForwardedTab(shift: Bool) {
        inFlightInjections += 1
        injectorQueue.async { [weak self] in
            TextConverter.sendTab(shift: shift)
            self?.performOnTapThread { [weak self] in
                guard let self = self else { return }
                self.inFlightInjections = max(0, self.inFlightInjections - 1)
            }
        }
    }

    private func enqueueForwardedEsc() {
        inFlightInjections += 1
        injectorQueue.async { [weak self] in
            TextConverter.sendEsc()
            self?.performOnTapThread { [weak self] in
                guard let self = self else { return }
                self.inFlightInjections = max(0, self.inFlightInjections - 1)
            }
        }
    }

    private func armGap(for target: LayoutService.LayoutData) {
        gapActive = true
        gapLayout = target
        gapDeadline = Engine.ms() + 0.55
    }

    private var _exclusionList: [String] = []

    private static func parseExclusions(_ raw: String) -> [String] {
        return raw.lowercased()
            .split(whereSeparator: { ",;".contains($0) })
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
    }

    private func isExcludedHere() -> Bool {
        stateLock.lock()
        let isOwn = _fgIsOwnApp
        let uiActive = _uiSettingsActive
        let sboxFocused = _sandboxFocused
        let proc = _fgProc
        let exec = _fgExec
        let bundle = _fgBundle
        let list = _exclusionList
        stateLock.unlock()

        if isOwn {
            return !(uiActive && sboxFocused)
        }
        if list.isEmpty { return false }
        for item in list {
            if !proc.isEmpty && proc == item { return true }
            if !exec.isEmpty && exec == item { return true }
            if !bundle.isEmpty && bundle == item { return true }
        }
        return false
    }

    // ------------------------------------------------------------------ модификаторы (безсостоятельно)

    /// Аппаратное определение нажатия/отпускания конкретного модификатора через
    /// device-dependent маски `IOKit/IOLLEvent.h` (`NX_DEVICE*KEYMASK`).
    /// Не инвертируется после сна, Lock Screen или парольного поля (`SecureEventInput`).
    private static func isModPressed(code: Int, flags: CGEventFlags) -> Bool {
        let raw = flags.rawValue
        switch code {
        case KeyCodeMap.leftShift:
            if (raw & 0x0000_0006) != 0 { return (raw & 0x0000_0002) != 0 }
            return flags.contains(.maskShift)
        case KeyCodeMap.rightShift:
            if (raw & 0x0000_0006) != 0 { return (raw & 0x0000_0004) != 0 }
            return flags.contains(.maskShift)
        case 0x3A: // leftOption
            if (raw & 0x0000_0060) != 0 { return (raw & 0x0000_0020) != 0 }
            return flags.contains(.maskAlternate)
        case 0x3D: // rightOption
            if (raw & 0x0000_0060) != 0 { return (raw & 0x0000_0040) != 0 }
            return flags.contains(.maskAlternate)
        case 0x37: // leftCommand
            if (raw & 0x0000_0018) != 0 { return (raw & 0x0000_0008) != 0 }
            return flags.contains(.maskCommand)
        case 0x36: // rightCommand
            if (raw & 0x0000_0018) != 0 { return (raw & 0x0000_0010) != 0 }
            return flags.contains(.maskCommand)
        case 0x3B: // leftControl
            if (raw & 0x0000_2001) != 0 { return (raw & 0x0000_0001) != 0 }
            return flags.contains(.maskControl)
        case 0x3E: // rightControl
            if (raw & 0x0000_2001) != 0 { return (raw & 0x0000_2000) != 0 }
            return flags.contains(.maskControl)
        case KeyCodeMap.capsLock:
            return CGEventSource.keyState(.hidSystemState, key: CGKeyCode(KeyCodeMap.capsLock))
        default:
            return false
        }
    }

    private func onFlagsChanged(_ event: CGEvent) -> Bool {
        let flags = currentFlags(event)
        let code = Int(event.getIntegerValueField(.keyboardEventKeycode))
        let now = Engine.ms()
        let m = heldModsFromFlags(flags)
        let isPress = Self.isModPressed(code: code, flags: flags)

        if s.devLog, KeyCodeMap.isModifier(code) {
            logLine(String(format: "flags: code=0x%02X press=%d tapVk=%d alone=%d", code, isPress ? 1 : 0, tapVk, tapAlone ? 1 : 0))
        }

        if isPress && code != 0x3A && code != 0x3D { optTapVk = 0 }

        let isShiftKey = code == KeyCodeMap.leftShift || code == KeyCodeMap.rightShift
        let shiftIsTapKey = (s.hotRuMods == 0 && (s.hotRuVk == KeyCodeMap.leftShift || s.hotRuVk == KeyCodeMap.rightShift))
            || (s.hotEnMods == 0 && (s.hotEnVk == KeyCodeMap.leftShift || s.hotEnVk == KeyCodeMap.rightShift))
        let isCapsTapKey = code == KeyCodeMap.capsLock
            && ((s.hotRuMods == 0 && s.hotRuVk == code) || (s.hotEnMods == 0 && s.hotEnVk == code))

        if isShiftKey && isPress {
            let bothShiftsHeld = (flags.rawValue & 0x0000_0006) == 0x0000_0006
            // Если зажаты оба Shift одновременно — одиночный Shift-тап ЗАПРЕЩЁН
            if bothShiftsHeld {
                tapVk = 0
                tapAlone = false
                if s.shiftShiftToggle && shiftPairClean {
                    shiftPairClean = false
                    lastShiftDown = 0
                    anyKeySinceShift = true
                    logLine("both-shifts: toggle auto")
                    toggleAuto()
                }
                return true
            }
            if !anyKeySinceShift && (now - lastShiftDown) >= 0 && (now - lastShiftDown) < 0.4
                && s.doubleShiftSwitch && !shiftIsTapKey {
                lastShiftDown = 0
                anyKeySinceShift = true
                tapAlone = false
                switchToOtherLayout()
                return true
            }
            lastShiftDown = now
            anyKeySinceShift = false
            if PasswordGuard.isSecureFocused || m.ctrl || m.alt || m.cmd {
                anyKeySinceShift = true
                tapAlone = false
                return true
            }
            if (s.hotRuMods == 0 && s.hotRuVk == code) || (s.hotEnMods == 0 && s.hotEnVk == code) {
                if lastTapDoneAt != 0 && (now - lastTapDoneAt) < 0.2 {
                    logLine("tap debounce: too soon after previous tap")
                } else {
                    tapVk = code
                    tapTarget = s.hotRuVk == code ? 0 : 1
                    tapDownAt = now
                    tapAlone = true
                }
            }
            shiftPairClean = true
            return true
        }

        if isShiftKey && !isPress {
            if s.devLog {
                logLine(String(format: "shift-up: code=0x%02X tapVk=%d alone=%d dt=%.3f", code, tapVk, tapAlone ? 1 : 0, now - tapDownAt))
            }
            _ = fireTapIfArmed(code: code, now: now, flags: flags)
            return true
        }

        if isCapsTapKey {
            if m.ctrl || m.alt || m.cmd { return true }
            if isPress {
                tapVk = code
                tapTarget = (s.hotRuMods == 0 && s.hotRuVk == code) ? 0 : 1
                tapDownAt = now
                tapAlone = true
                return false
            }
            _ = fireTapIfArmed(code: code, now: now, flags: flags)
            return false
        }

        // Option-тап «как в Caramba»
        if code == 0x3A || code == 0x3D {
            if isPress {
                anyKeySinceShift = true
                if code != tapVk { tapAlone = false }
                let mOpt = heldModsFromFlags(flags)
                if s.optionFlip && !mOpt.ctrl && !mOpt.cmd && !flags.contains(.maskShift) {
                    optTapVk = code
                    optTapDownAt = now
                } else {
                    optTapVk = 0
                    buf.clear()
                    prevSingle = nil
                    boundaryClean = false
                }
            } else {
                fireOptionTapIfArmed(code: code, now: now, flags: flags)
            }
            return true
        }

        if isPress {
            anyKeySinceShift = true
            if code != tapVk { tapAlone = false }
            if code == 0x3B || code == 0x3E || code == 0x37 || code == 0x36 {
                buf.clear()
                prevSingle = nil
                boundaryClean = false
            }
        }
        return true
    }

    private func fireTapIfArmed(code: Int, now: TimeInterval, flags: CGEventFlags) -> Bool {
        guard tapVk != 0, code == tapVk else { return true }
        tapVk = 0
        let m = heldModsFromFlags(flags)
        let dt = now - tapDownAt
        let minHold = max(0.015, Double(s.tapMinMs) / 1000.0)
        // На отпускании Shift бит maskShift обязан погаснуть (второй Shift не зажат),
        // а длительность чистого тапа — до 0.40 с (удержание дольше = раздумье перед заглавной).
        let otherShiftStillHeld = (code == KeyCodeMap.leftShift || code == KeyCodeMap.rightShift) && flags.contains(.maskShift)
        let alone = tapAlone && !otherShiftStillHeld && !m.ctrl && !m.alt && !m.cmd
            && dt >= minHold && dt < 0.40
        if !alone, s.devLog {
            logLine(String(format: "tap not fired: tapAlone=%d ctrl=%d alt=%d cmd=%d dt=%.3f", tapAlone ? 1 : 0, m.ctrl ? 1 : 0, m.alt ? 1 : 0, m.cmd ? 1 : 0, dt))
        }
        if alone {
            if PasswordGuard.isSecureFocused {
                logLine("tap skip: password field")
                return true
            }
            logLine("tap fired: lang=\(tapTarget)")
            lastTapDoneAt = now
            updateForeground()
            switchToLanguageOnTap(tapTarget)
        }
        return true
    }

    private func fireOptionTapIfArmed(code: Int, now: TimeInterval, flags: CGEventFlags) {
        guard optTapVk != 0, code == optTapVk else { return }
        optTapVk = 0
        let m = heldModsFromFlags(flags)
        guard !m.ctrl && !m.alt && !m.cmd && !flags.contains(.maskShift) else { return }
        let dt = now - optTapDownAt
        guard dt >= 0.012 && dt < 0.45 else { return }
        logLine("option-tap fired")
        carambaFlip()
    }

    private func heldModsFromFlags(_ f: CGEventFlags) -> (ctrl: Bool, alt: Bool, cmd: Bool) {
        (f.contains(.maskControl), f.contains(.maskAlternate), f.contains(.maskCommand))
    }

    private func matchHot(codeEvent: Int, _ event: CGEvent?, vkHot: Int, modsHot: Int) -> Bool {
        if vkHot == 0 || codeEvent != vkHot { return false }
        var ctrl = false, shift = false, alt = false, cmd = false
        if let e = event {
            let f = e.flags
            ctrl = f.contains(.maskControl)
            shift = f.contains(.maskShift)
            alt = f.contains(.maskAlternate)
            cmd = f.contains(.maskCommand)
        }
        if ((modsHot & HK.CTRL) != 0) != ctrl { return false }
        if ((modsHot & HK.SHIFT) != 0) != shift { return false }
        if ((modsHot & HK.ALT) != 0) != alt { return false }
        if ((modsHot & HK.CMD) != 0) != cmd { return false }
        return true
    }

    private func isUndoHotkey(_ code: Int, _ event: CGEvent) -> Bool {
        matchHot(codeEvent: code, event, vkHot: s.hotUndoVk, modsHot: s.hotUndoMods)
    }

    private func isFixWordHotkey(_ code: Int, _ event: CGEvent) -> Bool {
        matchHot(codeEvent: code, event, vkHot: s.hotFixWordVk, modsHot: s.hotFixWordMods)
    }

    // ------------------------------------------------------------------ обработка клавиш

    /// `now` — явное время события (поток тапа; SelfTest задаёт детерминированно).
    func onKeyDown(_ event: CGEvent, now: TimeInterval = Engine.ms()) -> Bool {
        let code = Int(event.getIntegerValueField(.keyboardEventKeycode))
        PasswordGuard.notifyActivity()

        optTapVk = 0
        shiftPairClean = false

        if !KeyCodeMap.isModifier(code) &&
            !matchHot(codeEvent: code, event, vkHot: s.hotFixSelVk, modsHot: s.hotFixSelMods) &&
            !isFixWordHotkey(code, event) {
            bumpInputSeq()
        }

        // F8 (kVK_F8 = 0x64) — метка состояния в журнале
        if code == 0x64 {
            markCount += 1
            updateForeground()
            if !s.devLog {
                fireInfo("Журнал отключён — включите «Режим разработчика»")
                return true
            }
            let curL = effectiveCurrentLayout()
            let mBuf = buf.count > 0 ? (curL.map { LayoutService.render($0, buf.snapshot()) } ?? "") : ""
            let mLast = lastWord.isEmpty ? "" : (curL.map { LayoutService.render($0, lastWord) } ?? "")
            var mRetro = "-"
            if let ps = prevSingle, let pl = LayoutService.getLayouts().first(where: { $0.id == prevSingleLayoutID }) {
                mRetro = "'" + LayoutService.render(pl, ps) + "'"
            }
            logLine("================ USER MARK #\(markCount) ================")
            logLine("mark: proc=\(fgProc) buf='\(mBuf)' lastWord='\(mLast)' (\(String(format: "%.1f", Engine.ms() - lastWordAt))s ago)" +
                " undo=\(undoPending ? "pending ('\(undoText)'\(undoTailBroken ? ", tail broken" : ""))" : "no") locked=\(manualSession.locked ? 1 : 0) typed=\(manualSession.hasTyped ? 1 : 0)" +
                " tainted=\(wordTainted ? 1 : 0) retroCand=\(mRetro)" +
                " inFlight=\(inFlightInjections) lastConvert=\(lastConvertInfo)")
            fireInfo("Метка #\(markCount) записана в лог")
            return true
        }

        let flags = currentFlags(event)
        let shift = flags.contains(.maskShift)
        let caps = flags.contains(.maskAlphaShift)
        let m = heldMods(event)

        if code == KeyCodeMap.backspace {
            lastBsAt = now
        }

        // §25.1 п.3: сначала простой >= 40 с, затем часы ввода (F8 отсечён выше)
        if !KeyCodeMap.isModifier(code) {
            manualSessionClockTick(now: now)
        }

        // Cmd+V / Cmd+A / Cmd+X / Cmd+T / Cmd+C / Cmd+W — команды меняют выделение/документ/вкладку: ломаем откат
        if m.cmd && (code == KeyCodeMap.ansiCode(ofLatin: "v") || code == KeyCodeMap.ansiCode(ofLatin: "a") ||
                     code == KeyCodeMap.ansiCode(ofLatin: "x") || code == KeyCodeMap.ansiCode(ofLatin: "t") ||
                     code == KeyCodeMap.ansiCode(ofLatin: "w")) {
            if code == KeyCodeMap.ansiCode(ofLatin: "v") { lastPasteAt = now }
            autoRejectEligible = false
            if undoPending { undoPending = false; undoTailBroken = true }
        }

        // global / manual hotkeys + tap keys — игнорируем key-autorepeat при удержании (P2-5)
        let isAutoRepeat = event.getIntegerValueField(.keyboardEventAutorepeat) != 0

        // v1.4.0 (§24.2): мгновенный Cmd+Z сразу после автозамены — полный откат движком
        // (текст + исходная раскладка + слово в rejected, Запрет №7), физический Cmd+Z глотаем.
        // Иначе Cmd+Z прозрачно уходит в приложение и ломает точку отката.
        if m.cmd && !shift && !m.alt && !m.ctrl && code == KeyCodeMap.ansiCode(ofLatin: "z") {
            if !isAutoRepeat && undoPending && undoFromAuto && autoRejectEligible && !undoTailBroken &&
                keysSinceUndoPoint == 0 && (now - undoAt) < 8.0 && undoBlockReason() == nil {
                logLine("auto-reject via Cmd+Z: full undo '\(undoText)'")
                undoLastConversionOnTap(fromCmdZ: true)
                return false
            }
            autoRejectEligible = false
            if undoPending { undoTailBroken = true }
        }

        anyKeySinceShift = true
        tapAlone = false

        // глобальный тумблер паузы
        if !isAutoRepeat && s.hotAutoToggleVk != 0 && matchHot(codeEvent: code, event, vkHot: s.hotAutoToggleVk, modsHot: s.hotAutoToggleMods) {
            toggleAuto()
            return false
        }

        // P2-1: убран 600 мс space-echo фильтр (собственная инжекция уже отфильтрована по PID источника),
        // чтобы не съедать намеренный второй пробел при SpaceDedupMs = 0
        if code != KeyCodeMap.space && code != 0x64 {
            lastSpaceTextTick = 0
        }

        if !KeyCodeMap.isModifier(code) && !isUndoHotkey(code, event) && !isFixWordHotkey(code, event)
            && !(undoPending && code == KeyCodeMap.backspace) {
            keysSinceUndoPoint += 1
        }

        updateForeground()

        // ---- ручные хоткеи (работают и вне авто-режима)
        if !isAutoRepeat && matchHot(codeEvent: code, event, vkHot: s.hotUndoVk, modsHot: s.hotUndoMods) {
            prevSingle = nil
            if let undoBlock = undoBlockReason() {
                logLine("hotkey: undo -> \(undoBlock), force flip")
                if !forceFlipLastWord() {
                    fireInfo(undoPending ? Engine.undoBlockMessage(undoBlock)
                                         : "Курсор не сразу после слова — выдели его и нажми Option")
                }
            } else {
                logLine("hotkey: undo")
                noFlipUntil = Engine.ms() + 5.0
                undoLastConversion()
            }
            return false
        }
        if !isAutoRepeat && matchHot(codeEvent: code, event, vkHot: s.hotFixWordVk, modsHot: s.hotFixWordMods) {
            logLine("hotkey: fix-last-word")
            prevSingle = nil
            doFixLastWord()
            return false
        }
        if !isAutoRepeat && matchHot(codeEvent: code, event, vkHot: s.hotFixSelVk, modsHot: s.hotFixSelMods) {
            logLine("hotkey: fix-selection")
            prevSingle = nil; boundaryClean = false
            beginFixSelection(fromFixWord: false)
            return false
        }
        if !isAutoRepeat && s.pastePlain && !isExcludedHere() && !PasswordGuard.isSecureFocused &&
            matchHot(codeEvent: code, event, vkHot: s.hotPasteVk, modsHot: s.hotPasteMods) {
            logLine("hotkey: paste-plain")
            prevSingle = nil; boundaryClean = false
            pastePlainAction()
            return false
        }
        if !isAutoRepeat && s.hotRuMods != 0 && s.hotRuVk != 0 && matchHot(codeEvent: code, event, vkHot: s.hotRuVk, modsHot: s.hotRuMods) {
            switchToLanguage(0)
            return false
        }
        if !isAutoRepeat && s.hotEnMods != 0 && s.hotEnVk != 0 && matchHot(codeEvent: code, event, vkHot: s.hotEnVk, modsHot: s.hotEnMods) {
            switchToLanguage(1)
            return false
        }
        if !isAutoRepeat && ((s.hotRuMods == 0 && s.hotRuVk != 0 && code == s.hotRuVk) ||
           (s.hotEnMods == 0 && s.hotEnVk != 0 && code == s.hotEnVk)) {
            if m.ctrl || m.alt || m.cmd { return true }
            tapVk = code
            tapTarget = (s.hotRuMods == 0 && code == s.hotRuVk) ? 0 : 1
            tapDownAt = now
            tapAlone = true
            return false
        }

        // В исключённых приложениях и полях пароля не вмешиваемся в ввод вовсе
        // (v1.4.1: но ведём фазу ManualSession и синхронно снимаем лок по голому Enter)
        if isExcludedHere() || secureFocusedNow {
            manualSessionKeyInExcludedOrSecure(code: code, shift: shift, cmdMods: m.ctrl || m.alt || m.cmd,
                                               backslashYo: LayoutService.usesBackslashForYo())
            buf.clear()
            wordTainted = false
            gapActive = false
            return true
        }

        let cmdMods = m.ctrl || m.alt || m.cmd
        let backslashYo = LayoutService.usesBackslashForYo()

        // ---- Буквы (включая знаки-двойники, '-' и 'ё' на 0x2A в стандартной раскладке Apple)
        if KeyCodeMap.isLetterKey(code, allowBackslashYo: backslashYo) {
            if cmdMods {
                buf.clear()
                lastWordSepKey = 0
                wordTainted = false
                prevSingle = nil
                boundaryClean = false
                autoRejectEligible = false
                if undoPending { undoTailBroken = true }
                return true
            }
            markManualSessionTyped()
            // '-' или Shift + '-' ('_'): если в начале буфера (-rf, --help) или snake_case -> токен не-слово
            if code == KeyCodeMap.minus {
                if buf.count == 0 || shift {
                    wordTainted = true
                }
            }
            autoRejectEligible = false
            lastLetterAt = now
            let effLayout = effectiveCurrentLayout()
            let rec = KeyRec(code, shift, caps)
            if buf.count == 0 {
                wordStartClean = boundaryClean && !wordTainted
                wordStartLayoutID = effLayout?.id
            }
            buf.push(rec)
            if buf.overflowed {
                wordTainted = true
                prevSingle = nil
            }
            if undoPending && !undoTailBroken {
                if undoTail.count < 16 { undoTail.append(rec) }
                else { undoTailBroken = true }
            }
            if shouldForwardViaInjector, let gl = effLayout, let ch = LayoutService.renderKey(gl, rec) {
                enqueueForwardedUnicode(ch)
                return false
            }
            return true
        }

        // ---- Голые цифры 0..9 + Numpad-цифры / операторы (P1-7):
        // НЕ конвертируем предшествующий кусок слова ('snow7', 'gpt4'), помечаем токен смешанным
        if KeyCodeMap.isDigitKey(code) && (!shift || KeyCodeMap.isKeypadDigitKey(code)) {
            if cmdMods {
                buf.clear()
                lastWordSepKey = 0
                prevSingle = nil
                boundaryClean = false
                autoRejectEligible = false
                if undoPending { undoTailBroken = true }
                return true
            }
            markManualSessionTyped()
            buf.clear()
            wordTainted = true
            autoRejectEligible = false
            lastWordSepKey = 0
            prevSingle = nil
            boundaryClean = false
            if undoPending && !undoTailBroken {
                if undoTail.count < 16 { undoTail.append(KeyRec(code, false, caps)) }
                else { undoTailBroken = true }
            }
            if shouldForwardViaInjector, let gl = effectiveCurrentLayout(),
               let ch = LayoutService.renderKey(gl, KeyRec(code, false, false)) {
                enqueueForwardedUnicode(ch)
                return false
            }
            return true
        }

        if KeyCodeMap.isKeypadOpKey(code) {
            buf.clear()
            wordTainted = true
            autoRejectEligible = false
            lastWordSepKey = 0
            prevSingle = nil
            boundaryClean = false
            if undoPending { undoTailBroken = true }
            return true
        }

        // ---- Backspace (Запрет №7: обычный BS и Opt+BS/Cmd+BS — редактирование, не отмена и не запись в learned.txt)
        if code == KeyCodeMap.backspace {
            if cmdMods {
                autoRejectEligible = false
                buf.clear()
                lastWordSepKey = 0
                prevSingle = nil
                boundaryClean = false
                if undoPending { undoPending = false; undoTailBroken = true }
                return true
            }
            markManualSessionTyped()
            if buf.count == 0 {
                lastWordSepKey = 0
                prevSingle = nil
                boundaryClean = false
            }
            buf.pop()
            if undoPending {
                if !undoTailBroken && !undoTail.isEmpty {
                    undoTail.removeLast()
                    autoRejectEligible = false
                } else {
                    undoTailBroken = true
                    autoRejectEligible = false
                }
            }
            if inFlightInjections > 0 {
                enqueueForwardedBackspace()
                return false
            }
            return true
        }

        // ---- Enter / KeypadEnter
        if code == KeyCodeMap.enter || code == KeyCodeMap.keypadEnter {
            let modified = cmdMods || shift
            var converted = false
            if shift && !cmdMods { markManualSessionTyped() }   // Shift+Enter — перенос строки, лок держится
            let word = buf.snapshot()
            if !word.isEmpty && !modified {
                lastWord = word
                lastWordAt = now
                lastWordApp = fgApp
            }
            lastWordSepKey = 0
            if !modified && code == KeyCodeMap.enter && s.fixOnEnter && !word.isEmpty {
                converted = tryConvertWord(word, resendKey: KeyCodeMap.enter, resendShift: false, manual: false)
            }
            // §25.1 п.5: голый Enter в Typing — строго ПОСЛЕ tryConvertWord (FixOnEnter не трогает
            // последнее слово сессии), решение — по AX-снимку поля через 80 мс
            if !shift && !cmdMods && manualSession.locked && manualSession.hasTyped {
                scheduleEnterUnlockCheck()
            }
            prevSingle = nil
            boundaryClean = true
            wordTainted = false
            undoTailBroken = true
            autoRejectEligible = false
            buf.clear()
            if converted { return false }
            if inFlightInjections > 0 && !cmdMods {
                enqueueForwardedEnter(shift: shift)
                return false
            }
            return true
        }

        // ---- Tab / Esc
        if code == KeyCodeMap.tab || code == KeyCodeMap.esc {
            buf.clear()
            lastWordSepKey = 0
            wordTainted = false
            prevSingle = nil
            boundaryClean = false
            autoRejectEligible = false
            if undoPending { undoTailBroken = true }
            if inFlightInjections > 0 && !cmdMods {
                if code == KeyCodeMap.tab {
                    enqueueForwardedTab(shift: shift)
                } else {
                    enqueueForwardedEsc()
                }
                return false
            }
            return true
        }

        // ---- Разделители конца слова (пробел, '=', '/', '\' если не ё, Shift+цифра)
        if KeyCodeMap.isSeparatorKey(code, shift: shift, allowBackslashYo: backslashYo) {
            let modified = cmdMods || shift
            var converted = false
            let bufWas = buf.count
            if !cmdMods { markManualSessionTyped() }

            // Дедуп двойных пробелов
            if code == KeyCodeMap.space && !cmdMods && !s.paused && s.spaceDedupMs > 0 &&
                buf.count == 0 && lastSpaceTextTick != 0 && (now - lastSpaceTextTick) < Double(s.spaceDedupMs) / 1000.0 {
                logLine("space: dedup swallowed")
                return false
            }

            // Префиксы команд/упоминаний/путей при пустом буфере ('/plan', '@nick', '#tag', '$var'):
            // помечают следующий за ними токен как не-слово до пробела/Enter
            let isSlashPrefix = (code == KeyCodeMap.slash && !shift && buf.count == 0)
            // Открывающая скобка/кавычка при пустом буфере ('(', '[', '"', '«'): граница слова остаётся
            // чистой — работают '(да)', '(не надо)' и ретро-флип '(а ты)' (v1.3.1)
            var isOpeningMark = false
            if !cmdMods && shift && buf.count == 0, let gl = effectiveCurrentLayout(),
               let ch = LayoutService.renderKey(gl, KeyRec(code, shift, false)) {
                isOpeningMark = ch == "(" || ch == "[" || ch == "\"" || ch == "«"
            }
            let isMentionOrTagPrefix = !isOpeningMark &&
                (shift && buf.count == 0 && (code == 0x13 /* @ */ || code == 0x14 /* # */ || code == 0x15 /* $ */))
            if isSlashPrefix || isMentionOrTagPrefix {
                wordTainted = true
            }

            if !cmdMods && s.autoConvertOnWordEnd && buf.count > 0 {
                let word = buf.snapshot()
                converted = tryConvertWord(word, resendKey: code, resendShift: shift, manual: false)
            }

            // Если голый '/' после слова НЕ сконвертировал его ('fix/branch', 'https://site/path'),
            // остаток пути до пробела тоже считаем путём/URL и не трогаем
            if !converted && code == KeyCodeMap.slash && !shift && !cmdMods {
                wordTainted = true
            }

            if buf.count > 0 && !cmdMods {
                lastWord = buf.snapshot()
                lastWordAt = now
                lastWordApp = fgApp
                lastWordSepKey = code
                lastWordSepShift = shift
            } else {
                lastWordSepKey = 0
            }

            if !cmdMods && !converted && undoPending && !undoTailBroken {
                if undoTail.count < 16 { undoTail.append(KeyRec(code, shift, caps)) }
                else { undoTailBroken = true }
            }

            if code == KeyCodeMap.space && !cmdMods && !converted {
                lastSpaceTextTick = now
            }
            if code == KeyCodeMap.space && !modified {
                let curL = effectiveCurrentLayout()
                let wordText = buf.count > 0 ? (curL.map { LayoutService.render($0, buf.snapshot()) } ?? "?") : "-"
                logLine("space: \(converted ? "flip+resend" : "pass") bufWas=\(bufWas) word='\(wordText)'")
            }

            let plainSpace = code == KeyCodeMap.space && !modified
            if plainSpace && !converted && buf.count == 1 && wordStartClean && !wordTainted {
                prevSingle = buf.snapshot()
                prevSingleLayoutID = effectiveCurrentLayout()?.id
                prevSingleApp = fgApp
            } else {
                prevSingle = nil
            }

            if !converted {
                autoRejectEligible = false
            }
            if cmdMods && undoPending {
                undoTailBroken = true
            }
            // Shift+Space (задержанный мизинец на Shift) — тоже чистая граница слова (v1.3.1)
            let shiftSpace = code == KeyCodeMap.space && shift && !cmdMods
            if plainSpace || shiftSpace {
                wordTainted = false
            }
            let keepCleanForOpening = isOpeningMark && bufWas == 0 && boundaryClean
            boundaryClean = plainSpace || shiftSpace || keepCleanForOpening
            buf.clear()

            if converted { return false }
            if !cmdMods && shouldForwardViaInjector, let gl = effectiveCurrentLayout(),
               let ch = LayoutService.renderKey(gl, KeyRec(code, shift, false)), !ch.isEmpty {
                enqueueForwardedUnicode(ch)
                return false
            }
            return true
        }

        // ---- Навигация, стрелки, F-клавиши
        if KeyCodeMap.isNavigationKey(code) {
            bumpInjectionEpoch()
            gapActive = false
            gapLayout = nil
            buf.clear()
            lastWordSepKey = 0
            wordTainted = false
            prevSingle = nil
            boundaryClean = false
            autoRejectEligible = false
            if undoPending { undoTailBroken = true }
            return true
        }

        return true
    }

    private func onKeyUp(_ event: CGEvent) -> Bool {
        let code = Int(event.getIntegerValueField(.keyboardEventKeycode))
        if tapVk != 0 && code == tapVk && code != KeyCodeMap.leftShift && code != KeyCodeMap.rightShift {
            _ = fireTapIfArmed(code: code, now: Engine.ms(), flags: event.flags)
            return false
        }
        return true
    }

    func onMouseDown(_ event: CGEvent, now: TimeInterval = Engine.ms()) {
        PasswordGuard.notifyActivity()
        // §24.4 п.4: клик по статус-кнопке/поповеру не ломает точку отката
        let loc = event.location
        stateLock.lock()
        let inOwnUi = _protectedUiRects.contains(where: { $0.contains(loc) })
        stateLock.unlock()
        bumpInputSeq()
        bumpInjectionEpoch()
        gapActive = false
        gapLayout = nil
        if buf.count > 0 { lastWord = buf.snapshot() }
        lastWordSepKey = 0
        lastWordApp = 0
        buf.clear()
        wordTainted = false
        tapAlone = false
        optTapVk = 0
        shiftPairClean = false
        prevSingle = nil
        lastSpaceTextTick = 0
        boundaryClean = true
        autoRejectEligible = false
        if inOwnUi { return }
        // §25.1 п.6: внешний клик снимает лок в `Typing` или после окна пред-ввода (5 с)
        if manualSession.shouldUnlockOnExternalTransition(at: now) {
            unlockManualSession("mouse click")
        }
        keysSinceUndoPoint += 1
        if undoPending { undoTailBroken = true }
    }

    // ------------------------------------------------------------------ потоки и AX-проверка экрана

    /// Выполняет `body` на потоке тапа. Перед телом дренирует отложенный сброс сессии
    /// (§24.4 п.4: `undoRecentFromUi`/`banRecentWordFromUi` читают уже актуальный `undoPending`).
    private func performOnTapThread(_ body: @escaping () -> Void) {
        let run: () -> Void = { [weak self] in
            self?.drainSessionReset()
            body()
        }
        if CFRunLoopGetCurrent() === tapRunLoop {
            run()
        } else if let rl = tapRunLoop {
            CFRunLoopPerformBlock(rl, CFRunLoopMode.commonModes.rawValue) { run() }
            CFRunLoopWakeUp(rl)
        } else {
            run()
        }
    }

    private enum AutoScreenVerdict { case proceed, alreadyTarget }

    /// Быстрая проверка экрана ПЕРЕД авто-инжекцией (вызывается на `injectorQueue`,
    /// ВНЕ `tapCallback`!). Не блокирует ввод пользователя.
    private func checkScreenBeforeAutoInject(expectedTail: String, targetText: String) -> AutoScreenVerdict {
        let gate = screenTailAtCaretOnMain(expectedTail, timeout: 0.06)
        if gate.available && !gate.matches && gate.actual.hasSuffix(targetText) {
            return .alreadyTarget
        }
        return .proceed
    }

    /// Строгая проверка хвоста у каретки для РУЧНЫХ действий (`Option`-тап / `Undo`),
    /// вызывается на `injectorQueue` вне `tapCallback`.
    private func verifyTailForManualAction(_ expectedTail: String) -> (available: Bool, matches: Bool, actual: String) {
        let g1 = screenTailWithOptionalTrimmedSpace(expectedTail, timeout: 0.08)
        if g1.matches || !g1.available { return g1 }
        usleep(35_000)
        return screenTailWithOptionalTrimmedSpace(expectedTail, timeout: 0.08)
    }

    private func screenTailWithOptionalTrimmedSpace(_ expectedTail: String, timeout: TimeInterval) -> (available: Bool, matches: Bool, actual: String) {
        let gate = screenTailAtCaretOnMain(expectedTail, timeout: timeout)
        if gate.matches || !gate.available { return gate }
        if expectedTail.hasSuffix(" ") {
            let trimmed = String(expectedTail.dropLast())
            let g2 = screenTailAtCaretOnMain(trimmed, timeout: timeout)
            if g2.matches { return (g2.available, true, g2.actual) }
        }
        return gate
    }

    private final class TailCheckBox {
        private let lock = NSLock()
        private var available = false
        private var matches = false
        private var actual = ""
        func set(available: Bool, matches: Bool, actual: String) {
            lock.lock()
            self.available = available
            self.matches = matches
            self.actual = actual
            lock.unlock()
        }
        func get() -> (available: Bool, matches: Bool, actual: String) {
            lock.lock()
            defer { lock.unlock() }
            return (available, matches, actual)
        }
    }

    private final class SelectedTextBox {
        private let lock = NSLock()
        private var value: String? = nil
        func set(_ v: String?) { lock.lock(); value = v; lock.unlock() }
        func get() -> String? { lock.lock(); defer { lock.unlock() }; return value }
    }

    /// Читает текст до каретки на `main`. Если каретка не читается (`caret == nil`) или
    /// активно выделение (`hasSelection == true` при ожидании каретки), НЕ подставляет
    /// конец всего документа, чтобы никогда не стереть середину чужого абзаца.
    private func screenTailAtCaretOnMain(_ expectedTail: String, timeout: TimeInterval = 0.08) -> (available: Bool, matches: Bool, actual: String) {
        let box = TailCheckBox()
        let read = {
            guard let focused = PasswordGuard.focusedTextAndCaret() else { return }
            let (text, caret, hasSelection) = focused
            if hasSelection {
                box.set(available: true, matches: false, actual: "<selection>")
                return
            }
            // Если каретка не отдана элементом — достоверно проверить точку вставки нельзя:
            // возвращаем available=false вместо ложного предположения «курсор в конце текста».
            guard let c = caret, c >= 0, c <= text.utf16.count else { return }
            let before = String(decoding: text.utf16.prefix(c), as: UTF16.self)
            let act = String(before.suffix(expectedTail.count + 4))
            box.set(available: true, matches: before.hasSuffix(expectedTail), actual: act)
        }
        if Thread.isMainThread {
            read()
        } else {
            let sem = DispatchSemaphore(value: 0)
            DispatchQueue.main.async {
                read()
                sem.signal()
            }
            _ = sem.wait(timeout: .now() + timeout)
        }
        return box.get()
    }

    private func selectedTextOnMain(timeout: TimeInterval = 0.08) -> String? {
        if Thread.isMainThread { return PasswordGuard.selectedText() }
        let box = SelectedTextBox()
        let sem = DispatchSemaphore(value: 0)
        DispatchQueue.main.async {
            box.set(PasswordGuard.selectedText())
            sem.signal()
        }
        _ = sem.wait(timeout: .now() + timeout)
        return box.get()
    }

    // ------------------------------------------------------------------ переключение раскладки

    public func switchToLanguage(_ lang: Int) {
        performOnTapThread { [weak self] in self?.switchToLanguageOnTap(lang) }
    }

    private func switchToLanguageOnTap(_ lang: Int) {
        updateForeground()
        prevSingle = nil
        guard let target = LayoutService.findLayoutByLang(lang) else {
            fireInfo(lang == 0 ? "Русская раскладка не найдена" : "Английская раскладка не найдена")
            return
        }
        switchLayoutOnMain(target, source: "switch-to-lang")
        verifySwitch(target: target)
        expectLayout(target)
        lockAutoSwitch()
        noFlipUntil = max(noFlipUntil, Engine.ms() + 0.45)
        armGap(for: target)
        fireInfo(lang == 0 ? "РУС" : "ENG")
    }

    public func switchToOtherLayout() {
        performOnTapThread { [weak self] in self?.switchToOtherLayoutOnTap() }
    }

    private func switchToOtherLayoutOnTap() {
        updateForeground()
        prevSingle = nil
        let layouts = LayoutService.getLayouts()
        guard let curID = effectiveCurrentLayout()?.id,
              let other = layouts.first(where: { $0.id != curID }) else { return }
        let probe = [KeyRec(KeyCodeMap.ansiCode(ofLatin: "a"), false, false)]
        let lang = LanguageTables.langOf(LayoutService.render(other, probe))
        let name = lang == 0 ? "РУС" : "ENG"
        switchLayoutOnMain(other, source: "switch-other")
        verifySwitch(target: other)
        expectLayout(other)
        lockAutoSwitch()
        noFlipUntil = max(noFlipUntil, Engine.ms() + 0.45)
        armGap(for: other)
        fireInfo("Раскладка: \(name)")
    }

    // ------------------------------------------------------------------ защита регистра / кода

    /// Есть ли переход `строчная -> ЗАГЛАВНАЯ` внутри слова (`JoeSnow`, `iPhone`, `macOS`, `OpenSwitcher`).
    /// Учитывает `shift != caps`. Быстрое зажатие Shift на первых двух буквах (`GHbdtn`)
    /// перехода `lower -> UPPER` НЕ имеет и продолжает конвертироваться нормально.
    public static func hasCamelCaseTransition(_ keys: [KeyRec]) -> Bool {
        guard keys.count >= 2 else { return false }
        // P2-3: инвертированный CapsLock ('gHBDTN' -> 'пРИВЕТ': Caps ON + Shift только на первой букве) —
        // это случайный сбой регистра, а не camelCase-идентификатор
        if keys[0].caps && keys[0].shift && keys.dropFirst().allSatisfy({ !$0.shift && $0.caps }) {
            return false
        }
        var prevUpper = keys[0].shift != keys[0].caps
        for i in 1..<keys.count {
            guard KeyCodeMap.letters[keys[i].code] != nil ||
                  KeyCodeMap.signLetterKeys[keys[i].code] != nil ||
                  keys[i].code == KeyCodeMap.backslash else {
                continue
            }
            let curUpper = keys[i].shift != keys[i].caps
            if !prevUpper && curUpper { return true }
            prevUpper = curUpper
        }
        return false
    }

    /// Защита camelCase/PascalCase с единственным URL-исключением в RU -> EN (v1.4.2 §5 шаг 9*, §26.1):
    /// хвостовой `Shift + semicolon` ('реезЖ' -> 'http:', 'реезыЖ' -> 'https:') при чистом префиксе
    /// пропускается в `evaluateWord`; остальной camelCase ('РеЕзЖ', 'тестЖ', 'key:val', 'JoeSnow') блокируется.
    public static func isBlockedByCamelCase(_ word: [KeyRec], curLang: Int, bestText: String, bestLang: Int) -> Bool {
        guard hasCamelCaseTransition(word) else { return false }
        if curLang == 0 && bestLang == 1,
           let last = word.last,
           last.code == KeyCodeMap.semicolon && last.shift && !last.caps {
            let lowBest = bestText.lowercased()
            if lowBest == "http:" || lowBest == "https:" {
                let prefix = Array(word.dropLast())
                if !hasCamelCaseTransition(prefix) { return false }
            }
        }
        return true
    }

    /// Аббревиатура `ALL_CAPS`, набранная с зажатым Shift (при выключенном CapsLock), 2..5 букв:
    /// `TV`, `PR`, `UI`, `API`, `SDK`, `VIP`, `SQL` — не трогаем автоконвертацией.
    public static func isAllCapsAcronym(_ keys: [KeyRec]) -> Bool {
        guard keys.count >= 2 && keys.count <= 5 else { return false }
        return keys.allSatisfy { $0.shift && !$0.caps && KeyCodeMap.letters[$0.code] != nil }
    }

    /// v1.4.0 (§24.1): закрытый белый список русских слов, которые реально набирают с зажатым
    /// Shift (ALL_CAPS). Только они пробивают ворота `isAllCapsAcronym` (вместо всего ядра RU:
    /// 'LTV' → «ДЕМ», 'KYB' → «ЛНИ» больше не конвертируются).
    public static let ruShiftCapsAllowed: Set<String> = [
        "что", "нет", "как", "кто", "где", "все", "всё", "так", "тут", "там", "уже", "еще", "ещё", "или", "пока", "давай", "срочно", "важно", "стоп", "хватит", "ладно", "точно", "можно", "нужно", "зачем", "почему", "когда", "куда", "привет"
    ]

    // ------------------------------------------------------------------ авто-конвертация слова

    private func tryConvertWord(_ word: [KeyRec], resendKey: Int, resendShift: Bool, manual: Bool) -> Bool {
        if s.paused { logLine("convert skip: paused"); return false }
        if word.count < 2 {
            let letter = word.count == 1 ? (effectiveCurrentLayout().map { " '\(LayoutService.render($0, word))'" } ?? "") : ""
            logLine("convert skip: too-short (\(word.count)\(letter))")
            return false
        }
        if !manual && PasswordGuard.isSecureFocused {
            logLine("convert skip: password field")
            return false
        }
        if !manual && wordTainted {
            logLine("convert skip: tainted token (code/digits/path)")
            return false
        }
        // §5 шаг 3: сессионный лок ManualSession — до updateForeground/isExcludedHere/getLayouts
        if !checkManualSessionGate(manual: manual, now: Engine.ms()) { return false }

        updateForeground()
        if isExcludedHere() { logLine("convert skip: excluded app"); return false }

        let layouts = LayoutService.getLayouts()
        if layouts.count < 2 { logLine("convert skip: one layout"); return false }
        let cands = LayoutService.renderAll(word, layouts)

        guard let curID = effectiveCurrentLayout()?.id,
              let cur = cands.first(where: { $0.layoutID == curID }),
              cur.lang >= 0 else {
            logLine("convert skip: cur unknown")
            return false
        }

        if !manual, let startID = wordStartLayoutID, startID != cur.layoutID {
            logLine("convert skip: раскладка сменилась посреди слова")
            return false
        }

        let typedLow = cur.text.lowercased()
        learnedLock.lock()
        let isRejectedWord = !manual && rejected.contains(typedLow)
        let acceptedWord = !manual && accepted.contains(typedLow)
        learnedLock.unlock()

        if isRejectedWord {
            logLine("convert skip: learned-rejected '\(cur.text)'")
            return false
        }

        guard let best = cands.filter({ $0.layoutID != curID && $0.lang >= 0 }).max(by: { $0.score < $1.score }) else {
            logLine("convert skip: no candidate")
            return false
        }

        // v1.4.2 (§5 шаг 9*, §26.1): защита camelCase/PascalCase после выбора best (с URL-исключением http:/https:)
        if !manual && Self.isBlockedByCamelCase(word, curLang: cur.lang, bestText: best.text, bestLang: best.lang) {
            logLine("convert skip: camelCase ('\(cur.text)')")
            return false
        }

        // v1.3.1: выученное слово (accepted.txt) НЕ пробивает кулдаун после ручного отката/смены
        if !manual && Engine.ms() < noFlipUntil {
            logLine("convert skip: cool-down")
            return false
        }

        // v1.3.1: все алгоритмические ворота — в чистой детерминированной Engine.evaluateWord
        // (одна функция для движка и тестов; паритет с Engine.EvaluateWord в Engine.cs)
        let decision = Engine.evaluateWord(word, curText: cur.text, curLang: cur.lang, curScore: cur.score,
                                           bestText: best.text, bestLang: best.lang, bestScore: best.score,
                                           resendKey: resendKey, resendShift: resendShift,
                                           wordStartClean: wordStartClean, manual: manual,
                                           acceptedWord: acceptedWord, minWordLen: s.minWordLen,
                                           sensitivity: s.sensitivity)
        for note in decision.notes { logLine(note) }
        if !decision.convert {
            logLine("convert skip: \(decision.reason)")
            return false
        }
        let bestText = decision.bestText
        let bestCore = LanguageTables.lettersOnly(bestText)

        if Engine.ms() - lastPasteAt < 0.35 {
            logLine("convert skip: paste settle window")
            return false
        }

        // Ретро-флип одиночной буквы перед словом ('f␣ns' -> «а ты»)
        var retroFrom: String? = nil, retroTo = ""
        if !manual && resendKey != 0, let ps = prevSingle, prevSingleApp == fgApp,
           prevSingleLayoutID == cur.layoutID,
           let curL = layouts.first(where: { $0.id == cur.layoutID }),
           let bestL = layouts.first(where: { $0.id == best.layoutID }) {
            let pCur = LayoutService.render(curL, ps)
            let pBest = LayoutService.render(bestL, ps)
            if Engine.retroFlipLetterOk(pCur, cur.lang, pBest, best.lang) {
                retroFrom = pCur
                retroTo = pBest
            }
        }
        prevSingle = nil
        let retroPrefix = retroFrom.map { $0 + " " } ?? ""
        let retroText = retroFrom != nil ? retroTo + " " : ""
        let retroLog = retroFrom != nil ? " (+retro '\(retroFrom!)' -> '\(retroTo)')" : ""

        let curLayoutObj = layouts.first(where: { $0.id == cur.layoutID })
        let bestLayoutObj = layouts.first(where: { $0.id == best.layoutID })
        let sepText = (resendKey != 0 && resendKey != KeyCodeMap.enter)
            ? TextConverter.renderKeyChar(keyCode: resendKey, shift: resendShift, layout: curLayoutObj) : ""
        let sentSep = Engine.sepInLayout(resendKey, resendShift, bestLayoutObj, sepText)

        let bsCount = word.count + retroPrefix.count
        let expectedTail = retroPrefix + cur.text
        logLine("convert OK: '\(cur.text)' -> '\(bestText)'\(retroLog) (resend=\(resendKey) bs=\(bsCount) app=\(fgProc))")
        lastConvertInfo = "'\(retroPrefix)\(cur.text)' -> '\(retroText)\(bestText)'"
        lastWord = word

        if resendKey == KeyCodeMap.space {
            lastSpaceTextTick = Engine.ms()
        }

        let sureFix = acceptedWord || WordDict.has(bestCore, best.lang)
        let targetSwitchLayout: LayoutService.LayoutData? = (resendKey != KeyCodeMap.enter || sureFix) ? bestLayoutObj : nil
        if let bl = targetSwitchLayout {
            expectLayout(bl)
            armGap(for: bl)
        }

        let injOk = accessibilityTrusted(prompt: false)
        undoPending = resendKey != KeyCodeMap.enter && injOk
        undoFromAuto = !manual
        autoRejectEligible = !manual && undoPending
        undoText = cur.text
        undoConvertedTail = retroText + bestText + sentSep
        undoLen = bestText.count + sentSep.count
        undoPrefix = retroPrefix
        undoPrefixLen = retroText.count
        undoSepText = sepText
        undoLayout = curLayoutObj
        undoApp = fgApp
        undoAt = Engine.ms()
        keysSinceUndoPoint = 0
        undoTail.removeAll()
        undoTailBroken = false
        if undoPending {
            setUndoAppPid(undoApp)
            scheduleFocusHashRefresh(pid: undoApp)
        }
        // §24.4 п.2: canUndo = undoPending (false для FixOnEnter и !injOk); wordToBan — без retroPrefix
        let lcCanUndo = undoPending
        let lcWordToBan = cur.text.lowercased()
        let lcWasAuto = !manual

        // Асинхронная инжекция на serial-очереди (0 мс блокировки потока тапа!)
        inFlightInjections += 1
        let finalTargetText = bestText
        let capturedEpoch = injectionEpoch
        injectorQueue.async { [weak self] in
            guard let self = self else { return }
            let cancelBecauseMoved = {
                self.logLine("convert cancel-inject: навигация/клик во время инжекции (epoch changed)")
                if resendKey == KeyCodeMap.enter {
                    TextConverter.sendEnter()
                } else if !sepText.isEmpty {
                    TextConverter.sendUnicode(sepText)
                }
                self.performOnTapThread { [weak self] in
                    guard let self = self else { return }
                    self.undoPending = false
                    self.autoRejectEligible = false
                    self.gapActive = false
                    self.gapLayout = nil
                    self.expectedLayoutID = nil
                    self.lastSpaceTextTick = 0
                    self.inFlightInjections = max(0, self.inFlightInjections - 1)
                }
            }
            if self.injectionEpoch != capturedEpoch {
                cancelBecauseMoved()
                return
            }
            let verdict = self.checkScreenBeforeAutoInject(expectedTail: expectedTail, targetText: finalTargetText)
            if self.injectionEpoch != capturedEpoch {
                // Пользователь успел кликнуть или сдвинуть курсор стрелкой пока шёл 60 мс AX-опрос —
                // безопасно отменяем инжекцию (не шлём Backspaces и не переключаем раскладку).
                cancelBecauseMoved()
                return
            }
            if verdict == .alreadyTarget {
                self.logLine("convert skip-inject: экран уже показывает '\(finalTargetText)' — досылаю только разделитель")
                self.performOnTapThread { [weak self] in
                    self?.undoPending = false
                    self?.autoRejectEligible = false
                }
                if resendKey == KeyCodeMap.enter { TextConverter.sendEnter() }
                else if !sentSep.isEmpty { TextConverter.sendUnicode(sentSep) }
            } else {
                TextConverter.sendBackspaces(bsCount)
                usleep(25_000) // 25 мс settle: редактор гарантированно коммитит все deleteBackward:
                TextConverter.sendUnicode(retroText + finalTargetText)
                if resendKey == KeyCodeMap.enter {
                    usleep(6_000)
                    TextConverter.sendEnter()
                } else if !sentSep.isEmpty {
                    TextConverter.sendUnicode(sentSep)
                }
                self.fireConverted(retroPrefix + cur.text, retroText + finalTargetText)
                // §24.4 п.2: только после прохождения экран-гейта и реальной инжекции
                self.setLastConversion(LastConversion(from: retroPrefix + cur.text, to: retroText + finalTargetText,
                                                      wordToBan: lcWordToBan, canUndo: lcCanUndo, wasAuto: lcWasAuto))
            }
            if let bl = targetSwitchLayout {
                self.switchLayoutOnMain(bl, source: "convert")
                self.verifySwitch(target: bl)
            }
            self.performOnTapThread { [weak self] in
                guard let self = self else { return }
                self.inFlightInjections = max(0, self.inFlightInjections - 1)
            }
        }

        // ВАЖНО: слепая авто-запись в accepted.txt по 15-секундному таймеру УДАЛЕНА —
        // без клавиши Break на Mac она навсегда цементировала любые случайные срабатывания.
        return true
    }

    // ------------------------------------------------------------------ v1.3.1: чистое ядро решения

    /// Решение по слову, принятое чистой функцией `evaluateWord` (без побочных эффектов).
    public struct WordDecision {
        /// Конвертировать ли слово.
        public var convert: Bool
        /// Причина отказа (для лога `convert skip: …`) или `CONVERT`.
        public var reason: String
        /// Итоговый текст цели (с учётом хвоста-двойника / многоточия).
        public var bestText: String
        /// Словарный сосед цели (умный режим), если цель несловарная.
        public var fuzzy: (neighbor: String, dist: Int)?
        /// Промежуточные пометки для лога (`dict-over-score`, `fuzzy-target`, …).
        public var notes: [String]
    }

    /// Хвосты английских сокращений с апострофом (`don't`, `it's`, `you're`, `we'll`).
    static let enContractionTails = ["'s", "'t", "'m", "'d", "'re", "'ve", "'ll"]

    /// Продуктивные окончания русских словоформ на «-ю» (`играю`, `знаю`, `делаю`, `стою`, `люблю`).
    static let ruYuEndings = ["аю", "яю", "ею", "ию", "ою", "ую", "ью", "лю", "рю", "ню"]

    /// Закрытый список реальных TLD и файловых расширений (v1.3.1, `KNOWN_EXTS`).
    /// Всё, что не в списке ('c.lf' = «сюда», 'k.lb' = «люди»), — НЕ домен и НЕ файл.
    static let knownExts: Set<String> = [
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
        "avi", "webm", "ttf", "otf", "woff", "woff2", "pem", "crt", "key", "pub", "cer", "p12", "pfx", "bak", "tmp",
    ]

    /// Правдоподобная английская «поверхность» набранного: чистые буквы, EN-сокращение с апострофом
    /// при чисто буквенной основе (`don't`, `it's`) или знаки `,.;'?` СТРОГО в хвосте (`here.`, `her,`).
    /// Знак-двойник в начале/середине (`,elm`, `to\``, `c.lf`) — это русский текст, не EN-слово.
    public static func isPlausibleEnSurface(_ curText: String, _ curCore: String) -> Bool {
        if curText == curCore { return true }
        let low = curText.lowercased()
        for tail in enContractionTails where low.hasSuffix(tail) {
            let stem = String(curText.dropLast(tail.count))
            if !stem.isEmpty && LanguageTables.lettersOnly(stem) == stem { return true }
        }
        if !curCore.isEmpty && curText.hasPrefix(curCore) {
            let rest = curText.dropFirst(curCore.count)
            if !rest.isEmpty && rest.allSatisfy({ ",.;'?".contains($0) }) { return true }
        }
        return false
    }

    /// Явная защита EN-сокращений (`don't`, `it's`, `can't`, `let's`, `I'm`, `I'd`): основа (`"i"` или словарь EN) или ядро — в словаре EN.
    static func isProtectedEnContraction(_ curText: String, _ curCore: String) -> Bool {
        let low = curText.lowercased()
        guard enContractionTails.contains(where: { low.hasSuffix($0) }),
              let ap = curText.lastIndex(of: "'") else { return false }
        let stem = String(curText[..<ap])
        guard !stem.isEmpty, LanguageTables.lettersOnly(stem) == stem else { return false }
        return WordDict.has(stem, 1) || stem.lowercased() == "i" || WordDict.has(curCore, 1)
    }

    static func hasProductiveRuYuEnding(_ core: String) -> Bool {
        let low = core.lowercased()
        return ruYuEndings.contains(where: { low.hasSuffix($0) })
    }

    /// Оканчивается ли текст на знак пунктуации `,.;:!?"'` (v1.4.2 §26.2).
    public static func hasTrailingPunct(_ text: String) -> Bool {
        guard let last = text.last else { return false }
        return ",.;:!?\"'".contains(last)
    }

    /// Физическая совместимость клавиши-разделителя с направлением и концом цели (v1.4.2 §26.2).
    public static func isPlausibleWordEnd(bestText: String, bestCore: String,
                                          curLang: Int, bestLang: Int,
                                          resendKey: Int, resendShift: Bool) -> Bool {
        if resendKey == 0 || resendKey == KeyCodeMap.space { return true }
        if !resendShift && (resendKey == KeyCodeMap.enter || resendKey == KeyCodeMap.keypadEnter) { return true }
        if resendShift && resendKey == 0x1D /* 0 = ')' */ { return true }
        if curLang == 0 && bestLang == 1 && !resendShift && resendKey == KeyCodeMap.slash {
            let low = bestText.lowercased()
            if low == "http:" || low == "https:" { return true }
        }
        if hasTrailingPunct(bestText) {
            // Допускается только закрывающая русская кавычка '"' (Shift+2) в EN -> RU
            if curLang == 1 && bestLang == 0 && resendShift && resendKey == 0x13 { return true }
            return false
        }
        if curLang == 0 && bestLang == 1 {
            if !resendShift && resendKey == KeyCodeMap.slash { return false }
            if resendShift {
                switch resendKey {
                case 0x13, 0x14, 0x15, 0x17, 0x16, 0x1A, 0x1C: // Shift + 2, 3, 4, 5, 6, 7, 8
                    return false
                default:
                    break
                }
            }
        }
        return true
    }

    /// Разрешённый разделитель после 2-буквенного слова (v1.4.2 §26.1):
    /// Space (при любом Shift), голый Enter/KeypadEnter, голый `/` (= русская `.`),
    /// Shift + `1, 2, 4, 5, 6, 7, 8, 0, /`, а также `, . ; '`.
    public static func twoLetterAllowedEnd(_ resendKey: Int, _ resendShift: Bool) -> Bool {
        if resendKey == 0 { return false }
        if resendKey == KeyCodeMap.space { return true }
        if !resendShift && (resendKey == KeyCodeMap.enter || resendKey == KeyCodeMap.keypadEnter) { return true }
        if !resendShift && resendKey == KeyCodeMap.slash { return true }
        if resendShift {
            switch resendKey {
            case 0x12, 0x13, 0x15, 0x17, 0x16, 0x1A, 0x1C, 0x1D, KeyCodeMap.slash:
                return true
            default:
                break
            }
        }
        return resendKey == KeyCodeMap.comma || resendKey == KeyCodeMap.period ||
            resendKey == KeyCodeMap.semicolon || resendKey == KeyCodeMap.quote
    }

    /// Хвост-двойник и многоточие (v1.3.1, общий для авто- и ручного флипа):
    /// - EN -> RU `..`/`...`: 'ghbdtn...' -> «привет...», если основа словарная/возможная;
    /// - EN -> RU одиночные `, ; '` (б/ж/э): знак, если основа с буквой НЕсловарная ('crkjybhjdfk,' -> «склонировал,»);
    /// - EN -> RU одиночная `.` (ю): буква «ю» остаётся только у словарных форм или продуктивных окончаний (-аю, -ую…);
    /// - RU -> EN хвост `бюжэ`: знак `,.;'`, если `altCore` в словаре EN, а основа — нет.
    public static func applyPunctTail(_ word: [KeyRec], curText: String, curLang: Int,
                                      bestText: String, bestLang: Int) -> String {
        if curLang == 1 && bestLang == 0 && curText.hasSuffix("..") {
            let dots = curText.hasSuffix("...") ? 3 : 2
            guard bestText.count > dots else { return bestText }
            let stem = String(bestText.dropLast(dots))
            let stemCore = LanguageTables.lettersOnly(stem)
            if WordDict.has(stemCore, 0) || (stemCore.count >= 3 && LanguageTables.possibleWord(stemCore, 0)) {
                return stem + String(repeating: ".", count: dots)
            }
            return bestText
        }
        guard let lastKey = word.last, word.count > 1, KeyCodeMap.isPunctTwinKey(lastKey.code),
              bestText.count > 1, let pc = KeyCodeMap.punctCharOfKey(lastKey.code) else { return bestText }
        let alt = String(bestText.dropLast()) + String(pc)
        let altCore = LanguageTables.lettersOnly(alt)
        let baseCore = LanguageTables.lettersOnly(bestText)
        if curLang == 1 && bestLang == 0 {
            let altDict = WordDict.has(altCore, 0), baseDict = WordDict.has(baseCore, 0)
            let altValid = altDict || (altCore.count >= 3 && LanguageTables.possibleWord(altCore, 0))
            let baseValid: Bool
            if pc == "." {
                baseValid = baseDict || (baseCore.count >= 3 && LanguageTables.possibleWord(baseCore, 0) &&
                                         hasProductiveRuYuEnding(baseCore))
            } else {
                // несловарные русские формы не оканчиваются на б/ж/э
                baseValid = baseDict
            }
            if altValid && (!baseValid || (altDict && !baseDict)) { return alt }
            return bestText
        }
        if curLang == 0 && bestLang == 1 {
            if WordDict.has(altCore, 1) && !WordDict.has(baseCore, 1) { return alt }
            return bestText
        }
        return bestText
    }

    /// Чистая детерминированная оценка слова (v1.3.1): все ворота детектора без побочных эффектов.
    /// Вызывается из `tryConvertWord`; кулдаун, лок, learned-списки и инжекция остаются снаружи.
    public static func evaluateWord(_ word: [KeyRec], curText: String, curLang: Int, curScore: Double,
                                    bestText inBestText: String, bestLang: Int, bestScore: Double,
                                    resendKey: Int, resendShift: Bool, wordStartClean: Bool,
                                    manual: Bool, acceptedWord: Bool, minWordLen: Int,
                                    sensitivity: Double) -> WordDecision {
        var d = WordDecision(convert: false, reason: "", bestText: inBestText, fuzzy: nil, notes: [])
        let gated = !manual && !acceptedWord

        // 1. Буквенное ядро набранного
        let curCore = LanguageTables.lettersOnly(curText)

        // 2. EN-сокращения с апострофом ('don't', 'it's', 'can't', 'let's', 'I'm', 'I'd')
        if gated && curLang == 1 && isProtectedEnContraction(curText, curCore) {
            d.reason = "en-contraction ('\(curText)')"
            return d
        }

        // 3. Ранний разбор хвоста-двойника и многоточия (v1.4.2 §26.1)
        if gated {
            d.bestText = applyPunctTail(word, curText: curText, curLang: curLang, bestText: inBestText, bestLang: bestLang)
        }
        let bestText = d.bestText
        let bestCore = LanguageTables.lettersOnly(bestText)

        // 4. Порог минимальной длины СТРОГО по буквенному ядру цели + закрытый белый список 2-буквенных слов
        if gated && bestCore.count < minWordLen {
            let endOk = hasTrailingPunct(bestText)
                ? isPlausibleWordEnd(bestText: bestText, bestCore: bestCore, curLang: curLang, bestLang: bestLang,
                                     resendKey: resendKey, resendShift: resendShift)
                : twoLetterAllowedEnd(resendKey, resendShift)
            if !(bestCore.count == 2 && curCore.count == 2 && wordStartClean && endOk &&
                 WordDict.isAllowedTwoLetterAuto(curText: curCore, bestCore: bestCore, curLang: curLang, bestLang: bestLang)) {
                d.reason = "below minWordLen ('\(curText)' -> '\(bestText)')"
                return d
            }
        }

        // 5. Физическая совместимость клавиши-разделителя (v1.4.2 §26.2)
        if gated && !isPlausibleWordEnd(bestText: bestText, bestCore: bestCore, curLang: curLang, bestLang: bestLang,
                                        resendKey: resendKey, resendShift: resendShift) {
            d.reason = "incompatible-sep ('\(curText)' -> '\(bestText)')"
            return d
        }

        // 6. РУ -> EN короткие слова строго по буквенному ядру цели
        if gated && curLang == 0 && bestLang == 1 && bestCore.count < 5 &&
            (bestCore.count < 3 || WordDict.has(curCore, 0)) {
            d.reason = "ru->en short ('\(curText)' -> '\(bestText)')"
            return d
        }

        // 7. РУ -> EN: защищаем ТОЛЬКО реальные слова словаря (Запрет №3: никакого possibleWord набранного)
        if gated && curLang == 0 && bestLang == 1 && WordDict.has(curCore, 0) {
            d.reason = "ru->en real ('\(curText)' -> '\(bestText)')"
            return d
        }

        // Поверхность набранного и членство в словарях (одни и те же флаги во всех воротах ниже)
        let curSurfaceOk: Bool
        if curLang == 1 {
            curSurfaceOk = isPlausibleEnSurface(curText, curCore)
        } else {
            curSurfaceOk = curText == curCore || (curText.hasPrefix(curCore) && curText.count == curCore.count + 1)
        }
        let curInCore = curSurfaceOk && WordDict.hasCore(curCore, curLang)
        let curInAnyDict = curSurfaceOk && WordDict.has(curCore, curLang)

        if gated {
            // Цель: словарь; несловарная «возможная» форма — ТОЛЬКО для русской цели (морфология).
            // Для английской цели — словарь или словарный сосед (иначе 'мышку' -> 'vsire').
            let targetValid = WordDict.has(bestCore, bestLang) ||
                (bestLang == 0 && bestCore.count >= 3 && LanguageTables.possibleWord(bestCore, 0))
            if !targetValid {
                if bestCore.count >= 4 && !curInAnyDict &&
                    !(curSurfaceOk && curCore.count >= 3 && LanguageTables.possibleWord(curCore, curLang)) {
                    d.fuzzy = WordDict.dictNeighbor(bestCore, bestLang, maxSubs: 2)
                }
                guard let fz = d.fuzzy else {
                    d.reason = "target-not-in-dict ('\(bestText)')"
                    return d
                }
                d.notes.append("convert: fuzzy-target ('\(bestText)' ≈ '\(fz.neighbor)' dist\(fz.dist))")
            }
        }

        if !manual && !targetShapeOk(bestText) {
            d.reason = "target-not-letters ('\(bestText)')"
            return d
        }

        let bestScoreEff = bestText == inBestText ? bestScore : LanguageTables.score(bestCore, bestLang)

        var pass = LanguageTables.shouldConvert(curText: curText, curLang: curLang, curScore: curScore,
                                                bestText: bestCore, bestLang: bestLang, bestScore: bestScoreEff,
                                                sensitivity: sensitivity)
        if !pass && acceptedWord && bestText == bestCore {
            pass = true
        }

        // P2-3 / v1.4.0 §24.1: аббревиатуры (TV, API, SQL, LTV, KYB) защищаем; русские слова в
        // ALL_CAPS без английских гласных ("aeiou", БЕЗ 'y': Y = Н, YTN -> НЕТ) разрешаем
        // к автоконвертации ТОЛЬКО по закрытому списку ruShiftCapsAllowed (XNJ -> ЧТО, YTN -> НЕТ)
        if !manual && curLang == 1 && isAllCapsAcronym(word) {
            let hasEnVowel = curCore.lowercased().contains(where: { "aeiou".contains($0) })
            let isRuCapsWord = word.count >= 3 && bestLang == 0 && !hasEnVowel &&
                d.fuzzy == nil && !curInAnyDict && ruShiftCapsAllowed.contains(bestCore.lowercased())
            if !isRuCapsWord {
                d.reason = "all-caps acronym ('\(curText)')"
                return d
            }
            d.notes.append("convert: ru all-caps word ('\(curText)' -> '\(bestText)')")
        }

        // v1.3.1: домены/файлы защищены и для выученных слов (accepted.txt не обходит эти ворота)
        if !manual && curLang == 1 && isDomainOrFileName(curText, bestCore: bestCore) {
            d.reason = "domain/filename ('\(curText)')"
            return d
        }

        // Защита EN-слов: ядро EN — всегда ('here.', 'her,', 'herb'); Huge EN — только если
        // цель НЕ из ядра RU ('cerf' -> «сука», ',elm' -> «будь» конвертируются)
        if gated && curLang == 1 && bestLang == 0 {
            if curInCore {
                d.reason = "en-word protected ('\(curText)' -> '\(bestText)')"
                return d
            }
            if curInAnyDict && !WordDict.hasCore(bestCore, 0) {
                d.reason = "en-word protected (huge) ('\(curText)' -> '\(bestText)')"
                return d
            }
        }

        if gated && curLang == 1 && curText.contains("-") {
            let parts = curText.split(separator: "-")
            if parts.count >= 2 && parts.allSatisfy({ WordDict.has(String($0), 1) }) {
                d.reason = "en compound word ('\(curText)')"
                return d
            }
        }

        // dict-over-score: цель из ядра словаря против набранного вне ядра
        if !pass && !acceptedWord && WordDict.hasCore(bestCore, bestLang) && !curInCore {
            pass = true
            d.notes.append("convert: dict-over-score ('\(curText)' -> '\(bestText)')")
        }

        // Huge dict-over-score (350k WordDataHuge / WordDataWritten): цель от 4 букв в словаре, набранное — ни в одном
        // словаре, у цели есть гласная и разумный скор по чистому ядру ('сфддифсл' -> 'callback')
        if !pass && !acceptedWord && bestCore.count >= 4 && WordDict.has(bestCore, bestLang) && !curInAnyDict &&
            LanguageTables.hasVowel(bestCore, bestLang) && bestScoreEff >= -0.75 && bestScoreEff >= curScore - 0.15 {
            pass = true
            d.notes.append("convert: huge dict-over-score ('\(curText)' -> '\(bestText)')")
        }

        // v1.4.2 (§5 шаг 14б, §26.3): twin-surface dict — 3+ буквенные русские слова со знаком-двойником
        // в начале/середине (';e.' -> «жую», ';he' -> «жру», 'h;e' -> «ржу», ',eh' -> «бур», '`hi' -> «ёрш»),
        // где латинский обрубок давал ложно высокий curScore; валидные EN-поверхности с хвостом сюда не попадают
        if !pass && !acceptedWord && curLang == 1 && bestLang == 0 &&
            !curSurfaceOk && bestText == bestCore && bestCore.count >= 3 &&
            WordDict.has(bestCore, 0) && LanguageTables.hasVowel(bestCore, 0) {
            pass = true
            d.notes.append("convert: twin-surface dict ('\(curText)' -> '\(bestText)')")
        }

        if !pass && !acceptedWord && curLang == 1 && bestLang == 0 &&
            curText.contains(where: { ",.;'".contains($0) }) &&
            bestText == bestCore &&
            LanguageTables.possibleWord(bestCore, 0) &&
            !curInAnyDict &&
            bestCore.count >= 5 {
            pass = true
            d.notes.append("convert: punct-twin signal ('\(curText)' -> '\(bestText)')")
        }

        if pass && !acceptedWord && !WordDict.has(bestCore, bestLang) {
            let need = ((d.fuzzy?.dist ?? 2) == 1 ? 1 : 2) * LanguageTables.baseMargin / max(0.3, sensitivity)
            if bestScoreEff - curScore < need {
                d.reason = "non-dict margin ('\(curText)' -> '\(bestText)')"
                return d
            }
        }

        if pass && !acceptedWord && curInAnyDict && !WordDict.has(bestCore, bestLang) {
            d.reason = "cur-in-dict, target-not ('\(curText)' -> '\(bestText)')"
            return d
        }
        if !pass {
            d.reason = "score ('\(curText)' -> '\(bestText)')"
            return d
        }
        d.convert = true
        d.reason = "CONVERT"
        return d
    }

    public static func targetShapeOk(_ t: String) -> Bool {
        let core = LanguageTables.lettersOnly(t)
        if core.isEmpty { return false }
        if t == core || (t.count == core.count + 1 && t.hasPrefix(core)) {
            return true
        }
        // Многоточие после слова: «привет..», «привет...» (v1.3.1)
        if t == core + ".." || t == core + "..." {
            return true
        }
        // Разрешаем дефисные слова: "какой-то", "из-за", "кто-нибудь" (P1-3)
        // Но не ведущие/хвостовые дефисы и не двойные дефисы
        let wordPart = (t.count > 0 && ",.;:!?\"'".contains(t.last!)) ? String(t.dropLast()) : t
        if wordPart.contains("-") && !wordPart.hasPrefix("-") && !wordPart.hasSuffix("-") && !wordPart.contains("--") {
            let parts = wordPart.split(separator: "-", omittingEmptySubsequences: false)
            if parts.count >= 2 && parts.allSatisfy({ !$0.isEmpty && LanguageTables.lettersOnly(String($0)) == String($0) }) {
                return true
            }
        }
        return false
    }

    /// Домен или имя файла: хвост после последней точки — из закрытого списка `knownExts`.
    /// Однобуквенные Си-расширения (`.c`, `.h`, `.m`) — файл ТОЛЬКО если `bestCore` не из ядра
    /// русского словаря ('main.c' — файл, 'gk.c' = «плюс» — слово).
    public static func isDomainOrFileName(_ text: String, bestCore: String = "") -> Bool {
        guard text.contains(".") else { return false }
        let parts = text.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count >= 2 else { return false }
        for (i, p) in parts.enumerated() {
            if p.isEmpty { return false }
            if i == parts.count - 1 {
                let ext = p.lowercased()
                if !knownExts.contains(ext) { return false }
                if ext.count == 1 && !bestCore.isEmpty && WordDict.hasCore(bestCore, 0) { return false }
            } else {
                if !p.allSatisfy({ ($0 >= "a" && $0 <= "z") || ($0 >= "A" && $0 <= "Z") || ($0 >= "0" && $0 <= "9") || $0 == "-" || $0 == "_" }) { return false }
            }
        }
        return true
    }

    // ------------------------------------------------------------------ v1.3.1: санитизация accepted.txt

    /// Клавиши слова, набранного в ru/en раскладке по статическим картам ЙЦУКЕН/QWERTY
    /// (Shift — у заглавных букв и Shift-знаков `:<>"{}~`). Пустой массив — символ вне карт.
    public static func keysOfText(_ text: String, fromRu: Bool) -> [KeyRec] {
        let upper = fromRu ? CharMaps.ruUpper : CharMaps.enUpper
        var keys: [KeyRec] = []
        for ch in text {
            let code = CharMaps.keyCode(ofChar: ch, fromRu: fromRu)
            if code < 0 { return [] }
            keys.append(KeyRec(code, upper.contains(ch), false))
        }
        return keys
    }

    /// Оставить ли запись `accepted.txt` (миграция defaultsV 13). Запись живёт, ТОЛЬКО если она:
    /// 2…24 чистых буквы одного языка; не словарное слово своего языка; цель проходит `targetShapeOk`;
    /// для RU-набора — `canLearnAccepted` (не `possibleWord` RU и цель из ядра EN); и штатный
    /// `evaluateWord` её НЕ конвертирует (иначе запись не нужна и лишь обходит ворота).
    /// `minWordLen`/`sensitivity` — фактические настройки пользователя (по умолчанию 3 и 1.0).
    public static func shouldKeepAcceptedEntry(_ raw: String, minWordLen: Int = 3,
                                               sensitivity: Double = 1.0) -> Bool {
        let w = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard w.count >= 2 && w.count <= 24, w == LanguageTables.lettersOnly(w) else { return false }
        let curLang = LanguageTables.langOf(w)
        guard curLang >= 0, !WordDict.has(w, curLang) else { return false }
        let bestLang = curLang == 1 ? 0 : 1
        let bestText = CharMaps.mapText(w, toRu: curLang == 1)
        guard targetShapeOk(bestText) else { return false }
        let bestCore = LanguageTables.lettersOnly(bestText)
        guard LanguageTables.langOf(bestCore) == bestLang else { return false }
        if curLang == 0 && (bestCore.count < 3 || LanguageTables.possibleWord(w, 0) || !WordDict.hasCore(bestCore, 1)) { return false }
        let keys = keysOfText(w, fromRu: curLang == 0)
        guard keys.count == w.count else { return false }
        let d = evaluateWord(keys, curText: w, curLang: curLang, curScore: LanguageTables.score(w, curLang),
                             bestText: bestText, bestLang: bestLang, bestScore: LanguageTables.score(bestCore, bestLang),
                             resendKey: KeyCodeMap.space, resendShift: false, wordStartClean: true,
                             manual: false, acceptedWord: false, minWordLen: minWordLen, sensitivity: sensitivity)
        return !d.convert
    }

    /// Чистая фильтрация строк `accepted.txt` (без диска): trim + lowercase, `shouldKeepAcceptedEntry`,
    /// дедупликация с сохранением порядка.
    public static func sanitizeAcceptedLines(_ lines: [String], minWordLen: Int = 3,
                                             sensitivity: Double = 1.0) -> [String] {
        var seen = Set<String>()
        var out: [String] = []
        for line in lines {
            let w = line.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if w.isEmpty || seen.contains(w) { continue }
            seen.insert(w)
            if shouldKeepAcceptedEntry(w, minWordLen: minWordLen, sensitivity: sensitivity) { out.append(w) }
        }
        return out
    }

    /// Однократная санитизация файла `accepted.txt` (миграция defaultsV 13). Файл переписывается
    /// атомарно и ТОЛЬКО при изменении; ошибки I/O гасятся. Возвращает число удалённых записей
    /// (nil — файла нет или чтение/запись не удались).
    @discardableResult
    public static func sanitizeAcceptedFile(atPath path: String? = nil, minWordLen: Int = 3,
                                            sensitivity: Double = 1.0) -> Int? {
        let p = path ?? (SettingsStore.dir + "/accepted.txt")
        guard FileManager.default.fileExists(atPath: p),
              let text = try? String(contentsOfFile: p, encoding: .utf8) else { return nil }
        let lines = text.components(separatedBy: .newlines)
        let original = lines.map { $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }.filter { !$0.isEmpty }
        let kept = sanitizeAcceptedLines(lines, minWordLen: minWordLen, sensitivity: sensitivity)
        if kept == original { return 0 }
        let content = kept.isEmpty ? "" : kept.joined(separator: "\n") + "\n"
        do {
            try content.write(toFile: p, atomically: true, encoding: .utf8)
        } catch {
            return nil
        }
        return original.count - kept.count
    }

    static func sepInLayout(_ code: Int, _ shift: Bool, _ layout: LayoutService.LayoutData?, _ typed: String) -> String {
        guard !typed.isEmpty, let l = layout, let t = LayoutService.renderKey(l, KeyRec(code, shift, false)),
              t.count == 1 else { return typed }
        return t
    }

    public static func retroFlipLetterOk(_ typed: String, _ typedLang: Int, _ target: String, _ targetLang: Int) -> Bool {
        return typed.count == 1 && target.count == 1 &&
            typedLang >= 0 && targetLang >= 0 && typedLang != targetLang &&
            LanguageTables.langOf(typed) == typedLang && LanguageTables.langOf(target) == targetLang &&
            !WordDict.hasSingleLetterWord(typed, typedLang) &&
            WordDict.hasSingleLetterWord(target, targetLang)
    }

    public func toggleAuto() {
        let next = s.clone()
        next.paused.toggle()
        if !next.paused {
            // §25.1 п.2: снятие паузы сбрасывает ManualSession строго на потоке тапа (ADR-005)
            performOnTapThread { [weak self] in self?.unlockManualSession("auto resumed") }
        }
        let paused = next.paused
        stateLock.lock()
        _s = next
        stateLock.unlock()
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            SettingsStore.save(next, dir: self.storageDir)
            self.apply(next)
            NotificationCenter.default.post(name: Notification.Name("os.paused"), object: nil)
            self.notifyStateChanged()
        }
        fireInfo(paused ? "Автоисправление выключено" : "Автоисправление включено")
    }

    // ------------------------------------------------------------------ откат (Undo) и ручной флип

    private func undoBlockReason(maxAge: TimeInterval = 15.0) -> String? {
        if !undoPending { return "nothing pending" }
        if undoTailBroken { return "tail broken" }
        updateForeground()
        if undoApp != fgApp { return "other window" }
        let age = Engine.ms() - undoAt
        if age < 0 || age > maxAge { return "stale" }
        return nil
    }

    private static func undoBlockMessage(_ reason: String) -> String {
        switch reason {
        case "tail broken": return "Слишком много набрано после"
        case "other window": return "Уже в другом окне"
        case "stale": return "Слишком поздно"
        default: return "Нечего отменять"
        }
    }

    public func undoLastConversion() {
        performOnTapThread { [weak self] in self?.undoLastConversionOnTap() }
    }

    /// Откат последней замены (Break / хоткей / Option-тап / Cmd+Z / UI поповера).
    /// - `fromCmdZ`: при несовпадении AX-хвоста не показываем отказ и не теряем нажатие —
    ///   пробрасываем синтетический Cmd+Z в приложение (§24.2).
    /// - `skipLearn`: не писать слово в `learned.txt` («Возвращено: …»).
    /// - `maxAge`: окно жизни точки отката (UI — 30 с).
    /// - `fromUi` / `silentOnBlock`: текст ошибки для поповера / тихий отказ.
    private func undoLastConversionOnTap(fromCmdZ: Bool = false, skipLearn: Bool = false, maxAge: TimeInterval = 15.0,
                                         fromUi: Bool = false, silentOnBlock: Bool = false) {
        if let block = undoBlockReason(maxAge: maxAge) {
            logLine("undo skip: \(block)")
            if !silentOnBlock {
                fireInfo(fromUi ? "Нельзя вернуть: текст или окно изменились" : Engine.undoBlockMessage(block))
            }
            return
        }

        let bs = undoPrefixLen + undoLen + undoTail.count
        let tailText = undoTail.isEmpty ? "" : (undoLayout.map { LayoutService.render($0, undoTail) } ?? "")
        let restore = undoPrefix + undoText + undoSepText + tailText
        let expectedScreenTail = undoConvertedTail + tailText
        let ul = undoLayout
        let learned = undoText
        let wasAuto = undoFromAuto
        let learn = wasAuto && !skipLearn

        prevSingle = nil
        undoPending = false
        autoRejectEligible = false
        if fromCmdZ { noFlipUntil = Engine.ms() + 5.0 }

        inFlightInjections += 1
        let capturedEpoch = injectionEpoch
        injectorQueue.async { [weak self] in
            guard let self = self else { return }
            let finishInFlight = {
                self.performOnTapThread { [weak self] in
                    guard let self = self else { return }
                    self.inFlightInjections = max(0, self.inFlightInjections - 1)
                }
            }
            if self.injectionEpoch != capturedEpoch {
                self.logLine("undo cancel-inject: навигация/клик до начала инжекции")
                finishInFlight()
                return
            }
            // P0-7: AX-гейт перед откатом — не стирать чужой текст при рассинхроне каретки
            if !expectedScreenTail.isEmpty {
                let gate = self.verifyTailForManualAction(expectedScreenTail)
                if self.injectionEpoch != capturedEpoch {
                    self.logLine("undo cancel-inject: навигация/клик во время AX-проверки")
                    finishInFlight()
                    return
                }
                if gate.available && !gate.matches {
                    self.logLine("undo REFUSED: у каретки '\(gate.actual)' вместо '\(expectedScreenTail)'")
                    if fromCmdZ {
                        // §24.2: нажатие юзера не теряем — отдаём приложению его собственный Undo
                        // (синтетика с selfMagic проходит сквозь тап). Запрет №7: явный Cmd+Z → rejected.
                        TextConverter.sendCombo(keyCode: KeyCodeMap.ansiCode(ofLatin: "z"), mods: HK.CMD)
                        if learn {
                            self.rememberRejected(learned)
                            self.removeAccepted(learned)
                            self.markLastConversion(undone: false, addedToStopList: true)
                            self.fireInfo("Отменено: \(learned) · больше не исправлять")
                        }
                    } else if !silentOnBlock {
                        self.fireInfo(fromUi ? "Нельзя вернуть: текст или окно изменились"
                                             : "У курсора другой текст — отмена пропущена")
                    }
                    finishInFlight()
                    return
                }
            }
            TextConverter.sendBackspaces(bs)
            usleep(25_000)
            TextConverter.sendUnicode(restore)
            if let targetL = ul {
                self.switchLayoutOnMain(targetL, source: "undo")
                self.verifySwitch(target: targetL)
            }
            if learn {
                self.rememberRejected(learned)
                self.removeAccepted(learned)
            }
            // §24.4 п.3: undone/addedToStopList — строго после прохождения AX-гейта
            self.markLastConversion(undone: true, addedToStopList: learn)
            self.fireInfo(learn ? "Отменено: \(restore) · больше не исправлять" : "Возвращено: \(restore)")
            self.performOnTapThread { [weak self] in
                guard let self = self else { return }
                let now = Engine.ms()
                self.noFlipUntil = now + 5.0
                self.lastWordAt = now
                if restore.hasSuffix(" ") { self.lastSpaceTextTick = now }
                if let targetL = ul {
                    self.expectLayout(targetL)
                    self.armGap(for: targetL)
                    self.lockAutoSwitch(now: now)
                }
                self.inFlightInjections = max(0, self.inFlightInjections - 1)
            }
        }
    }

    public func forgetAllWords() {
        learnedLock.lock()
        rejected.removeAll()
        accepted.removeAll()
        learnedLock.unlock()
        ioQueue.async {
            try? FileManager.default.createDirectory(atPath: self.storageDir, withIntermediateDirectories: true)
            FileManager.default.createFile(atPath: self.learnedPath, contents: nil)
            FileManager.default.createFile(atPath: self.acceptedPath, contents: nil)
        }
        fireInfo("Память слов очищена")
    }

    public func doFixLastWord() {
        performOnTapThread { [weak self] in self?.doFixLastWordOnTap() }
    }

    private func doFixLastWordOnTap() {
        updateForeground()
        if buf.count >= 1 {
            _ = forceConvertWord(buf.snapshot(), trailSepKey: 0, skipRejected: true, skipLearn: false)
            buf.clear()
            return
        }
        if !lastWord.isEmpty && lastWordSepKey != 0 && lastWordApp == fgApp &&
            (Engine.ms() - lastWordAt) < 10 && lastBsAt <= lastWordAt {
            _ = forceConvertWord(lastWord, trailSepKey: lastWordSepKey, trailSepShift: lastWordSepShift,
                                 skipRejected: true, skipLearn: false)
            return
        }
        logLine("fix-last-word: select-left path")
        TextConverter.sendCombo(keyCode: 0x7B /* Left */, mods: HK.ALT | HK.SHIFT)
        beginFixSelection(fromFixWord: true)
    }

    @discardableResult
    public func forceFlipLastWord() -> Bool {
        updateForeground()
        if buf.count >= 1 {
            logLine("force-flip: current buffer (\(buf.count) keys)")
            let ok = forceConvertWord(buf.snapshot(), trailSepKey: 0, skipRejected: true, skipLearn: false)
            buf.clear()
            return ok
        }
        if buf.count == 0 && !lastWord.isEmpty && lastWordSepKey != 0 &&
            lastWordApp == fgApp && (Engine.ms() - lastWordAt) < 10 && lastBsAt <= lastWordAt {
            logLine("force-flip: exact path (last word, sep=0x\(String(lastWordSepKey, radix: 16)))")
            return forceConvertWord(lastWord, trailSepKey: lastWordSepKey, trailSepShift: lastWordSepShift,
                                    skipRejected: true, skipLearn: false)
        }
        logLine("force-flip skip: no fresh word at caret")
        return false
    }

    /// Ручной переворот слова через единую очередь `injectorQueue` (БЕЗ затирания
    /// `NSPasteboard`, работает при скриншотах в буфере обмена и не оставляет
    /// открытых выделений под пальцами).
    private func forceConvertWord(_ word: [KeyRec], trailSepKey: Int, trailSepShift: Bool = false,
                                  skipRejected: Bool = false, skipLearn: Bool = false) -> Bool {
        updateForeground()
        if isExcludedHere() || PasswordGuard.isSecureFocused {
            logLine("force-flip skip: excluded/password")
            return false
        }
        let layouts = LayoutService.getLayouts()
        if layouts.count < 2 { logLine("force-flip skip: one layout"); return false }
        let cands = LayoutService.renderAll(word, layouts)

        guard let curID = effectiveCurrentLayout()?.id,
              let cur = cands.first(where: { $0.layoutID == curID }), cur.lang >= 0 else {
            logLine("force-flip skip: cur unknown")
            return false
        }
        guard let best = cands.filter({ $0.layoutID != curID && $0.lang >= 0 }).max(by: { $0.score < $1.score }),
              best.text != cur.text else {
            logLine("force-flip skip: no other reading")
            return false
        }

        if Engine.ms() - lastPasteAt < 0.35 {
            logLine("force-flip REFUSED: paste settle window")
            fireInfo("Только что была вставка — повтори через долю секунды")
            return false
        }

        let curLayoutObj = layouts.first(where: { $0.id == cur.layoutID })
        let bestLayoutObj = layouts.first(where: { $0.id == best.layoutID })
        // P2-5: правило хвостового знака-двойника и многоточия и в ручном флипе
        // ('ghbdtn,' -> 'привет,', 'ghbdtn...' -> 'привет...'; общий Engine.applyPunctTail, v1.3.1)
        let targetText = Engine.applyPunctTail(word, curText: cur.text, curLang: cur.lang,
                                               bestText: best.text, bestLang: best.lang)
        let trailLen = trailSepKey != 0 ? 1 : 0
        let trailTyped = trailSepKey != 0 ? TextConverter.renderKeyChar(keyCode: trailSepKey, shift: trailSepShift, layout: curLayoutObj) : ""
        let trailSent = Engine.sepInLayout(trailSepKey, trailSepShift, bestLayoutObj, trailTyped)
        let expectedTail = cur.text + trailTyped
        let bsCount = word.count + trailLen

        logLine("force-flip: '\(cur.text)' -> '\(targetText)' (bs=\(bsCount) app=\(fgProc))")
        lastConvertInfo = "force '\(cur.text)' -> '\(targetText)'"

        let fromText = cur.text
        let toText = targetText
        let fromLang = cur.lang
        let toCore = LanguageTables.lettersOnly(targetText)
        let switchTarget: LayoutService.LayoutData? = (word.count > 1) ? bestLayoutObj : nil

        if let bl = switchTarget {
            expectLayout(bl)
            armGap(for: bl)
        }
        if trailSepKey == KeyCodeMap.space {
            lastSpaceTextTick = Engine.ms()
        }

        // P1-7: инициализируем состояние отката и lastWord СИНХРОННО на потоке тапа (до injectorQueue),
        // чтобы быстрый ввод следующих клавиш не затирался асинхронно по завершении очереди;
        // если AX-гейт откажет, undoPending откатывается назад.
        let prevLastWord = lastWord
        let prevLastWordAt = lastWordAt
        let prevLastWordApp = lastWordApp
        let prevLastWordSepKey = lastWordSepKey
        let prevLastWordSepShift = lastWordSepShift

        undoPending = true
        undoFromAuto = false
        autoRejectEligible = false
        undoText = fromText
        undoConvertedTail = toText + trailSent
        undoLen = toText.count + trailSent.count
        undoPrefix = ""
        undoPrefixLen = 0
        prevSingle = nil
        undoSepText = trailTyped
        undoLayout = curLayoutObj
        undoApp = fgApp
        undoAt = Engine.ms()
        keysSinceUndoPoint = 0
        undoTail.removeAll()
        undoTailBroken = false
        setUndoAppPid(undoApp)
        scheduleFocusHashRefresh(pid: undoApp)

        lastWord = word
        lastWordAt = undoAt
        lastWordApp = fgApp
        lastWordSepKey = trailSepKey
        lastWordSepShift = trailSepShift

        inFlightInjections += 1
        let capturedEpoch = injectionEpoch
        injectorQueue.async { [weak self] in
            guard let self = self else { return }
            let rollbackTapState = {
                self.performOnTapThread { [weak self] in
                    guard let self = self else { return }
                    self.undoPending = false
                    self.undoTailBroken = true
                    self.gapActive = false
                    self.gapLayout = nil
                    self.expectedLayoutID = nil
                    self.lastSpaceTextTick = 0
                    self.lastWord = prevLastWord
                    self.lastWordAt = prevLastWordAt
                    self.lastWordApp = prevLastWordApp
                    self.lastWordSepKey = prevLastWordSepKey
                    self.lastWordSepShift = prevLastWordSepShift
                    self.inFlightInjections = max(0, self.inFlightInjections - 1)
                }
            }
            if self.injectionEpoch != capturedEpoch {
                self.logLine("force-flip cancel-inject: навигация/клик до начала инжекции")
                rollbackTapState()
                return
            }
            let gate = self.verifyTailForManualAction(expectedTail)
            if self.injectionEpoch != capturedEpoch {
                self.logLine("force-flip cancel-inject: навигация/клик во время AX-проверки")
                rollbackTapState()
                return
            }
            if gate.available && !gate.matches {
                self.logLine("force-flip REFUSED: у каретки '\(gate.actual)' вместо '\(expectedTail)'")
                self.fireInfo("У курсора другое слово — выдели его и нажми Option")
                rollbackTapState()
                return
            }

            TextConverter.sendBackspaces(bsCount)
            usleep(25_000)
            TextConverter.sendUnicode(toText + trailSent)

            if let bl = switchTarget {
                self.switchLayoutOnMain(bl, source: "force-flip")
                self.verifySwitch(target: bl)
            }
            self.fireConverted(fromText, toText)
            self.setLastConversion(LastConversion(from: fromText, to: toText, wordToBan: fromText.lowercased(),
                                                  canUndo: true, wasAuto: false))

            self.performOnTapThread { [weak self] in
                guard let self = self else { return }
                self.inFlightInjections = max(0, self.inFlightInjections - 1)
                let low = fromText.lowercased()
                if self.isRejected(low) && !skipLearn {
                    self.removeRejected(low)
                }
                // P2-5 / v1.4.2 (§26.1): защита RU->EN в rememberAccepted — минимум 3 буквы цели,
                // не запоминаем возможное русское слово и мусорные EN-цели ('тщб' -> 'no,' отсекается)
                let canLearnAccepted = (fromLang == 1) ||
                    (toCore.count >= 3 && !LanguageTables.possibleWord(fromText, 0) && WordDict.hasCore(toCore, 1))
                if !skipLearn && canLearnAccepted && fromText.count >= 3 && fromText == LanguageTables.lettersOnly(fromText) &&
                    !WordDict.has(fromText, fromLang) {
                    self.rememberAccepted(low)
                }
            }
        }
        return true
    }

    /// Option-тап («как в Caramba»):
    /// P1-7: проверяет `isExcludedHere() / PasswordGuard.isSecureFocused` ПЕРВЫМ делом и не блокирует `tapCallback`
    /// синхронным ожиданием AX-выделения на main-очереди.
    private func carambaFlip() {
        updateForeground()
        if isExcludedHere() || PasswordGuard.isSecureFocused {
            logLine("caramba-flip skip: excluded/password")
            return
        }
        if undoPending && undoFromAuto && keysSinceUndoPoint == 0 && undoBlockReason() == nil {
            logLine("caramba-flip: undo recent auto-convert ('\(undoText)')")
            undoLastConversionOnTap()
            return
        }
        if buf.count >= 1 {
            logLine("caramba-flip: live buffer (\(buf.count) keys)")
            _ = forceConvertWord(buf.snapshot(), trailSepKey: 0, skipRejected: true, skipLearn: true)
            buf.clear()
            return
        }
        let seqAtTap = currentInputSeq
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            guard self.currentInputSeq == seqAtTap else { return }
            if let sel = PasswordGuard.selectedText(), !sel.isEmpty, sel.count <= 500 {
                self.logLine("caramba-flip: user selection (\(sel.count) chars)")
                self.beginFixSelection(fromFixWord: false)
                return
            }
            self.performOnTapThread { [weak self] in
                guard let self = self else { return }
                guard self.currentInputSeq == seqAtTap else { return }
                self.updateForeground()
                if self.isExcludedHere() || PasswordGuard.isSecureFocused { return }
                if !self.lastWord.isEmpty && self.lastWordSepKey != 0 &&
                    self.lastWordApp == self.fgApp && (Engine.ms() - self.lastWordAt) < 10 && self.lastBsAt <= self.lastWordAt {
                    self.logLine("caramba-flip: exact path (last word, sep=0x\(String(self.lastWordSepKey, radix: 16)))")
                    _ = self.forceConvertWord(self.lastWord, trailSepKey: self.lastWordSepKey, trailSepShift: self.lastWordSepShift,
                                              skipRejected: true, skipLearn: true)
                    return
                }
                if !self.lastWord.isEmpty && self.lastWordSepKey == 0 && self.keysSinceUndoPoint == 0 &&
                    self.lastWordApp == self.fgApp && (Engine.ms() - self.lastWordAt) < 10 && self.lastBsAt <= self.lastWordAt {
                    self.logLine("caramba-flip: last word without sep")
                    _ = self.forceConvertWord(self.lastWord, trailSepKey: 0, skipRejected: true, skipLearn: true)
                    return
                }
                // §24.3: в браузерах/Electron AX-выделение бывает пустым при живом выделении —
                // сначала чистый Cmd+C (4 тика), и лишь без выделения — Option+Shift+Left
                self.logLine("caramba-flip: cmd+c probe, then select-left fallback")
                self.beginFixSelection(fromFixWord: false, fallbackSelectLeft: true)
            }
        }
    }

    private func pastePlainAction() {
        let app = fgApp
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            let pb = NSPasteboard.general
            let tiffData = pb.data(forType: .tiff)
            let pngData = pb.data(forType: .png)
            let text = TextConverter.getClipboardTextOnMain()
            if (text == nil || text?.isEmpty == true) && (tiffData != nil || pngData != nil) {
                // P2-2: в буфере только картинка (скриншот) — вставляем без перезаписи буфера
                TextConverter.targetPid = app
                self.lastPasteAt = Engine.ms()
                TextConverter.sendCombo(keyCode: KeyCodeMap.ansiCode(ofLatin: "v"), mods: HK.CMD)
                self.logLine("paste-plain: image-only paste preserved")
                return
            }
            guard let cleanText = text, !cleanText.isEmpty else {
                self.logLine("paste-plain skip: no text in clipboard")
                self.fireInfo("В буфере обмена нет текста")
                return
            }
            pb.clearContents()
            pb.setString(cleanText, forType: .string)
            // Сохраняем растровую картинку, если она шла в паре с богатым текстом
            if let tiff = tiffData { pb.setData(tiff, forType: .tiff) }
            if let png = pngData { pb.setData(png, forType: .png) }
            TextConverter.targetPid = app
            self.lastPasteAt = Engine.ms()
            TextConverter.sendCombo(keyCode: KeyCodeMap.ansiCode(ofLatin: "v"), mods: HK.CMD)
            self.logLine("paste-plain: sent Cmd+V (\(cleanText.count) chars)")
        }
    }

    // ------------------------------------------------------------------ конвертация выделенного (строго на main!)

    private var selTimer: Timer?
    private var selApp: pid_t = 0
    private var selTries = 0
    private var selPhase = 0
    private var selFromFixWord = false
    private var selRetried = false
    private var selSnapshot: PasteboardSnapshot?
    private var selBaseSeq = 0
    private var selStartInputSeq: UInt64 = 0
    /// §24.3: режим «сначала чистый Cmd+C, затем Option+Shift+Left» (Option-тап без AX-выделения).
    private var selFallbackSelectLeft = false
    private var pendingRestoreSnapshot: PasteboardSnapshot?
    private var pendingRestorePasteSeq = 0

    public func beginFixSelection(fromFixWord: Bool, fallbackSelectLeft: Bool = false) {
        updateForeground()
        let app = fgApp
        let startInputSeq = currentInputSeq
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.selApp = app
            self.selFromFixWord = fromFixWord
            self.selFallbackSelectLeft = fallbackSelectLeft
            self.selRetried = false
            self.selStartInputSeq = startInputSeq
            let snap: PasteboardSnapshot
            if let pending = self.pendingRestoreSnapshot,
               TextConverter.clipboardChangeCountOnMain() == self.pendingRestorePasteSeq {
                snap = pending
                self.pendingRestoreSnapshot = nil
            } else {
                snap = TextConverter.savePasteboardOnMain()
            }
            self.selSnapshot = snap
            self.selBaseSeq = snap.changeCount
            self.selPhase = 0
            self.selTries = 0
            self.restartSelTimerOnMain()
            self.logLine("sel: started (savedItems=\(snap.items.count))")
        }
    }

    private func restartSelTimerOnMain() {
        dispatchPrecondition(condition: .onQueue(.main))
        selTimer?.invalidate()
        let t = Timer(timeInterval: 0.05, repeats: true) { [weak self] _ in
            self?.selPollTickOnMain()
        }
        RunLoop.main.add(t, forMode: .common)
        selTimer = t
    }

    private func deselectIfOursOnMain() {
        guard selFromFixWord else { return }
        if let s = PasswordGuard.selectedText(), s.isEmpty { return }
        TextConverter.sendCombo(keyCode: 0x7C /* Right */, mods: 0)
    }

    private func selPollTickOnMain() {
        dispatchPrecondition(condition: .onQueue(.main))
        if selPhase == 0 {
            let f = CGEventSource.flagsState(.hidSystemState)
            let held = f.contains(.maskShift) || f.contains(.maskControl) || f.contains(.maskAlternate) || f.contains(.maskCommand)
            selTries += 1
            if held && selTries < 10 { return }
            selPhase = 1
            selTries = 0
            TextConverter.targetPid = selApp
            TextConverter.sendCombo(keyCode: KeyCodeMap.ansiCode(ofLatin: "c"), mods: HK.CMD)
            logLine("sel: cmd+c sent")
            return
        }

        let curSeq = TextConverter.clipboardChangeCountOnMain()
        let text = TextConverter.getClipboardTextOnMain() ?? ""
        let seqChanged = curSeq != selBaseSeq
        selTries += 1

        // §24.3: Option-тап без AX-выделения — сначала чистый Cmd+C по живому выделению
        // (4 тика = 200 мс); пустой line-copy редакторов кода выделением не считается.
        if selFallbackSelectLeft {
            let copied = seqChanged && !text.isEmpty
            if !copied && selTries < 4 { return }
            let lineCopy = copied && Engine.isEmptySelectionLineCopyOnMain(text)
            if !copied || lineCopy {
                selTimer?.invalidate()
                selTimer = nil
                if seqChanged, let snap = selSnapshot, s.restoreClipboard {
                    TextConverter.restorePasteboardOnMain(snap, expectedChangeCount: curSeq)
                }
                guard currentInputSeq == selStartInputSeq else {
                    logLine("sel REFUSED: ввод пользователя во время пробного Cmd+C")
                    selFallbackSelectLeft = false
                    selSnapshot = nil
                    return
                }
                logLine(lineCopy ? "sel: empty-selection line copy -> select-left" : "sel: no selection -> select-left")
                selFallbackSelectLeft = false
                selFromFixWord = true
                selPhase = 0
                selTries = 0
                selBaseSeq = TextConverter.clipboardChangeCountOnMain()
                TextConverter.targetPid = selApp
                TextConverter.sendCombo(keyCode: 0x7B /* Left */, mods: HK.ALT | HK.SHIFT)
                restartSelTimerOnMain()
                return
            }
            selFallbackSelectLeft = false
        }

        if (!seqChanged || text.isEmpty) && selTries < 16 { return }
        selTimer?.invalidate()
        selTimer = nil

        guard seqChanged, !text.isEmpty else {
            if selFromFixWord && !selRetried {
                selRetried = true
                selPhase = 0
                selTries = 0
                TextConverter.targetPid = selApp
                TextConverter.sendCombo(keyCode: 0x7B, mods: HK.ALT | HK.SHIFT)
                TextConverter.sendCombo(keyCode: 0x7B, mods: HK.ALT | HK.SHIFT)
                restartSelTimerOnMain()
                logLine("sel: retry with 2 words left")
                return
            }
            logLine("sel: failed to copy selection")
            deselectIfOursOnMain()
            if let snap = selSnapshot, s.restoreClipboard {
                TextConverter.restorePasteboardOnMain(snap, expectedChangeCount: curSeq)
            }
            selSnapshot = nil
            fireInfo("Не удалось скопировать выделение")
            return
        }

        let lang = LanguageTables.langOf(LanguageTables.lettersOnly(text))
        if lang < 0 {
            logLine("sel: lang unknown")
            deselectIfOursOnMain()
            if let snap = selSnapshot, s.restoreClipboard {
                TextConverter.restorePasteboardOnMain(snap, expectedChangeCount: curSeq)
            }
            selSnapshot = nil
            fireInfo("Не удалось определить язык выделенного текста")
            return
        }

        guard currentInputSeq == selStartInputSeq else {
            logLine("sel REFUSED: ввод пользователя во время опроса буфера")
            deselectIfOursOnMain()
            if let snap = selSnapshot, s.restoreClipboard {
                TextConverter.restorePasteboardOnMain(snap, expectedChangeCount: curSeq)
            }
            selSnapshot = nil
            return
        }

        let converted = CharMaps.mapText(text, toRu: lang == 1)
        // §24.3: отказ только при НЕПУСТОМ расхождении (пустой AX браузеров и хвостовой
        // пробел Smart Copy вставку не блокируют)
        let textTrim = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if let liveSel = PasswordGuard.selectedText(),
           case let liveTrim = liveSel.trimmingCharacters(in: .whitespacesAndNewlines),
           !liveTrim.isEmpty, liveTrim != textTrim {
            logLine("sel REFUSED: выделение изменилось ('\(liveSel.prefix(20))' != '\(text.prefix(20))')")
            deselectIfOursOnMain()
            if let snap = selSnapshot, s.restoreClipboard {
                TextConverter.restorePasteboardOnMain(snap, expectedChangeCount: curSeq)
            }
            selSnapshot = nil
            fireInfo("Выделение изменилось — конвертация отменена")
            return
        }

        let pasteSeq = TextConverter.setTransientClipboardTextOnMain(converted)
        TextConverter.targetPid = selApp
        lastPasteAt = Engine.ms()
        TextConverter.sendCombo(keyCode: KeyCodeMap.ansiCode(ofLatin: "v"), mods: HK.CMD)
        logLine("sel: pasted converted (\(text.count) chars, lang=\(lang))")
        lastConvertInfo = "sel '\(text)' -> '\(converted)'"

        // Самообучение на одиночном выделенном слове (паритет с Engine.cs: защита canLearnAccepted + convCore >= 3 для RU->EN)
        let trimmedSel = text.trimmingCharacters(in: .whitespacesAndNewlines)
        let convCore = LanguageTables.lettersOnly(converted.trimmingCharacters(in: .whitespacesAndNewlines))
        let canLearnAccepted = (lang == 1) ||
            (convCore.count >= 3 && !LanguageTables.possibleWord(trimmedSel, 0) && WordDict.hasCore(convCore, 1))
        if converted != text && canLearnAccepted &&
            trimmedSel.count >= max(3, s.minWordLen) && trimmedSel.count <= 24 &&
            trimmedSel == LanguageTables.lettersOnly(trimmedSel) &&
            !WordDict.has(trimmedSel, lang) {
            let learnedSel = trimmedSel.lowercased()
            if isRejected(learnedSel) { removeRejected(learnedSel) }
            rememberAccepted(learnedSel)
        }

        let targetLang = lang == 1 ? 0 : 1
        if let target = LayoutService.findLayoutByLang(targetLang) {
            logLine("layout switch: ? -> \(target.id.prefix(8)) (fix-selection)")
            _ = LayoutService.switchTo(target)
            performOnTapThread { [weak self] in
                guard let self = self else { return }
                self.expectLayout(target)
                self.armGap(for: target)
                self.lockAutoSwitch()
            }
        }

        if let snap = selSnapshot, s.restoreClipboard {
            self.pendingRestoreSnapshot = snap
            self.pendingRestorePasteSeq = pasteSeq
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) { [weak self] in
                guard let self = self else { return }
                if let pSnap = self.pendingRestoreSnapshot, self.pendingRestorePasteSeq == pasteSeq {
                    TextConverter.restorePasteboardOnMain(pSnap, expectedChangeCount: pasteSeq)
                    self.pendingRestoreSnapshot = nil
                }
            }
        }
        selSnapshot = nil

        if converted != text {
            fireConverted(text, converted)
            // §24.4 п.2: однострочное выделение <= 60 символов — в карточку поповера
            if text.count <= 60 && !text.contains(where: { $0.isNewline }) {
                let single = !trimmedSel.isEmpty && !trimmedSel.contains(where: { $0.isWhitespace })
                setLastConversion(LastConversion(from: text, to: converted,
                                                 wordToBan: single ? trimmedSel.lowercased() : nil,
                                                 canUndo: false, wasAuto: false))
            }
        } else { fireInfo("Раскладка уже верная") }
    }

    /// Маркеры «копирования строки без выделения» редакторов кода (VS Code/Cursor,
    /// Sublime, JetBrains) или хвостовой перевод строки — это не выделение (§24.3).
    private static func isEmptySelectionLineCopyOnMain(_ text: String) -> Bool {
        if let last = text.unicodeScalars.last, last == "\n" || last == "\r" { return true }
        let pb = NSPasteboard.general
        let types = pb.types ?? []
        for t in types {
            let raw = t.rawValue
            if raw == "com.sublimetext.fullLine" || raw == "com.jetbrains.emptySelection" { return true }
            if raw == "vscode-editor-data" {
                let payload = pb.string(forType: t)
                    ?? pb.data(forType: t).flatMap { String(data: $0, encoding: .utf8) } ?? ""
                let compact = payload.filter { !$0.isWhitespace }
                if compact.contains("\"isFromEmptySelection\":true") { return true }
            }
        }
        return false
    }


    // ------------------------------------------------------------------ v1.4.0: публичный UI API (§24.4)

    /// Последняя замена для карточки поповера (потокобезопасно).
    public var lastConversion: LastConversion? {
        stateLock.lock()
        defer { stateLock.unlock() }
        return _lastConversion
    }

    private func setLastConversion(_ lc: LastConversion) {
        stateLock.lock()
        _lastConversion = lc
        stateLock.unlock()
        notifyStateChanged()
    }

    private func markLastConversion(undone: Bool, addedToStopList: Bool) {
        stateLock.lock()
        if _lastConversion != nil {
            if undone { _lastConversion!.undone = true }
            if addedToStopList { _lastConversion!.addedToStopList = true }
        }
        stateLock.unlock()
        notifyStateChanged()
    }

    /// Уведомление UI: строго на main (`os.stateChanged`).
    public func notifyStateChanged() {
        let post = { NotificationCenter.default.post(name: Notification.Name("os.stateChanged"), object: nil) }
        if Thread.isMainThread { post() } else { DispatchQueue.main.async(execute: post) }
    }

    /// Экранные AppKit-прямоугольники своего UI (статус-кнопка, поповер). Конвертируются в
    /// Quartz-координаты (начало — левый верхний угол основного экрана) и хранятся под stateLock.
    public func setProtectedUiRects(_ rects: [CGRect]) {
        let primaryHeight = NSScreen.screens.first?.frame.height ?? 0
        let cg = rects.map { r in
            CGRect(x: r.origin.x, y: primaryHeight - r.maxY, width: r.width, height: r.height)
        }
        stateLock.lock()
        _protectedUiRects = cg
        stateLock.unlock()
    }

    /// Дождаться всех отложенных записей `ioQueue` (SelfTest — до удаления tmpDir).
    public func flushIoForTesting() {
        ioQueue.sync {}
    }

    /// SelfTest: прямоугольники своего UI сразу в Quartz-координатах (без `NSScreen`).
    func setProtectedUiRectsQuartzForTesting(_ rects: [CGRect]) {
        stateLock.lock()
        _protectedUiRects = rects
        stateLock.unlock()
    }

    /// Детерминированно задать переднее приложение (SelfTest при `installHooks == false`):
    /// `isOwn == true` — активно собственное окно OpenSwitcher с непустым `_fgProc`.
    /// `_lastExternal*` не трогает (их задаёт `setLastExternalAppForTesting`).
    public func setOwnForegroundForTesting(_ isOwn: Bool, proc: String, pid: pid_t = 0) {
        let p = Engine.normalizeAppKey(proc)
        stateLock.lock()
        _fgIsOwnApp = isOwn
        _fgProc = p
        _fgExec = p
        _fgBundle = isOwn ? "com.openswitcher.app" : ""
        _fgApp = pid
        stateLock.unlock()
    }

    /// Детерминированно задать последнее внешнее приложение (SelfTest при `installHooks == false`).
    /// Непустой `proc` — поля `_lastExternal*` с валидным чужим pid (не `getpid()`); пустой — сброс.
    public func setLastExternalAppForTesting(proc: String, exec: String = "", bundle: String = "") {
        let p = Engine.normalizeAppKey(proc)
        let e = Engine.normalizeAppKey(exec)
        let b = Engine.normalizeAppKey(bundle)
        stateLock.lock()
        if p.isEmpty {
            _lastExternalProc = ""
            _lastExternalDisplayName = ""
            _lastExternalExec = ""
            _lastExternalPid = 0
            _lastExternalBundle = ""
        } else {
            let parent = getppid()
            _lastExternalProc = p
            _lastExternalDisplayName = proc.trimmingCharacters(in: .whitespacesAndNewlines)
            _lastExternalExec = e
            _lastExternalPid = (parent > 1 && parent != getpid()) ? parent : 1
            _lastExternalBundle = b
        }
        stateLock.unlock()
    }

    // ---- исключения приложений

    private static func normalizeAppKey(_ s: String) -> String {
        s.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    }

    public func isAppExcluded(_ idOrName: String) -> Bool {
        let key = Engine.normalizeAppKey(idOrName)
        guard !key.isEmpty else { return false }
        stateLock.lock()
        defer { stateLock.unlock() }
        return _exclusionList.contains(key)
    }

    public func setAppExcluded(_ idOrName: String, excluded: Bool) {
        let key = Engine.normalizeAppKey(idOrName)
        guard !key.isEmpty else { return }
        updateExclusions(remove: [key], add: excluded ? key : nil)
    }

    /// Атомарно правит `exclusions`: удаляет все ключи `remove`, добавляет `add`; сохраняет в `storageDir`.
    private func updateExclusions(remove: [String], add: String?) {
        let next = s.clone()
        var list = Engine.parseExclusions(next.exclusions)
        let removeSet = Set(remove.filter { !$0.isEmpty })
        list.removeAll { removeSet.contains($0) }
        if let a = add, !a.isEmpty, !list.contains(a) { list.append(a) }
        next.exclusions = list.joined(separator: ", ")
        SettingsStore.save(next, dir: storageDir)
        apply(next)
        notifyStateChanged()
    }

    private func lastExternalKeys() -> (proc: String, exec: String, bundle: String) {
        stateLock.lock()
        defer { stateLock.unlock() }
        let proc = _lastExternalProc.isEmpty ? (_fgIsOwnApp ? "" : _fgProc) : _lastExternalProc
        return (proc, _lastExternalExec, _lastExternalBundle)
    }

    /// Выключена ли автозамена для последнего внешнего приложения (по proc/exec/bundle, как `isExcludedHere`).
    public func isLastExternalAppExcluded() -> Bool {
        let k = lastExternalKeys()
        stateLock.lock()
        let list = _exclusionList
        stateLock.unlock()
        for item in list {
            if !k.proc.isEmpty && k.proc == item { return true }
            if !k.exec.isEmpty && k.exec == item { return true }
            if !k.bundle.isEmpty && k.bundle == item { return true }
        }
        return false
    }

    /// Переключает исключение последнего внешнего приложения; возвращает новое состояние
    /// (`true` — автозамена выключена). Включение снимает ВСЕ ключи приложения (proc/exec/bundle),
    /// выключение добавляет `exec` (иначе `proc`) — без «отскока» на русской локали.
    @discardableResult
    public func toggleLastExternalAppExclusion() -> Bool {
        let k = lastExternalKeys()
        if isLastExternalAppExcluded() {
            updateExclusions(remove: [k.proc, k.exec, k.bundle], add: nil)
            return false
        }
        let key = !k.exec.isEmpty ? k.exec : k.proc
        guard !key.isEmpty else { return false }
        updateExclusions(remove: [], add: key)
        return true
    }

    // ---- личный стоп-словарь (learned.txt)

    public func getRejectedWords() -> [String] {
        learnedLock.lock()
        let copy = rejected
        learnedLock.unlock()
        return copy.sorted()
    }

    public func addRejectedWord(_ word: String) {
        let w = word.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !w.isEmpty else { return }
        learnedLock.lock()
        rejected.insert(w)
        accepted.remove(w)
        let rSnap = rejected
        let aSnap = accepted
        learnedLock.unlock()
        writeLearnedFiles(rejected: rSnap, accepted: aSnap)
        notifyStateChanged()
    }

    public func removeRejectedWord(_ word: String) {
        let w = word.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !w.isEmpty else { return }
        learnedLock.lock()
        let removed = rejected.remove(w) != nil
        let rSnap = rejected
        learnedLock.unlock()
        if removed { writeLearnedFiles(rejected: rSnap, accepted: nil) }
        notifyStateChanged()
    }

    /// Атомарная перезапись learned.txt (и accepted.txt) в `storageDir` через `ioQueue`.
    private func writeLearnedFiles(rejected rSnap: Set<String>, accepted aSnap: Set<String>?) {
        let dir = storageDir
        let lp = learnedPath
        let ap = acceptedPath
        ioQueue.async {
            try? FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
            let r = rSnap.isEmpty ? "" : rSnap.sorted().joined(separator: "\n") + "\n"
            _ = try? r.write(toFile: lp, atomically: true, encoding: .utf8)
            if let a = aSnap {
                let t = a.isEmpty ? "" : a.sorted().joined(separator: "\n") + "\n"
                _ = try? t.write(toFile: ap, atomically: true, encoding: .utf8)
            }
        }
    }

    // ---- действия карточки последней замены

    /// «↩ Вернуть» в поповере (UI уже закрыл поповер): возврат фокуса в приложение
    /// отката и откат текста/раскладки без записи в learned.txt.
    public func undoRecentFromUi() {
        performOnTapThread { [weak self] in
            guard let self = self else { return }
            let ok = self.undoPending && !self.undoTailBroken && (Engine.ms() - self.undoAt) <= 30.0 && self.undoApp != 0
            let pid = self.undoApp
            DispatchQueue.main.async { [weak self] in
                guard let self = self else { return }
                guard ok else {
                    self.fireInfo("Нельзя вернуть: текст или окно изменились")
                    return
                }
                self.activateAndUndoOnMain(pid: pid, silentOnBlock: false)
            }
        }
    }

    /// «+ В словарь»: слово всегда уходит в rejected; если точка отката ещё жива —
    /// дополнительно тихо откатывает текст и раскладку.
    public func banRecentWordFromUi() {
        guard let lc = lastConversion, let word = lc.wordToBan, !word.isEmpty else { return }
        addRejectedWord(word)
        stateLock.lock()
        if _lastConversion != nil && _lastConversion!.at == lc.at {
            _lastConversion!.addedToStopList = true
        }
        stateLock.unlock()
        notifyStateChanged()
        guard lc.canUndo && !lc.undone else { return }
        performOnTapThread { [weak self] in
            guard let self = self else { return }
            let ok = self.undoPending && !self.undoTailBroken && (Engine.ms() - self.undoAt) <= 30.0 && self.undoApp != 0
            guard ok else { return }
            let pid = self.undoApp
            DispatchQueue.main.async { [weak self] in
                self?.activateAndUndoOnMain(pid: pid, silentOnBlock: true)
            }
        }
    }

    private func activateAndUndoOnMain(pid: pid_t, silentOnBlock: Bool) {
        dispatchPrecondition(condition: .onQueue(.main))
        NSRunningApplication(processIdentifier: pid)?.activate(options: .activateIgnoringOtherApps)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.07) { [weak self] in
            guard let self = self else { return }
            self.syncForegroundFromWorkspace()
            self.performOnTapThread { [weak self] in
                self?.undoLastConversionOnTap(fromCmdZ: false, skipLearn: true, maxAge: 30.0,
                                              fromUi: true, silentOnBlock: silentOnBlock)
            }
        }
    }

    // ---- раскладка и сброс

    /// Явное переключение раскладки из поповера: 0 = РУС, 1 = ENG. `_lastExternal*` не трогает.
    public func switchLayoutExplicit(_ lang: Int) {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            guard let target = LayoutService.findLayoutByLang(lang) else {
                self.fireInfo(lang == 0 ? "Русская раскладка не найдена" : "Английская раскладка не найдена")
                return
            }
            self.logLine("layout switch: explicit -> \(target.id.prefix(8)) (ui)")
            _ = LayoutService.switchTo(target)
            LayoutService.refreshOnMain()
            self.notifyStateChanged()
            // TISSelectInputSource асинхронен — повторная нотификация через ~80 мс
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.08) { [weak self] in
                LayoutService.refreshOnMain()
                self?.notifyStateChanged()
            }
            self.performOnTapThread { [weak self] in
                guard let self = self else { return }
                self.expectLayout(target)
                self.lockAutoSwitch()
                self.noFlipUntil = max(self.noFlipUntil, Engine.ms() + 0.45)
            }
        }
    }

    /// Сброс к заводским настройкам: `learned.txt`, `accepted.txt` и `exclusions` сохраняются.
    public func resetSettingsToDefaults() {
        let cur = s
        let d = Settings()
        d.exclusions = cur.exclusions
        d.defaultsV = cur.defaultsV
        if manageAutostart && cur.startWithSystem != d.startWithSystem {
            Autostart.setEnabled(d.startWithSystem)
        }
        SettingsStore.save(d, dir: storageDir)
        apply(d)
        notifyStateChanged()
    }

    // ------------------------------------------------------------------ обучение

    var learnedPath: String { storageDir + "/learned.txt" }
    var acceptedPath: String { storageDir + "/accepted.txt" }

    private func loadLearned() {
        if let t = try? String(contentsOfFile: learnedPath, encoding: .utf8) {
            for line in t.components(separatedBy: .newlines) {
                let w = line.trimmingCharacters(in: .whitespaces).lowercased()
                if !w.isEmpty { rejected.insert(w) }
            }
        }
        if let t = try? String(contentsOfFile: acceptedPath, encoding: .utf8) {
            for line in t.components(separatedBy: .newlines) {
                let w = line.trimmingCharacters(in: .whitespaces).lowercased()
                if !w.isEmpty { accepted.insert(w) }
            }
        }
    }

    private func isRejected(_ word: String) -> Bool {
        learnedLock.lock()
        defer { learnedLock.unlock() }
        return rejected.contains(word)
    }

    private func rememberRejected(_ typed: String) {
        learnedLock.lock()
        defer { learnedLock.unlock() }
        guard rejected.count < rejectedCap else { return }
        let w = typed.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !w.isEmpty, !rejected.contains(w) else { return }
        rejected.insert(w)
        accepted.remove(w)
        appendFile(learnedPath, w)
    }

    private func rememberAccepted(_ typed: String) {
        learnedLock.lock()
        defer { learnedLock.unlock() }
        guard accepted.count < rejectedCap else { return }
        let w = typed.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !w.isEmpty, !accepted.contains(w) else { return }
        accepted.insert(w)
        rejected.remove(w)
        appendFile(acceptedPath, w)
    }

    private let ioQueue = DispatchQueue(label: "os.io", qos: .utility)

    private func removeAccepted(_ typed: String) {
        learnedLock.lock()
        let removed = accepted.remove(typed.lowercased()) != nil
        let snapshot = accepted
        learnedLock.unlock()
        guard removed else { return }
        ioQueue.async {
            try? FileManager.default.createDirectory(atPath: self.storageDir, withIntermediateDirectories: true)
            let content = snapshot.isEmpty ? "" : snapshot.sorted().joined(separator: "\n") + "\n"
            let _ = try? content.write(toFile: self.acceptedPath, atomically: true, encoding: .utf8)
        }
    }

    private func removeRejected(_ typed: String) {
        learnedLock.lock()
        let removed = rejected.remove(typed.lowercased()) != nil
        let snapshot = rejected
        learnedLock.unlock()
        guard removed else { return }
        ioQueue.async {
            try? FileManager.default.createDirectory(atPath: self.storageDir, withIntermediateDirectories: true)
            let content = snapshot.isEmpty ? "" : snapshot.sorted().joined(separator: "\n") + "\n"
            let _ = try? content.write(toFile: self.learnedPath, atomically: true, encoding: .utf8)
        }
    }

    private func appendFile(_ path: String, _ line: String) {
        ioQueue.async {
            try? FileManager.default.createDirectory(atPath: self.storageDir, withIntermediateDirectories: true)
            if !FileManager.default.fileExists(atPath: path) {
                FileManager.default.createFile(atPath: path, contents: nil)
            }
            let handle = FileHandle(forWritingAtPath: path)
            defer { handle?.closeFile() }
            handle?.seekToEndOfFile()
            if let d = (line + "\n").data(using: .utf8) { handle?.write(d) }
        }
    }

    // ------------------------------------------------------------------ вспомогательное

    public func caretPoint() -> NSPoint {
        NSEvent.mouseLocation
    }

    private func fireConverted(_ old: String, _ new: String) {
        let o = old, n = new
        DispatchQueue.main.async { [weak self] in
            self?.onConverted?(o, n)
        }
    }

    private func fireInfo(_ msg: String) {
        DispatchQueue.main.async { [weak self] in
            self?.onInfo?(msg)
        }
    }

    private let logQueue = DispatchQueue(label: "os.log", qos: .utility)
    private var logBuf: [String] = []
    private let logLock = NSLock()

    private static let logDateFormatter: DateFormatter = {
        let df = DateFormatter()
        df.dateFormat = "HH:mm:ss.SSS"
        return df
    }()

    func logLine(_ line: String) {
        guard s.devLog else { return }
        logLock.lock()
        let entry = "\(Self.logDateFormatter.string(from: Date()))  \(line)"
        logBuf.append(entry)
        logLock.unlock()
        logQueue.async { [weak self] in
            guard let self = self else { return }
            self.logLock.lock()
            let chunk = self.logBuf
            self.logBuf.removeAll()
            self.logLock.unlock()
            guard !chunk.isEmpty else { return }
            try? FileManager.default.createDirectory(atPath: self.storageDir, withIntermediateDirectories: true)
            let p = self.storageDir + "/log.txt"
            if let attr = try? FileManager.default.attributesOfItem(atPath: p),
               let size = attr[.size] as? Int, size > 10 * 1024 * 1024 {
                let _ = try? "".write(toFile: p, atomically: true, encoding: .utf8)
            }
            if !FileManager.default.fileExists(atPath: p) {
                FileManager.default.createFile(atPath: p, contents: nil)
            }
            if let handle = FileHandle(forWritingAtPath: p) {
                defer { handle.closeFile() }
                handle.seekToEndOfFile()
                if let d = (chunk.joined(separator: "\n") + "\n").data(using: .utf8) { handle.write(d) }
            }
        }
    }
}
