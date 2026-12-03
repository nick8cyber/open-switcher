import AppKit
import OpenSwitcherKit
import SwiftUI

// Офскрин-рендер UI в PNG (§24.6 п.2). Рабочий профиль пользователя не читается
// и не пишется: временный SettingsStore.overrideDir задаётся ДО SettingsStore.load()
// и удаляется на выходе; Engine — без хуков и без управления автозапуском.
//
// UI_PAGE: 0 = Основное, 1 = Клавиши, 2 = Словарь и программы, 3 = Система
//          (окно 680×520), popover = StatusPopoverView (308×440), onboarding = OnboardingView.
// UI_THEME: 0 системная / 1 светлая / 2 тёмная. UI_HEIGHT — нестандартная высота.
// popover: UI_DEMO_CONV=1 — карточка последней замены (и карточка программы),
//          UI_PAUSED=1 — пауза, UI_PERMS_BANNER=1 — баннер разрешений.
// onboarding: UI_STALE=1 «всё готово», UI_DENIED=1 без прав, UI_MOVE=1 перенос
//          в «Программы», UI_RESTART=1 «нужен перезапуск», UI_TROUBLESHOOT=1 диагностика.
// UI_OUT — путь PNG (по умолчанию /tmp/os_ui_render.png).

_ = NSApplication.shared
let env = ProcessInfo.processInfo.environment

setenv("OS_DISABLE_TAP", "1", 1)

var tmpTemplate = Array((NSTemporaryDirectory() + "os_uitest.XXXXXX").utf8CString)
guard let tmpPtr = mkdtemp(&tmpTemplate) else { print("mkdtemp failed"); exit(2) }
let tmpDir = String(cString: tmpPtr)
SettingsStore.overrideDir = tmpDir

let settings = SettingsStore.load()
if let tm = env["UI_THEME"] { settings.themeMode = Int(tm) ?? 0 }
if env["UI_PAUSED"] == "1" { settings.paused = true }
UiTheme.shared.applyMode(settings.themeMode)

let engine = Engine(settings, installHooks: false, manageAutostart: false)

func finish(_ code: Int32) -> Never {
    engine.flushIoForTesting()
    try? FileManager.default.removeItem(atPath: tmpDir)
    SettingsStore.overrideDir = nil
    exit(code)
}

let page = env["UI_PAGE"] ?? "0"
let isOnboarding = page == "onboarding"
let isPopover = page == "popover"
let customHeight = Double(env["UI_HEIGHT"] ?? "")

let winW: Double
let winH: Double
if isOnboarding {
    winW = 560; winH = customHeight ?? 640
} else if isPopover {
    winW = Double(StatusPopoverView.width); winH = customHeight ?? 440
} else {
    winW = 680; winH = customHeight ?? 520
}

let rootView: AnyView
if isOnboarding {
    rootView = AnyView(OnboardingView(engine: engine, onFinish: {},
                                      previewReady: env["UI_STALE"] == "1",
                                      previewDenied: env["UI_DENIED"] == "1",
                                      previewNeedsMove: env["UI_MOVE"] == "1",
                                      previewNeedsRestart: env["UI_RESTART"] == "1",
                                      previewTroubleshoot: env["UI_TROUBLESHOOT"] == "1"))
} else if isPopover {
    let demo = env["UI_DEMO_CONV"] == "1"
    let preview = StatusPopoverPreview(
        conversion: demo
            ? LastConversion(from: "ghbdtn", to: "привет", wordToBan: "ghbdtn", canUndo: true,
                             at: Date().addingTimeInterval(-150), wasAuto: true)
            : nil,
        paused: env["UI_PAUSED"] == "1",
        permsBanner: env["UI_PERMS_BANNER"] == "1",
        layoutLang: 0,
        appDisplayName: demo ? "Safari" : nil,
        appBundleId: demo ? "com.apple.Safari" : nil
    )
    rootView = AnyView(StatusPopoverView(engine: engine, preview: preview)
        .frame(width: winW, height: winH, alignment: .top)
        .background(Color(nsColor: UiTheme.shared.popoverBg)))
} else {
    rootView = AnyView(SettingsRoot(engine: engine, initialPage: Int(page) ?? 0))
}

let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: winW, height: winH),
                      styleMask: [.titled, .closable], backing: .buffered, defer: false)
window.titlebarAppearsTransparent = true
window.titleVisibility = .hidden
window.backgroundColor = .clear
// как в живых окнах: системные контролы — по выбранной теме, а не по системной
window.appearance = NSAppearance(named: UiTheme.shared.isLight ? .aqua : .darkAqua)
let vc = NSHostingController(rootView: rootView)
vc.sizingOptions = [] // иначе hosting controller жмёт окно к fitting-минимуму
window.contentViewController = vc
vc.view.wantsLayer = true
// окно не видно — AppKit не размечает hosting view сам: кадр задаём явно
vc.view.frame = NSRect(x: 0, y: 0, width: winW, height: winH)
window.layoutIfNeeded()

let view = vc.view
view.layoutSubtreeIfNeeded()

// прогоняем runloop, чтобы SwiftUI досчитал лейаут — ДО гейта размера:
// на macOS 15 синхронный layoutSubtreeIfNeeded без тиков runloop даёт 0x0
for _ in 0..<5 { RunLoop.current.run(mode: .default, before: Date().addingTimeInterval(0.05)) }

view.layoutSubtreeIfNeeded()
let size = view.bounds.size
guard size.width > 10 else { print("no size"); finish(2) }

let image = NSImage(size: size)
image.lockFocus()
// ждущие неявные CA-транзакции (SwiftUI .animation) без живого render loop
// не коммитятся — сбрасываем принудительно, иначе слой остаётся в старых цветах
CATransaction.begin()
CATransaction.setDisableActions(true)
CATransaction.commit()
if let ctx = NSGraphicsContext.current {
    let cg = ctx.cgContext
    cg.saveGState()
    cg.translateBy(x: 0, y: size.height)
    cg.scaleBy(x: 1, y: -1)
    (isPopover ? UiTheme.shared.popoverBg : UiTheme.shared.bg).setFill()
    NSBezierPath(rect: NSRect(origin: .zero, size: size)).fill()
    view.layer?.render(in: cg)
    cg.restoreGState()
}
image.unlockFocus()

guard let tiff = image.tiffRepresentation,
      let rep = NSBitmapImageRep(data: tiff),
      let png = rep.representation(using: .png, properties: [:]) else {
    print("encode failed"); finish(2)
}
let out = env["UI_OUT"] ?? "/tmp/os_ui_render.png"
do {
    try png.write(to: URL(fileURLWithPath: out))
} catch {
    print("write failed: \(error)"); finish(2)
}
print("rendered \(out)")
finish(0)
