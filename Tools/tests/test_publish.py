# SPDX-License-Identifier: AGPL-3.0-or-later

import hashlib
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, patch
from urllib.parse import parse_qs, urlparse

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import actions_changelogs_since_last_run as changelog
import publish_multi_request as publish


VERSION = "1234567890abcdef"
PUBLIC_CDN = "https://cdn.example/"


def response(data=None, prefix=b"PK\x03\x04", size=100):
    result = MagicMock()
    result.__enter__.return_value = result
    result.json.return_value = data
    result.iter_content.return_value = iter([prefix])
    result.headers = {"Content-Length": str(size)}
    return result


def manifest(client_hash="A" * 64):
    return {"builds": {VERSION: {
        "client": {"url": f"{PUBLIC_CDN}client.zip", "sha256": client_hash},
        "server": {"linux-x64": {"url": f"{PUBLIC_CDN}server.zip", "sha256": "B" * 64, "size": 100}},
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
        self.session.get.side_effect = [response({"builds": {}}), response(manifest()), response(), response()]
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
            client.write_bytes(b"PK\x03\x04test client")
            expected = hashlib.sha256(client.read_bytes()).hexdigest()
            self.session.get.side_effect = [response(manifest(expected)), response(), response()]
            publish.verify_publication("arcane", VERSION, str(client))

            self.session.get.side_effect = None
            self.session.get.return_value = response(manifest())
            with self.assertRaisesRegex(RuntimeError, "client hash"):
                publish.verify_publication("arcane", VERSION, str(client))

    def test_download_errors_are_not_accepted_as_zip_files(self):
        artifact = manifest()["builds"][VERSION]["server"]["linux-x64"]
        for prefix, size, message in [(b"<htm", 100, "ZIP"), (b"PK\x03\x04", 101, "size")]:
            with self.subTest(message=message):
                self.session.get.return_value = response(prefix=prefix, size=size)
                with self.assertRaisesRegex(ValueError, message):
                    publish.verify_download(self.session, artifact, "server")

    def test_internal_download_url_is_rejected(self):
        artifact = {"url": "http://127.0.0.1:8080/client.zip", "sha256": "A" * 64}
        with self.assertRaisesRegex(ValueError, "public CDN"):
            publish.verify_download(self.session, artifact, "client")
        self.session.get.assert_not_called()

    def test_verify_only_needs_no_token_and_does_not_publish(self):
        with patch.dict(os.environ, {}, clear=True), patch.object(sys, "argv", [
            "publish_multi_request.py", "--verify-only", "--version", VERSION, "--fork-id", "testing",
        ]), patch.object(publish, "publish") as upload, patch.object(publish, "verify_publication") as verify:
            publish.main()
            upload.assert_not_called()
            verify.assert_called_once_with("testing", VERSION)

    def test_explicit_fork_id_controls_all_upload_routes(self):
        with patch.object(publish, "get_engine_version", return_value="297.0.1"):
            publish.publish(self.session, "testing", VERSION, [])
        urls = [call.args[0] for call in self.session.post.call_args_list]
        self.assertEqual(urls, [
            f"{publish.ROBUST_CDN_URL}fork/testing/publish/start",
            f"{publish.ROBUST_CDN_URL}fork/testing/publish/finish",
        ])


class DiscordPublicationTests(unittest.TestCase):
    def test_webhook_waits_for_confirmation_and_preserves_thread(self):
        with patch.object(changelog, "DISCORD_WEBHOOK_URL", "https://discord.example/webhook?thread_id=123&wait=false"):
            for components in (False, True):
                query = parse_qs(urlparse(changelog.discord_webhook_url(components)).query)
                self.assertEqual(query["wait"], ["true"])
                self.assertEqual(query["thread_id"], ["123"])
                self.assertEqual(query.get("with_components"), ["true"] if components else None)

    def test_successful_http_without_message_confirmation_fails(self):
        session = MagicMock()
        result = response({})
        result.status_code = 200
        session.post.return_value = result
        with patch.object(changelog, "DISCORD_WEBHOOK_URL", "https://discord.example/webhook"):
            with self.assertRaisesRegex(RuntimeError, "message ID"):
                changelog.send_discord_payload(session, {"content": "test"})
            session.post.assert_called_once()
            result.json.return_value = {"id": "123456789"}
            changelog.send_discord_payload(session, {"content": "test"})

    def test_missing_webhook_is_an_error(self):
        with patch.object(changelog, "DISCORD_WEBHOOK_URL", None):
            with self.assertRaisesRegex(RuntimeError, "CHANGELOG_DISCORD_WEBHOOK"):
                changelog.main()

    def test_baseline_query_is_limited_to_current_branch(self):
        session = MagicMock()
        session.get.return_value = response({"workflow_runs": []})
        changelog.get_past_runs(session, "https://api.github.com/workflow", "2026-12-14T00:00:00Z", "master")
        self.assertEqual(session.get.call_args.kwargs["params"]["branch"], "master")

    def test_publish_notification_does_not_claim_server_is_updated(self):
        with patch.object(changelog, "send_discord_payload") as send:
            changelog.send_publish_notification(MagicMock())
        embed = send.call_args.args[1]["embeds"][0]
        self.assertEqual(embed["title"], "✅ Сборка опубликована")
        self.assertIn("CDN", embed["description"])


if __name__ == "__main__":
    unittest.main()
