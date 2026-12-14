"""Exercise the desktop C ABI without a renderer or network connection."""

import ctypes
import sys


ffi = ctypes.CDLL(sys.argv[1])
handle_t = ctypes.c_void_p
stats_t = ctypes.c_int64 * 22


def bind(name, result, *args):
    fn = getattr(ffi, name)
    fn.restype = result
    fn.argtypes = args
    return fn


create = bind("rf_create", handle_t)
destroy = bind("rf_destroy", None, handle_t)
stop = bind("rf_stop", None, handle_t)
fill_stats = bind("rf_fill_stats", ctypes.c_int, handle_t, ctypes.POINTER(ctypes.c_int64))
fill_media = bind("rf_fill_media_info", ctypes.c_int, handle_t, ctypes.POINTER(ctypes.c_int64))
fill_media_v2 = bind("rf_fill_media_info_v2", ctypes.c_int, handle_t, ctypes.POINTER(ctypes.c_int64), ctypes.c_int)
effective_allow = bind("rf_effective_allow", ctypes.c_uint32, handle_t)
get_stage = bind("rf_connect_stage", ctypes.c_int, handle_t)
set_video_window = bind("rf_set_video_window", None, handle_t, ctypes.c_void_p)
get_file_name = bind("rf_current_file_name", ctypes.c_void_p, handle_t)
free_string = bind("rf_free_string", None, ctypes.c_void_p)

# File browser ABI. Every entry point must answer safely for a null handle.
request_dir_list = bind("rf_request_dir_list", ctypes.c_uint32, handle_t, ctypes.c_char_p)
dir_list_pop = bind("rf_dir_list_pop", ctypes.c_int, handle_t, ctypes.POINTER(ctypes.c_uint32),
                    ctypes.POINTER(ctypes.c_int), ctypes.c_char_p, ctypes.c_int)
dir_list_entry = bind("rf_dir_list_entry", ctypes.c_int, handle_t, ctypes.c_int, ctypes.c_char_p, ctypes.c_int,
                      ctypes.POINTER(ctypes.c_int), ctypes.POINTER(ctypes.c_uint64),
                      ctypes.POINTER(ctypes.c_uint64))
transfer_count = bind("rf_transfer_count", ctypes.c_int, handle_t)
transfer_info = bind("rf_transfer_info", ctypes.c_int, handle_t, ctypes.c_int, ctypes.c_void_p, ctypes.c_char_p,
                      ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_int)
start_upload = bind("rf_start_upload", ctypes.c_uint32, handle_t, ctypes.c_char_p, ctypes.c_char_p)
start_download = bind("rf_start_download", ctypes.c_uint32, handle_t, ctypes.c_char_p, ctypes.c_char_p)
pause_transfer = bind("rf_pause_transfer", ctypes.c_int, handle_t, ctypes.c_uint32)
resume_transfer = bind("rf_resume_transfer", ctypes.c_int, handle_t, ctypes.c_uint32)
cancel_transfer = bind("rf_cancel_transfer", ctypes.c_int, handle_t, ctypes.c_uint32)
clear_finished = bind("rf_clear_finished_transfers", None, handle_t)
request_delete = bind("rf_request_delete", ctypes.c_uint32, handle_t, ctypes.c_char_p)
request_rename = bind("rf_request_rename", ctypes.c_uint32, handle_t, ctypes.c_char_p, ctypes.c_char_p)
request_mkdir = bind("rf_request_mkdir", ctypes.c_uint32, handle_t, ctypes.c_char_p)
fetch_file_op = bind("rf_fetch_file_op_result", ctypes.c_int, handle_t, ctypes.POINTER(ctypes.c_uint32),
                     ctypes.POINTER(ctypes.c_int))

assert hasattr(ffi, "rf_file_fail_reason") == (sys.platform != "darwin")


def assert_no_policy(handle):
    assert effective_allow(handle) == 0
    assert fill_media(handle, None) == 0
    assert fill_media_v2(handle, None, 6) == 0
    # Keep six physical slots even for short logical lengths so accidental
    # writes fail an assertion rather than corrupting the Python process.
    sentinel = [-101, -102, -103, -104, -105, -106]
    media = (ctypes.c_int64 * 6)(*sentinel)
    assert fill_media(handle, media) == 0
    assert media[:] == sentinel
    for count in (-1, 0, 4, 5, 6):
        assert fill_media_v2(handle, media, count) == 0
        assert media[:] == sentinel, (count, media[:])


assert_no_policy(None)
first, second = create(), create()
try:
    assert first and second and first != second
    stats = stats_t()
    assert fill_stats(None, stats) == 0
    assert fill_stats(first, None) == 0
    for handle in (first, second):
        assert_no_policy(handle)
        assert fill_stats(handle, stats) == 1
        assert get_stage(handle) == 0

    name = get_file_name(first)
    assert name is not None
    try:
        assert ctypes.string_at(name) == b""
    finally:
        free_string(name)

    set_video_window(first, None)
    stop(first)
    assert_no_policy(first)
    assert fill_stats(first, stats) == 1
    destroy(first)
    assert_no_policy(first)
    assert_no_policy(second)
    assert get_file_name(first) is None
    assert fill_stats(first, stats) == 0
    assert fill_stats(second, stats) == 1
    stop(first)

    # A null handle answers with the documented "nothing to report" values
    # instead of touching memory.
    request_id = ctypes.c_uint32(0)
    status = ctypes.c_int(0)
    buffer = ctypes.create_string_buffer(64)
    assert request_dir_list(None, b"/tmp") == 0
    assert dir_list_pop(None, ctypes.byref(request_id), ctypes.byref(status), buffer, len(buffer)) == -1
    assert dir_list_entry(None, 0, buffer, len(buffer), ctypes.byref(status), None, None) == 0
    assert transfer_count(None) == 0
    assert transfer_info(None, 0, None, buffer, len(buffer), buffer, len(buffer), buffer, len(buffer)) == 0
    assert start_upload(None, b"/tmp/a", b"/tmp") == 0
    assert start_download(None, b"/tmp/a", b"/tmp/a") == 0
    assert pause_transfer(None, 1) == 0
    assert resume_transfer(None, 1) == 0
    assert cancel_transfer(None, 1) == 0
    clear_finished(None)
    assert request_delete(None, b"/tmp/a") == 0
    assert request_rename(None, b"/tmp/a", b"b") == 0
    assert request_mkdir(None, b"/tmp/a") == 0
    assert fetch_file_op(None, ctypes.byref(request_id), ctypes.byref(status)) == 0
finally:
    destroy(first)
    destroy(second)
