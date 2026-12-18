import sys
from typing import TYPE_CHECKING

from one_dragon.base.operation.application.application_config import ApplicationConfig
from one_dragon.base.operation.application.application_factory import ApplicationFactory
from one_dragon.utils.log_utils import log

from . import const

if TYPE_CHECKING:
    from zzz_od.application.zzz_application import ZApplication
    from zzz_od.context.zzz_context import ZContext


class DesktopSessionFactory(ApplicationFactory):
    def __init__(self, ctx: 'ZContext') -> None:
        super().__init__(const)
        self.ctx = ctx
        # 注册可能在工作线程进行，命令行任务不加载界面模块。
        if sys.platform == 'win32' and 'PySide6.QtWidgets' in sys.modules:
            try:
                from .gui import register
                register(ctx)
            except Exception:
                log.exception('桌面分身入口注册失败')

    def create_config(self, instance_idx: int, group_id: str) -> ApplicationConfig:
        return ApplicationConfig(self.app_id, instance_idx, group_id)

    def create_application(self, instance_idx: int, group_id: str) -> 'ZApplication':
        from .app import DesktopSessionApp
        return DesktopSessionApp(self.ctx)
