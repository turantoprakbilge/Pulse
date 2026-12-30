#!/usr/bin/env python3
"""SysDeck for Linux — Native GTK3 + WebKit2GTK 4.1 system telemetry instrument."""

import json
import os
import pathlib
import platform
import re
import shutil
import signal
import socket
import subprocess
import sys
import threading
import time

import gi

gi.require_version("Gtk", "3.0")
gi.require_version("WebKit2", "4.1")
from gi.repository import GLib, Gtk, WebKit2

try:
    gi.require_version("AyatanaAppIndicator3", "0.1")
    from gi.repository import AyatanaAppIndicator3

    HAS_INDICATOR = True
except (ImportError, ValueError):
    HAS_INDICATOR = False


SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
UI_HTML = SCRIPT_DIR / "ui" / "index.html"
ICON_PATH = SCRIPT_DIR.parent / "sysdeck-256.png"
IS_SMOKE = "--smoke-test" in sys.argv


def run_cmd(cmd, timeout=5.0):
    try:
        res = subprocess.run(
            cmd,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            timeout=timeout,
            check=False,
        )
        return res.stdout or ""
    except (FileNotFoundError, subprocess.TimeoutExpired, OSError):
        return ""


def read_text(path):
    try:
        return pathlib.Path(path).read_text(encoding="utf-8", errors="ignore").replace("\x00", "").strip()
    except OSError:
        return ""


def copy_clipboard(text):
    for cmd in (["wl-copy"], ["xclip", "-selection", "clipboard"], ["xsel", "--clipboard", "--input"]):
        if shutil.which(cmd[0]):
            try:
                subprocess.run(cmd, input=text, text=True, timeout=3, check=False)
                return True
            except (subprocess.TimeoutExpired, OSError):
                pass
    return False


class LinuxTelemetry:
    def __init__(self):
        self.prev_cpu = {}
        self.prev_net = None
        self.model = self._detect_model()
        self.os_label = self._detect_os()
        self.arch = platform.machine()
        self.cores = os.cpu_count() or 1
        self.host = socket.gethostname()

    def _detect_model(self):
        for p in (
            "/sys/firmware/devicetree/base/model",
            "/sys/class/dmi/id/product_name",
        ):
            val = read_text(p)
            if val:
                return val
        return "Linux Machine"

    def _detect_os(self):
        txt = read_text("/etc/os-release")
        m = re.search(r'^PRETTY_NAME="?(.*?)"?$', txt, re.M)
        if m:
            return m.group(1)
        return f"Linux {platform.release()}"

    def cpu_loads(self):
        raw = read_text("/proc/stat")
        cur = {}
        per_core = []
        total = 0.0
        for line in raw.splitlines():
            if not line.startswith("cpu"):
                continue
            parts = line.split()
            name = parts[0]
            if name != "cpu" and not name[3:].isdigit():
                continue
            nums = [int(x) for x in parts[1:9]]
            while len(nums) < 8:
                nums.append(0)
            idle = nums[3] + nums[4]
            tot = sum(nums)
            cur[name] = (tot, idle)
            prev = self.prev_cpu.get(name)
            pct = 0.0
            if prev:
                dt = tot - prev[0]
                di = idle - prev[1]
                if dt > 0:
                    pct = max(0.0, min(100.0, ((dt - di) / dt) * 100.0))
            if name == "cpu":
                total = pct
            else:
                per_core.append((int(name[3:]), round(pct, 1)))
        self.prev_cpu = cur
        per_core.sort(key=lambda x: x[0])
        return round(total, 1), [v for _, v in per_core]

    def memory_stats(self):
        vals = {}
        for line in read_text("/proc/meminfo").splitlines():
            m = re.match(r"^(\w+):\s+(\d+)\s*kB", line)
            if m:
                vals[m.group(1)] = int(m.group(2))
        total_kb = vals.get("MemTotal", 0)
        avail_kb = vals.get("MemAvailable", vals.get("MemFree", 0))
        cached_kb = vals.get("Cached", 0) + vals.get("Buffers", 0)
        used_kb = max(0, total_kb - avail_kb)
        swap_total_kb = vals.get("SwapTotal", 0)
        swap_free_kb = vals.get("SwapFree", 0)
        swap_used_kb = max(0, swap_total_kb - swap_free_kb)
        total_gb = total_kb / (1024 * 1024)
        used_gb = used_kb / (1024 * 1024)
        return {
            "totalGb": round(total_gb, 1),
            "usedGb": round(used_gb, 1),
            "cachedGb": round(cached_kb / (1024 * 1024), 1),
            "swapUsedGb": round(swap_used_kb / (1024 * 1024), 1),
            "swapTotalGb": round(swap_total_kb / (1024 * 1024), 1),
            "pct": round((used_kb / total_kb) * 100.0, 1) if total_kb else 0.0,
        }

    def disk_stats(self):
        st = os.statvfs("/")
        total = st.f_blocks * st.f_frsize
        free = st.f_bavail * st.f_frsize
        used = max(0, total - (st.f_bfree * st.f_frsize))
        return {
            "totalGb": round(total / (1024**3), 1),
            "freeGb": round(free / (1024**3), 1),
            "usedGb": round(used / (1024**3), 1),
            "pct": round((used / total) * 100.0, 1) if total else 0.0,
        }

    def network_rates(self):
        rx = 0
        tx = 0
        for line in read_text("/proc/net/dev").splitlines()[2:]:
            if ":" not in line:
                continue
            iface, rest = line.split(":", 1)
            iface = iface.strip()
            if iface == "lo":
                continue
            cols = rest.split()
            if len(cols) >= 9:
                rx += int(cols[0])
                tx += int(cols[8])
        now = time.monotonic()
        prev = self.prev_net
        self.prev_net = (rx, tx, now)
        if not prev or now <= prev[2]:
            return {"rxKbps": 0.0, "txKbps": 0.0}
        dt = now - prev[2]
        drx = max(0, rx - prev[0])
        dtx = max(0, tx - prev[1])
        return {"rxKbps": round((drx / dt) / 1024.0, 1), "txKbps": round((dtx / dt) / 1024.0, 1)}

    def battery_info(self):
        ps_root = pathlib.Path("/sys/class/power_supply")
        if ps_root.is_dir():
            for d in sorted(ps_root.iterdir()):
                if d.name.startswith("hidpp_") or "mouse" in d.name.lower() or "keyboard" in d.name.lower():
                    continue
                if read_text(d / "type") != "Battery":
                    continue
                cap = read_text(d / "capacity")
                status = read_text(d / "status")
                if cap.isdigit():
                    cycles = read_text(d / "cycle_count")
                    detail_parts = []
                    pwr = read_text(d / "power_now")
                    if pwr.isdigit() and int(pwr) > 0:
                        detail_parts.append(f"{int(pwr) / 1e6:.1f} W")
                    if cycles.isdigit() and int(cycles) > 0:
                        detail_parts.append(f"{cycles} cycles")
                    return {
                        "present": True,
                        "pct": int(cap),
                        "state": status or "Battery",
                        "detail": " · ".join(detail_parts),
                    }
        if shutil.which("upower"):
            out = run_cmd(["upower", "-d"], timeout=2.5)
            pct_m = re.search(r"device:\s+.*battery.*?(?:percentage:\s+(\d+)%)", out, re.S | re.I)
            if pct_m:
                pct_val = int(pct_m.group(1))
                state_m = re.search(r"state:\s+([a-z\-]+)", out[pct_m.start() : pct_m.end() + 200], re.I)
                st_raw = state_m.group(1).lower() if state_m else "unknown"
                if not (pct_val == 0 and st_raw in ("unknown", "")):
                    return {
                        "present": True,
                        "pct": pct_val,
                        "state": st_raw.replace("-", " ").title(),
                        "detail": "upower",
                    }
        return {"present": False, "pct": 0, "state": "Unavailable", "detail": ""}

    def thermal_zones(self):
        zones = []
        tz_root = pathlib.Path("/sys/class/thermal")
        if tz_root.is_dir():
            for d in sorted(tz_root.glob("thermal_zone*")):
                tname = read_text(d / "type")
                tval = read_text(d / "temp")
                if not tname or not tval.lstrip("-").isdigit():
                    continue
                tc = int(tval) / 1000.0
                if -20.0 < tc < 150.0:
                    zones.append({"name": tname, "tempC": round(tc, 1)})
        zones.sort(key=lambda z: z["tempC"], reverse=True)
        return zones[:12]

    def snapshot(self, keep_awake=False):
        cpu_total, cpu_cores = self.cpu_loads()
        zones = self.thermal_zones()
        peak_c = zones[0]["tempC"] if zones else None
        if peak_c is None:
            therm_label = "Nominal"
        elif peak_c >= 88:
            therm_label = f"{peak_c:.0f}°C · Hot"
        elif peak_c >= 72:
            therm_label = f"{peak_c:.0f}°C · Warm"
        else:
            therm_label = f"{peak_c:.0f}°C · Nominal"
        load_parts = read_text("/proc/loadavg").split()[:3]
        uptime_raw = read_text("/proc/uptime").split()
        uptime_sec = int(float(uptime_raw[0])) if uptime_raw else 0
        return {
            "host": self.host,
            "model": self.model,
            "arch": self.arch,
            "os": self.os_label,
            "cores": self.cores,
            "uptimeSec": uptime_sec,
            "thermal": therm_label,
            "thermals": zones,
            "loadAvg": [float(x) for x in load_parts] if load_parts else [0.0, 0.0, 0.0],
            "cpuTotal": cpu_total,
            "cpuCores": cpu_cores,
            "memory": self.memory_stats(),
            "disk": self.disk_stats(),
            "network": self.network_rates(),
            "battery": self.battery_info(),
            "keepAwake": keep_awake,
        }

    def top_processes(self):
        out = run_cmd(["ps", "-eo", "pid,pcpu,pmem,rss,comm", "--sort=-pcpu"], timeout=3.0)
        items = []
        for line in out.splitlines()[1:45]:
            parts = line.split(None, 4)
            if len(parts) < 5:
                continue
            try:
                pid = int(parts[0])
                items.append(
                    {
                        "pid": pid,
                        "cpu": float(parts[1]),
                        "mem": float(parts[2]),
                        "rssMb": round(float(parts[3]) / 1024.0, 1),
                        "name": parts[4].strip(),
                    }
                )
            except ValueError:
                continue
        return items

    def listening_ports(self):
        out = run_cmd(["ss", "-tlnp"], timeout=3.0)
        items = []
        for line in out.splitlines()[1:80]:
            parts = line.split()
            if len(parts) < 4:
                continue
            state = parts[0]
            local_addr = parts[3]
            proc_info = " ".join(parts[5:]) if len(parts) > 5 else ""
            m_name = re.search(r'"([^"]+)"', proc_info)
            m_pid = re.search(r"pid=(\d+)", proc_info)
            items.append(
                {
                    "pid": int(m_pid.group(1)) if m_pid else 0,
                    "cmd": m_name.group(1) if m_name else "—",
                    "state": state,
                    "address": local_addr,
                }
            )
        return items

    def resolve_agy(self):
        home = pathlib.Path.home()
        for c in (home / ".local" / "bin" / "agy", pathlib.Path("/usr/local/bin/agy")):
            if c.is_file() and os.access(c, os.X_OK):
                return str(c)
        return shutil.which("agy")


class SysDeckApp:
    def __init__(self):
        self.telemetry = LinuxTelemetry()
        self.inhibit_proc = None
        self.window = None
        self.webview = None
        self.indicator = None
        self.timer_id = None

    def build(self):
        self.window = Gtk.Window(title="SysDeck — Linux")
        self.window.set_default_size(1240, 820)
        self.window.set_size_request(860, 560)
        self.window.set_position(Gtk.WindowPosition.CENTER)
        if ICON_PATH.exists():
            try:
                self.window.set_icon_from_file(str(ICON_PATH))
            except Exception:
                pass
        self.window.connect("delete-event", self._on_delete)

        ucm = WebKit2.UserContentManager()
        ucm.register_script_message_handler("sysdeck")
        ucm.connect("script-message-received::sysdeck", self._on_message)

        settings = WebKit2.Settings()
        settings.set_enable_javascript(True)
        settings.set_allow_file_access_from_file_urls(True)
        settings.set_enable_developer_extras(False)

        self.webview = WebKit2.WebView.new_with_user_content_manager(ucm)
        self.webview.set_settings(settings)
        self.webview.load_uri(UI_HTML.as_uri())

        self.window.add(self.webview)
        self.window.show_all()

        if HAS_INDICATOR and not IS_SMOKE:
            self._build_tray()

        self.telemetry.cpu_loads()
        self.telemetry.network_rates()
        self.timer_id = GLib.timeout_add_seconds(2, self._tick)

    def _build_tray(self):
        icon_name = str(ICON_PATH) if ICON_PATH.exists() else "utilities-system-monitor"
        self.indicator = AyatanaAppIndicator3.Indicator.new(
            "sysdeck-linux",
            icon_name,
            AyatanaAppIndicator3.IndicatorCategory.SYSTEM_SERVICES,
        )
        self.indicator.set_status(AyatanaAppIndicator3.IndicatorStatus.ACTIVE)
        menu = Gtk.Menu()
        show_item = Gtk.MenuItem(label="Open SysDeck")
        show_item.connect("activate", lambda *_: self._show_window())
        awake_item = Gtk.MenuItem(label="Toggle Keep Awake")
        awake_item.connect("activate", lambda *_: (self._toggle_awake(), self._push_telemetry()))
        mon_item = Gtk.MenuItem(label="System Monitor")
        mon_item.connect("activate", lambda *_: self._open_monitor())
        quit_item = Gtk.MenuItem(label="Quit SysDeck")
        quit_item.connect("activate", lambda *_: self._quit())
        for item in (show_item, awake_item, Gtk.SeparatorMenuItem(), mon_item, Gtk.SeparatorMenuItem(), quit_item):
            menu.append(item)
        menu.show_all()
        self.indicator.set_menu(menu)

    def _show_window(self):
        self.window.show_all()
        self.window.present()

    def _on_delete(self, *_args):
        if HAS_INDICATOR and not IS_SMOKE:
            self.window.hide()
            return True
        self._quit()
        return False

    def _quit(self):
        if self.timer_id:
            GLib.source_remove(self.timer_id)
            self.timer_id = None
        if self.inhibit_proc and self.inhibit_proc.poll() is None:
            self.inhibit_proc.terminate()
        Gtk.main_quit()

    def _send(self, event, payload):
        data = json.dumps({"event": event, "payload": payload})
        js = f"window.sysdeckReceive && window.sysdeckReceive({data});"
        GLib.idle_add(lambda: (self.webview.evaluate_javascript(js, -1, None, None, None, None, None), False)[1])

    def _push_telemetry(self):
        awake = bool(self.inhibit_proc and self.inhibit_proc.poll() is None)
        snap = self.telemetry.snapshot(keep_awake=awake)
        if self.indicator:
            self.indicator.set_label(f"{snap['cpuTotal']:.0f}% · {snap['memory']['pct']:.0f}%", "100% · 100%")
        self._send("telemetry", snap)

    def _tick(self):
        self._push_telemetry()
        return True

    def _toggle_awake(self):
        if self.inhibit_proc and self.inhibit_proc.poll() is None:
            self.inhibit_proc.terminate()
            self.inhibit_proc = None
            self._send("toast", "Keep Awake disabled.")
            return
        if shutil.which("systemd-inhibit"):
            self.inhibit_proc = subprocess.Popen(
                ["systemd-inhibit", "--what=idle:sleep", "--who=SysDeck", "--why=User toggled Keep Awake", "sleep", "infinity"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            self._send("toast", "Keep Awake enabled (systemd-inhibit).")
        else:
            self._send("toast", "systemd-inhibit not available.")

    def _open_monitor(self):
        for cmd in (["gnome-system-monitor"], ["missioncenter"], ["xfce4-taskmanager"]):
            if shutil.which(cmd[0]):
                subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                return
        self._send("toast", "No system monitor app found.")

    def _on_message(self, _ucm, js_result):
        try:
            raw = js_result.get_js_value().to_json(0)
            msg = json.loads(raw)
        except Exception:
            return
        action = msg.get("action")
        if action == "init":
            self._push_telemetry()
            threading.Thread(target=lambda: self._send("processes", self.telemetry.top_processes()), daemon=True).start()
            threading.Thread(target=lambda: self._send("ports", self.telemetry.listening_ports()), daemon=True).start()
        elif action == "refreshProcesses":
            threading.Thread(target=lambda: self._send("processes", self.telemetry.top_processes()), daemon=True).start()
        elif action == "refreshPorts":
            threading.Thread(target=lambda: self._send("ports", self.telemetry.listening_ports()), daemon=True).start()
        elif action == "killProcess":
            pid = int(msg.get("pid") or 0)
            if pid > 1:
                try:
                    os.kill(pid, signal.SIGKILL if msg.get("force") else signal.SIGTERM)
                    self._send("toast", f"Sent signal to PID {pid}.")
                except OSError as exc:
                    self._send("toast", f"Failed to stop PID {pid}: {exc}")
                threading.Timer(0.4, lambda: self._send("processes", self.telemetry.top_processes())).start()
        elif action == "toggleAwake":
            self._toggle_awake()
            self._push_telemetry()
        elif action == "flushDns":
            def do_flush():
                if shutil.which("resolvectl"):
                    out = run_cmd(["resolvectl", "flush-caches"], timeout=5.0)
                    self._send("toast", out.strip() or "DNS cache flushed (resolvectl).")
                else:
                    self._send("toast", "resolvectl not available.")
            threading.Thread(target=do_flush, daemon=True).start()
        elif action == "openSystemMonitor":
            self._open_monitor()
        elif action == "copySnapshot":
            copy_clipboard(str(msg.get("text") or ""))
        elif action == "checkUpdates":
            def do_check():
                apt_out = run_cmd(["apt", "list", "--upgradable"], timeout=15.0).strip()
                snap_out = run_cmd(["snap", "refresh", "--list"], timeout=15.0).strip() if shutil.which("snap") else "snap not installed"
                self._send("updates", {"apt": apt_out or "No APT updates.", "snap": snap_out or "All snaps up to date."})
            threading.Thread(target=do_check, daemon=True).start()
        elif action == "askAgy":
            prompt = str(msg.get("prompt") or "").strip()
            if not prompt:
                return
            def do_ai():
                agy = self.telemetry.resolve_agy()
                if not agy:
                    self._send("aiReply", "Antigravity CLI (`agy`) not found. Install it and place it in ~/.local/bin/agy.")
                    return
                snap = self.telemetry.snapshot(keep_awake=bool(self.inhibit_proc and self.inhibit_proc.poll() is None))
                ctx = (
                    f"Live Linux telemetry: {snap['model']} ({snap['arch']}, {snap['os']}), "
                    f"CPU {snap['cpuTotal']}%, RAM {snap['memory']}, Disk {snap['disk']}, "
                    f"Thermal {snap['thermal']}. User question: {prompt}"
                )
                reply = run_cmd([agy, "--model", "gemini-helium-low", "-p", ctx], timeout=45.0).strip()
                self._send("aiReply", reply or "No response received from agy.")
            threading.Thread(target=do_ai, daemon=True).start()


def main():
    if IS_SMOKE:
        t = LinuxTelemetry()
        t.cpu_loads()
        t.network_rates()
        snap = t.snapshot(keep_awake=False)
        procs = t.top_processes()
        ports = t.listening_ports()
        ok = snap["cores"] > 0 and snap["memory"]["totalGb"] > 0 and snap["disk"]["totalGb"] > 0 and UI_HTML.exists()
        print("SYSDECK_SMOKE_REPORT=" + json.dumps({
            "smokeOk": ok,
            "model": snap["model"],
            "arch": snap["arch"],
            "cores": snap["cores"],
            "memTotalGb": snap["memory"]["totalGb"],
            "diskTotalGb": snap["disk"]["totalGb"],
            "thermalZones": len(snap["thermals"]),
            "procCount": len(procs),
            "portCount": len(ports),
            "indicatorAvailable": HAS_INDICATOR,
            "agyFound": t.resolve_agy() is not None,
        }))
        sys.exit(0 if ok else 1)

    app = SysDeckApp()
    app.build()
    Gtk.main()


if __name__ == "__main__":
    main()
