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

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
publisher = importlib.import_module("actions_changelogs_since_last_run")
from changelog.discord import render_entry, text_length, link_fallback, escape_text
from changelog.delivery import DeliveryState, RejectedDelivery
from changelog import delivery


def response(status=200, data=None, links=None):
    result = Mock(status_code=status, links=links or {})
    result.json.return_value = data if data is not None else {"id": "123"}
    return result


def entry(**changes):
    return {"id": 1, "author": "Автор", "url": "https://github.com/ArcaneSS14/arcane/pull/42",
            "time": "2026-11-04T10:00:00+00:00", "changes": [{"type": "Fix", "message": "Исправлена ошибка."}], **changes}


class DiscordChangelogTest(unittest.TestCase):
    def test_russian_card_preserves_author_pr_and_experimental_label(self):
        card, = render_entry(entry(labels=["Intent: Experimental"]))
        text = "\n".join(c.get("content", "") for c in card["components"][0]["components"])
        for expected in ("Автор", "PR #42", "Исправлено", "Исправлена ошибка.", "Экспериментальные"):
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
            restored.absorb(json.loads(filename.read_text()))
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
            restored.absorb(json.loads(filename.read_text()))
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
            restored.absorb(json.loads(filename.read_text()))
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
        stream = io.BytesIO()
        with zipfile.ZipFile(stream, "w") as archive:
            archive.writestr("ArcaneChangelog.yml", "Entries: []")
            archive.writestr("../unexpected.txt", "never extracted")
        downloaded = MagicMock(status_code=200)
        downloaded.__enter__.return_value = downloaded
        downloaded.iter_content.return_value = [stream.getvalue()]
        session = Mock()
        session.get.return_value = downloaded
        self.assertEqual(delivery.read_artifact(session, {"archive_download_url": "https://api.github.com/archive"}, "ArcaneChangelog.yml"), "Entries: []")



    def test_preflight_failure_preserves_the_previous_attempts_confirmations(self):
        run = {"id": 5, "run_attempt": 2, "status": "completed"}
        saved = [{"name": f"changelog-delivery-{i}", "created_at": f"2026-11-0{i}"} for i in (1, 2)]
        with tempfile.TemporaryDirectory() as directory, \
             patch.object(delivery, "artifacts", return_value=saved), \
             patch.object(delivery, "read_artifact", side_effect=['{"prepared": false}', '{"prepared": true, "confirmed": ["old"]}']):
            state = DeliveryState(Path(directory) / "delivery.json")
            session = Mock()
            delivery.restore_receipts(session, "https://api.github.com", "ArcaneSS14/arcane", [run], state)
            self.assertIn("old", state.confirmed)
            session.get.assert_not_called()


    def test_restored_operator_resolution_does_not_resurrect_an_old_uncertain_send(self):
        runs = [{"id": i, "run_attempt": 1, "status": "completed", "updated_at": f"2026-11-0{i}"} for i in (1, 2)]
        with tempfile.TemporaryDirectory() as directory, \
             patch.object(delivery, "artifacts", side_effect=lambda s, a, r, run: [{"name": "changelog-delivery-1", "created_at": f"2026-11-0{run}", "run": run}]), \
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
             patch.object(delivery, "artifacts", side_effect=lambda s, a, r, run: [{"name": "changelog-delivery-1", "created_at": f"2026-11-0{run}T09:00:00Z", "run": run}]), \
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


class DeliveryHistoryTest(unittest.TestCase):
    """Exercise the transition from old Git journals to durable delivery state."""

    def setUp(self):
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
        patchers = [
            patch.dict(os.environ, {"GITHUB_REPOSITORY": "ArcaneSS14/arcane", "GITHUB_RUN_ID": "99",
                "GITHUB_SHA": self.current["head_sha"], "GITHUB_TOKEN": "mock", "CHANGELOG_DELIVERY_STATE": str(self.filename)}, clear=True),
            patch.object(publisher, "github_session", return_value=self.api),
            patch.object(publisher, "get_current_run", side_effect=lambda s, r, i: self.known_runs[int(i)]),
            patch.object(publisher, "get_past_runs", side_effect=lambda s, r: iter(self.runs)),
            patch.object(delivery, "artifacts", side_effect=lambda s, a, r, i: self.inventory.get(int(i), [])),
            patch.object(delivery, "read_artifact", side_effect=lambda s, a, f: json.dumps(self.receipts[a["id"]])),
            patch.object(publisher, "producer_protocol", side_effect=lambda s, r, run: self.protocols.get(run["id"], {"receipts": False, "snapshot": False, "generated": False})),
            patch.object(publisher, "delivery_attempt", side_effect=lambda s, a, r, i, attempt: self.steps.get((i, attempt))),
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
            "name": f"changelog-delivery-{attempt}", "created_at": created or run["updated_at"]})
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
        self.assertFalse(json.loads(self.filename.read_text())["prepared"])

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

    def test_preflight_does_not_advance_the_completed_snapshot(self):
        legacy = self.add_run(history_run(1, 1), journal(entry()))
        path = self.directory / "ArcaneChangelog.yml"
        path.write_text(journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")))
        with patch.object(publisher, "CHANGELOG_FILE", str(path)), patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), patch.object(publisher.requests, "Session") as session:
            publisher.main(["--preflight"])
            session.assert_not_called()
        self.assertEqual(json.loads(self.filename.read_text())["snapshot"]["run_id"], str(legacy["id"]))

    def test_delivery_saves_exact_packaged_snapshot_before_optional_notice(self):
        self.add_run(history_run(1, 1), journal(entry()))
        path = self.directory / "ArcaneChangelog.yml"
        exact = "\ufeff" + journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43")) + "# packaged content, absent from Git\n"
        path.write_text(exact)
        session = MagicMock()
        session.__enter__.return_value = session
        session.post.return_value = response(data={"id": "123"})
        with patch.object(publisher, "CHANGELOG_FILE", str(path)), patch.object(publisher, "DISCORD_WEBHOOK_URL", "https://discord.com/api/webhooks/123/test-token"), patch.object(publisher.requests, "Session", return_value=session):
            publisher.main()
            saved = self.filename.read_text()
            self.assertEqual(json.loads(saved)["snapshot"]["changelog"], exact)
            self.assertEqual(json.loads(saved)["snapshot"]["run_id"], "99")
            session.post.return_value = response(403)
            with self.assertRaises(RejectedDelivery):
                publisher.main(["--publish-notification"])
            self.assertEqual(self.filename.read_text(), saved)


class PublicationProtocolTest(unittest.TestCase):
    def test_protocol_is_read_from_actual_workflow_and_python_source(self):
        run = history_run(1, 1)
        old_workflow = "jobs:\n  build:\n    steps:\n    - run: Tools/actions_changelogs_since_last_run.py\n"
        for workflow, source, expected in (
            (old_workflow, "import requests\n", False),
            (old_workflow, "from changelog.delivery import DeliveryState\n", True),
            (old_workflow + "      env:\n        CHANGELOG_DELIVERY_STATE: /tmp/delivery.json\n", "import requests\n", True),
        ):
            with self.subTest(expected=expected), patch.object(publisher, "file_at_revision", side_effect=[workflow, source]) as read:
                mode = publisher.producer_protocol(Mock(), "ArcaneSS14/arcane", run)
                self.assertEqual(mode["receipts"], expected)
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
        session.get.side_effect = [response(data={"workflow_runs": [foreign]}, links={"next": {"url": "https://api.github.com/page2"}}), response(data={"workflow_runs": [same]})]
        self.assertEqual(list(publisher.get_past_runs(session, current)), [same])
        params = session.get.call_args_list[0].kwargs["params"]
        self.assertEqual(params["branch"], "master")
        self.assertNotIn("created", params)
        self.assertNotIn("status", params)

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
            with patch("publish_multi_request.get_public_client_hash", return_value="A" * 64), patch.dict(os.environ, {"GITHUB_REPOSITORY": "ArcaneSS14/arcane", "GITHUB_RUN_ID": "99", "CHANGELOG_PUBLISHED_RUN_ID": "1", "CHANGELOG_CLIENT_HASH_FILE": str(hash_path)}, clear=True), patch.object(publisher, "CHANGELOG_FILE", str(path)), patch.object(publisher, "github_session", return_value=session), patch.object(publisher, "get_current_run", side_effect=lambda s, r, i: current if i == "99" else selected), patch.object(publisher, "artifacts", return_value=[{"name": "published-changelog"}]) as list_artifacts, patch.object(publisher, "read_artifact", side_effect=lambda s, a, f: exact if f == "ArcaneChangelog.yml" else "A" * 64 + "\n"), patch.object(publisher, "get_last_changelog_by_sha") as git:
                publisher.main(["--restore-published-snapshot"])
                self.assertEqual(path.read_text(), exact)
                self.assertEqual(hash_path.read_text(), "a" * 64 + "\n")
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
        with tempfile.TemporaryDirectory() as directory, patch("publish_multi_request.get_public_client_hash", return_value="A" * 64), patch.dict(os.environ, {"GITHUB_REPOSITORY": "ArcaneSS14/arcane", "GITHUB_RUN_ID": "99", "CHANGELOG_PUBLISHED_RUN_ID": "1", "CHANGELOG_CLIENT_HASH_FILE": str(Path(directory) / "hash")}, clear=True), patch.object(publisher, "CHANGELOG_FILE", str(Path(directory) / "journal")), patch.object(publisher, "github_session", return_value=MagicMock()), patch.object(publisher, "get_current_run", side_effect=[current, selected]), patch.object(publisher, "artifacts", return_value=[{"name": "published-changelog"}]), patch.object(publisher, "read_artifact", return_value="not a hash"):
            with self.assertRaisesRegex(RuntimeError, "SHA256"):
                publisher.restore_published_snapshot()
            self.assertEqual(list(Path(directory).iterdir()), [])


class DeliveryRecoveryTest(unittest.TestCase):
    def test_state_is_written_before_post_and_operator_resolution_resumes_it(self):
        payload = next(render_entry(entry()))
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "delivery.json"
            state = DeliveryState(path)
            def uncertain(message):
                saved = json.loads(path.read_text())
                self.assertEqual(saved["pending"], [delivery.message_key(message)])
                raise RuntimeError("no response")
            with self.assertRaises(RuntimeError):
                state.deliver(payload, uncertain)
            restored = DeliveryState(path)
            restored.absorb(json.loads(path.read_text()))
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


class DeliveryInterfaceTest(unittest.TestCase):
    def test_debug_preview_uses_real_cards_without_credentials_or_network(self):
        with tempfile.TemporaryDirectory() as directory:
            previous = Path(directory) / "before.yml"
            current = Path(directory) / "current.yml"
            output = Path(directory) / "preview.json"
            previous.write_text(journal(entry()))
            current.write_text(journal(entry(), entry(id=2, url="https://github.com/ArcaneSS14/arcane/pull/43", media=["https://example.org/a.png"])))
            with patch.dict(os.environ, {"SS14_CHANGELOG_DEBUG": "1", "CHANGELOG_DEBUG_BASE": str(previous), "CHANGELOG_DEBUG_OUTPUT": str(output)}, clear=True), patch.object(publisher, "CHANGELOG_FILE", str(current)), patch.object(publisher, "DISCORD_WEBHOOK_URL", None), patch.object(publisher.requests, "Session") as session:
                publisher.main()
                session.assert_not_called()
            self.assertEqual(len(json.loads(output.read_text())), 1)
            self.assertIn("https://example.org/a.png", output.read_text())

    def test_debug_flag_cannot_turn_an_actions_delivery_into_a_false_success(self):
        with patch.dict(os.environ, {"SS14_CHANGELOG_DEBUG": "1", "GITHUB_ACTIONS": "true"}), patch.object(publisher.requests, "Session") as session:
            with self.assertRaisesRegex(ValueError, "offline"):
                publisher.main()
            session.assert_not_called()

    def test_missing_webhook_is_an_error_before_api_access(self):
        with patch.dict(os.environ, {}, clear=True), patch.object(publisher, "DISCORD_WEBHOOK_URL", None), patch.object(publisher.requests, "Session") as session:
            with self.assertRaisesRegex(RuntimeError, "CHANGELOG_DISCORD_WEBHOOK"):
                publisher.main()
            session.assert_not_called()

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
        self.mocks[3].side_effect = lambda s, r: iter(run for run in self.runs if run["head_branch"] == r["head_branch"] and run["id"] != r["id"])
        new = history_run(2, 2, head_branch="release")
        self.known_runs[2] = new
        exact = journal(entry())
        self.add_receipt(new, {"prepared": True, "snapshot": snapshot(new, exact)})
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "2"}):
            self.assertEqual(publisher.get_last_changelog(DeliveryState(self.filename)), exact)
        self.assertTrue(all(call.args[1]["id"] != 11 for call in self.mocks[5].call_args_list))

    def test_newer_unknown_receipt_still_blocks_an_older_override(self):
        old = self.add_run(history_run(1, 1))
        self.add_receipt(old, {"prepared": True, "snapshot": snapshot(old, journal(entry()))})
        newer = self.add_run(history_run(2, 2, conclusion="failure"))
        self.inventory[newer["id"]] = [{"id": 21, "name": "changelog-delivery-1", "created_at": newer["updated_at"], "expired": True}]
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}), patch.object(delivery, "read_artifact", side_effect=RuntimeError("recovery artifact has expired")):
            with self.assertRaisesRegex(RuntimeError, "expired"):
                publisher.get_last_changelog(DeliveryState(self.filename))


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
        saved = [{"id": 2}, {"id": 1}, {"id": 3, "expired": True}]
        exact = journal(entry()) + "# packaged on the CDN\n"
        wrong = journal(entry(changes=[{"type": "Add", "message": "Unpublished rerun"}]))
        values = {1: {"client-sha256.txt": "A" * 64, "ArcaneChangelog.yml": exact},
                  2: {"client-sha256.txt": "B" * 64, "ArcaneChangelog.yml": wrong}}
        with patch.object(publisher, "read_artifact", side_effect=lambda s, a, f: values[a["id"]][f]):
            self.assertEqual(publisher.matching_published_snapshot(Mock(), saved, "a" * 64), exact)
            with self.assertRaisesRegex(RuntimeError, "No available.*matches"):
                publisher.matching_published_snapshot(Mock(), saved, "c" * 64)

    def test_same_client_hash_requires_identical_journal_bytes(self):
        values = {1: {"client-sha256.txt": "A" * 64, "ArcaneChangelog.yml": journal(entry())},
                  2: {"client-sha256.txt": "a" * 64, "ArcaneChangelog.yml": journal(entry())}}
        with patch.object(publisher, "read_artifact", side_effect=lambda s, a, f: values[a["id"]][f]):
            self.assertEqual(publisher.matching_published_snapshot(Mock(), [{"id": 1}, {"id": 2}], "a" * 64), journal(entry()))
            values[2]["ArcaneChangelog.yml"] += "# different packaged journal\n"
            with self.assertRaisesRegex(RuntimeError, "same client hash.*different journals"):
                publisher.matching_published_snapshot(Mock(), [{"id": 1}, {"id": 2}], "a" * 64)


class CrossBranchRecoveryTest(unittest.TestCase):
    setUp = DeliveryHistoryTest.setUp
    add_run = DeliveryHistoryTest.add_run
    add_receipt = DeliveryHistoryTest.add_receipt

    def test_bootstrap_retains_later_partial_sends_from_the_selected_branch(self):
        self.current["head_branch"] = "release"
        self.mocks[3].side_effect = lambda s, r: iter(run for run in self.runs if run["head_branch"] == r["head_branch"] and run["id"] != r["id"])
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
        self.mocks[3].side_effect = lambda s, r: iter(run for run in self.runs if run["head_branch"] == r["head_branch"] and run["id"] != r["id"])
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
        self.mocks[3].side_effect = lambda s, r: iter(run for run in self.runs if run["head_branch"] == r["head_branch"] and run["id"] != r["id"])
        base = self.add_run(history_run(1, 1))
        unprepared = self.add_run(history_run(2, 2, head_branch="release", conclusion="failure"))
        exact = journal(entry())
        self.add_receipt(base, {"prepared": True, "snapshot": snapshot(base, exact)})
        self.add_receipt(unprepared, {"prepared": False})
        with patch.dict(os.environ, {"CHANGELOG_BASE_RUN_ID": "1"}):
            self.assertEqual(publisher.get_last_changelog(DeliveryState(self.filename)), exact)


if __name__ == "__main__":
    unittest.main()
