import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// Иконка в строке меню + поповер UI v2 (§24.5 п.1). Иконка строки меню —
/// template-монохром по HIG (система красит под тему); цветной градиентный
/// squircle — в шапке поповера и в сайдбаре окна настроек (AppIconView).
///
/// Левый клик — toggle `NSPopover` (`StatusPopoverView`, 308 pt, `.transient`,
/// антидребезг 200 мс по `popoverDidClose`); правый — компактное меню.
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
    private var closedByAction = false
    private var observers: [NSObjectProtocol] = []
    private var buttonWindowObservers: [NSObjectProtocol] = []
    private var popoverWindowObservers: [NSObjectProtocol] = []

    public var settingsWindow: SettingsWindowController?

    public init(engine: Engine) {
        self.engine = engine
    }

    deinit {
        let nc = NotificationCenter.default
        for o in observers + buttonWindowObservers + popoverWindowObservers { nc.removeObserver(o) }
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
            dismiss: { [weak self] in
                // закрытие действием поповера (настройки, откат, словарь, разрешения):
                // фокусом дальше управляет само действие
                self?.closedByAction = true
                self?.closePopover()
            },
            openSettings: { [weak self] in self?.showSettings() }
        )
        let hc = NSHostingController(rootView: view)
        hc.sizingOptions = [.preferredContentSize] // высота поповера — по содержимому
        let pop = NSPopover()
        pop.behavior = .transient
        pop.animates = true
        pop.contentViewController = hc
        pop.delegate = self
        popover = pop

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
        if popover?.isShown == true { closePopover() }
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
        closedByAction = false
        popoverModel?.refresh()
        pop.appearance = NSAppearance(named: UiTheme.shared.isLight ? .aqua : .darkAqua)
        NSApp.activate(ignoringOtherApps: true)
        pop.show(relativeTo: button.bounds, of: button, preferredEdge: .minY)
        pop.contentViewController?.view.window?.makeKey()
        updateProtectedRects()
    }

    private func closePopover() {
        guard let pop = popover, pop.isShown else { return }
        pop.performClose(nil)
    }

    // ------------------------------------------------------------ NSPopoverDelegate

    public func popoverDidShow(_ notification: Notification) {
        observePopoverWindow()
        updateProtectedRects()
    }

    public func popoverDidClose(_ notification: Notification) {
        lastPopoverClose = CACurrentMediaTime()
        let nc = NotificationCenter.default
        for o in popoverWindowObservers { nc.removeObserver(o) }
        popoverWindowObservers.removeAll()
        updateProtectedRects() // остаётся только прямоугольник статус-кнопки
        // поповер закрыт повторным кликом по иконке / Esc, а своих окон нет —
        // возвращаем фокус программе, в которой работал пользователь
        let byAction = closedByAction
        closedByAction = false
        let hasOwnWindow = NSApp.windows.contains { $0.isVisible && $0.styleMask.contains(.titled) }
        if !byAction && NSApp.isActive && !hasOwnWindow {
            NSApp.hide(nil)
        }
    }

    // ------------------------------------------------------------ защищённые зоны (§24.4 п.4)

    /// Экранные AppKit-прямоугольники статус-кнопки и открытого поповера: клик по ним
    /// не ломает точку отката последней автозамены.
    private func updateProtectedRects() {
        var rects: [CGRect] = []
        if let w = item?.button?.window { rects.append(w.frame) }
        if let pop = popover, pop.isShown, let w = pop.contentViewController?.view.window {
            rects.append(w.frame)
        }
        engine.setProtectedUiRects(rects)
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
    }

    @objc public func showSettings() {
        if let w = settingsWindow {
            w.show()
            return
        }
        let w = SettingsWindowController(engine: engine)
        w.onClose = { [weak self] in self?.settingsWindow = nil }
        settingsWindow = w
        w.show()
    }

    /// Онбординг-окно: живой статус разрешений, инструкция и диагностика.
    @objc private func openOnboarding() {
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
        appKey = pid == ownPid ? "" : key
        appDisplay = engine.lastExternalAppDisplayName
        appExcluded = !appKey.isEmpty && engine.isLastExternalAppExcluded()
        appIcon = pid > 0 ? NSRunningApplication(processIdentifier: pid)?.icon : nil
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
    private let dismiss: () -> Void
    private let openSettings: () -> Void

    public static let width: CGFloat = 308

    private let ticker = Timer.publish(every: 30, on: .main, in: .common).autoconnect()

    /// Превью/UITest: собственная модель, действия закрытия и настроек — no-op.
    public init(engine: Engine, preview: StatusPopoverPreview? = nil,
                dismiss: @escaping () -> Void = {}, openSettings: @escaping () -> Void = {}) {
        _model = ObservedObject(wrappedValue: StatusPopoverModel(engine: engine, preview: preview))
        self.dismiss = dismiss
        self.openSettings = openSettings
    }

    init(model: StatusPopoverModel, dismiss: @escaping () -> Void, openSettings: @escaping () -> Void) {
        _model = ObservedObject(wrappedValue: model)
        self.dismiss = dismiss
        self.openSettings = openSettings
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
                dismiss()
                openSettings()
            }
        }
    }

    // (условно) баннер разрешений
    private func permissionsBanner(_ t: ThemeColors) -> some View {
        Button {
            dismiss()
            if !model.isPreview { OnboardingWindowController.show(engine: engine) }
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
                                    dismiss()
                                    if !model.isPreview { engine.undoRecentFromUi() }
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
                                        dismiss()
                                        if !model.isPreview { engine.banRecentWordFromUi() }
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
