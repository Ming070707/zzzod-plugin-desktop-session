from one_dragon.base.operation.operation_node import operation_node
from one_dragon.base.operation.operation_round_result import OperationRoundResult
from zzz_od.application.zzz_application import ZApplication
from zzz_od.context.zzz_context import ZContext

from . import const


class DesktopSessionApp(ZApplication):
    """仅允许从主窗口显式连接，防止应用组或脚本意外创建子会话。"""

    def __init__(self, ctx: ZContext) -> None:
        super().__init__(ctx, const.APP_ID, op_name=const.APP_NAME, need_check_game_win=False)

    @operation_node(name='检查使用环境', is_start_node=True)
    def check_host(self) -> OperationRoundResult:
        return self.round_fail('请在主桌面侧栏点击「桌面分身」')
