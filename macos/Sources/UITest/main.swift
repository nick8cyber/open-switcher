import AppKit
import OpenSwitcherKit
import SwiftUI

_ = NSApplication.shared

setenv("OS_DISABLE_TAP", "1", 1)
let settings = SettingsStore.load()
if let tm = ProcessInfo.processInfo.environment["UI_THEME"] { settings.themeMode = Int(tm) ?? 0 }
UiTheme.shared.applyMode(settings.themeMode)

let engine = Engine(settings)
// UI_HEIGHT — рендер с нестандартной высотой окна (страницы длиннее 660)
let onboarding = ProcessInfo.processInfo.environment["UI_PAGE"] == "onboarding"
let winW: Double = onboarding ? 560 : 880
let winH = onboarding
    ? (Double(ProcessInfo.processInfo.environment["UI_HEIGHT"] ?? "") ?? 640.0)
    : (Double(ProcessInfo.processInfo.environment["UI_HEIGHT"] ?? "") ?? 660)
let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: winW, height: winH),
                      styleMask: [.titled, .closable], backing: .buffered, defer: false)
window.titlebarAppearsTransparent = true
window.titleVisibility = .hidden
window.backgroundColor = .clear
let page = ProcessInfo.processInfo.environment["UI_PAGE"] ?? "0"
// UI_PAGE=onboarding — рендер онбординг-окна; UI_STALE=1 — сразу в состоянии
// «всё готово» (зелёные бейджи и нижняя кнопка); UI_DENIED=1 — карточки без прав
// UI_MOVE=1 — шаг переноса в «Программы»; UI_RESTART=1 — «Нужен перезапуск»;
// UI_TROUBLESHOOT=1 — раскрытая секция диагностики (окно 560×640, UI_HEIGHT переопределяет)
let rootView: AnyView = onboarding
    ? AnyView(OnboardingView(engine: engine, onFinish: {},
                             previewReady: ProcessInfo.processInfo.environment["UI_STALE"] == "1",
                             previewDenied: ProcessInfo.processInfo.environment["UI_DENIED"] == "1",
                             previewNeedsMove: ProcessInfo.processInfo.environment["UI_MOVE"] == "1",
                             previewNeedsRestart: ProcessInfo.processInfo.environment["UI_RESTART"] == "1",
                             previewTroubleshoot: ProcessInfo.processInfo.environment["UI_TROUBLESHOOT"] == "1"))
    : AnyView(SettingsRoot(engine: engine, initialPage: Int(page) ?? 0))
let vc = NSHostingController(rootView: rootView)
vc.sizingOptions = [] // иначе hosting controller жмёт окно к fitting-минимуму (620)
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
guard size.width > 10 else { print("no size"); exit(2) }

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
    UiTheme.shared.bg.setFill()
    NSBezierPath(rect: NSRect(origin: .zero, size: size)).fill()
    view.layer?.render(in: cg)
    cg.restoreGState()
}
image.unlockFocus()

guard let tiff = image.tiffRepresentation,
      let rep = NSBitmapImageRep(data: tiff),
      let png = rep.representation(using: .png, properties: [:]) else {
    print("encode failed"); exit(2)
}
let out = ProcessInfo.processInfo.environment["UI_OUT"] ?? "/tmp/os_ui_render.png"
try! png.write(to: URL(fileURLWithPath: out))
print("rendered \(out)")
exit(0)
