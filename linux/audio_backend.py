"""Route only identifiable WeChat recording streams through the local Pulse server."""
from dataclasses import dataclass
import json
import os
from pathlib import Path
import socket
import subprocess
import threading
import time

from x11_backend import APP_NAMES, process_birth, process_executable


@dataclass(frozen=True)
class Source:
    index: int
    name: str
    label: str


def sources_from_json(records):
    result = []
    for entry in records:
        if not isinstance(entry, dict):
            continue
        name = entry.get("name")
        index = entry.get("index")
        if not isinstance(name, str) or not isinstance(index, int) or name.endswith(".monitor"):
            continue
        monitor = entry.get("monitor_of_sink")
        if monitor not in (None, "", "n/a", "4294967295", 4294967295, -1):
            continue
        label = entry.get("description") or name
        result.append(Source(index, name, label if isinstance(label, str) else name))
    return result


def parent_pid(pid):
    try:
        status = (Path("/proc") / str(pid) / "stat").read_text(encoding="utf-8", errors="replace")
        return int(status.rsplit(")", 1)[1].split()[1])
    except (OSError, IndexError, ValueError):
        return 0


def belongs_to_target(properties, target, process_lookup=process_executable, parent_lookup=parent_pid):
    try:
        pid = int(properties.get("application.process.id", ""))
    except (TypeError, ValueError):
        return False
    host = properties.get("application.process.host")
    if host and str(host).casefold() not in {socket.gethostname().casefold(), "localhost"}:
        return False
    if pid == target:
        return True
    if process_lookup(pid) not in APP_NAMES | {"wechat.bin", "weixin.bin", "wechatappex"}:
        return False
    for _ in range(12):
        pid = parent_lookup(pid)
        if pid <= 1:
            return False
        if pid == target:
            return True
    return False


def route_plan(records, target, source, matcher=belongs_to_target):
    for entry in records:
        if not isinstance(entry, dict):
            continue
        stream_id = entry.get("index")
        index = entry.get("source")
        properties = entry.get("properties")
        if isinstance(stream_id, int) and index != source.index and isinstance(properties, dict):
            if matcher(properties, target):
                yield stream_id


class Pulse:
    def __init__(self):
        self.env = dict(os.environ, LC_ALL="C")
        # This desktop tool operates only on the local audio service.
        pulse_addr = self.env.get("PULSE_SERVER")
        if pulse_addr and not pulse_addr.startswith("unix:") and not pulse_addr.startswith("/"):
            raise RuntimeError("PULSE_SERVER 指向非本机服务。请使用本机 PulseAudio 或 PipeWire 音频。")

    def call(self, *args):
        try:
            result = subprocess.run(["pactl", *args], text=True, encoding="utf-8",
                                    errors="replace", timeout=2.0, capture_output=True,
                                    check=False, env=self.env)
        except (OSError, subprocess.TimeoutExpired) as error:
            raise RuntimeError("无法访问本机音频服务。") from error
        if result.returncode:
            raise RuntimeError(result.stderr.strip() or "pactl 执行失败")
        return result.stdout.strip()

    def list(self, kind):
        try:
            data = json.loads(self.call("--format=json", "list", kind))
        except ValueError as error:
            raise RuntimeError("当前 pactl 不支持 JSON 设备列表。") from error
        if not isinstance(data, list):
            raise RuntimeError("本机音频服务未返回设备或录音列表。")
        return data

    def subscribe(self):
        event = subprocess.Popen(["pactl", "subscribe"], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                 stderr=subprocess.DEVNULL, env=self.env)
        os.set_blocking(event.stdout.fileno(), False)
        return event


class AudioWorker:
    def __init__(self, selection):
        self.lock = threading.Lock()
        self.trigger = threading.Event()
        self.stopping = threading.Event()
        self.target = None
        self.selection = selection
        self.devices = ()
        self.status = ""
        self.pulse = None
        self.event = None
        self.worker = threading.Thread(target=self.run, daemon=True)
        self.worker.start()

    def set_target(self, pid):
        new_value = (pid, process_birth(pid)) if pid else None
        with self.lock:
            if new_value == self.target:
                return
            self.target = new_value
            self.trigger.set()

    def select(self, name):
        with self.lock:
            self.selection = name
            self.trigger.set()

    def refresh(self):
        self.trigger.set()

    def snapshot(self):
        with self.lock:
            return self.devices, self.status

    def publish(self, devices, status):
        with self.lock:
            self.devices, self.status = devices, status

    def close(self):
        self.stopping.set()
        self.trigger.set()
        self.worker.join(timeout=2.5)

    def drop_event(self):
        if self.event is None:
            return
        if self.event.poll() is None:
            self.event.terminate()
            try:
                self.event.wait(timeout=0.4)
            except subprocess.TimeoutExpired:
                self.event.kill()
                self.event.wait()
        self.event.stdout.close()
        self.event = None

    def run(self):
        next_connect = 0.0
        next_refresh = 0.0
        devices = ()
        try:
            self.pulse = Pulse()
            while not self.stopping.is_set():
                now = time.monotonic()
                if self.event is None or self.event.poll() is not None:
                    self.drop_event()
                    if now >= next_connect:
                        next_connect = now + 2.0
                        try:
                            self.event = self.pulse.subscribe()
                        except OSError:
                            pass
                event_data = b""
                if self.event is not None:
                    try:
                        event_data = os.read(self.event.stdout.fileno(), 65536)
                    except BlockingIOError:
                        pass
                forced = self.trigger.is_set()
                self.trigger.clear()
                if forced or event_data or now >= next_refresh:
                    next_refresh = now + 0.75
                    try:
                        devices = tuple(sources_from_json(self.pulse.list("sources")))
                        self.route(devices)
                    except RuntimeError as error:
                        self.publish(devices, str(error))
                self.trigger.wait(0.08)
        except RuntimeError as error:
            self.publish(devices, str(error))
        finally:
            self.drop_event()

    def route(self, devices):
        with self.lock:
            selection, target = self.selection, self.target
        if not selection:
            self.publish(devices, "使用微信当前的系统输入设置")
            return
        if not target or not target[1] or not self.valid(target):
            self.publish(devices, "等待微信主窗口")
            return
        name = self.pulse.call("get-default-source") if selection == "default" else selection
        source = next((device for device in devices if device.name == name), None)
        if not source:
            self.publish(devices, "所选输入当前不可用，等待设备重新连接")
            return
        streams = self.pulse.list("source-outputs")
        if not self.valid(target):
            return
        for stream in route_plan(streams, target[0], source):
            if not self.valid(target):
                return
            try:
                self.pulse.call("move-source-output", str(stream), source.name)
            except RuntimeError as error:
                self.publish(devices, "微信录音流可能已结束，继续监听。 " + str(error))
                return
        self.publish(devices, "已选择 " + source.label + "。正在监听微信的录音流。")

    @staticmethod
    def valid(target):
        return (process_birth(target[0]) == target[1] and
                process_executable(target[0]) in APP_NAMES | {"wechat.bin", "weixin.bin"})

