import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

os.environ.setdefault('QT_QPA_PLATFORM', 'offscreen')

from PySide6.QtWidgets import QApplication, QWidget

from desktop_session import const, gui
from desktop_session.factory import DesktopSessionFactory
from desktop_session.host import build_host


class Window(QWidget):
    def __init__(self, ctx: Mock) -> None:
        super().__init__()
        self.ctx = ctx
        self.buttons = []

    def add_nav_widget(self, button: QWidget) -> None:
        self.buttons.append(button)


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

    @patch('desktop_session.gui.ctypes.windll.user32.GetSystemMetrics', return_value=1)
    def test_child_does_not_create_another_entry(self, metrics: Mock) -> None:
        with tempfile.TemporaryDirectory() as folder:
            self.ctx.get_plugin_data_dir.return_value = Path(folder)
            token = 'a' * 32
            with patch.dict(os.environ, OD_DESKTOP_RECEIPT=token):
                gui.register(self.ctx)
                self.qt.processEvents()
            self.ctx.get_plugin_data_dir.assert_called_once_with(const.APP_ID)
            self.assertTrue((Path(folder) / (token + '.txt')).is_file())
            self.assertEqual([], self.window.buttons)

    @patch.object(gui.MessageBox, 'exec', return_value=False)
    @patch('desktop_session.gui.subprocess.Popen')
    @patch('desktop_session.gui._running', return_value=False)
    def test_cancel(self, running: Mock, launch: Mock, dialog: Mock) -> None:
        self.ctx.run_context.is_context_stop = True
        gui._open(self.window, self.ctx)
        dialog.assert_called_once()
        launch.assert_not_called()
        self.assertFalse(self.window.isMinimized())

    @patch('desktop_session.gui.subprocess.Popen')
    @patch('desktop_session.gui._running', return_value=False)
    @patch('desktop_session.gui.build_host', return_value='example.exe')
    def test_connection_modes(self, build: Mock, running: Mock, launch: Mock) -> None:
        self.ctx.run_context.is_context_stop = True
        self.window.resize(1100, 800)
        for regular in (False, True):
            def accept(dialog: gui.MessageBox) -> bool:
                option = dialog.findChild(gui.CheckBox)
                self.assertTrue(option.isChecked())
                option.setChecked(not regular)
                return True

            with patch.object(gui.MessageBox, 'exec', accept):
                gui._open(self.window, self.ctx)
            expected = ['example.exe', '--regular'] if regular else ['example.exe']
            self.assertEqual(launch.call_args[0][0], expected)
            self.window.showNormal()

    def test_compile_and_cache(self) -> None:
        with tempfile.TemporaryDirectory() as folder:
            path = build_host(Path(folder))
            self.assertEqual(b'MZ', path.read_bytes()[:2])
            with patch('desktop_session.host.subprocess.run') as compiler:
                self.assertEqual(path, build_host(Path(folder)))
                compiler.assert_not_called()
