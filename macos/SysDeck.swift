import AppKit
import Darwin
import Foundation
import WebKit

// MARK: - macOS Native Telemetry Collector

final class MacTelemetry {
    private var prevTicks: [(user: UInt64, sys: UInt64, idle: UInt64, nice: UInt64)] = []
    private var prevNet: (rx: UInt64, tx: UInt64, ts: TimeInterval)? = nil
    private let chipName: String
    private let modelName: String
    private let totalRamBytes: UInt64
    private let coreCount: Int

    init() {
        chipName = MacTelemetry.sysctlString("machdep.cpu.brand_string")
            ?? MacTelemetry.runCmd("/usr/sbin/sysctl", ["-n", "machdep.cpu.brand_string"]).trimmingCharacters(in: .whitespacesAndNewlines)
        modelName = MacTelemetry.sysctlString("hw.model") ?? "Mac"
        totalRamBytes = ProcessInfo.processInfo.physicalMemory
        coreCount = ProcessInfo.processInfo.processorCount
    }

    static func sysctlString(_ name: String) -> String? {
        var size: size_t = 0
        guard sysctlbyname(name, nil, &size, nil, 0) == 0, size > 0 else { return nil }
        var buf = [CChar](repeating: 0, count: size)
        guard sysctlbyname(name, &buf, &size, nil, 0) == 0 else { return nil }
        return String(cString: buf)
    }

    static func runCmd(_ path: String, _ args: [String], timeoutSec: TimeInterval = 4.0) -> String {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: path)
        p.arguments = args
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = FileHandle.nullDevice
        do {
            try p.run()
        } catch {
            return ""
        }
        let deadline = Date().addingTimeInterval(timeoutSec)
        while p.isRunning && Date() < deadline {
            Thread.sleep(forTimeInterval: 0.03)
        }
        if p.isRunning { p.terminate() }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        return String(data: data, encoding: .utf8) ?? ""
    }

    func cpuLoads() -> (total: Double, perCore: [Double]) {
        var numCPUs: natural_t = 0
        var cpuInfo: processor_info_array_t?
        var numCpuInfo: mach_msg_type_number_t = 0
        let res = host_processor_info(
            mach_host_self(),
            PROCESSOR_CPU_LOAD_INFO,
            &numCPUs,
            &cpuInfo,
            &numCpuInfo
        )
        guard res == KERN_SUCCESS, let info = cpuInfo else { return (0, []) }
        defer {
            let size = vm_size_t(numCpuInfo) * vm_size_t(MemoryLayout<integer_t>.stride)
            vm_deallocate(mach_task_self_, vm_address_t(bitPattern: info), size)
        }
        let count = Int(numCPUs)
        var current: [(UInt64, UInt64, UInt64, UInt64)] = []
        var loads: [Double] = []
        for i in 0..<count {
            let base = i * Int(CPU_STATE_MAX)
            let u = UInt64(bitPattern: Int64(info[base + Int(CPU_STATE_USER)]))
            let s = UInt64(bitPattern: Int64(info[base + Int(CPU_STATE_SYSTEM)]))
            let id = UInt64(bitPattern: Int64(info[base + Int(CPU_STATE_IDLE)]))
            let n = UInt64(bitPattern: Int64(info[base + Int(CPU_STATE_NICE)]))
            current.append((u, s, id, n))
            if i < prevTicks.count {
                let du = u &- prevTicks[i].user
                let ds = s &- prevTicks[i].sys
                let did = id &- prevTicks[i].idle
                let dn = n &- prevTicks[i].nice
                let tot = du + ds + did + dn
                loads.append(tot > 0 ? (Double(du + ds + dn) / Double(tot)) * 100.0 : 0)
            } else {
                loads.append(0)
            }
        }
        prevTicks = current
        let avg = loads.isEmpty ? 0 : loads.reduce(0, +) / Double(loads.count)
        return (avg, loads)
    }

    func memoryStats() -> [String: Double] {
        var stats = vm_statistics64()
        var count = mach_msg_type_number_t(MemoryLayout<vm_statistics64_data_t>.size / MemoryLayout<integer_t>.size)
        let res = withUnsafeMutablePointer(to: &stats) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) {
                host_statistics64(mach_host_self(), HOST_VM_INFO64, $0, &count)
            }
        }
        var pageSize: vm_size_t = 0
        host_page_size(mach_host_self(), &pageSize)
        let ps = Double(pageSize > 0 ? pageSize : 4096)
        let totalGb = Double(totalRamBytes) / 1_073_741_824.0
        guard res == KERN_SUCCESS else {
            return ["totalGb": totalGb, "usedGb": 0, "pct": 0, "activeGb": 0, "wiredGb": 0, "compressedGb": 0]
        }
        let activeGb = Double(stats.active_count) * ps / 1_073_741_824.0
        let wiredGb = Double(stats.wire_count) * ps / 1_073_741_824.0
        let compressedGb = Double(stats.compressor_page_count) * ps / 1_073_741_824.0
        let usedGb = activeGb + wiredGb + compressedGb
        return [
            "totalGb": round(totalGb * 10) / 10,
            "usedGb": round(usedGb * 10) / 10,
            "activeGb": round(activeGb * 10) / 10,
            "wiredGb": round(wiredGb * 10) / 10,
            "compressedGb": round(compressedGb * 10) / 10,
            "pct": totalGb > 0 ? min(100, (usedGb / totalGb) * 100.0) : 0
        ]
    }

    func networkRates() -> [String: Double] {
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return ["rxKbps": 0, "txKbps": 0] }
        defer { freeifaddrs(ifaddr) }
        var rx: UInt64 = 0
        var tx: UInt64 = 0
        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let cur = ptr {
            let name = String(cString: cur.pointee.ifa_name)
            if name != "lo0", let addr = cur.pointee.ifa_addr, addr.pointee.sa_family == UInt8(AF_LINK),
               let dataPtr = cur.pointee.ifa_data {
                let net = dataPtr.assumingMemoryBound(to: if_data.self).pointee
                rx &+= UInt64(net.ifi_ibytes)
                tx &+= UInt64(net.ifi_obytes)
            }
            ptr = cur.pointee.ifa_next
        }
        let now = Date().timeIntervalSince1970
        defer { prevNet = (rx, tx, now) }
        guard let prev = prevNet, now > prev.ts else { return ["rxKbps": 0, "txKbps": 0] }
        let dt = now - prev.ts
        let drx = rx >= prev.rx ? Double(rx - prev.rx) : 0
        let dtx = tx >= prev.tx ? Double(tx - prev.tx) : 0
        return [
            "rxKbps": (drx / dt) / 1024.0,
            "txKbps": (dtx / dt) / 1024.0
        ]
    }

    func diskStats() -> [String: Double] {
        let attrs = (try? FileManager.default.attributesOfFileSystem(forPath: "/")) ?? [:]
        let total = (attrs[.systemSize] as? NSNumber)?.doubleValue ?? 0
        let free = (attrs[.systemFreeSize] as? NSNumber)?.doubleValue ?? 0
        let used = max(0, total - free)
        return [
            "totalGb": round((total / 1_073_741_824.0) * 10) / 10,
            "freeGb": round((free / 1_073_741_824.0) * 10) / 10,
            "usedGb": round((used / 1_073_741_824.0) * 10) / 10,
            "pct": total > 0 ? (used / total) * 100.0 : 0
        ]
    }

    func batteryInfo() -> [String: Any] {
        let out = MacTelemetry.runCmd("/usr/bin/pmset", ["-g", "batt"])
        let hasBatt = out.contains("InternalBattery")
        if !hasBatt {
            return ["present": false, "pct": 0, "state": "AC Power (Desktop)"]
        }
        var pct = 0
        if let r = out.range(of: #"\d+%"#, options: .regularExpression) {
            pct = Int(out[r].dropLast()) ?? 0
        }
        let charging = out.contains("charging") && !out.contains("discharging")
        let ac = out.contains("AC Power")
        let state = charging ? "Charging" : (ac ? "AC Power" : "On Battery")
        var cycles = 0
        let ioreg = MacTelemetry.runCmd("/usr/sbin/ioreg", ["-rn", "AppleSmartBattery"])
        if let cr = ioreg.range(of: #""CycleCount"\s*=\s*(\d+)"#, options: .regularExpression) {
            let match = String(ioreg[cr])
            if let nr = match.range(of: #"\d+"#, options: .regularExpression) {
                cycles = Int(match[nr]) ?? 0
            }
        }
        return ["present": true, "pct": pct, "state": state, "cycles": cycles, "charging": charging]
    }

    func thermalLabel() -> String {
        switch ProcessInfo.processInfo.thermalState {
        case .nominal: return "Nominal"
        case .fair: return "Fair"
        case .serious: return "Serious"
        case .critical: return "Critical"
        @unknown default: return "Unknown"
        }
    }

    func loadAverage() -> [Double] {
        var loads = [Double](repeating: 0, count: 3)
        getloadavg(&loads, 3)
        return loads.map { round($0 * 100) / 100 }
    }

    func snapshot(keepAwake: Bool) -> [String: Any] {
        let cpu = cpuLoads()
        return [
            "host": Host.current().localizedName ?? ProcessInfo.processInfo.hostName,
            "model": modelName,
            "chip": chipName.isEmpty ? "Apple Silicon / x86_64" : chipName,
            "os": ProcessInfo.processInfo.operatingSystemVersionString,
            "cores": coreCount,
            "uptimeSec": Int(ProcessInfo.processInfo.systemUptime),
            "thermal": thermalLabel(),
            "loadAvg": loadAverage(),
            "cpuTotal": round(cpu.total * 10) / 10,
            "cpuCores": cpu.perCore.map { round($0 * 10) / 10 },
            "memory": memoryStats(),
            "disk": diskStats(),
            "network": networkRates(),
            "battery": batteryInfo(),
            "keepAwake": keepAwake
        ]
    }

    func topProcesses() -> [[String: Any]] {
        let raw = MacTelemetry.runCmd("/bin/ps", ["-axo", "pid,pcpu,pmem,rss,comm", "-r"])
        let lines = raw.split(separator: "\n").dropFirst().prefix(40)
        var list: [[String: Any]] = []
        for line in lines {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            let parts = trimmed.split(maxSplits: 4, whereSeparator: { $0.isWhitespace })
            guard parts.count >= 5, let pid = Int(parts[0]) else { continue }
            let name = URL(fileURLWithPath: String(parts[4])).lastPathComponent
            list.append([
                "pid": pid,
                "cpu": Double(parts[1]) ?? 0,
                "mem": Double(parts[2]) ?? 0,
                "rssMb": round(((Double(parts[3]) ?? 0) / 1024.0) * 10) / 10,
                "name": name
            ])
        }
        return list
    }

    func listeningPorts() -> [[String: Any]] {
        let raw = MacTelemetry.runCmd("/usr/sbin/lsof", ["-iTCP", "-sTCP:LISTEN", "-n", "-P"])
        var out: [[String: Any]] = []
        for line in raw.split(separator: "\n").dropFirst().prefix(60) {
            let parts = line.split(whereSeparator: { $0.isWhitespace })
            guard parts.count >= 9 else { continue }
            out.append([
                "cmd": String(parts[0]),
                "pid": Int(parts[1]) ?? 0,
                "user": String(parts[2]),
                "address": String(parts[8])
            ])
        }
        return out
    }

    func resolveAgy() -> String? {
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        let candidates = ["\(home)/.local/bin/agy", "/opt/homebrew/bin/agy", "/usr/local/bin/agy"]
        return candidates.first { FileManager.default.isExecutableFile(atPath: $0) }
    }
}

// MARK: - App Delegate & WKWebView Bridge

final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate, WKScriptMessageHandler {
    private var statusItem: NSStatusItem!
    private var window: NSWindow!
    private var webView: WKWebView!
    private var timer: Timer?
    private var caffeinateProc: Process?
    private let telemetry = MacTelemetry()
    private let isSmoke = CommandLine.arguments.contains("--smoke-test")

    func applicationDidFinishLaunching(_ notification: Notification) {
        setupMenus()
        setupWindow()
        _ = telemetry.cpuLoads() // prime CPU delta

        if isSmoke {
            let snap = telemetry.snapshot(keepAwake: false)
            print("SYSDECK_SMOKE_REPORT={\"smokeOk\":true,\"cores\":\(snap["cores"] ?? 0)}")
            fflush(stdout)
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) { NSApp.terminate(nil) }
            return
        }

        timer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
            self?.pushTelemetry()
        }
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    func applicationWillTerminate(_ notification: Notification) {
        timer?.invalidate()
        caffeinateProc?.terminate()
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        sender.orderOut(nil)
        return false
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag { window.makeKeyAndOrderFront(nil) }
        return true
    }

    private func setupMenus() {
        let mainMenu = NSMenu()
        let appItem = NSMenuItem()
        mainMenu.addItem(appItem)
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "Show SysDeck", action: #selector(showWin), keyEquivalent: "0").target = self
        appMenu.addItem(NSMenuItem.separator())
        appMenu.addItem(withTitle: "Quit SysDeck", action: #selector(quitApp), keyEquivalent: "q").target = self
        appItem.submenu = appMenu

        let editItem = NSMenuItem()
        mainMenu.addItem(editItem)
        let editMenu = NSMenu(title: "Edit")
        editMenu.addItem(withTitle: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(withTitle: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        editItem.submenu = editMenu
        NSApp.mainMenu = mainMenu

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusItem.button?.title = "SYS"
        statusItem.button?.font = .monospacedSystemFont(ofSize: 11, weight: .bold)
        let m = NSMenu()
        m.addItem(withTitle: "Open SysDeck", action: #selector(showWin), keyEquivalent: "").target = self
        m.addItem(withTitle: "Toggle Keep Awake", action: #selector(toggleAwake), keyEquivalent: "").target = self
        m.addItem(NSMenuItem.separator())
        m.addItem(withTitle: "Activity Monitor", action: #selector(openActivityMonitor), keyEquivalent: "").target = self
        m.addItem(NSMenuItem.separator())
        m.addItem(withTitle: "Quit SysDeck", action: #selector(quitApp), keyEquivalent: "q").target = self
        statusItem.menu = m
    }

    private func setupWindow() {
        let cfg = WKWebViewConfiguration()
        cfg.userContentController.add(self, name: "sysdeck")
        webView = WKWebView(frame: .zero, configuration: cfg)

        let screen = NSScreen.main?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1280, height: 820)
        let w = min(1360, screen.width * 0.9)
        let h = min(880, screen.height * 0.9)
        window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: w, height: h),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = "SysDeck — macOS"
        window.minSize = NSSize(width: 900, height: 600)
        window.center()
        window.delegate = self
        window.contentView = webView

        if let url = Bundle.main.url(forResource: "index", withExtension: "html", subdirectory: "ui") {
            webView.loadFileURL(url, allowingReadAccessTo: url.deletingLastPathComponent())
        }
    }

    private func sendToUI(event: String, payload: Any) {
        guard let data = try? JSONSerialization.data(withJSONObject: ["event": event, "payload": payload]),
              let json = String(data: data, encoding: .utf8) else { return }
        DispatchQueue.main.async { [weak self] in
            self?.webView.evaluateJavaScript("window.sysdeckReceive && window.sysdeckReceive(\(json));", completionHandler: nil)
        }
    }

    private func pushTelemetry() {
        let awake = caffeinateProc?.isRunning == true
        let snap = telemetry.snapshot(keepAwake: awake)
        if let cpu = snap["cpuTotal"] as? Double, let mem = (snap["memory"] as? [String: Double])?["pct"] {
            DispatchQueue.main.async { [weak self] in
                self?.statusItem.button?.title = String(format: "%.0f%% · %.0f%%", cpu, mem)
            }
        }
        sendToUI(event: "telemetry", payload: snap)
    }

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        guard let body = message.body as? [String: Any], let action = body["action"] as? String else { return }
        switch action {
        case "init":
            pushTelemetry()
            DispatchQueue.global(qos: .utility).async { [weak self] in
                guard let self else { return }
                self.sendToUI(event: "processes", payload: self.telemetry.topProcesses())
                self.sendToUI(event: "ports", payload: self.telemetry.listeningPorts())
            }
        case "refreshProcesses":
            DispatchQueue.global(qos: .utility).async { [weak self] in
                guard let self else { return }
                self.sendToUI(event: "processes", payload: self.telemetry.topProcesses())
            }
        case "refreshPorts":
            DispatchQueue.global(qos: .utility).async { [weak self] in
                guard let self else { return }
                self.sendToUI(event: "ports", payload: self.telemetry.listeningPorts())
            }
        case "killProcess":
            if let pid = body["pid"] as? Int, pid > 1 {
                kill(pid_t(pid), (body["force"] as? Bool == true) ? SIGKILL : SIGTERM)
                DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 0.4) { [weak self] in
                    guard let self else { return }
                    self.sendToUI(event: "processes", payload: self.telemetry.topProcesses())
                }
            }
        case "toggleAwake":
            toggleAwake()
            pushTelemetry()
        case "flushDns":
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                _ = MacTelemetry.runCmd("/usr/bin/dscacheutil", ["-flushcache"])
                self?.sendToUI(event: "toast", payload: "DNS cache flushed (dscacheutil).")
            }
        case "openActivityMonitor":
            openActivityMonitor()
        case "checkUpdates":
            DispatchQueue.global(qos: .utility).async { [weak self] in
                let macUpd = MacTelemetry.runCmd("/usr/sbin/softwareupdate", ["-l"], timeoutSec: 12)
                var brewOut = "Homebrew not installed"
                for brew in ["/opt/homebrew/bin/brew", "/usr/local/bin/brew"] {
                    if FileManager.default.isExecutableFile(atPath: brew) {
                        brewOut = MacTelemetry.runCmd(brew, ["outdated"], timeoutSec: 12)
                        if brewOut.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                            brewOut = "All Homebrew packages are up to date."
                        }
                        break
                    }
                }
                self?.sendToUI(event: "updates", payload: ["macos": macUpd.trimmingCharacters(in: .whitespacesAndNewlines), "brew": brewOut.trimmingCharacters(in: .whitespacesAndNewlines)])
            }
        case "askAgy":
            let prompt = (body["prompt"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            guard !prompt.isEmpty else { return }
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                guard let self else { return }
                guard let agy = self.telemetry.resolveAgy() else {
                    self.sendToUI(event: "aiReply", payload: "Antigravity CLI (`agy`) not found. Install it and ensure it's in `~/.local/bin/agy` or `/opt/homebrew/bin/agy`.")
                    return
                }
                let snap = self.telemetry.snapshot(keepAwake: self.caffeinateProc?.isRunning == true)
                let ctx = "Live macOS telemetry: \(String(describing: snap["chip"] ?? "")), CPU \(String(describing: snap["cpuTotal"] ?? 0))%, RAM \(String(describing: snap["memory"] ?? "")), Disk \(String(describing: snap["disk"] ?? "")), Thermal \(String(describing: snap["thermal"] ?? "")). User question: \(prompt)"
                let reply = MacTelemetry.runCmd(agy, ["--model", "gemini-helium-low", "-p", ctx], timeoutSec: 45)
                self.sendToUI(event: "aiReply", payload: reply.isEmpty ? "No response received from agy." : reply)
            }
        default:
            break
        }
    }

    @objc private func showWin() {
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func openActivityMonitor() {
        NSWorkspace.shared.open(URL(fileURLWithPath: "/System/Applications/Utilities/Activity Monitor.app"))
    }

    @objc private func toggleAwake() {
        if caffeinateProc?.isRunning == true {
            caffeinateProc?.terminate()
            caffeinateProc = nil
        } else {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/usr/bin/caffeinate")
            p.arguments = ["-d", "-i"]
            try? p.run()
            caffeinateProc = p
        }
    }

    @objc private func quitApp() {
        caffeinateProc?.terminate()
        NSApp.terminate(nil)
    }
}

let app = NSApplication.shared
app.setActivationPolicy(.regular)
let delegate = AppDelegate()
app.delegate = delegate
app.run()
