import AppKit
import SwiftUI

/// Окно пошаговой настройки: проверяет расположение в «Программах» и оба TCC-разрешения macOS.
public final class OnboardingWindowController: NSWindowController, NSWindowDelegate {
    private static var shared: OnboardingWindowController?
    private let engine: Engine

    public static func show(engine: Engine) {
        if let existing = shared, let w = existing.window {
            w.level = .normal
            NSApp.activate(ignoringOtherApps: true)
            w.makeKeyAndOrderFront(nil)
            return
        }
        let ctrl = OnboardingWindowController(engine: engine)
        shared = ctrl
        ctrl.showWindow(nil)
        ctrl.window?.level = .normal
        NSApp.activate(ignoringOtherApps: true)
        ctrl.window?.makeKeyAndOrderFront(nil)
    }

    /// Показывает окно только если приложение вне «Программ» или не хватает разрешений.
    public static func showIfNeeded(engine: Engine) {
        let perms = engine.permissionsState()
        let state = OnboardingAssessment.evaluate(
            location: AppInstallLocation.current(),
            accessibilityGranted: perms.accessibility,
            listenGranted: Permissions.listenEventGranted(),
            tapAlive: perms.tap
        )
        if !state.allReady { show(engine: engine) }
    }

    private init(engine: Engine) {
        self.engine = engine
        let w = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 560, height: 640),
            styleMask: [.titled, .closable, .miniaturizable],
            backing: .buffered,
            defer: false
        )
        w.title = "OpenSwitcher — настройка"
        w.isReleasedWhenClosed = false
        w.level = .normal
        w.center()
        super.init(window: w)
        w.delegate = self

        let view = OnboardingView(engine: engine) { [weak w] in
            w?.close()
            engine.fireReadyInfoFromOnboarding()
        }
        let host = NSHostingView(rootView: view)
        host.frame = NSRect(x: 0, y: 0, width: 560, height: 640)
        w.contentView = host
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { nil }

    public func windowWillClose(_ notification: Notification) {
        Self.shared = nil
    }
}

public struct OnboardingView: View {
    let engine: Engine
    let onFinish: () -> Void
    private let isPreview: Bool

    @ObservedObject private var theme = ThemeEnv.shared
    @State private var assessment: OnboardingAssessment
    // Prompt-API регистрирует приложение в TCC — однократно за сессию окна и только
    // когда бандл уже не нужно переносить (иначе macOS запомнит временный путь).
    @State private var axPrompted = false
    @State private var listenPrompted = false
    @State private var isMoving = false
    @State private var moveError: String?
    @State private var showTroubleshoot: Bool

    private let timer = Timer.publish(every: 1.0, on: .main, in: .common).autoconnect()

    public init(
        engine: Engine,
        onFinish: @escaping () -> Void,
        previewReady: Bool = false,
        previewDenied: Bool = false,
        previewNeedsMove: Bool = false,
        previewNeedsRestart: Bool = false,
        previewTroubleshoot: Bool = false
    ) {
        self.engine = engine
        self.onFinish = onFinish
        let previewMode = previewReady || previewDenied || previewNeedsMove || previewNeedsRestart
            || previewTroubleshoot
        self.isPreview = previewMode
        _showTroubleshoot = State(initialValue: previewTroubleshoot)

        let initialAssessment: OnboardingAssessment
        if previewMode {
            let loc: InstallLocationStatus = previewNeedsMove ? .other("~/Downloads") : .applications
            if previewReady && !previewNeedsMove && !previewDenied && !previewNeedsRestart {
                initialAssessment = OnboardingAssessment.evaluate(
                    location: loc,
                    accessibilityGranted: true,
                    listenGranted: true,
                    tapAlive: true
                )
            } else if previewNeedsRestart {
                initialAssessment = OnboardingAssessment.evaluate(
                    location: loc,
                    accessibilityGranted: true,
                    listenGranted: false,
                    tapAlive: true
                )
            } else {
                initialAssessment = OnboardingAssessment.evaluate(
                    location: loc,
                    accessibilityGranted: !previewDenied,
                    listenGranted: false,
                    tapAlive: false
                )
            }
        } else {
            let perms = engine.permissionsState()
            initialAssessment = OnboardingAssessment.evaluate(
                location: AppInstallLocation.current(),
                accessibilityGranted: perms.accessibility,
                listenGranted: Permissions.listenEventGranted(),
                tapAlive: perms.tap
            )
        }
        _assessment = State(initialValue: initialAssessment)
    }

    public var body: some View {
        let t = theme.t
        let moveNeeded = assessment.location.needsMove
        let axStep = moveNeeded ? 2 : 1
        let listenStep = moveNeeded ? 3 : 2

        VStack(spacing: 0) {
            headerSection(t: t)

            ScrollView(.vertical, showsIndicators: false) {
                VStack(alignment: .leading, spacing: 9) {
                    if moveNeeded {
                        moveCard(t: t, step: 1)
                    }
                    accessibilityCard(t: t, step: axStep)
                    listenCard(t: t, step: listenStep)
                    troubleshootSection(t: t)
                }
                .padding(.horizontal, 20)
                .padding(.top, 2)
                .padding(.bottom, 12)
            }

            bottomBar(t: t)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(t.bg.ignoresSafeArea())
        .foregroundColor(t.text)
        .onReceive(timer) { _ in
            guard !isPreview else { return }
            refreshFromSystem()
        }
    }

    @ViewBuilder
    private func headerSection(t: ThemeColors) -> some View {
        HStack(spacing: 12) {
            Image(nsImage: Self.appIcon())
                .resizable()
                .interpolation(.high)
                .frame(width: 36, height: 36)
                .cornerRadius(8)

            VStack(alignment: .leading, spacing: 2) {
                Text("Настройка OpenSwitcher")
                    .font(.system(size: 17, weight: .bold))
                    .foregroundColor(t.text)
                Text("Проверьте папку установки и два системных права macOS")
                    .font(.system(size: 12))
                    .foregroundColor(t.dim)
                    .fixedSize(horizontal: false, vertical: true)
            }

            Spacer()
        }
        .padding(.horizontal, 20)
        .padding(.top, 15)
        .padding(.bottom, 10)
    }

    @ViewBuilder
    private func moveCard(t: ThemeColors, step: Int) -> some View {
        cardContainer(t: t, accentColor: t.warn) {
            HStack(spacing: 8) {
                OnbStepCircle(number: step, done: false, color: t.warn)
                Text("Переместите в папку «Программы»")
                    .font(.system(size: 13.5, weight: .semibold))
                    .foregroundColor(t.text)
                Spacer()
                OnbBadge(text: assessment.location.badgeText, color: t.warn)
            }

            Text("macOS привязывает разрешения к месту запуска и сбрасывает их при запуске из «Загрузок» или образа диска.")
                .font(.system(size: 12))
                .foregroundColor(t.dim)
                .fixedSize(horizontal: false, vertical: true)

            if let moveError {
                Text(moveError)
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundColor(t.danger)
                    .fixedSize(horizontal: false, vertical: true)
            }

            HStack(spacing: 8) {
                OnbButton(
                    title: isMoving ? "Перемещаю..." : "Переместить в «Программы»",
                    primary: true,
                    t: t,
                    disabled: isMoving
                ) {
                    performMoveToApplications()
                }
                OnbButton(title: "Показать в Finder", primary: false, t: t, disabled: isMoving) {
                    AppInstallLocation.revealForManualMove()
                }
            }
        }
    }

    @ViewBuilder
    private func accessibilityCard(t: ThemeColors, step: Int) -> some View {
        let ok = assessment.accessibilityGranted
        let accent = ok ? t.ok : t.danger

        cardContainer(t: t, accentColor: accent) {
            HStack(spacing: 8) {
                OnbStepCircle(number: step, done: ok, color: accent)
                Text("Универсальный доступ")
                    .font(.system(size: 13.5, weight: .semibold))
                    .foregroundColor(t.text)
                Spacer()
                OnbBadge(text: ok ? "Включено" : "Требуется", color: accent)
            }

            Text("Нужен, чтобы заменять опечатку и исправлять раскладку в активном окне.")
                .font(.system(size: 12))
                .foregroundColor(t.dim)
                .fixedSize(horizontal: false, vertical: true)

            if !ok {
                Text("Откройте панель настроек и включите тумблер OpenSwitcher (или добавьте приложение кнопкой «+»).")
                    .font(.system(size: 11.5))
                    .foregroundColor(t.dim)
                    .fixedSize(horizontal: false, vertical: true)

                HStack(spacing: 8) {
                    OnbButton(title: "Открыть Универсальный доступ", primary: true, t: t) {
                        openAccessibilityPanel()
                    }
                }
            }
        }
    }

    @ViewBuilder
    private func listenCard(t: ThemeColors, step: Int) -> some View {
        let state = assessment.listenState
        let accent: Color = {
            switch state {
            case .granted: return t.ok
            case .needsRestart: return t.warn
            case .denied: return t.danger
            }
        }()
        let badgeTitle: String = {
            switch state {
            case .granted: return "Включено"
            case .needsRestart: return "Нужен перезапуск"
            case .denied: return "Выключено"
            }
        }()

        cardContainer(t: t, accentColor: accent) {
            HStack(spacing: 8) {
                OnbStepCircle(number: step, done: state == .granted, color: accent)
                Text("Мониторинг ввода")
                    .font(.system(size: 13.5, weight: .semibold))
                    .foregroundColor(t.text)
                Spacer()
                OnbBadge(text: badgeTitle, color: accent)
            }

            Text("Нужен, чтобы видеть нажатия клавиш и понимать, что слово набрано не в той раскладке.")
                .font(.system(size: 12))
                .foregroundColor(t.dim)
                .fixedSize(horizontal: false, vertical: true)

            switch state {
            case .granted:
                EmptyView()
            case .needsRestart:
                Text("Перехват уже работает, но macOS обновляет «Мониторинг ввода» только после перезапуска. Если тумблер в настройках уже включён — перезапустите приложение.")
                    .font(.system(size: 11.5))
                    .foregroundColor(t.text)
                    .padding(9)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(
                        RoundedRectangle(cornerRadius: 7)
                            .fill(t.warn.opacity(0.11))
                            .overlay(
                                RoundedRectangle(cornerRadius: 7)
                                    .strokeBorder(t.warn.opacity(0.35), lineWidth: 1)
                            )
                    )
                    .fixedSize(horizontal: false, vertical: true)

                HStack(spacing: 8) {
                    OnbButton(title: "Перезапустить OpenSwitcher", primary: true, t: t) {
                        Permissions.relaunchApp()
                    }
                    OnbButton(title: "Открыть Мониторинг ввода", primary: false, t: t) {
                        openInputMonitoringPanel()
                    }
                }
            case .denied:
                Text("1. Нажмите «Открыть Мониторинг ввода» и включите тумблер OpenSwitcher (или добавьте из «Программ» через «+»).\n2. Затем перезапустите приложение — macOS не применяет это право без перезапуска.")
                    .font(.system(size: 11.5))
                    .foregroundColor(t.dim)
                    .fixedSize(horizontal: false, vertical: true)

                HStack(spacing: 8) {
                    OnbButton(title: "Открыть Мониторинг ввода", primary: true, t: t) {
                        openInputMonitoringPanel()
                    }
                    OnbButton(title: "Перезапустить", primary: false, t: t) {
                        Permissions.relaunchApp()
                    }
                }
            }
        }
    }

    @ViewBuilder
    private func troubleshootSection(t: ThemeColors) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Button(action: { showTroubleshoot.toggle() }) {
                HStack(spacing: 6) {
                    Image(systemName: showTroubleshoot ? "chevron.down" : "chevron.right")
                        .font(.system(size: 10, weight: .semibold))
                    Text("Права уже включены, но не работают после обновления?")
                        .font(.system(size: 11.5, weight: .medium))
                    Spacer()
                }
                .foregroundColor(t.dim)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)

            if showTroubleshoot {
                VStack(alignment: .leading, spacing: 9) {
                    Text("После перехода с неподписанной сборки macOS хранит старую привязку прав. Удалите прежний OpenSwitcher кнопкой «−» в обеих панелях настроек, добавьте заново /Applications/OpenSwitcher.app через «+» и перезапустите приложение.")
                        .font(.system(size: 11.5))
                        .foregroundColor(t.dim)
                        .fixedSize(horizontal: false, vertical: true)

                    HStack(spacing: 8) {
                        OnbButton(title: "Показать в Finder", primary: false, t: t) {
                            AppInstallLocation.revealForManualMove()
                        }
                        OnbButton(title: "Сбросить права и перезапустить", primary: false, t: t, destructive: true) {
                            confirmResetTcc()
                        }
                    }
                }
                .padding(12)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(
                    RoundedRectangle(cornerRadius: 9)
                        .fill(t.card)
                        .overlay(
                            RoundedRectangle(cornerRadius: 9)
                                .strokeBorder(t.cardBorder, lineWidth: 1)
                        )
                )
            }
        }
        .padding(.top, 2)
    }

    @ViewBuilder
    private func bottomBar(t: ThemeColors) -> some View {
        VStack(spacing: 0) {
            Rectangle()
                .fill(t.cardBorder)
                .frame(height: 1)

            Group {
                if assessment.allReady {
                    Button(action: onFinish) {
                        HStack(spacing: 8) {
                            Image(systemName: "checkmark.circle.fill")
                                .font(.system(size: 14, weight: .semibold))
                            Text("Всё готово — начать работу")
                                .font(.system(size: 13, weight: .semibold))
                        }
                        .foregroundColor(.white)
                        .frame(maxWidth: .infinity)
                        .frame(height: 36)
                        .background(RoundedRectangle(cornerRadius: 8).fill(t.ok))
                    }
                    .buttonStyle(.plain)
                } else if assessment.needsRestart {
                    HStack(spacing: 10) {
                        HStack(spacing: 6) {
                            Circle()
                                .fill(t.warn)
                                .frame(width: 7, height: 7)
                            Text("Включили права? Перезапустите приложение")
                                .font(.system(size: 12, weight: .medium))
                                .foregroundColor(t.text)
                        }
                        Spacer()
                        OnbButton(title: "Перезапустить", primary: true, t: t) {
                            Permissions.relaunchApp()
                        }
                    }
                } else {
                    HStack(spacing: 10) {
                        HStack(spacing: 6) {
                            Circle()
                                .fill(t.dim.opacity(0.6))
                                .frame(width: 7, height: 7)
                            Text("Осталось шагов: \(assessment.remainingStepsCount)")
                                .font(.system(size: 12))
                                .foregroundColor(t.dim)
                        }
                        Spacer()
                        OnbButton(title: "Перезапустить", primary: false, t: t) {
                            Permissions.relaunchApp()
                        }
                    }
                }
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 12)
            .background(t.card.opacity(0.55))
        }
    }

    @ViewBuilder
    private func cardContainer<Content: View>(
        t: ThemeColors,
        accentColor: Color,
        @ViewBuilder content: () -> Content
    ) -> some View {
        VStack(alignment: .leading, spacing: 7) {
            content()
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            RoundedRectangle(cornerRadius: 10)
                .fill(t.card)
                .overlay(
                    RoundedRectangle(cornerRadius: 10)
                        .strokeBorder(accentColor.opacity(0.32), lineWidth: 1)
                )
        )
    }

    private func openAccessibilityPanel() {
        if !assessment.location.needsMove && !axPrompted {
            axPrompted = true
            _ = accessibilityTrusted(prompt: true)
        }
        PermissionPanels.openAccessibility()
    }

    private func openInputMonitoringPanel() {
        if !assessment.location.needsMove && !listenPrompted {
            listenPrompted = true
            Permissions.requestListenEventAccess()
        }
        PermissionPanels.openInputMonitoring()
    }

    private func refreshFromSystem() {
        let location = AppInstallLocation.current()
        let perms = engine.permissionsState()
        if !location.needsMove && !perms.tap {
            engine.retryTapIfNeeded()
        }
        let updatedPerms = engine.permissionsState()
        assessment = OnboardingAssessment.evaluate(
            location: location,
            accessibilityGranted: updatedPerms.accessibility,
            listenGranted: Permissions.listenEventGranted(),
            tapAlive: updatedPerms.tap
        )
    }

    private func performMoveToApplications() {
        guard !isMoving else { return }
        moveError = nil
        isMoving = true
        let srcPath = Bundle.main.bundlePath
        DispatchQueue.global(qos: .userInitiated).async {
            do {
                let destApp = try AppInstallLocation.moveToApplications(bundlePath: srcPath)
                DispatchQueue.main.async {
                    Permissions.relaunchApp(appPath: destApp)
                }
            } catch {
                DispatchQueue.main.async {
                    self.isMoving = false
                    self.moveError = error.localizedDescription
                }
            }
        }
    }

    private func confirmResetTcc() {
        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = "Сбросить системные разрешения?"
        alert.informativeText = "macOS очистит старые записи OpenSwitcher в «Универсальном доступе» и «Мониторинге ввода» и перезапустит приложение. Права потребуется выдать заново."
        alert.addButton(withTitle: "Сбросить и перезапустить")
        alert.addButton(withTitle: "Отмена")
        if alert.runModal() == .alertFirstButtonReturn {
            Permissions.resetTccAndRelaunch()
        }
    }

    private static func appIcon() -> NSImage {
        if let path = Bundle.main.path(forResource: "AppIcon", ofType: "icns"),
           let img = NSImage(contentsOfFile: path)
        {
            return img
        }
        return StatusItemService.makeIcon()
    }
}

private struct OnbStepCircle: View {
    let number: Int
    let done: Bool
    let color: Color

    var body: some View {
        ZStack {
            Circle()
                .fill(color.opacity(0.18))
                .frame(width: 21, height: 21)
            if done {
                Image(systemName: "checkmark")
                    .font(.system(size: 10.5, weight: .bold))
                    .foregroundColor(color)
            } else {
                Text("\(number)")
                    .font(.system(size: 11, weight: .bold))
                    .foregroundColor(color)
            }
        }
    }
}

private struct OnbBadge: View {
    let text: String
    let color: Color

    var body: some View {
        HStack(spacing: 5) {
            Circle().fill(color).frame(width: 6.5, height: 6.5)
            Text(text).font(.system(size: 11, weight: .semibold)).foregroundColor(color)
        }
        .padding(.horizontal, 9)
        .padding(.vertical, 3.5)
        .background(Capsule().fill(color.opacity(0.14)))
    }
}

private struct OnbButton: View {
    let title: String
    let primary: Bool
    let t: ThemeColors
    var disabled: Bool = false
    var destructive: Bool = false
    let action: () -> Void

    @State private var hovered = false

    var body: some View {
        let fgColor: Color = {
            if primary { return .white }
            if destructive { return t.danger }
            return t.text
        }()
        let bgColor: Color = {
            if primary {
                return hovered ? t.accentHover : t.buttonAccent
            }
            if destructive {
                return hovered ? t.danger.opacity(0.14) : t.chipBg
            }
            return hovered ? t.rowHover : t.chipBg
        }()
        let borderColor: Color = {
            if primary { return .clear }
            if destructive { return t.danger.opacity(0.35) }
            return t.cardBorder
        }()

        Button(action: action) {
            Text(title)
                .font(.system(size: 12, weight: .medium))
                .foregroundColor(fgColor)
                .padding(.horizontal, 13)
                .padding(.vertical, 6.5)
                .background(
                    RoundedRectangle(cornerRadius: 7)
                        .fill(bgColor)
                        .overlay(
                            RoundedRectangle(cornerRadius: 7)
                                .strokeBorder(borderColor, lineWidth: primary ? 0 : 1)
                        )
                )
        }
        .buttonStyle(.plain)
        .disabled(disabled)
        .opacity(disabled ? 0.55 : 1.0)
        .onHover { hovered = $0 }
    }
}
