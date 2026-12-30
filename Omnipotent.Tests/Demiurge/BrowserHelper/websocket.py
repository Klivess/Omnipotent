"""The part of websocket-client that browser-inspect.py uses, so the helper can be run against a real
browser on a machine that does not have the package. The desktop image installs the real one."""
import base64
import os
import socket
import struct
import urllib.parse


class WebSocketException(Exception):
    pass


class WebSocketTimeoutException(WebSocketException):
    pass


class WebSocketConnectionClosedException(WebSocketException):
    pass


class WebSocket(object):
    def __init__(self, sock):
        self.sock = sock
        self.buffer = b""
        self.fragments = b""

    def settimeout(self, seconds):
        self.sock.settimeout(seconds)

    def _need(self, count):
        # What has arrived stays in the buffer when the wait runs out, so the next recv goes on from there.
        while len(self.buffer) < count:
            try:
                chunk = self.sock.recv(65536)
            except socket.timeout:
                raise WebSocketTimeoutException("Connection timed out")
            if not chunk:
                raise WebSocketConnectionClosedException("Connection to remote host was lost.")
            self.buffer += chunk

    def _frame(self):
        self._need(2)
        first, second = self.buffer[0], self.buffer[1]
        length, offset = second & 0x7F, 2
        if length == 126:
            self._need(4)
            length, offset = struct.unpack("!H", self.buffer[2:4])[0], 4
        elif length == 127:
            self._need(10)
            length, offset = struct.unpack("!Q", self.buffer[2:10])[0], 10
        self._need(offset + length)
        body = self.buffer[offset:offset + length]
        self.buffer = self.buffer[offset + length:]
        return first & 0x80, first & 0x0F, body

    def recv(self):
        while True:
            final, opcode, body = self._frame()
            if opcode == 8:
                raise WebSocketConnectionClosedException("Connection is already closed.")
            if opcode == 9:
                self._write(10, body)
                continue
            if opcode == 10:
                continue
            self.fragments += body
            if final:
                text, self.fragments = self.fragments, b""
                return text.decode("utf-8")

    def _write(self, opcode, body):
        mask = os.urandom(4)
        head = bytes([0x80 | opcode])
        if len(body) < 126:
            head += bytes([0x80 | len(body)])
        elif len(body) < 65536:
            head += bytes([0x80 | 126]) + struct.pack("!H", len(body))
        else:
            head += bytes([0x80 | 127]) + struct.pack("!Q", len(body))
        repeated = (mask * (len(body) // 4 + 1))[:len(body)]
        masked = (int.from_bytes(body, "big") ^ int.from_bytes(repeated, "big")).to_bytes(len(body), "big") if body else b""
        self.sock.sendall(head + mask + masked)

    def send(self, text):
        self._write(1, text.encode("utf-8"))

    def close(self):
        try:
            self._write(8, b"")
        except Exception:
            pass
        self.sock.close()


def create_connection(url, timeout=None, suppress_origin=False, **_):
    parts = urllib.parse.urlsplit(url)
    sock = socket.create_connection((parts.hostname, parts.port or 80), timeout=timeout)
    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    sock.sendall(("GET %s HTTP/1.1\r\nHost: %s\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                  "Sec-WebSocket-Key: %s\r\nSec-WebSocket-Version: 13\r\n\r\n"
                  % (parts.path, parts.netloc, base64.b64encode(os.urandom(16)).decode("ascii"))).encode("ascii"))
    head = b""
    while b"\r\n\r\n" not in head:
        chunk = sock.recv(4096)
        if not chunk:
            break
        head += chunk
    if b" 101 " not in head.split(b"\r\n", 1)[0]:
        sock.close()
        raise WebSocketException("Handshake refused: " + head[:120].decode("ascii", "replace"))
    connection = WebSocket(sock)
    connection.buffer = head.split(b"\r\n\r\n", 1)[1]
    return connection
