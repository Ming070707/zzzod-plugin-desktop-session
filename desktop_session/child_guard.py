"""关闭子会话里 Windows 自身弹出的已知跨设备恢复错误框。

Windows 11 偶尔会在子会话中尝试启动
``SystemApps\\MicrosoftWindows.Client.CBS_*\\CrossDeviceResume.exe``，
因子会话环境限制弹出“Windows 无法访问指定设备、路径或文件”。
这里只在子会话内识别该标准对话框（#32770 且标题以
``\\CrossDeviceResume.exe`` 结尾）并发送关闭消息，不处理其他窗口。
"""

import ctypes
import threading
import time
from ctypes import wintypes

from one_dragon.utils.log_utils import log

DIALOG_CLASS = '#32770'
RESUME_TITLE_SUFFIX = '\\CrossDeviceResume.exe'
RESUME_TITLE = 'CrossDeviceResume.exe'
WM_CLOSE = 0x0010
POLL_SECONDS = 0.75

_started = False
_lock = threading.Lock()


def is_resume_error_dialog(class_name: str, title: str) -> bool:
    if class_name != DIALOG_CLASS or not title:
        return False
    lowered = title.lower()
    return lowered.endswith(RESUME_TITLE_SUFFIX.lower()) or lowered == RESUME_TITLE.lower()


def _read_title(hwnd: int, user32) -> str:
    length = user32.GetWindowTextLengthW(hwnd)
    if length <= 0:
        return ''
    buffer = ctypes.create_unicode_buffer(length + 1)
    user32.GetWindowTextW(hwnd, buffer, length + 1)
    return buffer.value


def dismiss_once() -> bool:
    """扫描当前会话顶层窗口，存在已知错误框时发送 WM_CLOSE。"""
    winfunctype = getattr(ctypes, 'WINFUNCTYPE', None)
    if winfunctype is None:
        return False
    user32 = ctypes.WinDLL('user32')
    callback_type = winfunctype(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    user32.EnumWindows.argtypes = [callback_type, wintypes.LPARAM]
    user32.EnumWindows.restype = wintypes.BOOL
    user32.GetClassNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
    user32.GetClassNameW.restype = ctypes.c_int
    user32.GetWindowTextLengthW.argtypes = [wintypes.HWND]
    user32.GetWindowTextLengthW.restype = ctypes.c_int
    user32.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
    user32.GetWindowTextW.restype = ctypes.c_int
    user32.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
    user32.PostMessageW.restype = wintypes.BOOL

    dismissed = []

    def callback(hwnd, _lparam):
        class_name = ctypes.create_unicode_buffer(64)
        if user32.GetClassNameW(hwnd, class_name, len(class_name)) <= 0:
            return True
        if class_name.value != DIALOG_CLASS:
            return True
        title = _read_title(hwnd, user32)
        if is_resume_error_dialog(class_name.value, title):
            user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
            dismissed.append(title)
        return True

    user32.EnumWindows(callback_type(callback), 0)
    if dismissed:
        log.info('已关闭子会话中 Windows 的跨设备恢复错误提示：%s', dismissed[0])
    return bool(dismissed)


def _run() -> None:
    while True:
        try:
            dismiss_once()
        except Exception:
            pass
        time.sleep(POLL_SECONDS)


def start() -> bool:
    """在子会话的一条龙进程中启动一次后台守护线程。"""
    global _started
    with _lock:
        if _started:
            return False
        _started = True
    threading.Thread(target=_run, name='child-session-dialog-guard', daemon=True).start()
    return True
