#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2023 Pieter-Jan Briers <pieterjan.briers+git@gmail.com>
# SPDX-FileCopyrightText: 2023 SlamBamActionman <83650252+SlamBamActionman@users.noreply.github.com>
# SPDX-FileCopyrightText: 2024 Aiden <aiden@djkraz.com>
# SPDX-FileCopyrightText: 2024 Myra <vasilis@pikachu.systems>
# SPDX-FileCopyrightText: 2024 metalgearsloth <31366439+metalgearsloth@users.noreply.github.com>
# SPDX-FileCopyrightText: 2025 Aiden <28298836+Aidenkrz@users.noreply.github.com>
#
# SPDX-License-Identifier: AGPL-3.0-or-later


"""Send the packaged changelog using confirmed, resumable Discord deliveries.

Renderer and receipt handling are adapted from ArcaneSS14/arcane-new PR #100,
revision 84d8d88e07bafba5f03a78ea95d71ad09bb0c6ed. Legacy Arcane publications
are migrated from their verified producer rather than replaying their history.
"""

from __future__ import annotations

import argparse
import ast
from datetime import datetime, timezone
import json
import math
import os
from pathlib import Path
import re
import sys
import time
from typing import Any, Iterable, Mapping
from urllib.parse import parse_qsl, quote, urlencode, urlsplit, urlunsplit

import requests
import yaml

from changelog.delivery import (
    RECEIPT_PREFIX, SNAPSHOT_ARTIFACT, SNAPSHOT_FILENAME,
    DeliveryState, RejectedDelivery, artifacts, delivery_attempt, read_artifact, restore_receipts,
)
from changelog.discord import link_fallback, render_entry


GITHUB_API_URL = os.environ.get("GITHUB_API_URL", "https://api.github.com").rstrip("/")
DISCORD_WEBHOOK_URL = os.environ.get("DISCORD_WEBHOOK_URL")
HTTP_TIMEOUT_SECONDS = float(os.environ.get("CHANGELOG_HTTP_TIMEOUT", "30"))
DISCORD_MAX_RETRIES = int(os.environ.get("CHANGELOG_DISCORD_RETRIES", "5"))
CHANGELOG_REPOSITORY_FILE = os.environ.get("CHANGELOG_REPOSITORY_FILE") or "Resources/Changelog/ArcaneChangelog.yml"
CHANGELOG_FILE = os.environ.get("CHANGELOG_FILE") or CHANGELOG_REPOSITORY_FILE
IGNORED_PUBLISH_RUNS = frozenset(filter(None, (value.strip() for value in os.environ.get("CHANGELOG_IGNORED_RUNS", "").split(","))))
PUBLISH_ROLE_ID = os.environ.get("CHANGELOG_PUBLISH_ROLE_ID", "1512901533677916280")
PUBLISH_EMBED_COLOR = int(os.environ.get("PUBLISH_EMBED_COLOR", "57F287"), 16)
WEBHOOK_USERNAME = os.environ.get("CHANGELOG_WEBHOOK_USERNAME")
WEBHOOK_AVATAR_URL = os.environ.get("CHANGELOG_WEBHOOK_AVATAR_URL")
PUBLISH_WORKFLOW_PATHS = frozenset({".github/workflows/publish.yml", ".github/workflows/publish-with-changelog.yml"})


def main(argv=None) -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--preflight", action="store_true", help="Validate the delivery baseline and recovery inputs without sending.")
    modes.add_argument("--publish-notification", action="store_true", help="Send the separate CDN publication notice.")
    modes.add_argument("--restore-published-snapshot", action="store_true", help="Restore the exact journal from CHANGELOG_PUBLISHED_RUN_ID.")
    args = parser.parse_args([] if argv is None else argv)
    if os.environ.get("SS14_CHANGELOG_DEBUG", "").lower() in {"1", "true", "yes"}:
        if os.environ.get("GITHUB_ACTIONS") == "true" or args.publish_notification or args.restore_published_snapshot:
            raise ValueError("SS14_CHANGELOG_DEBUG is only supported for an offline changelog preview")
        render_debug_preview()
        return
    if args.restore_published_snapshot:
        restore_published_snapshot()
        return
    if not DISCORD_WEBHOOK_URL:
        raise RuntimeError("DISCORD_WEBHOOK_URL is empty; configure CHANGELOG_DISCORD_WEBHOOK before publishing")
    discord_webhook_url()
    if args.publish_notification:
        with requests.Session() as session:
            send_publish_notification(session)
        return

    state = DeliveryState(os.environ["CHANGELOG_DELIVERY_STATE"])
    # Even a preflight failure leaves an unprepared receipt. It cannot replace a
    # previous authoritative state, but proves this attempt made no HTTP POST.
    state.save()
    version = os.environ["GITHUB_SHA"]
    run_id = os.environ["GITHUB_RUN_ID"]
    attempt = int(os.environ.get("GITHUB_RUN_ATTEMPT", "1"))
    if attempt < 1:
        raise ValueError("GITHUB_RUN_ATTEMPT must be positive")
    previous_stream = get_last_changelog(state)
    current_stream = Path(CHANGELOG_FILE).read_text(encoding="utf-8")
    previous = load_changelog(previous_stream, "previous published changelog")
    current = load_changelog(current_stream, CHANGELOG_FILE)
    entries = list(diff_changelog(previous, current))
    state.recover(
        os.environ.get("CHANGELOG_CONFIRMED_MESSAGES", "").split(),
        os.environ.get("CHANGELOG_RETRY_MESSAGES", "").split(),
    )
    state.prepared = True
    state.save()
    if state.pending:
        raise RuntimeError("A previous Discord delivery is uncertain; inspect delivery.json and use the recovery inputs")
    # Validate all new cards before sending the first one.
    for entry in entries:
        list(render_entry(entry))
    if args.preflight:
        print(f"Changelog preflight passed: {len(entries)} new entries; no messages sent")
        return

    with requests.Session() as session:
        for entry in entries:
            state.deliver_entry(entry, render_entry, lambda payload: send_discord_payload(session, payload))
    state.complete(current_stream, version, run_id, attempt)
    print(f"Changelog delivery completed: {len(entries)} entries; exact snapshot saved in delivery.json")


def render_debug_preview():
    previous_path = Path(os.environ.get("CHANGELOG_DEBUG_BASE", "Resources/Changelog/Old.yml"))
    previous = load_changelog(previous_path.read_text(encoding="utf-8-sig"), str(previous_path))
    current = load_changelog(Path(CHANGELOG_FILE).read_text(encoding="utf-8-sig"), CHANGELOG_FILE)
    payloads = [payload for entry in diff_changelog(previous, current) for payload in render_entry(entry)]
    output = Path(os.environ.get("CHANGELOG_DEBUG_OUTPUT", "Resources/Changelog/DiscordDebug.json"))
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(payloads, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote {len(payloads)} offline Discord messages to {output}")


def load_changelog(stream: str, source: str) -> dict[str, Any]:
    try:
        data = yaml.safe_load(stream)
    except yaml.YAMLError as error:
        raise RuntimeError(f"Failed to parse {source}: {error}") from error
    if not isinstance(data, dict) or not isinstance(data.get("Entries"), list):
        raise RuntimeError(f"Invalid {source}: expected an Entries list")
    if any(not isinstance(entry, dict) or "id" not in entry for entry in data["Entries"]):
        raise RuntimeError(f"Invalid {source}: each entry must have an ID")
    return data


def entry_key(entry):
    return entry.get("url") or "id:" + str(entry["id"])


def diff_changelog(old: Mapping[str, Any], current: Mapping[str, Any]) -> Iterable[dict[str, Any]]:
    current_by_id = {entry["id"]: entry for entry in current["Entries"]}
    old_keys = set()
    for previous in old["Entries"]:
        candidate = current_by_id.get(previous["id"])
        if (not previous.get("url") and candidate
                and any(previous.get(field) != candidate.get(field) for field in ("author", "time", "changes"))):
            raise RuntimeError("The journal replaced a legacy entry under a previously published PR's numeric ID; refusing an ambiguous baseline")
        # Enriching an unchanged legacy entry with its PR URL is attribution, not
        # a new change. The content check prevents accepting a reused numeric ID.
        if (not previous.get("url") and candidate and candidate.get("url")
                and all(previous.get(field) == candidate.get(field) for field in ("author", "time", "changes"))):
            old_keys.add(entry_key(candidate))
        else:
            old_keys.add(entry_key(previous))
    current_keys = {entry_key(entry) for entry in current["Entries"]}
    if not old_keys <= current_keys:
        raise RuntimeError("The journal omits previously published PRs; refusing to reset the Discord baseline to an older or incomplete history")
    def order(entry):
        try:
            merged = timestamp(str(entry.get("time", "")))
        except ValueError:
            merged = datetime.min.replace(tzinfo=timezone.utc)
        return merged, str(entry_key(entry))
    # Keep stored IDs and journal order intact; backfills belong at their merge
    # time within this delivery batch, rather than after more recent changes.
    return iter(sorted((entry for entry in current["Entries"] if entry_key(entry) not in old_keys), key=order))


def github_session():
    session = requests.Session()
    session.headers.update({
        "Authorization": f"Bearer {os.environ['GITHUB_TOKEN']}",
        "Accept": "application/vnd.github+json",
        "X-GitHub-Api-Version": "2022-11-28",
    })
    return session


def get_current_run(session, repository, run_id):
    response = session.get(f"{GITHUB_API_URL}/repos/{repository}/actions/runs/{run_id}", timeout=HTTP_TIMEOUT_SECONDS)
    response.raise_for_status()
    return response.json()


def get_past_runs(session, current):
    """Include failed runs: an optional notice cannot invalidate delivered CL.

    There is no cutoff at current.created_at: a rerun of an old workflow must see
    newer deliveries. Receipts are ordered by their own artifact timestamps.
    """
    url = f"{current['workflow_url']}/runs"
    params = {"per_page": 100, "branch": current["head_branch"]}
    while url:
        response = session.get(url, params=params, timeout=HTTP_TIMEOUT_SECONDS)
        response.raise_for_status()
        for run in response.json()["workflow_runs"]:
            if run["id"] != current["id"] and run["status"] == "completed" and run.get("head_branch") == current.get("head_branch"):
                yield run
        url = response.links.get("next", {}).get("url")
        params = None


def file_at_revision(session, repository, path, sha):
    response = session.get(
        f"{GITHUB_API_URL}/repos/{repository}/contents/{quote(path, safe='/')}",
        headers={"Accept": "application/vnd.github.raw"}, params={"ref": sha}, timeout=HTTP_TIMEOUT_SECONDS,
    )
    response.raise_for_status()
    return response.text


def workflow_path(run):
    path = run.get("path", "").split("@", 1)[0]
    if path not in PUBLISH_WORKFLOW_PATHS:
        raise ValueError("The selected run is not an Arcane publication workflow")
    return path


def producer_protocol(session, repository, run):
    """Inspect the producer revision; missing artifacts never prove a legacy run."""
    workflow = yaml.safe_load(file_at_revision(session, repository, workflow_path(run), run["head_sha"]))
    if not isinstance(workflow, dict) or not isinstance(workflow.get("jobs"), dict):
        raise RuntimeError("Cannot establish the publication protocol of the historical workflow")
    environments = [workflow.get("env", {})]
    steps = []
    for job in workflow["jobs"].values():
        environments.append(job.get("env", {}))
        steps.extend(job.get("steps", []))
    environments.extend(step.get("env", {}) for step in steps)
    receipt_env = any("CHANGELOG_DELIVERY_STATE" in env for env in environments if isinstance(env, dict))
    snapshot = any(
        str(step.get("uses", "")).startswith("actions/upload-artifact@")
        and step.get("with", {}).get("name") == SNAPSHOT_ARTIFACT for step in steps
    )
    commands = "\n".join(str(step.get("run", "")) for step in steps)
    # The old producer packaged a checked-out journal. A producer which rebuilds
    # that journal must retain its snapshot, even if its artifact upload failed.
    generated = bool(re.search(r"(?:reconcile|batch_changelog|changelog)\.(?:js|py)\b", commands))
    receipts = receipt_env
    if "actions_changelogs_since_last_run.py" in commands:
        source = file_at_revision(session, repository, "Tools/actions_changelogs_since_last_run.py", run["head_sha"])
        tree = ast.parse(source)
        receipts |= any(
            isinstance(node, ast.ImportFrom) and node.module == "changelog.delivery"
            or isinstance(node, ast.Import) and any(alias.name == "changelog.delivery" for alias in node.names)
            for node in ast.walk(tree)
        )
    return {"receipts": receipts, "snapshot": snapshot, "generated": generated}


def get_last_changelog_by_sha(session, sha, repository):
    # Unlike a newly introduced journal, the old Arcane journal already contains
    # delivered entries. A missing file is an error, never an empty baseline.
    stream = file_at_revision(session, repository, CHANGELOG_REPOSITORY_FILE, sha)
    load_changelog(stream, "legacy published changelog")
    return stream


def run_time(run):
    return run.get("updated_at", run["created_at"])


def timestamp(value):
    result = datetime.fromisoformat(value.replace("Z", "+00:00"))
    return result if result.tzinfo else result.replace(tzinfo=timezone.utc)


def require_ancestor(session, repository, baseline_sha, current_sha):
    response = session.get(
        f"{GITHUB_API_URL}/repos/{repository}/compare/{quote(baseline_sha, safe='')}...{quote(current_sha, safe='')}",
        timeout=HTTP_TIMEOUT_SECONDS,
    )
    response.raise_for_status()
    if response.json().get("status") not in ("ahead", "identical"):
        raise ValueError("The recovery baseline must be an ancestor of the current published revision")


def get_last_changelog(state) -> str:
    repository = os.environ["GITHUB_REPOSITORY"]
    run_id = os.environ["GITHUB_RUN_ID"]
    with github_session() as session:
        current = get_current_run(session, repository, run_id)
        runs = list(get_past_runs(session, current))
        if current.get("run_attempt", 1) > 1:
            runs.append(current)
        inventory = {}
        base_run_id = os.environ.get("CHANGELOG_BASE_RUN_ID")
        selected = None
        if base_run_id:
            if not base_run_id.isdecimal():
                raise ValueError("CHANGELOG_BASE_RUN_ID must be a run ID")
            selected = get_current_run(session, repository, base_run_id)
            if (selected.get("repository", {}).get("full_name", repository) != repository or selected["status"] != "completed"
                    or selected.get("workflow_url") != current.get("workflow_url")):
                raise ValueError("The recovery baseline must be a completed run of this publication workflow and repository")
            selected_history = []
            if selected.get("head_branch") != current.get("head_branch"):
                # Independent branch histories can contain different pending sends.
                # Choosing their newest receipt would silently discard the other.
                own_state = DeliveryState(state.filename)
                if restore_receipts(session, GITHUB_API_URL, repository, runs, own_state, inventory):
                    raise ValueError("A cross-branch baseline can only bootstrap a branch without prepared delivery receipts; recover this branch using its own baseline")
                selected_history = list(get_past_runs(session, selected))
            # Include later partial sends on a bootstrap branch. Within one branch,
            # a valid newer checkpoint can supersede an older expired receipt.
            known_ids = {run["id"] for run in runs}
            for run in [selected, *selected_history]:
                if run["id"] not in known_ids:
                    runs.append(run)
                    known_ids.add(run["id"])
        receipt = restore_receipts(session, GITHUB_API_URL, repository, runs, state, inventory)
        protocols = {}

        def protocol(run):
            if run["id"] not in protocols:
                saved = inventory.get(run["id"], [])
                if any(a["name"].startswith(RECEIPT_PREFIX) for a in saved):
                    protocols[run["id"]] = {"receipts": True, "snapshot": True, "generated": True}
                else:
                    protocols[run["id"]] = producer_protocol(session, repository, run)
            return protocols[run["id"]]

        def legacy_snapshot(run, explicit=False):
            mode = protocol(run)
            if mode["receipts"] or mode["snapshot"] or mode["generated"]:
                return None
            step = delivery_attempt(session, GITHUB_API_URL, repository, run["id"], run.get("run_attempt", 1))
            if ((step and step.get("conclusion") != "success")
                    or (not step and run.get("conclusion") != "success")
                    or str(run["id"]) in IGNORED_PUBLISH_RUNS):
                if explicit:
                    raise RuntimeError("The selected legacy run has no successful changelog delivery")
                return None
            stream = get_last_changelog_by_sha(session, run["head_sha"], repository)
            return {"changelog": stream, "version": run["head_sha"], "run_id": str(run["id"]),
                    "attempt": run.get("run_attempt", 1), "completed_at": (step or {}).get("completed_at") or run_time(run)}

        if selected is not None:
            selected_state = DeliveryState(state.filename)
            saved = restore_receipts(session, GITHUB_API_URL, repository, [selected], selected_state, inventory)
            baseline = selected_state.snapshot if saved else legacy_snapshot(selected, explicit=True)
            if baseline is None or str(baseline.get("run_id")) != str(selected["id"]):
                raise RuntimeError("The selected run has no confirmed completed changelog snapshot")
            require_ancestor(session, repository, baseline["version"], current["head_sha"])
            if state.snapshot is not None:
                list(diff_changelog(load_changelog(state.snapshot["changelog"], "confirmed snapshot"), load_changelog(baseline["changelog"], "recovery snapshot")))
            state.snapshot = baseline

        if state.snapshot is None:
            baseline = None
            for run in sorted(runs, key=lambda member: timestamp(run_time(member)), reverse=True):
                if baseline and timestamp(run_time(run)) < timestamp(baseline["completed_at"]):
                    break
                if run.get("conclusion") != "success" or str(run["id"]) in IGNORED_PUBLISH_RUNS:
                    continue
                candidate = legacy_snapshot(run)
                if candidate and (baseline is None or timestamp(candidate["completed_at"]) > timestamp(baseline["completed_at"])):
                    baseline = candidate
            if baseline is None:
                raise RuntimeError("No verified changelog baseline exists for this branch; select a completed baseline with CHANGELOG_BASE_RUN_ID before publishing")
            state.snapshot = baseline
            print(f"Migrating the legacy delivered journal from run {baseline['run_id']}; old entries will not be resent")

        baseline = load_changelog(state.snapshot["changelog"], "confirmed snapshot")
        boundary = receipt["created_at"] if receipt else state.snapshot["completed_at"]
        for run in runs:
            if timestamp(run_time(run)) < timestamp(boundary):
                continue
            saved = inventory[run["id"]]
            attempts = run.get("run_attempt", 1) - (run["id"] == current["id"])
            for attempt in range(1, attempts + 1):
                if any(a["name"] == f"{RECEIPT_PREFIX}{attempt}" for a in saved):
                    continue
                step = delivery_attempt(session, GITHUB_API_URL, repository, run["id"], attempt)
                if step is None:
                    continue
                delivered_at = step.get("completed_at")
                if delivered_at and timestamp(delivered_at) <= timestamp(boundary):
                    continue
                if not protocol(run)["receipts"]:
                    historical = load_changelog(get_last_changelog_by_sha(session, run["head_sha"], repository), "legacy attempt")
                    try:
                        # A late rerun of an old producer cannot erase a newer
                        # baseline; its already-covered history needs no replay.
                        list(diff_changelog(historical, baseline))
                        continue
                    except RuntimeError:
                        pass
                raise RuntimeError(f"Run {run['id']} attempt {attempt} attempted Discord delivery but has no receipt; inspect the channel before recovery")
        return state.snapshot["changelog"]


def restore_published_snapshot():
    repository = os.environ["GITHUB_REPOSITORY"]
    selected_id = os.environ.get("CHANGELOG_PUBLISHED_RUN_ID", "")
    if not selected_id.isdecimal():
        raise ValueError("CHANGELOG_PUBLISHED_RUN_ID is required when reusing a published version")
    with github_session() as session:
        current = get_current_run(session, repository, os.environ["GITHUB_RUN_ID"])
        selected = get_current_run(session, repository, selected_id)
        workflow_path(selected)
        if (selected.get("repository", {}).get("full_name") != repository
                or selected.get("head_sha") != current.get("head_sha")
                or selected.get("head_branch") != current.get("head_branch")
                or selected.get("status") != "completed"):
            raise ValueError("The published snapshot must come from a completed producer in this repository at the same SHA and branch")
        saved = [a for a in artifacts(session, GITHUB_API_URL, repository, selected_id) if a["name"] == SNAPSHOT_ARTIFACT]
        if not saved:
            raise RuntimeError("An exact published-changelog artifact with its client hash is required; the packaged journal cannot be reconstructed from Git")
        from publish_multi_request import get_public_client_hash
        client_hash = get_public_client_hash(current["head_sha"]).lower()
        stream = matching_published_snapshot(session, saved, client_hash)
        hash_destination = Path(os.environ["CHANGELOG_CLIENT_HASH_FILE"])
        load_changelog(stream, "packaged changelog snapshot")
        destination = Path(CHANGELOG_FILE)
        destination.parent.mkdir(parents=True, exist_ok=True)
        temporary = destination.with_suffix(".tmp")
        temporary.write_text(stream, encoding="utf-8")
        temporary.replace(destination)
        hash_destination.parent.mkdir(parents=True, exist_ok=True)
        temporary = hash_destination.with_suffix(".tmp")
        temporary.write_text(client_hash.lower() + "\n", encoding="utf-8")
        temporary.replace(hash_destination)
        print(f"Restored the exact packaged changelog from run {selected_id}")


def matching_published_snapshot(session, saved, client_hash):
    """A rerun may add same-name artifacts; the CDN package identifies its journal."""
    matched = None
    for artifact in saved:
        if artifact.get("expired"):
            continue
        try:
            candidate_hash = read_artifact(session, artifact, "client-sha256.txt").strip()
            if not re.fullmatch(r"[0-9a-fA-F]{64}", candidate_hash):
                raise RuntimeError("The published changelog artifact contains no valid client SHA256")
            if candidate_hash.lower() != client_hash.lower():
                continue
            stream = read_artifact(session, artifact, SNAPSHOT_FILENAME)
        except KeyError:
            raise RuntimeError("The published snapshot must contain ArcaneChangelog.yml and client-sha256.txt") from None
        load_changelog(stream, "packaged changelog snapshot")
        if matched is not None and stream != matched:
            raise RuntimeError("Published snapshots with the same client hash contain different journals; refusing an ambiguous recovery")
        matched = stream
    if matched is None:
        raise RuntimeError("No available published changelog snapshot matches the client package on the public CDN")
    return matched


def discord_webhook_url(with_components=False):
    try:
        parsed = urlsplit(DISCORD_WEBHOOK_URL or "")
        valid = (parsed.scheme == "https" and parsed.hostname in ("discord.com", "discordapp.com")
                 and not parsed.username and not parsed.password and parsed.port in (None, 443)
                 and re.fullmatch(r"/api(?:/v\d+)?/webhooks/\d+/[^/]+", parsed.path))
    except ValueError:
        valid = False
    if not valid:
        raise ValueError("DISCORD_WEBHOOK_URL must be a Discord HTTPS webhook")
    query = dict(parse_qsl(parsed.query))
    query["wait"] = "true"
    if with_components:
        query["with_components"] = "true"
    return urlunsplit(parsed._replace(query=urlencode(query)))


def send_discord_payload(session, payload):
    """Only an explicit rate limit is automatically retried after a POST."""
    target = discord_webhook_url(bool(payload.get("components")))
    body = {"allowed_mentions": {"parse": []}, **payload}
    if WEBHOOK_USERNAME:
        body["username"] = WEBHOOK_USERNAME
    if WEBHOOK_AVATAR_URL:
        body["avatar_url"] = WEBHOOK_AVATAR_URL
    for attempt in range(DISCORD_MAX_RETRIES + 1):
        try:
            response = session.post(target, json=body, timeout=HTTP_TIMEOUT_SECONDS, allow_redirects=False)
        except requests.RequestException:
            raise RuntimeError("Discord delivery could not be confirmed; inspect delivery.json and the channel before retrying") from None
        if response.status_code == 429 and attempt < DISCORD_MAX_RETRIES:
            try:
                delay = float(response.json()["retry_after"])
                if not math.isfinite(delay) or not 0 <= delay <= 60:
                    raise ValueError("Invalid retry delay")
            except (ValueError, TypeError, KeyError):
                raise RejectedDelivery("Discord returned an invalid rate-limit response") from None
            time.sleep(max(delay, 0.05))
            continue
        if response.status_code == 400 and payload.get("components"):
            fallback = link_fallback(payload)
            if fallback:
                print("Discord rejected a gallery; preserving its media as links")
                return fallback
        if 400 <= response.status_code < 500:
            raise RejectedDelivery(f"Discord rejected the message (HTTP {response.status_code})")
        if not 200 <= response.status_code < 300:
            raise RuntimeError(f"Discord did not confirm delivery (HTTP {response.status_code}); inspect the channel before retrying")
        try:
            message_id = response.json()["id"]
            if not isinstance(message_id, str) or not message_id.isdecimal():
                raise ValueError("Invalid Discord message ID")
        except (ValueError, KeyError, TypeError):
            raise RuntimeError("Discord returned no confirmed message ID; inspect the channel before retrying") from None
        print(f"Discord confirmed message {message_id}")
        return {"message_id": message_id}


def send_publish_notification(session):
    repository = os.environ.get("GITHUB_REPOSITORY")
    sha = os.environ.get("GITHUB_SHA")
    commit_url = f"https://github.com/{repository}/commit/{sha}" if repository and sha else None
    description = "Новая сборка опубликована на CDN и доступна для обновления сервера."
    if sha:
        description += f"\n\n**Версия:** [`{sha[:7]}`]({commit_url})" if commit_url else f"\n\n**Версия:** `{sha[:7]}`"
    embed = {"title": "✅ Сборка опубликована", "description": description,
             "color": PUBLISH_EMBED_COLOR, "footer": {"text": "Arcane Station • Deploy"}}
    if commit_url:
        embed["url"] = commit_url
    mentions = {"parse": []}
    payload = {"embeds": [embed], "allowed_mentions": mentions}
    if PUBLISH_ROLE_ID:
        payload["content"] = f"<@&{PUBLISH_ROLE_ID}>"
        mentions["roles"] = [PUBLISH_ROLE_ID]
    send_discord_payload(session, payload)


if __name__ == "__main__":
    main(sys.argv[1:])
