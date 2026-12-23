import json
from dataclasses import asdict, dataclass
from pathlib import Path

DEFAULT_WIDTH = 1920
DEFAULT_HEIGHT = 1080
MIN_WIDTH = 640
MAX_WIDTH = 7680
MIN_HEIGHT = 480
MAX_HEIGHT = 4320

# 常用预设，界面里也可以直接输入任意范围内的宽高。
PRESETS = (
    (1024, 768),
    (1280, 720),
    (1280, 800),
    (1366, 768),
    (1600, 900),
    (1920, 1080),
    (1920, 1200),
    (2560, 1440),
    (2560, 1600),
    (3440, 1440),
    (3840, 2160),
)

CONFIG_NAME = 'config.json'


@dataclass(frozen=True)
class DesktopSettings:
    width: int = DEFAULT_WIDTH
    height: int = DEFAULT_HEIGHT
    pause_startup: bool = True
    auto_login: bool = True


def valid_resolution(width: object, height: object) -> bool:
    if isinstance(width, bool) or isinstance(height, bool):
        return False
    if not isinstance(width, int) or not isinstance(height, int):
        return False
    return MIN_WIDTH <= width <= MAX_WIDTH and MIN_HEIGHT <= height <= MAX_HEIGHT


def load_settings(data: Path) -> DesktopSettings:
    """读取上次选择的分辨率；缺失或损坏时回退到 1920 × 1080。"""
    try:
        raw = json.loads((data / CONFIG_NAME).read_text(encoding='utf-8'))
        width, height = raw.get('width'), raw.get('height')
        pause_startup = raw.get('pause_startup', True)
        auto_login = raw.get('auto_login', True)
        if (valid_resolution(width, height) and isinstance(pause_startup, bool)
                and isinstance(auto_login, bool)):
            return DesktopSettings(width, height, pause_startup, auto_login)
    except (OSError, ValueError, TypeError, AttributeError):
        pass
    return DesktopSettings()


def save_settings(data: Path, settings: DesktopSettings) -> None:
    if not valid_resolution(settings.width, settings.height):
        raise ValueError(
            f'分辨率需在 {MIN_WIDTH} × {MIN_HEIGHT} 至 {MAX_WIDTH} × {MAX_HEIGHT} 之间。'
        )
    data.mkdir(parents=True, exist_ok=True)
    target = data / CONFIG_NAME
    temp = data / (CONFIG_NAME + '.tmp')
    payload = json.dumps(asdict(settings), ensure_ascii=False, indent=2)
    temp.write_text(payload, encoding='utf-8')
    temp.replace(target)
