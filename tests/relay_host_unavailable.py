"""The device-ID stages against a real enterprise master.

The master only answers lookups that carry a session grant, so the test
enrolls a computer, asks the control plane for a grant and then watches what
the client reports while the relay knows nothing about the device.
"""

import base64
import ctypes
import os
import socket
import sys
import time
from pathlib import Path

from relay_test_identity import HostIdentity
from relay_test_support import (
    EnterpriseAccount, loopback, relay_fixture, relay_ports_n, start_master,
)

HOST_UNAVAILABLE = 8
NO_FORWARDER = 9
ENTERPRISE_DEPLOYMENT = 3
ADMIN_KEY = "test-admin"
DEPLOYMENT_ID = "rf-host-unavailable"


def bind_ffi():
    ffi = ctypes.CDLL(sys.argv[2])
    ffi.rf_create.restype = ctypes.c_void_p
    ffi.rf_start_v2.argtypes = [
        ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_char_p,
        ctypes.c_char_p, ctypes.c_char_p, ctypes.c_void_p, ctypes.c_int, ctypes.c_int,
        ctypes.c_int, ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_int, ctypes.c_void_p,
        ctypes.c_int, ctypes.c_char_p,
    ]
    ffi.rf_set_state_dir.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
    ffi.rf_connect_stage.argtypes = [ctypes.c_void_p]
    ffi.rf_prepare_managed_controller.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_int]
    ffi.rf_prepare_managed_controller.restype = ctypes.c_int
    ffi.rf_destroy.argtypes = [ctypes.c_void_p]
    ffi.rf_destroy.restype = None
    return ffi


def wait_for_stage(ffi, handle, expected, seconds=10):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        stage = ffi.rf_connect_stage(handle)
        if stage == expected:
            return
        time.sleep(0.02)
    raise AssertionError(f"Expected stage {expected}, got {ffi.rf_connect_stage(handle)}")


def main():
    ffi = bind_ffi()
    os.environ.pop("REMOTEFLASH_TCP_ONLY", None)
    with relay_fixture("relay-host-unavailable") as (bin_dir, temp, stack):
        relay_port, public_port, admin_port = relay_ports_n(3)
        start_master(stack, bin_dir, temp, port=relay_port, admin_port=admin_port, public_port=public_port,
                     deployment_id=DEPLOYMENT_ID, admin_key=ADMIN_KEY)
        account = EnterpriseAccount("http://" + loopback(public_port), "http://" + loopback(admin_port),
                                    ADMIN_KEY, f"host-unavailable-{int(time.time())}@example.com")
        account.create_user()
        account.sign_in()
        identity = HostIdentity(bin_dir)
        device_id, cert, _ = account.enroll(identity.public)

        client_dir = Path(temp) / "client"
        client_dir.mkdir()
        handle = ffi.rf_create()
        assert handle
        try:
            ffi.rf_set_state_dir(handle, os.fsencode(client_dir))
            controller = ctypes.create_string_buffer(32)
            assert ffi.rf_prepare_managed_controller(handle, controller, 32)
            grant = account.grant(device_id, controller.raw)
            assert ffi.rf_start_v2(handle, b"", 0, b"", loopback(relay_port).encode(), b"", device_id.encode(),
                                   grant, len(grant), 0, 0, 0, None, 0, 0, None, ENTERPRISE_DEPLOYMENT,
                                   DEPLOYMENT_ID.encode())
            # The relay knows the device but has no registration for it.
            wait_for_stage(ffi, handle, HOST_UNAVAILABLE)

            # The host registers over UDP: the relay knows the device now, but
            # no forwarder runs, so the client waits for one instead.
            base = b"TFR3\x01" + device_id.encode() + identity.public
            with socket.socket(type=socket.SOCK_DGRAM) as host:
                host.settimeout(3)
                host.sendto(identity.registration(base, cert), ("127.0.0.1", relay_port))
                ack = host.recv(1200)
                assert len(ack) == 299 and ack[:10] == b"TFR3\x02\x00RFP1", ack.hex()
                issuer = base64.b64decode((Path(temp) / 'account' / 'account.pub').read_bytes())
                assert identity.verify(ack[6:], issuer)
            wait_for_stage(ffi, handle, NO_FORWARDER)
        finally:
            ffi.rf_destroy(handle)
    print("Enterprise client reports a missing registration and a missing forwarder")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
