"""《绝区零》DX12 Mod 列表。"""

import ctypes
from ctypes import wintypes
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import tkinter as tk
from tkinter import filedialog, messagebox, simpledialog, ttk

import manager


class ShellExecuteInfo(ctypes.Structure):
    _fields_ = [
        ("cbSize", wintypes.DWORD), ("fMask", wintypes.ULONG), ("hwnd", wintypes.HWND),
        ("lpVerb", wintypes.LPCWSTR), ("lpFile", wintypes.LPCWSTR), ("lpParameters", wintypes.LPCWSTR),
        ("lpDirectory", wintypes.LPCWSTR), ("nShow", ctypes.c_int), ("hInstApp", wintypes.HINSTANCE),
        ("lpIDList", ctypes.c_void_p), ("lpClass", wintypes.LPCWSTR), ("hkeyClass", wintypes.HKEY),
        ("dwHotKey", wintypes.DWORD), ("hIcon", wintypes.HANDLE), ("hProcess", wintypes.HANDLE),
    ]


def launch_worker(window, args):
    launch = ctypes.WinDLL("shell32", use_last_error=True).ShellExecuteExW
    launch.argtypes = [ctypes.POINTER(ShellExecuteInfo)]
    launch.restype = wintypes.BOOL
    info = ShellExecuteInfo()
    info.cbSize = ctypes.sizeof(info)
    info.fMask = 0x40  # SEE_MASK_NOCLOSEPROCESS
    info.hwnd = window
    info.lpVerb = "runas"
    info.lpFile = sys.executable
    info.lpParameters = subprocess.list2cmdline(args)
    info.lpDirectory = str(manager.HERE)
    if not launch(ctypes.byref(info)) or not info.hProcess:
        if ctypes.get_last_error() == 1223:
            raise OSError("已取消 Windows 管理员授权。")
        raise OSError("未能启动管理员操作。")
    return info.hProcess


def worker_exit_code(process):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    wait = kernel.WaitForSingleObject
    wait.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    wait.restype = wintypes.DWORD
    state = wait(process, 0)
    if state == 258:  # WAIT_TIMEOUT
        return None
    code = wintypes.DWORD()
    get_code = kernel.GetExitCodeProcess
    get_code.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
    get_code.restype = wintypes.BOOL
    close = kernel.CloseHandle
    close.argtypes = [wintypes.HANDLE]
    close.restype = wintypes.BOOL
    try:
        if state != 0 or not get_code(process, ctypes.byref(code)):
            raise OSError("无法读取管理员操作进程的状态。")
        return code.value
    finally:
        close(process)


class Window:
    def __init__(self, root):
        self.root = root
        self.job = None
        self.mods = {}
        root.title("《绝区零》DX12 Mod 管理器")
        root.geometry("670x435")
        root.minsize(510, 350)
        frame = ttk.Frame(root, padding=18)
        frame.pack(fill="both", expand=True)
        frame.columnconfigure(0, weight=1)
        frame.rowconfigure(3, weight=1)

        self.game = tk.StringVar(value=str(manager.DEFAULT_GAME))
        ttk.Label(frame, text="游戏目录").grid(row=0, column=0, sticky="w")
        entry = ttk.Entry(frame, textvariable=self.game)
        entry.grid(row=1, column=0, sticky="ew", padx=(0, 8))
        entry.bind("<Return>", lambda _: self.refresh())
        self.browse_button = ttk.Button(frame, text="浏览…", command=self.browse_game)
        self.browse_button.grid(row=1, column=1)

        actions = ttk.Frame(frame)
        actions.grid(row=2, column=0, columnspan=2, sticky="ew", pady=(15, 8))
        self.install_button = ttk.Button(actions, text="安装 DX12 ZIP…", command=self.browse_package)
        self.install_button.pack(side="left")
        self.character_button = ttk.Button(actions, text="设置角色…", command=self.edit_character, state="disabled")
        self.character_button.pack(side="left", padx=8)
        self.refresh_button = ttk.Button(actions, text="刷新", command=self.refresh)
        self.refresh_button.pack(side="right")

        listing = ttk.Frame(frame)
        listing.grid(row=3, column=0, columnspan=2, sticky="nsew")
        listing.columnconfigure(0, weight=1)
        listing.rowconfigure(0, weight=1)
        self.list = ttk.Treeview(listing, columns=("enabled", "status"), show=("tree", "headings"), selectmode="browse")
        for column, title, width, stretch in (("#0", "角色 / Mod", 360, True), ("enabled", "启用", 58, False),
                                               ("status", "状态", 100, False)):
            self.list.heading(column, text=title)
            self.list.column(column, width=width, minwidth=140 if stretch else width, stretch=stretch,
                             anchor="w" if column == "#0" else "center")
        self.list.tag_configure("character", background="#edf2f8", foreground="#233850")
        self.list.grid(row=0, column=0, sticky="nsew")
        scrollbar = ttk.Scrollbar(listing, orient="vertical", command=self.list.yview)
        scrollbar.grid(row=0, column=1, sticky="ns")
        self.list.configure(yscrollcommand=scrollbar.set)
        self.list.bind("<ButtonRelease-1>", self.clicked_checkbox)
        self.list.bind("<space>", self.pressed_space)
        self.list.bind("<<TreeviewSelect>>", self.update_selection)

        self.status = tk.StringVar()
        ttk.Label(frame, textvariable=self.status, wraplength=560).grid(
            row=4, column=0, columnspan=2, sticky="w", pady=(10, 0))
        self.refresh()

    def browse_game(self):
        path = filedialog.askdirectory(title="选择包含 ZenlessZoneZero.exe 的目录", parent=self.root)
        if path:
            self.game.set(path)
            self.refresh()

    def browse_package(self):
        path = filedialog.askopenfilename(title="选择 DX12 Mod 安装包", initialdir=manager.HERE.parent,
                                          filetypes=[("ZIP 压缩包", "*.zip")], parent=self.root)
        if path:
            self.act("--install", path)

    def clicked_checkbox(self, event):
        if self.list.identify_region(event.x, event.y) == "cell" and self.list.identify_column(event.x) == "#1":
            item = self.list.identify_row(event.y)
            if item in self.mods:
                self.act("--toggle", item)

    def pressed_space(self, _event):
        selection = self.list.selection()
        if selection and selection[0] in self.mods:
            self.act("--toggle", selection[0])
        return "break"

    def update_selection(self, _event=None):
        selection = self.list.selection()
        state = "normal" if not self.job and selection and selection[0] in self.mods else "disabled"
        self.character_button.configure(state=state)

    def edit_character(self):
        selection = self.list.selection()
        if not selection or selection[0] not in self.mods or self.job:
            return
        mod = self.mods[selection[0]]
        initial = mod.character if mod.character != manager.UNCATEGORIZED else ""
        name = simpledialog.askstring("设置角色", "输入角色名称。清空可恢复自动分类。",
                                      initialvalue=initial, parent=self.root)
        if name is None:
            return
        try:
            game = manager.validate_game(Path(self.game.get().strip()))
            manager.set_character(game, mod, name)
            self.refresh()
        except (OSError, ValueError) as error:
            messagebox.showerror("无法设置角色", str(error), parent=self.root)

    def refresh(self):
        if self.job:
            return
        selection = self.list.selection()
        opened = {self.list.item(item, "text"): self.list.item(item, "open") for item in self.list.get_children()}
        self.mods = {}
        for item in self.list.get_children():
            self.list.delete(item)
        try:
            game = manager.validate_game(Path(self.game.get().strip()))
            mods = manager.list_mods(game)
            groups = {}
            for mod in mods:
                self.mods[mod.id] = mod
                if mod.character not in groups:
                    groups[mod.character] = self.list.insert("", "end", text=mod.character,
                                                             open=opened.get(mod.character, True), tags=("character",))
                self.list.insert(groups[mod.character], "end", iid=mod.id, text=mod.name,
                                 values=("☑" if mod.enabled else "☐", "已启用" if mod.enabled else "已禁用"))
            if selection and selection[0] in self.mods:
                self.list.selection_set(selection[0])
            self.status.set("点击 Mod 行的启用列切换。游戏运行时会尝试热重载。" if mods else "列表为空。点击「安装 DX12 ZIP…」导入。")
        except (OSError, ValueError, KeyError) as error:
            self.status.set(str(error))
        self.update_selection()

    def act(self, action, target):
        if self.job:
            return
        try:
            game = manager.validate_game(Path(self.game.get().strip()))
            pending = tempfile.TemporaryDirectory(prefix="dx12-mod-manager-")
            result = Path(pending.name) / "result.json"
            result.touch()
            args = ["-B", str(manager.HERE / "manager.py"), "--game", str(game),
                    "--result", str(result), action, target]
            try:
                process = launch_worker(self.root.winfo_id(), args)
            except OSError:
                pending.cleanup()
                raise
            self.job = pending
            for button in (self.install_button, self.refresh_button, self.browse_button):
                button.configure(state="disabled")
            self.update_selection()
            self.status.set("正在应用…")
            self.root.after(200, self.poll, result, process)
        except (OSError, ValueError, subprocess.SubprocessError) as error:
            messagebox.showerror("操作失败", str(error), parent=self.root)

    def poll(self, result, process):
        try:
            code = worker_exit_code(process)
            if code is None:
                self.root.after(200, self.poll, result, process)
                return
            if code:
                raise RuntimeError(f"管理员操作进程异常退出，错误码 {code}。请刷新列表核对当前状态。")
            outcome = json.loads(result.read_text(encoding="utf-8"))
        except ValueError:
            outcome = {"success": False, "message": "操作进程已退出，但回执内容无效。请刷新列表核对当前状态。"}
        except (OSError, RuntimeError) as error:
            outcome = {"success": False, "message": str(error)}
        self.job.cleanup()
        self.job = None
        for button in (self.install_button, self.refresh_button, self.browse_button):
            button.configure(state="normal")
        self.refresh()
        self.status.set(outcome["message"])
        if not outcome["success"]:
            messagebox.showerror("操作失败", outcome["message"], parent=self.root)


if __name__ == "__main__":
    root = tk.Tk()
    Window(root)
    root.mainloop()
