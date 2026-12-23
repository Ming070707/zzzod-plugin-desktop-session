"""Windows 凭据管理器中的分身自动登录凭据。

密码只在用户勾选「自动登录并记住密码」并主动填写时写入，由 Windows 凭据管理器
按当前用户加密保存；插件日志和配置文件都不记录密码。
"""

import ctypes
import os
from ctypes import wintypes

CRED_TYPE_GENERIC = 1
CRED_PERSIST_LOCAL_MACHINE = 2
ERROR_NOT_FOUND = 1168
TARGET = 'zzzod/desktop-session/localhost'
COMMENT = '一条龙桌面分身自动登录'


class _Credential(ctypes.Structure):
    _fields_ = [
        ('Flags', wintypes.DWORD),
        ('Type', wintypes.DWORD),
        ('TargetName', wintypes.LPWSTR),
        ('Comment', wintypes.LPWSTR),
        ('LastWritten', wintypes.FILETIME),
        ('CredentialBlobSize', wintypes.DWORD),
        ('CredentialBlob', ctypes.POINTER(ctypes.c_ubyte)),
        ('Persist', wintypes.DWORD),
        ('AttributeCount', wintypes.DWORD),
        ('Attributes', ctypes.c_void_p),
        ('TargetAlias', wintypes.LPWSTR),
        ('UserName', wintypes.LPWSTR),
    ]


def _advapi32():
    lib = ctypes.WinDLL('advapi32', use_last_error=True)
    lib.CredWriteW.argtypes = [ctypes.POINTER(_Credential), wintypes.DWORD]
    lib.CredWriteW.restype = wintypes.BOOL
    lib.CredReadW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                              ctypes.POINTER(ctypes.POINTER(_Credential))]
    lib.CredReadW.restype = wintypes.BOOL
    lib.CredDeleteW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD]
    lib.CredDeleteW.restype = wintypes.BOOL
    lib.CredFree.argtypes = [ctypes.c_void_p]
    lib.CredFree.restype = None
    return lib


def _decode(blob: bytes) -> str:
    return blob.decode('utf-16-le', errors='replace').rstrip('\x00')


def _encode(password: str) -> bytes:
    return password.encode('utf-16-le')


def load() -> tuple[str, str] | None:
    """读取保存的 (登录用户名, 密码)；不存在或无法读取时返回 None。"""
    lib = _advapi32()
    ptr = ctypes.POINTER(_Credential)()
    if not lib.CredReadW(TARGET, CRED_TYPE_GENERIC, 0, ctypes.byref(ptr)):
        return None
    try:
        item = ptr.contents
        user = item.UserName or ''
        if not user:
            return None
        size = int(item.CredentialBlobSize)
        raw = ctypes.string_at(item.CredentialBlob, size) if size and item.CredentialBlob else b''
        return user, _decode(raw)
    finally:
        lib.CredFree(ptr)


def exists() -> bool:
    return load() is not None


def save(user: str, password: str) -> None:
    """把凭据写入当前用户的 Windows 凭据管理器。"""
    if not user:
        raise ValueError('缺少 Windows 账户登录名。')
    lib = _advapi32()
    raw = _encode(password)
    blob = (ctypes.c_ubyte * len(raw)).from_buffer_copy(raw) if raw else None
    target = ctypes.create_unicode_buffer(TARGET)
    comment = ctypes.create_unicode_buffer(COMMENT)
    name = ctypes.create_unicode_buffer(user)
    item = _Credential()
    item.Type = CRED_TYPE_GENERIC
    item.TargetName = ctypes.cast(target, wintypes.LPWSTR)
    item.Comment = ctypes.cast(comment, wintypes.LPWSTR)
    item.CredentialBlobSize = len(raw)
    item.CredentialBlob = ctypes.cast(blob, ctypes.POINTER(ctypes.c_ubyte)) if blob else None
    item.Persist = CRED_PERSIST_LOCAL_MACHINE
    item.UserName = ctypes.cast(name, wintypes.LPWSTR)
    if not lib.CredWriteW(ctypes.byref(item), 0):
        err = ctypes.get_last_error()
        raise OSError(err, ctypes.FormatError(err))
    # 确保缓冲区在调用期间存活；函数返回后 Python 会释放内存。
    del target, comment, name, blob, raw


def forget() -> bool:
    """删除保存的凭据；原本就不存在时也返回 True。"""
    lib = _advapi32()
    if lib.CredDeleteW(TARGET, CRED_TYPE_GENERIC, 0):
        return True
    err = ctypes.get_last_error()
    if err == ERROR_NOT_FOUND:
        return True
    raise OSError(err, ctypes.FormatError(err))


class _UserInfo24(ctypes.Structure):
    _fields_ = [
        ('internet_identity', wintypes.BOOL),
        ('flags', wintypes.DWORD),
        ('internet_provider_name', wintypes.LPWSTR),
        ('internet_principal_name', wintypes.LPWSTR),
        ('user_sid', ctypes.c_void_p),
    ]


def sign_in_name() -> str:
    """返回 RDP 子会话可接受的当前账户登录名。

    微软账户必须使用 ``MicrosoftAccount\\<邮箱>``；本地账户使用 ``计算机名\\用户名``。
    """
    user = os.environ.get('USERNAME', '')
    try:
        netapi = ctypes.WinDLL('netapi32', use_last_error=True)
        netapi.NetUserGetInfo.argtypes = [wintypes.LPCWSTR, wintypes.LPCWSTR, wintypes.DWORD,
                                          ctypes.POINTER(ctypes.c_void_p)]
        netapi.NetUserGetInfo.restype = wintypes.DWORD
        netapi.NetApiBufferFree.argtypes = [ctypes.c_void_p]
        netapi.NetApiBufferFree.restype = wintypes.DWORD
        buf = ctypes.c_void_p()
        if user and netapi.NetUserGetInfo(None, user, 24, ctypes.byref(buf)) == 0 and buf.value:
            try:
                info = ctypes.cast(buf, ctypes.POINTER(_UserInfo24)).contents
                if info.internet_identity and info.internet_provider_name and info.internet_principal_name:
                    return f'{info.internet_provider_name}\\{info.internet_principal_name}'
            finally:
                netapi.NetApiBufferFree(buf)
    except Exception:
        pass
    return f"{os.environ.get('COMPUTERNAME', '.')}\\{user}"
