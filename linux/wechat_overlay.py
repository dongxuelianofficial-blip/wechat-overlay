#!/usr/bin/env python3
"""Personal WeChat window overlay for X11 desktops."""
from hashlib import sha256
import json
import os
from pathlib import Path
import queue
import shutil
import statistics
import subprocess
import sys
import tempfile
import threading
import time

from audio_backend import AudioWorker, Source, belongs_to_target, route_plan, sources_from_json
from x11_backend import Rect, Target, X11, process_birth


LABELS = ("左侧麦克风右边", "发送区语音按钮旁", "标题栏置顶图钉左边")
SIZE = 26


def anchors_from_points(bounds, points):
    left, right, theme = points
    return [
        [left[0] - bounds.x, bounds.y + bounds.height - left[1]],
        [bounds.x + bounds.width - right[0], bounds.y + bounds.height - right[1]],
        [bounds.x + bounds.width - theme[0], theme[1] - bounds.y],
    ]


def placements(bounds, anchors):
    (left_x, left_y), (right_x, right_y), (theme_x, theme_y) = anchors
    return (
        (bounds.x + left_x, bounds.y + bounds.height - left_y),
        (bounds.x + bounds.width - right_x, bounds.y + bounds.height - right_y),
        (bounds.x + bounds.width - theme_x, bounds.y + theme_y),
    )


def valid_anchors(anchors):
    return isinstance(anchors, list) and len(anchors) == 3 and all(
        isinstance(point, list) and len(point) == 2 and all(
            type(value) is int and 0 <= value <= 32000 for value in point
        ) for point in anchors
    )


class Settings:
    def __init__(self):
        base = os.getenv("XDG_CONFIG_HOME") or str(Path.home() / ".config")
        self.folder = Path(base) / "wechat-window-overlay"
        self.path = self.folder / "linux.json"
        self.input = None
        self.anchors = None
        try:
            saved = json.loads(self.path.read_text(encoding="utf-8"))
            if isinstance(saved, dict):
                if valid_anchors(saved.get("anchors")):
                    self.anchors = saved["anchors"]
                if isinstance(saved.get("input"), str):
                    self.input = saved["input"]
        except (OSError, ValueError):
            pass

    def save(self):
        self.folder.mkdir(parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile(mode="w", dir=self.folder, encoding="utf-8", delete=False) as temp:
            try:
                json.dump({"anchors": self.anchors, "input": self.input}, temp, ensure_ascii=False)
            except BaseException:
                Path(temp.name).unlink(missing_ok=True)
                raise
        try:
            os.replace(temp.name, self.path)
        finally:
            Path(temp.name).unlink(missing_ok=True)


class Overlay:
    def __init__(self, tk, root, x11, settings):
        self.tk = tk
        self.root = root
        self.x11 = x11
        self.settings = settings
        self.audio = AudioWorker(settings.input)
        self.target = None
        self.target_birth = None
        self.last_active = None
        self.root_geometry = (0, 0)
        self.last_geometry = None
        self.next_check = 0.0
        self.next_sample = 0.0
        self.next_identity = 0.0
        self.mode = None
        self.palette_mode = object()
        self.menu = None
        self.calibration = None
        self.calibrated_once = False
        self.closed = False
        self.theme_queue = queue.Queue()
        self.theme_in_progress = False
        self.theme_result = None
        self.theme_message = ""

        self.widgets = []
        self.buttons = []
        for name, text, callback in (("选择麦克风", "⌄", self.open_audio),
                                      ("选择语音消息麦克风", "⌄", self.open_audio),
                                      ("切换微信日夜模式", "◐", self.request_theme)):
            window = tk.Toplevel(root, takefocus=False)
            window.withdraw()
            window.overrideredirect(True)
            window.attributes("-topmost", True)
            button = tk.Button(window, text=text,
                               command=lambda window=window, callback=callback: callback(window), borderwidth=0,
                               highlightthickness=1, font=("Sans", 13), takefocus=False)
            button.pack(fill="both", expand=True)
            button.bind("<Button-3>", self.open_tools)
            window.title(name)
            self.widgets.append(window)
            self.buttons.append(button)
        root.protocol("WM_DELETE_WINDOW", self.quit)
        root.resizable(False, False)
        root.title("微信窗口浮层")
        tk.Label(root, text="打开微信主窗口，首次使用时按提示定位三个按钮。", padx=20, pady=14).pack()
        tk.Button(root, text="开始定位", command=self.start_calibration).pack(pady=(0, 8))
        tk.Button(root, text="退出", command=self.quit).pack(pady=(0, 12))
        self.intro_shown = settings.anchors is None
        if self.intro_shown:
            root.deiconify()
        self.tick()

    def tick(self):
        if self.closed:
            return
        try:
            self.update()
        except self.tk.TclError:
            if not self.closed:
                raise
        if not self.closed:
            self.root.after(16, self.tick)

    def update(self):
        now = time.monotonic()
        if now >= self.next_identity:
            self.next_identity = now + 0.75
            self.root_geometry = self.x11.root_size()
            if self.target and process_birth(self.target.pid) != self.target_birth:
                self.target = None
                self.audio.set_target(None)
                self.hide()
        if self.calibration is not None:
            return

        active = self.x11.active_window()
        if self.target is None or active != self.target.window:
            if active and (active != self.last_active or now >= self.next_check):
                new_target = self.x11.identify(active)
                self.next_check = now + 0.6
                if new_target and (not self.target or new_target.window != self.target.window):
                    self.target = new_target
                    self.target_birth = process_birth(new_target.pid)
                    self.audio.set_target(new_target.pid)
                    self.mode = None
                    self.next_sample = 0.0
                    self.last_geometry = None
            if not self.target or active != self.target.window:
                self.last_active = active
                if self.menu is not None and active != self.menu.winfo_id():
                    self.dismiss_menu()
                self.hide()
                return
        self.last_active = active
        bounds = self.x11.rect(self.target.window)
        if not bounds:
            self.hide()
            return
        if bounds != self.target.rect:
            self.dismiss_menu()
        self.target = Target(self.target.window, self.target.pid, bounds)

        if not self.settings.anchors:
            if not self.calibrated_once:
                self.start_calibration()
            return
        if self.intro_shown:
            self.root.withdraw()
            self.intro_shown = False

        self.check_theme(now)
        self.show(bounds)

    def hide(self):
        if self.last_geometry is not None:
            for widget in self.widgets:
                widget.withdraw()
            self.last_geometry = None

    def show(self, bounds):
        centers = placements(bounds, self.settings.anchors)
        screen_w, screen_h = self.root_geometry
        key = (bounds, centers, screen_w, screen_h)
        if key == self.last_geometry:
            return
        self.last_geometry = key
        self.paint()
        occupied = []
        for widget, (x, y) in zip(self.widgets, centers):
            fits = (bounds.contains(x - SIZE // 2, y - SIZE // 2) and
                    bounds.contains(x + SIZE // 2, y + SIZE // 2) and
                    SIZE // 2 <= x < screen_w - SIZE // 2 and SIZE // 2 <= y < screen_h - SIZE // 2)
            collides = any(abs(x - px) < SIZE and abs(y - py) < SIZE for px, py in occupied)
            if not fits or collides:
                widget.withdraw()
                continue
            occupied.append((x, y))
            widget.geometry(f"{SIZE}x{SIZE}+{x - SIZE // 2}+{y - SIZE // 2}")
            if widget.state() == "withdrawn":
                widget.deiconify()
                widget.lift()

    def paint(self):
        if self.palette_mode == self.mode:
            return
        self.palette_mode = self.mode
        dark = self.mode == "dark"
        for button in self.buttons:
            button.configure(bg="#212e2a" if dark else "#eef6f1", fg="#dbeee6" if dark else "#184436",
                             activebackground="#314e42" if dark else "#d0ebde", activeforeground="#21795f",
                             highlightbackground="#335448" if dark else "#b2d8c9")
        self.buttons[2].configure(text={"light": "☀", "dark": "☾"}.get(self.mode, "◐"))

    def dismiss_menu(self):
        menu = self.menu
        if menu is None or not menu.winfo_ismapped():
            return
        try:
            # Use the normal Tk menu teardown to restore focus and the prior grab.
            menu.tk.call("::tk::MenuUnpost", str(menu))
        except self.tk.TclError:
            menu.unpost()
            menu.grab_release()

    def dismiss_outside_menu(self, event):
        menu = event.widget
        x = event.x_root - menu.winfo_rootx()
        y = event.y_root - menu.winfo_rooty()
        if 0 <= x < menu.winfo_width() and 0 <= y < menu.winfo_height():
            return None
        self.dismiss_menu()
        return "break"

    def menu_at(self, widget, populate):
        if self.menu is not None:
            self.dismiss_menu()
            self.menu.destroy()
        menu = self.tk.Menu(self.root, tearoff=False)
        self.menu = menu
        populate(menu)
        # Tk sends outside clicks to the posted popup while its grab is active.
        menu.bind("<ButtonPress>", self.dismiss_outside_menu)
        menu.tk_popup(widget.winfo_rootx(), widget.winfo_rooty() + SIZE)

    def open_audio(self, widget):
        self.audio.refresh()
        devices, status = self.audio.snapshot()
        def populate(menu):
            menu.add_command(label=status or "正在读取本机输入", state=self.tk.DISABLED)
            menu.add_separator()
            menu.add_command(label=("✓ " if self.settings.input in (None, "default") else "") +
                             "跟随系统默认输入", command=lambda: self.select_input("default"))
            for device in devices:
                title = ("✓ " if self.settings.input == device.name else "") + device.label
                menu.add_command(label=title, command=lambda name=device.name: self.select_input(name))
            menu.add_separator()
            menu.add_command(label="重新定位按钮", command=self.start_calibration)
            menu.add_command(label="退出浮层", command=self.quit)
        self.menu_at(widget, populate)

    def select_input(self, name):
        self.settings.input = name
        self.save_settings()
        self.audio.select(name)

    def open_tools(self, event):
        def populate(menu):
            if self.theme_message:
                menu.add_command(label=self.theme_message, state=self.tk.DISABLED)
                menu.add_separator()
            menu.add_command(label="浅色模式", command=lambda: self.change_theme("light"))
            menu.add_command(label="深色模式", command=lambda: self.change_theme("dark"))
            menu.add_command(label="重新定位按钮", command=self.start_calibration)
            menu.add_command(label="退出浮层", command=self.quit)
        self.menu_at(event.widget, populate)

    def save_settings(self):
        try:
            self.settings.save()
        except OSError as error:
            from tkinter import messagebox
            messagebox.showwarning("无法保存", str(error), parent=self.root)

    def request_theme(self, _widget):
        if self.mode is None:
            from tkinter import messagebox
            messagebox.showinfo("微信原生外观", "没能识别当前外观。可右键选择浅色或深色，"
                                "也可在微信「设置 → 通用 → 外观」手动切换。", parent=self.root)
            return
        self.change_theme("dark" if self.mode == "light" else "light")

    def change_theme(self, desired):
        if self.theme_in_progress or not self.target:
            return
        pid = self.target.pid
        self.theme_in_progress = True
        self.theme_message = "正在检查微信原生外观设置"
        def run():
            try:
                process = subprocess.run([sys.executable, str(Path(__file__).with_name("theme_backend.py")),
                                          str(pid), desired], timeout=12, check=False, capture_output=True,
                                         text=True, encoding="utf-8", errors="replace")
                self.theme_queue.put((desired, process.returncode == 0, process.stdout.strip()))
            except (OSError, subprocess.TimeoutExpired):
                self.theme_queue.put((desired, False, "无法调用微信外观控件，请在微信设置中手动切换。"))
        threading.Thread(target=run, daemon=True).start()
        self.root.after(100, self.collect_theme)

    def collect_theme(self):
        if self.closed:
            return
        try:
            desired, success, message = self.theme_queue.get_nowait()
        except queue.Empty:
            if self.theme_in_progress:
                self.root.after(100, self.collect_theme)
            return
        self.theme_in_progress = False
        if success:
            self.theme_result = (desired, time.monotonic() + 3.0)
            self.theme_message = "已操作微信外观选项，等待界面确认"
        else:
            from tkinter import messagebox
            self.theme_message = "请在微信设置中手动切换"
            messagebox.showinfo("微信原生外观", message or "无法操作该版本的微信原生外观。", parent=self.root)

    def check_theme(self, now):
        if now < self.next_sample or not self.target:
            return
        self.next_sample = now + 0.7
        x = self.settings.anchors[0][0]
        y = self.target.rect.height - self.settings.anchors[0][1]
        readings = [self.x11.luminance_at(self.target.window, x + dx, y + dy)
                    for dx, dy in ((0, 0), (-6, 0), (6, 0), (0, -6), (0, 6))]
        readings = [value for value in readings if value is not None]
        if readings:
            value = statistics.median(readings)
            measured = "dark" if value < 105 else "light" if value > 155 else None
            if measured is not None and measured != self.mode:
                self.mode = measured
                self.paint()
        if self.theme_result:
            desired, until = self.theme_result
            if self.mode == desired:
                self.theme_result = None
                self.theme_message = "已核对微信界面颜色"
            elif now >= until:
                self.theme_result = None
                self.theme_message = "未核对到界面变色，请在微信设置中确认"

    def start_calibration(self):
        if self.calibration is not None or not self.target:
            return
        self.calibrated_once = True
        self.root.withdraw()
        self.intro_shown = False
        self.hide()
        Calibrator(self, self.target)

    def quit(self):
        if self.closed:
            return
        self.closed = True
        self.audio.close()
        self.x11.close()
        self.root.destroy()


class Calibrator:
    def __init__(self, app, target):
        self.app = app
        self.target = target
        self.points = []
        self.box = app.tk.Toplevel(app.root)
        self.box.title("定位微信浮层按钮")
        self.box.attributes("-topmost", True)
        self.box.resizable(False, False)
        self.box.protocol("WM_DELETE_WINDOW", self.close)
        self.label = app.tk.Label(self.box, justify="left", wraplength=360, padx=18, pady=15)
        self.label.pack()
        self.button = app.tk.Button(self.box, text="3 秒后取点", command=lambda: self.count(3))
        self.button.pack(pady=(0, 10))
        app.tk.Button(self.box, text="取消", command=self.close).pack(pady=(0, 10))
        self.after = None
        app.calibration = self
        self.instructions()

    def instructions(self, error=""):
        index = len(self.points)
        self.label.configure(text=f"{index + 1}/3  {LABELS[index]}\n"
                                  "点取点按钮，将鼠标移到浮层按钮应出现的空白位置，停住即可。"
                                  + ("\n" + error if error else ""))
        self.button.configure(text="3 秒后取点", state=self.app.tk.NORMAL)

    def count(self, seconds):
        self.button.configure(text=f"{seconds} 秒", state=self.app.tk.DISABLED)
        self.after = self.box.after(1000, lambda: self.count(seconds - 1) if seconds > 1 else self.record())

    def record(self):
        self.after = None
        bounds = self.app.x11.rect(self.target.window)
        position = self.app.x11.pointer()
        if not position or not bounds or not bounds.contains(*position):
            self.instructions("取点需要在微信主窗口内。")
            return
        if self.points and bounds != self.target.rect:
            self.points.clear()
            self.target = Target(self.target.window, self.target.pid, bounds)
            self.instructions("微信窗口移动了。请从第一个位置重新取点。")
            return
        index = len(self.points)
        bottom = bounds.y + bounds.height - position[1]
        if index < 2 and not 14 <= bottom <= min(220, bounds.height // 2):
            self.instructions("请在微信聊天输入框底部的工具栏附近取点。")
            return
        if index == 2 and not 12 <= position[1] - bounds.y <= 90:
            self.instructions("请在微信窗口上方标题栏附近取点。")
            return
        if index == 1 and position[0] <= self.points[0][0] + SIZE:
            self.instructions("发送区按钮应在左侧箭头右边。")
            return
        self.target = Target(self.target.window, self.target.pid, bounds)
        self.points.append(position)
        if len(self.points) < 3:
            self.instructions()
            return
        self.app.settings.anchors = anchors_from_points(bounds, self.points)
        self.app.save_settings()
        self.close()

    def close(self):
        if self.after is not None:
            self.box.after_cancel(self.after)
        self.app.calibration = None
        self.box.destroy()
        if self.app.settings.anchors is None:
            self.app.intro_shown = True
            self.app.root.deiconify()


def self_test():
    initial = Rect(100, 120, 960, 700)
    measured = [(270, 775), (995, 775), (935, 145)]
    template = anchors_from_points(initial, measured)
    assert valid_anchors(template) and placements(initial, template) == tuple(measured)
    moved = Rect(160, 150, 960, 700)
    assert placements(moved, template) == tuple((x + 60, y + 30) for x, y in measured)
    wide = Rect(100, 120, 1080, 780)
    assert placements(wide, template) == ((270, 855), (1115, 855), (1055, 145))
    assert not valid_anchors([[True, 1], [0, 1], [0, 1]])

    test_sources = sources_from_json([
        {"index": 4, "description": "USB Input", "name": "input.usb", "monitor_of_sink": 4294967295},
        {"index": 5, "name": "output.monitor", "monitor_of_sink": 0},
        {"index": 6, "name": "malformed-monitor", "monitor_of_sink": 1},
    ])
    assert test_sources == [Source(4, "input.usb", "USB Input")]
    stream = lambda index, pid, source: {
        "index": index, "source": source, "properties": {"application.process.id": str(pid)}
    }
    streams = [stream(3, 100, 0), stream(4, 101, 0), stream(9, 100, 4)]
    assert list(route_plan(streams, 100, test_sources[0])) == [3]
    assert belongs_to_target({"application.process.id": "101"}, 100,
                             lambda _pid: "wechat", lambda _pid: 100)
    assert not belongs_to_target({"application.process.id": "101"}, 100,
                                 lambda _pid: "firefox", lambda _pid: 100)
    assert not belongs_to_target({"application.process.id": "100", "application.process.host": "another-host"}, 100)
    print("Linux self-test passed: calibration, window translation/resizing, capture-source parsing and PID-scoped routing.")


def main():
    if sys.argv[1:] == ["--self-test"]:
        self_test()
        return 0
    if sys.argv[1:]:
        print("Usage: wechat_overlay.py [--self-test]", file=sys.stderr)
        return 2
    if sys.platform != "linux":
        print("此入口仅支持 Linux。", file=sys.stderr)
        return 2
    if not shutil.which("pactl"):
        print("请先安装提供 pactl 的 pulseaudio-utils 或同等工具。", file=sys.stderr)
        return 2
    if not os.getenv("DISPLAY"):
        print("缺少 X11 DISPLAY。请使用 Xorg 会话，或可见且可定位窗口的 XWayland。", file=sys.stderr)
        return 2
    try:
        import fcntl
        import tkinter as tk

        settings = Settings()
        runtime = Path(os.environ.get("XDG_RUNTIME_DIR") or str(settings.folder))
        runtime.mkdir(parents=True, exist_ok=True)
        lock = runtime / ("wechat-overlay-" + sha256(os.environ["DISPLAY"].encode()).hexdigest()[:10] + ".lock")
        with lock.open("a", encoding="utf-8") as file:
            try:
                fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                return 0
            try:
                root = tk.Tk()
            except tk.TclError as error:
                raise RuntimeError("无法启动 Linux 图形界面。请核对 DISPLAY 与 Tk 安装。") from error
            root.withdraw()
            x11 = X11()
            app = Overlay(tk, root, x11, settings)
            try:
                root.mainloop()
            except KeyboardInterrupt:
                pass
            finally:
                app.quit()
            return 0
    except (ImportError, RuntimeError, OSError) as error:
        print(str(error), file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())

