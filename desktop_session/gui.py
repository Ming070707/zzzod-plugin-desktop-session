import ctypes
import os
import re
import subprocess
from typing import TYPE_CHECKING

from PySide6.QtCore import QTimer
from PySide6.QtWidgets import (
    QApplication,
    QDialog,
    QHBoxLayout,
    QLabel,
    QLineEdit,
    QVBoxLayout,
    QWidget,
)
from qfluentwidgets import (
    BodyLabel,
    CheckBox,
    ComboBox,
    FluentIcon,
    LineEdit,
    MessageBox,
    PrimaryPushButton,
    PushButton,
    SpinBox,
    TitleLabel,
    isDarkTheme,
)

from one_dragon.utils.log_utils import log
from one_dragon_qt.widgets.navigation_button import NavigationButton

from . import child_guard, const, credentials
from .host import build_host
from .settings import (
    MAX_HEIGHT,
    MAX_WIDTH,
    MIN_HEIGHT,
    MIN_WIDTH,
    PRESETS,
    DesktopSettings,
    load_settings,
    save_settings,
)

if TYPE_CHECKING:
    from zzz_od.context.zzz_context import ZContext


class ResolutionDialog(QDialog):
    """连接前选择分辨率、自启暂停与自动登录（记住密码）设置。"""

    def __init__(self, settings: DesktopSettings, parent: QWidget | None = None) -> None:
        super().__init__(parent)
        self.setWindowTitle('连接桌面分身')
        self.setModal(True)
        self.setMinimumWidth(470)
        background = 'rgb(32, 32, 32)' if isDarkTheme() else 'rgb(243, 243, 243)'
        self.setStyleSheet(f'QDialog {{ background-color: {background}; }}')

        layout = QVBoxLayout(self)
        layout.setContentsMargins(24, 20, 24, 20)
        layout.setSpacing(12)

        layout.addWidget(TitleLabel('连接桌面分身', self))
        description = BodyLabel(
            '分身将按所选分辨率渲染，游戏和一条龙界面共享同一套文件与配置。'
            '可保存 Windows 账户密码实现自动登录，也可以按提示手动登录。',
            self,
        )
        description.setWordWrap(True)
        layout.addWidget(description)

        resolution_row = QHBoxLayout()
        resolution_row.setSpacing(8)
        resolution_row.addWidget(BodyLabel('分辨率', self))
        self.preset_box = ComboBox(self)
        for width, height in PRESETS:
            self.preset_box.addItem(f'{width} × {height}', userData=(width, height))
        self.preset_box.addItem('自定义', userData=None)
        resolution_row.addWidget(self.preset_box, 1)
        layout.addLayout(resolution_row)

        size_row = QHBoxLayout()
        size_row.setSpacing(8)
        self.width_spin = SpinBox(self)
        self.width_spin.setRange(MIN_WIDTH, MAX_WIDTH)
        self.width_spin.setValue(settings.width)
        self.width_spin.setSuffix(' px')
        self.height_spin = SpinBox(self)
        self.height_spin.setRange(MIN_HEIGHT, MAX_HEIGHT)
        self.height_spin.setValue(settings.height)
        self.height_spin.setSuffix(' px')
        size_row.addWidget(BodyLabel('宽', self))
        size_row.addWidget(self.width_spin, 1)
        size_row.addWidget(QLabel('×', self))
        size_row.addWidget(BodyLabel('高', self))
        size_row.addWidget(self.height_spin, 1)
        layout.addLayout(size_row)

        limit = BodyLabel(
            f'可自由输入 {MIN_WIDTH} × {MIN_HEIGHT} 至 {MAX_WIDTH} × {MAX_HEIGHT} 之间的任意分辨率。'
            '修改分辨率后需要关闭分身再重新连接。',
            self,
        )
        limit.setWordWrap(True)
        layout.addWidget(limit)

        self.pause_startup_box = CheckBox('登录时暂时暂停开机自启应用（推荐）', self)
        self.pause_startup_box.setChecked(settings.pause_startup)
        layout.addWidget(self.pause_startup_box)
        startup_hint = BodyLabel(
            '分身是同一账户的新 Windows 会话，登录时系统会再次运行开机自启项。'
            '勾选后只在本次登录期间暂停标准自启项，分身就绪后自动恢复，主桌面不受影响。',
            self,
        )
        startup_hint.setWordWrap(True)
        layout.addWidget(startup_hint)

        self.saved_password = credentials.exists()
        self.auto_login_box = CheckBox('自动登录并记住密码（保存在 Windows 凭据管理器）', self)
        self.auto_login_box.setChecked(settings.auto_login)
        self.auto_login_box.toggled.connect(self._sync_auto_login)
        layout.addWidget(self.auto_login_box)
        self.password_edit = LineEdit(self)
        self.password_edit.setEchoMode(QLineEdit.EchoMode.Password)
        self.password_edit.setClearButtonEnabled(False)
        layout.addWidget(self.password_edit)
        self.login_hint = BodyLabel('', self)
        self.login_hint.setWordWrap(True)
        layout.addWidget(self.login_hint)
        self._sync_auto_login()

        buttons = QHBoxLayout()
        buttons.addStretch(1)
        cancel = PushButton('取消', self)
        cancel.clicked.connect(self.reject)
        connect = PrimaryPushButton('连接分身', self)
        connect.setDefault(True)
        connect.clicked.connect(self.accept)
        buttons.addWidget(cancel)
        buttons.addWidget(connect)
        layout.addLayout(buttons)

        self.preset_box.currentIndexChanged.connect(self._apply_preset)
        self.width_spin.valueChanged.connect(self._sync_preset)
        self.height_spin.valueChanged.connect(self._sync_preset)
        self._select_matching_preset()
        if self.auto_login_box.isChecked() and not self.saved_password:
            QTimer.singleShot(0, self.password_edit.setFocus)

    def _sync_auto_login(self, _checked: bool = False) -> None:
        checked = self.auto_login_box.isChecked()
        self.password_edit.setVisible(checked)
        if not checked:
            self.password_edit.clear()
            self.login_hint.setText('不保存密码；每次连接时在 Windows 登录界面手动输入。确认连接后会清除已保存的密码。')
        elif self.saved_password:
            self.password_edit.setPlaceholderText('已保存密码：留空沿用，填写新密码可更新')
            self.login_hint.setText('已保存在 Windows 凭据管理器，下次打开无需再输入密码。')
        else:
            self.password_edit.setPlaceholderText('Windows 账户密码（首次填写，PIN 不可用于分身）')
            self.login_hint.setText(
                '填写一次后保存到 Windows 凭据管理器，以后自动登录。留空会先尝试 Windows 自动登录，'
                '部分账户或安全策略可能不支持。'
            )

    def _apply_preset(self, _index: int) -> None:
        preset = self.preset_box.currentData()
        if preset is None:
            return
        width, height = preset
        self.width_spin.blockSignals(True)
        self.height_spin.blockSignals(True)
        self.width_spin.setValue(width)
        self.height_spin.setValue(height)
        self.width_spin.blockSignals(False)
        self.height_spin.blockSignals(False)

    def _select_matching_preset(self) -> None:
        width, height = self.width_spin.value(), self.height_spin.value()
        index = self.preset_box.findData((width, height))
        if index < 0:
            index = self.preset_box.findData(None)
        self.preset_box.blockSignals(True)
        self.preset_box.setCurrentIndex(index)
        self.preset_box.blockSignals(False)

    def _sync_preset(self, _value: int) -> None:
        self._select_matching_preset()

    def settings(self) -> DesktopSettings:
        return DesktopSettings(
            self.width_spin.value(),
            self.height_spin.value(),
            self.pause_startup_box.isChecked(),
            self.auto_login_box.isChecked(),
        )

    def password_input(self) -> str:
        return self.password_edit.text() if self.auto_login_box.isChecked() else ''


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
            child_guard.start()
            token = os.environ.pop('OD_DESKTOP_RECEIPT', '')
            if re.fullmatch('[0-9a-f]{32}', token):
                target = ctx.get_plugin_data_dir(const.APP_ID) / (token + '.txt')
                target.write_text('分身内一条龙已就绪  ·  最小化后可双击托盘图标返回。', encoding='utf-8')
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
        if not _running():
            dialog = ResolutionDialog(load_settings(data), window)
            if not dialog.exec() or not ctx.run_context.is_context_stop:
                return
            settings = dialog.settings()
            password = dialog.password_input()
            dialog.password_edit.clear()
            if settings.auto_login:
                if password:
                    try:
                        credentials.save(credentials.sign_in_name(), password)
                    except OSError as exc:
                        raise RuntimeError(f'无法保存密码到 Windows 凭据管理器：{exc}') from exc
                    finally:
                        password = ''
                else:
                    password = ''
            else:
                try:
                    credentials.forget()
                except OSError as exc:
                    raise RuntimeError(f'无法清除已保存的密码：{exc}') from exc
            save_settings(data, settings)
            exe = build_host(data)
            args = ['--width', str(settings.width), '--height', str(settings.height)]
            if not settings.pause_startup:
                args.append('--keep-startup')
            if settings.auto_login:
                args.append('--auto-login')
            subprocess.Popen([str(exe), *args], cwd=data)
        else:
            # 已有实例只负责唤回窗口；修改分辨率或自动登录需先关闭分身。
            exe = build_host(data)
            subprocess.Popen([str(exe)], cwd=data)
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
