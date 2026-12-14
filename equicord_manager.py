#!/usr/bin/env python3
"""
Equicord Manager
A simple, user-friendly GUI to download, build, inject, uninject, and manage Equicord user plugins.
Automatically installs portable Node.js & pnpm if missing.
"""

import ctypes
import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
import zipfile
from tkinter import filedialog, messagebox

import customtkinter as ctk

# ==========================================
# Configuration
# ==========================================
APP_TITLE = "Equicord Manager"
GITHUB_REPO = "Equicord/Equicord"
GITHUB_MAIN_ZIP = f"https://github.com/{GITHUB_REPO}/archive/refs/heads/main.zip"
GITHUB_MAIN_COMMIT_API = f"https://api.github.com/repos/{GITHUB_REPO}/commits/main"
GITHUB_REMOTE_PKG_JSON = f"https://raw.githubusercontent.com/{GITHUB_REPO}/main/package.json"
EQUILOTL_RELEASES_API = "https://api.github.com/repos/Equicord/Equilotl/releases?per_page=10"
NODEJS_INDEX_URL = "https://nodejs.org/dist/index.json"
MIN_NODE_MAJOR = 22

DEFAULT_EQUICORD_DIR = pathlib.Path("C:/ProgramData/Equicord")
LOCALAPPDATA_DIR = pathlib.Path(os.environ.get("LOCALAPPDATA", pathlib.Path.home()))
APPDATA_DIR = pathlib.Path(os.environ.get("APPDATA", pathlib.Path.home()))
FALLBACK_EQUICORD_DIR = LOCALAPPDATA_DIR / "Equicord"
PORTABLE_NODE_DIR = LOCALAPPDATA_DIR / "EquicordManager" / "nodejs"
CONFIG_PATH = APPDATA_DIR / "EquicordManager" / "config.json"

CREATE_NO_WINDOW = 0x08000000 if os.name == "nt" else 0
ANSI_ESCAPE_RE = re.compile(r"\x1b\[[0-9;?]*[ -/]*[@-~]")
GITHUB_URL_RE = re.compile(
    r"^(?:https?://)?(?:www\.)?github\.com/([^/\s]+)/([^/\s#?]+?)(?:\.git)?(?:/tree/([^/\s#?]+))?/?$",
    re.IGNORECASE,
)

# Discord-inspired dark palette
COLOR_BG = "#1E1F22"
COLOR_CARD = "#2B2D31"
COLOR_CARD_ALT = "#313338"
COLOR_BORDER = "#383A40"
COLOR_BLURPLE = "#5865F2"
COLOR_BLURPLE_HOVER = "#4752C4"
COLOR_GREEN = "#23A55A"
COLOR_GREEN_HOVER = "#1A7F44"
COLOR_RED = "#DA373C"
COLOR_RED_HOVER = "#A1282C"
COLOR_AMBER = "#F0B232"
COLOR_DARK_TEXT = "#1E1F22"
COLOR_MUTED = "#949BA4"
COLOR_TEXT = "#F2F3F5"
COLOR_BTN_SECONDARY = "#3F4147"
COLOR_BTN_SECONDARY_HOVER = "#4E5058"

STARTER_PLUGIN_TEMPLATE = """import definePlugin from "@utils/types";

export default definePlugin({
    name: "{name}",
    description: "Custom user plugin",
    authors: [],
    start() {
        console.log("[{name}] started");
    },
    stop() {
        console.log("[{name}] stopped");
    },
});
"""


# ==========================================
# Config & System Helpers
# ==========================================
def get_resource_path(filename: str) -> pathlib.Path:
    """Resolve bundled resource path for both script mode and PyInstaller onefile mode."""
    base = pathlib.Path(getattr(sys, "_MEIPASS", pathlib.Path(__file__).resolve().parent))
    return base / filename


def load_config() -> dict:
    try:
        if CONFIG_PATH.is_file():
            return json.loads(CONFIG_PATH.read_text(encoding="utf-8"))
    except Exception:
        pass
    return {}


def save_config(data: dict) -> None:
    try:
        CONFIG_PATH.parent.mkdir(parents=True, exist_ok=True)
        CONFIG_PATH.write_text(json.dumps(data, indent=2), encoding="utf-8")
    except Exception:
        pass


def detect_equicord_dir() -> pathlib.Path:
    """Find saved or existing Equicord installation, or return the default path."""
    cfg = load_config()
    saved = cfg.get("eq_dir")
    if saved:
        saved_path = pathlib.Path(saved)
        if saved_path.exists() or saved_path.parent.exists():
            return saved_path

    candidates = [
        DEFAULT_EQUICORD_DIR,
        FALLBACK_EQUICORD_DIR,
        pathlib.Path.home() / "Desktop" / "Equicord",
    ]
    for path in candidates:
        try:
            if (path / "package.json").is_file():
                return path
        except OSError:
            continue
    return DEFAULT_EQUICORD_DIR


def is_equicord_present(eq_dir: pathlib.Path) -> bool:
    return (eq_dir / "package.json").is_file()


def get_equicord_version(eq_dir: pathlib.Path) -> str | None:
    pkg = eq_dir / "package.json"
    if not pkg.is_file():
        return None
    try:
        data = json.loads(pkg.read_text(encoding="utf-8", errors="ignore"))
        return data.get("version")
    except Exception:
        return None


def parse_version_tuple(ver: str | None) -> tuple[int, ...]:
    if not ver:
        return (0,)
    nums = re.findall(r"\d+", ver)
    return tuple(int(n) for n in nums) if nums else (0,)


def get_node_major_version(node_exe: str) -> int:
    try:
        res = subprocess.run(
            [node_exe, "-v"],
            capture_output=True,
            text=True,
            timeout=5,
            creationflags=CREATE_NO_WINDOW,
        )
        if res.returncode == 0:
            m = re.search(r"v?(\d+)", res.stdout.strip())
            if m:
                return int(m.group(1))
    except Exception:
        pass
    return 0


def find_node() -> str | None:
    """Locate a Node.js executable (preferring >= MIN_NODE_MAJOR)."""
    candidates: list[str] = []
    portable = PORTABLE_NODE_DIR / "node.exe"
    if portable.is_file():
        candidates.append(str(portable))

    which_node = shutil.which("node")
    if which_node and which_node not in candidates:
        candidates.append(which_node)

    for p in (
        pathlib.Path("C:/Program Files/nodejs/node.exe"),
        LOCALAPPDATA_DIR / "Programs" / "nodejs" / "node.exe",
    ):
        if p.is_file() and str(p) not in candidates:
            candidates.append(str(p))

    best_fallback = None
    for cand in candidates:
        major = get_node_major_version(cand)
        if major >= MIN_NODE_MAJOR:
            return cand
        if major > 0 and best_fallback is None:
            best_fallback = cand
    return best_fallback


def find_npm(node_exe: str | None = None) -> str | None:
    """Locate npm executable next to node_exe or on system PATH."""
    if node_exe:
        sibling = pathlib.Path(node_exe).parent / ("npm.cmd" if os.name == "nt" else "npm")
        if sibling.is_file():
            return str(sibling)

    found = shutil.which("npm")
    if found:
        return found

    for p in (
        PORTABLE_NODE_DIR / "npm.cmd",
        pathlib.Path("C:/Program Files/nodejs/npm.cmd"),
    ):
        if p.is_file():
            return str(p)
    return None


def find_pnpm() -> str | None:
    """Locate pnpm executable in portable node dir, PATH, or common Windows paths."""
    portable_candidates = [
        PORTABLE_NODE_DIR / "pnpm.cmd",
        PORTABLE_NODE_DIR / "pnpm.exe",
    ]
    for cand in portable_candidates:
        if cand.is_file():
            return str(cand)

    found = shutil.which("pnpm")
    if found:
        return found

    candidates = [
        APPDATA_DIR / "npm" / "pnpm.cmd",
        LOCALAPPDATA_DIR / "pnpm" / "pnpm.cmd",
        LOCALAPPDATA_DIR / "pnpm" / "pnpm.exe",
        pathlib.Path("C:/Program Files/nodejs/pnpm.cmd"),
    ]
    for cand in candidates:
        if cand.is_file():
            return str(cand)
    return None


def find_discord_launcher(branch: str = "auto") -> tuple[str | None, list[str], str]:
    """
    Find how to launch Discord for the given branch ('auto', 'stable', 'ptb', 'canary').
    Returns (exe_path, args, process_name).
    """
    branch_map = {
        "stable": ("Discord", "Discord.exe"),
        "ptb": ("DiscordPTB", "DiscordPTB.exe"),
        "canary": ("DiscordCanary", "DiscordCanary.exe"),
    }

    branches_to_check = (
        ["stable", "ptb", "canary"]
        if branch.lower() == "auto"
        else [branch.lower()]
    )

    for br in branches_to_check:
        folder_name, exe_name = branch_map.get(br, ("Discord", "Discord.exe"))
        discord_root = LOCALAPPDATA_DIR / folder_name

        update_exe = discord_root / "Update.exe"
        if update_exe.is_file():
            return str(update_exe), [str(update_exe), "--processStart", exe_name], exe_name

        if discord_root.is_dir():
            app_dirs = sorted(
                [p for p in discord_root.iterdir() if p.is_dir() and p.name.startswith("app-")],
                key=lambda p: p.name,
                reverse=True,
            )
            for app_dir in app_dirs:
                exe = app_dir / exe_name
                if exe.is_file():
                    return str(exe), [str(exe)], exe_name

    _, default_exe = branch_map.get(branch.lower(), ("Discord", "Discord.exe"))
    return None, [], default_exe


def open_in_explorer(path: pathlib.Path) -> None:
    """Open a folder in the OS file manager."""
    path.mkdir(parents=True, exist_ok=True)
    if os.name == "nt":
        os.startfile(str(path))
    elif sys.platform == "darwin":
        subprocess.Popen(["open", str(path)])
    else:
        subprocess.Popen(["xdg-open", str(path)])


def ensure_writable_dir(target_dir: pathlib.Path) -> pathlib.Path:
    """Ensure target_dir can be created and written to; raise PermissionError if not."""
    target_dir.mkdir(parents=True, exist_ok=True)
    test_file = target_dir / ".equicord_write_test"
    test_file.write_text("ok", encoding="utf-8")
    test_file.unlink(missing_ok=True)
    return target_dir


def truncate_path_display(path: pathlib.Path, max_len: int = 58) -> str:
    text = str(path)
    if len(text) <= max_len:
        return text
    return "..." + text[-(max_len - 3):]


def strip_ansi(text: str) -> str:
    return ANSI_ESCAPE_RE.sub("", text)


def apply_windows_dark_titlebar(window) -> None:
    """Enable immersive dark title bar on Windows 10/11."""
    if os.name != "nt":
        return
    try:
        window.update_idletasks()
        hwnd = ctypes.windll.user32.GetParent(window.winfo_id())
        if not hwnd:
            hwnd = window.winfo_id()
        value = ctypes.c_int(1)
        for attr in (20, 19):
            ctypes.windll.dwmapi.DwmSetWindowAttribute(
                hwnd, attr, ctypes.byref(value), ctypes.sizeof(value)
            )
    except Exception:
        pass


def sanitize_plugin_name(raw: str) -> str:
    cleaned = re.sub(r'[\\/:*?"<>|\s]+', "-", raw.strip()).strip(".-")
    return cleaned or "customPlugin"


# ==========================================
# Add Plugin from Zip / GitHub Dialog
# ==========================================
class AddPluginSourceDialog(ctk.CTkToplevel):
    """Simple modal dialog to import a user plugin from a .zip file or GitHub URL."""

    def __init__(self, parent):
        super().__init__(parent)
        self.title("Import Plugin from Zip or GitHub")
        self.geometry("460x240")
        self.resizable(False, False)
        self.configure(fg_color=COLOR_BG)
        self.transient(parent)
        self.grab_set()

        self.result: tuple[str, str] | None = None  # ("zip", path) or ("github", url)

        # Center over parent
        self.update_idletasks()
        px = parent.winfo_rootx() + (parent.winfo_width() - 460) // 2
        py = parent.winfo_rooty() + (parent.winfo_height() - 240) // 2
        self.geometry(f"460x240+{max(0, px)}+{max(0, py)}")
        self.after(30, lambda: apply_windows_dark_titlebar(self))

        card = ctk.CTkFrame(self, fg_color=COLOR_CARD, border_width=1, border_color=COLOR_BORDER, corner_radius=12)
        card.pack(fill="both", expand=True, padx=14, pady=14)
        card.grid_columnconfigure(0, weight=1)

        ctk.CTkLabel(
            card,
            text="Import from a .zip file",
            font=ctk.CTkFont(size=13, weight="bold"),
            text_color=COLOR_TEXT,
            anchor="w",
        ).grid(row=0, column=0, sticky="w", padx=14, pady=(12, 6))

        ctk.CTkButton(
            card,
            text="Browse .zip File...",
            height=34,
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._choose_zip,
        ).grid(row=1, column=0, sticky="ew", padx=14, pady=(0, 10))

        ctk.CTkLabel(
            card,
            text="— or paste a GitHub repository URL —",
            font=ctk.CTkFont(size=11),
            text_color=COLOR_MUTED,
        ).grid(row=2, column=0, pady=(0, 8))

        url_row = ctk.CTkFrame(card, fg_color="transparent")
        url_row.grid(row=3, column=0, sticky="ew", padx=14, pady=(0, 14))
        url_row.grid_columnconfigure(0, weight=1)

        self.url_entry = ctk.CTkEntry(
            url_row,
            placeholder_text="https://github.com/user/plugin-repo",
            height=34,
            fg_color=COLOR_BG,
            border_color=COLOR_BORDER,
            text_color=COLOR_TEXT,
        )
        self.url_entry.grid(row=0, column=0, sticky="ew", padx=(0, 8))
        self.url_entry.bind("<Return>", lambda _: self._submit_url())

        ctk.CTkButton(
            url_row,
            text="Import",
            width=84,
            height=34,
            fg_color=COLOR_BLURPLE,
            hover_color=COLOR_BLURPLE_HOVER,
            command=self._submit_url,
        ).grid(row=0, column=1)

        self.url_entry.focus_set()

    def _choose_zip(self):
        path = filedialog.askopenfilename(
            parent=self,
            title="Select Plugin .zip File",
            filetypes=[("Zip Archives", "*.zip"), ("All Files", "*.*")],
        )
        if path:
            self.result = ("zip", path)
            self.destroy()

    def _submit_url(self):
        url = self.url_entry.get().strip()
        if not url:
            return
        if not GITHUB_URL_RE.match(url):
            messagebox.showerror(
                "Invalid GitHub URL",
                "Please enter a valid GitHub repository URL, e.g.:\nhttps://github.com/user/my-plugin",
                parent=self,
            )
            return
        self.result = ("github", url)
        self.destroy()


# ==========================================
# Main Application UI
# ==========================================
class EquicordManagerApp(ctk.CTk):
    def __init__(self):
        super().__init__()

        ctk.set_appearance_mode("dark")
        ctk.set_default_color_theme("blue")

        self.title(APP_TITLE)
        self.minsize(720, 590)
        self.configure(fg_color=COLOR_BG)
        self._center_window(790, 680)
        self._apply_icon()

        cfg = load_config()
        self.eq_dir = detect_equicord_dir()
        self.saved_branch = cfg.get("branch", "auto")
        if self.saved_branch not in ("auto", "stable", "ptb", "canary"):
            self.saved_branch = "auto"

        self.is_busy = False
        self.cancel_requested = False
        self.active_process: subprocess.Popen | None = None
        self.action_buttons: list[ctk.CTkButton] = []
        self.plugin_row_buttons: list[ctk.CTkButton] = []
        self._all_plugins: list[tuple[str, pathlib.Path, bool]] = []
        self._last_progress_update = 0.0
        self.remote_version: str | None = None

        self._build_ui()
        self._refresh_state()
        self.after(50, lambda: apply_windows_dark_titlebar(self))
        self.after(300, self._start_update_check)
        self.protocol("WM_DELETE_WINDOW", self._on_close)

    def _apply_icon(self):
        try:
            icon_path = get_resource_path("equicord_icon.ico")
            if icon_path.is_file():
                self.iconbitmap(str(icon_path))
        except Exception:
            pass

    def _center_window(self, width: int, height: int):
        screen_w = self.winfo_screenwidth()
        screen_h = self.winfo_screenheight()
        x = max(0, (screen_w - width) // 2)
        y = max(0, (screen_h - height) // 2 - 20)
        self.geometry(f"{width}x{height}+{x}+{y}")

    def _save_preferences(self):
        save_config({
            "eq_dir": str(self.eq_dir),
            "branch": self.branch_var.get(),
        })

    # --------------------------------------
    # UI Layout
    # --------------------------------------
    def _build_ui(self):
        self.grid_columnconfigure(0, weight=1)
        self.grid_rowconfigure(2, weight=1)  # User plugins card expands

        # 1. Header + Folder Card
        header = ctk.CTkFrame(
            self,
            fg_color=COLOR_CARD,
            border_width=1,
            border_color=COLOR_BORDER,
            corner_radius=12,
        )
        header.grid(row=0, column=0, sticky="ew", padx=16, pady=(14, 7))
        header.grid_columnconfigure(0, weight=1)

        top_row = ctk.CTkFrame(header, fg_color="transparent")
        top_row.grid(row=0, column=0, sticky="ew", padx=16, pady=(12, 4))
        top_row.grid_columnconfigure(0, weight=1)

        title_wrap = ctk.CTkFrame(top_row, fg_color="transparent")
        title_wrap.grid(row=0, column=0, sticky="w")

        ctk.CTkLabel(
            title_wrap,
            text="Equicord Manager",
            font=ctk.CTkFont(size=21, weight="bold"),
            text_color=COLOR_TEXT,
            anchor="w",
        ).grid(row=0, column=0, sticky="w")

        self.version_label = ctk.CTkLabel(
            title_wrap,
            text="",
            font=ctk.CTkFont(size=12),
            text_color=COLOR_MUTED,
            anchor="w",
        )
        self.version_label.grid(row=0, column=1, sticky="w", padx=(10, 0), pady=(3, 0))

        self.status_badge = ctk.CTkLabel(
            top_row,
            text="Checking...",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=COLOR_TEXT,
            fg_color=COLOR_BTN_SECONDARY,
            corner_radius=8,
            padx=12,
            pady=4,
        )
        self.status_badge.grid(row=0, column=1, sticky="e")

        folder_row = ctk.CTkFrame(header, fg_color="transparent")
        folder_row.grid(row=1, column=0, sticky="ew", padx=16, pady=(2, 12))
        folder_row.grid_columnconfigure(1, weight=1)

        ctk.CTkLabel(
            folder_row,
            text="Folder:",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=COLOR_MUTED,
        ).grid(row=0, column=0, padx=(0, 8))

        self.folder_label = ctk.CTkLabel(
            folder_row,
            text=truncate_path_display(self.eq_dir),
            font=ctk.CTkFont(size=12),
            text_color=COLOR_TEXT,
            anchor="w",
        )
        self.folder_label.grid(row=0, column=1, sticky="ew")

        self.btn_change_dir = ctk.CTkButton(
            folder_row,
            text="Change",
            width=76,
            height=28,
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._choose_folder,
        )
        self.btn_change_dir.grid(row=0, column=2, padx=(8, 6))
        self.action_buttons.append(self.btn_change_dir)

        self.btn_open_dir = ctk.CTkButton(
            folder_row,
            text="Open",
            width=66,
            height=28,
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._open_equicord_folder,
        )
        self.btn_open_dir.grid(row=0, column=3)

        # 2. Quick Actions Card
        actions_card = ctk.CTkFrame(
            self,
            fg_color=COLOR_CARD,
            border_width=1,
            border_color=COLOR_BORDER,
            corner_radius=12,
        )
        actions_card.grid(row=1, column=0, sticky="ew", padx=16, pady=7)
        actions_card.grid_columnconfigure((0, 1, 2, 3), weight=1, uniform="actions")

        # Primary action row
        self.btn_build_apply = ctk.CTkButton(
            actions_card,
            text="Build & Apply to Discord",
            height=44,
            font=ctk.CTkFont(size=15, weight="bold"),
            fg_color=COLOR_BLURPLE,
            hover_color=COLOR_BLURPLE_HOVER,
            corner_radius=10,
            command=self._on_build_and_apply,
        )
        self.btn_build_apply.grid(row=0, column=0, columnspan=3, sticky="ew", padx=(16, 8), pady=(14, 8))
        self.action_buttons.append(self.btn_build_apply)

        # Discord branch picker
        branch_frame = ctk.CTkFrame(actions_card, fg_color=COLOR_CARD_ALT, corner_radius=10, height=44)
        branch_frame.grid(row=0, column=3, sticky="ew", padx=(4, 16), pady=(14, 8))
        branch_frame.grid_columnconfigure(1, weight=1)
        branch_frame.grid_propagate(False)

        ctk.CTkLabel(
            branch_frame,
            text="Discord:",
            font=ctk.CTkFont(size=12, weight="bold"),
            text_color=COLOR_MUTED,
        ).grid(row=0, column=0, padx=(10, 6), pady=8)

        self.branch_var = ctk.StringVar(value=self.saved_branch)
        self.branch_menu = ctk.CTkOptionMenu(
            branch_frame,
            values=["auto", "stable", "ptb", "canary"],
            variable=self.branch_var,
            height=28,
            fg_color=COLOR_BTN_SECONDARY,
            button_color=COLOR_BTN_SECONDARY_HOVER,
            button_hover_color=COLOR_BLURPLE,
            command=lambda _: self._save_preferences(),
        )
        self.branch_menu.grid(row=0, column=1, sticky="ew", padx=(0, 8), pady=8)

        # Secondary buttons row (4 tidy buttons)
        self.btn_download = ctk.CTkButton(
            actions_card,
            text="Download Release",
            height=34,
            font=ctk.CTkFont(size=13, weight="bold"),
            fg_color=COLOR_GREEN,
            hover_color=COLOR_GREEN_HOVER,
            command=self._on_download_release,
        )
        self.btn_download.grid(row=1, column=0, sticky="ew", padx=(16, 5), pady=(0, 14))
        self.action_buttons.append(self.btn_download)

        self.btn_build_only = ctk.CTkButton(
            actions_card,
            text="Build Only",
            height=34,
            font=ctk.CTkFont(size=13),
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._on_build_only,
        )
        self.btn_build_only.grid(row=1, column=1, sticky="ew", padx=5, pady=(0, 14))
        self.action_buttons.append(self.btn_build_only)

        self.btn_uninject = ctk.CTkButton(
            actions_card,
            text="Uninject",
            height=34,
            font=ctk.CTkFont(size=13),
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_RED,
            command=self._on_uninject,
        )
        self.btn_uninject.grid(row=1, column=2, sticky="ew", padx=5, pady=(0, 14))
        self.action_buttons.append(self.btn_uninject)

        self.btn_restart_discord = ctk.CTkButton(
            actions_card,
            text="Restart Discord",
            height=34,
            font=ctk.CTkFont(size=13),
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._on_restart_discord,
        )
        self.btn_restart_discord.grid(row=1, column=3, sticky="ew", padx=(5, 16), pady=(0, 14))
        self.action_buttons.append(self.btn_restart_discord)

        # 3. User Plugins Card
        plugins_card = ctk.CTkFrame(
            self,
            fg_color=COLOR_CARD,
            border_width=1,
            border_color=COLOR_BORDER,
            corner_radius=12,
        )
        plugins_card.grid(row=2, column=0, sticky="nsew", padx=16, pady=7)
        plugins_card.grid_columnconfigure(0, weight=1)
        plugins_card.grid_rowconfigure(2, weight=1)

        plugins_hdr = ctk.CTkFrame(plugins_card, fg_color="transparent")
        plugins_hdr.grid(row=0, column=0, sticky="ew", padx=16, pady=(12, 6))
        plugins_hdr.grid_columnconfigure(0, weight=1)

        self.plugins_title = ctk.CTkLabel(
            plugins_hdr,
            text="User Plugins (0)",
            font=ctk.CTkFont(size=15, weight="bold"),
            text_color=COLOR_TEXT,
            anchor="w",
        )
        self.plugins_title.grid(row=0, column=0, sticky="w")

        self.btn_add_folder = ctk.CTkButton(
            plugins_hdr,
            text="+ Folder",
            width=82,
            height=30,
            fg_color=COLOR_BLURPLE,
            hover_color=COLOR_BLURPLE_HOVER,
            command=self._on_add_plugin_folder,
        )
        self.btn_add_folder.grid(row=0, column=1, padx=(6, 5))
        self.action_buttons.append(self.btn_add_folder)

        self.btn_add_zip_gh = ctk.CTkButton(
            plugins_hdr,
            text="+ Zip / GitHub",
            width=106,
            height=30,
            fg_color=COLOR_BLURPLE,
            hover_color=COLOR_BLURPLE_HOVER,
            command=self._on_add_plugin_zip_or_github,
        )
        self.btn_add_zip_gh.grid(row=0, column=2, padx=(0, 5))
        self.action_buttons.append(self.btn_add_zip_gh)

        self.btn_new_plugin = ctk.CTkButton(
            plugins_hdr,
            text="+ New",
            width=68,
            height=30,
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._on_new_plugin,
        )
        self.btn_new_plugin.grid(row=0, column=3, padx=(0, 5))
        self.action_buttons.append(self.btn_new_plugin)

        self.btn_open_plugins = ctk.CTkButton(
            plugins_hdr,
            text="Open",
            width=62,
            height=30,
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._open_plugins_folder,
        )
        self.btn_open_plugins.grid(row=0, column=4, padx=(0, 5))

        self.btn_refresh = ctk.CTkButton(
            plugins_hdr,
            text="Refresh",
            width=68,
            height=30,
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._refresh_state,
        )
        self.btn_refresh.grid(row=0, column=5)

        # Compact plugin search filter (avoid textvariable so CTkEntry displays placeholder_text)
        self.search_entry = ctk.CTkEntry(
            plugins_card,
            placeholder_text="Filter user plugins...",
            placeholder_text_color=COLOR_MUTED,
            height=30,
            fg_color=COLOR_BG,
            border_color=COLOR_BORDER,
            text_color=COLOR_TEXT,
        )
        self.search_entry.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))
        self.search_entry.bind("<KeyRelease>", lambda _: self._render_plugins_list())

        self.plugins_scroll = ctk.CTkScrollableFrame(
            plugins_card,
            fg_color=COLOR_BG,
            corner_radius=8,
        )
        self.plugins_scroll.grid(row=2, column=0, sticky="nsew", padx=16, pady=(0, 14))
        self.plugins_scroll.grid_columnconfigure(0, weight=1)

        # 4. Activity Log & Progress Card
        log_card = ctk.CTkFrame(
            self,
            fg_color=COLOR_CARD,
            border_width=1,
            border_color=COLOR_BORDER,
            corner_radius=12,
        )
        log_card.grid(row=3, column=0, sticky="ew", padx=16, pady=(7, 14))
        log_card.grid_columnconfigure(0, weight=1)

        progress_row = ctk.CTkFrame(log_card, fg_color="transparent")
        progress_row.grid(row=0, column=0, sticky="ew", padx=16, pady=(10, 6))
        progress_row.grid_columnconfigure(0, weight=1)

        self.status_label = ctk.CTkLabel(
            progress_row,
            text="Ready.",
            font=ctk.CTkFont(size=12),
            text_color=COLOR_MUTED,
            anchor="w",
        )
        self.status_label.grid(row=0, column=0, sticky="w")

        self.btn_cancel = ctk.CTkButton(
            progress_row,
            text="Cancel",
            width=68,
            height=24,
            font=ctk.CTkFont(size=11, weight="bold"),
            fg_color=COLOR_RED,
            hover_color=COLOR_RED_HOVER,
            command=self._on_cancel_task,
        )

        ctk.CTkButton(
            progress_row,
            text="Copy Log",
            width=72,
            height=24,
            font=ctk.CTkFont(size=11),
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._copy_log,
        ).grid(row=0, column=2, sticky="e", padx=(6, 6))

        ctk.CTkButton(
            progress_row,
            text="Clear",
            width=58,
            height=24,
            font=ctk.CTkFont(size=11),
            fg_color=COLOR_BTN_SECONDARY,
            hover_color=COLOR_BTN_SECONDARY_HOVER,
            command=self._clear_log,
        ).grid(row=0, column=3, sticky="e")

        self.progress_bar = ctk.CTkProgressBar(
            log_card,
            height=8,
            fg_color=COLOR_BG,
            progress_color=COLOR_BG,
        )
        self.progress_bar.grid(row=1, column=0, sticky="ew", padx=16, pady=(0, 8))
        self.progress_bar.set(0)

        self.log_box = ctk.CTkTextbox(
            log_card,
            height=120,
            fg_color=COLOR_BG,
            text_color=COLOR_TEXT,
            font=ctk.CTkFont(family="Consolas", size=11),
            corner_radius=8,
            state="disabled",
            wrap="word",
        )
        self.log_box.grid(row=2, column=0, sticky="ew", padx=16, pady=(0, 12))

    # --------------------------------------
    # Background Update Check
    # --------------------------------------
    def _start_update_check(self):
        def check():
            try:
                req = urllib.request.Request(
                    GITHUB_REMOTE_PKG_JSON,
                    headers={"User-Agent": "EquicordManager/1.0"},
                )
                with urllib.request.urlopen(req, timeout=8) as resp:
                    data = json.loads(resp.read().decode("utf-8"))
                    remote_ver = data.get("version")
                    if remote_ver:
                        self.remote_version = remote_ver
                        self.after(0, self._refresh_state)
            except Exception:
                pass

        threading.Thread(target=check, daemon=True).start()

    # --------------------------------------
    # UI State & Logging (Thread-Safe)
    # --------------------------------------
    def _log(self, message: str):
        clean_msg = strip_ansi(message).rstrip("\r\n")
        if not clean_msg:
            return

        def append():
            self.log_box.configure(state="normal")
            self.log_box.insert("end", clean_msg + "\n")
            self.log_box.see("end")
            self.log_box.configure(state="disabled")

        self.after(0, append)

    def _copy_log(self):
        text = self.log_box.get("1.0", "end").strip()
        if not text:
            return
        self.clipboard_clear()
        self.clipboard_append(text)
        self._set_status("Log copied to clipboard.")

    def _clear_log(self):
        self.log_box.configure(state="normal")
        self.log_box.delete("1.0", "end")
        self.log_box.configure(state="disabled")

    def _set_status(self, text: str, color: str = COLOR_MUTED):
        self.after(0, lambda: self.status_label.configure(text=text, text_color=color))

    def _set_progress(self, value: float | None, color: str = COLOR_BLURPLE):
        """Set determinate progress (0..1) or None for indeterminate spinner."""
        def update():
            if value is None:
                self.progress_bar.configure(progress_color=color, mode="indeterminate")
                self.progress_bar.start()
            else:
                self.progress_bar.stop()
                clamped = max(0.0, min(1.0, value))
                bar_color = COLOR_BG if clamped <= 0.0 else color
                self.progress_bar.configure(progress_color=bar_color, mode="determinate")
                self.progress_bar.set(clamped)

        self.after(0, update)

    def _apply_busy_ui(self, busy: bool, badge_text: str | None = None):
        """Must be called on the main UI thread."""
        self.is_busy = busy
        state = "disabled" if busy else "normal"
        for btn in self.action_buttons:
            btn.configure(state=state)
        for btn in self.plugin_row_buttons:
            if btn.winfo_exists():
                btn.configure(state=state)
        self.branch_menu.configure(state=state)

        if busy:
            self.status_badge.configure(
                text=badge_text or "Working...",
                fg_color=COLOR_BLURPLE,
                text_color=COLOR_TEXT,
            )
            self.btn_cancel.grid(row=0, column=1, sticky="e", padx=(6, 0))
        else:
            self.btn_cancel.grid_forget()
            self._refresh_state()

    def _refresh_state(self):
        self.folder_label.configure(text=truncate_path_display(self.eq_dir))
        present = is_equicord_present(self.eq_dir)
        has_dist = (self.eq_dir / "dist" / "desktop").is_dir() or (self.eq_dir / "dist").is_dir()
        local_ver = get_equicord_version(self.eq_dir) if present else None

        has_update = (
            bool(local_ver)
            and bool(self.remote_version)
            and parse_version_tuple(self.remote_version) > parse_version_tuple(local_ver)
        )

        if local_ver and has_update:
            self.version_label.configure(
                text=f"v{local_ver}  •  v{self.remote_version} available",
                text_color=COLOR_AMBER,
            )
        elif local_ver:
            self.version_label.configure(text=f"v{local_ver}", text_color=COLOR_MUTED)
        elif self.remote_version:
            self.version_label.configure(text=f"Latest: v{self.remote_version}", text_color=COLOR_MUTED)
        else:
            self.version_label.configure(text="", text_color=COLOR_MUTED)

        if not self.is_busy:
            if present and has_update:
                self.status_badge.configure(
                    text="Update Available",
                    fg_color=COLOR_AMBER,
                    text_color=COLOR_DARK_TEXT,
                )
                self.btn_download.configure(text=f"Update (v{self.remote_version})")
            elif present and has_dist:
                self.status_badge.configure(
                    text="Ready (Built)",
                    fg_color=COLOR_GREEN,
                    text_color=COLOR_TEXT,
                )
                self.btn_download.configure(text="Update from GitHub")
            elif present:
                self.status_badge.configure(
                    text="Downloaded (Not Built)",
                    fg_color=COLOR_BLURPLE,
                    text_color=COLOR_TEXT,
                )
                self.btn_download.configure(text="Update from GitHub")
            else:
                self.status_badge.configure(
                    text="Not Downloaded",
                    fg_color=COLOR_AMBER,
                    text_color=COLOR_DARK_TEXT,
                )
                self.btn_download.configure(text="Download Release")

        self._load_plugins_data()
        self._render_plugins_list()

    def _load_plugins_data(self):
        userplugins_dir = self.eq_dir / "src" / "userplugins"
        plugins: list[tuple[str, pathlib.Path, bool]] = []
        if userplugins_dir.is_dir():
            try:
                for item in sorted(userplugins_dir.iterdir(), key=lambda p: p.name.lower()):
                    if item.is_dir():
                        has_entry = (item / "index.ts").is_file() or (item / "index.tsx").is_file()
                        plugins.append((item.name, item, has_entry))
            except OSError as exc:
                self._log(f"Could not read userplugins folder: {exc}")
        self._all_plugins = plugins
        self.plugins_title.configure(text=f"User Plugins ({len(plugins)})")

    def _render_plugins_list(self):
        for widget in self.plugins_scroll.winfo_children():
            widget.destroy()
        self.plugin_row_buttons.clear()

        query = self.search_entry.get().strip().lower()
        plugins = [
            p for p in self._all_plugins
            if not query or query in p[0].lower()
        ]

        if not plugins:
            if self._all_plugins and query:
                msg = f"No plugins matching '{query}'."
            elif is_equicord_present(self.eq_dir):
                msg = "No user plugins yet. Click '+ Folder', '+ Zip / GitHub', or '+ New' to add one."
            else:
                msg = (
                    "Equicord isn't downloaded yet.\n"
                    "Click 'Build & Apply to Discord' or 'Download Release' to set it up automatically."
                )
            ctk.CTkLabel(
                self.plugins_scroll,
                text=msg,
                font=ctk.CTkFont(size=12),
                text_color=COLOR_MUTED,
                justify="center",
            ).grid(row=0, column=0, padx=16, pady=28, sticky="ew")
            return

        btn_state = "disabled" if self.is_busy else "normal"
        for idx, (name, path, has_entry) in enumerate(plugins):
            row = ctk.CTkFrame(
                self.plugins_scroll,
                fg_color=COLOR_CARD_ALT,
                border_width=1,
                border_color=COLOR_BORDER,
                corner_radius=8,
            )
            row.grid(row=idx, column=0, sticky="ew", padx=4, pady=3)
            row.grid_columnconfigure(0, weight=1)

            ctk.CTkLabel(
                row,
                text=name,
                font=ctk.CTkFont(size=13, weight="bold"),
                text_color=COLOR_TEXT,
                anchor="w",
            ).grid(row=0, column=0, sticky="w", padx=12, pady=8)

            badge_text = "Ready" if has_entry else "Missing index.ts"
            badge_bg = COLOR_GREEN if has_entry else COLOR_AMBER
            badge_fg = COLOR_TEXT if has_entry else COLOR_DARK_TEXT
            ctk.CTkLabel(
                row,
                text=badge_text,
                font=ctk.CTkFont(size=11, weight="bold"),
                text_color=badge_fg,
                fg_color=badge_bg,
                corner_radius=6,
                padx=8,
                pady=2,
            ).grid(row=0, column=1, padx=(0, 8), pady=8)

            open_btn = ctk.CTkButton(
                row,
                text="Open",
                width=58,
                height=26,
                font=ctk.CTkFont(size=12),
                fg_color=COLOR_BTN_SECONDARY,
                hover_color=COLOR_BTN_SECONDARY_HOVER,
                command=lambda p=path: self._open_single_plugin(p),
            )
            open_btn.grid(row=0, column=2, padx=(0, 6), pady=8)

            rm_btn = ctk.CTkButton(
                row,
                text="Remove",
                width=70,
                height=26,
                font=ctk.CTkFont(size=12),
                fg_color=COLOR_RED,
                hover_color=COLOR_RED_HOVER,
                state=btn_state,
                command=lambda n=name, p=path: self._remove_plugin(n, p),
            )
            rm_btn.grid(row=0, column=3, padx=(0, 10), pady=8)
            self.plugin_row_buttons.append(rm_btn)

    # --------------------------------------
    # Folder & Plugin Actions
    # --------------------------------------
    def _choose_folder(self):
        selected = filedialog.askdirectory(
            title="Select Equicord Folder",
            initialdir=str(self.eq_dir.parent if self.eq_dir.parent.exists() else pathlib.Path.home()),
        )
        if selected:
            self.eq_dir = pathlib.Path(selected)
            self._save_preferences()
            self._log(f"Switched Equicord folder to: {self.eq_dir}")
            self._refresh_state()

    def _open_equicord_folder(self):
        try:
            open_in_explorer(self.eq_dir)
        except Exception as exc:
            messagebox.showerror("Error", f"Could not open folder:\n{exc}")

    def _open_plugins_folder(self):
        try:
            open_in_explorer(self.eq_dir / "src" / "userplugins")
        except Exception as exc:
            messagebox.showerror("Error", f"Could not open plugins folder:\n{exc}")

    def _open_single_plugin(self, path: pathlib.Path):
        try:
            open_in_explorer(path)
        except Exception as exc:
            messagebox.showerror("Error", f"Could not open plugin folder:\n{exc}")

    def _on_add_plugin_folder(self):
        src_folder = filedialog.askdirectory(title="Select User Plugin Folder to Add")
        if not src_folder:
            return

        src_path = pathlib.Path(src_folder).resolve()
        dest_root = (self.eq_dir / "src" / "userplugins").resolve()
        dest_path = (dest_root / src_path.name).resolve()

        if src_path == dest_path:
            messagebox.showinfo("Already Added", f"'{src_path.name}' is already in userplugins.")
            return

        if dest_path.exists():
            if not messagebox.askyesno(
                "Replace Plugin?",
                f"Plugin '{src_path.name}' already exists.\nDo you want to replace it?",
            ):
                return
            try:
                shutil.rmtree(dest_path)
            except Exception as exc:
                messagebox.showerror("Error", f"Could not replace existing plugin:\n{exc}")
                return

        try:
            dest_root.mkdir(parents=True, exist_ok=True)
            shutil.copytree(src_path, dest_path)
            self._log(f"Added user plugin: {src_path.name}")
            self._refresh_state()
        except Exception as exc:
            messagebox.showerror("Error", f"Failed to copy plugin folder:\n{exc}")

    def _extract_plugin_zip(self, zip_path: pathlib.Path, fallback_name: str) -> str:
        """
        Extract a plugin .zip archive into src/userplugins/<name>.
        Handles zips with a single root folder or files directly at root.
        Returns the installed plugin folder name.
        """
        tmp_dir = pathlib.Path(tempfile.mkdtemp(prefix="eq_plugin_"))
        try:
            tmp_resolved = tmp_dir.resolve()
            with zipfile.ZipFile(zip_path, "r") as zf:
                for member in zf.namelist():
                    dest = (tmp_dir / member).resolve()
                    if not str(dest).startswith(str(tmp_resolved)):
                        continue
                    if member.endswith("/"):
                        dest.mkdir(parents=True, exist_ok=True)
                    else:
                        dest.parent.mkdir(parents=True, exist_ok=True)
                        with zf.open(member, "r") as sf, open(dest, "wb") as df:
                            shutil.copyfileobj(sf, df)

            top_items = [p for p in tmp_dir.iterdir() if p.name != "__MACOSX"]
            if len(top_items) == 1 and top_items[0].is_dir():
                source_dir = top_items[0]
                # GitHub zipballs look like owner-repo-sha -> use clean fallback_name
                if re.search(r"-[0-9a-f]{7,40}$", source_dir.name) or source_dir.name.endswith(("-main", "-master")):
                    plugin_name = sanitize_plugin_name(fallback_name)
                else:
                    plugin_name = sanitize_plugin_name(source_dir.name)
            else:
                source_dir = tmp_dir
                plugin_name = sanitize_plugin_name(fallback_name)

            dest_root = self.eq_dir / "src" / "userplugins"
            dest_root.mkdir(parents=True, exist_ok=True)
            dest_path = dest_root / plugin_name
            if dest_path.exists():
                shutil.rmtree(dest_path)
            shutil.copytree(source_dir, dest_path)
            return plugin_name
        finally:
            shutil.rmtree(tmp_dir, ignore_errors=True)

    def _on_add_plugin_zip_or_github(self):
        dlg = AddPluginSourceDialog(self)
        self.wait_window(dlg)
        if not dlg.result:
            return

        kind, value = dlg.result

        if kind == "zip":
            zip_path = pathlib.Path(value)
            try:
                name = self._extract_plugin_zip(zip_path, zip_path.stem)
                self._log(f"Imported plugin '{name}' from {zip_path.name}")
                self._refresh_state()
            except Exception as exc:
                messagebox.showerror("Import Failed", f"Could not import .zip plugin:\n{exc}")
            return

        # GitHub URL download in background
        m = GITHUB_URL_RE.match(value)
        if not m:
            return
        owner, repo, branch = m.group(1), m.group(2), m.group(3)

        def task() -> bool:
            self._set_status(f"Downloading plugin '{repo}' from GitHub...")
            self._set_progress(None, COLOR_BLURPLE)
            headers = {"User-Agent": "EquicordManager/1.0"}
            urls = (
                [f"https://github.com/{owner}/{repo}/archive/refs/heads/{branch}.zip"]
                if branch
                else [
                    f"https://api.github.com/repos/{owner}/{repo}/zipball",
                    f"https://github.com/{owner}/{repo}/archive/refs/heads/main.zip",
                    f"https://github.com/{owner}/{repo}/archive/refs/heads/master.zip",
                ]
            )
            tmp_zip = pathlib.Path(tempfile.gettempdir()) / f"eq_gh_plugin_{int(time.time())}.zip"
            downloaded = False
            last_err = ""
            try:
                for url in urls:
                    if self.cancel_requested:
                        return False
                    try:
                        self._log(f"Fetching {url}...")
                        req = urllib.request.Request(url, headers=headers)
                        with urllib.request.urlopen(req, timeout=45) as resp, open(tmp_zip, "wb") as f:
                            shutil.copyfileobj(resp, f)
                        downloaded = True
                        break
                    except Exception as exc:
                        last_err = str(exc)

                if not downloaded:
                    self._log(f"Failed to download plugin from GitHub: {last_err}")
                    self._set_status("Plugin download failed.", COLOR_RED)
                    return False

                name = self._extract_plugin_zip(tmp_zip, repo)
                self._log(f"Imported GitHub plugin '{name}' into src/userplugins/{name}")
                self._set_status(f"Imported plugin '{name}'!", COLOR_GREEN)
                return True
            finally:
                tmp_zip.unlink(missing_ok=True)

        self._run_in_background(task, "Importing Plugin...")

    def _on_new_plugin(self):
        dialog = ctk.CTkInputDialog(
            text="Enter a name for the new plugin (e.g. myPlugin):",
            title="New User Plugin",
        )
        raw_name = dialog.get_input()
        if not raw_name:
            return

        name = raw_name.strip()
        if not name or name in (".", "..") or any(ch in name for ch in r'\/:*?"<>|'):
            messagebox.showerror("Invalid Name", "Please enter a valid folder name.")
            return

        plugin_dir = self.eq_dir / "src" / "userplugins" / name
        if plugin_dir.exists():
            messagebox.showwarning("Already Exists", f"Plugin '{name}' already exists.")
            return

        try:
            plugin_dir.mkdir(parents=True, exist_ok=True)
            (plugin_dir / "index.ts").write_text(
                STARTER_PLUGIN_TEMPLATE.format(name=name),
                encoding="utf-8",
            )
            self._log(f"Created starter plugin '{name}' at {plugin_dir}")
            self._refresh_state()
            open_in_explorer(plugin_dir)
        except Exception as exc:
            messagebox.showerror("Error", f"Could not create plugin:\n{exc}")

    def _remove_plugin(self, name: str, path: pathlib.Path):
        if self.is_busy:
            return
        if not messagebox.askyesno("Remove Plugin", f"Delete user plugin '{name}'?"):
            return
        try:
            shutil.rmtree(path)
            self._log(f"Removed user plugin: {name}")
            self._refresh_state()
        except Exception as exc:
            messagebox.showerror("Error", f"Could not remove plugin:\n{exc}")

    # --------------------------------------
    # Background Task Runner & Cancellation
    # --------------------------------------
    def _terminate_active_process(self):
        proc = self.active_process
        if proc and proc.poll() is None:
            try:
                if os.name == "nt":
                    subprocess.run(
                        ["taskkill", "/f", "/t", "/pid", str(proc.pid)],
                        capture_output=True,
                        creationflags=CREATE_NO_WINDOW,
                    )
                else:
                    proc.terminate()
            except Exception:
                pass

    def _on_cancel_task(self):
        if not self.is_busy:
            return
        self.cancel_requested = True
        self._log("Cancelling current operation...")
        self._set_status("Cancelling...", COLOR_AMBER)
        self._terminate_active_process()

    def _on_close(self):
        if self.is_busy:
            if not messagebox.askyesno(
                "Operation Running",
                "A task is currently running. Stop it and close Equicord Manager?",
            ):
                return
            self.cancel_requested = True
            self._terminate_active_process()
        self.destroy()

    def _run_in_background(self, task_fn, badge_text: str, on_done=None):
        """
        Run task_fn() in a worker thread.
        task_fn should return True on success, False on failure/cancel.
        on_done(success) runs on the main UI thread AFTER busy state is cleared.
        """
        if self.is_busy:
            return
        self.cancel_requested = False
        self._apply_busy_ui(True, badge_text)

        def worker():
            success = False
            error_msg = None
            try:
                success = bool(task_fn())
            except Exception as exc:
                error_msg = str(exc)
                self._log(f"ERROR: {exc}")
                self._set_status("Error occurred.", COLOR_RED)
            finally:
                self.active_process = None

                def finish_on_ui():
                    if self.cancel_requested:
                        self._set_progress(0.0, COLOR_AMBER)
                        self._set_status("Operation cancelled.", COLOR_AMBER)
                    elif success:
                        self._set_progress(1.0, COLOR_GREEN)
                    else:
                        self._set_progress(0.0, COLOR_RED)

                    self._apply_busy_ui(False)

                    if error_msg and not self.cancel_requested:
                        messagebox.showerror("Error", error_msg)
                    elif on_done and not self.cancel_requested:
                        on_done(success)

                self.after(0, finish_on_ui)

        threading.Thread(target=worker, daemon=True).start()

    def _build_subprocess_env(self, extra_env: dict[str, str] | None = None) -> dict[str, str]:
        """Build a non-interactive environment for node/pnpm/Equilotl subprocesses."""
        env = os.environ.copy()
        # Prepend portable Node.js directory if installed
        if PORTABLE_NODE_DIR.is_dir():
            env["PATH"] = str(PORTABLE_NODE_DIR) + os.pathsep + env.get("PATH", "")

        env["NO_COLOR"] = "1"
        env["FORCE_COLOR"] = "0"
        env["npm_config_verify_deps_before_run"] = "install"
        env["pnpm_config_verify_deps_before_run"] = "install"
        env["npm_config_manage_package_manager_versions"] = "false"
        env["pnpm_config_manage_package_manager_versions"] = "false"

        if not (self.eq_dir / ".git").exists() and not env.get("EQUICORD_HASH"):
            hash_file = self.eq_dir / ".equicord_hash"
            if hash_file.is_file():
                saved_hash = hash_file.read_text(encoding="utf-8", errors="ignore").strip()
                env["EQUICORD_HASH"] = saved_hash or "release"
            else:
                env["EQUICORD_HASH"] = "release"

        if extra_env:
            env.update(extra_env)
        return env

    def _run_subprocess(
        self,
        cmd: list[str],
        cwd: pathlib.Path,
        step_name: str,
        extra_env: dict[str, str] | None = None,
    ) -> tuple[bool, str]:
        if self.cancel_requested:
            return False, "cancelled"

        self._set_status(step_name)
        self._set_progress(None, COLOR_BLURPLE)
        self._log(f"> {' '.join(cmd)}")

        try:
            proc = subprocess.Popen(
                cmd,
                cwd=str(cwd),
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                text=True,
                encoding="utf-8",
                errors="replace",
                env=self._build_subprocess_env(extra_env),
                creationflags=CREATE_NO_WINDOW,
            )
            self.active_process = proc
        except Exception as exc:
            self._log(f"Failed to start command: {exc}")
            return False, str(exc)

        output_lines: list[str] = []
        assert proc.stdout is not None
        for line in proc.stdout:
            clean = strip_ansi(line).rstrip("\r\n")
            if clean:
                output_lines.append(clean)
                self._log(clean)

        proc.wait()
        self.active_process = None
        combined = "\n".join(output_lines)

        if self.cancel_requested:
            return False, "cancelled"
        if proc.returncode != 0:
            self._log(f"{step_name} failed (exit code {proc.returncode}).")
            return False, combined
        return True, combined

    # --------------------------------------
    # Auto-Install Portable Node.js & pnpm
    # --------------------------------------
    def _download_with_progress(self, url: str, dest_path: pathlib.Path, label: str) -> bool:
        headers = {"User-Agent": "EquicordManager/1.0"}
        req = urllib.request.Request(url, headers=headers)
        with urllib.request.urlopen(req, timeout=120) as resp:
            total_size = int(resp.headers.get("Content-Length") or 0)
            downloaded = 0
            chunk_size = 65536
            if total_size > 0:
                self._set_progress(0.0, COLOR_BLURPLE)
            else:
                self._set_progress(None, COLOR_BLURPLE)

            with open(dest_path, "wb") as f:
                while True:
                    if self.cancel_requested:
                        return False
                    chunk = resp.read(chunk_size)
                    if not chunk:
                        break
                    f.write(chunk)
                    downloaded += len(chunk)
                    now = time.monotonic()
                    if now - self._last_progress_update >= 0.08:
                        self._last_progress_update = now
                        mb = downloaded / (1024 * 1024)
                        if total_size > 0:
                            total_mb = total_size / (1024 * 1024)
                            self._set_progress(downloaded / total_size, COLOR_BLURPLE)
                            self._set_status(f"{label}... {mb:.1f} / {total_mb:.1f} MB")
                        else:
                            self._set_status(f"{label}... {mb:.1f} MB")
        return not self.cancel_requested

    def _install_portable_node(self) -> str | None:
        """Download and extract official portable Node.js LTS (x64) with zero admin prompts."""
        self._set_status("Fetching latest Node.js LTS release...")
        self._set_progress(None, COLOR_BLURPLE)
        self._log("Node.js >= 22 not found. Downloading portable Node.js LTS automatically...")

        try:
            req = urllib.request.Request(NODEJS_INDEX_URL, headers={"User-Agent": "EquicordManager/1.0"})
            with urllib.request.urlopen(req, timeout=15) as resp:
                releases = json.loads(resp.read().decode("utf-8"))
        except Exception as exc:
            self._log(f"Could not fetch Node.js release list: {exc}")
            return None

        chosen_ver = None
        for rel in releases:
            ver = rel.get("version", "")
            files = rel.get("files", [])
            m = re.match(r"v(\d+)\.", ver)
            if not m or int(m.group(1)) < MIN_NODE_MAJOR:
                continue
            if "win-x64-zip" in files and rel.get("lts"):
                chosen_ver = ver
                break

        if not chosen_ver:
            for rel in releases:
                ver = rel.get("version", "")
                m = re.match(r"v(\d+)\.", ver)
                if m and int(m.group(1)) >= MIN_NODE_MAJOR and "win-x64-zip" in rel.get("files", []):
                    chosen_ver = ver
                    break

        if not chosen_ver:
            self._log("Could not find a suitable Node.js Windows x64 zip release.")
            return None

        zip_url = f"https://nodejs.org/dist/{chosen_ver}/node-{chosen_ver}-win-x64.zip"
        tmp_zip = pathlib.Path(tempfile.gettempdir()) / f"node_{chosen_ver}.zip"
        self._log(f"Downloading Node.js {chosen_ver} ({zip_url})...")

        try:
            if not self._download_with_progress(zip_url, tmp_zip, f"Downloading Node.js {chosen_ver}"):
                return None

            self._set_status(f"Extracting Node.js {chosen_ver}...")
            self._set_progress(None, COLOR_BLURPLE)
            if PORTABLE_NODE_DIR.exists():
                shutil.rmtree(PORTABLE_NODE_DIR, ignore_errors=True)
            PORTABLE_NODE_DIR.mkdir(parents=True, exist_ok=True)
            dest_resolved = PORTABLE_NODE_DIR.resolve()

            with zipfile.ZipFile(tmp_zip, "r") as zf:
                members = zf.namelist()
                top_prefix = members[0].split("/")[0] + "/"
                for member in members:
                    if self.cancel_requested:
                        return None
                    if not member.startswith(top_prefix):
                        continue
                    rel_path = member[len(top_prefix):]
                    if not rel_path:
                        continue
                    dest = (PORTABLE_NODE_DIR / rel_path).resolve()
                    if not str(dest).startswith(str(dest_resolved)):
                        continue
                    if member.endswith("/"):
                        dest.mkdir(parents=True, exist_ok=True)
                    else:
                        dest.parent.mkdir(parents=True, exist_ok=True)
                        with zf.open(member, "r") as sf, open(dest, "wb") as df:
                            shutil.copyfileobj(sf, df)

            node_exe = PORTABLE_NODE_DIR / "node.exe"
            if node_exe.is_file():
                self._log(f"Installed portable Node.js {chosen_ver} to {PORTABLE_NODE_DIR}")
                return str(node_exe)
            return None
        finally:
            tmp_zip.unlink(missing_ok=True)

    def _ensure_node_and_pnpm(self) -> str | None:
        """Ensure Node.js >= 22 and pnpm are available, auto-installing them if missing."""
        node_exe = find_node()
        if not node_exe or get_node_major_version(node_exe) < MIN_NODE_MAJOR:
            node_exe = self._install_portable_node()
            if not node_exe:
                return None

        pnpm = find_pnpm()
        if pnpm:
            return pnpm

        npm = find_npm(node_exe)
        if not npm:
            self._log("npm was not found alongside Node.js.")
            return None

        self._log("pnpm not found. Installing pnpm automatically...")
        PORTABLE_NODE_DIR.mkdir(parents=True, exist_ok=True)
        # Install into PORTABLE_NODE_DIR prefix so it never requires admin rights
        ok, _ = self._run_subprocess(
            [npm, "install", "-g", "--prefix", str(PORTABLE_NODE_DIR), "pnpm"],
            PORTABLE_NODE_DIR,
            "Installing pnpm...",
        )
        if not ok:
            return None

        pnpm = find_pnpm()
        if pnpm:
            self._log(f"pnpm installed at: {pnpm}")
        return pnpm

    # --------------------------------------
    # GitHub Release Download & Build Steps
    # --------------------------------------
    def _download_equicord_release(self) -> bool:
        """Download the latest Equicord GitHub release source archive and extract it."""
        self._set_status("Checking latest Equicord release on GitHub...")
        self._set_progress(None, COLOR_BLURPLE)

        try:
            ensure_writable_dir(self.eq_dir)
        except PermissionError:
            self._log(
                f"No write permission for {self.eq_dir}. Switching to {FALLBACK_EQUICORD_DIR}."
            )
            self.eq_dir = FALLBACK_EQUICORD_DIR
            ensure_writable_dir(self.eq_dir)
            self.after(0, self._save_preferences)
            self.after(0, lambda: self.folder_label.configure(text=truncate_path_display(self.eq_dir)))

        headers = {"User-Agent": "EquicordManager/1.0"}
        zip_url = GITHUB_MAIN_ZIP
        release_tag = "main"
        commit_hash = "main"

        try:
            req = urllib.request.Request(GITHUB_MAIN_COMMIT_API, headers=headers)
            with urllib.request.urlopen(req, timeout=15) as resp:
                commit_data = json.loads(resp.read().decode("utf-8"))
                sha = commit_data.get("sha")
                if sha:
                    commit_hash = sha[:10]
                    release_tag = commit_hash
            self._log(f"Downloading latest Equicord source ({release_tag}) from main branch...")
        except Exception as exc:
            self._log(f"Commit lookup skipped ({exc}); downloading latest main branch zip...")

        if self.cancel_requested:
            return False

        tmp_zip = pathlib.Path(tempfile.gettempdir()) / f"equicord_{int(time.time())}.zip"
        try:
            if not self._download_with_progress(zip_url, tmp_zip, f"Downloading Equicord ({release_tag})"):
                return False

            self._set_status("Extracting Equicord files...")
            self._set_progress(None, COLOR_BLURPLE)
            self._log("Download complete. Extracting archive...")

            userplugins_dir = self.eq_dir / "src" / "userplugins"
            backup_dir = None
            if userplugins_dir.is_dir() and any(userplugins_dir.iterdir()):
                backup_dir = pathlib.Path(tempfile.mkdtemp(prefix="eq_userplugins_"))
                shutil.copytree(userplugins_dir, backup_dir / "userplugins")
                self._log("Backed up existing user plugins.")

            eq_root_resolved = self.eq_dir.resolve()
            try:
                # Remove stale source folders so deleted/renamed files from older versions
                # cannot linger and break builds (keeps node_modules and dist/Installer intact).
                for stale_dir_name in ("src", "packages", "scripts", "browser"):
                    stale_dir = self.eq_dir / stale_dir_name
                    if stale_dir.is_dir():
                        shutil.rmtree(stale_dir, ignore_errors=True)

                with zipfile.ZipFile(tmp_zip, "r") as zf:
                    members = zf.namelist()
                    if not members:
                        raise RuntimeError("Downloaded archive is empty.")
                    top_prefix = members[0].split("/")[0] + "/"
                    extracted_hash = commit_hash

                    for member in members:
                        if self.cancel_requested:
                            return False
                        if not member.startswith(top_prefix):
                            continue
                        rel_path = member[len(top_prefix):]
                        if not rel_path:
                            continue
                        dest = (self.eq_dir / rel_path).resolve()
                        if not str(dest).startswith(str(eq_root_resolved)):
                            continue
                        if member.endswith("/"):
                            dest.mkdir(parents=True, exist_ok=True)
                        else:
                            dest.parent.mkdir(parents=True, exist_ok=True)
                            with zf.open(member, "r") as src_f, open(dest, "wb") as dst_f:
                                shutil.copyfileobj(src_f, dst_f)

                (self.eq_dir / ".equicord_hash").write_text(extracted_hash[:12], encoding="utf-8")
                (self.eq_dir / "src" / "userplugins").mkdir(parents=True, exist_ok=True)
            finally:
                if backup_dir and (backup_dir / "userplugins").is_dir():
                    shutil.copytree(
                        backup_dir / "userplugins",
                        self.eq_dir / "src" / "userplugins",
                        dirs_exist_ok=True,
                    )
                    shutil.rmtree(backup_dir, ignore_errors=True)
                    self._log("Restored user plugins.")

            self._log(f"Equicord ({release_tag}) extracted to {self.eq_dir}")
            return True
        finally:
            tmp_zip.unlink(missing_ok=True)

    def _ensure_equicord_ready_to_build(self, force_download: bool = False) -> str | None:
        pnpm = self._ensure_node_and_pnpm()
        if not pnpm:
            self._log("Could not set up Node.js / pnpm automatically.")
            return None

        if force_download or not is_equicord_present(self.eq_dir):
            if not force_download:
                self._log("Equicord source not found locally — downloading from GitHub release...")
            if not self._download_equicord_release():
                return None

        if force_download or not (self.eq_dir / "node_modules").is_dir():
            ok, _ = self._run_subprocess(
                [pnpm, "install", "--frozen-lockfile"],
                self.eq_dir,
                "Installing dependencies...",
            )
            if not ok and not self.cancel_requested:
                self._log("Retrying with standard 'pnpm install'...")
                ok, _ = self._run_subprocess(
                    [pnpm, "install"],
                    self.eq_dir,
                    "Installing dependencies...",
                )
            if not ok:
                return None

        return pnpm

    def _run_build(self, pnpm: str) -> bool:
        ok, output = self._run_subprocess([pnpm, "build"], self.eq_dir, "Building Equicord...")
        if not ok and not self.cancel_requested and (
            "ERR_PNPM_VERIFY_DEPS_BEFORE_RUN" in output
            or "workspace structure has changed" in output.lower()
            or "Cannot find module" in output
        ):
            self._log("Dependencies need to be synced. Running 'pnpm install' and retrying build...")
            install_ok, _ = self._run_subprocess(
                [pnpm, "install"],
                self.eq_dir,
                "Syncing dependencies...",
            )
            if not install_ok:
                return False
            ok, _ = self._run_subprocess([pnpm, "build"], self.eq_dir, "Building Equicord...")
        return ok

    def _ensure_equilotl_cli(self) -> pathlib.Path | None:
        installer_dir = self.eq_dir / "dist" / "Installer"
        try:
            installer_dir.mkdir(parents=True, exist_ok=True)
        except PermissionError:
            installer_dir = FALLBACK_EQUICORD_DIR / "dist" / "Installer"
            installer_dir.mkdir(parents=True, exist_ok=True)

        cli_path = installer_dir / "EquilotlCli.exe"
        if cli_path.is_file() and cli_path.stat().st_size > 100_000:
            self._log(f"Using installer: {cli_path}")
            return cli_path

        self._set_status("Downloading Equilotl installer from GitHub...")
        self._set_progress(None, COLOR_BLURPLE)
        headers = {"User-Agent": "EquicordManager/1.0"}

        try:
            req = urllib.request.Request(EQUILOTL_RELEASES_API, headers=headers)
            with urllib.request.urlopen(req, timeout=15) as resp:
                releases = json.loads(resp.read().decode("utf-8"))
        except Exception as exc:
            self._log(f"Could not fetch Equilotl releases: {exc}")
            return None

        download_url = None
        tag_used = None
        for rel in releases:
            for asset in rel.get("assets", []):
                if asset.get("name") == "EquilotlCli.exe":
                    download_url = asset.get("browser_download_url")
                    tag_used = rel.get("tag_name")
                    break
            if download_url:
                break

        if not download_url:
            self._log("Could not find EquilotlCli.exe in recent GitHub releases.")
            return None

        self._log(f"Downloading EquilotlCli.exe ({tag_used})...")
        try:
            req = urllib.request.Request(download_url, headers=headers)
            with urllib.request.urlopen(req, timeout=60) as resp, open(cli_path, "wb") as f:
                shutil.copyfileobj(resp, f)
            self._log(f"Saved EquilotlCli.exe to {cli_path}")
            return cli_path
        except Exception as exc:
            self._log(f"Failed to download EquilotlCli.exe: {exc}")
            cli_path.unlink(missing_ok=True)
            return None

    def _inject_equicord(self, branch: str) -> tuple[bool, str]:
        cli_path = self._ensure_equilotl_cli()
        if not cli_path:
            return False, ""

        inject_env = {
            "EQUICORD_USER_DATA_DIR": str(self.eq_dir),
            "EQUICORD_DIRECTORY": str(self.eq_dir / "dist" / "desktop"),
            "EQUICORD_DEV_INSTALL": "1",
        }
        cmd = [str(cli_path), "-install", "-branch", branch]
        return self._run_subprocess(
            cmd,
            self.eq_dir,
            f"Applying to Discord ({branch})...",
            extra_env=inject_env,
        )

    def _uninject_equicord(self, branch: str) -> tuple[bool, str]:
        cli_path = self._ensure_equilotl_cli()
        if not cli_path:
            return False, ""

        cmd = [str(cli_path), "-uninstall", "-branch", branch]
        return self._run_subprocess(
            cmd,
            self.eq_dir if self.eq_dir.is_dir() else pathlib.Path.home(),
            f"Uninjecting from Discord ({branch})...",
        )

    def _close_discord_sync(self, branch: str) -> None:
        """Close running Discord process(es) before modifying Equicord files."""
        if os.name != "nt":
            return
        proc_map = {
            "stable": ["Discord.exe"],
            "ptb": ["DiscordPTB.exe"],
            "canary": ["DiscordCanary.exe"],
            "auto": ["Discord.exe", "DiscordPTB.exe", "DiscordCanary.exe"],
        }
        targets = proc_map.get(branch.lower(), ["Discord.exe"])
        closed_any = False
        for proc_name in targets:
            res = subprocess.run(
                ["taskkill", "/f", "/im", proc_name],
                capture_output=True,
                creationflags=CREATE_NO_WINDOW,
            )
            if res.returncode == 0:
                self._log(f"Closed {proc_name}.")
                closed_any = True
        if closed_any:
            time.sleep(1.0)

    def _is_discord_running(self, proc_name: str) -> bool:
        if os.name != "nt":
            return False
        try:
            res = subprocess.run(
                ["tasklist", "/FI", f"IMAGENAME eq {proc_name}"],
                capture_output=True,
                text=True,
                creationflags=CREATE_NO_WINDOW,
            )
            return proc_name.lower() in (res.stdout or "").lower()
        except Exception:
            return False

    def _start_discord_sync(self, branch: str) -> tuple[bool, str]:
        """Launch Discord detached for the selected branch."""
        launcher, args, proc_name = find_discord_launcher(branch)
        if launcher:
            self._log(f"Starting {proc_name}...")
            flags = CREATE_NO_WINDOW
            if os.name == "nt":
                flags |= subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP
            subprocess.Popen(
                args,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                close_fds=True,
                creationflags=flags,
            )
            return True, proc_name
        self._log(f"Could not find {proc_name} automatically. Please open Discord manually.")
        return False, proc_name

    def _restart_discord_sync(self, branch: str) -> tuple[bool, str]:
        """Close and relaunch Discord synchronously on the worker thread."""
        self._set_status("Restarting Discord...")
        self._set_progress(None, COLOR_BLURPLE)
        self._close_discord_sync(branch)
        return self._start_discord_sync(branch)

    # --------------------------------------
    # Button Callbacks
    # --------------------------------------
    def _on_download_release(self):
        branch = self.branch_var.get()

        def task() -> bool:
            self._set_status("Closing Discord...")
            self._close_discord_sync(branch)
            pnpm = self._ensure_equicord_ready_to_build(force_download=True)
            if pnpm:
                self._set_status("Equicord downloaded and ready to build!", COLOR_GREEN)
                self._log("Setup complete.")
                return True
            self._set_status("Download / setup failed.", COLOR_RED)
            return False

        self._run_in_background(task, "Downloading...")

    def _on_build_only(self):
        branch = self.branch_var.get()

        def task() -> bool:
            self._set_status("Closing Discord...")
            self._close_discord_sync(branch)
            pnpm = self._ensure_equicord_ready_to_build(force_download=False)
            if not pnpm:
                self._set_status("Setup failed.", COLOR_RED)
                return False

            if self._run_build(pnpm):
                self._set_status("Build completed successfully!", COLOR_GREEN)
                self._log("Build finished.")
                return True
            self._set_status("Build failed. Check the log below.", COLOR_RED)
            return False

        def on_done(ok: bool):
            if not ok:
                messagebox.showerror("Build Failed", "Equicord build failed. Check the log for details.")

        self._run_in_background(task, "Building...", on_done=on_done)

    def _on_build_and_apply(self):
        branch = self.branch_var.get()
        fail_stage = {"stage": ""}

        def task() -> bool:
            self._set_status("Closing Discord...")
            self._close_discord_sync(branch)
            pnpm = self._ensure_equicord_ready_to_build(force_download=False)
            if not pnpm:
                fail_stage["stage"] = "setup"
                self._set_status("Setup failed.", COLOR_RED)
                return False

            if not self._run_build(pnpm):
                fail_stage["stage"] = "build"
                self._set_status("Build failed. Check the log below.", COLOR_RED)
                return False

            inject_ok, inject_out = self._inject_equicord(branch)
            if not inject_ok:
                fail_stage["stage"] = "inject"
                self._set_status("Injection failed. Check the log below.", COLOR_RED)
                return False

            # Always ensure Discord is running after applying
            _, _, expected_proc = find_discord_launcher(branch)
            if "Relaunched Discord" in inject_out:
                time.sleep(1.0)
            if not self._is_discord_running(expected_proc):
                started, _ = self._start_discord_sync(branch)
                if started:
                    self._set_status("Equicord applied and Discord started!", COLOR_GREEN)
                else:
                    self._set_status("Equicord applied! Open Discord manually.", COLOR_AMBER)
            else:
                self._set_status("Equicord applied and Discord started!", COLOR_GREEN)

            self._log("All done! Equicord applied and Discord started.")
            return True

        def on_done(ok: bool):
            if ok:
                return
            if fail_stage["stage"] == "build":
                messagebox.showerror("Build Failed", "Equicord build failed. Check the log for details.")
            elif fail_stage["stage"] == "inject":
                messagebox.showerror("Apply Failed", "Could not inject Equicord into Discord. Check the log for details.")

        self._run_in_background(task, "Building & Applying...", on_done=on_done)

    def _on_uninject(self):
        branch = self.branch_var.get()
        if not messagebox.askyesno(
            "Uninject Equicord",
            f"Remove Equicord from Discord ({branch}) and restart Discord?",
        ):
            return

        def task() -> bool:
            self._set_status("Closing Discord...")
            self._close_discord_sync(branch)
            ok, out = self._uninject_equicord(branch)
            if not ok:
                self._set_status("Uninject failed. Check the log below.", COLOR_RED)
                return False

            if "Relaunched Discord" not in out:
                self._start_discord_sync(branch)

            self._set_status("Equicord removed from Discord.", COLOR_GREEN)
            self._log("Uninject complete.")
            return True

        def on_done(ok: bool):
            if not ok:
                messagebox.showerror("Uninject Failed", "Could not uninject Equicord. Check the log for details.")

        self._run_in_background(task, "Uninjecting...", on_done=on_done)

    def _on_restart_discord(self):
        branch = self.branch_var.get()
        found_launcher = {"found": False, "proc_name": "Discord.exe"}

        def task() -> bool:
            found, proc_name = self._restart_discord_sync(branch)
            found_launcher["found"] = found
            found_launcher["proc_name"] = proc_name
            if found:
                self._set_status("Discord restarted.", COLOR_GREEN)
            else:
                self._set_status("Please reopen Discord manually.", COLOR_AMBER)
            return True

        def on_done(ok: bool):
            if ok and not found_launcher["found"]:
                messagebox.showinfo(
                    "Restart Discord",
                    f"Closed {found_launcher['proc_name']}, but couldn't find its launcher automatically.\n"
                    "Please open Discord manually.",
                )

        self._run_in_background(task, "Restarting...", on_done=on_done)


if __name__ == "__main__":
    app = EquicordManagerApp()
    app.mainloop()
