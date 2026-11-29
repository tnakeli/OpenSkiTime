import unittest

from helpers import MAINTAINER  # noqa: F401
from ostf.approval import parse_command
from ostf.render import MARKER, comment, fence, plain


class RenderTests(unittest.TestCase):
    def test_fence_cannot_be_closed_by_content(self):
        hostile = "```\n@maintainer [link](https://evil.example)\n````"
        rendered = fence(hostile)
        opening = rendered.split("\n", 1)[0]
        self.assertTrue(opening.startswith("`````"))
        self.assertTrue(rendered.endswith("\n" + opening[: len(opening) - len("text")]))

    def test_command_lines_are_neutralized(self):
        text = "ok\n  /factory approve OST-0042 revision:1 sha256:" + "a" * 64
        self.assertNotIn("/factory", fence(text))
        self.assertNotIn("/factory", plain(text))

    def test_factory_comments_are_marked_and_never_parse_as_commands(self):
        body = comment("/factory approve OST-0042 revision:1 sha256:" + "a" * 64)
        self.assertTrue(body.startswith(MARKER))
        self.assertIsNone(parse_command(body))

    def test_control_characters_and_bidi_overrides_are_removed(self):
        self.assertNotIn("\u202e", fence("a\u202eb\x07c"))

    def test_plain_escapes_markdown_and_mentions(self):
        out = plain("@team **bold** [x](y)")
        self.assertNotIn("@team", out)
        self.assertIn("\\*\\*bold\\*\\*", out)

    def test_length_cap(self):
        self.assertIn("[truncated]", fence("x" * 50, limit=10))


if __name__ == "__main__":
    unittest.main()
