import io
import json
import unittest
import urllib.error

from helpers import START  # noqa: F401
from ostf.github import MUTATION_METHODS, READ_METHODS, GitHubError, ReadOnlyGitHub, RestGitHub

FORBIDDEN_WORDS = ("merge", "release", "deploy", "delete", "ruleset", "protect", "secret", "admin",
                   "collaborator", "workflow_dispatch", "dispatch")


class FakeResponse:
    def __init__(self, payload, headers=None):
        self._payload = json.dumps(payload).encode()
        self.headers = headers or {}

    def read(self):
        return self._payload

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


class GitHubTests(unittest.TestCase):
    def test_client_exposes_only_the_closed_operation_set(self):
        public = {name for name in dir(RestGitHub) if not name.startswith("_")}
        self.assertEqual(public, set(READ_METHODS) | set(MUTATION_METHODS))
        for name in MUTATION_METHODS:
            self.assertFalse(any(word in name for word in FORBIDDEN_WORDS), name)

    def test_read_only_wrapper_never_reaches_the_transport(self):
        calls = []

        class Inner:
            def list_open_issues(self):
                calls.append("read")
                return []

            def __getattr__(self, name):
                raise AssertionError(f"mutation {name} reached the real client")

        recorded = []
        gh = ReadOnlyGitHub(Inner(), lambda name, detail: recorded.append(name))
        gh.list_open_issues()
        args = {"create_comment": (1, "x"), "add_labels": (1, ["a"]), "remove_label": (1, "a"),
                "create_issue": ("t", "b", []), "create_pull": ("t", "h", "b", "x"),
                "update_pull": (1, "x"), "mark_ready": ("node",), "create_label": ("n", "c", "d")}
        for name in MUTATION_METHODS:
            getattr(gh, name)(*args[name])
        self.assertEqual(calls, ["read"])
        self.assertEqual(recorded, list(MUTATION_METHODS))
        with self.assertRaises(AttributeError):
            gh.merge_pull  # noqa: B018

    def test_requests_stay_on_the_api_host_and_paginate(self):
        seen = []

        def opener(request, timeout):
            seen.append(request.full_url)
            if "page=2" in request.full_url:
                return FakeResponse([{"id": 2}])
            return FakeResponse([{"id": 1}], {"Link": '<https://api.github.com/repos/o/r/labels?page=2>; rel="next"'})

        gh = RestGitHub("o/r", "token", opener=opener, sleep=lambda s: None)
        self.assertEqual([x["id"] for x in gh.list_labels()], [1, 2])
        with self.assertRaises(GitHubError):
            gh._request("GET", "https://evil.example/x")

    def test_mutations_are_not_retried(self):
        attempts = []

        def opener(request, timeout):
            attempts.append(request.get_method())
            raise urllib.error.HTTPError(request.full_url, 502, "bad", {}, io.BytesIO(b""))

        gh = RestGitHub("o/r", "token", opener=opener, sleep=lambda s: None)
        with self.assertRaises(GitHubError):
            gh.create_comment(1, "x")
        self.assertEqual(attempts, ["POST"])
        attempts.clear()
        with self.assertRaises(GitHubError):
            gh.get_issue(1)
        self.assertEqual(attempts, ["GET"] * 3)

    def test_an_exhausted_rate_limit_stops_requests_until_the_reset(self):
        attempts = []
        now = [1000.0]

        def opener(request, timeout):
            attempts.append(request.full_url)
            headers = {"X-RateLimit-Remaining": "0", "X-RateLimit-Reset": "1600"}
            raise urllib.error.HTTPError(request.full_url, 403, "forbidden", headers,
                                         io.BytesIO(b'{"message": "API rate limit exceeded"}'))

        gh = RestGitHub("o/r", "token", opener=opener, sleep=lambda s: None, clock=lambda: now[0])
        with self.assertRaises(GitHubError) as caught:
            gh.get_issue(1)
        self.assertTrue(caught.exception.rate_limited)
        self.assertEqual(len(attempts), 1)  # not retried
        self.assertEqual(gh.rate_limited_until(), 1605.0)
        with self.assertRaises(GitHubError) as caught:
            gh.get_issue(2)
        self.assertTrue(caught.exception.rate_limited)
        self.assertEqual(len(attempts), 1)  # nothing sent while limited
        now[0] = 1606.0
        self.assertEqual(gh.rate_limited_until(), 0.0)
        with self.assertRaises(GitHubError):
            gh.get_issue(3)
        self.assertEqual(len(attempts), 2)

    def test_a_forbidden_request_is_not_a_rate_limit(self):
        def opener(request, timeout):
            raise urllib.error.HTTPError(request.full_url, 403, "forbidden", {},
                                         io.BytesIO(b'{"message": "Resource not accessible"}'))

        gh = RestGitHub("o/r", "token", opener=opener, sleep=lambda s: None)
        with self.assertRaises(GitHubError) as caught:
            gh.get_issue(1)
        self.assertFalse(caught.exception.rate_limited)
        self.assertEqual(gh.rate_limited_until(), 0.0)


if __name__ == "__main__":
    unittest.main()
