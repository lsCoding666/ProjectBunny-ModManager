"""请求当前 Project Bunny DX12 实例执行 F10 对应的重载动作。"""

import ctypes
from ctypes import wintypes
import json
from pathlib import Path
import time


def reload_game(pid, executable):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    pointer = ctypes.c_void_p
    number = ctypes.POINTER(wintypes.DWORD)
    handle_type = wintypes.HANDLE
    dword = wintypes.DWORD
    boolean = wintypes.BOOL

    def api(name, result, *args):
        function = getattr(kernel, name)
        function.restype = result
        function.argtypes = args
        return function

    open_pipe = api("CreateFileW", handle_type, wintypes.LPCWSTR, dword, dword, pointer, dword, dword, handle_type)
    server_pid = api("GetNamedPipeServerProcessId", boolean, handle_type, number)
    set_mode = api("SetNamedPipeHandleState", boolean, handle_type, number, pointer, pointer)
    write = api("WriteFile", boolean, handle_type, pointer, dword, number, pointer)
    peek = api("PeekNamedPipe", boolean, handle_type, pointer, dword, pointer, number, pointer)
    read = api("ReadFile", boolean, handle_type, pointer, dword, number, pointer)
    close = api("CloseHandle", boolean, handle_type)

    deadline = time.monotonic() + 1
    while True:
        pipe = open_pipe(r"\\.\pipe\ProjectBunny-DX12-" + str(pid), 0xC0000000, 0, None, 3, 0, None)
        if pipe != pointer(-1).value:
            break
        if ctypes.get_last_error() != 231 or time.monotonic() >= deadline:
            raise OSError("当前游戏的 Project Bunny 热重载接口不可用。")
        time.sleep(0.025)

    try:
        count = dword()
        if not server_pid(pipe, ctypes.byref(count)) or count.value != pid:
            raise OSError("无法验证热重载接口对应的游戏进程。")
        message_mode = dword(2)
        if not set_mode(pipe, ctypes.byref(message_mode), None, None):
            raise OSError("无法连接 Project Bunny 热重载接口。")

        def request(data, timeout):
            if not write(pipe, ctypes.create_string_buffer(data), len(data), ctypes.byref(count), None) or count.value != len(data):
                raise OSError("向 Project Bunny 发送请求失败。")
            deadline = time.monotonic() + timeout
            while True:
                if not peek(pipe, None, 0, None, ctypes.byref(count), None):
                    raise OSError("游戏在返回热重载状态前断开了连接。")
                if count.value:
                    break
                if time.monotonic() >= deadline:
                    raise TimeoutError("游戏未在规定时间内返回热重载状态。")
                time.sleep(0.02)
            buffer = ctypes.create_string_buffer(65536)
            if not read(pipe, buffer, len(buffer), ctypes.byref(count), None):
                raise OSError("读取 Project Bunny 重载状态失败。")
            status = json.loads(buffer.raw[:count.value])
            if not isinstance(status, dict) or "error" in status:
                raise OSError("Project Bunny 拒绝了热重载请求。")
            return status

        previous = request(b"STATUS", 3)
        image = previous.get("exe")
        if not image or Path(image).resolve() != executable.resolve():
            raise OSError("正在运行的是另一个游戏目录。")
        if previous.get("reload_busy"):
            raise OSError("游戏正在处理另一项重载。")
        status = request(b"KEY\treload_config\ttap\t0\t0", 30)
        if status.get("reload_busy") or status.get("reload_result") != "ok":
            raise OSError("Project Bunny 没有确认此次重载成功。")
        return status
    finally:
        close(pipe)
