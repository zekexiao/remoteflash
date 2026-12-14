"""Ed25519 host identity for tests that enroll and register a simulated host."""

import ctypes
import ctypes.util
import os
import struct
import time


class HostIdentity:
    def __init__(self, bin_dir):
        packaged = os.path.join(bin_dir, "libsodium.dll")
        library = packaged if os.path.isfile(packaged) else ctypes.util.find_library("sodium")
        if not library:
            raise RuntimeError("libsodium is required for the relay account tests")
        self.sodium = ctypes.CDLL(library)
        if self.sodium.sodium_init() < 0:
            raise RuntimeError("could not initialize libsodium")
        self.sodium.crypto_sign_keypair.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
        self.sodium.crypto_sign_detached.argtypes = [
            ctypes.c_void_p, ctypes.c_void_p, ctypes.c_char_p, ctypes.c_ulonglong, ctypes.c_void_p,
        ]
        public = ctypes.create_string_buffer(32)
        self._secret = ctypes.create_string_buffer(64)
        if self.sodium.crypto_sign_keypair(public, self._secret) != 0:
            raise RuntimeError("could not generate test host identity")
        self.public = public.raw

    def write_host_key(self, path):
        path.write_bytes(self.public + self._secret.raw)
        path.chmod(0o600)

    def registration(self, base, cert):
        credential = struct.pack("<BQH", 2, int(time.time()), len(cert)) + cert
        message = base + credential + os.urandom(16)
        return self.sign(message)

    def sign(self, message):
        signature = ctypes.create_string_buffer(64)
        if self.sodium.crypto_sign_detached(signature, None, message, len(message), self._secret) != 0:
            raise RuntimeError("could not sign test host message")
        return message + signature.raw

    def verify(self, message, public_key):
        if len(message) < 64 or len(public_key) != 32:
            return False
        verify = self.sodium.crypto_sign_verify_detached
        verify.argtypes = [ctypes.c_char_p, ctypes.c_char_p, ctypes.c_ulonglong, ctypes.c_char_p]
        return verify(message[-64:], message[:-64], len(message) - 64, public_key) == 0
