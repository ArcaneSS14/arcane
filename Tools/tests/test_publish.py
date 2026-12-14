# SPDX-License-Identifier: AGPL-3.0-or-later

import hashlib
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import publish_multi_request as publish


VERSION = "1234567890abcdef"
PUBLIC_CDN = "https://cdn.example/"
CLIENT_ZIP = b"PK\x03\x04test client"
SERVER_ZIP = b"PK\x03\x04test server with generated build.json"


def response(data=None, body=CLIENT_ZIP, size=None):
    result = MagicMock()
    result.__enter__.return_value = result
    result.json.return_value = data
    result.iter_content.side_effect = lambda chunk_size: (
        body[offset:offset + chunk_size] for offset in range(0, len(body), chunk_size)
    )
    result.headers = {"Content-Length": str(len(body) if size is None else size)}
    return result


def manifest(client_hash=None):
    return {"builds": {VERSION: {
        "client": {
            "url": f"{PUBLIC_CDN}client.zip",
            "sha256": client_hash or hashlib.sha256(CLIENT_ZIP).hexdigest(),
        },
        "server": {"linux-x64": {
            "url": f"{PUBLIC_CDN}server.zip",
            "sha256": hashlib.sha256(SERVER_ZIP).hexdigest(),
            "size": len(SERVER_ZIP),
        }},
    }}}


class PublicCdnTests(unittest.TestCase):
    def setUp(self):
        self.session = MagicMock()
        self.session.__enter__.return_value = self.session
        for patcher in (
            patch.object(publish.requests, "Session", return_value=self.session),
            patch.object(publish, "PUBLIC_CDN_URL", PUBLIC_CDN),
            patch.object(publish, "VERIFY_ATTEMPTS", 2),
            patch.object(publish.time, "sleep"),
        ):
            patcher.start()
            self.addCleanup(patcher.stop)

    def test_waits_for_async_ingestion_and_uses_unauthenticated_get(self):
        self.session.get.side_effect = [
            response({"builds": {}}), response(manifest()), response(), response(body=SERVER_ZIP),
        ]
        publish.verify_publication("arcane", VERSION)
        self.session.post.assert_not_called()
        self.session.head.assert_not_called()
        self.session.headers.update.assert_called_once_with({"Cache-Control": "no-cache"})
        self.assertEqual(self.session.get.call_count, 4)

    def test_missing_version_fails_instead_of_reporting_upload_success(self):
        self.session.get.return_value = response({"builds": {"old": {}}})
        with self.assertRaisesRegex(RuntimeError, "not available"):
            publish.verify_publication("arcane", VERSION)

    def test_missing_server_fails(self):
        data = manifest()
        data["builds"][VERSION]["server"] = {}
        self.session.get.return_value = response(data)
        with self.assertRaisesRegex(RuntimeError, "client and server"):
            publish.verify_publication("arcane", VERSION)

    def test_local_client_hash_is_checked_but_server_is_cdn_generated(self):
        with tempfile.TemporaryDirectory() as directory:
            client = Path(directory) / "client.zip"
            client.write_bytes(CLIENT_ZIP)
            expected = hashlib.sha256(client.read_bytes()).hexdigest()
            self.session.get.side_effect = [
                response(manifest(expected)), response(), response(body=SERVER_ZIP),
            ]
            publish.verify_publication("arcane", VERSION, str(client))

            self.session.get.side_effect = None
            self.session.get.return_value = response(manifest("A" * 64))
            with self.assertRaisesRegex(RuntimeError, "client hash"):
                publish.verify_publication("arcane", VERSION, str(client))

    def test_download_errors_are_not_accepted_as_zip_files(self):
        artifact = manifest()["builds"][VERSION]["server"]["linux-x64"]
        for body, message in [(b"<html>", "ZIP"), (SERVER_ZIP[:-1], "size")]:
            with self.subTest(message=message):
                self.session.get.return_value = response(body=body, size=len(SERVER_ZIP))
                with self.assertRaisesRegex(ValueError, message):
                    publish.verify_download(self.session, artifact, "server")

    def test_complete_download_is_verified_across_chunks_without_content_length(self):
        artifact = manifest()["builds"][VERSION]["client"]
        result = response()
        result.headers = {}
        result.iter_content.side_effect = None
        result.iter_content.return_value = iter([b"P", b"K\x03", b"\x04", b"", CLIENT_ZIP[4:]])
        self.session.get.return_value = result

        publish.verify_download(self.session, artifact, "client")

    def test_download_with_wrong_sha256_is_rejected(self):
        artifact = manifest()["builds"][VERSION]["client"]
        self.session.get.return_value = response(body=CLIENT_ZIP[:-1] + b"!")
        with self.assertRaisesRegex(ValueError, "SHA256"):
            publish.verify_download(self.session, artifact, "client")

    def test_interrupted_download_is_retried_and_fails(self):
        def interrupted_content(chunk_size):
            yield b"PK\x03\x04"
            raise publish.requests.exceptions.ChunkedEncodingError("Response ended prematurely")

        downloads = [response(), response()]
        for result in downloads:
            result.iter_content.side_effect = interrupted_content
        pending_downloads = iter(downloads)

        def get_response(url, **kwargs):
            if url.endswith("/manifest"):
                return response(manifest())
            if url.endswith("/client.zip"):
                return next(pending_downloads)
            return response(body=SERVER_ZIP)

        self.session.get.side_effect = get_response

        with self.assertRaisesRegex(RuntimeError, "Response ended prematurely"):
            publish.verify_publication("arcane", VERSION)
        self.assertEqual(self.session.get.call_count, 4)
        publish.time.sleep.assert_called_once_with(publish.VERIFY_DELAY_SECONDS)
        for result in downloads:
            result.__exit__.assert_called_once()

    def test_internal_download_url_is_rejected(self):
        artifact = {"url": "http://127.0.0.1:8080/client.zip", "sha256": "A" * 64}
        with self.assertRaisesRegex(ValueError, "public CDN"):
            publish.verify_download(self.session, artifact, "client")
        self.session.get.assert_not_called()

    def test_verify_only_needs_no_token_and_does_not_publish(self):
        self.session.get.side_effect = [response(manifest()), response(), response(body=SERVER_ZIP)]
        with patch.dict(os.environ, {}, clear=True), patch.object(sys, "argv", [
            "publish_multi_request.py", "--verify-only", "--version", VERSION, "--fork-id", "testing",
        ]), patch.object(publish, "publish") as upload:
            publish.main()
            upload.assert_not_called()
        self.session.post.assert_not_called()
        self.session.headers.update.assert_called_once_with({"Cache-Control": "no-cache"})
        self.assertEqual(self.session.get.call_args_list[0].args[0], f"{PUBLIC_CDN}fork/testing/manifest")

    def test_reuse_requires_the_client_saved_with_the_changelog_snapshot(self):
        with tempfile.TemporaryDirectory() as directory:
            saved_hash = Path(directory) / "client-sha256.txt"
            saved_hash.write_text(hashlib.sha256(CLIENT_ZIP).hexdigest() + "\n")
            with patch.dict(os.environ, {}, clear=True), patch.object(sys, "argv", [
                "publish_multi_request.py", "--verify-only", "--version", VERSION,
                "--client-sha256-file", str(saved_hash),
            ]), patch.object(publish, "publish") as upload:
                # The same commit can be rebuilt after a missing CL is recovered.
                self.session.get.return_value = response(manifest("A" * 64))
                with self.assertRaisesRegex(RuntimeError, "client hash"):
                    publish.main()
                self.assertTrue(all(call.args[0].endswith("/manifest") for call in self.session.get.call_args_list))

                self.session.get.side_effect = [response(manifest()), response(), response(body=SERVER_ZIP)]
                publish.main()
                upload.assert_not_called()
                self.session.post.assert_not_called()

    def test_explicit_fork_id_controls_all_upload_routes(self):
        with patch.object(publish, "get_engine_version", return_value="297.0.1"):
            publish.publish(self.session, "testing", VERSION, [])
        urls = [call.args[0] for call in self.session.post.call_args_list]
        self.assertEqual(urls, [
            f"{publish.ROBUST_CDN_URL}fork/testing/publish/start",
            f"{publish.ROBUST_CDN_URL}fork/testing/publish/finish",
        ])

    def test_recovery_hash_uses_only_the_public_manifest_without_upload_credentials(self):
        self.session.get.return_value = response(manifest())
        with patch.dict(os.environ, {}, clear=True):
            actual = publish.get_public_client_hash(VERSION, "testing")
        self.assertEqual(actual, hashlib.sha256(CLIENT_ZIP).hexdigest().upper())
        self.session.get.assert_called_once_with(f"{PUBLIC_CDN}fork/testing/manifest", timeout=(10, 30))
        self.session.headers.update.assert_called_once_with({"Cache-Control": "no-cache"})
        self.session.post.assert_not_called()

    def test_recovery_hash_rejects_missing_versions_and_invalid_hashes(self):
        invalid_hash = manifest()
        invalid_hash["builds"][VERSION]["client"]["sha256"] = None
        for data in ({"builds": {}}, invalid_hash):
            with self.subTest(data=data):
                self.session.get.return_value = response(data)
                with self.assertRaisesRegex(RuntimeError, "client SHA256"):
                    publish.get_public_client_hash(VERSION)


if __name__ == "__main__":
    unittest.main()
