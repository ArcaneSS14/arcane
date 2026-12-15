# SPDX-License-Identifier: AGPL-3.0-or-later

"""Offline boundary checks; never send messages to a live webhook."""
import importlib
from pathlib import Path
import sys
import unittest
import tempfile
import json
import io
import os
import zipfile
from unittest.mock import Mock, MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
with patch.dict(os.environ, {}, clear=True):
    publisher = importlib.import_module("actions_changelogs_since_last_run")
from changelog.discord import render_entry, text_length, link_fallback, escape_text
from changelog.delivery import DeliveryState, RejectedDelivery, read_artifact as read_delivery_artifact
from changelog import delivery
from Tools.tests.offline_http import setUpModule


def response(status=200, data=None, links=None):
    result = Mock(status_code=status, links=links or {})
    result.json.return_value = data if data is not None else {"id": "123"}
    return result


def archive_response(members):
    stream = io.BytesIO()
    with zipfile.ZipFile(stream, "w") as archive:
        for filename, contents in members.items():
            archive.writestr(filename, contents)
    result = MagicMock(status_code=200)
    result.__enter__.return_value = result
    result.iter_content.return_value = [stream.getvalue()]
    return result


def entry(**changes):
    return {"id": 1, "author": "Автор", "url": "https://github.com/ArcaneSS14/arcane/pull/42",
            "time": "2026-11-04T10:00:00+00:00", "changes": [{"type": "Fix", "message": "Исправлена ошибка."}], **changes}


class DiscordChangelogTest(unittest.TestCase):
    def test_russian_card_preserves_author_pr_and_category(self):
        card, = render_entry(entry())
        text = "\n".join(c.get("content", "") for c in card["components"][0]["components"])
        for expected in ("Автор", "PR #42", "Исправлено", "Исправлена ошибка."):
            self.assertIn(expected, text)
        self.assertEqual(card["allowed_mentions"], {"parse": []})
        self.assertNotIn("content", card)
        self.assertNotIn("embeds", card)

    def test_long_unicode_changes_are_preserved_and_gallery_is_paginated(self):
        message = "Ж😀" * 6000
        media = [f"https://example.org/{i}.png" for i in range(23)]
        cards = list(render_entry(entry(changes=[{"type": "Add", "message": message}], media=media)))
        rendered = ""
        seen_media = []
        for card in cards:
            components = card["components"][0]["components"]
            text = "".join(c.get("content", "") for c in components)
            self.assertLessEqual(text_length(text), 4000)
            if components[2]["type"] == 10 and not components[2]["content"].startswith("-#"):
                rendered += components[2]["content"]
            for component in components:
                if component["type"] == 12:
                    self.assertLessEqual(len(component["items"]), 10)
                    seen_media.extend(item["media"]["url"] for item in component["items"])
        self.assertEqual(rendered, "### 🆕 Добавлено\n• " + message)
        self.assertEqual(seen_media, media)

    def test_media_fallback_keeps_all_links_and_text(self):
        links = ["https://example.org/" + "x" * 1850 + str(i) for i in range(10)]
        card, = render_entry(entry(media=links))
        fallbacks = link_fallback(card)
        text = "\n".join(c.get("content", "") for p in fallbacks for c in p["components"][0]["components"])
        self.assertIn("Исправлена ошибка.", text)
        for link in links:
            self.assertIn(link, text)
        for p in fallbacks:
            self.assertLessEqual(sum(text_length(c.get("content", "")) for c in p["components"][0]["components"]), 4000)

    def test_media_fallback_never_splits_an_individual_url(self):
        links = ["https://example.org/" + "a" * 1180, "https://example.org/" + "b" * 1880]
        fallbacks = link_fallback(next(render_entry(entry(media=links))))
        texts = ["\n".join(c.get("content", "") for c in p["components"][0]["components"]) for p in fallbacks]
        for url in links:
            self.assertTrue(any(f"<{url}>" in text for text in texts))
        self.assertTrue(all(text_length(text) <= 4000 for text in texts))

    def test_long_escaped_author_list_is_preserved_across_pages(self):
        author = "😀Имя_*@Автор[1], " * 1500 + "ПоследнийАвтор"
        cards = list(render_entry(entry(author=author)))
        body = "".join(card["components"][0]["components"][2]["content"] for card in cards)
        self.assertIn(escape_text(author), body)
        for card in cards:
            self.assertLessEqual(sum(text_length(c.get("content", "")) for c in card["components"][0]["components"]), 4000)



    @patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token?thread_id=456")
    def test_rejected_gallery_falls_back_and_preserves_thread(self):
        card, = render_entry(entry(media=["https://example.org/a.png"]))
        session = Mock()
        session.post.side_effect = [response(400), response(), response()]
        with tempfile.TemporaryDirectory() as directory:
            DeliveryState(Path(directory) / "delivery.json").deliver(card, lambda p: publisher.send_discord_payload(session, p))
        self.assertEqual(session.post.call_count, 3)
        target = session.post.call_args.args[0]
        self.assertIn("thread_id=456", target)
        self.assertIn("wait=true", target)
        self.assertIn("with_components=true", target)

    @patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token")
    def test_timeout_is_not_retried_and_does_not_expose_webhook(self):
        session = Mock()
        session.post.side_effect = publisher.requests.Timeout("test-token")
        with self.assertRaises(RuntimeError) as result:
            publisher.send_discord_payload(session, next(render_entry(entry())))
        self.assertEqual(session.post.call_count, 1)
        self.assertNotIn("test-token", str(result.exception))

    @patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token")
    @patch.object(publisher, "DISCORD_MAX_RETRIES", 1)
    @patch.object(publisher.time, "sleep")
    def test_explicit_rate_limit_is_retried(self, sleep):
        session = Mock()
        session.post.side_effect = [response(429, {"retry_after": 0.1}), response()]
        publisher.send_discord_payload(session, next(render_entry(entry())))
        self.assertEqual(session.post.call_count, 2)
        sleep.assert_called_once_with(0.1)

    def test_confirmed_delivery_is_skipped_after_restoring_receipts(self):
        payload = next(render_entry(entry()))
        send = Mock(return_value={"message_id": "123"})
        with tempfile.TemporaryDirectory() as directory:
            filename = Path(directory) / "delivery.json"
            first = DeliveryState(filename)
            first.deliver(payload, send)
            restored = DeliveryState(filename)
            restored.absorb(json.loads(filename.read_text(encoding="utf-8")))
            restored.deliver(payload, send)
            self.assertEqual(send.call_count, 1)

    def test_uncertain_delivery_is_not_blindly_replayed(self):
        payload = next(render_entry(entry()))
        send = Mock(side_effect=RuntimeError("connection lost after POST"))
        with tempfile.TemporaryDirectory() as directory:
            filename = Path(directory) / "delivery.json"
            state = DeliveryState(filename)
            with self.assertRaises(RuntimeError):
                state.deliver(payload, send)
            restored = DeliveryState(filename)
            restored.absorb(json.loads(filename.read_text(encoding="utf-8")))
            with self.assertRaisesRegex(RuntimeError, "uncertain"):
                restored.deliver(payload, send)
            self.assertEqual(send.call_count, 1)

    def test_partial_fallback_resumes_without_repeating_confirmed_messages(self):
        payload = next(render_entry(entry(media=["https://example.org/a.png"])))
        fallbacks = link_fallback(payload)
        send = Mock(side_effect=[fallbacks, {"message_id": "123"}, RejectedDelivery("HTTP 429")])
        with tempfile.TemporaryDirectory() as directory:
            filename = Path(directory) / "delivery.json"
            state = DeliveryState(filename)
            with self.assertRaises(RejectedDelivery):
                state.deliver(payload, send)
            restored = DeliveryState(filename)
            restored.absorb(json.loads(filename.read_text(encoding="utf-8")))
            replay = Mock(return_value={"message_id": "456"})
            restored.deliver(payload, replay)
            self.assertEqual(replay.call_count, 1)
            self.assertEqual(replay.call_args.args[0], fallbacks[1])

    def test_published_diff_uses_pr_identity_instead_of_reassigned_ids(self):
        old = {"Entries": [entry(id=1)]}
        current = {"Entries": [entry(id=50), entry(id=51, url="https://github.com/ArcaneSS14/arcane/pull/43")]}
        self.assertEqual([e["id"] for e in publisher.diff_changelog(old, current)], [51])

    def test_adding_url_to_an_unchanged_legacy_entry_does_not_resend_it(self):
        old = {"Entries": [entry(url=None)]}
        new = {"Entries": [entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")]}
        self.assertEqual([e["id"] for e in publisher.diff_changelog(old, new)], [2])
        changed = entry(changes=[{"type": "Add", "message": "A different PR"}])
        with self.assertRaisesRegex(RuntimeError, "previously published PR"):
            publisher.diff_changelog(old, {"Entries": [changed]})

    @patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token")
    def test_success_without_a_valid_message_id_remains_uncertain(self):
        for data in ({}, {"id": "invalid"}, {"id": 123}, {"id": ""}):
            with self.subTest(data=data), tempfile.TemporaryDirectory() as directory:
                session = Mock()
                session.post.return_value = response(data=data)
                state = DeliveryState(Path(directory) / "state.json")
                with self.assertRaisesRegex(RuntimeError, "no confirmed message ID"):
                    state.deliver(next(render_entry(entry())), lambda p: publisher.send_discord_payload(session, p))
                self.assertFalse(state.confirmed)
                self.assertEqual(len(state.pending), 1)

    def test_rerun_of_an_older_build_cannot_reset_the_delivered_history(self):
        previous = {"Entries": [entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")]}
        with self.assertRaisesRegex(RuntimeError, "previously published PRs"):
            publisher.diff_changelog(previous, {"Entries": [entry()]})


    def test_artifact_reads_only_the_expected_snapshot(self):
        session = Mock()
        session.get.return_value = archive_response({"ArcaneChangelog.yml": "Entries: []", "../unexpected.txt": "never extracted"})
        self.assertEqual(delivery.read_artifact(session, {"archive_download_url": "https://api.github.com/archive"}, "ArcaneChangelog.yml"), "Entries: []")



    def test_preflight_failure_preserves_the_previous_attempts_confirmations(self):
        run = {"id": 5, "run_attempt": 2, "status": "completed"}
        saved = [{"name": f"changelog-delivery-{i}", "created_at": f"2026-11-0{i}", "workflow_run": {"id": 5}} for i in (1, 2)]
        receipts = {"changelog-delivery-1": {"prepared": True, "confirmed": ["old"]},
                    "changelog-delivery-2": {"prepared": False}}
        with tempfile.TemporaryDirectory() as directory, \
             patch.object(delivery, "artifacts", return_value=saved), \
             patch.object(delivery, "read_artifact", side_effect=lambda s, a, f: json.dumps(receipts[a["name"]])) as read:
            state = DeliveryState(Path(directory) / "delivery.json")
            session = Mock()
            delivery.restore_receipts(session, "https://api.github.com", "ArcaneSS14/arcane", [run], state)
            self.assertIn("old", state.confirmed)
            self.assertEqual([call.args[1]["name"] for call in read.call_args_list], ["changelog-delivery-2", "changelog-delivery-1"])
            session.get.assert_not_called()


    def test_restored_operator_resolution_does_not_resurrect_an_old_uncertain_send(self):
        runs = [{"id": i, "run_attempt": 1, "status": "completed", "updated_at": f"2026-11-0{i}"} for i in (1, 2)]
        with tempfile.TemporaryDirectory() as directory, \
             patch.object(delivery, "artifacts", return_value=[{"name": "changelog-delivery-1", "created_at": run["updated_at"], "run": run["id"], "workflow_run": {"id": run["id"]}} for run in runs]), \
             patch.object(delivery, "read_artifact", side_effect=lambda s, a, f: json.dumps({
                 "prepared": True, "confirmed": ["delivered"], "pending": ["uncertain"] if a["run"] == 1 else []})):
            state = DeliveryState(Path(directory) / "state.json")
            delivery.restore_receipts(Mock(), "https://api.github.com", "ArcaneSS14/arcane", runs, state)
            self.assertEqual(state.confirmed, {"delivered"})
            self.assertFalse(state.pending)

    def test_rerun_of_older_workflow_cannot_replace_newer_uncertain_receipt(self):
        runs = [{"id": 2, "run_attempt": 1, "status": "completed", "updated_at": "2026-11-04T12:00:00Z"},
                {"id": 1, "run_attempt": 2, "status": "in_progress", "updated_at": "2026-11-04T13:00:00Z"}]
        with tempfile.TemporaryDirectory() as directory, \
             patch.object(delivery, "artifacts", return_value=[{"name": "changelog-delivery-1", "created_at": f"2026-11-0{run['id']}T09:00:00Z", "run": run["id"], "workflow_run": {"id": run["id"]}} for run in runs]), \
             patch.object(delivery, "read_artifact", side_effect=lambda s, a, f: json.dumps({
                 "prepared": True, "confirmed": ["X"] if a["run"] == 2 else [], "pending": ["Y"] if a["run"] == 2 else ["X"]})):
            state = DeliveryState(Path(directory) / "state.json")
            delivery.restore_receipts(Mock(), "https://api.github.com", "ArcaneSS14/arcane", runs, state)
            self.assertEqual(state.pending, {"Y"})
            send = Mock()
            with self.assertRaisesRegex(RuntimeError, "uncertain"):
                state.deliver(next(render_entry(entry())), send)
            send.assert_not_called()

    def test_changed_pr_body_between_failed_builds_keeps_the_original_delivery_plan(self):
        original = entry(changes=[{"type": "Add", "message": "A" * 5000}])
        original_cards = list(render_entry(original))
        with tempfile.TemporaryDirectory() as directory:
            filename = Path(directory) / "delivery.json"
            state = DeliveryState(filename)
            first = Mock(side_effect=[{"message_id": "123"}, RejectedDelivery("HTTP 429")])
            with self.assertRaises(RejectedDelivery):
                state.deliver_entry(original, render_entry, first)
            restored = DeliveryState(filename)
            restored.absorb(json.loads(filename.read_text(encoding="utf-8")))
            changed = entry(changes=[{"type": "Add", "message": "Edited description"}])
            replay = Mock(return_value={"message_id": "124"})
            restored.deliver_entry(changed, render_entry, replay)
            replay.assert_called_once_with(original_cards[1])





def history_run(number, day, **changes):
    return {
        "id": number, "run_attempt": 1, "head_sha": f"{number:040x}",
        "head_branch": "master", "status": "completed", "conclusion": "success",
        "created_at": f"2026-11-{day:02d}T09:00:00Z", "updated_at": f"2026-11-{day:02d}T10:10:00Z",
        "workflow_url": "https://api.github.com/repos/ArcaneSS14/arcane/actions/workflows/7",
        "path": ".github/workflows/publish-with-changelog.yml",
        "repository": {"full_name": "ArcaneSS14/arcane"}, **changes,
    }


def journal(*entries):
    return publisher.yaml.safe_dump({"Entries": list(entries)}, allow_unicode=True)


def snapshot(run, stream):
    return {"changelog": stream, "version": run["head_sha"], "run_id": str(run["id"]),
            "attempt": run["run_attempt"], "completed_at": run["updated_at"]}


class ArtifactCatalogTest(unittest.TestCase):
    def test_many_runs_use_paginated_catalog_instead_of_one_request_per_run(self):
        runs = [history_run(number, 1) for number in range(1, 501)]
        saved = [{"id": run["id"], "name": "changelog-delivery-1", "created_at": run["updated_at"],
                  "workflow_run": {field: run[field] for field in ("id", "head_branch", "head_sha")},
                  "archive_download_url": f"https://api.github.com/artifacts/{run['id']}/zip"} for run in runs]
        url = "https://api.github.com/repos/ArcaneSS14/arcane/actions/artifacts"
        page_urls = [url] + [f"{url}?name=changelog-delivery-1&page={page}" for page in range(2, 6)]
        replies = {address: response(data={"artifacts": saved[index * 100:(index + 1) * 100]}, links=(
            {"next": {"url": page_urls[index + 1]}} if index + 1 < len(page_urls) else {}))
            for index, address in enumerate(page_urls)}
        receipt_url = saved[-1]["archive_download_url"]
        replies[receipt_url] = archive_response({"delivery.json": json.dumps({
            "prepared": True, "snapshot": snapshot(runs[-1], journal(entry()))})})

        def get(address, *, params=None, **kwargs):
            self.assertEqual(params, {"per_page": 100, "name": "changelog-delivery-1"} if address == url else None)
            return replies.pop(address)

        session = Mock()
        session.get.side_effect = get
        with tempfile.TemporaryDirectory() as directory:
            state = DeliveryState(Path(directory) / "state.json")
            delivery.restore_receipts(session, "https://api.github.com", "ArcaneSS14/arcane", runs, state)
        self.assertEqual(state.snapshot["run_id"], "500")
        self.assertEqual([call.args[0] for call in session.get.call_args_list], [*page_urls, receipt_url])

    def test_catalog_reuses_exact_names_and_keeps_late_reruns_on_their_own_branch(self):
        old = history_run(1, 1, run_attempt=2, head_branch="release", updated_at="2026-11-04T10:10:00Z")
        new = history_run(2, 2)
        other_workflow = history_run(3, 3, workflow_url="other-workflow")
        saved = [{"id": run["id"] * 10 + attempt, "name": f"changelog-delivery-{attempt}",
                  "expired": attempt == 2, "created_at": f"2026-11-0{attempt}T10:10:00Z",
                  "workflow_run": {field: run[field] for field in ("id", "head_branch", "head_sha")}}
                 for run, attempt in ((old, 1), (new, 1), (old, 2), (other_workflow, 1))]
        with patch.object(delivery, "artifacts", side_effect=lambda *args, name: [item for item in saved if item["name"] == name]) as listing:
            catalog = {}
            own = delivery.receipt_inventory(Mock(), "https://api.github.com", "ArcaneSS14/arcane", [new], catalog)
            foreign = delivery.receipt_inventory(Mock(), "https://api.github.com", "ArcaneSS14/arcane", [old], catalog)
        self.assertEqual([item["id"] for item in own[2]], [21])
        self.assertEqual([item["id"] for item in foreign[1]], [11, 12])
        self.assertTrue(foreign[1][-1]["expired"])
        self.assertEqual([call.kwargs["name"] for call in listing.call_args_list], ["changelog-delivery-1", "changelog-delivery-2"])

    def test_catalog_rejects_mismatched_metadata_for_a_known_producer(self):
        run = history_run(1, 1)
        for field in ("head_branch", "head_sha"):
            with self.subTest(field=field):
                producer = {key: run[key] for key in ("id", "head_branch", "head_sha")}
                producer[field] = "different"
                session = Mock()
                session.get.return_value = response(data={"artifacts": [{"name": "changelog-delivery-1", "workflow_run": producer}]})
                with self.assertRaisesRegex(RuntimeError, "verified producer"):
                    delivery.receipt_inventory(session, "https://api.github.com", "ArcaneSS14/arcane", [run], {})

    def test_failed_catalog_page_does_not_restore_partial_history(self):
        run = history_run(1, 1)
        url = "https://api.github.com/repos/ArcaneSS14/arcane/actions/artifacts"
        next_url = f"{url}?name=changelog-delivery-1&page=2"
        artifact = {"id": 11, "name": "changelog-delivery-1", "created_at": run["updated_at"],
                    "workflow_run": {field: run[field] for field in ("id", "head_branch", "head_sha")},
                    "archive_download_url": "https://api.github.com/artifacts/11/zip"}
        replies = {
            url: response(data={"artifacts": [artifact]}, links={"next": {"url": next_url}}),
            next_url: response(503),
            artifact["archive_download_url"]: archive_response({"delivery.json": json.dumps({
                "prepared": True, "snapshot": snapshot(run, journal(entry()))})}),
        }
        replies[next_url].raise_for_status.side_effect = RuntimeError("catalog page unavailable")

        def get(address, *, params=None, **kwargs):
            self.assertEqual(params, {"per_page": 100, "name": "changelog-delivery-1"} if address == url else None)
            return replies.pop(address)

        session = Mock()
        session.get.side_effect = get
        with tempfile.TemporaryDirectory() as directory:
            state = DeliveryState(Path(directory) / "state.json")
            with self.assertRaisesRegex(RuntimeError, "catalog page unavailable"):
                delivery.restore_receipts(session, "https://api.github.com", "ArcaneSS14/arcane", [run], state)
            self.assertIsNone(state.snapshot)
            self.assertFalse(state.prepared)


class DeliveryHistoryTest(unittest.TestCase):
    """Exercise the transition from old Git journals to durable delivery state."""

    def setUp(self):
        ignored = patch.object(publisher, "IGNORED_PUBLISH_RUNS", frozenset())
        ignored.start()
        self.addCleanup(ignored.stop)
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.filename = self.directory / "delivery.json"
        self.current = history_run(99, 20, status="in_progress")
        self.runs = []
        self.known_runs = {99: self.current}
        self.inventory = {}
        self.receipts = {}
        self.documents = {}
        self.protocols = {}
        self.steps = {}
        self.api = MagicMock()
        self.api.__enter__.return_value = self.api
        self.api.get.return_value = response(data={"status": "ahead"})

        def saved_artifacts(session, api, repository, run_id=None, *, name=None):
            if run_id is not None:
                saved = self.inventory.get(int(run_id), [])
            else:
                saved = [{**artifact, "workflow_run": {field: self.known_runs[key][field] for field in ("id", "head_branch", "head_sha")}}
                         for key, values in self.inventory.items() for artifact in values]
            return [artifact for artifact in saved if name is None or artifact["name"] == name]

        patchers = [
            patch.dict(os.environ, {"GITHUB_REPOSITORY": "ArcaneSS14/arcane", "GITHUB_RUN_ID": "99",
                "GITHUB_SHA": self.current["head_sha"], "GITHUB_TOKEN": "mock", "CHANGELOG_DELIVERY_STATE": str(self.filename)}, clear=True),
            patch.object(publisher, "github_session", return_value=self.api),
            patch.object(publisher, "get_current_run", side_effect=lambda s, r, i: self.known_runs[int(i)]),
            patch.object(publisher, "get_past_runs", side_effect=lambda s, r: iter(run for run in self.runs if run["head_branch"] == r["head_branch"] and run["id"] != r["id"])),
            patch.object(delivery, "artifacts", side_effect=saved_artifacts),
            patch.object(delivery, "read_artifact", side_effect=lambda s, a, f: json.dumps(self.receipts[a["id"]])),
            patch.object(publisher, "producer_protocol", side_effect=lambda s, r, run: self.protocols.get(run["id"], {"receipts": False, "snapshot": False, "generated": False})),
            patch.object(publisher, "delivery_attempt", side_effect=lambda s, a, r, i, attempt: self.steps.get((i, attempt))),
            patch.object(publisher, "artifacts", side_effect=saved_artifacts),
            patch.object(publisher, "get_last_changelog_by_sha", side_effect=lambda s, sha, r: self.documents[sha]),
        ]
        self.mocks = [patcher.start() for patcher in patchers]
        for patcher in reversed(patchers):
            self.addCleanup(patcher.stop)

    def add_run(self, run, stream=None):
        self.runs.append(run)
        self.known_runs[run["id"]] = run
        if stream is not None:
            self.documents[run["head_sha"]] = stream
        self.steps[run["id"], run["run_attempt"]] = {
            "name": "Publish changelog (Discord)", "conclusion": run["conclusion"],
            "completed_at": run["updated_at"],
        }
        return run

    def add_receipt(self, run, data, attempt=None, created=None):
        attempt = run["run_attempt"] if attempt is None else attempt
        artifact_id = run["id"] * 10 + attempt
        self.inventory.setdefault(run["id"], []).append({"id": artifact_id,
            "name": f"changelog-delivery-{attempt}", "created_at": created or run["updated_at"],
            "archive_download_url": f"https://api.github.com/artifacts/{artifact_id}/zip"})
        self.receipts[artifact_id] = data

    def test_existing_350_legacy_entries_are_not_replayed_during_migration(self):
        old_entries = [entry(id=i, url=None) for i in range(1, 351)]
        old = journal(*old_entries)
        self.add_run(history_run(1, 1), old)
        state = DeliveryState(self.filename)
        baseline = publisher.get_last_changelog(state)
        current = {"Entries": old_entries + [entry(id=i, url=f"https://github.com/ArcaneSS14/arcane/pull/{i}") for i in range(351, 364)]}
        self.assertEqual([e["id"] for e in publisher.diff_changelog(publisher.load_changelog(baseline, "fixture"), current)], list(range(351, 364)))
        self.assertEqual(state.snapshot["changelog"], old)

    def test_expired_steps_do_not_promote_a_metadata_update_to_a_new_delivery(self):
        old = self.add_run(history_run(1, 1, updated_at="2026-11-19T10:00:00Z"), journal(entry()))
        latest = self.add_run(history_run(2, 14), journal(entry(), entry(id=2)))
        self.steps.clear()
        state = DeliveryState(self.filename)
        self.assertEqual(publisher.get_last_changelog(state), self.documents[latest["head_sha"]])
        self.assertEqual(state.snapshot["run_id"], str(latest["id"]))
        self.assertNotEqual(state.snapshot["completed_at"], old["updated_at"])

    def test_expired_steps_use_the_actual_rerun_start_before_metadata_updates(self):
        self.add_run(history_run(1, 14), journal(entry()))
        latest = self.add_run(history_run(2, 1, run_attempt=2,
            run_started_at="2026-11-15T10:00:00Z", updated_at="2026-11-19T10:00:00Z"),
            journal(entry(), entry(id=2)))
        self.steps.clear()
        state = DeliveryState(self.filename)
        self.assertEqual(publisher.get_last_changelog(state), self.documents[latest["head_sha"]])
        self.assertEqual(state.snapshot["completed_at"], latest["run_started_at"])

    def test_expired_legacy_jobs_keep_the_latest_delivered_journal(self):
        self.add_run(history_run(1, 1, updated_at="2026-11-19T10:00:00Z"), journal(entry()))
        latest = self.add_run(history_run(2, 14), journal(entry(), entry(id=2)))
        self.api.get.return_value = response(data={"jobs": []})
        with patch.object(publisher, "delivery_attempt", side_effect=delivery.delivery_attempt):
            state = DeliveryState(self.filename)
            self.assertEqual(publisher.get_last_changelog(state), self.documents[latest["head_sha"]])
        self.assertEqual(state.snapshot["run_id"], str(latest["id"]))

    def test_cleaned_legacy_steps_preserve_success_but_failed_cl_step_is_excluded(self):
        old = self.add_run(history_run(1, 1), journal(entry()))
        self.steps.pop((1, 1))
        newer = self.add_run(history_run(2, 2), journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")))
        self.steps[2, 1]["conclusion"] = "failure"
        # A failed legacy send of extra entries is uncertain, not a fresh baseline.
        with self.assertRaisesRegex(RuntimeError, "no receipt"):
            publisher.get_last_changelog(DeliveryState(self.filename))
        self.runs.remove(newer)
        self.assertEqual(publisher.get_last_changelog(DeliveryState(self.filename)), self.documents[old["head_sha"]])

    def test_successful_legacy_changelog_survives_a_failed_optional_notice(self):
        self.add_run(history_run(1, 1), journal(entry()))
        exact = journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43"))
        self.add_run(history_run(2, 2, conclusion="failure"), exact)
        self.steps[2, 1]["conclusion"] = "success"
        state = DeliveryState(self.filename)
        self.assertEqual(publisher.get_last_changelog(state), exact)
        self.assertEqual(state.snapshot["run_id"], "2")

    def test_failed_notice_does_not_invalidate_completed_delivery_snapshot(self):
        previous = self.add_run(history_run(2, 2, conclusion="failure"))
        exact = journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43"))
        self.add_receipt(previous, {"prepared": True, "snapshot": snapshot(previous, exact), "confirmed": ["saved"]})
        state = DeliveryState(self.filename)
        self.assertEqual(publisher.get_last_changelog(state), exact)
        self.mocks[-1].assert_not_called()

    def test_modern_run_missing_receipt_cannot_fall_back_to_git(self):
        self.add_run(history_run(1, 1), journal(entry()))
        modern = self.add_run(history_run(2, 2))
        self.protocols[modern["id"]] = {"receipts": True, "snapshot": True, "generated": True}
        with self.assertRaisesRegex(RuntimeError, "attempt 1.*no receipt"):
            publisher.get_last_changelog(DeliveryState(self.filename))
        self.assertTrue(all(call.args[1] != modern["head_sha"] for call in self.mocks[-1].call_args_list))

    def test_expired_job_history_cannot_hide_a_modern_delivery_without_its_receipt(self):
        self.add_run(history_run(1, 1), journal(entry()))
        modern = self.add_run(history_run(2, 2))
        self.protocols[2] = {"receipts": True, "snapshot": True, "generated": True}
        path = self.directory / "ArcaneChangelog.yml"
        path.write_text(journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")), encoding="utf-8")
        self.api.get.return_value = response(data={"jobs": []})

        def attempt(session, api, repository, run_id, number):
            if run_id == modern["id"]:
                return delivery.delivery_attempt(session, api, repository, run_id, number)
            return self.steps.get((run_id, number))

        for conclusion in ("success", "failure"):
            modern["conclusion"] = conclusion
            with self.subTest(conclusion=conclusion), \
                 patch.object(publisher, "delivery_attempt", side_effect=attempt), \
                 patch.object(publisher, "CHANGELOG_FILE", str(path)), \
                 patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), \
                 patch.object(publisher.requests, "Session") as session:
                with self.assertRaisesRegex(RuntimeError, "no receipt.*job history"):
                    publisher.main(["--preflight"])
                session.assert_not_called()
                self.assertFalse(json.loads(self.filename.read_text(encoding="utf-8"))["prepared"])

    def test_a_proven_skipped_modern_delivery_does_not_block_the_next_publish(self):
        previous = self.add_run(history_run(1, 1), journal(entry()))
        modern = self.add_run(history_run(2, 2, conclusion="failure"))
        self.protocols[2] = {"receipts": True, "snapshot": True, "generated": True}
        self.steps.pop((2, 1))
        self.assertEqual(publisher.get_last_changelog(DeliveryState(self.filename)), self.documents[previous["head_sha"]])

    def test_a_successful_modern_run_cannot_claim_no_delivery_without_its_receipt(self):
        self.add_run(history_run(1, 1), journal(entry()))
        self.add_run(history_run(2, 2))
        self.protocols[2] = {"receipts": True, "snapshot": True, "generated": True}
        self.steps.pop((2, 1))
        with self.assertRaisesRegex(RuntimeError, "succeeded but has no receipt"):
            publisher.get_last_changelog(DeliveryState(self.filename))

    def test_preflight_failure_receipt_does_not_hide_an_earlier_missing_send_receipt(self):
        self.add_run(history_run(1, 1), journal(entry()))
        modern = self.add_run(history_run(2, 2, run_attempt=2, conclusion="failure"))
        self.steps[2, 1] = {"name": "Publish changelog (Discord)", "conclusion": "failure", "completed_at": "2026-11-02T10:00:00Z"}
        self.add_receipt(modern, {"prepared": False}, attempt=2)
        with self.assertRaisesRegex(RuntimeError, "attempt 1.*no receipt"):
            publisher.get_last_changelog(DeliveryState(self.filename))

    def test_old_native_rerun_sees_newer_completed_receipts(self):
        self.current.update(created_at="2026-10-01T10:00:00Z", run_attempt=2)
        previous = self.add_run(history_run(3, 10, conclusion="failure"))
        exact = journal(entry())
        self.add_receipt(previous, {"prepared": True, "snapshot": snapshot(previous, exact)})
        self.assertEqual(publisher.get_last_changelog(DeliveryState(self.filename)), exact)

    def test_new_branch_requires_an_explicit_baseline_before_any_post(self):
        self.current["head_branch"] = "release"
        with patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), patch.object(publisher.requests, "Session") as session:
            with self.assertRaisesRegex(RuntimeError, "No verified changelog baseline"):
                publisher.main(["--preflight"])
            session.assert_not_called()
        self.assertFalse(json.loads(self.filename.read_text(encoding="utf-8"))["prepared"])

    def test_explicit_foreign_branch_baseline_requires_a_verified_ancestor(self):
        self.current["head_branch"] = "release"
        legacy = history_run(1, 1)
        self.known_runs[1] = legacy
        self.documents[legacy["head_sha"]] = journal(entry())
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}):
            self.assertEqual(publisher.get_last_changelog(DeliveryState(self.filename)), self.documents[legacy["head_sha"]])
            self.assertIn(f"{legacy['head_sha']}...{self.current['head_sha']}", self.api.get.call_args.args[0])
            self.api.get.return_value = response(data={"status": "diverged"})
            with self.assertRaisesRegex(ValueError, "ancestor"):
                publisher.get_last_changelog(DeliveryState(self.filename))

    def test_recovery_baseline_cannot_erase_a_newer_completed_snapshot(self):
        earlier = self.add_run(history_run(1, 1), journal(entry()))
        newer = self.add_run(history_run(2, 2))
        exact = journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43"))
        self.add_receipt(newer, {"prepared": True, "snapshot": snapshot(newer, exact)})
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": str(earlier["id"])}):
            with self.assertRaisesRegex(RuntimeError, "previously published PRs"):
                publisher.get_last_changelog(DeliveryState(self.filename))

    def test_normal_and_recovery_runs_share_confirmed_delivery_history(self):
        previous = self.add_run(history_run(2, 2))
        exact = journal(entry(), entry(id=2))
        self.add_receipt(previous, {"prepared": True, "snapshot": snapshot(previous, exact)})
        for current_path, previous_path in (
                (publisher.CHANGELOG_WORKFLOW_PATH, publisher.RECOVERY_WORKFLOW_PATH),
                (publisher.RECOVERY_WORKFLOW_PATH, publisher.CHANGELOG_WORKFLOW_PATH)):
            with self.subTest(current=current_path):
                self.current.update(path=current_path, workflow_url="current-workflow")
                previous.update(path=previous_path, workflow_url="peer-workflow")
                with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": str(previous["id"])}):
                    state = DeliveryState(self.filename)
                    self.assertEqual(publisher.get_last_changelog(state), exact)
                self.assertEqual(state.snapshot["run_id"], str(previous["id"]))

    def test_preflight_does_not_advance_the_completed_snapshot(self):
        legacy = self.add_run(history_run(1, 1), journal(entry()))
        path = self.directory / "ArcaneChangelog.yml"
        path.write_text(journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")), encoding="utf-8")
        with patch.object(publisher, "CHANGELOG_FILE", str(path)), patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), patch.object(publisher.requests, "Session") as session:
            publisher.main(["--preflight"])
            session.assert_not_called()
        self.assertEqual(json.loads(self.filename.read_text(encoding="utf-8"))["snapshot"]["run_id"], str(legacy["id"]))

    def test_a_snapshot_that_cannot_be_saved_is_rejected_before_any_post(self):
        self.add_run(history_run(1, 1), journal(entry()))
        path = self.directory / "ArcaneChangelog.yml"
        path.write_text(journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")) + "#" + "x" * 5000, encoding="utf-8")
        with patch.object(publisher, "CHANGELOG_FILE", str(path)), \
             patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), \
             patch.object(delivery, "ARTIFACT_DOWNLOAD_LIMIT", 8000), \
             patch.object(publisher.requests, "Session") as session:
            with self.assertRaisesRegex(RuntimeError, "archive write limit"):
                publisher.main()
            session.assert_not_called()

    def test_delivery_saves_exact_packaged_snapshot_before_optional_notice(self):
        self.add_run(history_run(1, 1), journal(entry()))
        path = self.directory / "ArcaneChangelog.yml"
        exact = "\ufeff" + journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")) + "# packaged content, absent from Git\n"
        path.write_text(exact, encoding="utf-8")
        session = MagicMock()
        session.__enter__.return_value = session
        session.post.return_value = response(data={"id": "123"})
        with patch.object(publisher, "CHANGELOG_FILE", str(path)), patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), patch.object(publisher.requests, "Session", return_value=session):
            publisher.main()
            saved = self.filename.read_text(encoding="utf-8")
            self.assertEqual(json.loads(saved)["snapshot"]["changelog"], exact)
            self.assertEqual(json.loads(saved)["snapshot"]["run_id"], "99")
            session.post.return_value = response(403)
            with self.assertRaises(RejectedDelivery):
                publisher.main(["--publish-notification"])
            self.assertEqual(self.filename.read_text(encoding="utf-8"), saved)


class PublicationProtocolTest(unittest.TestCase):
    def test_protocol_is_read_from_actual_workflow_and_python_source(self):
        run = history_run(1, 1)
        old_workflow = "jobs:\n  build:\n    steps:\n    - run: Tools/actions_changelogs_since_last_run.py\n"
        for workflow, source, expected, reads in (
            (old_workflow, "import requests\n", False, 2),
            (old_workflow, "from changelog.delivery import DeliveryState\n", True, 2),
            (old_workflow + "      env:\n        CHANGELOG_DELIVERY_STATE: /tmp/delivery.json\n", "import requests\n", True, 1),
        ):
            with self.subTest(expected=expected), patch.object(publisher, "file_at_revision", side_effect=[workflow, source]) as read:
                mode = publisher.producer_protocol(Mock(), "ArcaneSS14/arcane", run)
                self.assertEqual(mode["receipts"], expected)
                self.assertEqual(read.call_count, reads)
                self.assertTrue(all(call.args[-1] == run["head_sha"] for call in read.call_args_list))

    def test_a_producer_that_reconciles_the_journal_is_not_a_legacy_snapshot(self):
        workflow = "jobs:\n  build:\n    steps:\n    - run: node Tools/changelog/reconcile.js\n"
        with patch.object(publisher, "file_at_revision", return_value=workflow):
            self.assertTrue(publisher.producer_protocol(Mock(), "ArcaneSS14/arcane", history_run(1, 1))["generated"])

    def test_past_runs_include_failed_deliveries_and_ignore_foreign_branches(self):
        current = history_run(99, 20, created_at="2026-10-01T00:00:00Z")
        same = history_run(2, 2, conclusion="failure")
        foreign = history_run(3, 3, head_branch="other")
        session = Mock()
        session.get.side_effect = [
            response(data={"workflow_runs": [foreign]}, links={"next": {"url": "https://api.github.com/page2"}}),
            response(data={"workflow_runs": [same]}), response(404),
        ]
        self.assertEqual(list(publisher.get_past_runs(session, current)), [same])
        params = session.get.call_args_list[0].kwargs["params"]
        self.assertEqual(params["branch"], "master")
        self.assertNotIn("created", params)
        self.assertNotIn("status", params)

    def test_normal_and_recovery_histories_are_paginated_together(self):
        for current_path, peer_path in (
                (publisher.CHANGELOG_WORKFLOW_PATH, publisher.RECOVERY_WORKFLOW_PATH),
                (publisher.RECOVERY_WORKFLOW_PATH, publisher.CHANGELOG_WORKFLOW_PATH)):
            with self.subTest(current=current_path):
                current = history_run(99, 20, path=current_path)
                peer = history_run(2, 2, path=peer_path, workflow_url="peer-workflow")
                foreign = history_run(3, 3, path=".github/workflows/unrelated.yml", workflow_url="unrelated-workflow")
                session = Mock()
                session.get.side_effect = [response(data={"workflow_runs": []}),
                    response(data={"workflow_runs": [peer, foreign]}, links={"next": {"url": "https://api.github.com/page2"}}),
                    response(data={"workflow_runs": [history_run(4, 4, path=peer_path, workflow_url="peer-workflow")]})]
                self.assertEqual([run["id"] for run in publisher.get_past_runs(session, current)], [2, 4])
                self.assertIn(peer_path.rsplit("/", 1)[-1], session.get.call_args_list[1].args[0])
                self.assertEqual(session.get.call_args_list[1].kwargs["params"]["branch"], "master")

    def test_recovery_protocol_is_read_from_its_reusable_producer_at_the_same_sha(self):
        run = history_run(1, 1, path=publisher.RECOVERY_WORKFLOW_PATH)
        wrapper = f"jobs:\n  recover:\n    uses: ./{publisher.CHANGELOG_WORKFLOW_PATH}\n"
        reusable = "env:\n  CHANGELOG_DELIVERY_STATE: delivery.json\njobs:\n  build:\n    steps:\n    - uses: actions/upload-artifact@v4\n      with:\n        name: published-changelog\n"
        with patch.object(publisher, "file_at_revision", side_effect=[wrapper, reusable]) as read:
            mode = publisher.producer_protocol(Mock(), "ArcaneSS14/arcane", run)
        self.assertTrue(mode["receipts"])
        self.assertTrue(mode["snapshot"])
        self.assertEqual([call.args[2] for call in read.call_args_list], [publisher.RECOVERY_WORKFLOW_PATH, publisher.CHANGELOG_WORKFLOW_PATH])
        self.assertTrue(all(call.args[-1] == run["head_sha"] for call in read.call_args_list))

    def test_a_missing_recovery_history_page_cannot_be_treated_as_an_absent_workflow(self):
        session = Mock()
        missing = response(404)
        missing.raise_for_status.side_effect = publisher.requests.HTTPError("history page missing")
        session.get.side_effect = [response(data={"workflow_runs": []}),
            response(data={"workflow_runs": []}, links={"next": {"url": "https://api.github.com/page2"}}), missing]
        with self.assertRaisesRegex(publisher.requests.HTTPError, "history page missing"):
            list(publisher.get_past_runs(session, history_run(99, 20)))

    def test_recovery_cannot_ignore_an_unavailable_normal_publish_history(self):
        current = history_run(99, 20, path=publisher.RECOVERY_WORKFLOW_PATH)
        missing = response(404)
        missing.raise_for_status.side_effect = publisher.requests.HTTPError("normal publication history missing")
        session = Mock()
        session.get.side_effect = [response(data={"workflow_runs": []}), missing]
        with self.assertRaisesRegex(publisher.requests.HTTPError, "normal publication history missing"):
            list(publisher.get_past_runs(session, current))

    def test_unavailable_jobs_are_not_proof_that_delivery_was_skipped(self):
        for jobs in ([], [{"steps": [], "conclusion": "success"}],
                     [{"steps": [{"name": "Checkout"}]}, {"steps": [], "conclusion": "failure"}]):
            with self.subTest(jobs=jobs):
                session = Mock()
                session.get.return_value = response(data={"jobs": jobs})
                with self.assertRaises(delivery.DeliveryHistoryUnavailable):
                    delivery.delivery_attempt(session, "https://api.github.com", "ArcaneSS14/arcane", 1, 1)

    def test_skipped_discord_job_with_a_failed_build_proves_no_delivery_was_attempted(self):
        session = Mock()
        session.get.return_value = response(data={"jobs": [
            {"conclusion": "failure", "steps": [{"name": "Setup .NET Core", "conclusion": "failure"}]},
            {"conclusion": "skipped", "steps": []},
        ]})
        self.assertIsNone(delivery.delivery_attempt(session, "https://api.github.com", "ArcaneSS14/arcane", 1, 1))

    def test_missing_legacy_journal_is_an_error_not_an_empty_baseline(self):
        session = Mock()
        failed = response(404)
        failed.raise_for_status.side_effect = publisher.requests.HTTPError("not found")
        session.get.return_value = failed
        with self.assertRaises(publisher.requests.HTTPError):
            publisher.get_last_changelog_by_sha(session, "legacy", "ArcaneSS14/arcane")

    def test_restore_requires_a_same_revision_snapshot_and_its_client_hash(self):
        current = history_run(99, 20)
        selected = history_run(1, 1, head_sha=current["head_sha"])
        exact = journal(entry()) + "# runner recovery\n"
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "ArcaneChangelog.yml"
            hash_path = Path(directory) / "client-sha256.txt"
            session = MagicMock()
            session.__enter__.return_value = session
            with patch("publish_multi_request.get_public_client_hash", return_value="A" * 64), patch.dict(os.environ, {"GITHUB_REPOSITORY": "ArcaneSS14/arcane", "GITHUB_RUN_ID": "99", "CHANGELOG_PUBLISHED_RUN_ID": "1", "CHANGELOG_CLIENT_HASH_FILE": str(hash_path)}, clear=True), patch.object(publisher, "CHANGELOG_FILE", str(path)), patch.object(publisher, "github_session", return_value=session), patch.object(publisher, "get_current_run", side_effect=lambda s, r, i: current if i == "99" else selected), patch.object(publisher, "artifacts", return_value=[{"name": "published-changelog"}]) as list_artifacts, patch.object(publisher, "open_artifact"), patch.object(publisher, "read_artifact", side_effect=lambda s, a, f, archive=None: exact if f == "ArcaneChangelog.yml" else "A" * 64 + "\n"), patch.object(publisher, "get_last_changelog_by_sha") as git:
                publisher.main(["--restore-published-snapshot"])
                self.assertEqual(path.read_text(encoding="utf-8"), exact)
                self.assertEqual(hash_path.read_text(encoding="utf-8"), "a" * 64 + "\n")
                git.assert_not_called()
                list_artifacts.return_value = []
                with self.assertRaisesRegex(RuntimeError, "cannot be reconstructed from Git"):
                    publisher.restore_published_snapshot()
                git.assert_not_called()
                selected["head_sha"] = "wrong"
                with self.assertRaisesRegex(ValueError, "same SHA"):
                    publisher.restore_published_snapshot()

    def test_malformed_snapshot_hash_is_rejected_before_writing_files(self):
        current = history_run(99, 20)
        selected = history_run(1, 1, head_sha=current["head_sha"])
        with tempfile.TemporaryDirectory() as directory, patch("publish_multi_request.get_public_client_hash", return_value="A" * 64), patch.dict(os.environ, {"GITHUB_REPOSITORY": "ArcaneSS14/arcane", "GITHUB_RUN_ID": "99", "CHANGELOG_PUBLISHED_RUN_ID": "1", "CHANGELOG_CLIENT_HASH_FILE": str(Path(directory) / "hash")}, clear=True), patch.object(publisher, "CHANGELOG_FILE", str(Path(directory) / "journal")), patch.object(publisher, "github_session", return_value=MagicMock()), patch.object(publisher, "get_current_run", side_effect=[current, selected]), patch.object(publisher, "artifacts", return_value=[{"name": "published-changelog"}]), patch.object(publisher, "open_artifact"), patch.object(publisher, "read_artifact", return_value="not a hash"):
            with self.assertRaisesRegex(RuntimeError, "SHA256"):
                publisher.restore_published_snapshot()
            self.assertEqual(list(Path(directory).iterdir()), [])

    def test_cli_rejects_two_different_valid_hashes_before_writing_files(self):
        current = history_run(99, 20)
        selected = history_run(1, 1, head_sha=current["head_sha"])
        with tempfile.TemporaryDirectory() as directory, \
             patch("publish_multi_request.get_public_client_hash", return_value="A" * 64), \
             patch.dict(os.environ, {"GITHUB_REPOSITORY": "ArcaneSS14/arcane", "GITHUB_RUN_ID": "99", "CHANGELOG_PUBLISHED_RUN_ID": "1", "CHANGELOG_CLIENT_HASH_FILE": str(Path(directory) / "hash")}, clear=True), \
             patch.object(publisher, "CHANGELOG_FILE", str(Path(directory) / "journal")), \
             patch.object(publisher, "github_session", return_value=MagicMock()), \
             patch.object(publisher, "get_current_run", side_effect=[current, selected]), \
             patch.object(publisher, "artifacts", return_value=[{"name": "published-changelog"}]), \
             patch.object(publisher, "open_artifact"), \
             patch.object(publisher, "read_artifact", return_value="B" * 64):
            with self.assertRaisesRegex(RuntimeError, "No available.*matches"):
                publisher.main(["--restore-published-snapshot"])
            self.assertEqual(list(Path(directory).iterdir()), [])


class DeliveryRecoveryTest(unittest.TestCase):
    def test_state_is_written_before_post_and_operator_resolution_resumes_it(self):
        payload = next(render_entry(entry()))
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "delivery.json"
            state = DeliveryState(path)
            def uncertain(message):
                saved = json.loads(path.read_text(encoding="utf-8"))
                self.assertEqual(saved["pending"], [delivery.message_key(message)])
                raise RuntimeError("no response")
            with self.assertRaises(RuntimeError):
                state.deliver(payload, uncertain)
            restored = DeliveryState(path)
            restored.absorb(json.loads(path.read_text(encoding="utf-8")))
            key = delivery.message_key(payload)
            restored.recover(retry=[key])
            restored.deliver(payload, Mock(return_value={"message_id": "456"}))
            self.assertIn(key, restored.confirmed)
            restored.recover(retry=[key])
            send = Mock()
            restored.deliver(payload, send)
            send.assert_not_called()

    def test_operator_cannot_silently_confirm_an_unknown_message(self):
        with tempfile.TemporaryDirectory() as directory:
            state = DeliveryState(Path(directory) / "state.json")
            with self.assertRaisesRegex(ValueError, "hashes from delivery.json"):
                state.recover(confirmed=["a" * 64])
            with self.assertRaisesRegex(ValueError, "both confirmed and retried"):
                state.recover(confirmed=["a" * 64], retry=["a" * 64])

    def test_no_confirmation_keeps_the_request_uncertain(self):
        with tempfile.TemporaryDirectory() as directory:
            state = DeliveryState(Path(directory) / "state.json")
            with self.assertRaisesRegex(RuntimeError, "remains uncertain"):
                state.deliver(next(render_entry(entry())), Mock(return_value=None))
            self.assertEqual(len(state.pending), 1)
            self.assertFalse(state.confirmed)

    @patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token")
    def test_server_errors_and_redirects_are_not_blindly_retried(self):
        for status in (503, 307):
            with self.subTest(status=status), tempfile.TemporaryDirectory() as directory:
                state = DeliveryState(Path(directory) / "state.json")
                session = Mock()
                session.post.return_value = response(status)
                with self.assertRaisesRegex(RuntimeError, "did not confirm"):
                    state.deliver(next(render_entry(entry())), lambda p: publisher.send_discord_payload(session, p))
                self.assertEqual(session.post.call_count, 1)
                self.assertFalse(session.post.call_args.kwargs["allow_redirects"])
                self.assertEqual(len(state.pending), 1)


class SharedWorkflowHistoryIntegrationTest(unittest.TestCase):
    def run_preflight(self, current_path, previous_path, pending=()):
        api = publisher.GITHUB_API_URL
        repository = "ArcaneSS14/arcane"
        current = history_run(99, 20, path=current_path, status="in_progress")
        previous = history_run(2, 2, path=previous_path, workflow_url=f"{api}/repos/{repository}/actions/workflows/8")
        receipt = {"prepared": True, "snapshot": snapshot(previous, journal(entry())), "pending": list(pending)}
        artifact = {"id": 21, "name": "changelog-delivery-1", "created_at": previous["updated_at"],
            "archive_download_url": f"{api}/repos/{repository}/actions/artifacts/21/zip",
            "workflow_run": {field: previous[field] for field in ("id", "head_branch", "head_sha")}}
        peer_url = f"{api}/repos/{repository}/actions/workflows/{previous_path.rsplit('/', 1)[-1]}/runs"
        requested = []

        def get(url, **kwargs):
            requested.append(url)
            if url == f"{api}/repos/{repository}/actions/runs/99":
                return response(data=current)
            if url == f"{current['workflow_url']}/runs":
                return response(data={"workflow_runs": []})
            if url == peer_url:
                return response(data={"workflow_runs": [previous]})
            if url == f"{api}/repos/{repository}/actions/artifacts":
                self.assertEqual(kwargs["params"]["name"], "changelog-delivery-1")
                return response(data={"artifacts": [artifact]})
            if url == artifact["archive_download_url"]:
                return archive_response({"delivery.json": json.dumps(receipt)})
            raise AssertionError(f"Unexpected GitHub request: {url}")

        session = MagicMock()
        session.__enter__.return_value = session
        session.get.side_effect = get
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "ArcaneChangelog.yml"
            source.write_text(journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")), encoding="utf-8")
            state = Path(directory) / "delivery.json"
            with patch.dict(os.environ, {"GITHUB_REPOSITORY": repository, "GITHUB_RUN_ID": "99",
                    "GITHUB_SHA": current["head_sha"], "GITHUB_TOKEN": "mock", "CHANGELOG_DELIVERY_STATE": str(state)}, clear=True), \
                 patch.object(publisher, "github_session", return_value=session), \
                 patch.object(publisher, "CHANGELOG_FILE", str(source)), \
                 patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), \
                 patch.object(publisher.requests, "Session") as discord:
                if pending:
                    with self.assertRaisesRegex(RuntimeError, "previous Discord delivery is uncertain"):
                        publisher.main(["--preflight"])
                else:
                    publisher.main(["--preflight"])
                discord.assert_not_called()
            restored = json.loads(state.read_text(encoding="utf-8"))
        session.post.assert_not_called()
        self.assertIn(peer_url, requested)
        self.assertEqual(restored["snapshot"]["run_id"], str(previous["id"]))
        self.assertEqual(restored["pending"], list(pending))

    def test_both_entry_points_restore_the_peer_receipt_through_real_history_and_zip_readers(self):
        for current, previous in ((publisher.CHANGELOG_WORKFLOW_PATH, publisher.RECOVERY_WORKFLOW_PATH),
                                  (publisher.RECOVERY_WORKFLOW_PATH, publisher.CHANGELOG_WORKFLOW_PATH)):
            with self.subTest(current=current):
                self.run_preflight(current, previous)

    def test_an_uncertain_recovery_receipt_blocks_the_next_normal_publish_before_sending(self):
        self.run_preflight(publisher.CHANGELOG_WORKFLOW_PATH, publisher.RECOVERY_WORKFLOW_PATH, pending=("a" * 64,))


class MissingReceiptCheckpointTest(unittest.TestCase):
    add_run = DeliveryHistoryTest.add_run
    add_receipt = DeliveryHistoryTest.add_receipt

    def setUp(self):
        DeliveryHistoryTest.setUp(self)
        self.base = self.add_run(history_run(1, 1), journal(entry()))
        self.lost = self.add_run(history_run(2, 2, conclusion="failure"))
        self.protocols[2] = {"receipts": True, "snapshot": True, "generated": True}
        self.exact = journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43"))
        self.artifact = {"id": 201, "name": "published-changelog", "created_at": "2026-11-02T09:30:00Z"}
        self.steps[2, 1]["started_at"] = "2026-11-02T10:00:00Z"
        self.inventory[2] = [self.artifact]
        self.checkpoint = {"run_id": "2", "attempt": 1, "artifact_id": 201, "outcome": "all"}
        self.path = self.directory / "ArcaneChangelog.yml"
        self.path.write_text(self.exact, encoding="utf-8")
        self.session = MagicMock()
        self.session.__enter__.return_value = self.session
        self.session.post.return_value = response(data={"id": "123"})
        patchers = [
            patch.object(publisher, "CHANGELOG_FILE", str(self.path)),
            patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"),
            patch.object(publisher.requests, "Session", return_value=self.session),
            patch.object(publisher, "read_artifact", side_effect=lambda s, a, f, archive=None: {
                "client-sha256.txt": "A" * 64, "ArcaneChangelog.yml": self.exact}[f]),
            patch("publish_multi_request.get_public_client_hash", return_value="A" * 64),
            patch.object(publisher, "open_artifact"),
        ]
        self.checkpoint_mocks = [patcher.start() for patcher in patchers]
        for patcher in reversed(patchers):
            self.addCleanup(patcher.stop)

    def checkpoint_env(self, **changes):
        return patch.dict(os.environ, {"CHANGELOG_RECOVERY_CHECKPOINTS": json.dumps([{**self.checkpoint, **changes}])})

    def test_all_uses_verified_snapshot_without_reconstructing_or_resending_cards(self):
        with self.checkpoint_env(), patch.object(publisher, "render_entry", side_effect=AssertionError("lost cards must not be reconstructed")):
            publisher.main()
        self.session.post.assert_not_called()
        saved = json.loads(self.filename.read_text(encoding="utf-8"))
        self.assertEqual(saved["snapshot"]["changelog"], self.exact)
        self.assertEqual(saved["covered_attempts"]["2:1"]["artifact_id"], 201)
        self.assertEqual(saved["covered_attempts"]["2:1"]["client_sha256"], "a" * 64)

    def test_recovery_workflow_can_confirm_a_normal_publish_attempt(self):
        self.current.update(path=publisher.RECOVERY_WORKFLOW_PATH, workflow_url="recovery-workflow")
        with self.checkpoint_env():
            publisher.main(["--preflight"])
        self.session.post.assert_not_called()
        saved = json.loads(self.filename.read_text(encoding="utf-8"))
        self.assertEqual(saved["snapshot"]["changelog"], self.exact)
        self.assertEqual(saved["covered_attempts"]["2:1"]["artifact_id"], 201)

    def test_none_keeps_old_baseline_and_delivers_the_verified_absent_delta(self):
        with self.checkpoint_env(outcome="none"):
            publisher.main()
        self.assertEqual(self.session.post.call_count, 1)
        saved = json.loads(self.filename.read_text(encoding="utf-8"))
        self.assertEqual(saved["covered_attempts"]["2:1"]["outcome"], "none")
        self.assertEqual(saved["snapshot"]["changelog"], self.exact)

    def test_none_for_a_late_old_rerun_preserves_newer_history_and_partial_sends(self):
        self.add_receipt(self.lost, {"prepared": True, "snapshot": snapshot(self.lost, self.exact)}, attempt=1)
        self.steps[2, 1]["conclusion"] = "success"
        newer = self.add_run(history_run(3, 3))
        newer_stream = journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43"),
                               entry(id=3, url="https://github.com/ArcaneSS14/arcane/pull/44"))
        completed = snapshot(newer, newer_stream)
        self.add_receipt(newer, {"prepared": True, "snapshot": completed})
        partial = self.add_run(history_run(4, 4, conclusion="failure"))
        future = entry(id=4, url="https://github.com/ArcaneSS14/arcane/pull/45", changes=[{"type": "Add", "message": "A" * 5000}])
        cards = list(render_entry(future))
        confirmed, pending = (delivery.message_key(card) for card in cards)
        self.add_receipt(partial, {"prepared": True, "snapshot": completed,
                                  "confirmed": [confirmed], "pending": [pending], "planned": {future["url"]: cards}})
        self.lost.update(run_attempt=2, updated_at="2026-11-05T10:10:00Z")
        self.steps[2, 2] = {"name": "Publish changelog (Discord)", "conclusion": "failure",
                            "started_at": "2026-11-05T10:00:00Z", "completed_at": self.lost["updated_at"]}
        state = DeliveryState(self.filename)
        with self.checkpoint_env(attempt=2, outcome="none"):
            self.assertEqual(publisher.get_last_changelog(state), newer_stream)
        self.assertEqual(state.snapshot, completed)
        self.assertEqual(state.confirmed, {confirmed})
        self.assertEqual(state.pending, {pending})
        self.assertEqual(state.planned, {future["url"]: cards})
        self.assertEqual(state.covered_attempts["2:2"]["outcome"], "none")
        self.session.post.assert_not_called()

    def test_none_cannot_accept_histories_that_do_not_contain_each_other(self):
        newer = self.add_run(history_run(3, 3))
        incompatible = journal(entry(), entry(id=3, url="https://github.com/ArcaneSS14/arcane/pull/44"))
        self.add_receipt(newer, {"prepared": True, "snapshot": snapshot(newer, incompatible)})
        with self.checkpoint_env(outcome="none"), self.assertRaisesRegex(RuntimeError, "previously published PRs"):
            publisher.get_last_changelog(DeliveryState(self.filename))
        self.session.post.assert_not_called()

    def test_all_does_not_hide_another_uncovered_attempt_by_advancing_the_baseline(self):
        self.add_run(history_run(3, 3, conclusion="failure"))
        self.protocols[3] = {"receipts": True, "snapshot": True, "generated": True}
        with self.checkpoint_env(), self.assertRaisesRegex(RuntimeError, "Run 3 attempt 1.*no receipt"):
            publisher.main()
        self.session.post.assert_not_called()
        self.assertFalse(json.loads(self.filename.read_text(encoding="utf-8"))["prepared"])

    def test_repeated_checkpoint_keeps_newer_history_and_does_not_read_an_expired_source(self):
        with self.checkpoint_env():
            publisher.main()
        covered = json.loads(self.filename.read_text(encoding="utf-8"))["covered_attempts"]
        newer = self.add_run(history_run(3, 3, conclusion="failure"))
        newer_stream = journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43"),
                               entry(id=3, url="https://github.com/ArcaneSS14/arcane/pull/44"))
        accepted = {"run_id": "1", "attempt": 1, "version": self.base["head_sha"], "changelog_sha256": "a" * 64}
        frozen = {"future": list(render_entry(entry(id=4, url="https://github.com/ArcaneSS14/arcane/pull/45")))}
        self.add_receipt(newer, {"prepared": True, "snapshot": snapshot(newer, newer_stream),
                                "covered_attempts": covered, "accepted_base": accepted,
                                "confirmed": ["later-confirmed"], "pending": ["later-uncertain"], "planned": frozen})
        self.artifact["expired"] = True
        self.checkpoint_mocks[3].side_effect = AssertionError("old source artifact must not be read again")
        self.checkpoint_mocks[3].reset_mock()
        self.checkpoint_mocks[4].reset_mock()
        state = DeliveryState(self.filename)
        with self.checkpoint_env():
            self.assertEqual(publisher.get_last_changelog(state), newer_stream)
        self.checkpoint_mocks[3].assert_not_called()
        self.checkpoint_mocks[4].assert_not_called()
        self.assertEqual(state.accepted_base, accepted)
        self.assertEqual(state.confirmed, {"later-confirmed"})
        self.assertEqual(state.pending, {"later-uncertain"})
        self.assertEqual(state.planned, frozen)
        with self.checkpoint_env(outcome="none"), self.assertRaisesRegex(ValueError, "cannot be replaced"):
            publisher.get_last_changelog(DeliveryState(self.filename))

    def test_none_cannot_discard_known_confirmed_parts(self):
        later = self.add_run(history_run(3, 3, conclusion="failure"))
        changed = entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")
        card = next(render_entry(changed))
        self.add_receipt(later, {"prepared": True, "snapshot": snapshot(self.base, journal(entry())),
                                "planned": {changed["url"]: [card]}, "confirmed": [delivery.message_key(card)]})
        with self.checkpoint_env(outcome="none"), self.assertRaisesRegex(ValueError, "contradicts known confirmed"):
            publisher.main()
        self.session.post.assert_not_called()

    def test_all_preserves_pending_hashes_until_the_operator_resolves_them(self):
        later = self.add_run(history_run(3, 3, conclusion="failure"))
        self.add_receipt(later, {"prepared": True, "snapshot": snapshot(self.base, journal(entry())), "pending": ["a" * 64]})
        with self.checkpoint_env(), self.assertRaisesRegex(RuntimeError, "previous Discord delivery is uncertain"):
            publisher.main()
        self.assertEqual(json.loads(self.filename.read_text(encoding="utf-8"))["pending"], ["a" * 64])
        self.session.post.assert_not_called()

    def test_checkpoint_artifact_must_belong_to_the_selected_run_and_match_the_cdn(self):
        with self.checkpoint_env(artifact_id=999), self.assertRaisesRegex(ValueError, "artifact.*selected run"):
            publisher.main()
        self.checkpoint_mocks[3].assert_not_called()
        self.checkpoint_mocks[3].side_effect = lambda s, a, f, archive=None: "B" * 64 if f == "client-sha256.txt" else self.exact
        with self.checkpoint_env(), self.assertRaisesRegex(RuntimeError, "No available.*matches"):
            publisher.main()
        self.session.post.assert_not_called()
        self.assertFalse(json.loads(self.filename.read_text(encoding="utf-8"))["prepared"])

    def test_checkpoint_cannot_use_an_artifact_from_a_later_attempt_or_missing_times(self):
        for created, started in (("2026-11-03T09:00:00Z", "2026-11-02T10:00:00Z"),
                                 (None, "2026-11-02T10:00:00Z"), ("2026-11-02T09:30:00Z", None),
                                 ("invalid", "2026-11-02T10:00:00Z")):
            with self.subTest(created=created, started=started):
                self.artifact["created_at"] = created
                self.steps[2, 1]["started_at"] = started
                with self.checkpoint_env(), self.assertRaisesRegex(ValueError, "before its recorded Discord attempt"):
                    publisher.main()
        self.checkpoint_mocks[3].assert_not_called()
        self.checkpoint_mocks[4].assert_not_called()
        self.session.post.assert_not_called()

    def test_checkpoint_requires_the_recorded_producer_repository_workflow_branch_and_attempt(self):
        original = self.lost.copy()
        for changes in ({"repository": {"full_name": "other/repo"}}, {"workflow_url": "other"}, {"head_branch": "release"}):
            with self.subTest(changes=changes):
                self.lost.update(changes)
                with self.checkpoint_env(), self.assertRaisesRegex(ValueError, "this workflow, repository and branch"):
                    publisher.main()
                self.lost.clear()
                self.lost.update(original)
        with self.checkpoint_env(attempt=2), self.assertRaisesRegex(ValueError, "attempt that did not run"):
            publisher.main()
        self.steps.pop((2, 1))
        with self.checkpoint_env(), self.assertRaisesRegex(ValueError, "no recorded Discord attempt"):
            publisher.main()
        self.session.post.assert_not_called()

    def test_partial_checkpoint_is_rejected_without_using_a_new_renderer(self):
        with self.checkpoint_env(outcome="partial"), self.assertRaisesRegex(ValueError, "partial deliveries require their original receipt"):
            publisher.main()
        self.session.post.assert_not_called()

    def test_expired_latest_receipt_cannot_be_skipped_by_an_all_assertion(self):
        self.inventory[2].append({"id": 21, "name": "changelog-delivery-1", "created_at": self.lost["updated_at"], "expired": True})
        with self.checkpoint_env(), patch.object(delivery, "read_artifact", wraps=read_delivery_artifact) as load:
            with self.assertRaisesRegex(RuntimeError, "expired"):
                publisher.main()
        self.assertEqual(load.call_args.args[1]["id"], 21)
        self.api.get.assert_not_called()
        self.checkpoint_mocks[3].assert_not_called()
        self.session.post.assert_not_called()


class DeliveryCompactionTest(unittest.TestCase):
    def test_completion_removes_covered_plans_but_retains_an_unfinished_entry(self):
        covered = entry(media=["https://example.org/a.png"])
        future = entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43", changes=[{"type": "Add", "message": "A" * 5000}])
        with tempfile.TemporaryDirectory() as directory:
            state = DeliveryState(Path(directory) / "delivery.json")
            payload = next(render_entry(covered))
            state.deliver_entry(covered, render_entry, Mock(side_effect=[link_fallback(payload), {"message_id": "123"}, {"message_id": "124"}]))
            with self.assertRaises(RejectedDelivery):
                state.deliver_entry(future, render_entry, Mock(side_effect=[{"message_id": "125"}, RejectedDelivery("HTTP 429")]))
            frozen = state.planned[future["url"]]
            state.complete(journal(covered), "version", 1, 1, [covered["url"]])
            restored = DeliveryState(state.filename)
            restored.absorb(json.loads(state.filename.read_text(encoding="utf-8")))
            self.assertEqual(restored.planned, {future["url"]: frozen})
            self.assertFalse(restored.fallbacks)
            self.assertEqual(len(restored.confirmed), 1)
            replay = Mock(return_value={"message_id": "126"})
            restored.deliver_entry(future, render_entry, replay)
            replay.assert_called_once_with(frozen[1])

    def test_completed_hash_resolutions_stay_idempotent_without_retaining_payloads(self):
        for resolution in ("confirmed", "retry"):
            with self.subTest(resolution=resolution), tempfile.TemporaryDirectory() as directory:
                state = DeliveryState(Path(directory) / "delivery.json")
                with self.assertRaises(RuntimeError):
                    state.deliver_entry(entry(), render_entry, Mock(side_effect=RuntimeError("response lost")))
                key, = state.pending
                state.recover(**{resolution: [key]})
                state.deliver_entry(entry(), render_entry, Mock(return_value={"message_id": "123"}))
                state.complete(journal(entry()), "version", 1, 1, [entry()["url"]])
                restored = DeliveryState(state.filename)
                restored.absorb(json.loads(state.filename.read_text(encoding="utf-8")))
                restored.recover(**{resolution: [key]})
                self.assertEqual(restored.resolutions, {key: resolution})
                self.assertFalse(restored.messages)
                self.assertFalse(restored.confirmed)
                self.assertFalse(restored.planned)
                self.assertFalse(restored.pending)

    def test_unreadable_receipt_is_rejected_before_post_and_keeps_last_readable_file(self):
        with tempfile.TemporaryDirectory() as directory:
            state = DeliveryState(Path(directory) / "delivery.json")
            state.save()
            previous = state.filename.read_bytes()
            send = Mock()
            with patch.object(delivery, "ARTIFACT_DOWNLOAD_LIMIT", len(previous) + delivery.RECEIPT_ZIP_METADATA_ALLOWANCE + 100):
                with self.assertRaisesRegex(RuntimeError, "archive write limit"):
                    state.deliver_entry(entry(), render_entry, send)
            send.assert_not_called()
            self.assertEqual(state.filename.read_bytes(), previous)


class DeliveryInterfaceTest(unittest.TestCase):
    def test_debug_preview_uses_real_cards_without_credentials_or_network(self):
        with tempfile.TemporaryDirectory() as directory:
            previous = Path(directory) / "before.yml"
            current = Path(directory) / "current.yml"
            output = Path(directory) / "preview.json"
            previous.write_text(journal(entry()), encoding="utf-8")
            current.write_text(journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43", media=["https://example.org/a.png"])), encoding="utf-8")
            with patch.dict(os.environ, {"SS14_CHANGELOG_DEBUG": "1", "CHANGELOG_DEBUG_BASE": str(previous), "CHANGELOG_DEBUG_OUTPUT": str(output)}, clear=True), patch.object(publisher, "CHANGELOG_FILE", str(current)), patch.object(publisher, "DISCORD_WEBHOOK_URL", None), patch.object(publisher.requests, "Session") as session:
                publisher.main()
                session.assert_not_called()
            self.assertEqual(len(json.loads(output.read_text(encoding="utf-8"))), 1)
            self.assertIn("https://example.org/a.png", output.read_text(encoding="utf-8"))

    def test_debug_flag_cannot_turn_an_actions_delivery_into_a_false_success(self):
        with patch.dict(os.environ, {"SS14_CHANGELOG_DEBUG": "1", "GITHUB_ACTIONS": "true"}), patch.object(publisher.requests, "Session") as session:
            with self.assertRaisesRegex(ValueError, "offline"):
                publisher.main()
            session.assert_not_called()

    def assert_invalid_webhook_receipt(self, webhook, error, message):
        for arguments in ([], ["--preflight"]):
            with self.subTest(arguments=arguments), tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / "delivery.json"
                with patch.dict(os.environ, {"CHANGELOG_DELIVERY_STATE": str(path)}, clear=True), \
                     patch.object(publisher, "DISCORD_WEBHOOK_URL", webhook), \
                     patch.object(publisher.requests, "Session") as session:
                    with self.assertRaisesRegex(error, message):
                        publisher.main(arguments)
                    session.assert_not_called()
                self.assertFalse(json.loads(path.read_text(encoding="utf-8"))["prepared"])

    def test_missing_webhook_leaves_an_unprepared_receipt_without_api_access(self):
        self.assert_invalid_webhook_receipt(None, RuntimeError, "CHANGELOG_DISCORD_WEBHOOK")

    def test_malformed_webhook_leaves_an_unprepared_receipt_without_api_access(self):
        self.assert_invalid_webhook_receipt("http://example.org/not-a-webhook", ValueError, "Discord HTTPS webhook")

    def test_plain_webhook_waits_and_preserves_thread(self):
        with patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token?thread_id=456&wait=false"):
            url = publisher.discord_webhook_url()
            self.assertIn("wait=true", url)
            self.assertIn("thread_id=456", url)
            self.assertNotIn("with_components", url)

    def test_cdn_notice_preserves_configured_role_and_truthful_title(self):
        with patch.dict(os.environ, {"GITHUB_REPOSITORY": "ArcaneSS14/arcane", "GITHUB_SHA": "a" * 40}), patch.object(publisher, "PUBLISH_ROLE_ID", "456"), patch.object(publisher, "send_discord_payload") as send:
            publisher.send_publish_notification(Mock())
        payload = send.call_args.args[1]
        self.assertEqual(payload["content"], "<@&456>")
        self.assertEqual(payload["allowed_mentions"], {"parse": [], "roles": ["456"]})
        self.assertEqual(payload["embeds"][0]["title"], "✅ Сборка опубликована")
        self.assertIn("CDN", payload["embeds"][0]["description"])
        self.assertIn("доступна для обновления сервера", payload["embeds"][0]["description"])


class ExpiredRecoveryTest(unittest.TestCase):
    setUp = DeliveryHistoryTest.setUp
    add_run = DeliveryHistoryTest.add_run
    add_receipt = DeliveryHistoryTest.add_receipt

    def test_explicit_newer_checkpoint_supersedes_an_older_expired_receipt(self):
        old = self.add_run(history_run(1, 1, head_branch="release", conclusion="failure"))
        self.inventory[old["id"]] = [{"id": 11, "name": "changelog-delivery-1", "created_at": old["updated_at"], "expired": True}]
        self.current["head_branch"] = "release"
        new = history_run(2, 2, head_branch="release")
        self.known_runs[2] = new
        exact = journal(entry())
        self.add_receipt(new, {"prepared": True, "snapshot": snapshot(new, exact)})
        self.api.get.side_effect = lambda url, **kwargs: (
            archive_response({"delivery.json": json.dumps(self.receipts[21])}) if url.endswith("/21/zip")
            else response(data={"status": "ahead"}))
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "2"}), \
             patch.object(delivery, "read_artifact", wraps=read_delivery_artifact) as load:
            self.assertEqual(publisher.get_last_changelog(DeliveryState(self.filename)), exact)
        self.assertTrue(load.called)
        self.assertTrue(all(call.args[1]["id"] == 21 for call in load.call_args_list))
        self.assertTrue(any(call.args[0].endswith("/21/zip") for call in self.api.get.call_args_list))

    def test_newer_unknown_receipt_still_blocks_an_older_override(self):
        old = self.add_run(history_run(1, 1))
        self.add_receipt(old, {"prepared": True, "snapshot": snapshot(old, journal(entry()))})
        newer = self.add_run(history_run(2, 2, conclusion="failure"))
        self.inventory[newer["id"]] = [{"id": 21, "name": "changelog-delivery-1", "created_at": newer["updated_at"], "expired": True}]
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}), patch.object(delivery, "read_artifact", wraps=read_delivery_artifact) as load:
            with self.assertRaisesRegex(RuntimeError, "expired"):
                publisher.get_last_changelog(DeliveryState(self.filename))
        self.assertEqual(load.call_args_list[0].args[1]["id"], 21)
        self.api.get.assert_not_called()


class DeliveryRegressionTest(unittest.TestCase):
    def test_numeric_legacy_identity_cannot_silently_change_its_owner_or_contents(self):
        old = {"Entries": [entry(url=None)]}
        for field in ("author", "time", "changes"):
            replacement = {"author": "Another author", "time": "2026-12-01T10:00:00Z", "changes": [{"type": "Add", "message": "Another merge"}]}
            changed = entry(url=None, **{field: replacement[field]})
            with self.subTest(field=field), self.assertRaisesRegex(RuntimeError, "numeric ID"):
                list(publisher.diff_changelog(old, {"Entries": [changed]}))

    def test_delivery_delta_is_chronological_without_reordering_the_stored_journal(self):
        old = {"Entries": [entry()]}
        current = {"Entries": [entry(),
            entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43", time="2026-12-01T10:00:00Z"),
            entry(id=3, url="https://github.com/ArcaneSS14/arcane/pull/44", time="2026-06-01T10:00:00Z")]}
        self.assertEqual([e["id"] for e in publisher.diff_changelog(old, current)], [3, 2])
        self.assertEqual([e["id"] for e in current["Entries"]], [1, 2, 3])

    def test_duplicate_snapshot_names_are_selected_by_cdn_hash_instead_of_age(self):
        saved = [{"id": number, "archive_download_url": f"https://api.github.com/artifacts/{number}/zip"} for number in (2, 1, 3)]
        saved[-1]["expired"] = True
        exact = journal(entry()) + "# packaged on the CDN\n"
        values = {1: {"client-sha256.txt": "A" * 64, "ArcaneChangelog.yml": exact},
                  2: {"client-sha256.txt": "B" * 64}}
        session = Mock()
        session.get.side_effect = lambda url, **kwargs: archive_response(values[int(url.split("/")[-2])])
        self.assertEqual(publisher.matching_published_snapshot(session, saved, "a" * 64), exact)
        self.assertEqual(session.get.call_count, 2)
        self.assertEqual([call.args[0] for call in session.get.call_args_list], [artifact["archive_download_url"] for artifact in saved[:2]])
        with self.assertRaisesRegex(RuntimeError, "No available.*matches"):
            publisher.matching_published_snapshot(session, saved, "c" * 64)

    def test_same_client_hash_requires_identical_journal_bytes(self):
        values = {1: {"client-sha256.txt": "A" * 64, "ArcaneChangelog.yml": journal(entry())},
                  2: {"client-sha256.txt": "a" * 64, "ArcaneChangelog.yml": journal(entry())}}
        saved = [{"id": number, "archive_download_url": f"https://api.github.com/artifacts/{number}/zip"} for number in values]
        session = Mock()
        session.get.side_effect = lambda url, **kwargs: archive_response(values[int(url.split("/")[-2])])
        self.assertEqual(publisher.matching_published_snapshot(session, saved, "a" * 64), journal(entry()))
        values[2]["ArcaneChangelog.yml"] += "# different packaged journal\n"
        with self.assertRaisesRegex(RuntimeError, "same client hash.*different journals"):
            publisher.matching_published_snapshot(session, saved, "a" * 64)


class CrossBranchRecoveryTest(unittest.TestCase):
    setUp = DeliveryHistoryTest.setUp
    add_run = DeliveryHistoryTest.add_run
    add_receipt = DeliveryHistoryTest.add_receipt

    def test_foreign_receipt_cannot_hide_a_lost_attempt_of_the_bootstrapped_branch(self):
        self.current["head_branch"] = "release"
        base = self.add_run(history_run(1, 1))
        lost = self.add_run(history_run(2, 2, head_branch="release", conclusion="failure"))
        later = self.add_run(history_run(3, 3))
        self.protocols[2] = {"receipts": True, "snapshot": True, "generated": True}
        self.add_receipt(base, {"prepared": True, "snapshot": snapshot(base, journal(entry()))})
        self.add_receipt(later, {"prepared": True, "snapshot": snapshot(later, journal(entry()))})
        exact = journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43"))
        path = self.directory / "ArcaneChangelog.yml"
        path.write_text(exact, encoding="utf-8")
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}), \
             patch.object(publisher, "CHANGELOG_FILE", str(path)), \
             patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), \
             patch.object(publisher.requests, "Session") as discord:
            for updated in ("2026-11-02T10:10:00Z", "2026-11-04T10:10:00Z"):
                lost["updated_at"] = updated
                with self.subTest(updated=updated), self.assertRaisesRegex(RuntimeError, "Run 2 attempt 1.*no receipt"):
                    publisher.main(["--preflight"])
                self.assertFalse(json.loads(self.filename.read_text(encoding="utf-8"))["prepared"])
            publisher.delivery_attempt.assert_any_call(self.api, publisher.GITHUB_API_URL, "ArcaneSS14/arcane", 2, 1)

            self.steps[2, 1]["started_at"] = "2026-11-02T10:00:00Z"
            self.inventory[2] = [{"id": 201, "name": "published-changelog", "created_at": "2026-11-02T09:30:00Z",
                                  "archive_download_url": "https://api.github.com/artifacts/201/zip"}]
            self.api.get.side_effect = lambda url, **kwargs: (
                archive_response({"client-sha256.txt": "a" * 64, "ArcaneChangelog.yml": exact}) if url.endswith("/201/zip")
                else response(data={"status": "ahead"}))
            checkpoint = [{"run_id": "2", "attempt": 1, "artifact_id": 201, "outcome": "all"}]
            with patch.dict(os.environ, {"CHANGELOG_RECOVERY_CHECKPOINTS": json.dumps(checkpoint)}), \
                 patch("publish_multi_request.get_public_client_hash", return_value="a" * 64):
                publisher.main(["--preflight"])
            self.assertEqual(json.loads(self.filename.read_text(encoding="utf-8"))["snapshot"]["changelog"], exact)
            discord.assert_not_called()

    def assert_repeated_base_ancestry(self, branch):
        self.current["head_branch"] = branch
        base = self.add_run(history_run(1, 1))
        exact = journal(entry())
        self.add_receipt(base, {"prepared": True, "snapshot": snapshot(base, exact)})
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}):
            original = DeliveryState(self.filename)
            publisher.get_last_changelog(original)
            prior = self.add_run(history_run(2, 2, head_branch=branch))
            self.add_receipt(prior, {"prepared": True, "snapshot": snapshot(prior, exact), "accepted_base": original.accepted_base})
            self.inventory[1][0]["expired"] = True
            self.current["head_sha"] = "f" * 40
            self.api.get.return_value = response(data={"status": "diverged"})
            self.mocks[5].reset_mock()
            with self.assertRaisesRegex(ValueError, "ancestor"):
                publisher.get_last_changelog(DeliveryState(self.filename))
            self.assertIn(f"{base['head_sha']}...{self.current['head_sha']}", self.api.get.call_args.args[0])
            self.api.get.return_value = response(data={"status": "ahead"})
            self.assertEqual(publisher.get_last_changelog(DeliveryState(self.filename)), exact)
        self.assertTrue(all(call.args[1]["id"] == 21 for call in self.mocks[5].call_args_list))

    def test_repeated_foreign_base_rechecks_ancestry_without_reading_its_expired_receipt(self):
        self.assert_repeated_base_ancestry("release")

    def test_repeated_same_branch_base_rechecks_ancestry_without_reading_its_expired_receipt(self):
        self.assert_repeated_base_ancestry("master")

    def assert_repeated_base_input(self, branch):
        self.current["head_branch"] = branch
        base = self.add_run(history_run(1, 1), journal(entry()))
        changed = entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43", changes=[{"type": "Add", "message": "A" * 5000}])
        exact = journal(entry(), changed)
        path = self.directory / "ArcaneChangelog.yml"
        path.write_text(exact, encoding="utf-8")
        session = MagicMock()
        session.__enter__.return_value = session
        session.post.side_effect = [response(data={"id": "123"}), response(403)]
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": str(base["id"])}), \
             patch.object(publisher, "CHANGELOG_FILE", str(path)), \
             patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), \
             patch.object(publisher.requests, "Session", return_value=session):
            with self.assertRaises(RejectedDelivery):
                publisher.main()
            saved = json.loads(self.filename.read_text(encoding="utf-8"))
            accepted = saved["accepted_base"]
            self.assertEqual(accepted["run_id"], "1")
            self.add_receipt(self.current, saved, attempt=1)
            self.current["run_attempt"] = 2
            os.environ["GITHUB_RUN_ATTEMPT"] = "2"
            session.post.side_effect = None
            session.post.return_value = response(data={"id": "124"})
            session.post.reset_mock()
            publisher.main()
            self.assertEqual(session.post.call_count, 1)
            completed = json.loads(self.filename.read_text(encoding="utf-8"))
            self.assertEqual(completed["snapshot"]["changelog"], exact)
            self.assertEqual(completed["accepted_base"], accepted)
            self.add_receipt(self.current, completed, attempt=2)
            self.current["run_attempt"] = 3
            os.environ["GITHUB_RUN_ATTEMPT"] = "3"
            session.post.reset_mock()
            publisher.main()
            session.post.assert_not_called()
            self.assertEqual(json.loads(self.filename.read_text(encoding="utf-8"))["snapshot"]["changelog"], exact)

    def test_cross_branch_bootstrap_input_is_idempotent_after_partial_and_complete_delivery(self):
        self.assert_repeated_base_input("release")

    def test_same_branch_baseline_input_does_not_restore_an_old_snapshot_on_rerun(self):
        self.assert_repeated_base_input("master")

    def test_imported_foreign_base_marker_cannot_bypass_first_bootstrap_ancestry(self):
        self.current["head_branch"] = "release"
        base = self.add_run(history_run(1, 1))
        later = self.add_run(history_run(2, 2))
        exact = journal(entry())
        self.add_receipt(base, {"prepared": True, "snapshot": snapshot(base, exact)})
        self.add_receipt(later, {"prepared": True, "snapshot": snapshot(later, exact),
                                 "accepted_base": {"run_id": "1", "attempt": 1, "version": base["head_sha"], "changelog_sha256": "a" * 64}})
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}), \
             patch.object(publisher, "require_ancestor", side_effect=ValueError("not an ancestor")) as ancestry:
            with self.assertRaisesRegex(ValueError, "not an ancestor"):
                publisher.get_last_changelog(DeliveryState(self.filename))
        ancestry.assert_called_once_with(self.api, "ArcaneSS14/arcane", base["head_sha"], self.current["head_sha"])

    def test_bootstrap_retains_later_partial_sends_from_the_selected_branch(self):
        self.current["head_branch"] = "release"
        base = self.add_run(history_run(1, 1))
        partial = self.add_run(history_run(2, 2, conclusion="failure"))
        exact = journal(entry())
        completed = snapshot(base, exact)
        self.add_receipt(base, {"prepared": True, "snapshot": completed})
        self.add_receipt(partial, {"prepared": True, "snapshot": completed, "confirmed": ["saved"], "pending": ["uncertain"], "planned": {"PR": ["frozen"]}})
        state = DeliveryState(self.filename)
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}):
            self.assertEqual(publisher.get_last_changelog(state), exact)
        self.assertEqual(state.confirmed, {"saved"})
        self.assertEqual(state.pending, {"uncertain"})
        self.assertEqual(state.planned, {"PR": ["frozen"]})

    def test_cross_branch_override_cannot_discard_its_own_prepared_receipt(self):
        self.current["head_branch"] = "release"
        base = self.add_run(history_run(1, 1))
        own_partial = self.add_run(history_run(2, 2, head_branch="release", conclusion="failure"))
        other_partial = self.add_run(history_run(3, 3, conclusion="failure"))
        completed = snapshot(base, journal(entry()))
        self.add_receipt(base, {"prepared": True, "snapshot": completed})
        self.add_receipt(own_partial, {"prepared": True, "snapshot": completed, "pending": ["own-uncertain"]})
        self.add_receipt(other_partial, {"prepared": True, "snapshot": completed, "pending": ["other-uncertain"]})
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}):
            with self.assertRaisesRegex(ValueError, "without prepared delivery receipts"):
                publisher.get_last_changelog(DeliveryState(self.filename))
        self.assertEqual([call.args[1]["id"] for call in self.mocks[5].call_args_list], [21])

    def test_unprepared_attempt_does_not_prevent_branch_bootstrap(self):
        self.current["head_branch"] = "release"
        base = self.add_run(history_run(1, 1))
        unprepared = self.add_run(history_run(2, 2, head_branch="release", conclusion="failure"))
        exact = journal(entry())
        self.add_receipt(base, {"prepared": True, "snapshot": snapshot(base, exact)})
        self.add_receipt(unprepared, {"prepared": False})
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}):
            self.assertEqual(publisher.get_last_changelog(DeliveryState(self.filename)), exact)


if __name__ == "__main__":
    unittest.main()
