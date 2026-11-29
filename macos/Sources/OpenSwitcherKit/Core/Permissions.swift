import Foundation
import ApplicationServices
import AppKit

/// Проверяет право «Универсальный доступ» (Accessibility) через `AXIsProcessTrustedWithOptions`.
/// Если `prompt: true`, macOS при необходимости добавляет приложение в список
/// (не более одного раза на жизненный цикл запроса) и может показать системный диалог.
public func accessibilityTrusted(prompt: Bool) -> Bool {
    let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: prompt] as CFDictionary
    return AXIsProcessTrustedWithOptions(opts)
}

/// Панели «Конфиденциальность и безопасность» Системных настроек macOS.
/// На macOS 13+ («Ventura» и новее) ExtensionKit использует идентификатор
/// `com.apple.settings.PrivacySecurity.extension?Privacy_ListenEvent` для
/// «Мониторинга ввода» — старый anchor `Privacy_InputMonitoring` больше не работает.
public enum PermissionPanels {
    public static let accessibility =
        URL(string: "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?Privacy_Accessibility")!
    public static let accessibilityLegacy =
        URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")!

    public static let inputMonitoring =
        URL(string: "x-apple.systempreferences:com.apple.settings.PrivacySecurity.extension?Privacy_ListenEvent")!
    public static let inputMonitoringLegacy =
        URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent")!

    /// Открывает панель «Универсальный доступ» (с fallback на legacy-URL для старых версий macOS).
    public static func openAccessibility() {
        open(accessibility, fallback: accessibilityLegacy)
    }

    /// Открывает панель «Мониторинг ввода» (с fallback на legacy-URL для старых версий macOS).
    public static func openInputMonitoring() {
        open(inputMonitoring, fallback: inputMonitoringLegacy)
    }

    private static func open(_ primary: URL, fallback: URL) {
        if !NSWorkspace.shared.open(primary) {
            NSWorkspace.shared.open(fallback)
        }
    }
}

/// Классификация расположения `.app`-бандла относительно `/Applications`.
public enum InstallLocationStatus: Equatable {
    case applications
    case devBuild
    case translocated
    case diskImage
    case other(String)

    public var needsMove: Bool {
        switch self {
        case .applications, .devBuild:
            return false
        case .translocated, .diskImage, .other:
            return true
        }
    }

    public var badgeText: String {
        switch self {
        case .applications:
            return "В папке «Программы»"
        case .devBuild:
            return "Отладочная сборка"
        case .translocated:
            return "Карантин macOS"
        case .diskImage:
            return "Образ диска (DMG)"
        case .other(let dir):
            let name = (dir as NSString).lastPathComponent
            if name == "Downloads" { return "В папке «Загрузки»" }
            if name == "Desktop" { return "На рабочем столе" }
            return name.isEmpty ? "Вне «Программ»" : "В «\(name)»"
        }
    }
}

public enum AppMoveError: LocalizedError, Equatable {
    case notAppBundle
    case notWritable(String)
    case commandFailed(String)

    public var errorDescription: String? {
        switch self {
        case .notAppBundle:
            return "Автоперенос доступен только для собранного приложения (.app)."
        case .notWritable(let dest):
            return "Нет прав на запись в \(dest). Откройте Finder и перетащите приложение вручную."
        case .commandFailed(let detail):
            return detail.isEmpty ? "Не удалось скопировать приложение в «Программы»." : detail
        }
    }
}

/// Проверка, перенос в `/Applications` и показ приложения в Finder.
public enum AppInstallLocation {
    /// Нормализует путь: тильда → симлинки → firmlink `/System/Volumes/Data/` → `/`.
    static func normalize(_ rawPath: String) -> String {
        let expanded = (rawPath as NSString).expandingTildeInPath
        var path = URL(fileURLWithPath: expanded).resolvingSymlinksInPath().path
        let firmlink = "/System/Volumes/Data/"
        if path.hasPrefix(firmlink) {
            path = "/" + String(path.dropFirst(firmlink.count))
        }
        return path
    }

    public static func classify(bundlePath: String) -> InstallLocationStatus {
        let path = normalize(bundlePath)
        let userApps = normalize("~/Applications")

        // (1) «Программы» — строго по границе слэша.
        if path.hasPrefix("/Applications/") || path.hasPrefix(userApps + "/") {
            return .applications
        }
        // (2) Карантин macOS (App Translocation).
        if path.contains("/AppTranslocation/") {
            return .translocated
        }
        // (3) Отладочные сборки (в том числе на внешнем диске /Volumes/...).
        if path.contains("/.build/")
            || path.contains("/DerivedData/")
            || path.contains("/macos/build/")
            || !path.hasSuffix(".app")
        {
            return .devBuild
        }
        // (4) Образ диска.
        if path.hasPrefix("/Volumes/") {
            return .diskImage
        }
        // (5) Любая другая папка.
        return .other((path as NSString).deletingLastPathComponent)
    }

    public static func current() -> InstallLocationStatus {
        classify(bundlePath: Bundle.main.bundlePath)
    }

    /// Каноническое имя бандла в «Программах».
    public static let canonicalAppName = "OpenSwitcher.app"

    /// Атомарно устанавливает текущий `.app` как `<destRoot>/OpenSwitcher.app`:
    /// `ditto` в staging на том же томе → снятие `com.apple.quarantine` →
    /// `codesign --verify --deep --strict` → `replaceItemAt` / `moveItem`.
    @discardableResult
    public static func moveToApplications(
        bundlePath: String = Bundle.main.bundlePath,
        destRoot: String = "/Applications"
    ) throws -> String {
        let srcPath = (bundlePath as NSString).standardizingPath
        guard srcPath.hasSuffix(".app") else {
            throw AppMoveError.notAppBundle
        }
        let fm = FileManager.default
        guard fm.isWritableFile(atPath: destRoot) else {
            throw AppMoveError.notWritable(destRoot)
        }

        let srcStatus = classify(bundlePath: srcPath)
        let destApp = (destRoot as NSString).appendingPathComponent(canonicalAppName)
        let pid = ProcessInfo.processInfo.processIdentifier
        let stagingApp = (destRoot as NSString).appendingPathComponent(".\(canonicalAppName).staging-\(pid)")
        let stagingURL = URL(fileURLWithPath: stagingApp)
        let destURL = URL(fileURLWithPath: destApp)

        try? fm.removeItem(at: stagingURL)
        defer { try? fm.removeItem(at: stagingURL) }

        let dittoResult = runTool("/usr/bin/ditto", args: [srcPath, stagingApp])
        guard dittoResult.status == 0 else {
            throw AppMoveError.commandFailed(dittoResult.stderr)
        }

        _ = runTool("/usr/bin/xattr", args: ["-dr", "com.apple.quarantine", stagingApp])

        let verify = runTool("/usr/bin/codesign", args: ["--verify", "--deep", "--strict", stagingApp])
        guard verify.status == 0 else {
            let detail = verify.stderr.isEmpty
                ? "Подпись скопированного приложения не прошла проверку."
                : "Подпись скопированного приложения не прошла проверку: \(verify.stderr)"
            throw AppMoveError.commandFailed(detail)
        }

        do {
            if fm.fileExists(atPath: destApp) {
                _ = try fm.replaceItemAt(destURL, withItemAt: stagingURL)
            } else {
                try fm.moveItem(at: stagingURL, to: destURL)
            }
        } catch {
            if isPermissionDenied(error) {
                throw AppMoveError.notWritable(destRoot)
            }
            throw AppMoveError.commandFailed(error.localizedDescription)
        }

        // Автозапуск: только атомарная перезапись plist на диске, без launchctl.
        Autostart.refreshExecutablePathIfEnabled(
            (destApp as NSString).appendingPathComponent("Contents/MacOS/OpenSwitcher")
        )

        // Если приложение было просто распаковано в Downloads/Desktop, убираем дубликат в Корзину,
        // чтобы macOS не путал две копии в списках TCC (образы /Volumes/ и карантин не трогаем).
        if case .other = srcStatus {
            try? fm.trashItem(at: URL(fileURLWithPath: srcPath), resultingItemURL: nil)
        }

        return destApp
    }

    /// `EACCES` / `EPERM` (включая App Management на macOS 13+) и
    /// `NSFileWriteNoPermissionError` → нет прав на запись.
    static func isPermissionDenied(_ error: Error) -> Bool {
        var current: NSError? = error as NSError
        while let ns = current {
            if ns.domain == NSPOSIXErrorDomain,
               ns.code == Int(POSIXErrorCode.EACCES.rawValue) || ns.code == Int(POSIXErrorCode.EPERM.rawValue)
            {
                return true
            }
            if ns.domain == NSCocoaErrorDomain, ns.code == NSFileWriteNoPermissionError {
                return true
            }
            current = ns.userInfo[NSUnderlyingErrorKey] as? NSError
        }
        if let posix = error as? POSIXError, posix.code == .EACCES || posix.code == .EPERM {
            return true
        }
        return false
    }

    /// Показывает текущее приложение в Finder и открывает папку `/Applications` рядом.
    public static func revealForManualMove(bundlePath: String = Bundle.main.bundlePath) {
        let targetURL = URL(fileURLWithPath: bundlePath)
        NSWorkspace.shared.activateFileViewerSelecting([targetURL])
        NSWorkspace.shared.open(URL(fileURLWithPath: "/Applications", isDirectory: true))
    }

    @discardableResult
    static func runTool(_ executable: String, args: [String]) -> (status: Int32, stderr: String) {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: executable)
        proc.arguments = args
        let errPipe = Pipe()
        proc.standardError = errPipe
        proc.standardOutput = FileHandle.nullDevice
        do {
            try proc.run()
            let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
            proc.waitUntilExit()
            let errText = String(data: errData, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            return (proc.terminationStatus, errText)
        } catch {
            return (-1, error.localizedDescription)
        }
    }
}

/// Проверка TCC-прав и безопасный перезапуск процесса (со сбросом `flock`).
public enum Permissions {
    /// Константный bundle ID для `tccutil` (никогда не пустой).
    public static let tccBundleId = "com.openswitcher.app"

    /// Preflight «Мониторинг ввода» (macOS кеширует `false` до конца жизни процесса).
    public static func listenEventGranted() -> Bool { CGPreflightListenEventAccess() }
    /// Preflight права на инжекцию событий (PostEvent).
    public static func postEventGranted() -> Bool { CGPreflightPostEventAccess() }

    /// Регистрирует приложение в списке «Мониторинга ввода» (`CGRequestListenEventAccess`).
    /// Вызывать только при `!AppInstallLocation.current().needsMove`.
    @discardableResult
    public static func requestListenEventAccess() -> Bool { CGRequestListenEventAccess() }

    /// Скрипт ожидания PID `$1` (≤ 60 × 0.1 с = 6 с) с выходом по таймауту.
    static let waitForPidScript =
        "i=0; while kill -0 \"$1\" 2>/dev/null; do "
        + "if [ \"$i\" -ge 60 ]; then exit 0; fi; sleep 0.1; i=$((i+1)); done; "

    /// Скрипт перезапуска: ждёт выхода PID `$1`, пауза 0.15 с, `open -n "$2"`.
    static let relaunchScript = waitForPidScript + "sleep 0.15; open -n \"$2\""

    /// Скрипт сброса TCC: ждёт выхода PID `$1`, `tccutil reset All`, пауза 0.15 с, `open -n "$2"`.
    static let resetTccScript = waitForPidScript
        + "/usr/bin/tccutil reset All \(tccBundleId) >/dev/null 2>&1; sleep 0.15; open -n \"$2\""

    /// Перезапускает `.app`-бандл после выхода текущего процесса, чтобы освободить `flock`
    /// и сбросить кеш `CGPreflightListenEventAccess()` в macOS.
    public static func relaunchApp(appPath: String? = nil) {
        spawnHelperAndExit(script: relaunchScript, name: "openswitcher-relaunch", appPath: appPath)
    }

    /// Сбрасывает все TCC-разрешения `com.openswitcher.app` отвязанным хелпером
    /// (после выхода текущего процесса) и перезапускает приложение.
    public static func resetTccAndRelaunch(appPath: String? = nil) {
        spawnHelperAndExit(script: resetTccScript, name: "openswitcher-reset-tcc", appPath: appPath)
    }

    private static func spawnHelperAndExit(script: String, name: String, appPath: String?) {
        let rawPath = appPath ?? Bundle.main.bundlePath
        let targetPath = (rawPath as NSString).standardizingPath
        let pid = ProcessInfo.processInfo.processIdentifier

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/bin/sh")
        proc.arguments = ["-c", script, name, String(pid), targetPath]
        proc.standardInput = FileHandle.nullDevice
        proc.standardOutput = FileHandle.nullDevice
        proc.standardError = FileHandle.nullDevice
        do {
            try proc.run()
        } catch {
            NSLog("OpenSwitcher helper spawn failed: \(error.localizedDescription)")
            return
        }

        // Немедленный выход: dirty-алерт настроек не должен блокировать перезапуск.
        DispatchQueue.main.async {
            NSApp.windows.forEach { $0.orderOut(nil) }
            exit(0)
        }
    }
}

/// Честная трёхуровневая оценка права «Мониторинг ввода» с учётом кеширования TCC в macOS.
public enum OnboardingListenState: Equatable {
    case granted
    case needsRestart
    case denied
}

/// Итоговое состояние онбординга и пошаговой настройки.
public struct OnboardingAssessment: Equatable {
    public let location: InstallLocationStatus
    public let accessibilityGranted: Bool
    public let listenState: OnboardingListenState

    public var needsRestart: Bool {
        listenState == .needsRestart
    }

    public var allReady: Bool {
        !location.needsMove && accessibilityGranted && listenState == .granted
    }

    public var remainingStepsCount: Int {
        (location.needsMove ? 1 : 0)
            + (accessibilityGranted ? 0 : 1)
            + (listenState == .granted ? 0 : 1)
    }

    public static func evaluate(
        location: InstallLocationStatus,
        accessibilityGranted: Bool,
        listenGranted: Bool,
        tapAlive: Bool
    ) -> OnboardingAssessment {
        let listenState: OnboardingListenState
        if listenGranted {
            listenState = .granted
        } else if tapAlive {
            listenState = .needsRestart
        } else {
            listenState = .denied
        }
        return OnboardingAssessment(
            location: location,
            accessibilityGranted: accessibilityGranted,
            listenState: listenState
        )
    }
}
