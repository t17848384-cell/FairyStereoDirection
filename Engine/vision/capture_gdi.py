"""Read-only GDI screen capture with cached CreateDIBSection (zero per-frame bitmap churn)."""
from __future__ import annotations

import ctypes
from ctypes import wintypes
import sys
from typing import Optional, Tuple

import numpy as np


def enable_per_monitor_dpi_v2() -> bool:
    if sys.platform != "win32":
        return False
    try:
        user32 = ctypes.windll.user32
        user32.SetProcessDpiAwarenessContext.argtypes = [ctypes.c_void_p]
        user32.SetProcessDpiAwarenessContext.restype = wintypes.BOOL
        return bool(user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4)))
    except Exception:
        return False


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [
        ("biSize", wintypes.DWORD),
        ("biWidth", wintypes.LONG),
        ("biHeight", wintypes.LONG),
        ("biPlanes", wintypes.WORD),
        ("biBitCount", wintypes.WORD),
        ("biCompression", wintypes.DWORD),
        ("biSizeImage", wintypes.DWORD),
        ("biXPelsPerMeter", wintypes.LONG),
        ("biYPelsPerMeter", wintypes.LONG),
        ("biClrUsed", wintypes.DWORD),
        ("biClrImportant", wintypes.DWORD),
    ]


class BITMAPINFO(ctypes.Structure):
    _fields_ = [("bmiHeader", BITMAPINFOHEADER), ("bmiColors", wintypes.DWORD * 3)]


class LiveGDICapture:
    """Caches a top-down 32-bit CreateDIBSection per capture size to eliminate per-frame HBITMAP churn."""

    def __init__(self) -> None:
        self.user32 = ctypes.windll.user32
        self.gdi32 = ctypes.windll.gdi32
        self._set_signatures()
        self.source_dc = self.user32.GetDC(None)
        self.memory_dc = self.gdi32.CreateCompatibleDC(self.source_dc)
        self._dib_bitmap = None
        self._dib_old = None
        self._dib_size: Tuple[int, int] = (0, 0)
        self._bgra_view: Optional[np.ndarray] = None
        self._rgb_buf: Optional[np.ndarray] = None
        self.dib_rebuilds = 0
        if not self.source_dc or not self.memory_dc:
            self.close()
            raise RuntimeError("Unable to acquire a read-only desktop device context")

    def _set_signatures(self) -> None:
        u = self.user32
        g = self.gdi32
        u.GetDC.argtypes = [wintypes.HWND]
        u.GetDC.restype = wintypes.HDC
        u.ReleaseDC.argtypes = [wintypes.HWND, wintypes.HDC]
        u.ReleaseDC.restype = ctypes.c_int
        u.GetSystemMetrics.argtypes = [ctypes.c_int]
        u.GetSystemMetrics.restype = ctypes.c_int
        g.CreateCompatibleDC.argtypes = [wintypes.HDC]
        g.CreateCompatibleDC.restype = wintypes.HDC
        g.CreateDIBSection.argtypes = [
            wintypes.HDC,
            ctypes.POINTER(BITMAPINFO),
            wintypes.UINT,
            ctypes.POINTER(ctypes.c_void_p),
            wintypes.HANDLE,
            wintypes.DWORD,
        ]
        g.CreateDIBSection.restype = wintypes.HBITMAP
        g.SelectObject.argtypes = [wintypes.HDC, wintypes.HGDIOBJ]
        g.SelectObject.restype = wintypes.HGDIOBJ
        g.DeleteObject.argtypes = [wintypes.HGDIOBJ]
        g.DeleteObject.restype = wintypes.BOOL
        g.DeleteDC.argtypes = [wintypes.HDC]
        g.DeleteDC.restype = wintypes.BOOL
        g.BitBlt.argtypes = [
            wintypes.HDC,
            ctypes.c_int,
            ctypes.c_int,
            ctypes.c_int,
            ctypes.c_int,
            wintypes.HDC,
            ctypes.c_int,
            ctypes.c_int,
            wintypes.DWORD,
        ]
        g.BitBlt.restype = wintypes.BOOL
        g.GdiFlush.argtypes = []
        g.GdiFlush.restype = wintypes.BOOL

    def physical_screen_size(self) -> Tuple[int, int]:
        return int(self.user32.GetSystemMetrics(0)), int(self.user32.GetSystemMetrics(1))

    def _release_dib(self) -> None:
        if self._dib_bitmap:
            if self.memory_dc and self._dib_old:
                self.gdi32.SelectObject(self.memory_dc, self._dib_old)
            self.gdi32.DeleteObject(self._dib_bitmap)
        self._dib_bitmap = None
        self._dib_old = None
        self._dib_size = (0, 0)
        self._bgra_view = None
        self._rgb_buf = None

    def _ensure_dib(self, width: int, height: int) -> None:
        if self._dib_bitmap and self._dib_size == (width, height):
            return
        self._release_dib()
        info = BITMAPINFO()
        info.bmiHeader.biSize = ctypes.sizeof(BITMAPINFOHEADER)
        info.bmiHeader.biWidth = width
        info.bmiHeader.biHeight = -height  # top-down DIB
        info.bmiHeader.biPlanes = 1
        info.bmiHeader.biBitCount = 32
        info.bmiHeader.biCompression = 0
        bits_ptr = ctypes.c_void_p()
        bitmap = self.gdi32.CreateDIBSection(self.memory_dc, ctypes.byref(info), 0, ctypes.byref(bits_ptr), None, 0)
        if not bitmap or not bits_ptr.value:
            raise RuntimeError("CreateDIBSection failed")
        old_obj = self.gdi32.SelectObject(self.memory_dc, bitmap)
        raw = (ctypes.c_uint8 * (width * height * 4)).from_address(bits_ptr.value)
        self._dib_bitmap = bitmap
        self._dib_old = old_obj
        self._dib_size = (width, height)
        self._bgra_view = np.ctypeslib.as_array(raw).reshape(height, width, 4)
        self._rgb_buf = np.empty((height, width, 3), dtype=np.uint8)
        self.dib_rebuilds += 1

    def capture(self, x: int, y: int, width: int, height: int) -> np.ndarray:
        self._ensure_dib(width, height)
        ok = self.gdi32.BitBlt(self.memory_dc, 0, 0, width, height, self.source_dc, x, y, 0x40CC0020)
        if not ok:
            raise RuntimeError("BitBlt failed")
        self.gdi32.GdiFlush()
        bgra = self._bgra_view
        rgb = self._rgb_buf
        rgb[:, :, 0] = bgra[:, :, 2]
        rgb[:, :, 1] = bgra[:, :, 1]
        rgb[:, :, 2] = bgra[:, :, 0]
        return rgb

    def close(self) -> None:
        self._release_dib()
        if getattr(self, "memory_dc", None):
            self.gdi32.DeleteDC(self.memory_dc)
            self.memory_dc = None
        if getattr(self, "source_dc", None):
            self.user32.ReleaseDC(None, self.source_dc)
            self.source_dc = None

    def __enter__(self) -> "LiveGDICapture":
        return self

    def __exit__(self, *_: object) -> None:
        self.close()
