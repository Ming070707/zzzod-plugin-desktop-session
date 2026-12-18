import ctypes
import os
import re
import subprocess
from typing import TYPE_CHECKING

from PySide6.QtCore import QTimer
from PySide6.QtWidgets import QApplication, QWidget
from qfluentwidgets import CheckBox, FluentIcon, MessageBox

from one_dragon.utils.log_utils import log
from one_dragon_qt.widgets.navigation_button import NavigationButton

from . import const
from .host import build_host

if TYPE_CHECKING:
    from zzz_od.context.zzz_context import ZContext


def register(ctx: 'ZContext') -> None:
    app = QApplication.instance()
    if isinstance(app, QApplication):
        QTimer.singleShot(0, app, lambda: _install(app, ctx))


def _install(app: QApplication, ctx: 'ZContext') -> None:
    try:
        window = next((w for w in app.topLevelWidgets()
                       if getattr(w, 'ctx', None) is ctx and hasattr(w, 'add_nav_widget')), None)
        if window is None:
            return
        if ctypes.windll.user32.GetSystemMetrics(0x1000):
            token = os.environ.pop('OD_DESKTOP_RECEIPT', '')
            if re.fullmatch('[0-9a-f]{32}', token):
                target = ctx.get_plugin_data_dir(const.APP_ID) / (token + '.txt')
                target.write_text('分身内一条龙已就绪  ·  切出自动静音，最小化后双击托盘图标返回。', encoding='utf-8')
            return
        if getattr(window, 'desktop_session_button', None) is not None:
            return
        button = NavigationButton(
            object_name='desktop_session_button', text=const.APP_NAME,
            icon=FluentIcon.PROJECTOR, on_click=lambda: _open(window, ctx), parent=window,
        )
        button.setToolTip('启动或显示本机桌面分身')
        window.add_nav_widget(button)
        window.desktop_session_button = button
    except Exception:
        log.exception('加载桌面分身按钮失败')


def _open(window: QWidget, ctx: 'ZContext') -> None:
    try:
        if not ctx.run_context.is_context_stop:
            raise RuntimeError('请先停止主桌面的一条龙任务。')
        data = ctx.get_plugin_data_dir(const.APP_ID)
        args = []
        if not _running():
            dialog = MessageBox(
                '启动桌面分身',
                '将通过本机远程桌面打开独立的 1920 × 1080 桌面。\n'
                '需要管理员权限。首次连接可能启用 Windows 子会话。\n\n'
                '请在 Windows 提示时登录。分身会自动打开一条龙，\n'
                '请只在分身内启动任务或修改配置。切出自动静音。\n'
                '远程音频空闲时，在本机播放分身游戏声音，不录音。',
                window,
            )
            clean = CheckBox('精简桌面（仅在新分身中退出普通桌面，减少自启）', dialog.widget)
            clean.setChecked(True)
            dialog.textLayout.addWidget(clean)
            # 官方弹窗在构造时固定大小，给新增选项预留一行。
            dialog.widget.setFixedSize(
                max(dialog.widget.width(), clean.sizeHint().width() + 48),
                dialog.widget.height() + clean.sizeHint().height() + dialog.textLayout.spacing(),
            )
            dialog.yesButton.setText('连接分身')
            dialog.cancelButton.setText('取消')
            if not dialog.exec() or not ctx.run_context.is_context_stop:
                return
            if not clean.isChecked():
                args.append('--regular')
        exe = build_host(data)
        subprocess.Popen([str(exe), *args], cwd=data)
        window.showMinimized()
    except Exception as exc:
        log.exception('无法打开桌面分身')
        box = MessageBox('无法打开桌面分身', str(exc), window)
        box.cancelButton.hide()
        box.exec()


def _running() -> bool:
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.OpenEventW.restype = ctypes.c_void_p
    handle = kernel.OpenEventW(0x00100000, False, r'Local\OneDragon.DesktopSession.Show')
    if not handle:
        return ctypes.get_last_error() == 5
    kernel.CloseHandle(ctypes.c_void_p(handle))
    return True
