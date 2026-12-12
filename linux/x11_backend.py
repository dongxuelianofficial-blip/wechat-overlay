"""Read desktop geometry and colors through the X11 connection only."""
import ctypes as C
import ctypes.util
import os
from pathlib import Path
from typing import NamedTuple


APP_NAMES = {"wechat", "weixin", "wechat-beta", "wechat-uos", "wechatlinux", "wechat-linux"}
APP_TITLES = {"微信", "wechat", "weixin"}
MAP_VIEWABLE = 2


class Rect(NamedTuple):
    x: int
    y: int
    width: int
    height: int

    def contains(self, x, y):
        return self.x <= x < self.x + self.width and self.y <= y < self.y + self.height


class Target(NamedTuple):
    window: int
    pid: int
    rect: Rect


def process_executable(pid):
    """Return a same-user executable basename, or nothing for unidentifiable clients."""
    folder = Path("/proc") / str(pid)
    try:
        if folder.stat().st_uid != os.getuid():
            return ""
        return os.path.basename(os.readlink(folder / "exe")).removesuffix(" (deleted)").casefold()
    except OSError:
        return ""


def process_birth(pid):
    try:
        folder = Path("/proc") / str(pid)
        if folder.stat().st_uid != os.getuid():
            return None
        fields = (folder / "stat").read_text(encoding="utf-8", errors="replace").rsplit(")", 1)[1].split()
        return fields[19]
    except (OSError, IndexError, ValueError):
        return None


class WindowAttributes(C.Structure):
    _fields_ = [
        ("x", C.c_int), ("y", C.c_int), ("width", C.c_int), ("height", C.c_int),
        ("border_width", C.c_int), ("depth", C.c_int), ("visual", C.c_void_p),
        ("root", C.c_ulong), ("window_class", C.c_int), ("bit_gravity", C.c_int),
        ("win_gravity", C.c_int), ("backing_store", C.c_int), ("backing_planes", C.c_ulong),
        ("backing_pixel", C.c_ulong), ("save_under", C.c_int), ("colormap", C.c_ulong),
        ("map_installed", C.c_int), ("map_state", C.c_int), ("all_event_masks", C.c_long),
        ("your_event_mask", C.c_long), ("do_not_propagate_mask", C.c_long),
        ("override_redirect", C.c_int), ("screen", C.c_void_p),
    ]


class Visual(C.Structure):
    _fields_ = [("extension", C.c_void_p), ("visual_id", C.c_ulong), ("visual_class", C.c_int),
                ("red_mask", C.c_ulong), ("green_mask", C.c_ulong), ("blue_mask", C.c_ulong)]


_X_ERROR = C.CFUNCTYPE(C.c_int, C.c_void_p, C.c_void_p)


class X11:
    def __init__(self):
        library = ctypes.util.find_library("X11")
        if not library:
            raise RuntimeError("找不到 libX11。请安装发行版提供的 X11 运行库。")
        self.lib = C.CDLL(library)
        self.lib.XOpenDisplay.argtypes = [C.c_char_p]
        self.lib.XOpenDisplay.restype = C.c_void_p
        self.display = self.lib.XOpenDisplay(None)
        if not self.display:
            raise RuntimeError("无法打开 X11 显示。请进入 Xorg 桌面后再启动。")

        # The target window can close between two requests. A BadWindow must not
        # terminate the overlay. Keep the callback alive for the connection.
        self.previous_error = None
        self.on_error = _X_ERROR(self.handle_error)
        self.lib.XSetErrorHandler.argtypes = [C.c_void_p]
        self.lib.XSetErrorHandler.restype = C.c_void_p
        self.old_error = self.lib.XSetErrorHandler(C.cast(self.on_error, C.c_void_p))
        if self.old_error:
            self.previous_error = _X_ERROR(self.old_error)

        d, w, i, l = C.c_void_p, C.c_ulong, C.c_int, C.c_long
        attrs = C.POINTER(WindowAttributes)
        number = C.POINTER(i)
        window = C.POINTER(w)
        items = C.POINTER(C.c_void_p)
        self.lib.XDefaultRootWindow.argtypes = [d]
        self.lib.XDefaultRootWindow.restype = w
        self.lib.XInternAtom.argtypes = [d, C.c_char_p, i]
        self.lib.XInternAtom.restype = w
        self.lib.XGetWindowProperty.argtypes = [d, w, w, l, l, i, w, window, number, window, window, items]
        self.lib.XGetWindowProperty.restype = i
        self.lib.XGetWindowAttributes.argtypes = [d, w, attrs]
        self.lib.XGetWindowAttributes.restype = i
        self.lib.XTranslateCoordinates.argtypes = [d, w, w, i, i, number, number, window]
        self.lib.XTranslateCoordinates.restype = i
        self.lib.XQueryPointer.argtypes = [d, w, window, window, number, number, number, number, C.POINTER(C.c_uint)]
        self.lib.XQueryPointer.restype = i
        self.lib.XGetImage.argtypes = [d, w, i, i, C.c_uint, C.c_uint, w, i]
        self.lib.XGetImage.restype = C.c_void_p
        self.lib.XGetPixel.argtypes = [C.c_void_p, i, i]
        self.lib.XGetPixel.restype = w
        self.lib.XDestroyImage.argtypes = [C.c_void_p]
        self.lib.XFree.argtypes = [C.c_void_p]
        self.lib.XCloseDisplay.argtypes = [d]
        self.root = self.lib.XDefaultRootWindow(self.display)
        self.atoms = {}

    def handle_error(self, display, error):
        if display == self.display or not self.previous_error:
            return 0
        return self.previous_error(display, error)

    def atom(self, name):
        if name not in self.atoms:
            # Intern even when the window manager has not yet published the property.
            self.atoms[name] = self.lib.XInternAtom(self.display, name.encode("ascii"), 0)
        return self.atoms[name]

    def property(self, window, name):
        actual, fmt, count, remainder = C.c_ulong(), C.c_int(), C.c_ulong(), C.c_ulong()
        data = C.c_void_p()
        status = self.lib.XGetWindowProperty(self.display, window, self.atom(name), 0, 4096, 0, 0,
                                            C.byref(actual), C.byref(fmt), C.byref(count),
                                            C.byref(remainder), C.byref(data))
        if not data:
            return None
        try:
            if status != 0 or not actual.value or remainder.value:
                return None
            if fmt.value == 8:
                return C.string_at(data, count.value)
            if fmt.value == 32:
                # Xlib stores format-32 properties in longs, including on LP64.
                return tuple(C.cast(data, C.POINTER(C.c_ulong))[:count.value])
            return None
        finally:
            self.lib.XFree(data)

    def active_window(self):
        active = self.property(self.root, "_NET_ACTIVE_WINDOW")
        return active[0] if isinstance(active, tuple) and active else 0

    def attrs(self, window):
        attrs = WindowAttributes()
        return attrs if self.lib.XGetWindowAttributes(self.display, window, C.byref(attrs)) else None

    def root_size(self):
        attrs = self.attrs(self.root)
        return (attrs.width, attrs.height) if attrs else (0, 0)

    def rect(self, window):
        attrs = self.attrs(window)
        if not attrs or attrs.map_state != MAP_VIEWABLE or attrs.width < 1 or attrs.height < 1:
            return None
        x, y, child = C.c_int(), C.c_int(), C.c_ulong()
        if not self.lib.XTranslateCoordinates(self.display, window, self.root, 0, 0,
                                               C.byref(x), C.byref(y), C.byref(child)):
            return None
        return Rect(x.value, y.value, attrs.width, attrs.height)

    def pointer(self):
        root, child, rx, ry, x, y, mask = C.c_ulong(), C.c_ulong(), C.c_int(), C.c_int(), C.c_int(), C.c_int(), C.c_uint()
        if self.lib.XQueryPointer(self.display, self.root, C.byref(root), C.byref(child), C.byref(rx),
                                  C.byref(ry), C.byref(x), C.byref(y), C.byref(mask)):
            return rx.value, ry.value
        return None

    def identify(self, window):
        if not window:
            return None
        pid = self.property(window, "_NET_WM_PID")
        classes = self.property(window, "WM_CLASS")
        kinds = self.property(window, "_NET_WM_WINDOW_TYPE")
        transient = self.property(window, "WM_TRANSIENT_FOR")
        if not isinstance(pid, tuple) or not pid or pid[0] <= 1 or transient:
            return None
        if kinds and self.atom("_NET_WM_WINDOW_TYPE_NORMAL") not in kinds:
            return None
        if not isinstance(classes, bytes) or not set(classes.decode(errors="replace").casefold().split("\0")) & APP_NAMES:
            return None
        if process_executable(pid[0]) not in APP_NAMES | {"wechat.bin", "weixin.bin"}:
            return None
        raw_title = self.property(window, "_NET_WM_NAME") or self.property(window, "WM_NAME")
        title = raw_title.decode(errors="replace").strip().casefold() if isinstance(raw_title, bytes) else ""
        if title not in APP_TITLES:
            return None
        bounds = self.rect(window)
        return Target(window, pid[0], bounds) if bounds and bounds.width >= 360 and bounds.height >= 250 else None

    def luminance_at(self, window, x, y):
        attrs = self.attrs(window)
        if not attrs or not attrs.visual or not (0 <= x < attrs.width and 0 <= y < attrs.height):
            return None
        visual = C.cast(attrs.visual, C.POINTER(Visual)).contents
        if not visual.red_mask or not visual.green_mask or not visual.blue_mask:
            return None
        image = self.lib.XGetImage(self.display, window, x, y, 1, 1, C.c_ulong(-1).value, 2)
        if not image:
            return None
        try:
            pixel = self.lib.XGetPixel(image, 0, 0)
            def channel(mask):
                low = mask & -mask
                return ((pixel & mask) // low) * 255 // (mask // low)
            return (channel(visual.red_mask) * 21 + channel(visual.green_mask) * 72 +
                    channel(visual.blue_mask) * 7) // 100
        finally:
            self.lib.XDestroyImage(image)

    def close(self):
        self.lib.XCloseDisplay(self.display)
        self.lib.XSetErrorHandler(self.old_error)

