"""Optional native appearance automation. Never synthesize mouse or key input."""
import sys
import time

from x11_backend import APP_NAMES, process_executable


APP = {"微信", "wechat", "weixin"}
SETTINGS = {"设置", "偏好设置", "微信设置", "settings", "preferences", "wechat settings"}
MENU = {"主菜单", "微信菜单", "main menu", "wechat menu"}
GENERAL = {"通用", "通用设置", "general"}
APPEARANCE = {"外观", "显示模式", "appearance", "theme"}
OPTIONS = {
    "light": {"浅色", "浅色模式", "明亮模式", "light", "light mode"},
    "dark": {"深色", "深色模式", "深色外观", "dark", "dark mode"},
}
ACTION_NAMES = {"activate", "click", "open", "press", "select", "toggle", "展开", "点击", "按下", "选择"}
MANUAL = "当前微信没有公开可安全调用的外观控件。请在微信「设置 → 通用 → 外观」中切换。"


class ThemeError(RuntimeError):
    pass


def named(root, allowed, roles, atspi):
    """Only consider visible controls with known roles and unambiguous labels."""
    seen = 0
    matches = []
    queue = [(root, 0)]
    while queue and seen < 180:
        node, depth = queue.pop(0)
        seen += 1
        try:
            states = node.get_state_set()
            role = node.get_role()
            showing = states.contains(atspi.StateType.SHOWING)
            if role in roles and showing and (node.get_name() or "").strip().casefold() in allowed:
                matches.append(node)
            if depth < 8 and (showing or depth < 2):
                count = node.get_child_count()
                queue.extend((child, depth + 1) for i in range(min(max(count, 0), 64))
                             if (child := node.get_child_at_index(i)) is not None)
        except Exception:
            continue
    if len(matches) == 1:
        return matches[0]
    return None


def labeled_control(root, allowed, roles, atspi):
    control = named(root, allowed, roles, atspi)
    if control is not None:
        return control
    label = named(root, allowed, {atspi.Role.LABEL}, atspi)
    if label is None:
        return None
    findings = []
    for relation in label.get_relation_set() or []:
        if relation.get_relation_type() == atspi.RelationType.LABEL_FOR:
            for i in range(max(relation.get_n_targets(), 0)):
                target = relation.get_target(i)
                if target and target.get_role() in roles and target.get_state_set().contains(atspi.StateType.SHOWING):
                    findings.append(target)
    return findings[0] if len(findings) == 1 else None


def action(node, allowed=ACTION_NAMES):
    if not node:
        return False
    try:
        actions = node.get_action_iface()
        if actions is None:
            return False
        choices = [i for i in range(actions.get_n_actions())
                   if (actions.get_action_name(i) or "").strip().casefold() in allowed]
        return len(choices) == 1 and actions.do_action(choices[0])
    except Exception:
        return False


def wait_for(lookup, timeout=1.4):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        item = lookup()
        if item is not None:
            return item
        time.sleep(0.09)
    return None


def native_toggle(pid, mode):
    try:
        import gi
        gi.require_version("Atspi", "2.0")
        from gi.repository import Atspi as atspi
    except (ImportError, ValueError) as error:
        raise ThemeError("未安装可选的 AT-SPI Python 支持。 " + MANUAL) from error
    if process_executable(pid) not in APP_NAMES | {"wechat.bin", "weixin.bin"}:
        raise ThemeError("未找到当前用户的微信进程。")
    atspi.init()
    atspi.set_timeout(400, 450)
    desktop = atspi.get_desktop(0)
    applications = []
    for i in range(min(max(desktop.get_child_count(), 0), 100)):
        try:
            app = desktop.get_child_at_index(i)
            if app and app.get_process_id() == pid:
                applications.append(app)
        except Exception:
            continue
    if len(applications) != 1:
        raise ThemeError(MANUAL)
    app = applications[0]
    frames = {atspi.Role.FRAME, atspi.Role.DIALOG, atspi.Role.WINDOW}
    nav = {atspi.Role.PUSH_BUTTON, atspi.Role.RADIO_BUTTON, atspi.Role.MENU_ITEM,
           atspi.Role.PAGE_TAB, atspi.Role.LIST_ITEM, atspi.Role.TREE_ITEM, atspi.Role.TOGGLE_BUTTON}
    menu_roles = {atspi.Role.PUSH_BUTTON, atspi.Role.MENU, atspi.Role.TOGGLE_BUTTON}
    choice_roles = {atspi.Role.MENU_ITEM, atspi.Role.RADIO_MENU_ITEM, atspi.Role.LIST_ITEM,
                    atspi.Role.RADIO_BUTTON, atspi.Role.CHECK_MENU_ITEM, atspi.Role.PUSH_BUTTON}
    appearance_roles = {atspi.Role.COMBO_BOX, atspi.Role.MENU, atspi.Role.PUSH_BUTTON,
                        atspi.Role.TOGGLE_BUTTON}
    settings = named(app, SETTINGS, frames, atspi)
    opened = False
    try:
        if settings is None:
            frame = named(app, APP, frames, atspi)
            bars = {atspi.Role.MENU_BAR} if hasattr(atspi.Role, "MENU_BAR") else set()
            # Search the native menu bar or a specifically named application menu.
            settings_command = named(frame, SETTINGS, {atspi.Role.MENU_ITEM}, atspi) if frame else None
            if settings_command is None and (not frame or not action(named(frame, MENU, menu_roles | bars, atspi))):
                raise ThemeError(MANUAL)
            if settings_command is None:
                settings_command = wait_for(lambda: named(app, SETTINGS, {atspi.Role.MENU_ITEM}, atspi))
            if not action(settings_command):
                raise ThemeError(MANUAL)
            settings = wait_for(lambda: named(app, SETTINGS, frames, atspi))
            if settings is None:
                raise ThemeError(MANUAL)
            opened = True

        general = named(settings, GENERAL, nav, atspi)
        if general:
            action(general)
        selection = wait_for(lambda: named(settings, OPTIONS[mode], choice_roles, atspi), 0.45)
        if selection is None:
            selector = wait_for(lambda: labeled_control(settings, APPEARANCE, appearance_roles, atspi), 1.0)
            if not action(selector, ACTION_NAMES | {"expand"}):
                raise ThemeError(MANUAL)
            selection = wait_for(lambda: named(settings, OPTIONS[mode], choice_roles, atspi) or
                                 named(app, OPTIONS[mode], {atspi.Role.MENU_ITEM, atspi.Role.RADIO_MENU_ITEM}, atspi))
        if not action(selection):
            raise ThemeError(MANUAL)
    finally:
        # Close only an application Settings window that this action opened.
        # Some Qt clients do not publish a safe close action.
        if opened:
            action(settings, {"close", "关闭"})


def main():
    if len(sys.argv) != 3 or sys.argv[2] not in OPTIONS:
        raise SystemExit(2)
    try:
        native_toggle(int(sys.argv[1]), sys.argv[2])
    except ThemeError as error:
        print(str(error))
        raise SystemExit(1)
    except Exception:
        print(MANUAL)
        raise SystemExit(1)


if __name__ == "__main__":
    main()

