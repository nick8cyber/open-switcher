import AppKit
import Combine
import SwiftUI
import UniformTypeIdentifiers

/// Окно настроек UI v2 (§24.5 п.2): 680×520 (минимум 660×480), сайдбар 180 pt
/// на 4 вкладки, мгновенное автосохранение с индикатором «✓ Сохранено».
/// Без футера «Сбросить / Сохранить», без isDirty и без модалки при закрытии.
public final class SettingsWindowController: NSWindowController, NSWindowDelegate {
    private let engine: Engine
    private let uiModel: SettingsUiModel = SettingsUiModel()
    private var keyMonitor: Any?
    private var themeSub: AnyCancellable?
    private var observers: [NSObjectProtocol] = []
    public var onClose: (() -> Void)?

    public static let defaultSize = NSSize(width: 680, height: 520)
    public static let minSize = NSSize(width: 660, height: 480)

    public init(engine: Engine) {
        self.engine = engine
        let m = uiModel
        let contentRect = NSRect(origin: .zero, size: Self.defaultSize)
        let style: NSWindow.StyleMask = [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView]
        let window = NSWindow(contentRect: contentRect, styleMask: style,
                              backing: .buffered, defer: false)
        window.title = "OpenSwitcher"
        window.titlebarAppearsTransparent = true
        window.titleVisibility = .hidden
        window.isMovableByWindowBackground = true
        window.backgroundColor = .clear
        window.contentMinSize = Self.minSize
        super.init(window: window)
        window.delegate = self
        m.attach(engine)
        let vc = NSHostingController(rootView: SettingsRoot(engine: engine, model: m))
        vc.sizingOptions = [] // иначе hosting controller жмёт окно к fitting-минимуму
        vc.preferredContentSize = Self.defaultSize
        self.contentViewController = vc
        vc.view.wantsLayer = true
        window.setContentSize(Self.defaultSize)
        window.center()
        engine.uiSettingsActive = true
        installEscMonitor()
        syncAppearance()
        // смена темы (выбор в настройках, системная тема, сброс к заводским):
        // objectWillChange приходит до перерисовки — appearance догоняем на следующем тике
        themeSub = ThemeEnv.shared.objectWillChange.sink { [weak self] _ in
            DispatchQueue.main.async { self?.syncAppearance() }
        }
        let nc = NotificationCenter.default
        for name in ["os.stateChanged", "os.paused"] {
            observers.append(nc.addObserver(forName: Notification.Name(name), object: nil, queue: .main) { [weak self] _ in
                self?.syncAppearance()
            })
        }
    }

    public required init?(coder: NSCoder) { fatalError() }

    deinit {
        for o in observers { NotificationCenter.default.removeObserver(o) }
    }

    /// Оформление окна (светофоры, системные контролы, поля) — по выбранной теме.
    private func syncAppearance() {
        let name: NSAppearance.Name = UiTheme.shared.isLight ? .aqua : .darkAqua
        if window?.appearance?.name != name { window?.appearance = NSAppearance(named: name) }
    }

    public func show() {
        syncAppearance()
        window?.makeKeyAndOrderFront(nil)
        if let f = window?.frame {
            engine.logLine(String(format: "settings show: %.0fx%.0f", f.width, f.height))
        }
        NSApp.activate(ignoringOtherApps: true)
        engine.uiSettingsActive = true
        uiModel.reload()
    }

    /// Esc (вне активного захвата хоткея) закрывает окно сразу, без диалога.
    /// Локальный монитор ловит Esc и из текстовых полей (field editor его не отдаёт
    /// по цепочке респондеров); во время захвата хоткея событие уходит в
    /// HotkeyNsView.keyDown и отменяет захват.
    private func installEscMonitor() {
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] ev in
            guard let self = self, let w = self.window, ev.window === w, ev.keyCode == 53 else { return ev }
            if let hk = w.firstResponder as? HotkeyBox.HotkeyNsView, hk.capturing { return ev }
            w.close()
            return nil
        }
    }

    public func windowWillClose(_ notification: Notification) {
        uiModel.flushSave()
        if let m = keyMonitor {
            NSEvent.removeMonitor(m)
            keyMonitor = nil
        }
        engine.uiSettingsActive = false
        engine.sandboxFocused = false
        themeSub = nil
        for o in observers { NotificationCenter.default.removeObserver(o) }
        observers.removeAll()
        // окно закрывается — освобождаем ссылку в статус-айтеме через замыкание
        onClose?()
    }
}

// ---------------------------------------------------------------- SwiftUI

/// SwiftUI-обёртка палитры: NSColor -> Color на каждый доступ.
public struct ThemeColors {
    var bg: Color { Color(nsColor: UiTheme.shared.bg) }
    var sidebarBg: Color { Color(nsColor: UiTheme.shared.sidebarBg) }
    var card: Color { Color(nsColor: UiTheme.shared.card) }
    var cardBorder: Color { Color(nsColor: UiTheme.shared.cardBorder) }
    var input: Color { Color(nsColor: UiTheme.shared.input) }
    var inputBorder: Color { Color(nsColor: UiTheme.shared.inputBorder) }
    var chipBg: Color { Color(nsColor: UiTheme.shared.chipBg) }
    var text: Color { Color(nsColor: UiTheme.shared.text) }
    var dim: Color { Color(nsColor: UiTheme.shared.dim) }
    var accent: Color { Color(nsColor: UiTheme.shared.accent) }
    var accentHover: Color { Color(nsColor: UiTheme.shared.accentHover) }
    var accentPressed: Color { Color(nsColor: UiTheme.shared.accentPressed) }
    /// Заливка акцентных кнопок: в тёмной теме accent (#628FFF) даёт белый текст
    /// всего 3:1 — берём более тёмный accentPressed
    var buttonAccent: Color { UiTheme.shared.isLight ? accent : accentPressed }
    var accentSoft: Color { Color(nsColor: UiTheme.shared.accentSoft) }
    var hero1: Color { Color(nsColor: UiTheme.shared.hero1) }
    var hero2: Color { Color(nsColor: UiTheme.shared.hero2) }
    var paused1: Color { Color(nsColor: UiTheme.shared.paused1) }
    var paused2: Color { Color(nsColor: UiTheme.shared.paused2) }
    var ok: Color { Color(nsColor: UiTheme.shared.ok) }
    var warn: Color { Color(nsColor: UiTheme.shared.warn) }
    var danger: Color { Color(nsColor: UiTheme.shared.danger) }
    var trackOff: Color { Color(nsColor: UiTheme.shared.trackOff) }
    var rowHover: Color { Color(nsColor: UiTheme.shared.rowHover) }
    var segTrack: Color { Color(nsColor: UiTheme.shared.segTrack) }
    var segThumb: Color { Color(nsColor: UiTheme.shared.segThumb) }
    var segShadow: Color { Color(nsColor: UiTheme.shared.segShadow) }
    var popoverBg: Color { Color(nsColor: UiTheme.shared.popoverBg) }
    var popoverCard: Color { Color(nsColor: UiTheme.shared.popoverCard) }
    var warnSoft: Color { Color(nsColor: UiTheme.shared.warnSoft) }
}

public final class ThemeEnv: ObservableObject {
    public static let shared = ThemeEnv()
    public var t: ThemeColors { ThemeColors() }
    public func refresh() { objectWillChange.send() }
}

public struct SettingsRoot: View {
    let engine: Engine
    @ObservedObject private var theme = ThemeEnv.shared
    @State private var page = 0
    @ObservedObject var model: SettingsUiModel

    static let pages = ["Основное", "Клавиши", "Словарь и программы", "Система"]

    public init(engine: Engine, initialPage: Int = 0) {
        self.engine = engine
        _page = State(initialValue: max(0, min(initialPage, Self.pages.count - 1)))
        let m = SettingsUiModel()
        m.attach(engine)
        _model = ObservedObject(wrappedValue: m)
    }
    public init(engine: Engine, model: SettingsUiModel, initialPage: Int = 0) {
        self.engine = engine
        _page = State(initialValue: max(0, min(initialPage, Self.pages.count - 1)))
        _model = ObservedObject(wrappedValue: model)
    }

    public var body: some View {
        let t = theme.t
        HStack(spacing: 0) {
            Sidebar(page: $page)
                .frame(width: 180)
            Rectangle().fill(t.cardBorder).frame(width: 1)
            VStack(spacing: 0) {
                HStack(alignment: .center) {
                    Text(Self.pages[page])
                        .font(.system(size: 17, weight: .bold))
                        .foregroundColor(t.text)
                    Spacer()
                    SaveIndicator(state: model.saveState)
                }
                .padding(.horizontal, 20)
                .padding(.top, 18)
                .padding(.bottom, 10)
                ScrollView {
                    VStack(alignment: .leading, spacing: 12) {
                        switch page {
                        case 0: MainPage(engine: engine, model: model)
                        case 1: KeysPage(engine: engine, model: model)
                        case 2: DictionaryPage(engine: engine, model: model)
                        default: SystemPage(engine: engine, model: model)
                        }
                    }
                    .padding(.horizontal, 20)
                    .padding(.bottom, 20)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(t.bg)
        }
        .ignoresSafeArea(.container, edges: .top) // fullSizeContentView: сайдбар под светофорами
        .frame(minWidth: SettingsWindowController.minSize.width,
               minHeight: SettingsWindowController.minSize.height)
        .onAppear { model.reload() }
        .onReceive(NotificationCenter.default.publisher(for: Notification.Name("os.stateChanged"))) { _ in
            model.reload()
        }
        .onReceive(NotificationCenter.default.publisher(for: Notification.Name("os.paused"))) { _ in
            model.reload()
        }
    }
}

/// «✓ Сохранено» (~1.5 с) в правом верхнем углу.
struct SaveIndicator: View {
    let state: SettingsUiModel.SaveState
    @ObservedObject private var theme = ThemeEnv.shared

    var body: some View {
        let t = theme.t
        Group {
            switch state {
            case .saved:
                Text("✓ Сохранено")
                    .foregroundColor(t.ok)
            case .failed:
                Text("Не удалось сохранить")
                    .foregroundColor(t.danger)
            case .idle:
                Text(" ")
            }
        }
        .font(.system(size: 11.5, weight: .medium))
        .animation(.easeInOut(duration: 0.2), value: state)
    }
}

struct AppIconView: NSViewRepresentable {
    /// Градиент иконки зависит от акцента темы — перерисовываем при её смене.
    @ObservedObject private var theme = ThemeEnv.shared

    func makeNSView(context: Context) -> NSImageView {
        let iv = NSImageView()
        iv.image = StatusItemService.makeIcon()
        iv.imageScaling = .scaleProportionallyUpOrDown
        return iv
    }
    func updateNSView(_ nsView: NSImageView, context: Context) {
        _ = theme.t
        nsView.image = StatusItemService.makeIcon()
    }
}

struct Sidebar: View {
    @Binding var page: Int
    @ObservedObject private var theme = ThemeEnv.shared

    static let symbols = ["slider.horizontal.3", "keyboard", "text.book.closed", "gearshape"]

    var body: some View {
        let t = theme.t
        VStack(alignment: .leading, spacing: 2) {
            HStack(spacing: 8) {
                AppIconView().frame(width: 20, height: 20)
                Text("OpenSwitcher")
                    .font(.system(size: 13, weight: .bold))
                    .foregroundColor(t.text)
            }
            .padding(.horizontal, 10)
            .padding(.bottom, 12)
            ForEach(0..<SettingsRoot.pages.count, id: \.self) { i in
                SidebarRow(title: SettingsRoot.pages[i], symbol: Self.symbols[i], selected: page == i) {
                    page = i
                }
            }
            Spacer()
            Text("Версия 1.4.2")
                .font(.system(size: 10.5))
                .foregroundColor(t.dim)
                .padding(.horizontal, 10)
                .padding(.bottom, 14)
        }
        .padding(.top, 44) // зона светофоров macOS
        .padding(.horizontal, 6)
        .frame(maxHeight: .infinity, alignment: .top)
        .background(t.sidebarBg)
    }
}

struct SidebarRow: View {
    let title: String
    let symbol: String
    let selected: Bool
    let action: () -> Void
    @ObservedObject private var theme = ThemeEnv.shared
    @State private var hover = false

    var body: some View {
        let t = theme.t
        Button(action: action) {
            HStack(spacing: 7) {
                Image(systemName: symbol)
                    .font(.system(size: 12, weight: .medium))
                    .foregroundColor(selected ? t.accent : t.dim)
                    .frame(width: 17)
                Text(title)
                    .font(.system(size: 12, weight: selected ? .semibold : .regular))
                    .lineLimit(1)
                    .minimumScaleFactor(0.8)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 7)
            .background(RoundedRectangle(cornerRadius: 8)
                .fill(selected ? t.accentSoft : (hover ? t.rowHover : .clear)))
            .foregroundColor(selected ? t.text : t.dim)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
    }
}

struct PageCard<Content: View>: View {
    let content: Content
    @ObservedObject private var theme = ThemeEnv.shared

    init(@ViewBuilder content: () -> Content) { self.content = content() }

    var body: some View {
        let t = theme.t
        VStack(alignment: .leading, spacing: 0) { content }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.vertical, 4)
            .background(RoundedRectangle(cornerRadius: 12).fill(t.card))
            .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(t.cardBorder, lineWidth: 1))
    }
}

/// Подзаголовок секции над карточкой.
struct SectionTitle: View {
    let title: String
    var sub: String? = nil
    @ObservedObject private var theme = ThemeEnv.shared
    var body: some View {
        let t = theme.t
        VStack(alignment: .leading, spacing: 2) {
            Text(title).font(.system(size: 12.5, weight: .semibold)).foregroundColor(t.text)
            if let s = sub {
                Text(s).font(.system(size: 10.5)).foregroundColor(t.dim)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(.horizontal, 4)
        .padding(.top, 4)
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

struct Row<Trailing: View>: View {
    let title: String
    let sub: String?
    @ViewBuilder var trailing: () -> Trailing
    @ObservedObject private var theme = ThemeEnv.shared

    init(title: String, sub: String?, @ViewBuilder trailing: @escaping () -> Trailing = { EmptyView() }) {
        self.title = title
        self.sub = sub
        self.trailing = trailing
    }

    var body: some View {
        let t = theme.t
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.system(size: 12.5)).foregroundColor(t.text)
                    .fixedSize(horizontal: false, vertical: true)
                if let s = sub {
                    Text(s).font(.system(size: 10.5)).foregroundColor(t.dim)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            Spacer(minLength: 12)
            trailing()
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 9)
    }
}

/// Тумблер (порт ToggleSwitch).
struct ToggleButton: View {
    let on: Bool
    var label: String = ""
    var danger: Bool = false
    var labelColor: Color? = nil
    var disabled: Bool = false
    let action: () -> Void
    @ObservedObject private var theme = ThemeEnv.shared

    var body: some View {
        let t = theme.t
        HStack(spacing: 8) {
            if !label.isEmpty {
                Text(label)
                    .font(.system(size: 11, weight: .medium))
                    .foregroundColor(labelColor ?? (danger ? t.danger : (on ? t.accent : t.dim)))
            }
            ZStack {
                Capsule().fill(on ? t.accent : t.trackOff)
                    .frame(width: 38, height: 22)
                Circle().fill(.white)
                    .frame(width: 18, height: 18)
                    .shadow(color: .black.opacity(0.2), radius: 1, y: 0.5)
                    .offset(x: on ? 8 : -8)
                    .animation(.easeInOut(duration: 0.15), value: on)
            }
        }
        .opacity(disabled ? 0.4 : 1)
        .contentShape(Rectangle())
        .onTapGesture { if !disabled { action() } }
        .accessibilityElement(children: .ignore)
        .accessibilityAddTraits(.isButton)
        .accessibilityValue(on ? "включено" : "выключено")
    }
}

/// Сегментированный выбор (порт ChoiceSeg): приподнятая таблетка с мягкой тенью
/// на утопленной дорожке, без синей обводки выбранного варианта (§24.5 п.2).
struct ChoiceSeg: View {
    let items: [String]
    @Binding var index: Int
    @ObservedObject private var theme = ThemeEnv.shared

    var body: some View {
        let t = theme.t
        HStack(spacing: 2) {
            ForEach(0..<items.count, id: \.self) { i in
                let sel = index == i
                Text(items[i])
                    .font(.system(size: 11, weight: sel ? .semibold : .regular))
                    .lineLimit(1)
                    .padding(.horizontal, 12)
                    .padding(.vertical, 5)
                    .background(
                        RoundedRectangle(cornerRadius: UiTheme.segThumbRadius)
                            .fill(sel ? t.segThumb : Color.clear)
                            .shadow(color: sel ? t.segShadow : .clear,
                                    radius: UiTheme.segShadowRadius, y: UiTheme.segShadowY)
                    )
                    .foregroundColor(sel ? t.text : t.dim)
                    .contentShape(Rectangle())
                    .onTapGesture { if index != i { index = i } }
            }
        }
        .padding(2)
        .background(RoundedRectangle(cornerRadius: UiTheme.segTrackRadius).fill(t.segTrack))
        .fixedSize()
    }
}

/// Кнопка (порт RoundedButton): обычная, акцентная (accent) или опасная (danger).
struct AccentButton: View {
    let title: String
    var accent: Bool
    var danger: Bool = false
    var compact: Bool = false
    let action: () -> Void
    @ObservedObject private var theme = ThemeEnv.shared
    @State private var hover = false

    var body: some View {
        let t = theme.t
        // настоящий Button, а не Text+onTapGesture: клик не теряется, работает
        // с клавиатуры и не съедается соседними жестами
        Button(action: action) {
            Text(title)
                .font(.system(size: compact ? 11.5 : 12, weight: .semibold))
                .lineLimit(1)
                .padding(.horizontal, compact ? 12 : 16)
                .padding(.vertical, compact ? 5 : 7)
                .background(
                    Group {
                        if danger {
                            RoundedRectangle(cornerRadius: 8)
                                .fill(t.danger.opacity(hover ? 0.9 : 1))
                        } else if accent {
                            RoundedRectangle(cornerRadius: 8)
                                .fill(hover ? t.accentHover : t.buttonAccent)
                        } else {
                            RoundedRectangle(cornerRadius: 8)
                                .fill(hover ? t.rowHover : t.chipBg)
                        }
                    }
                )
                .overlay(RoundedRectangle(cornerRadius: 8)
                    .strokeBorder((accent || danger) ? Color.clear : t.cardBorder, lineWidth: 1))
                .foregroundColor((accent || danger) ? .white : t.text)
                .contentShape(RoundedRectangle(cornerRadius: 8))
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
    }
}

/// Тег-чип с крестиком удаления.
struct TagChip: View {
    let title: String
    let onRemove: () -> Void
    @ObservedObject private var theme = ThemeEnv.shared
    @State private var hover = false

    var body: some View {
        let t = theme.t
        HStack(spacing: 5) {
            Text(title)
                .font(.system(size: 11.5))
                .foregroundColor(t.text)
                .lineLimit(1)
            Button(action: onRemove) {
                Image(systemName: "xmark")
                    .font(.system(size: 8.5, weight: .bold))
                    .foregroundColor(hover ? t.danger : t.dim)
                    .frame(width: 14, height: 14)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .onHover { hover = $0 }
            .help("Убрать «\(title)»")
        }
        .padding(.leading, 10)
        .padding(.trailing, 6)
        .padding(.vertical, 4)
        .background(Capsule().fill(t.chipBg))
        .overlay(Capsule().strokeBorder(t.cardBorder, lineWidth: 1))
    }
}

/// Перенос тегов-чипов по строкам (Layout, macOS 13+).
struct FlowLayout: Layout {
    var spacing: CGFloat = 6
    var lineSpacing: CGFloat = 6

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let maxW = proposal.width ?? 10_000
        var x: CGFloat = 0, y: CGFloat = 0, lineH: CGFloat = 0, widest: CGFloat = 0
        for v in subviews {
            let s = v.sizeThatFits(.unspecified)
            if x > 0 && x + s.width > maxW {
                x = 0
                y += lineH + lineSpacing
                lineH = 0
            }
            x += s.width + spacing
            lineH = max(lineH, s.height)
            widest = max(widest, x - spacing)
        }
        return CGSize(width: proposal.width ?? widest, height: y + lineH)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        var x = bounds.minX, y = bounds.minY, lineH: CGFloat = 0
        for v in subviews {
            let s = v.sizeThatFits(.unspecified)
            if x > bounds.minX && x + s.width > bounds.maxX {
                x = bounds.minX
                y += lineH + lineSpacing
                lineH = 0
            }
            v.place(at: CGPoint(x: x, y: y), proposal: ProposedViewSize(s))
            x += s.width + spacing
            lineH = max(lineH, s.height)
        }
    }
}

/// Подпись хоткея в стиле macOS: ⌃⌥⇧⌘ + клавиша.
func hotkeyLabel(vk: Int, mods: Int) -> String {
    if vk == 0 { return "Не задано" }
    var s = ""
    if mods & HK.CTRL != 0 { s += "⌃" }
    if mods & HK.ALT != 0 { s += "⌥" }
    if mods & HK.SHIFT != 0 { s += "⇧" }
    if mods & HK.CMD != 0 { s += "⌘" }
    let key: String
    switch vk {
    case KeyCodeMap.leftShift: key = "Левый ⇧"
    case KeyCodeMap.rightShift: key = "Правый ⇧"
    case KeyCodeMap.capsLock: key = "⇪ Caps Lock"
    case KeyCodeMap.space: key = "Пробел"
    case KeyCodeMap.enter: key = "↩"
    case KeyCodeMap.backspace: key = "⌫"
    case KeyCodeMap.tab: key = "⇥"
    default: key = KeyCodeMap.name(of: vk)
    }
    return s.isEmpty ? key : s + " " + key
}

/// Поле захвата хоткея в виде кейкапа: клик — захват, Backspace — очистить, Esc — отмена.
struct HotkeyBox: NSViewRepresentable {
    @Binding var vk: Int
    @Binding var mods: Int
    /// Кейкап рисуется цветами UiTheme в draw(_:) — подписка перерисовывает его при смене темы.
    @ObservedObject private var theme = ThemeEnv.shared

    init(vk: Binding<Int>, mods: Binding<Int>) {
        _vk = vk
        _mods = mods
    }

    func makeNSView(context: Context) -> HotkeyNsView {
        let v = HotkeyNsView()
        v.onSet = { vk, mods in
            self.vk = vk; self.mods = mods
        }
        return v
    }

    func updateNSView(_ nsView: HotkeyNsView, context: Context) {
        _ = theme.t
        nsView.onSet = { vk, mods in
            self.vk = vk; self.mods = mods
        }
        // захват и текст ошибки не трогаем: программная синхронизация модели
        // (os.stateChanged) не должна сбрасывать активный захват
        if nsView.displayVk != vk || nsView.displayMods != mods {
            nsView.displayVk = vk
            nsView.displayMods = mods
        }
        nsView.needsDisplay = true
    }

    final class HotkeyNsView: NSView {
        var onSet: ((Int, Int) -> Void)?
        var displayVk = 0
        var displayMods = 0
        var capturing = false
        var errorText: String? = nil

        override func draw(_ dirtyRect: NSRect) {
            let t = UiTheme.shared
            // кейкап: «подошва» на 1.5 pt ниже лицевой грани
            let r = bounds.insetBy(dx: 0.5, dy: 0.5)
            let base = NSBezierPath(roundedRect: r, xRadius: 6, yRadius: 6)
            (capturing ? t.accent : t.inputBorder).setFill()
            base.fill()
            let face = NSRect(x: r.minX, y: r.minY + 1.5, width: r.width, height: r.height - 1.5)
            let facePath = NSBezierPath(roundedRect: face.insetBy(dx: capturing ? 1 : 0.5, dy: capturing ? 1 : 0.5),
                                        xRadius: 5.5, yRadius: 5.5)
            (capturing ? t.accentSoft : t.input).setFill()
            facePath.fill()

            let text: String
            let color: NSColor
            if let err = errorText {
                text = err
                color = t.danger
            } else if capturing {
                text = "Нажмите сочетание…"
                color = t.accent
            } else {
                text = hotkeyLabel(vk: displayVk, mods: displayMods)
                color = displayVk == 0 ? t.dim : t.text
            }
            let font = NSFont.systemFont(ofSize: 11.5, weight: displayVk == 0 ? .regular : .medium)
            let attr: [NSAttributedString.Key: Any] = [.font: font, .foregroundColor: color]
            let size = (text as NSString).size(withAttributes: attr)
            (text as NSString).draw(at: NSPoint(x: face.midX - size.width / 2,
                                                y: face.midY - size.height / 2),
                                     withAttributes: attr)
        }

        override func mouseDown(with event: NSEvent) {
            capturing = true
            errorText = nil
            needsDisplay = true
            window?.makeFirstResponder(self)
        }

        override var acceptsFirstResponder: Bool { true }
        override var mouseDownCanMoveWindow: Bool { false }

        // Shift/Caps приходят как flagsChanged, а не keyDown — но именно они
        // дефолтные тап-клавиши раскладки, их надо уметь захватывать
        override func flagsChanged(with event: NSEvent) {
            guard capturing else { return }
            let code = Int(event.keyCode)
            guard code == KeyCodeMap.leftShift || code == KeyCodeMap.rightShift
                || code == KeyCodeMap.capsLock else { return }
            let m = event.modifierFlags
            let otherMods = m.contains(.control) || m.contains(.option) || m.contains(.command)
            guard !otherMods else { return }
            capturing = false
            errorText = nil
            onSet?(code, 0)
            needsDisplay = true
        }

        override func keyDown(with event: NSEvent) {
            guard capturing else { return }
            let code = Int(event.keyCode)
            errorText = nil
            if event.keyCode == 53 { // Esc — отмена захвата
                capturing = false
                needsDisplay = true
                return
            }
            if event.keyCode == KeyCodeMap.backspace {
                let m = event.modifierFlags.intersection([.control, .option, .command, .shift])
                if m.isEmpty { // голый Backspace очищает, как в оригинале
                    capturing = false
                    onSet?(0, 0)
                    needsDisplay = true
                }
                return
            }
            if KeyCodeMap.isModifier(code) { return }
            var mods = 0
            if event.modifierFlags.contains(.control) { mods |= HK.CTRL }
            if event.modifierFlags.contains(.option) { mods |= HK.ALT }
            if event.modifierFlags.contains(.command) { mods |= HK.CMD }
            if event.modifierFlags.contains(.shift) { mods |= HK.SHIFT }
            // буквам/цифрам/пробелу нужен Ctrl/Alt/Cmd (Shift не считается), как в оригинале
            let needsMod = KeyCodeMap.letters[code] != nil || KeyCodeMap.digits.contains(code)
                || code == KeyCodeMap.space
            if needsMod && (mods & (HK.CTRL | HK.ALT | HK.CMD)) == 0 {
                NSSound.beep()
                errorText = "Нужен ⌃, ⌥ или ⌘"
                needsDisplay = true
                return
            }
            capturing = false
            errorText = nil
            onSet?(code, mods)
            needsDisplay = true
        }

        override func resignFirstResponder() -> Bool {
            capturing = false
            errorText = nil
            needsDisplay = true
            return true
        }
    }
}

/// Строка хоткея: кейкап + кнопка «×» очистки.
struct HotkeyRow: View {
    let title: String
    let sub: String?
    @Binding var vk: Int
    @Binding var mods: Int
    @ObservedObject private var theme = ThemeEnv.shared

    var body: some View {
        let t = theme.t
        Row(title: title, sub: sub) {
            HStack(spacing: 6) {
                HotkeyBox(vk: $vk, mods: $mods)
                    .frame(width: 150, height: 26)
                Button {
                    vk = 0
                    mods = 0
                } label: {
                    Image(systemName: "xmark.circle.fill")
                        .font(.system(size: 13))
                        .foregroundColor(t.dim)
                        .frame(width: 18, height: 18)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .opacity(vk == 0 ? 0 : 1)
                .disabled(vk == 0)
                .help("Очистить сочетание")
            }
        }
    }
}

struct DarkTextField: NSViewRepresentable {
    @Binding var text: String
    var placeholder: String = ""
    var onFocused: ((Bool) -> Void)?
    var onSubmit: (() -> Void)?
    /// Цвета поля задаются в applyTheme — подписка перекрашивает его при смене темы.
    @ObservedObject private var theme = ThemeEnv.shared

    init(text: Binding<String>, placeholder: String = "", onFocused: ((Bool) -> Void)? = nil,
         onSubmit: (() -> Void)? = nil) {
        _text = text
        self.placeholder = placeholder
        self.onFocused = onFocused
        self.onSubmit = onSubmit
    }

    /// Фокус сообщается уже в момент получения фокуса (клик / Tab), а не по первому
    /// введённому символу — иначе первую букву в песочнице успевает обработать движок.
    final class FocusTextField: NSTextField {
        var onFocused: ((Bool) -> Void)?

        override func becomeFirstResponder() -> Bool {
            let ok = super.becomeFirstResponder()
            if ok { onFocused?(true) }
            return ok
        }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if window == nil { onFocused?(false) }
        }
    }

    func makeNSView(context: Context) -> FocusTextField {
        let tf = FocusTextField()
        let coordinator = context.coordinator
        tf.onFocused = { [weak coordinator] in coordinator?.parent.onFocused?($0) }
        tf.placeholderString = placeholder
        tf.font = .systemFont(ofSize: 12)
        tf.usesSingleLineMode = true
        tf.lineBreakMode = .byTruncatingTail
        tf.cell?.isScrollable = true
        tf.delegate = context.coordinator
        applyTheme(tf)
        return tf
    }

    func updateNSView(_ tf: FocusTextField, context: Context) {
        _ = theme.t
        context.coordinator.parent = self
        // перезапись только при реальном расхождении: перечитывание модели по
        // os.stateChanged не трогает недописанный текст
        if tf.stringValue != text { tf.stringValue = text }
        applyTheme(tf)
    }

    /// Тема применяется явно — поле не зависит от системного оформления.
    /// Фон и рамку рисует обёртка InputField.
    private func applyTheme(_ tf: NSTextField) {
        let t = UiTheme.shared
        tf.drawsBackground = false
        tf.textColor = t.text
        tf.isBordered = false
        tf.isBezeled = false
        tf.focusRingType = .none
        tf.appearance = NSAppearance(named: t.isLight ? .aqua : .darkAqua)
        if !placeholder.isEmpty {
            tf.placeholderAttributedString = NSAttributedString(string: placeholder, attributes: [
                .foregroundColor: t.dim,
                .font: NSFont.systemFont(ofSize: 12),
            ])
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator(self) }

    final class Coordinator: NSObject, NSTextFieldDelegate {
        var parent: DarkTextField
        init(_ p: DarkTextField) { parent = p }
        func controlTextDidChange(_ obj: Notification) {
            if let tf = obj.object as? NSTextField { parent.text = tf.stringValue }
        }
        func controlTextDidBeginEditing(_ obj: Notification) {
            parent.onFocused?(true)
        }
        func controlTextDidEndEditing(_ obj: Notification) {
            parent.onFocused?(false)
        }
        func control(_ control: NSControl, textView: NSTextView, doCommandBy sel: Selector) -> Bool {
            if sel == #selector(NSResponder.insertNewline(_:)), let submit = parent.onSubmit {
                submit()
                return true
            }
            return false
        }
    }
}

/// Поле ввода в стиле карточек: рамка и фон SwiftUI, текст по центру по вертикали.
struct InputField: View {
    @Binding var text: String
    var placeholder: String = ""
    var onFocused: ((Bool) -> Void)?
    var onSubmit: (() -> Void)?
    @ObservedObject private var theme = ThemeEnv.shared

    var body: some View {
        let t = theme.t
        DarkTextField(text: $text, placeholder: placeholder, onFocused: onFocused, onSubmit: onSubmit)
            .padding(.horizontal, 8)
            .frame(height: 28)
            .background(RoundedRectangle(cornerRadius: 7).fill(t.input))
            .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(t.inputBorder, lineWidth: 1))
    }
}

// ---------------------------------------------------------------- модель

/// Модель окна настроек с мгновенным автосохранением (§24.5 п.2).
/// Каждое изменение поля настроек планирует одно сохранение на следующий тик main
/// (несколько полей одной правки — например, vk+mods хоткея — склеиваются в одну запись).
/// Перечитывание из движка (`reload`) идёт под `isReloading` и не автосохраняет.
public final class SettingsUiModel: ObservableObject {
    public enum SaveState: Equatable { case idle, saved, failed }

    private weak var engine: Engine?
    public private(set) var isReloading = false
    private var savePending = false
    private var flashToken = 0

    @Published var autoConvert = true { didSet { touch() } }
    @Published var fixOnEnter = true { didSet { touch() } }
    @Published var lockAuto = true { didSet { touch() } }
    @Published var sensIndex = 1 { didSet { touch() } }
    @Published var showPopup = true { didSet { touch() } }

    @Published var hkRuVk = 0 { didSet { touch() } }
    @Published var hkRuMods = 0 { didSet { touch() } }
    @Published var hkEnVk = 0 { didSet { touch() } }
    @Published var hkEnMods = 0 { didSet { touch() } }
    @Published var hkWordVk = 0 { didSet { touch() } }
    @Published var hkWordMods = 0 { didSet { touch() } }
    @Published var hkSelVk = 0 { didSet { touch() } }
    @Published var hkSelMods = 0 { didSet { touch() } }
    @Published var hkUndoVk = 0 { didSet { touch() } }
    @Published var hkUndoMods = 0 { didSet { touch() } }
    @Published var hkAutoVk = 0 { didSet { touch() } }
    @Published var hkAutoMods = 0 { didSet { touch() } }
    @Published var hkPasteVk = 0 { didSet { touch() } }
    @Published var hkPasteMods = 0 { didSet { touch() } }
    @Published var optionFlip = true { didSet { touch() } }
    @Published var doubleShift = true { didSet { touch() } }
    @Published var shiftShiftToggle = false { didSet { touch() } }

    @Published var themeIndex = 0 {
        didSet {
            // палитра меняется сразу (как SelectedChanged -> ApplyMode в оригинале)
            if !isReloading && UiTheme.shared.mode != themeIndex {
                UiTheme.shared.applyMode(themeIndex)
                ThemeEnv.shared.refresh()
            }
            touch()
        }
    }
    @Published var startWithSystem = false { didSet { touch() } }
    @Published var restoreClipboard = true { didSet { touch() } }
    @Published var devLog = false { didSet { touch() } }

    // --- не настройки: живые списки движка и черновики полей ввода (без автосохранения)
    @Published var rejectedWords: [String] = []
    @Published var excludedApps: [String] = []
    @Published var currentAppKey = ""
    @Published var currentAppDisplay = ""
    @Published var currentAppExcluded = false
    @Published var sandbox = ""
    @Published var newWord = ""
    @Published var saveState: SaveState = .idle

    public init() {}

    public func attach(_ engine: Engine) {
        self.engine = engine
        reload()
    }

    /// Программная синхронизация с движком (os.stateChanged, сброс к заводским):
    /// без автосохранения и индикатора, черновики полей и захват хоткея не трогает.
    public func reload() {
        guard let engine = engine else { return }
        if savePending { flushSave() }
        isReloading = true
        load(engine.s)
        rejectedWords = engine.getRejectedWords()
        excludedApps = SettingsUiModel.parseExclusions(engine.s.exclusions)
        let exec = engine.lastExternalAppExec
        let name = engine.lastExternalAppName
        let key = exec.isEmpty ? name : exec
        let pid = engine.lastExternalAppPid
        // до первого внешнего окна (pid == 0) движок отдаёт имя своего процесса —
        // кнопку «+ Добавить …» не показываем
        let hasExternal = pid > 0 && pid != ProcessInfo.processInfo.processIdentifier && !key.isEmpty
        currentAppKey = hasExternal ? key : ""
        currentAppDisplay = hasExternal ? engine.lastExternalAppDisplayName : ""
        currentAppExcluded = hasExternal && engine.isLastExternalAppExcluded()
        isReloading = false
        // тема могла смениться сбросом к заводским — палитру догоняем без автосохранения
        if UiTheme.shared.mode != themeIndex {
            UiTheme.shared.applyMode(themeIndex)
            ThemeEnv.shared.refresh()
        }
    }

    private func touch() {
        guard !isReloading, engine != nil, !savePending else { return }
        savePending = true
        DispatchQueue.main.async { [weak self] in self?.flushSave() }
    }

    /// Немедленно записать отложенную правку (закрытие окна, перечитывание).
    public func flushSave() {
        guard savePending else { return }
        savePending = false
        guard let engine = engine else { return }
        let ok = autosaveSettings(engine: engine, model: self)
        flash(ok ? .saved : .failed)
    }

    private func flash(_ st: SaveState) {
        flashToken += 1
        let token = flashToken
        saveState = st
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
            guard let self = self, self.flashToken == token else { return }
            self.saveState = .idle
        }
    }

    static func parseExclusions(_ raw: String) -> [String] {
        raw.lowercased()
            .split(whereSeparator: { ",;".contains($0) })
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
    }

    func load(_ s: Settings) {
        autoConvert = s.autoConvertOnWordEnd
        fixOnEnter = s.fixOnEnter
        lockAuto = s.lockAutoAfterManualSwitch
        sensIndex = s.sensitivity <= 0.85 ? 0 : (s.sensitivity >= 1.25 ? 2 : 1)
        showPopup = s.showPopup
        hkRuVk = s.hotRuVk; hkRuMods = s.hotRuMods
        hkEnVk = s.hotEnVk; hkEnMods = s.hotEnMods
        hkWordVk = s.hotFixWordVk; hkWordMods = s.hotFixWordMods
        hkSelVk = s.hotFixSelVk; hkSelMods = s.hotFixSelMods
        hkUndoVk = s.hotUndoVk; hkUndoMods = s.hotUndoMods
        hkAutoVk = s.hotAutoToggleVk; hkAutoMods = s.hotAutoToggleMods
        // отдельного тумблера «Вставка без форматирования» в UI v2 нет:
        // выключенный pastePlain отображается пустым хоткеем
        if s.pastePlain {
            hkPasteVk = s.hotPasteVk; hkPasteMods = s.hotPasteMods
        } else {
            hkPasteVk = 0; hkPasteMods = 0
        }
        optionFlip = s.optionFlip
        doubleShift = s.doubleShiftSwitch
        shiftShiftToggle = s.shiftShiftToggle
        themeIndex = s.themeMode
        startWithSystem = s.startWithSystem
        restoreClipboard = s.restoreClipboard
        devLog = s.devLog
    }

    /// Пишет в `s` только поля окна; всё остальное (exclusions, paused, скрытые
    /// INI-ключи) вызывающий берёт из живого `engine.s`.
    func write(_ s: Settings) {
        s.autoConvertOnWordEnd = autoConvert
        s.fixOnEnter = fixOnEnter
        s.lockAutoAfterManualSwitch = lockAuto
        s.sensitivity = sensIndex == 0 ? 0.7 : (sensIndex == 2 ? 1.5 : 1.0)
        s.showPopup = showPopup
        s.hotRuVk = hkRuVk; s.hotRuMods = hkRuMods
        s.hotEnVk = hkEnVk; s.hotEnMods = hkEnMods
        s.hotFixWordVk = hkWordVk; s.hotFixWordMods = hkWordMods
        s.hotFixSelVk = hkSelVk; s.hotFixSelMods = hkSelMods
        s.hotUndoVk = hkUndoVk; s.hotUndoMods = hkUndoMods
        s.hotAutoToggleVk = hkAutoVk; s.hotAutoToggleMods = hkAutoMods
        s.hotPasteVk = hkPasteVk; s.hotPasteMods = hkPasteMods
        s.pastePlain = hkPasteVk != 0
        s.optionFlip = optionFlip
        s.doubleShiftSwitch = doubleShift
        s.shiftShiftToggle = shiftShiftToggle
        s.themeMode = themeIndex
        s.startWithSystem = startWithSystem
        s.restoreClipboard = restoreClipboard
        s.devLog = devLog
    }
}

/// Автосохранение (§24.5 п.2): база — клон ЖИВОГО `engine.s`, поэтому `exclusions`,
/// `paused` и скрытые INI-ключи (`minWordLen`, `spaceDedupMs`, `tapMinMs`,
/// `pasteConvertApps`, `defaultsV`) никогда не откатываются копией окна.
/// false — settings.ini не записался.
@discardableResult
func autosaveSettings(engine: Engine, model: SettingsUiModel) -> Bool {
    let live = engine.s
    let snap = live.clone()
    model.write(snap)
    snap.exclusions = live.exclusions
    snap.paused = live.paused
    snap.pastePlain = snap.hotPasteVk != 0
    guard SettingsStore.save(snap) else { return false }
    if snap.startWithSystem != live.startWithSystem {
        Autostart.setEnabled(snap.startWithSystem)
    }
    engine.apply(snap)
    return true
}

// ---------------------------------------------------------------- страницы

struct MainPage: View {
    let engine: Engine
    @ObservedObject var model: SettingsUiModel
    @ObservedObject private var theme = ThemeEnv.shared

    static let sensHints = [
        "Исправляет только явные ошибки — меньше всего ложных срабатываний",
        "Рекомендуется: исправляет уверенные случаи и не трогает спорные",
        "Исправляет даже короткие и редкие слова — иногда может ошибиться",
    ]

    var body: some View {
        PageCard {
            Row(title: "Автоматически исправлять раскладку",
                sub: "Слово, набранное не в той раскладке, исправится после пробела или знака препинания") {
                ToggleButton(on: model.autoConvert) { model.autoConvert.toggle() }
            }
            DividerW()
            Row(title: "Исправлять перед отправкой по Enter",
                sub: "Последнее слово исправится до того, как сообщение уйдёт") {
                ToggleButton(on: model.fixOnEnter) { model.fixOnEnter.toggle() }
            }
            DividerW()
            Row(title: "Не вмешиваться после ручного выбора языка",
                sub: "После нажатия Shift автозамена ждёт конца сообщения, смены поля или паузы 40 с") {
                ToggleButton(on: model.lockAuto) { model.lockAuto.toggle() }
            }
            DividerW()
            Row(title: "Чувствительность",
                sub: Self.sensHints[max(0, min(model.sensIndex, 2))]) {
                ChoiceSeg(items: ["Точно", "Баланс", "Максимум"], index: $model.sensIndex)
            }
            DividerW()
            Row(title: "Показывать подсказку у курсора",
                sub: "Маленькая плашка «ghbdtn → привет» рядом с текстом") {
                ToggleButton(on: model.showPopup) { model.showPopup.toggle() }
            }
        }
        PageCard {
            Row(title: "Проверить работу",
                sub: "Напечатайте ghbdtn и пробел — слово исправится на «привет»")
            InputField(text: $model.sandbox,
                       placeholder: "Попробуйте здесь…",
                       onFocused: { engine.sandboxFocused = $0 })
                .padding(.horizontal, 14)
                .padding(.bottom, 12)
        }
    }
}

struct KeysPage: View {
    let engine: Engine
    @ObservedObject var model: SettingsUiModel
    @ObservedObject private var theme = ThemeEnv.shared
    @State private var shiftExpanded = false

    /// Переключение языка висит на голых тапах Shift? Тогда двойной Shift недоступен (v3 §10).
    private var tapsOnShifts: Bool {
        let shifts: Set<Int> = [KeyCodeMap.leftShift, KeyCodeMap.rightShift]
        return (model.hkRuMods == 0 && shifts.contains(model.hkRuVk))
            || (model.hkEnMods == 0 && shifts.contains(model.hkEnVk))
    }

    var body: some View {
        let t = theme.t
        SectionTitle(title: "Переворот и вставка",
                     sub: "Кликните по клавише и нажмите сочетание; Backspace — очистить, Esc — отмена")
        PageCard {
            Row(title: "Быстрый переворот клавишей Option (⌥)",
                sub: "Короткое нажатие одного Option переворачивает последнее слово туда и обратно") {
                ToggleButton(on: model.optionFlip) { model.optionFlip.toggle() }
            }
            DividerW()
            HotkeyRow(title: "Перевернуть последнее слово", sub: "Сработает даже после пробела или Enter",
                      vk: $model.hkWordVk, mods: $model.hkWordMods)
            DividerW()
            HotkeyRow(title: "Перевернуть выделенный текст", sub: "Исправит выделение и переключит язык",
                      vk: $model.hkSelVk, mods: $model.hkSelMods)
            DividerW()
            HotkeyRow(title: "Отменить автозамену", sub: "Вернёт слово и язык, которые были до исправления",
                      vk: $model.hkUndoVk, mods: $model.hkUndoMods)
            DividerW()
            HotkeyRow(title: "Вставить текст без форматирования", sub: "Вставит из буфера только чистый текст",
                      vk: $model.hkPasteVk, mods: $model.hkPasteMods)
        }
        SectionTitle(title: "Быстрое переключение языка")
        PageCard {
            HotkeyRow(title: "Включить Русский", sub: "Например, короткое нажатие левого Shift",
                      vk: $model.hkRuVk, mods: $model.hkRuMods)
            DividerW()
            HotkeyRow(title: "Включить English", sub: "Например, короткое нажатие правого Shift",
                      vk: $model.hkEnVk, mods: $model.hkEnMods)
            DividerW()
            HotkeyRow(title: "Поставить на паузу / возобновить", sub: nil,
                      vk: $model.hkAutoVk, mods: $model.hkAutoMods)
        }
        PageCard {
            Button {
                withAnimation(.easeInOut(duration: 0.15)) { shiftExpanded.toggle() }
            } label: {
                HStack(spacing: 8) {
                    Image(systemName: "chevron.right")
                        .font(.system(size: 10, weight: .semibold))
                        .rotationEffect(.degrees(shiftExpanded ? 90 : 0))
                        .foregroundColor(t.dim)
                    Text("Дополнительные жесты Shift")
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundColor(t.text)
                    Spacer()
                }
                .padding(.horizontal, 14)
                .padding(.vertical, 9)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            if shiftExpanded {
                DividerW()
                Row(title: "Двойное нажатие Shift меняет язык",
                    sub: tapsOnShifts
                        ? "Недоступно: одиночные нажатия Shift уже включают языки — освободите их выше"
                        : "Дважды быстро нажмите любой Shift, чтобы сменить язык") {
                    ToggleButton(on: model.doubleShift && !tapsOnShifts, disabled: tapsOnShifts) {
                        model.doubleShift.toggle()
                    }
                }
                DividerW()
                Row(title: "Левый и правый Shift вместе — пауза",
                    sub: "Зажмите оба Shift одновременно, чтобы выключить или включить автозамену") {
                    ToggleButton(on: model.shiftShiftToggle) { model.shiftShiftToggle.toggle() }
                }
            }
        }
    }
}

struct DictionaryPage: View {
    let engine: Engine
    @ObservedObject var model: SettingsUiModel
    @ObservedObject private var theme = ThemeEnv.shared

    private func addWord() {
        let w = model.newWord.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !w.isEmpty else { return }
        engine.addRejectedWord(w)
        model.newWord = ""
        model.reload()
    }

    var body: some View {
        let t = theme.t
        SectionTitle(title: "Слова-исключения (никогда не исправляются)",
                     sub: model.rejectedWords.isEmpty ? nil : "Всего: \(model.rejectedWords.count)")
        PageCard {
            VStack(alignment: .leading, spacing: 10) {
                if model.rejectedWords.isEmpty {
                    Text("Пока пусто. Добавьте слово, которое программа не должна исправлять.")
                        .font(.system(size: 11.5))
                        .foregroundColor(t.dim)
                } else {
                    FlowLayout {
                        ForEach(model.rejectedWords, id: \.self) { w in
                            TagChip(title: w) {
                                engine.removeRejectedWord(w)
                                model.reload()
                            }
                        }
                    }
                }
                HStack(spacing: 8) {
                    InputField(text: $model.newWord, placeholder: "Например, ghbdtn",
                               onSubmit: { addWord() })
                    AccentButton(title: "+ В словарь", accent: true, compact: true) { addWord() }
                        .disabled(model.newWord.trimmingCharacters(in: .whitespaces).isEmpty)
                }
            }
            .padding(14)
        }
        SectionTitle(title: "Программы, где автозамена выключена")
        PageCard {
            VStack(alignment: .leading, spacing: 10) {
                if model.excludedApps.isEmpty {
                    Text("Список пуст — автозамена работает во всех программах.")
                        .font(.system(size: 11.5))
                        .foregroundColor(t.dim)
                } else {
                    FlowLayout {
                        ForEach(model.excludedApps, id: \.self) { app in
                            TagChip(title: app) {
                                engine.setAppExcluded(app, excluded: false)
                                model.reload()
                            }
                        }
                    }
                }
                HStack(spacing: 8) {
                    if !model.currentAppKey.isEmpty && !model.currentAppExcluded {
                        AccentButton(title: "+ Добавить «\(model.currentAppDisplay)»", accent: false, compact: true) {
                            engine.setAppExcluded(model.currentAppKey, excluded: true)
                            model.reload()
                        }
                    }
                    AccentButton(title: "Выбрать программу…", accent: false, compact: true) {
                        pickApplication()
                    }
                    Spacer()
                }
            }
            .padding(14)
        }
    }

    /// Выбор программы вручную: NSOpenPanel в /Applications, ключ — имя исполняемого
    /// файла в нижнем регистре (так его сравнивает `isExcludedHere`).
    private func pickApplication() {
        let panel = NSOpenPanel()
        panel.directoryURL = URL(fileURLWithPath: "/Applications")
        panel.allowedContentTypes = [UTType.application]
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        panel.treatsFilePackagesAsDirectories = false
        panel.prompt = "Выключить автозамену"
        panel.message = "Выберите программу, в которой автозамена не нужна"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        let bundle = Bundle(url: url)
        var key = (bundle?.executableURL?.lastPathComponent ?? "").lowercased()
        if key.isEmpty { key = (bundle?.bundleIdentifier ?? "").lowercased() }
        if key.isEmpty { key = url.deletingPathExtension().lastPathComponent.lowercased() }
        guard !key.isEmpty else { return }
        engine.setAppExcluded(key, excluded: true)
        model.reload()
    }
}

struct SystemPage: View {
    let engine: Engine
    @ObservedObject var model: SettingsUiModel
    @ObservedObject private var theme = ThemeEnv.shared
    @State private var assessment: OnboardingAssessment?
    @State private var confirmReset = false

    private func refreshPermissions() {
        let perms = engine.permissionsState()
        assessment = OnboardingAssessment.evaluate(
            location: AppInstallLocation.current(),
            accessibilityGranted: perms.accessibility,
            listenGranted: Permissions.listenEventGranted(),
            tapAlive: perms.tap
        )
    }

    private var permsSub: String {
        guard let a = assessment else { return "Проверяем…" }
        if a.allReady { return "Всё готово: доступ к вводу выдан" }
        if a.needsRestart { return "Разрешение выдано — нужен перезапуск программы" }
        let n = a.remainingStepsCount
        return "Нужно действие: осталось шагов — \(n)"
    }

    var body: some View {
        let t = theme.t
        PageCard {
            Row(title: "Оформление", sub: nil) {
                ChoiceSeg(items: ["Авто", "Светлое", "Тёмное"], index: $model.themeIndex)
            }
            DividerW()
            Row(title: "Запускать при входе в систему", sub: nil) {
                ToggleButton(on: model.startWithSystem) { model.startWithSystem.toggle() }
            }
            DividerW()
            Row(title: "Сохранять буфер обмена",
                sub: "После исправления выделенного текста вернуть в буфер то, что там было") {
                ToggleButton(on: model.restoreClipboard) { model.restoreClipboard.toggle() }
            }
            DividerW()
            HStack(alignment: .center, spacing: 12) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Системные разрешения macOS").font(.system(size: 12.5)).foregroundColor(t.text)
                    Text(permsSub)
                        .font(.system(size: 10.5))
                        .foregroundColor(assessment?.allReady == true ? t.ok : t.warn)
                }
                Spacer(minLength: 12)
                AccentButton(title: "Проверить", accent: false, compact: true) {
                    OnboardingWindowController.show(engine: engine)
                }
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 9)
            DividerW()
            Row(title: "Подробный отчёт для диагностики",
                sub: "Записывать решения программы в журнал, чтобы разобраться в ошибке") {
                HStack(spacing: 10) {
                    if model.devLog {
                        AccentButton(title: "Открыть журнал", accent: false, compact: true) {
                            Engine.openInEditor(SettingsStore.dir + "/log.txt")
                        }
                    }
                    ToggleButton(on: model.devLog) { model.devLog.toggle() }
                }
            }
        }
        HStack(spacing: 8) {
            if confirmReset {
                Text("Сбросить настройки? Словарь и список программ останутся.")
                    .font(.system(size: 11))
                    .foregroundColor(t.dim)
                    .fixedSize(horizontal: false, vertical: true)
                AccentButton(title: "Подтвердить сброс", accent: false, danger: true, compact: true) {
                    confirmReset = false
                    engine.resetSettingsToDefaults()
                    model.reload()
                }
                AccentButton(title: "Отмена", accent: false, compact: true) {
                    confirmReset = false
                }
            } else {
                AccentButton(title: "Вернуть заводские настройки…", accent: false, compact: true) {
                    confirmReset = true
                }
            }
            Spacer(minLength: 8)
            if !confirmReset {
                AccentButton(title: "Выключить OpenSwitcher", accent: false, danger: true, compact: true) {
                    NSApp.terminate(nil)
                }
            }
        }
        .padding(.top, 2)
        .onAppear { refreshPermissions() }
        .onReceive(NotificationCenter.default.publisher(for: Notification.Name("os.stateChanged"))) { _ in
            refreshPermissions()
        }
    }
}

struct DividerW: View {
    @ObservedObject private var theme = ThemeEnv.shared
    var body: some View {
        Rectangle().fill(theme.t.cardBorder).frame(height: 1).padding(.horizontal, 14)
    }
}
