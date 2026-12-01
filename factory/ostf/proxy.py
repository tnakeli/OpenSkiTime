"""Deny-by-default HTTPS egress proxy for the agent VM (standard library only).

The VM has no route to any network except this proxy. Only CONNECT to port 443 of an
allowlisted host name is relayed. Names are resolved here, and connections go only to public
addresses, so an agent cannot reach the host, the LAN or loopback services through DNS tricks.
If the orchestrator stops, the proxy stops and the VM has no network at all.
"""

from __future__ import annotations

import ipaddress
import re
import select
import socket
import socketserver
import threading
import time
from typing import Callable, Iterable

MAX_HEAD = 8192
MAX_CONNECTIONS = 64
MAX_CLIENTS = 16
DENIAL_AUDIT_PER_MINUTE = 30
HEAD_TIMEOUT = 10.0
IDLE_TIMEOUT = 600.0
_HOST_RE = re.compile(r"^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$")


class ProxyDenied(Exception):
    pass


def parse_connect(head: bytes) -> tuple[str, int]:
    try:
        text = head.decode("ascii")
    except UnicodeDecodeError as error:
        raise ProxyDenied("non-ASCII request") from error
    first = text.split("\r\n", 1)[0]
    parts = first.split(" ")
    if len(parts) != 3 or parts[0] != "CONNECT" or not parts[2].startswith("HTTP/1."):
        raise ProxyDenied("only CONNECT is allowed")
    target = parts[1]
    if target.startswith("[") or target.count(":") != 1:
        raise ProxyDenied("IP literals are not allowed")
    host, _, port_text = target.partition(":")
    if not port_text.isdigit():
        raise ProxyDenied("invalid port")
    host = host.lower().rstrip(".")
    try:
        ipaddress.ip_address(host)
        raise ProxyDenied("IP literals are not allowed")
    except ValueError:
        pass
    if not _HOST_RE.match(host):
        raise ProxyDenied("invalid host name")
    return host, int(port_text)


def host_allowed(host: str, patterns: Iterable[str]) -> bool:
    for pattern in patterns:
        pattern = pattern.lower()
        if pattern.startswith("*."):
            if host.endswith(pattern[1:]) and host != pattern[2:]:
                return True
        elif host == pattern:
            return True
    return False


def public_address(address: str) -> bool:
    ip = ipaddress.ip_address(address)
    return ip.is_global and not ip.is_multicast


class EgressProxy:
    def __init__(self, bind_host: str, port: int, audit: Callable[..., object] | None = None,
                 resolver: Callable[..., list] = socket.getaddrinfo,
                 address_check: Callable[[str], bool] = public_address,
                 connector: Callable[..., socket.socket] = socket.create_connection,
                 allowed_ports: tuple[int, ...] = (443,)):
        self.bind_host = bind_host
        self.port = port
        self._audit = audit or (lambda *a, **k: None)
        self._resolver = resolver
        self._address_check = address_check
        self._connector = connector
        self._allowed_ports = allowed_ports
        # Profiles by client address. None is the default for every client without its own
        # profile (one VM); with parallel VMs each VM address gets its own and the default
        # stays 'none', so an unknown address reaches nothing.
        self._profiles: dict[str | None, tuple[str, tuple[str, ...]]] = {None: ("none", ())}
        self._generations: dict[str | None, int] = {None: 0}
        self._lock = threading.Lock()
        self._tunnels: dict[socket.socket, str] = {}
        # The VM can open many connections; the host keeps a fixed number of handler threads
        # and a bounded number of audit writes per client address, so one VM can neither exhaust
        # the orchestrator nor starve or silence the others.
        self._slots: dict[str, threading.BoundedSemaphore] = {}
        self._denials: dict[str, list[float]] = {}
        self._suppressed: dict[str, int] = {}
        self._server: socketserver.ThreadingTCPServer | None = None
        self._thread: threading.Thread | None = None

    # Control -------------------------------------------------------------------------
    def set_profile(self, name: str, hosts: Iterable[str], client: str | None = None) -> None:
        """Set the profile of one client address, or the default profile (client None)."""
        hosts = tuple(h.lower() for h in hosts)
        with self._lock:
            self._profiles[client] = (name, hosts)
            # A default change also invalidates every client (see _generation).
            self._generations[client] = self._generations.get(client, 0) + 1
            closing = [s for s, owner in self._tunnels.items() if client is None or owner == client]
            for sock in closing:
                self._tunnels.pop(sock, None)
        # A profile change also ends the client's open tunnels, so a connection opened under a
        # wider profile cannot outlive it.
        for sock in closing:
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
        fields = {"client": client} if client else {}
        self._audit("proxy_profile", profile=name, hosts=list(hosts), **fields)

    def _profile_of(self, client: str | None) -> tuple[str, tuple[str, ...]]:
        """The client's own profile, else the default. Call with the lock held."""
        return self._profiles.get(client) or self._profiles[None]

    def _generation(self, client: str | None) -> int:
        """Changes when the client's profile or the default changes. Call with the lock held."""
        own = self._generations.get(client, 0) if client is not None else 0
        return own + self._generations[None]

    @property
    def profile(self) -> str:
        return self._profiles[None][0]

    def profile_for(self, client: str) -> str:
        with self._lock:
            return self._profile_of(client)[0]

    def start(self) -> None:
        proxy = self

        class Handler(socketserver.BaseRequestHandler):
            def handle(self) -> None:  # noqa: D401
                slots = proxy._client_slots(str(self.client_address[0]))
                if not slots.acquire(blocking=False):
                    proxy._deny_audit(str(self.client_address[0]), "too many connections")
                    self.request.close()
                    return
                try:
                    proxy._handle(self.request, self.client_address)
                finally:
                    slots.release()

        class Server(socketserver.ThreadingTCPServer):
            daemon_threads = True
            allow_reuse_address = False

        self._server = Server((self.bind_host, self.port), Handler)
        self.port = self._server.server_address[1]
        self._thread = threading.Thread(target=self._server.serve_forever, name="egress-proxy",
                                        daemon=True)
        self._thread.start()
        self._audit("proxy_started", bind=f"{self.bind_host}:{self.port}")

    def stop(self) -> None:
        self.set_profile("none", ())
        if self._server:
            self._server.shutdown()
            self._server.server_close()
            self._server = None
            self._audit("proxy_stopped")

    def _client_slots(self, client: str) -> threading.BoundedSemaphore:
        with self._lock:
            if client not in self._slots:
                if len(self._slots) >= MAX_CLIENTS:
                    # Unknown sources beyond the pool share one small bucket.
                    client = "*"
                self._slots.setdefault(client, threading.BoundedSemaphore(MAX_CONNECTIONS))
            return self._slots[client]

    def _deny_audit(self, client: str, reason: str) -> None:
        now = time.monotonic()
        with self._lock:
            key = client if client in self._denials or len(self._denials) < MAX_CLIENTS else "*"
            recent = [t for t in self._denials.get(key, []) if now - t < 60]
            if len(recent) >= DENIAL_AUDIT_PER_MINUTE:
                self._denials[key] = recent
                self._suppressed[key] = self._suppressed.get(key, 0) + 1
                return
            self._denials[key] = recent + [now]
            suppressed = self._suppressed.pop(key, 0)
        self._audit("proxy_denied", client=client, reason=reason, suppressed_before=suppressed)

    # Request handling ------------------------------------------------------------------
    def decide(self, head: bytes, client: str | None = None) -> tuple[str, int, str]:
        """Return (host, port, address) for an allowed request or raise ProxyDenied."""
        host, port = parse_connect(head)
        with self._lock:
            profile, hosts = self._profile_of(client)
        if port not in self._allowed_ports:
            raise ProxyDenied(f"port {port} is not allowed")
        if not host_allowed(host, hosts):
            raise ProxyDenied(f"{host} is not allowed in profile {profile}")
        try:
            infos = self._resolver(host, port, type=socket.SOCK_STREAM)
        except OSError as error:
            raise ProxyDenied(f"cannot resolve {host}") from error
        addresses = [info[4][0] for info in infos]
        if not addresses or not all(self._address_check(a) for a in addresses):
            raise ProxyDenied(f"{host} resolves to a non-public address")
        return host, port, addresses[0]

    def _read_head(self, conn: socket.socket) -> bytes:
        conn.settimeout(HEAD_TIMEOUT)
        data = b""
        while b"\r\n\r\n" not in data:
            chunk = conn.recv(1024)
            if not chunk:
                raise ProxyDenied("connection closed before the request head")
            data += chunk
            if len(data) > MAX_HEAD:
                raise ProxyDenied("request head too large")
        head, _, rest = data.partition(b"\r\n\r\n")
        if rest:
            raise ProxyDenied("data before the tunnel was established")
        return head

    def _handle(self, conn: socket.socket, client: tuple) -> None:
        host = "?"
        source = str(client[0])
        try:
            head = self._read_head(conn)
            with self._lock:
                generation = self._generation(source)
                profile = self._profile_of(source)[0]
            host, port, address = self.decide(head, source)
            upstream = self._connector((address, port), timeout=15)
        except ProxyDenied as denied:
            self._deny_audit(str(client[0]), str(denied))
            _send(conn, b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
            conn.close()
            return
        except OSError as error:
            self._audit("proxy_upstream_error", host=host, error=str(error))
            _send(conn, b"HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
            conn.close()
            return
        with self._lock:
            stale = generation != self._generation(source)
            if not stale:
                self._tunnels[conn] = source
                self._tunnels[upstream] = source
        if stale:
            # The profile changed while the request was being authorized: decide again later.
            self._deny_audit(str(client[0]), "profile changed during setup")
            for sock in (upstream, conn):
                try:
                    sock.close()
                except OSError:
                    pass
            return
        self._audit("proxy_allowed", host=host, profile=profile, client=source)
        _send(conn, b"HTTP/1.1 200 Connection Established\r\n\r\n")
        try:
            _relay(conn, upstream)
        finally:
            with self._lock:
                self._tunnels.pop(conn, None)
                self._tunnels.pop(upstream, None)


def _send(conn: socket.socket, data: bytes) -> None:
    try:
        conn.sendall(data)
    except OSError:
        pass


def _relay(a: socket.socket, b: socket.socket) -> None:
    a.settimeout(None)
    b.settimeout(None)
    sockets = [a, b]
    try:
        while True:
            readable, _, errored = select.select(sockets, [], sockets, IDLE_TIMEOUT)
            if errored or not readable:
                return
            for source in readable:
                data = source.recv(65536)
                if not data:
                    return
                (b if source is a else a).sendall(data)
    except OSError:
        return
    finally:
        for sock in sockets:
            try:
                sock.close()
            except OSError:
                pass
