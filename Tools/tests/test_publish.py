# SPDX-License-Identifier: AGPL-3.0-or-later

import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
from pathlib import Path
import sys
import tempfile
import threading
import unittest
from unittest.mock import MagicMock, patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from Tools.tests.offline_http import setUpModule
import publish_multi_request as publish
from changelog import snapshot


VERSION = "1234567890abcdef"
PUBLIC_CDN = "https://cdn.example/"
CLIENT_ZIP = b"PK\x03\x04test client"
SERVER_ZIP = b"PK\x03\x04test server with generated build.json"


def response(data=None, body=CLIENT_ZIP, size=None, status=200):
    result = MagicMock()
    result.__enter__.return_value = result
    result.json.return_value = data
    result.iter_content.side_effect = lambda chunk_size: (
        body[offset:offset + chunk_size] for offset in range(0, len(body), chunk_size)
    )
    result.headers = {"Content-Length": str(len(body) if size is None else size)}
    result.status_code = status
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

    def test_publishing_checks_every_uploaded_server_platform(self):
        with tempfile.TemporaryDirectory() as directory:
            release = Path(directory)
            (release / "SS14.Client.zip").write_bytes(CLIENT_ZIP)
            for platform in ("linux-x64", "win-x64"):
                (release / f"SS14.Server_{platform}.zip").write_bytes(SERVER_ZIP)
            self.session.get.return_value = response(manifest())
            with patch.object(publish, "RELEASE_DIR", directory), patch.object(publish, "get_engine_version", return_value="297.0.1"), patch.dict(os.environ, {"PUBLISH_TOKEN": "test"}, clear=True), patch.object(sys, "argv", [
                "publish_multi_request.py", "--version", VERSION,
            ]):
                with self.assertRaisesRegex(RuntimeError, "missing server platforms: win-x64"):
                    publish.main()
            self.assertEqual(self.session.post.call_count, 5)
            self.assertTrue(all(call.args[0].endswith("/manifest") for call in self.session.get.call_args_list))

    def test_waits_until_all_expected_platforms_are_available(self):
        complete = manifest()
        servers = complete["builds"][VERSION]["server"]
        servers["win-x64"] = {**servers["linux-x64"], "url": f"{PUBLIC_CDN}server-win.zip"}
        self.session.get.side_effect = [
            response(manifest()), response(complete), response(), response(body=SERVER_ZIP), response(body=SERVER_ZIP),
        ]
        publish.verify_publication("testing", VERSION, expected_server_platforms=["linux-x64", "win-x64"])
        self.assertEqual(self.session.get.call_count, 5)
        publish.time.sleep.assert_called_once_with(publish.VERIFY_DELAY_SECONDS)

    def test_invalid_client_and_server_hashes_are_retried(self):
        for label in ("client", "server"):
            for invalid in (None, 42, "not-a-hash"):
                with self.subTest(label=label, invalid=invalid):
                    data = manifest()
                    artifact = data["builds"][VERSION][label]
                    if label == "server":
                        artifact = artifact["linux-x64"]
                    artifact["sha256"] = invalid
                    self.session.get.reset_mock()
                    publish.time.sleep.reset_mock()
                    self.session.get.side_effect = [
                        response(data), *([response()] if label == "server" else []),
                        response(manifest()), *([response()] if label == "client" else []), response(body=SERVER_ZIP),
                    ]
                    publish.verify_publication("arcane", VERSION, expected_client_hash=hashlib.sha256(CLIENT_ZIP).hexdigest())
                    publish.time.sleep.assert_called_once_with(publish.VERIFY_DELAY_SECONDS)
                    self.assertEqual(self.session.get.call_count, 4)

    def test_late_download_failure_retries_only_the_unverified_package(self):
        self.session.get.side_effect = [
            response(manifest()), response(), response(body=SERVER_ZIP[:-1] + b"!"),
            response(manifest()), response(body=SERVER_ZIP),
        ]
        publish.verify_publication("arcane", VERSION)
        self.assertEqual([call.args[0] for call in self.session.get.call_args_list], [
            f"{PUBLIC_CDN}fork/arcane/manifest", f"{PUBLIC_CDN}client.zip", f"{PUBLIC_CDN}server.zip",
            f"{PUBLIC_CDN}fork/arcane/manifest", f"{PUBLIC_CDN}server.zip",
        ])

    def test_changed_download_identity_is_verified_again(self):
        changed_body = CLIENT_ZIP + b" updated"
        cases = [
            ("url", f"{PUBLIC_CDN}other-client.zip", CLIENT_ZIP, None),
            ("sha256", hashlib.sha256(changed_body).hexdigest(), changed_body, None),
            ("size", len(CLIENT_ZIP), CLIENT_ZIP, None),
            ("size", None, CLIENT_ZIP, "size"),
        ]
        for field, value, body, error in cases:
            with self.subTest(field=field, value=value):
                changed = manifest()
                changed["builds"][VERSION]["client"][field] = value
                self.session.get.reset_mock()
                self.session.get.side_effect = [
                    response(manifest()), response(), response(body=SERVER_ZIP[:-1] + b"!"),
                    response(changed), response(body=body), response(body=SERVER_ZIP),
                ]
                if error:
                    with self.assertRaisesRegex(RuntimeError, error):
                        publish.verify_publication("arcane", VERSION)
                else:
                    publish.verify_publication("arcane", VERSION)
                client_urls = [
                    call.args[0] for call in self.session.get.call_args_list if call.args[0].endswith("client.zip")
                ]
                self.assertEqual(client_urls, [f"{PUBLIC_CDN}client.zip", changed["builds"][VERSION]["client"]["url"]])

    def test_changed_server_platform_cannot_reuse_another_platforms_verification(self):
        previous = manifest()
        servers = previous["builds"][VERSION]["server"]
        servers["win-x64"] = {**servers["linux-x64"], "url": f"{PUBLIC_CDN}server-win.zip"}
        changed = manifest()
        changed["builds"][VERSION]["server"] = {"osx-x64": servers["linux-x64"], "win-x64": servers["win-x64"]}
        self.session.get.side_effect = [
            response(previous), response(), response(body=SERVER_ZIP), response(body=SERVER_ZIP[:-1] + b"!"),
            response(changed), response(body=SERVER_ZIP), response(body=SERVER_ZIP),
        ]
        publish.verify_publication("arcane", VERSION)
        urls = [call.args[0] for call in self.session.get.call_args_list]
        self.assertEqual(urls.count(f"{PUBLIC_CDN}client.zip"), 1)
        self.assertEqual(urls.count(f"{PUBLIC_CDN}server.zip"), 2)
        self.assertEqual(urls.count(f"{PUBLIC_CDN}server-win.zip"), 2)

    def test_manifest_change_discards_the_old_verification_even_if_the_new_download_fails(self):
        changed = manifest()
        changed["builds"][VERSION]["client"]["url"] = f"{PUBLIC_CDN}other-client.zip"
        self.session.get.side_effect = [
            response(manifest()), response(), response(body=SERVER_ZIP[:-1] + b"!"),
            response(changed), response(body=CLIENT_ZIP[:-1] + b"!"),
            response(manifest()), response(), response(body=SERVER_ZIP),
        ]
        with patch.object(publish, "VERIFY_ATTEMPTS", 3):
            publish.verify_publication("arcane", VERSION)
        urls = [call.args[0] for call in self.session.get.call_args_list]
        self.assertEqual(urls.count(f"{PUBLIC_CDN}client.zip"), 2)
        self.assertEqual(urls.count(f"{PUBLIC_CDN}other-client.zip"), 1)

    def test_public_manifest_redirect_is_not_accepted(self):
        self.session.get.return_value = response(manifest(), status=302)
        with self.assertRaisesRegex(RuntimeError, "redirected"):
            publish.verify_publication("arcane", VERSION)
        self.assertTrue(all(call.kwargs["allow_redirects"] is False for call in self.session.get.call_args_list))
        self.assertTrue(all(call.args[0].endswith("/manifest") for call in self.session.get.call_args_list))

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

    def test_download_redirect_does_not_reach_an_internal_origin(self):
        requested = []

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):
                requested.append(self.path)
                if self.path == "/client.zip":
                    self.send_response(302)
                    self.send_header("Location", f"http://127.0.0.1:{self.server.server_port}/private.zip")
                    self.end_headers()
                else:
                    self.send_response(200)
                    self.send_header("Content-Length", str(len(CLIENT_ZIP)))
                    self.end_headers()
                    self.wfile.write(CLIENT_ZIP)

            def log_message(self, *args):
                pass

        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True)
        thread.start()
        try:
            public_url = f"http://localhost:{server.server_port}/"
            with patch.object(publish, "PUBLIC_CDN_URL", public_url), publish.requests.sessions.Session() as session:
                session.trust_env = False
                artifact = {"url": public_url + "client.zip", "sha256": hashlib.sha256(CLIENT_ZIP).hexdigest()}
                with self.assertRaisesRegex(ValueError, "redirected"):
                    publish.verify_download(session, artifact, "client")
            self.assertEqual(requested, ["/client.zip"])
        finally:
            server.shutdown()
            server.server_close()
            thread.join(timeout=2)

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

    def test_verify_only_preserves_the_required_production_platform(self):
        data = manifest()
        servers = data["builds"][VERSION]["server"]
        servers["win-x64"] = servers.pop("linux-x64")
        self.session.get.return_value = response(data)
        with patch.dict(os.environ, {}, clear=True), patch.object(sys, "argv", [
            "publish_multi_request.py", "--verify-only", "--version", VERSION, "--server-platform", "linux-x64",
        ]), patch.object(publish, "publish") as upload:
            with self.assertRaisesRegex(RuntimeError, "missing server platforms: linux-x64"):
                publish.main()
            upload.assert_not_called()
        self.session.post.assert_not_called()
        self.assertTrue(all(call.args[0].endswith("/manifest") for call in self.session.get.call_args_list))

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

    def test_publishing_uses_the_saved_hash_without_rehashing_and_keeps_upload_credentials_separate(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            release = root / "release"
            release.mkdir()
            client = release / "SS14.Client.zip"
            client.write_bytes(CLIENT_ZIP)
            (release / "SS14.Server_linux-x64.zip").write_bytes(SERVER_ZIP)
            saved_hash = root / "client-sha256.txt"
            saved_hash.write_text(hashlib.sha256(CLIENT_ZIP).hexdigest() + "\n")
            upload = MagicMock()
            upload.__enter__.return_value = upload
            self.session.get.side_effect = [response(manifest()), response(), response(body=SERVER_ZIP)]
            with patch.object(publish, "RELEASE_DIR", str(release)), patch.object(publish, "get_engine_version", return_value="297.0.1"), patch.dict(os.environ, {"PUBLISH_TOKEN": "test"}, clear=True), patch.object(sys, "argv", [
                "publish_multi_request.py", "--version", VERSION, "--client-sha256-file", str(saved_hash),
            ]), patch.object(publish.requests, "Session", side_effect=[upload, self.session]), patch("builtins.open", wraps=open) as opened:
                publish.main()
            self.assertEqual([call.args for call in opened.call_args_list if Path(call.args[0]) == client], [(str(client), "rb")])
            self.assertEqual(upload.post.call_count, 4)
            upload.headers.update.assert_called_once_with({"Authorization": "Bearer test"})
            self.session.headers.update.assert_called_once_with({"Cache-Control": "no-cache"})
            self.session.post.assert_not_called()

    def test_saved_client_hash_is_not_replaced_by_the_local_package_hash(self):
        with tempfile.TemporaryDirectory() as directory:
            client = Path(directory) / "client.zip"
            client.write_bytes(CLIENT_ZIP)
            self.session.get.return_value = response(manifest())
            with self.assertRaisesRegex(RuntimeError, "client hash"):
                publish.verify_publication("arcane", VERSION, str(client), expected_client_hash="A" * 64)
            self.assertTrue(all(call.args[0].endswith("/manifest") for call in self.session.get.call_args_list))

    def test_invalid_saved_hash_fails_before_upload_or_verification(self):
        with tempfile.TemporaryDirectory() as directory:
            saved_hash = Path(directory) / "client-sha256.txt"
            for verify_only in (False, True):
                for value in ("", "g" * 64, "a" * 63, "a" * 64 + "\n" + "b" * 64):
                    with self.subTest(verify_only=verify_only, value=value):
                        saved_hash.write_text(value)
                        with patch.object(sys, "argv", [
                            "publish_multi_request.py", "--version", VERSION, "--client-sha256-file", str(saved_hash),
                            *(["--verify-only"] if verify_only else []),
                        ]), patch.object(sys, "stderr") as stderr:
                            with self.assertRaises(SystemExit) as error:
                                publish.main()
                        self.assertEqual(error.exception.code, 2)
                        self.assertIn("The saved client SHA256 is invalid", "".join(call.args[0] for call in stderr.write.call_args_list))
            self.session.get.assert_not_called()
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
        self.session.get.assert_called_once_with(f"{PUBLIC_CDN}fork/testing/manifest", timeout=(10, 30), allow_redirects=False)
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


class PackagedSnapshotTests(unittest.TestCase):
    JOURNAL = b"Name: Arcane\nEntries: []\n"

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.journal_dir = self.root / "Resources" / "Changelog"
        self.journal_dir.mkdir(parents=True)
        self.package = self.root / "client.zip"
        self.output = self.root / "snapshot"
        patcher = patch.object(snapshot, "REPOSITORY_ROOT", self.root)
        patcher.start()
        self.addCleanup(patcher.stop)

    def write_package(self, members):
        with zipfile.ZipFile(self.package, "w") as package:
            for name, stream in members.items():
                package.writestr(name, stream)

    def save_snapshot(self, source):
        snapshot.main([
            "--file", str(source), "--client-package", str(self.package), "--output-dir", str(self.output),
        ])

    def test_saves_zip_contents_and_hash_after_packaging_text_normalization(self):
        source = self.journal_dir / "ArcaneChangelog.yml"
        source.write_bytes(b"\xef\xbb\xbfName: Arcane\r\nEntries: []")
        self.write_package({"Changelog/ArcaneChangelog.yml": self.JOURNAL})
        self.save_snapshot(source)
        self.assertEqual((self.output / "ArcaneChangelog.yml").read_bytes(), self.JOURNAL)
        self.assertEqual(
            (self.output / "client-sha256.txt").read_text(encoding="utf-8"),
            hashlib.sha256(self.package.read_bytes()).hexdigest() + "\n",
        )
        self.assertTrue(source.read_bytes().startswith(b"\xef\xbb\xbf"))

    def test_alternative_root_names_remain_supported(self):
        for filename, stream in (("Custom.yml", self.JOURNAL), ("Arcane.yml", b"Entries: []\n")):
            with self.subTest(filename=filename):
                source = self.journal_dir / filename
                source.write_bytes(stream)
                snapshot.main(["--file", str(source), "--validate-only"])
                self.write_package({f"Changelog/{filename}": stream})
                self.save_snapshot(source)
                self.assertEqual((self.output / "ArcaneChangelog.yml").read_bytes(), stream)
                source.unlink()

    def test_nonclient_paths_are_rejected_before_packaging(self):
        for relative in ("Resources/Changelog/Custom/Arcane.yml", "Resources/Changelog/Arcane.yaml", "Elsewhere/Arcane.yml"):
            with self.subTest(path=relative):
                source = self.root / relative
                source.parent.mkdir(parents=True, exist_ok=True)
                source.write_bytes(self.JOURNAL)
                with self.assertRaisesRegex(ValueError, "directly inside Resources/Changelog"):
                    snapshot.main(["--file", relative, "--validate-only"])
                self.assertFalse(self.output.exists())

    def test_nonmain_and_duplicate_main_journals_are_rejected_before_packaging(self):
        source = self.journal_dir / "Custom.yml"
        source.write_bytes(b"Name: Other\nEntries: []\n")
        with self.assertRaisesRegex(ValueError, "Exactly one main changelog"):
            snapshot.main(["--file", str(source), "--validate-only"])
        source.write_bytes(self.JOURNAL)
        (self.journal_dir / "ArcaneChangelog.yml").write_bytes(self.JOURNAL)
        with self.assertRaisesRegex(ValueError, "Exactly one main changelog"):
            snapshot.main(["--file", str(source), "--validate-only"])

    def test_admin_only_main_journal_is_rejected_before_packaging(self):
        for filename, header in (("ArcaneChangelog.yml", b"Name: Arcane\n"), ("Arcane.yml", b"")):
            for admin_only in (b"true", b'" true "'):
                with self.subTest(filename=filename, admin_only=admin_only):
                    source = self.journal_dir / filename
                    source.write_bytes(header + b"AdminOnly: " + admin_only + b"\nEntries: []\n")
                    with self.assertRaisesRegex(ValueError, "visible to all players"):
                        snapshot.main(["--file", str(source), "--validate-only"])
                    self.assertFalse(self.output.exists())
                    source.unlink()

    def test_admin_only_main_journal_in_the_package_is_rejected(self):
        source = self.journal_dir / "ArcaneChangelog.yml"
        source.write_bytes(self.JOURNAL)
        self.write_package({"Changelog/ArcaneChangelog.yml": b"Name: Arcane\nAdminOnly: true\nEntries: []\n"})
        with self.assertRaisesRegex(ValueError, "visible to all players"):
            self.save_snapshot(source)
        self.assertFalse(self.output.exists())

    def test_other_admin_journals_and_explicitly_public_main_journal_remain_supported(self):
        source = self.journal_dir / "ArcaneChangelog.yml"
        admin = b"Name: Admin\nAdminOnly: true\nEntries: []\n"
        (self.journal_dir / "Admin.yml").write_bytes(admin)
        for value in (b"false", b'"false"'):
            with self.subTest(admin_only=value):
                stream = b"Name: Arcane\nAdminOnly: " + value + b"\nEntries: []\n"
                source.write_bytes(stream)
                snapshot.main(["--file", str(source), "--validate-only"])
                self.write_package({"Changelog/ArcaneChangelog.yml": stream, "Changelog/Admin.yml": admin})
                self.save_snapshot(source)
                self.assertEqual((self.output / "ArcaneChangelog.yml").read_bytes(), stream)

    def test_missing_changed_or_duplicate_packaged_journal_cannot_be_saved(self):
        source = self.journal_dir / "ArcaneChangelog.yml"
        source.write_bytes(self.JOURNAL)
        cases = [
            ({}, "does not contain"),
            ({"Changelog/ArcaneChangelog.yml": b"Name: Arcane\nEntries:\n- id: 2\n"}, "does not match"),
            ({"Changelog/ArcaneChangelog.yml": b"Name: Other\nEntries: []\n"}, "Exactly one"),
            ({"Changelog/ArcaneChangelog.yml": self.JOURNAL, "Changelog/Other.yml": self.JOURNAL}, "Exactly one"),
        ]
        for members, message in cases:
            with self.subTest(members=list(members), message=message):
                self.write_package(members)
                with self.assertRaisesRegex(ValueError, message):
                    self.save_snapshot(source)
                self.assertFalse(self.output.exists())


class PublicationWorkflowTests(unittest.TestCase):
    def load_workflow(self, name):
        path = Path(__file__).resolve().parents[2] / ".github" / "workflows" / name
        return snapshot.yaml.load(path.read_text(encoding="utf-8"), Loader=snapshot.yaml.BaseLoader)

    def test_normal_publish_forms_have_no_recovery_inputs(self):
        for name in ("publish.yml", "publish-with-changelog.yml"):
            with self.subTest(workflow=name):
                workflow = self.load_workflow(name)
                self.assertFalse(workflow["on"]["workflow_dispatch"])

    def test_recovery_passes_every_input_to_the_shared_publication_process(self):
        recovery = self.load_workflow("recover-changelog.yml")
        normal = self.load_workflow("publish-with-changelog.yml")
        job = recovery["jobs"]["recover"]
        self.assertEqual(job["uses"], "./.github/workflows/publish-with-changelog.yml")
        inputs = recovery["on"]["workflow_dispatch"]["inputs"]
        self.assertEqual(set(inputs), set(normal["on"]["workflow_call"]["inputs"]))
        self.assertEqual(set(inputs), set(job["with"]))
        self.assertEqual(inputs["reuse_published_version"]["default"], "true")
        for key in inputs:
            self.assertEqual(job["with"][key], "${{ inputs." + key + " }}")
        self.assertEqual(job["secrets"], "inherit")

    def test_both_publishers_reuse_the_sdk_and_install_to_a_writable_directory(self):
        for name in ("publish.yml", "publish-with-changelog.yml"):
            with self.subTest(workflow=name):
                steps = self.load_workflow(name)["jobs"]["build"]["steps"]
                check = next(step for step in steps if step.get("id") == "check-dotnet")
                setup = next(step for step in steps if step.get("uses", "").startswith("actions/setup-dotnet@"))
                restore = next(step for step in steps if step.get("run") == "dotnet restore")
                self.assertLess(steps.index(check), steps.index(setup))
                self.assertLess(steps.index(setup), steps.index(restore))
                self.assertIn("steps.check-dotnet.outputs.installed != 'true'", setup["if"])
                self.assertEqual(setup["env"]["DOTNET_INSTALL_DIR"], "${{ runner.temp }}/dotnet")


if __name__ == "__main__":
    unittest.main()
