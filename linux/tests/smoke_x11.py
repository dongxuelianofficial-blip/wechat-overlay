#!/usr/bin/env python3
"""Only run this synthetic integration test with a dedicated Xvfb display."""
import ctypes as C
import ctypes.util
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

os.environ["PYTHONDONTWRITEBYTECODE"] = "1"
sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))


def assert_synthetic_display():
    if os.getenv("WECHAT_OVERLAY_TEST_DISPLAY") != os.getenv("DISPLAY") or not os.getenv("DISPLAY"):
        raise SystemExit("Run under an isolated Xvfb display and explicitly set WECHAT_OVERLAY_TEST_DISPLAY.")


def check():
    import tkinter as tk
    import wechat_overlay
    from audio_backend import Source
    from x11_backend import Rect, X11

    class FakeAudio:
        def __init__(self, _selection):
            self.target = None
            self.selections = []

        def set_target(self, pid):
            self.target = pid

        def refresh(self):
            pass

        def snapshot(self):
            return (Source(1, "test.current", "Current mic"), Source(2, "test.next", "Other mic")), "Synthetic inputs"

        def select(self, name):
            self.selections.append(name)

        def close(self):
            pass

    class TestingSettings:
        anchors = [[175, 45], [63, 45], [99, 25]]
        input = "test.current"

        def save(self):
            pass

    def wait_until(root, condition):
        end = time.monotonic() + 1.2
        while time.monotonic() < end:
            root.update()
            if condition():
                return
            time.sleep(0.012)
        raise AssertionError("The overlay did not reach the expected UI state.")

    root = tk.Tk()
    root.withdraw()
    x11 = X11()
    d, w, i = C.c_void_p, C.c_ulong, C.c_int
    lib = x11.lib
    lib.XCreateSimpleWindow.argtypes = [d, w, i, i, C.c_uint, C.c_uint, C.c_uint, w, w]
    lib.XCreateSimpleWindow.restype = w
    lib.XChangeProperty.argtypes = [d, w, w, w, i, i, C.c_void_p, i]
    lib.XMapWindow.argtypes = [d, w]
    lib.XMoveResizeWindow.argtypes = [d, w, i, i, C.c_uint, C.c_uint]
    lib.XSync.argtypes = [d, i]
    lib.XDestroyWindow.argtypes = [d, w]

    xtst = C.CDLL(ctypes.util.find_library("Xtst") or "libXtst.so.6")
    xtst.XTestFakeMotionEvent.argtypes = [d, i, i, i, w]
    xtst.XTestFakeButtonEvent.argtypes = [d, C.c_uint, i, w]

    def pointer_at(x, y):
        assert xtst.XTestFakeMotionEvent(x11.display, 0, x, y, 0)
        lib.XSync(x11.display, 0)
        root.update()

    def press(button, down):
        assert xtst.XTestFakeButtonEvent(x11.display, button, int(down), 0)
        lib.XSync(x11.display, 0)
        root.update()

    test_window = lib.XCreateSimpleWindow(x11.display, x11.root, 60, 50, 680, 460, 0, 0, 0xf5f5f5)
    app = None
    try:
        def property_set(window, name, type_name, value):
            if isinstance(value, bytes):
                data = C.create_string_buffer(value)
                format_type, elements = 8, len(value)
            else:
                data = C.c_ulong(value)
                format_type, elements = 32, 1
            lib.XChangeProperty(x11.display, window, x11.atom(name), x11.atom(type_name),
                                format_type, 0, C.byref(data), elements)

        property_set(test_window, "WM_CLASS", "STRING", b"wechat\0wechat\0")
        property_set(test_window, "_NET_WM_NAME", "UTF8_STRING", "微信".encode())
        property_set(test_window, "_NET_WM_PID", "CARDINAL", os.getpid())
        property_set(test_window, "_NET_WM_WINDOW_TYPE", "ATOM", x11.atom("_NET_WM_WINDOW_TYPE_NORMAL"))
        property_set(x11.root, "_NET_ACTIVE_WINDOW", "WINDOW", test_window)
        lib.XMapWindow(x11.display, test_window)
        lib.XSync(x11.display, 0)

        observed = x11.identify(test_window)
        assert observed and observed.rect == Rect(60, 50, 680, 460), observed
        assert x11.luminance_at(test_window, 175, 415) > 220

        wechat_overlay.AudioWorker = FakeAudio
        app = wechat_overlay.Overlay(tk, root, x11, TestingSettings())

        def positioned(expected):
            return all(widget.winfo_ismapped() and
                       (widget.winfo_rootx() + 13, widget.winfo_rooty() + 13) == position
                       for widget, position in zip(app.widgets, expected))

        wait_until(root, lambda: positioned(((235, 465), (677, 465), (641, 75))))
        assert app.mode == "light"

        def popup(anchor):
            pointer_at(*anchor)
            press(1, True)
            press(1, False)
            wait_until(root, lambda: app.menu is not None and app.menu.winfo_ismapped())
            return app.menu

        for anchor, dismiss_button in (((235, 465), 1), ((677, 465), 3)):
            menu = popup(anchor)
            pointer_at(90, 90)  # Still inside the same WeChat window, outside its menu.
            try:
                press(dismiss_button, True)
                wait_until(root, lambda: not menu.winfo_ismapped())
            finally:
                press(dismiss_button, False)
            assert app.settings.input == "test.current" and not app.audio.selections
            assert root.grab_current() is None

        menu = popup((235, 465))
        x = menu.winfo_rootx() + menu.winfo_width() // 2
        y = menu.winfo_rooty() + (menu.yposition(4) + menu.yposition(5)) // 2
        pointer_at(x, y)
        press(1, True)
        press(1, False)
        wait_until(root, lambda: not menu.winfo_ismapped())
        assert app.settings.input == "test.next" and app.audio.selections == ["test.next"]
        assert root.grab_current() is None
        lib.XMoveResizeWindow(x11.display, test_window, 120, 80, 740, 520)
        lib.XSync(x11.display, 0)
        wait_until(root, lambda: positioned(((295, 555), (797, 555), (761, 105))))
        property_set(x11.root, "_NET_ACTIVE_WINDOW", "WINDOW", 0)
        lib.XSync(x11.display, 0)
        wait_until(root, lambda: all(not widget.winfo_ismapped() for widget in app.widgets))
        print("Linux X11/Tk smoke passed: native geometry, three controls, owner tracking, resize, measured light mode, outside-click dismissal, inside selection and foreground hide.")
    finally:
        lib.XDestroyWindow(x11.display, test_window)
        lib.XSync(x11.display, 0)
        if app:
            app.quit()
        else:
            x11.close()
            root.destroy()


if __name__ == "__main__":
    assert_synthetic_display()
    if sys.argv[1:] == ["--synthetic-process"]:
        check()
    else:
        # This copy exists only inside the test directory, so PID matching
        # can be exercised without modifying the production allowlist.
        with tempfile.TemporaryDirectory() as folder:
            executable = Path(folder) / "wechat"
            shutil.copy2(sys.executable, executable)
            subprocess.run([str(executable), __file__, "--synthetic-process"], check=True)
