import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// Иконка в строке меню + поповер UI v2 (§24.5 п.1). Иконка строки меню —
/// template-монохром по HIG (система красит под тему); цветной градиентный
/// squircle — в шапке поповера и в сайдбаре окна настроек (AppIconView).
///
/// Левый клик — toggle `NSPopover` (`StatusPopoverView`, 308 pt, `.transient`,
/// антидребезг 200 мс по `popoverDidClose`); правый — компактное меню.
///
/// Фокус: пассивное закрытие (иконка, Esc, клик мимо) и действия карточки замены
/// возвращают фокус последней внешней программе (`engine.lastExternalAppPid`);
/// подавляется возврат только при открытии своих окон/меню.
public final class StatusItemService: NSObject, NSPopoverDelegate {
    private let engine: Engine
    private var item: NSStatusItem?
    private var menu: NSMenu?
    private var popover: NSPopover?
    private var popoverModel: StatusPopoverModel?
    /// CACurrentMediaTime() последнего popoverDidClose: `.transient` закрывает поповер
    /// уже на mouseDown по статус-кнопке, и без антидребезга mouseUp переоткрыл бы его.
    private var lastPopoverClose: TimeInterval = 0
    private static let reopenDebounce: TimeInterval = 0.2
    /// Почему закрывается поповер: от этого зависит возврат фокуса.
    private enum CloseIntent {
        /// повторный клик по иконке, Esc, клик мимо — фокус возвращается внешней программе
        case passive
        /// открывается своё окно/меню (настройки, онбординг, контекстное меню) — фокус не трогаем
        case ownUi
        /// действие карточки замены (откат, в словарь) — фокус возвращает страхующая проверка
        case externalAction
    }
    private var closeIntent: CloseIntent = .passive
    /// Страхующая проверка фокуса после отката / «в словарь».
    private static let focusGuardDelay: TimeInterval = 0.05
    private var observers: [NSObjectProtocol] = []
    private var buttonWindowObservers: [NSObjectProtocol] = []
    private var popoverWindowObservers: [NSObjectProtocol] = []
    private var settingsWindowObservers: [NSObjectProtocol] = []

    public var settingsWindow: SettingsWindowController?

    public init(engine: Engine) {
        self.engine = engine
    }

    deinit {
        let nc = NotificationCenter.default
        for o in observers + buttonWindowObservers + popoverWindowObservers + settingsWindowObservers {
            nc.removeObserver(o)
        }
    }

    public func initItem() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        self.item = item
        item.button?.image = Self.makeMenuIcon(paused: engine.s.paused)
        item.button?.target = self
        item.button?.action = #selector(statusButtonClicked(_:))
        item.button?.sendAction(on: [.leftMouseUp, .rightMouseUp])
        updateTooltip()

        // правый клик: компактное меню
        let menu = NSMenu()
        let miSettings = NSMenuItem(title: "Настройки…", action: #selector(showSettings), keyEquivalent: "")
        miSettings.target = self
        let miPermissions = NSMenuItem(title: "Разрешения и диагностика…", action: #selector(openOnboarding),
                                       keyEquivalent: "")
        miPermissions.target = self
        let miExit = NSMenuItem(title: "Выключить OpenSwitcher", action: #selector(exitApp), keyEquivalent: "")
        miExit.target = self
        menu.addItem(miSettings)
        menu.addItem(miPermissions)
        menu.addItem(.separator())
        menu.addItem(miExit)
        self.menu = menu

        // левый клик: поповер
        let model = StatusPopoverModel(engine: engine, preview: nil)
        // живое перечитывание (права, раскладка, иконка) — только пока поповер открыт;
        // при открытии showPopover() перечитывает явно
        model.shouldAutoRefresh = { [weak self] in self?.popover?.isShown == true }
        popoverModel = model
        let view = StatusPopoverView(
            model: model,
            openSettings: { [weak self] in self?.showSettings() },
            openOnboarding: { [weak self] in self?.openOnboarding() },
            performExternal: { [weak self] action in self?.performExternalAction(action) }
        )
        let hc = NSHostingController(rootView: view)
        hc.sizingOptions = [.preferredContentSize] // высота поповера — по содержимому
        let pop = NSPopover()
        pop.behavior = .transient
        pop.animates = true
        pop.contentViewController = hc
        pop.delegate = self
        popover = pop
        syncPopoverAppearance()

        // уведомления движка — строго на main
        let nc = NotificationCenter.default
        for name in ["os.stateChanged", "os.paused"] {
            observers.append(nc.addObserver(forName: Notification.Name(name), object: nil, queue: .main) { [weak self] _ in
                self?.refreshIcon()
            })
        }

        observeButtonWindow()
        updateProtectedRects()

        engine.onSettingsApplied = { [weak self] in self?.updateTooltip() }
        engine.onConverted = { [weak self] old, new in
            guard let self = self, self.engine.s.showPopup else { return }
            ConvertPopup.show(near: self.engine.caretPoint(), old: old, new: new)
        }
        engine.onInfo = { [weak self] msg in
            guard let self = self, self.engine.s.showPopup else { return }
            ConvertPopup.show(near: self.engine.caretPoint(), old: msg, new: "")
        }
    }

    // ------------------------------------------------------------ клики

    @objc private func statusButtonClicked(_ sender: NSStatusBarButton) {
        let ev = NSApp.currentEvent
        let isRight = ev?.type == .rightMouseUp || ev?.type == .rightMouseDown
            || (ev?.modifierFlags.contains(.control) ?? false)
        if isRight {
            showContextMenu(sender)
        } else {
            togglePopover()
        }
    }

    private func showContextMenu(_ sender: NSStatusBarButton) {
        // своё меню: поповер закрываем мгновенно и без возврата фокуса
        closePopoverNow(intent: .ownUi)
        // стандартный трюк: временно назначаем меню и «кликаем» кнопку
        item?.menu = menu
        sender.performClick(nil)
        item?.menu = nil
    }

    private func togglePopover() {
        guard let pop = popover else { return }
        if pop.isShown {
            closePopover()
            return
        }
        // антидребезг: этот же клик уже закрыл поповер (.transient на mouseDown)
        if CACurrentMediaTime() - lastPopoverClose < Self.reopenDebounce { return }
        showPopover()
    }

    private func showPopover() {
        guard let pop = popover, let button = item?.button else { return }
        closeIntent = .passive
        popoverModel?.refresh()
        syncPopoverAppearance()
        NSApp.activate(ignoringOtherApps: true)
        pop.show(relativeTo: button.bounds, of: button, preferredEdge: .minY)
        pop.contentViewController?.view.window?.makeKey()
        updateProtectedRects()
    }

    /// Пассивное закрытие (повторный клик по иконке): с анимацией, фокус вернёт popoverDidClose.
    private func closePopover() {
        guard let pop = popover, pop.isShown else { return }
        closeIntent = .passive
        pop.performClose(nil)
    }

    /// Программное закрытие из действий: синхронно и без анимации, чтобы окно поповера
    /// и его защищённый прямоугольник исчезли ДО действия (откат, меню, своё окно).
    private func closePopoverNow(intent: CloseIntent) {
        guard let pop = popover, pop.isShown else { return }
        closeIntent = intent
        let animates = pop.animates
        pop.animates = false
        pop.close()
        pop.animates = animates
        // popoverDidClose мог прийти синхронно или прийти позже — зачистка идемпотентна
        popoverClosedCleanup()
    }

    /// «↩ Вернуть» / «+ В словарь»: мгновенно закрываем поповер, выполняем действие
    /// и через ~50 мс страхуем возврат фокуса в рабочую программу — даже если
    /// точка отката устарела и движок сам никого не активировал.
    private func performExternalAction(_ action: () -> Void) {
        closePopoverNow(intent: .externalAction)
        action()
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.focusGuardDelay) { [weak self] in
            guard let self = self, NSApp.isActive, !Self.hasOwnWindow() else { return }
            self.returnFocusToExternalApp()
        }
    }

    /// Видимое собственное окно с заголовком (настройки, онбординг).
    private static func hasOwnWindow() -> Bool {
        NSApp.windows.contains { $0.isVisible && $0.styleMask.contains(.titled) }
    }

    /// Активирует последнюю внешнюю программу; `NSApp.hide` — только если её нет.
    private func returnFocusToExternalApp() {
        let pid = engine.lastExternalAppPid
        let ownPid = ProcessInfo.processInfo.processIdentifier
        if pid > 0 && pid != ownPid {
            if let app = NSRunningApplication(processIdentifier: pid), !app.isTerminated {
                app.activate(options: .activateIgnoringOtherApps)
            } else {
                NSApp.hide(nil) // программа уже завершилась — фоллбэк
            }
        } else if pid <= 0 {
            NSApp.hide(nil)
        }
    }

    /// Снять наблюдателей окна поповера и оставить только прямоугольник статус-кнопки.
    private func popoverClosedCleanup() {
        let nc = NotificationCenter.default
        for o in popoverWindowObservers { nc.removeObserver(o) }
        popoverWindowObservers.removeAll()
        updateProtectedRects(includePopover: false)
    }

    // ------------------------------------------------------------ NSPopoverDelegate

    public func popoverDidShow(_ notification: Notification) {
        observePopoverWindow()
        updateProtectedRects()
    }

    public func popoverDidClose(_ notification: Notification) {
        lastPopoverClose = CACurrentMediaTime()
        popoverClosedCleanup()
        let intent = closeIntent
        closeIntent = .passive
        guard intent == .passive else { return }
        // пассивное закрытие: проверяем на следующем тике — клик мимо поповера в окно
        // другой программы к этому моменту уже снял NSApp.isActive, и фокус не
        // перепрыгивает обратно (и видимый ConvertPopup не гаснет от NSApp.hide)
        DispatchQueue.main.async { [weak self] in
            guard let self = self, NSApp.isActive, !Self.hasOwnWindow() else { return }
            self.returnFocusToExternalApp()
        }
    }

    // ------------------------------------------------------------ защищённые зоны (§24.4 п.4)

    /// Экранные AppKit-прямоугольники статус-кнопки, открытого поповера и видимого окна
    /// настроек: клик по ним не ломает точку отката последней автозамены и сессионный лок
    /// `ManualSession` (v1.4.1, §25.1 п.6: вкладки, контролы и `×` окна настроек — `inOwnUi`).
    private func updateProtectedRects(includePopover: Bool = true) {
        var rects: [CGRect] = []
        if let w = item?.button?.window { rects.append(w.frame) }
        if includePopover, let pop = popover, pop.isShown, let w = pop.contentViewController?.view.window {
            rects.append(w.frame)
        }
        if let w = settingsWindow?.window, w.isVisible {
            rects.append(w.frame)
        }
        engine.setProtectedUiRects(rects)
    }

    /// Перемещение/ресайз окна настроек обновляет его защищённый прямоугольник.
    private func observeSettingsWindow() {
        let nc = NotificationCenter.default
        for o in settingsWindowObservers { nc.removeObserver(o) }
        settingsWindowObservers.removeAll()
        guard let w = settingsWindow?.window else { return }
        settingsWindowObservers = [NSWindow.didMoveNotification, NSWindow.didResizeNotification].map { name in
            nc.addObserver(forName: name, object: w, queue: .main) { [weak self] _ in
                self?.updateProtectedRects()
            }
        }
    }

    private func observeButtonWindow() {
        guard let w = item?.button?.window else {
            // окно статус-кнопки ещё не создано — повторяем на следующем тике
            DispatchQueue.main.async { [weak self] in
                guard let self = self, self.item?.button?.window != nil else { return }
                self.observeButtonWindow()
                self.updateProtectedRects()
            }
            return
        }
        let nc = NotificationCenter.default
        for o in buttonWindowObservers { nc.removeObserver(o) }
        buttonWindowObservers = [NSWindow.didMoveNotification, NSWindow.didResizeNotification].map { name in
            nc.addObserver(forName: name, object: w, queue: .main) { [weak self] _ in
                self?.updateProtectedRects()
            }
        }
    }

    private func observePopoverWindow() {
        let nc = NotificationCenter.default
        for o in popoverWindowObservers { nc.removeObserver(o) }
        popoverWindowObservers.removeAll()
        guard let w = popover?.contentViewController?.view.window else { return }
        popoverWindowObservers = [NSWindow.didMoveNotification, NSWindow.didResizeNotification].map { name in
            nc.addObserver(forName: name, object: w, queue: .main) { [weak self] _ in
                self?.updateProtectedRects()
            }
        }
    }

    // ------------------------------------------------------------ публичный API (OpenSwitcher/main.swift)

    public func updateTooltip() {
        refreshIcon()
        // окно настроек следит за этим уведомлением — синк модели
        NotificationCenter.default.post(name: Notification.Name("os.paused"), object: nil)
    }

    /// Иконка и тултип без повторной рассылки `os.paused` (иначе петля с подпиской).
    private func refreshIcon() {
        let paused = engine.s.paused
        item?.button?.image = Self.makeMenuIcon(paused: paused)
        item?.button?.toolTip = "OpenSwitcher — " + (paused ? "на паузе" : "работает")
        syncPopoverAppearance()
    }

    /// Оформление поповера — по выбранной теме (а не системной), в т.ч. при её смене.
    private func syncPopoverAppearance() {
        popover?.appearance = NSAppearance(named: UiTheme.shared.isLight ? .aqua : .darkAqua)
    }

    @objc public func showSettings() {
        closePopoverNow(intent: .ownUi)
        if let w = settingsWindow {
            w.show()
            updateProtectedRects()
            return
        }
        let w = SettingsWindowController(engine: engine)
        w.onClose = { [weak self] in
            guard let self = self else { return }
            self.settingsWindow = nil
            let nc = NotificationCenter.default
            for o in self.settingsWindowObservers { nc.removeObserver(o) }
            self.settingsWindowObservers.removeAll()
            self.updateProtectedRects()
        }
        settingsWindow = w
        w.show()
        observeSettingsWindow()
        updateProtectedRects()
    }

    /// Онбординг-окно: живой статус разрешений, инструкция и диагностика.
    @objc private func openOnboarding() {
        closePopoverNow(intent: .ownUi)
        OnboardingWindowController.show(engine: engine)
    }

    @objc private func exitApp() {
        NSApp.terminate(nil)
    }

    // ------------------------------------------------------------ иконки

    /// Иконка строки меню: template-монохром по HIG — рисуем чёрным глиф,
    /// система сама перекрашивает под тему/подсветку строки меню.
    /// active: стрелки ⇄ (верхняя →, нижняя ←), paused: знак паузы ‖.
    static func makeMenuIcon(paused: Bool) -> NSImage {
        let size = NSSize(width: 18, height: 18)
        let image = NSImage(size: size)
        image.lockFocus()
        if let ctx = NSGraphicsContext.current?.cgContext {
            // глиф ~13×12 в центре 18×18, чтобы не лип к краям строки меню
            ctx.setStrokeColor(NSColor.black.cgColor)
            ctx.setLineWidth(1.8)
            ctx.setLineCap(.round)
            ctx.setLineJoin(.round)
            if paused {
                // ‖ — две вертикальные полосы
                for x: CGFloat in [6.6, 11.4] {
                    ctx.move(to: CGPoint(x: x, y: 4.5))
                    ctx.addLine(to: CGPoint(x: x, y: 13.5))
                }
            } else {
                // верхняя стрелка →
                ctx.move(to: CGPoint(x: 2.9, y: 12))
                ctx.addLine(to: CGPoint(x: 15.1, y: 12))
                ctx.addLine(to: CGPoint(x: 12.5, y: 14.6))
                ctx.move(to: CGPoint(x: 15.1, y: 12))
                ctx.addLine(to: CGPoint(x: 12.5, y: 9.4))
                // нижняя стрелка ←
                ctx.move(to: CGPoint(x: 15.1, y: 6))
                ctx.addLine(to: CGPoint(x: 2.9, y: 6))
                ctx.addLine(to: CGPoint(x: 5.5, y: 3.4))
                ctx.move(to: CGPoint(x: 2.9, y: 6))
                ctx.addLine(to: CGPoint(x: 5.5, y: 8.6))
            }
            ctx.strokePath()
        }
        image.unlockFocus()
        image.isTemplate = true
        return image
    }

    /// Иконка приложения (цветная — по HIG это правильно): градиент accent →
    /// #7C5CFF, белые стрелки-переключатель (порт MakeIcon). Используется
    /// в сайдбаре окна настроек и онбординге, НЕ в строке меню.
    static func makeIcon() -> NSImage {
        let size = NSSize(width: 18, height: 18)
        let image = NSImage(size: size)
        image.lockFocus()
        if let ctx = NSGraphicsContext.current?.cgContext {
            let rect = CGRect(x: 0.5, y: 0.5, width: 17, height: 17)
            let path = CGPath(roundedRect: rect, cornerWidth: 5, cornerHeight: 5, transform: nil)
            let colors = [UiTheme.shared.accent.cgColor, UiTheme.hex("#7C5CFF").cgColor]
            if let grad = CGGradient(colorsSpace: CGColorSpaceCreateDeviceRGB(),
                                     colors: colors as CFArray, locations: [0, 1]) {
                ctx.saveGState()
                ctx.addPath(path)
                ctx.clip()
                // 70°-градиент: диагональ
                ctx.drawLinearGradient(grad, start: CGPoint(x: 0, y: rect.height),
                                       end: CGPoint(x: rect.width, y: 0), options: [])
                ctx.restoreGState()
            }
            ctx.setStrokeColor(NSColor.white.cgColor)
            ctx.setLineWidth(1.6)
            ctx.setLineCap(.round)
            // верхняя стрелка →
            ctx.move(to: CGPoint(x: 4.5, y: 11))
            ctx.addLine(to: CGPoint(x: 12.5, y: 11))
            ctx.addLine(to: CGPoint(x: 10, y: 13.5))
            ctx.move(to: CGPoint(x: 12.5, y: 11))
            ctx.addLine(to: CGPoint(x: 10, y: 8.5))
            // нижняя стрелка ←
            ctx.move(to: CGPoint(x: 13.5, y: 7))
            ctx.addLine(to: CGPoint(x: 5.5, y: 7))
            ctx.addLine(to: CGPoint(x: 8, y: 4.5))
            ctx.move(to: CGPoint(x: 5.5, y: 7))
            ctx.addLine(to: CGPoint(x: 8, y: 9.5))
            ctx.strokePath()
        }
        image.unlockFocus()
        image.isTemplate = false
        return image
    }
}

// ---------------------------------------------------------------- поповер (SwiftUI)

/// Превью-оверрайды поповера для офскрин-UITest: карточка последней замены,
/// пауза, баннер разрешений, раскладка и карточка программы без настоящих прав
/// и без реальной замены. `nil` у поля — берётся живое значение движка
/// (кроме баннера: в превью он показывается только при `permsBanner == true`).
public struct StatusPopoverPreview {
    public var conversion: LastConversion?
    public var paused: Bool?
    public var permsBanner: Bool
    public var layoutLang: Int?
    public var appDisplayName: String?
    public var appBundleId: String?
    public var appExcluded: Bool

    public init(conversion: LastConversion? = nil, paused: Bool? = nil, permsBanner: Bool = false,
                layoutLang: Int? = nil, appDisplayName: String? = nil, appBundleId: String? = nil,
                appExcluded: Bool = false) {
        self.conversion = conversion
        self.paused = paused
        self.permsBanner = permsBanner
        self.layoutLang = layoutLang
        self.appDisplayName = appDisplayName
        self.appBundleId = appBundleId
        self.appExcluded = appExcluded
    }
}

/// Состояние поповера: перечитывается из движка при открытии и по `os.stateChanged`.
final class StatusPopoverModel: ObservableObject {
    let engine: Engine
    let preview: StatusPopoverPreview?

    @Published var paused = false
    @Published var lang = -1
    @Published var conversion: LastConversion?
    @Published var appKey = ""
    @Published var appDisplay = ""
    @Published var appExcluded = false
    @Published var appIcon: NSImage?
    @Published var needsPermissions = false
    @Published var now = Date()

    /// Перечитывать ли модель по уведомлениям движка (StatusItemService — только при открытом поповере).
    var shouldAutoRefresh: () -> Bool = { true }
    private var observers: [NSObjectProtocol] = []

    init(engine: Engine, preview: StatusPopoverPreview?) {
        self.engine = engine
        self.preview = preview
        refresh()
        let nc = NotificationCenter.default
        for name in ["os.stateChanged", "os.paused"] {
            observers.append(nc.addObserver(forName: Notification.Name(name), object: nil, queue: .main) { [weak self] _ in
                guard let self = self, self.shouldAutoRefresh() else { return }
                self.refresh()
            })
        }
    }

    deinit {
        for o in observers { NotificationCenter.default.removeObserver(o) }
    }

    var isPreview: Bool { preview != nil }

    func refresh() {
        now = Date()
        if let p = preview {
            paused = p.paused ?? engine.s.paused
            lang = p.layoutLang ?? Self.liveLang()
            conversion = p.conversion
            appDisplay = p.appDisplayName ?? ""
            appKey = appDisplay.lowercased()
            appExcluded = p.appExcluded
            appIcon = nil
            if !appDisplay.isEmpty {
                if let bid = p.appBundleId,
                   let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bid) {
                    appIcon = NSWorkspace.shared.icon(forFile: url.path)
                } else {
                    appIcon = NSWorkspace.shared.icon(for: UTType.application)
                }
            }
            needsPermissions = p.permsBanner
            return
        }
        paused = engine.s.paused
        lang = Self.liveLang()
        conversion = engine.lastConversion
        let pid = engine.lastExternalAppPid
        let key = engine.lastExternalAppName
        let ownPid = ProcessInfo.processInfo.processIdentifier
        // до первого внешнего окна (pid == 0) движок отдаёт имя своего процесса —
        // показываем пустое состояние, а не «openswitcher»
        let hasExternal = pid > 0 && pid != ownPid && !key.isEmpty
        appKey = hasExternal ? key : ""
        appDisplay = hasExternal ? engine.lastExternalAppDisplayName : ""
        appExcluded = hasExternal && engine.isLastExternalAppExcluded()
        appIcon = hasExternal ? NSRunningApplication(processIdentifier: pid)?.icon : nil
        let perms = engine.permissionsState()
        needsPermissions = !OnboardingAssessment.evaluate(
            location: AppInstallLocation.current(),
            accessibilityGranted: perms.accessibility,
            listenGranted: Permissions.listenEventGranted(),
            tapAlive: perms.tap
        ).allReady
    }

    /// Живой язык текущей системной раскладки: 0 — РУС, 1 — ENG, -1 — другой/неизвестен.
    static func liveLang() -> Int {
        LayoutService.refreshOnMain()
        guard let cur = LayoutService.currentLayout() else { return -1 }
        let probe = [KeyRec(KeyCodeMap.ansiCode(ofLatin: "f"), false, false)]
        return LanguageTables.langOf(LayoutService.render(cur, probe))
    }

    static func timeAgo(_ at: Date, now: Date) -> String {
        let sec = max(0, now.timeIntervalSince(at))
        if sec < 60 { return "только что" }
        let min = Int(sec / 60)
        if min < 60 { return "\(min) мин назад" }
        return "\(min / 60) ч назад"
    }
}

/// Поповер меню-бара (§24.5 п.1): ровно 4 блока (шапка, сегмент раскладки,
/// последняя замена, текущая программа) + условный баннер разрешений.
/// Без подвала и без кнопки выхода.
public struct StatusPopoverView: View {
    @ObservedObject var model: StatusPopoverModel
    @ObservedObject private var theme = ThemeEnv.shared
    /// Открыть настройки / онбординг: закрытие поповера и фокус — на стороне вызывающего.
    private let openSettings: () -> Void
    private let openOnboarding: () -> Void
    /// Действие карточки замены (откат, в словарь): вызывающий закрывает поповер,
    /// выполняет действие и страхует возврат фокуса.
    private let performExternal: (() -> Void) -> Void

    public static let width: CGFloat = 308

    private let ticker = Timer.publish(every: 30, on: .main, in: .common).autoconnect()

    /// Превью/UITest: собственная модель, открытие окон — no-op, действия карточки
    /// замены по умолчанию просто выполняются (в превью они не трогают движок).
    public init(engine: Engine, preview: StatusPopoverPreview? = nil,
                openSettings: @escaping () -> Void = {}, openOnboarding: @escaping () -> Void = {},
                performExternal: @escaping (() -> Void) -> Void = { $0() }) {
        _model = ObservedObject(wrappedValue: StatusPopoverModel(engine: engine, preview: preview))
        self.openSettings = openSettings
        self.openOnboarding = openOnboarding
        self.performExternal = performExternal
    }

    init(model: StatusPopoverModel, openSettings: @escaping () -> Void,
         openOnboarding: @escaping () -> Void, performExternal: @escaping (() -> Void) -> Void) {
        _model = ObservedObject(wrappedValue: model)
        self.openSettings = openSettings
        self.openOnboarding = openOnboarding
        self.performExternal = performExternal
    }

    private var engine: Engine { model.engine }

    public var body: some View {
        let t = theme.t
        VStack(alignment: .leading, spacing: 10) {
            header(t)
            if model.needsPermissions { permissionsBanner(t) }
            layoutSegment(t)
            conversionCard(t)
            appCard(t)
        }
        .padding(12)
        .frame(width: Self.width)
        .background(t.popoverBg)
        .onReceive(ticker) { model.now = $0 }
    }

    // (1) шапка
    private func header(_ t: ThemeColors) -> some View {
        HStack(spacing: 10) {
            ZStack {
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .fill(LinearGradient(colors: model.paused ? [t.paused1, t.paused2] : [t.hero1, t.hero2],
                                         startPoint: .topLeading, endPoint: .bottomTrailing))
                    .frame(width: 30, height: 30)
                Image(systemName: "arrow.left.arrow.right")
                    .font(.system(size: 12.5, weight: .bold))
                    .foregroundColor(.white)
            }
            VStack(alignment: .leading, spacing: 2) {
                Text("OpenSwitcher")
                    .font(.system(size: 13.5, weight: .bold))
                    .foregroundColor(t.text)
                HStack(spacing: 5) {
                    Circle()
                        .fill(model.paused ? t.warn : t.ok)
                        .frame(width: 7, height: 7)
                    Text(model.paused ? "На паузе" : "Работает")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundColor(model.paused ? t.warn : t.ok)
                }
            }
            Spacer(minLength: 6)
            ToggleButton(on: !model.paused) {
                if model.isPreview {
                    model.paused.toggle()
                } else {
                    engine.toggleAuto()
                    model.refresh()
                }
            }
            .help(model.paused ? "Включить автозамену" : "Поставить на паузу")
            GearButton {
                openSettings()
            }
        }
    }

    // (условно) баннер разрешений
    private func permissionsBanner(_ t: ThemeColors) -> some View {
        Button {
            if !model.isPreview { openOnboarding() }
        } label: {
            HStack(spacing: 8) {
                Image(systemName: "exclamationmark.triangle.fill")
                    .font(.system(size: 11.5))
                    .foregroundColor(t.warn)
                Text("Нужны системные разрешения →")
                    .font(.system(size: 12, weight: .medium))
                    .foregroundColor(t.text)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(t.warnSoft))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    // (2) сегмент раскладки (Apple Control Center pill)
    private func layoutSegment(_ t: ThemeColors) -> some View {
        HStack(spacing: 2) {
            segItem(t, lang: 0, name: "Русская", code: "RU")
            segItem(t, lang: 1, name: "English", code: "EN")
        }
        .padding(3)
        .background(Capsule().fill(t.segTrack))
    }

    private func segItem(_ t: ThemeColors, lang: Int, name: String, code: String) -> some View {
        let sel = model.lang == lang
        return HStack(spacing: 6) {
            Text(name)
                .font(.system(size: 12, weight: sel ? .semibold : .regular))
                .foregroundColor(sel ? t.text : t.dim)
            Text(code)
                .font(.system(size: 9.5, weight: .bold, design: .rounded))
                .foregroundColor(t.dim)
                .padding(.horizontal, 4)
                .padding(.vertical, 1)
                .background(RoundedRectangle(cornerRadius: 4).fill(t.chipBg))
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 6)
        .background(
            Capsule()
                .fill(sel ? t.segThumb : Color.clear)
                .shadow(color: sel ? t.segShadow : .clear,
                        radius: UiTheme.segShadowRadius, y: UiTheme.segShadowY)
        )
        .contentShape(Capsule())
        .onTapGesture {
            guard model.lang != lang else { return }
            model.lang = lang // мгновенный отклик; живое значение придёт по os.stateChanged
            if !model.isPreview { engine.switchLayoutExplicit(lang) }
        }
    }

    // (3) карточка последней замены
    private func conversionCard(_ t: ThemeColors) -> some View {
        Group {
            if let lc = model.conversion {
                VStack(alignment: .leading, spacing: 8) {
                    HStack(alignment: .firstTextBaseline) {
                        Text("Последняя замена")
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundColor(t.dim)
                        Spacer()
                        Text(StatusPopoverModel.timeAgo(lc.at, now: model.now))
                            .font(.system(size: 10.5))
                            .foregroundColor(t.dim)
                    }
                    Text("\(lc.from) → \(lc.to)")
                        .font(.system(size: 13.5, weight: .medium))
                        .foregroundColor(t.text)
                        .lineLimit(1)
                        .truncationMode(.middle)
                    let showUndo = lc.canUndo && !lc.undone
                    if showUndo || lc.wordToBan != nil || lc.undone {
                        HStack(spacing: 6) {
                            if showUndo {
                                PopoverPill(title: "↩ Вернуть") {
                                    guard !model.isPreview else { return }
                                    performExternal { engine.undoRecentFromUi() }
                                }
                            } else if lc.undone {
                                Text("Возвращено")
                                    .font(.system(size: 11))
                                    .foregroundColor(t.dim)
                            }
                            if lc.wordToBan != nil {
                                if lc.addedToStopList {
                                    PopoverPill(title: "✓ В словаре", disabled: true) {}
                                } else {
                                    PopoverPill(title: "+ В словарь") {
                                        guard !model.isPreview else { return }
                                        performExternal { engine.banRecentWordFromUi() }
                                    }
                                }
                            }
                            Spacer(minLength: 0)
                        }
                    }
                }
            } else {
                HStack {
                    Text("Последних замен пока нет")
                        .font(.system(size: 12))
                        .foregroundColor(t.dim)
                    Spacer(minLength: 0)
                }
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(t.popoverCard))
        .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(t.cardBorder, lineWidth: 1))
    }

    // (4) карточка текущей открытой программы
    private func appCard(_ t: ThemeColors) -> some View {
        HStack(spacing: 10) {
            Group {
                if let icon = model.appIcon, !model.appKey.isEmpty {
                    Image(nsImage: icon)
                        .resizable()
                        .interpolation(.high)
                } else {
                    ZStack {
                        RoundedRectangle(cornerRadius: 7, style: .continuous).fill(t.chipBg)
                        Image(systemName: "macwindow")
                            .font(.system(size: 13))
                            .foregroundColor(t.dim)
                    }
                }
            }
            .frame(width: 30, height: 30)
            if model.appKey.isEmpty {
                Text("Переключитесь в любое окно, чтобы управлять им здесь")
                    .font(.system(size: 11.5))
                    .foregroundColor(t.dim)
                    .fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 0)
            } else {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Автозамена в „\(model.appDisplay)“")
                        .font(.system(size: 12.5, weight: .semibold))
                        .foregroundColor(t.text)
                        .lineLimit(1)
                        .truncationMode(.middle)
                    Text(model.appExcluded ? "Отключено для этой программы" : "Сейчас открыто это окно")
                        .font(.system(size: 10.5))
                        .foregroundColor(t.dim)
                }
                Spacer(minLength: 6)
                ToggleButton(on: !model.appExcluded) {
                    if model.isPreview {
                        model.appExcluded.toggle()
                    } else {
                        engine.toggleLastExternalAppExclusion()
                        model.refresh()
                    }
                }
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(t.popoverCard))
        .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(t.cardBorder, lineWidth: 1))
    }
}

/// Кнопка-шестерёнка шапки поповера: закрывает поповер и открывает настройки.
struct GearButton: View {
    let action: () -> Void
    @ObservedObject private var theme = ThemeEnv.shared
    @State private var hover = false

    var body: some View {
        let t = theme.t
        Button(action: action) {
            Image(systemName: "gearshape")
                .font(.system(size: 14, weight: .medium))
                .foregroundColor(hover ? t.text : t.dim)
                .frame(width: 26, height: 26)
                .background(Circle().fill(hover ? t.rowHover : Color.clear))
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
        .help("Открыть настройки")
    }
}

/// Пилюля-действие карточки последней замены.
struct PopoverPill: View {
    let title: String
    var disabled: Bool = false
    let action: () -> Void
    @ObservedObject private var theme = ThemeEnv.shared
    @State private var hover = false

    var body: some View {
        let t = theme.t
        Button(action: action) {
            Text(title)
                .font(.system(size: 11.5, weight: .semibold))
                .foregroundColor(disabled ? t.dim : t.text)
                .padding(.horizontal, 11)
                .padding(.vertical, 5)
                .background(Capsule().fill(hover && !disabled ? t.rowHover : t.chipBg))
                .overlay(Capsule().strokeBorder(t.cardBorder, lineWidth: 1))
                .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .disabled(disabled)
        .onHover { hover = $0 }
    }
}
