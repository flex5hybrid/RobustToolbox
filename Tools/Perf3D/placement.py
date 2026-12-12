"""Optional affinity masks applied to child launches, leaving the rest of the machine alone."""
from contextlib import contextmanager
import os
import sys


def masks():
    values = {role: int(os.environ.get("RT3D_" + role.upper() + "_MASK", "0"), 0)
              for role in ("server", "load", "client")}
    used = 0
    for value in values.values():
        if value < 0 or value & used:
            raise ValueError("Affinity masks must be nonnegative and disjoint")
        used |= value
    return values


@contextmanager
def placement(mask):
    """Children inherit process affinity. Restore the launching thread even if spawn fails."""
    if not mask:
        yield
        return
    if sys.platform == "win32":
        import ctypes
        from ctypes import wintypes

        api = ctypes.WinDLL("kernel32", use_last_error=True)
        process = wintypes.HANDLE(-1)  # Current process pseudo-handle.
        word = ctypes.c_size_t
        get = api.GetProcessAffinityMask
        get.argtypes = [wintypes.HANDLE, ctypes.POINTER(word), ctypes.POINTER(word)]
        set_mask = api.SetProcessAffinityMask
        set_mask.argtypes = [wintypes.HANDLE, word]
        current, system = word(), word()
        if not get(process, ctypes.byref(current), ctypes.byref(system)):
            raise ctypes.WinError(ctypes.get_last_error())
        if mask & ~current.value:
            raise ValueError("Requested CPUs are unavailable to this process")
        if not set_mask(process, mask):
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            yield
        finally:
            if not set_mask(process, current):
                raise ctypes.WinError(ctypes.get_last_error())
    elif hasattr(os, "sched_setaffinity"):
        original = os.sched_getaffinity(0)
        if mask & ~sum(1 << i for i in original):
            raise ValueError("Requested CPUs are unavailable to this process")
        os.sched_setaffinity(0, {i for i in original if mask & 1 << i})
        try:
            yield
        finally:
            os.sched_setaffinity(0, original)
    else:
        raise RuntimeError("CPU affinity is unavailable on this platform")
