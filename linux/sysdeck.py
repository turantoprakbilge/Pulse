#!/usr/bin/env python3
"""SysDeck for Linux — Native GTK3 + WebKit2GTK 4.1 system telemetry instrument."""

import html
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
import tempfile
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

    def _parse_upower_device(self, dev_path):
        out = run_cmd(["upower", "-i", dev_path], timeout=2.5)
        pct_m = re.search(r"percentage:\s*([\d.]+)\s*%", out, re.I)
        if not pct_m:
            return None
        pct_val = float(pct_m.group(1))
        state_m = re.search(r"state:\s*([a-z\- ]+)", out, re.I)
        state = state_m.group(1).strip().lower() if state_m else "unknown"
        if pct_val <= 0 and state in ("unknown", ""):
            return None
        details = []
        rate_m = re.search(r"energy-rate:\s*([\d.]+)\s*W", out, re.I)
        if rate_m and float(rate_m.group(1)) > 0:
            details.append(f"{float(rate_m.group(1)):.1f} W")
        ttf_m = re.search(r"time to (full|empty):\s*([^\n]+)", out, re.I)
        if ttf_m:
            details.append(f"{ttf_m.group(2).strip()} to {ttf_m.group(1).lower()}")
        cyc_m = re.search(r"charge-cycles:\s*(\d+)", out, re.I)
        if cyc_m and int(cyc_m.group(1)) > 0:
            details.append(f"{cyc_m.group(1)} cycles")
        return {
            "present": True,
            "pct": round(pct_val),
            "state": state.replace("-", " ").title() if state else "Battery",
            "detail": " · ".join(details),
        }

    def battery_info(self):
        if shutil.which("upower"):
            for dev in ("/org/freedesktop/UPower/devices/DisplayDevice", "/org/freedesktop/UPower/devices/battery_qcom_battmgr_bat"):
                parsed = self._parse_upower_device(dev)
                if parsed:
                    return parsed
            for line in run_cmd(["upower", "-e"], timeout=2.5).splitlines():
                dev = line.strip()
                if "battery_" in dev and "hidpp_" not in dev:
                    parsed = self._parse_upower_device(dev)
                    if parsed:
                        return parsed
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
                    detail_parts = []
                    pwr = read_text(d / "power_now")
                    if pwr.isdigit() and int(pwr) > 0:
                        detail_parts.append(f"{int(pwr) / 1e6:.1f} W")
                    cycles = read_text(d / "cycle_count")
                    if cycles.isdigit() and int(cycles) > 0:
                        detail_parts.append(f"{cycles} cycles")
                    return {
                        "present": True,
                        "pct": int(cap),
                        "state": status or "Battery",
                        "detail": " · ".join(detail_parts),
                    }
        return {"present": False, "pct": 0, "state": "Unavailable", "detail": ""}

    def _is_on_ac(self):
        ps_root = pathlib.Path("/sys/class/power_supply")
        if ps_root.is_dir():
            for d in sorted(ps_root.iterdir()):
                if d.name.startswith("hidpp_"):
                    continue
                if read_text(d / "type") in ("Mains", "USB", "Wireless"):
                    if read_text(d / "online") == "1":
                        return True
        bat_status = read_text(ps_root / "qcom-battmgr-bat" / "status")
        return bat_status in ("Charging", "Full")

    def cpu_boost_info(self):
        global_boost = pathlib.Path("/sys/devices/system/cpu/cpufreq/boost")
        if not global_boost.exists():
            return {"supported": False}
        active = read_text(global_boost) == "1"
        mode_path = pathlib.Path("/var/lib/honor-cpu-boost/mode")
        ctrl_exists = pathlib.Path("/usr/local/sbin/honor-cpu-boost").exists()
        raw_mode = read_text(mode_path).lower()
        if raw_mode in ("auto", "on", "off"):
            mode = raw_mode
        elif ctrl_exists:
            mode = "auto"
        else:
            mode = "on" if active else "off"
        max_khz = cur_khz = boost_khz = base_khz = 0
        cpufreq_dir = pathlib.Path("/sys/devices/system/cpu/cpufreq")
        if cpufreq_dir.is_dir():
            for pol in sorted(cpufreq_dir.glob("policy*")):
                mx = read_text(pol / "scaling_max_freq")
                cu = read_text(pol / "scaling_cur_freq")
                if mx.isdigit():
                    max_khz = max(max_khz, int(mx))
                if cu.isdigit():
                    cur_khz = max(cur_khz, int(cu))
                for tok in read_text(pol / "scaling_boost_frequencies").split():
                    if tok.isdigit():
                        boost_khz = max(boost_khz, int(tok))
                for tok in read_text(pol / "scaling_available_frequencies").split():
                    if tok.isdigit():
                        base_khz = max(base_khz, int(tok))
        if not base_khz:
            base_khz = max_khz
        if not boost_khz:
            boost_khz = max_khz
        if not active and base_khz > 0:
            max_khz = min(max_khz, base_khz)
        return {
            "supported": True,
            "mode": mode,
            "active": active,
            "onAc": self._is_on_ac(),
            "maxFreqGhz": round(max_khz / 1_000_000.0, 2),
            "curFreqGhz": round(cur_khz / 1_000_000.0, 2),
            "baseFreqGhz": round(base_khz / 1_000_000.0, 2),
            "boostFreqGhz": round(boost_khz / 1_000_000.0, 2),
        }

    def power_profiles(self):
        if not shutil.which("powerprofilesctl"):
            return {"active": None, "available": []}
        out = run_cmd(["powerprofilesctl", "list"], timeout=2.0)
        avail = []
        active = None
        for line in out.splitlines():
            m = re.match(r"^\s*(\*?)\s*([a-z\-]+):\s*$", line)
            if m:
                prof = m.group(2)
                avail.append(prof)
                if m.group(1) == "*":
                    active = prof
        return {"active": active, "available": avail}

    def audio_info(self):
        if not shutil.which("wpctl"):
            return {"available": False, "pct": 0, "muted": False}
        out = run_cmd(["wpctl", "get-volume", "@DEFAULT_AUDIO_SINK@"], timeout=2.0)
        m = re.search(r"Volume:\s*([\d.]+)", out)
        if not m:
            return {"available": False, "pct": 0, "muted": False}
        return {"available": True, "pct": round(float(m.group(1)) * 100), "muted": "MUTED" in out.upper()}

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
            "power": self.power_profiles(),
            "cpuBoost": self.cpu_boost_info(),
            "audio": self.audio_info(),
            "keepAwake": keep_awake,
        }

    def run_benchmark(self):
        t0 = time.perf_counter()
        acc = 0
        for i in range(1, 2_000_000):
            acc = (acc + i * 31) & 0x7FFFFFFF
        cpu_ms = (time.perf_counter() - t0) * 1000.0
        cpu_score = round(100_000 / max(1.0, cpu_ms))

        t1 = time.perf_counter()
        buf = bytearray(64 * 1024 * 1024)
        for off in range(0, len(buf), 4096):
            buf[off] = 42
        del buf
        ram_ms = (time.perf_counter() - t1) * 1000.0
        ram_gb_s = round((64 / 1024) / max(0.001, ram_ms / 1000.0), 2)
        return {"cpuMs": round(cpu_ms, 1), "cpuScore": cpu_score, "ramMs": round(ram_ms, 1), "ramGbSec": ram_gb_s, "check": acc}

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
        self.window.set_default_size(1260, 860)
        self.window.set_size_request(880, 580)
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
        for cmd in (["resources"], ["gnome-system-monitor"], ["missioncenter"], ["xfce4-taskmanager"]):
            if shutil.which(cmd[0]):
                subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                return
        self._send("toast", "No system monitor app found.")

    def _export_html_report(self):
        snap = self.telemetry.snapshot(keep_awake=bool(self.inhibit_proc and self.inhibit_proc.poll() is None))
        procs = self.telemetry.top_processes()[:15]
        rows = "".join(f"<tr><td>{p['pid']}</td><td>{html.escape(p['name'])}</td><td>{p['cpu']:.1f}%</td><td>{p['rssMb']} MB</td></tr>" for p in procs)
        therms = "".join(f"<li>{html.escape(z['name'])}: {z['tempC']:.1f} °C</li>" for z in snap["thermals"])
        report = (
            f"<!doctype html><html><head><meta charset='utf-8'><title>SysDeck Report</title>"
            f"<style>body{{font-family:system-ui;max-width:860px;margin:2rem auto;background:#0d0d0c;color:#f4f1ea;padding:1.5rem}}"
            f"table{{width:100%;border-collapse:collapse}}th,td{{padding:8px;border-bottom:1px solid #333;text-align:left}}</style></head><body>"
            f"<h1>SysDeck Hardware Report</h1><p>{html.escape(snap['host'])} · {html.escape(snap['model'])} · {html.escape(snap['arch'])} ({snap['cores']} cores) · {html.escape(snap['os'])}</p>"
            f"<h2>Snapshot</h2><pre>{html.escape(json.dumps(snap, indent=2))}</pre>"
            f"<h2>Top Thermal Zones</h2><ul>{therms}</ul>"
            f"<h2>Top Processes</h2><table><tr><th>PID</th><th>Process</th><th>CPU</th><th>RSS</th></tr>{rows}</table></body></html>"
        )
        out = pathlib.Path(tempfile.gettempdir()) / f"sysdeck-report-{int(time.time())}.html"
        out.write_text(report, encoding="utf-8")
        if shutil.which("xdg-open"):
            subprocess.Popen(["xdg-open", str(out)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self._send("toast", f"Saved report to {out}")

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
        elif action == "setPowerProfile":
            prof = str(msg.get("profile") or "")
            if prof in ("power-saver", "balanced", "performance") and shutil.which("powerprofilesctl"):
                run_cmd(["powerprofilesctl", "set", prof], timeout=3.0)
                if pathlib.Path("/usr/local/sbin/honor-cpu-boost").exists():
                    subprocess.run(
                        ["sudo", "-n", "/usr/local/sbin/honor-cpu-boost", "apply"],
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL,
                        timeout=3.0,
                        check=False,
                    )
                self._send("toast", f"Power profile: {prof}")
                self._push_telemetry()
        elif action == "setCpuBoost":
            mode = str(msg.get("mode") or "").lower()
            if mode in ("auto", "on", "off"):
                ctrl = "/usr/local/sbin/honor-cpu-boost"
                if pathlib.Path(ctrl).exists():
                    res = subprocess.run(
                        ["sudo", "-n", ctrl, "set", mode],
                        stdout=subprocess.PIPE,
                        stderr=subprocess.STDOUT,
                        text=True,
                        timeout=5.0,
                        check=False,
                    )
                    if res.returncode != 0 and shutil.which("pkexec"):
                        res = subprocess.run(
                            ["pkexec", ctrl, "set", mode],
                            stdout=subprocess.PIPE,
                            stderr=subprocess.STDOUT,
                            text=True,
                            timeout=30.0,
                            check=False,
                        )
                    if res.returncode == 0:
                        info = self.telemetry.cpu_boost_info()
                        cap = f"{info.get('maxFreqGhz', 0):.2f} GHz"
                        state = "ON" if info.get("active") else "OFF"
                        self._send("toast", f"CPU Turbo Boost: {mode.upper()} (currently {state} · {cap} max)")
                    else:
                        self._send("toast", f"Failed to set CPU boost: {res.stdout.strip() or 'permission denied'}")
                else:
                    self._send("toast", "honor-cpu-boost controller not installed.")
                self._push_telemetry()
        elif action == "setVolume":
            pct = max(0, min(100, int(msg.get("pct") or 0)))
            if shutil.which("wpctl"):
                run_cmd(["wpctl", "set-volume", "@DEFAULT_AUDIO_SINK@", f"{pct / 100.0:.2f}"], timeout=2.0)
                self._push_telemetry()
        elif action == "toggleMute":
            if shutil.which("wpctl"):
                run_cmd(["wpctl", "set-mute", "@DEFAULT_AUDIO_SINK@", "toggle"], timeout=2.0)
                self._push_telemetry()
        elif action == "runBenchmark":
            threading.Thread(target=lambda: self._send("benchmark", self.telemetry.run_benchmark()), daemon=True).start()
        elif action == "exportReport":
            threading.Thread(target=self._export_html_report, daemon=True).start()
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
                    f"Battery {snap['battery']}, Thermal {snap['thermal']}. User question: {prompt}"
                )
                reply = run_cmd([agy, "--model", "gemini-helium-low", "--mode", "plan", "--disable-slash-commands", "-p", ctx], timeout=60.0).strip()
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
            "battery": snap["battery"],
            "power": snap["power"],
            "cpuBoost": snap["cpuBoost"],
            "audio": snap["audio"],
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
