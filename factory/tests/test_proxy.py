import socket
import threading
import unittest

from helpers import START  # noqa: F401
from ostf.proxy import EgressProxy, ProxyDenied, host_allowed, parse_connect, public_address


def fake_resolver(addresses):
    return lambda host, port, type=None: [(socket.AF_INET, socket.SOCK_STREAM, 6, "", (a, port)) for a in addresses]


class ParseTests(unittest.TestCase):
    def test_connect_is_parsed(self):
        self.assertEqual(parse_connect(b"CONNECT api.anthropic.com:443 HTTP/1.1\r\nHost: x"), ("api.anthropic.com", 443))

    def test_other_methods_ip_literals_and_bad_names_are_denied(self):
        for head in (b"GET http://example.com/ HTTP/1.1", b"CONNECT 1.2.3.4:443 HTTP/1.1",
                     b"CONNECT [::1]:443 HTTP/1.1", b"CONNECT localhost:443 HTTP/1.1",
                     b"CONNECT exa_mple.com:443 HTTP/1.1", b"CONNECT example.com HTTP/1.1",
                     "CONNECT exämple.com:443 HTTP/1.1".encode()):
            with self.subTest(head=head), self.assertRaises(ProxyDenied):
                parse_connect(head)

    def test_allowlist_matching(self):
        self.assertTrue(host_allowed("api.openai.com", ["api.openai.com"]))
        self.assertFalse(host_allowed("api.openai.com.evil.example", ["api.openai.com"]))
        self.assertTrue(host_allowed("a.googleapis.com", ["*.googleapis.com"]))
        self.assertFalse(host_allowed("googleapis.com", ["*.googleapis.com"]))
        self.assertFalse(host_allowed("evilgoogleapis.com", ["*.googleapis.com"]))

    def test_public_address_check(self):
        for address in ("127.0.0.1", "10.1.2.3", "172.31.250.1", "192.168.1.1", "169.254.1.1", "::1", "fe80::1"):
            self.assertFalse(public_address(address), address)
        self.assertTrue(public_address("1.1.1.1"))


class DecideTests(unittest.TestCase):
    def proxy(self, addresses=("1.1.1.1",)):
        proxy = EgressProxy("127.0.0.1", 0, resolver=fake_resolver(addresses))
        proxy.set_profile("llm-claude", ["api.anthropic.com"])
        return proxy

    def test_allowed_host_resolving_to_public_address(self):
        self.assertEqual(self.proxy().decide(b"CONNECT api.anthropic.com:443 HTTP/1.1"),
                         ("api.anthropic.com", 443, "1.1.1.1"))

    def test_unlisted_host_wrong_port_and_rebinding_are_denied(self):
        proxy = self.proxy()
        for head in (b"CONNECT github.com:443 HTTP/1.1", b"CONNECT api.anthropic.com:22 HTTP/1.1"):
            with self.subTest(head=head), self.assertRaises(ProxyDenied):
                proxy.decide(head)
        with self.assertRaises(ProxyDenied):
            self.proxy(("1.1.1.1", "172.31.250.1")).decide(b"CONNECT api.anthropic.com:443 HTTP/1.1")

    def test_profile_none_denies_everything(self):
        proxy = self.proxy()
        proxy.set_profile("none", ())
        with self.assertRaises(ProxyDenied):
            proxy.decide(b"CONNECT api.anthropic.com:443 HTTP/1.1")


class LiveProxyTests(unittest.TestCase):
    """End-to-end through real sockets on loopback (the address check is relaxed for the test)."""

    def setUp(self):
        self.upstream = socket.socket()
        self.upstream.bind(("127.0.0.1", 0))
        self.upstream.listen()
        port = self.upstream.getsockname()[1]
        threading.Thread(target=self._echo, daemon=True).start()
        self.events = []
        self.proxy = EgressProxy("127.0.0.1", 0, audit=lambda kind, **f: self.events.append(kind),
                                 resolver=fake_resolver(["127.0.0.1"]), address_check=lambda a: True,
                                 allowed_ports=(port,))
        self.target = port
        self.proxy.start()

    def tearDown(self):
        self.proxy.stop()
        self.upstream.close()

    def _echo(self):
        try:
            conn, _ = self.upstream.accept()
        except OSError:
            return
        with conn:
            while data := conn.recv(1024):
                conn.sendall(data)

    def _connect(self, host):
        client = socket.create_connection(("127.0.0.1", self.proxy.port), timeout=5)
        client.sendall(f"CONNECT {host}:{self.target} HTTP/1.1\r\nHost: {host}\r\n\r\n".encode())
        return client, client.recv(1024)

    def test_allowed_tunnel_relays_data(self):
        self.proxy.set_profile("test", ["api.anthropic.com"])
        client, reply = self._connect("api.anthropic.com")
        self.assertIn(b"200", reply)
        client.sendall(b"ping")
        self.assertEqual(client.recv(4), b"ping")
        client.close()

    def test_denied_request_gets_403_and_is_audited(self):
        self.proxy.set_profile("test", ["api.anthropic.com"])
        client, reply = self._connect("github.com")
        self.assertIn(b"403", reply)
        client.close()
        self.assertIn("proxy_denied", self.events)

    def test_profile_change_closes_open_tunnels(self):
        self.proxy.set_profile("test", ["api.anthropic.com"])
        client, reply = self._connect("api.anthropic.com")
        self.assertIn(b"200", reply)
        self.proxy.set_profile("none", ())
        client.settimeout(5)
        self.assertEqual(client.recv(10), b"")
        client.close()

    def test_profile_change_during_connection_setup_kills_the_tunnel(self):
        proxy = self.proxy
        original = proxy._connector

        def slow_connect(address, timeout):
            sock = original(address, timeout=timeout)
            proxy.set_profile("none", ())  # the run moved on while this request was authorized
            return sock

        proxy._connector = slow_connect
        proxy.set_profile("test", ["api.anthropic.com"])
        client, reply = self._connect("api.anthropic.com")
        self.assertNotIn(b"200", reply)
        client.close()
        self.assertIn("proxy_denied", self.events)

    def test_connection_count_is_bounded(self):
        import threading as _threading

        self.proxy._slots = {"127.0.0.1": _threading.BoundedSemaphore(1)}
        idle = socket.create_connection(("127.0.0.1", self.proxy.port), timeout=5)  # holds the slot
        import time as _time

        _time.sleep(0.3)
        second = socket.create_connection(("127.0.0.1", self.proxy.port), timeout=5)
        second.settimeout(5)
        self.assertEqual(second.recv(10), b"")  # closed without being served
        second.close()
        idle.close()

    def test_denial_audit_is_rate_limited(self):
        before = self.events.count("proxy_denied")
        for _ in range(100):
            self.proxy._deny_audit("10.0.0.1", "flood")
        self.assertLessEqual(self.events.count("proxy_denied") - before, 30)

    def test_one_client_cannot_silence_another(self):
        for _ in range(100):
            self.proxy._deny_audit("10.0.0.1", "flood")
        before = self.events.count("proxy_denied")
        self.proxy._deny_audit("10.0.0.2", "real denial")
        self.assertEqual(self.events.count("proxy_denied") - before, 1)

    def test_one_client_cannot_use_up_anothers_connections(self):
        import threading as _threading

        self.proxy._slots = {"127.0.0.1": _threading.BoundedSemaphore(1)}
        other = self.proxy._client_slots("10.0.0.2")
        self.assertTrue(other.acquire(blocking=False))
        other.release()

    def test_stopped_proxy_refuses_connections(self):
        self.proxy.stop()
        with self.assertRaises(OSError):
            socket.create_connection(("127.0.0.1", self.proxy.port), timeout=2)


if __name__ == "__main__":
    unittest.main()
