from __future__ import annotations

import importlib.util
import io
import unittest
from email.message import Message
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('egress_framing_fixture', ROOT / 'testing/security-egress/fixture.py')
assert spec and spec.loader
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)


class FixtureRequestFramingTests(unittest.TestCase):
    def read(self, headers: dict[str, str], body: bytes, maximum: int = 1024):
        handler = fixture.JsonHandler.__new__(fixture.JsonHandler)
        handler.headers = Message()
        for key, value in headers.items():
            handler.headers[key] = value
        handler.rfile = io.BytesIO(body)
        return handler.read_json(maximum)

    def test_content_length_json(self):
        self.assertEqual({'audience': 'settings'}, self.read({'Content-Length': '23'}, b'{"audience":"settings"} '))

    def test_streaming_identity_json_with_chunk_extension(self):
        self.assertEqual({'audience': 'settings'}, self.read({'Transfer-Encoding': 'chunked'}, b'5;test=yes\r\n{"aud\r\n12\r\nience":"settings"}\r\n0\r\n\r\n'))

    def test_chunked_over_limit_rejected_before_body_read(self):
        with self.assertRaisesRegex(ValueError, 'request size'):
            self.read({'Transfer-Encoding': 'chunked'}, b'1000000\r\n', maximum=32)

    def test_ambiguous_framing_rejected(self):
        with self.assertRaisesRegex(ValueError, 'ambiguous'):
            self.read({'Transfer-Encoding': 'chunked', 'Content-Length': '2'}, b'2\r\n{}\r\n0\r\n\r\n')

    def test_truncated_chunk_rejected(self):
        with self.assertRaisesRegex(ValueError, 'truncated'):
            self.read({'Transfer-Encoding': 'chunked'}, b'4\r\n{}')

    def test_truncated_length_rejected(self):
        with self.assertRaisesRegex(ValueError, 'truncated'):
            self.read({'Content-Length': '10'}, b'{}')

    def test_non_object_json_rejected(self):
        with self.assertRaisesRegex(ValueError, 'object'):
            self.read({'Transfer-Encoding': 'chunked'}, b'2\r\n[]\r\n0\r\n\r\n')

    def test_oversize_size_line_rejected(self):
        with self.assertRaisesRegex(ValueError, 'size line'):
            self.read({'Transfer-Encoding': 'chunked'}, b'a' * 128)


if __name__ == '__main__':
    unittest.main()
