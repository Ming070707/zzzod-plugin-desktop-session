import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

os.environ.setdefault('QT_QPA_PLATFORM', 'offscreen')

from PySide6.QtWidgets import QApplication, QWidget

from desktop_session import const, gui, settings
from desktop_session.factory import DesktopSessionFactory
from desktop_session.host import build_host


class Window(QWidget):
    def __init__(self, ctx: Mock) -> None:
        super().__init__()
        self.ctx = ctx
        self.buttons = []

    def add_nav_widget(self, button: QWidget) -> None:
        self.buttons.append(button)


class SettingsTests(unittest.TestCase):
    def test_defaults_when_missing_or_invalid(self) -> None:
        with tempfile.TemporaryDirectory() as folder:
            data = Path(folder)
            self.assertEqual(settings.DesktopSettings(), settings.load_settings(data))
            for payload in (
                'not json',
                '[]',
                '{"width": 0, "height": 1080}',
                '{"width": "1920", "height": 1080}',
                '{"width": 99999, "height": 1080}',
                '{"width": true, "height": 1080}',
                '{"width": 1920, "height": 1080, "pause_startup": "yes"}',
                '{"width": 1920, "height": 1080, "auto_login": "yes"}',
            ):
                (data / settings.CONFIG_NAME).write_text(payload, encoding='utf-8')
                self.assertEqual(settings.DesktopSettings(), settings.load_settings(data), payload)

    def test_roundtrip_and_validation(self) -> None:
        with tempfile.TemporaryDirectory() as folder:
            data = Path(folder)
            chosen = settings.DesktopSettings(3440, 1440, False, False)
            settings.save_settings(data, chosen)
            self.assertEqual(chosen, settings.load_settings(data))
            self.assertFalse((data / (settings.CONFIG_NAME + '.tmp')).exists())
            with self.assertRaises(ValueError):
                settings.save_settings(data, settings.DesktopSettings(639, 480))
            with self.assertRaises(ValueError):
                settings.save_settings(data, settings.DesktopSettings(640, 4321))

    def test_old_config_without_new_options(self) -> None:
        with tempfile.TemporaryDirectory() as folder:
            data = Path(folder)
            (data / settings.CONFIG_NAME).write_text('{"width": 2560, "height": 1440}', encoding='utf-8')
            self.assertEqual(settings.DesktopSettings(2560, 1440, True, True), settings.load_settings(data))

    def test_credential_blob_is_utf16(self) -> None:
        from desktop_session import credentials
        self.assertEqual('P@ss-中文-42', credentials._decode(credentials._encode('P@ss-中文-42')))


class DesktopTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.qt = QApplication.instance() or QApplication([])

    def setUp(self) -> None:
        self.ctx = Mock()
        self.window = Window(self.ctx)
        self.addCleanup(self.window.deleteLater)

    @patch('desktop_session.gui.ctypes.windll.user32.GetSystemMetrics', return_value=0)
    def test_reload(self, metrics: Mock) -> None:
        factory = DesktopSessionFactory(self.ctx)
        self.assertFalse(factory.default_group)
        self.assertTrue(factory.internal_app)
        self.assertIsNone(factory.create_run_record(1))
        gui.register(self.ctx)
        self.qt.processEvents()
        self.assertEqual(1, len(self.window.buttons))

    @patch('desktop_session.gui.child_guard.start')
    @patch('desktop_session.gui.ctypes.windll.user32.GetSystemMetrics', return_value=1)
    def test_child_does_not_create_another_entry(self, metrics: Mock, guard_start: Mock) -> None:
        with tempfile.TemporaryDirectory() as folder:
            self.ctx.get_plugin_data_dir.return_value = Path(folder)
            token = 'a' * 32
            with patch.dict(os.environ, OD_DESKTOP_RECEIPT=token):
                gui.register(self.ctx)
                self.qt.processEvents()
            self.ctx.get_plugin_data_dir.assert_called_once_with(const.APP_ID)
            self.assertTrue((Path(folder) / (token + '.txt')).is_file())
            self.assertEqual([], self.window.buttons)
            guard_start.assert_called_once_with()

    def test_child_dialog_guard_matches_only_known_dialog(self) -> None:
        from desktop_session import child_guard
        title = r'C:\WINDOWS\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\CrossDeviceResume.exe'
        self.assertTrue(child_guard.is_resume_error_dialog('#32770', title))
        self.assertTrue(child_guard.is_resume_error_dialog('#32770', 'CrossDeviceResume.exe'))
        self.assertFalse(child_guard.is_resume_error_dialog('#32770', 'CrossDeviceResume.exe 错误'))
        self.assertFalse(child_guard.is_resume_error_dialog('#32770', '其他错误'))
        self.assertFalse(child_guard.is_resume_error_dialog('#Notepad', title))
        self.assertFalse(child_guard.is_resume_error_dialog('#32770', r'C:\other\CrossDeviceResume2.exe'))

    @patch('desktop_session.gui.credentials.exists', return_value=False)
    def test_dialog_syncs_preset_custom_size_and_auto_login(self, cred_exists: Mock) -> None:
        dialog = gui.ResolutionDialog(settings.DesktopSettings(1920, 1080, True, True), self.window)
        self.addCleanup(dialog.deleteLater)
        self.assertEqual((1920, 1080), (dialog.width_spin.value(), dialog.height_spin.value()))
        self.assertEqual((1920, 1080), dialog.preset_box.currentData())
        index = dialog.preset_box.findData((2560, 1440))
        self.assertGreaterEqual(index, 0)
        dialog.preset_box.setCurrentIndex(index)
        self.assertEqual((2560, 1440), (dialog.width_spin.value(), dialog.height_spin.value()))
        dialog.width_spin.setValue(1234)
        dialog.height_spin.setValue(888)
        self.assertIsNone(dialog.preset_box.currentData())
        dialog.pause_startup_box.setChecked(False)
        dialog.password_edit.setText('secret')
        self.assertTrue(dialog.auto_login_box.isChecked())
        self.assertEqual('secret', dialog.password_input())
        dialog.auto_login_box.setChecked(False)
        self.assertTrue(dialog.password_edit.isHidden())
        self.assertEqual('', dialog.password_input())
        self.assertEqual(settings.DesktopSettings(1234, 888, False, False), dialog.settings())
        dialog.auto_login_box.setChecked(True)
        self.assertFalse(dialog.password_edit.isHidden())
        self.assertEqual(settings.DesktopSettings(1234, 888, False, True), dialog.settings())
        dialog.width_spin.setValue(2560)
        dialog.height_spin.setValue(1440)
        self.assertEqual((2560, 1440), dialog.preset_box.currentData())

    @patch('desktop_session.gui.credentials.exists', return_value=True)
    def test_dialog_with_saved_password(self, cred_exists: Mock) -> None:
        dialog = gui.ResolutionDialog(settings.DesktopSettings(), self.window)
        self.addCleanup(dialog.deleteLater)
        self.assertIn('已保存', dialog.password_edit.placeholderText())

    @patch('desktop_session.gui.ResolutionDialog')
    @patch('desktop_session.gui.subprocess.Popen')
    @patch('desktop_session.gui._running', return_value=False)
    def test_cancel(self, running: Mock, launch: Mock, dialog_cls: Mock) -> None:
        with tempfile.TemporaryDirectory() as folder:
            self.ctx.run_context.is_context_stop = True
            self.ctx.get_plugin_data_dir.return_value = Path(folder)
            dialog_cls.return_value.exec.return_value = False
            gui._open(self.window, self.ctx)
            launch.assert_not_called()
            self.assertFalse(self.window.isMinimized())
            self.assertFalse((Path(folder) / settings.CONFIG_NAME).exists())

    @patch('desktop_session.gui.credentials.exists', return_value=False)
    @patch('desktop_session.gui.credentials.sign_in_name', return_value='MicrosoftAccount\\test@example.com')
    @patch('desktop_session.gui.credentials.save')
    @patch('desktop_session.gui.build_host')
    @patch('desktop_session.gui.ResolutionDialog')
    @patch('desktop_session.gui.subprocess.Popen')
    @patch('desktop_session.gui._running', return_value=False)
    def test_open_saves_password_and_passes_resolution(
            self, running: Mock, launch: Mock, dialog_cls: Mock, build: Mock,
            save_credential: Mock, sign_in: Mock, cred_exists: Mock) -> None:
        with tempfile.TemporaryDirectory() as folder:
            data = Path(folder)
            self.ctx.run_context.is_context_stop = True
            self.ctx.get_plugin_data_dir.return_value = data
            chosen = settings.DesktopSettings(2560, 1440, False, True)
            settings.save_settings(data, chosen)
            dialog_cls.return_value.exec.return_value = True
            dialog_cls.return_value.settings.return_value = chosen
            dialog_cls.return_value.password_input.return_value = 'secret-password'
            exe = data / 'DesktopSession-test.exe'
            build.return_value = exe
            gui._open(self.window, self.ctx)
            save_credential.assert_called_once_with('MicrosoftAccount\\test@example.com', 'secret-password')
            launch.assert_called_once_with(
                [str(exe), '--width', '2560', '--height', '1440', '--keep-startup', '--auto-login'], cwd=data
            )
            self.assertEqual(chosen, settings.load_settings(data))
            self.assertTrue(self.window.isMinimized())
            dialog_cls.assert_called_once_with(chosen, self.window)

    @patch('desktop_session.gui.credentials.exists', return_value=False)
    @patch('desktop_session.gui.credentials.save')
    @patch('desktop_session.gui.build_host')
    @patch('desktop_session.gui.ResolutionDialog')
    @patch('desktop_session.gui.subprocess.Popen')
    @patch('desktop_session.gui._running', return_value=False)
    def test_open_default_attempts_auto_login_without_saving(
            self, running: Mock, launch: Mock, dialog_cls: Mock, build: Mock,
            save_credential: Mock, cred_exists: Mock) -> None:
        with tempfile.TemporaryDirectory() as folder:
            data = Path(folder)
            self.ctx.run_context.is_context_stop = True
            self.ctx.get_plugin_data_dir.return_value = data
            chosen = settings.DesktopSettings(1920, 1080, True, True)
            dialog_cls.return_value.exec.return_value = True
            dialog_cls.return_value.settings.return_value = chosen
            dialog_cls.return_value.password_input.return_value = ''
            exe = data / 'DesktopSession-test.exe'
            build.return_value = exe
            gui._open(self.window, self.ctx)
            save_credential.assert_not_called()
            launch.assert_called_once_with(
                [str(exe), '--width', '1920', '--height', '1080', '--auto-login'], cwd=data
            )

    @patch('desktop_session.gui.credentials.save')
    @patch('desktop_session.gui.credentials.forget')
    @patch('desktop_session.gui.build_host')
    @patch('desktop_session.gui.ResolutionDialog')
    @patch('desktop_session.gui.subprocess.Popen')
    @patch('desktop_session.gui._running', return_value=False)
    def test_open_without_auto_login_forgets_password(
            self, running: Mock, launch: Mock, dialog_cls: Mock, build: Mock,
            forget_credential: Mock, save_credential: Mock) -> None:
        with tempfile.TemporaryDirectory() as folder:
            data = Path(folder)
            self.ctx.run_context.is_context_stop = True
            self.ctx.get_plugin_data_dir.return_value = data
            chosen = settings.DesktopSettings(1600, 900, False, False)
            dialog_cls.return_value.exec.return_value = True
            dialog_cls.return_value.settings.return_value = chosen
            dialog_cls.return_value.password_input.return_value = 'ignored'
            exe = data / 'DesktopSession-test.exe'
            build.return_value = exe
            gui._open(self.window, self.ctx)
            forget_credential.assert_called_once_with()
            save_credential.assert_not_called()
            launch.assert_called_once_with(
                [str(exe), '--width', '1600', '--height', '900', '--keep-startup'], cwd=data
            )
            self.assertEqual(chosen, settings.load_settings(data))

    @patch('desktop_session.gui.build_host')
    @patch('desktop_session.gui.ResolutionDialog')
    @patch('desktop_session.gui.subprocess.Popen')
    @patch('desktop_session.gui._running', return_value=True)
    def test_existing_instance_is_only_woken(self, running: Mock, launch: Mock, dialog_cls: Mock, build: Mock) -> None:
        self.ctx.run_context.is_context_stop = True
        exe = Path('DesktopSession-test.exe')
        build.return_value = exe
        gui._open(self.window, self.ctx)
        dialog_cls.assert_not_called()
        launch.assert_called_once_with([str(exe)], cwd=self.ctx.get_plugin_data_dir.return_value)
        self.assertTrue(self.window.isMinimized())

    def test_compile_and_cache(self) -> None:
        with tempfile.TemporaryDirectory() as folder:
            path = build_host(Path(folder))
            self.assertEqual(b'MZ', path.read_bytes()[:2])
            with patch('desktop_session.host.subprocess.run') as compiler:
                self.assertEqual(path, build_host(Path(folder)))
                compiler.assert_not_called()
