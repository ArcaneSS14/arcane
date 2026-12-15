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
import hashlib
import json
import math
import os
from pathlib import Path
import re
import sys
import time
from typing import Any, Mapping
from urllib.parse import parse_qsl, quote, urlencode, urlsplit, urlunsplit

import requests
import yaml

from changelog.delivery import (
    RECEIPT_PREFIX, SNAPSHOT_ARTIFACT, SNAPSHOT_FILENAME,
    DeliveryHistoryUnavailable, DeliveryState, RejectedDelivery,
    artifacts, delivery_attempt, open_artifact, read_artifact, restore_receipts,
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
CHANGELOG_WORKFLOW_PATH = ".github/workflows/publish-with-changelog.yml"
RECOVERY_WORKFLOW_PATH = ".github/workflows/recover-changelog.yml"
CHANGELOG_WORKFLOW_PATHS = frozenset({CHANGELOG_WORKFLOW_PATH, RECOVERY_WORKFLOW_PATH})
PUBLISH_WORKFLOW_PATHS = CHANGELOG_WORKFLOW_PATHS | {".github/workflows/publish.yml"}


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
    if not args.publish_notification:
        state = DeliveryState(os.environ["CHANGELOG_DELIVERY_STATE"])
        # Even configuration/preflight failures leave an unprepared receipt. It
        # cannot replace an authoritative state, but proves no HTTP POST was made.
        state.save()
    if not DISCORD_WEBHOOK_URL:
        raise RuntimeError("DISCORD_WEBHOOK_URL is empty; configure CHANGELOG_DISCORD_WEBHOOK before publishing")
    discord_webhook_url()
    if args.publish_notification:
        with requests.Session() as session:
            send_publish_notification(session)
        return

    version = os.environ["GITHUB_SHA"]
    run_id = os.environ["GITHUB_RUN_ID"]
    attempt = int(os.environ.get("GITHUB_RUN_ATTEMPT", "1"))
    if attempt < 1:
        raise ValueError("GITHUB_RUN_ATTEMPT must be positive")
    previous_stream = get_last_changelog(state)
    current_stream = Path(CHANGELOG_FILE).read_text(encoding="utf-8")
    previous = load_changelog(previous_stream, "previous published changelog")
    current = load_changelog(current_stream, CHANGELOG_FILE)
    entries = diff_changelog(previous, current)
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
    identities = [entry_key(entry) for entry in current["Entries"]]
    state.validate_complete(current_stream, version, run_id, attempt, identities)
    if args.preflight:
        print(f"Changelog preflight passed: {len(entries)} new entries; no messages sent")
        return

    with requests.Session() as session:
        for entry in entries:
            state.deliver_entry(entry, render_entry, lambda payload: send_discord_payload(session, payload))
    state.complete(current_stream, version, run_id, attempt, identities)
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


def diff_changelog(old: Mapping[str, Any], current: Mapping[str, Any]) -> list[dict[str, Any]]:
    current_by_id = {entry["id"]: entry for entry in current["Entries"]}
    old_keys = set()
    for previous in old["Entries"]:
        candidate = current_by_id.get(previous["id"])
        # Enriching an unchanged legacy entry with its PR URL is attribution, not
        # a new change. The content check prevents accepting a reused numeric ID.
        if not previous.get("url") and candidate:
            if any(previous.get(field) != candidate.get(field) for field in ("author", "time", "changes")):
                raise RuntimeError("The journal replaced a legacy entry under a previously published PR's numeric ID; refusing an ambiguous baseline")
            if candidate.get("url"):
                previous = candidate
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
    return sorted((entry for entry in current["Entries"] if entry_key(entry) not in old_keys), key=order)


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
    urls = [f"{current['workflow_url']}/runs"]
    current_path = current.get("path", "").split("@", 1)[0]
    if current_path in CHANGELOG_WORKFLOW_PATHS:
        repository = current["repository"]["full_name"]
        peer = next(path for path in CHANGELOG_WORKFLOW_PATHS if path != current_path)
        urls.append(f"{GITHUB_API_URL}/repos/{repository}/actions/workflows/{peer.rsplit('/', 1)[-1]}/runs")
    for index, url in enumerate(urls):
        params = {"per_page": 100, "branch": current["head_branch"]}
        while url:
            response = session.get(url, params=params, timeout=HTTP_TIMEOUT_SECONDS)
            # The recovery workflow does not exist in pre-migration histories.
            if (index and peer == RECOVERY_WORKFLOW_PATH and params is not None
                    and response.status_code == 404):
                break
            response.raise_for_status()
            for run in response.json()["workflow_runs"]:
                if (run["id"] != current["id"] and run["status"] == "completed"
                        and run.get("head_branch") == current.get("head_branch")
                        and same_delivery_workflow(run, current)):
                    yield run
            url = response.links.get("next", {}).get("url")
            params = None


def same_delivery_workflow(run, current):
    return (run.get("workflow_url") == current.get("workflow_url")
            or {run.get("path", "").split("@", 1)[0], current.get("path", "").split("@", 1)[0]}
            == CHANGELOG_WORKFLOW_PATHS)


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
    if (isinstance(workflow, dict) and isinstance(workflow.get("jobs"), dict) and any(
            job.get("uses") == f"./{CHANGELOG_WORKFLOW_PATH}"
            for job in workflow.get("jobs", {}).values())):
        workflow = yaml.safe_load(file_at_revision(session, repository, CHANGELOG_WORKFLOW_PATH, run["head_sha"]))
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
    if not receipts and "actions_changelogs_since_last_run.py" in commands:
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
    """An upper bound for scanning history, not the time of a delivery."""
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


def recovery_checkpoints():
    raw = os.environ.get("CHANGELOG_RECOVERY_CHECKPOINTS", "").strip()
    if not raw:
        return []
    try:
        values = json.loads(raw)
    except ValueError:
        raise ValueError("CHANGELOG_RECOVERY_CHECKPOINTS must be a JSON array") from None
    if not isinstance(values, list):
        raise ValueError("CHANGELOG_RECOVERY_CHECKPOINTS must be a JSON array")
    result = []
    seen = set()
    for value in values:
        if not isinstance(value, dict) or set(value) != {"run_id", "attempt", "artifact_id", "outcome"}:
            raise ValueError("Each recovery checkpoint requires run_id, attempt, artifact_id and outcome")
        if any(not re.fullmatch(r"[1-9][0-9]*", str(value[field])) for field in ("run_id", "attempt", "artifact_id")):
            raise ValueError("Checkpoint run_id, attempt and artifact_id must be positive integers")
        if value["outcome"] not in ("all", "none"):
            raise ValueError("Checkpoint outcome must be all or none; partial deliveries require their original receipt")
        checkpoint = {"run_id": str(value["run_id"]), "attempt": int(value["attempt"]),
                      "artifact_id": int(value["artifact_id"]), "outcome": value["outcome"]}
        key = f"{checkpoint['run_id']}:{checkpoint['attempt']}"
        if key in seen:
            raise ValueError("A recovery checkpoint must name each run and attempt only once")
        seen.add(key)
        result.append(checkpoint)
    return result


def apply_recovery_checkpoints(session, repository, current, runs, state):
    """Apply operator attestations, without reconstructing a lost delivery plan."""
    known_runs = {str(run["id"]): run for run in runs}
    snapshots = {}
    for checkpoint in recovery_checkpoints():
        key = f"{checkpoint['run_id']}:{checkpoint['attempt']}"
        covered = state.covered_attempts.get(key)
        if covered is not None:
            if any(covered.get(field) != value for field, value in checkpoint.items()):
                raise ValueError("A recorded recovery checkpoint cannot be replaced with a different assertion")
            # A native rerun keeps its inputs even after the source artifact expires.
            continue
        run = known_runs.get(checkpoint["run_id"])
        if (run is None or run.get("status") != "completed"
                or run.get("repository", {}).get("full_name") != repository
                or not same_delivery_workflow(run, current)
                or run.get("head_branch") != current.get("head_branch")):
            raise ValueError("A recovery checkpoint must name a completed run of this workflow, repository and branch")
        workflow_path(run)
        if checkpoint["attempt"] > run.get("run_attempt", 1):
            raise ValueError("The recovery checkpoint names an attempt that did not run")
        if not producer_protocol(session, repository, run)["receipts"]:
            raise ValueError("Recovery checkpoints only cover producers using delivery receipts")
        step = delivery_attempt(session, GITHUB_API_URL, repository, run["id"], checkpoint["attempt"])
        if step is None:
            raise ValueError("The checkpoint has no recorded Discord attempt; its delivery cannot be established")
        require_ancestor(session, repository, run["head_sha"], current["head_sha"])
        if run["id"] not in snapshots:
            snapshots[run["id"]] = artifacts(session, GITHUB_API_URL, repository, run["id"], name=SNAPSHOT_ARTIFACT)
        artifact = next((item for item in snapshots[run["id"]]
                         if item["id"] == checkpoint["artifact_id"] and item["name"] == SNAPSHOT_ARTIFACT), None)
        if artifact is None:
            raise ValueError("The checkpoint artifact must be the published-changelog of its selected run")
        try:
            if (not isinstance(artifact.get("created_at"), str) or not isinstance(step.get("started_at"), str)
                    or timestamp(artifact["created_at"]) > timestamp(step["started_at"])):
                raise ValueError
        except ValueError:
            raise ValueError("The checkpoint artifact must have existed before its recorded Discord attempt started") from None
        from publish_multi_request import get_public_client_hash
        client_hash = get_public_client_hash(run["head_sha"]).lower()
        stream = matching_published_snapshot(session, [artifact], client_hash)
        restored = load_changelog(stream, "operator-verified packaged snapshot")
        baseline = load_changelog(state.snapshot["changelog"], "confirmed snapshot")
        try:
            delta = diff_changelog(baseline, restored)
        except RuntimeError:
            # A late rerun can cover an older journal, but cannot roll back a
            # newer snapshot or replace it with an incompatible history.
            diff_changelog(restored, baseline)
            delta = None
        if checkpoint["outcome"] == "none":
            keys = state.payload_keys(entry_key(entry) for entry in delta or ())
            if keys & state.confirmed:
                raise ValueError("A none checkpoint contradicts known confirmed parts of this changelog")
        elif delta is not None:
            state.snapshot = {"changelog": stream, "version": run["head_sha"], "run_id": str(run["id"]),
                              "attempt": checkpoint["attempt"], "completed_at": datetime.now(timezone.utc).isoformat()}
        state.covered_attempts[key] = {**checkpoint, "client_sha256": client_hash,
                                      "changelog_sha256": hashlib.sha256(stream.encode("utf-8")).hexdigest()}


def get_last_changelog(state) -> str:
    repository = os.environ["GITHUB_REPOSITORY"]
    run_id = os.environ["GITHUB_RUN_ID"]
    with github_session() as session:
        current = get_current_run(session, repository, run_id)
        runs = list(get_past_runs(session, current))
        if current.get("run_attempt", 1) > 1:
            runs.append(current)
        inventory = {}
        catalog = {}
        receipt = None
        bootstrapping = False
        base_run_id = os.environ.get("CHANGELOG_BASE_RUN_ID")
        selected = None
        if base_run_id:
            if not base_run_id.isdecimal():
                raise ValueError("CHANGELOG_BASE_RUN_ID must be a run ID")
            selected = get_current_run(session, repository, base_run_id)
            if (selected.get("repository", {}).get("full_name", repository) != repository or selected["status"] != "completed"
                    or not same_delivery_workflow(selected, current)):
                raise ValueError("The recovery baseline must be a completed run of this publication workflow and repository")
            selected_history = []
            if selected.get("head_branch") != current.get("head_branch"):
                # Independent branch histories can contain different pending sends.
                # Choosing their newest receipt would silently discard the other.
                receipt = restore_receipts(session, GITHUB_API_URL, repository, runs, state, inventory, catalog)
                if receipt:
                    if (state.accepted_base or {}).get("run_id") != base_run_id:
                        raise ValueError("A cross-branch baseline can only bootstrap a branch without prepared delivery receipts; recover this branch using its own baseline")
                    require_ancestor(session, repository, state.accepted_base["version"], current["head_sha"])
                    selected = None
                else:
                    bootstrapping = True
                    selected_history = list(get_past_runs(session, selected))
            # Include later partial sends on a bootstrap branch. Within one branch,
            # a valid newer checkpoint can supersede an older expired receipt.
            known_ids = {run["id"] for run in runs}
            for run in ([selected, *selected_history] if selected is not None else []):
                if run["id"] not in known_ids:
                    runs.append(run)
                    known_ids.add(run["id"])
        if receipt is None:
            receipt = restore_receipts(session, GITHUB_API_URL, repository, runs, state, inventory, catalog)
        if (selected is not None and selected.get("head_branch") == current.get("head_branch")
                and (state.accepted_base or {}).get("run_id") == base_run_id):
            require_ancestor(session, repository, state.accepted_base["version"], current["head_sha"])
            selected = None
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
            try:
                step = delivery_attempt(session, GITHUB_API_URL, repository, run["id"], run.get("run_attempt", 1))
            except DeliveryHistoryUnavailable:
                step = None
            if ((step and step.get("conclusion") != "success")
                    or (not step and run.get("conclusion") != "success")
                    or str(run["id"]) in IGNORED_PUBLISH_RUNS):
                if explicit:
                    raise RuntimeError("The selected legacy run has no successful changelog delivery")
                return None
            stream = get_last_changelog_by_sha(session, run["head_sha"], repository)
            # Metadata updates are not new deliveries. When step details expire,
            # use the actual attempt's start rather than updated_at.
            delivered_at = (step or {}).get("completed_at") or run.get("run_started_at") or run["created_at"]
            return {"changelog": stream, "version": run["head_sha"], "run_id": str(run["id"]),
                    "attempt": run.get("run_attempt", 1), "completed_at": delivered_at}

        if selected is not None:
            selected_state = DeliveryState(state.filename)
            saved = restore_receipts(session, GITHUB_API_URL, repository, [selected], selected_state, inventory, catalog)
            baseline = selected_state.snapshot if saved else legacy_snapshot(selected, explicit=True)
            if baseline is None or str(baseline.get("run_id")) != str(selected["id"]):
                raise RuntimeError("The selected run has no confirmed completed changelog snapshot")
            require_ancestor(session, repository, baseline["version"], current["head_sha"])
            if state.snapshot is not None:
                diff_changelog(load_changelog(state.snapshot["changelog"], "confirmed snapshot"), load_changelog(baseline["changelog"], "recovery snapshot"))
            state.snapshot = baseline
            state.accepted_base = {"run_id": str(selected["id"]), "attempt": baseline["attempt"],
                                   "version": baseline["version"],
                                   "changelog_sha256": hashlib.sha256(baseline["changelog"].encode("utf-8")).hexdigest()}

        if state.snapshot is None:
            baseline = None
            for run in sorted(runs, key=lambda member: timestamp(run_time(member)), reverse=True):
                if baseline and timestamp(run_time(run)) < timestamp(baseline["completed_at"]):
                    break
                candidate = legacy_snapshot(run)
                if candidate and (baseline is None or timestamp(candidate["completed_at"]) > timestamp(baseline["completed_at"])):
                    baseline = candidate
            if baseline is None:
                raise RuntimeError("No verified changelog baseline exists for this branch; select a completed baseline with CHANGELOG_BASE_RUN_ID before publishing")
            state.snapshot = baseline
            print(f"Migrating the legacy delivered journal from run {baseline['run_id']}; old entries will not be resent")

        boundary = receipt["created_at"] if receipt else state.snapshot["completed_at"]
        apply_recovery_checkpoints(session, repository, current, runs, state)
        baseline = load_changelog(state.snapshot["changelog"], "confirmed snapshot")
        for run in runs:
            # A foreign receipt cannot cover this branch's lost delivery attempts.
            run_boundary = None if bootstrapping and run.get("head_branch") == current.get("head_branch") else boundary
            if run_boundary and timestamp(run_time(run)) < timestamp(run_boundary):
                continue
            saved = inventory[run["id"]]
            attempts = run.get("run_attempt", 1) - (run["id"] == current["id"])
            for attempt in range(1, attempts + 1):
                if f"{run['id']}:{attempt}" in state.covered_attempts:
                    continue
                if any(a["name"] == f"{RECEIPT_PREFIX}{attempt}" for a in saved):
                    continue
                try:
                    step = delivery_attempt(session, GITHUB_API_URL, repository, run["id"], attempt)
                except DeliveryHistoryUnavailable:
                    if protocol(run)["receipts"]:
                        raise RuntimeError(f"Run {run['id']} attempt {attempt} has no receipt and its job history is unavailable; inspect the channel before recovery") from None
                    # An expired legacy attempt is safe only if its journal is
                    # already covered by the confirmed baseline below.
                    step = {}
                if step is None:
                    if run.get("conclusion") == "success" and protocol(run)["receipts"]:
                        raise RuntimeError(f"Run {run['id']} attempt {attempt} succeeded but has no receipt or recorded Discord step; inspect the channel before recovery")
                    continue
                delivered_at = step.get("completed_at")
                if delivered_at and run_boundary and timestamp(delivered_at) <= timestamp(run_boundary):
                    continue
                if not protocol(run)["receipts"]:
                    historical = load_changelog(get_last_changelog_by_sha(session, run["head_sha"], repository), "legacy attempt")
                    try:
                        # A late rerun of an old producer cannot erase a newer
                        # baseline; its already-covered history needs no replay.
                        diff_changelog(historical, baseline)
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
        saved = [a for a in artifacts(session, GITHUB_API_URL, repository, selected_id, name=SNAPSHOT_ARTIFACT)
                 if a["name"] == SNAPSHOT_ARTIFACT]
        if not saved:
            raise RuntimeError("An exact published-changelog artifact with its client hash is required; the packaged journal cannot be reconstructed from Git")
        from publish_multi_request import get_public_client_hash
        client_hash = get_public_client_hash(current["head_sha"]).lower()
        stream = matching_published_snapshot(session, saved, client_hash)
        for destination, content in ((Path(CHANGELOG_FILE), stream),
                                     (Path(os.environ["CHANGELOG_CLIENT_HASH_FILE"]), client_hash + "\n")):
            destination.parent.mkdir(parents=True, exist_ok=True)
            temporary = destination.with_suffix(".tmp")
            temporary.write_text(content, encoding="utf-8")
            temporary.replace(destination)
        print(f"Restored the exact packaged changelog from run {selected_id}")


def matching_published_snapshot(session, saved, client_hash):
    """A rerun may add same-name artifacts; the CDN package identifies its journal."""
    matched = None
    for artifact in saved:
        if artifact.get("expired"):
            continue
        try:
            with open_artifact(session, artifact) as archive:
                candidate_hash = read_artifact(session, artifact, "client-sha256.txt", archive).strip()
                if not re.fullmatch(r"[0-9a-fA-F]{64}", candidate_hash):
                    raise RuntimeError("The published changelog artifact contains no valid client SHA256")
                if candidate_hash.lower() != client_hash.lower():
                    continue
                stream = read_artifact(session, artifact, SNAPSHOT_FILENAME, archive)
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
