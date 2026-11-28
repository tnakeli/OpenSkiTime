"""Tests for the tutorial video publisher that need no network, OAuth client or token."""
import contextlib
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tutorial-video'))
import publish  # noqa: E402
import youtube  # noqa: E402  (scripts/social, put on the path by publish)


class PublishStateTests(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.output = Path(self.folder.name)
        self.video = self.output / 'OpenSkiTime-live-page-en.mp4'
        self.video.write_bytes(b'first rendering')
        self.video.with_suffix('.srt').write_text('1\n00:00:00,000 --> 00:00:01,000\nHello\n', encoding='utf-8')
        self.state_file = self.output / 'OpenSkiTime-live-page-en.youtube.json'
        self.network = mock.patch.multiple(youtube, access_token=mock.Mock(return_value='token'),
                                           upload_video=mock.Mock(return_value={'id': 'NEW', 'status': {'privacyStatus': 'unlisted'}}),
                                           call=mock.Mock(return_value={'items': []}))
        self.network.start()
        self.addCleanup(self.network.stop)

    def publish(self):
        with contextlib.redirect_stdout(io.StringIO()):
            return publish.main(['live-page', '--language', 'en', '--output', str(self.output), '--privacy', 'unlisted', '--yes'])

    def state(self):
        return json.loads(self.state_file.read_text(encoding='utf-8'))

    def test_upload_saves_the_fingerprint_of_the_uploaded_file(self):
        self.assertEqual(self.publish(), 0)
        self.assertEqual(self.state(), {'video': 'NEW', 'sha256': publish.file_digest(self.video), 'captions': 'en'})
        youtube.upload_video.assert_called_once()

    def test_same_rendering_is_not_uploaded_again(self):
        self.publish()
        youtube.upload_video.reset_mock()
        self.assertEqual(self.publish(), 0)
        youtube.upload_video.assert_not_called()

    def test_a_new_rendering_is_refused_before_anything_reaches_youtube(self):
        self.state_file.write_text(json.dumps({'video': 'OLD', 'sha256': publish.file_digest(self.video)}), encoding='utf-8')
        self.video.write_bytes(b'second rendering')
        with self.assertRaisesRegex(youtube.YouTubeError, 'changed after it was uploaded.*OLD'):
            self.publish()
        youtube.upload_video.assert_not_called()
        youtube.call.assert_not_called()
        self.assertEqual(self.state()['video'], 'OLD')

    def test_state_without_a_fingerprint_is_kept(self):
        self.state_file.write_text(json.dumps({'video': 'OLD', 'captions': 'en'}), encoding='utf-8')
        self.assertEqual(self.publish(), 0)
        youtube.upload_video.assert_not_called()
        self.assertEqual(self.state(), {'video': 'OLD', 'captions': 'en'})


if __name__ == '__main__':
    unittest.main()
