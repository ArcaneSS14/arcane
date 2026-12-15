# SPDX-License-Identifier: AGPL-3.0-or-later

"""Durable Discord receipts, adapted from ArcaneSS14/arcane-new PR #100.

Source revision: 84d8d88e07bafba5f03a78ea95d71ad09bb0c6ed.
Only a confirmed response or an explicit operator resolution permits a replay.
"""

import hashlib
import io
import json
import os
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path
import re
import zipfile


DELIVERY_STEP_NAME = "Publish changelog (Discord)"
RECEIPT_PREFIX = "changelog-delivery-"
SNAPSHOT_ARTIFACT = "published-changelog"
SNAPSHOT_FILENAME = "ArcaneChangelog.yml"
ARTIFACT_DOWNLOAD_LIMIT = 16 * 1024 * 1024
ARTIFACT_MEMBER_LIMIT = 32 * 1024 * 1024
# One fixed-name delivery.json member; leave room for differing ZIP headers,
# extra fields and directory metadata added by upload-artifact.
RECEIPT_ZIP_METADATA_ALLOWANCE = 4096


class RejectedDelivery(RuntimeError):
    """Discord explicitly rejected a request without creating its message."""


class DeliveryHistoryUnavailable(RuntimeError):
    """Missing job details cannot prove that a Discord send was skipped."""


def message_key(payload):
    return hashlib.sha256(json.dumps(payload, sort_keys=True, ensure_ascii=False).encode()).hexdigest()


class DeliveryState:
    def __init__(self, filename):
        self.filename = Path(filename)
        self.confirmed = set()
        self.pending = set()
        self.messages = {}
        self.fallbacks = {}
        self.planned = {}
        self.resolutions = {}
        self.accepted_base = None
        self.covered_attempts = {}
        self.snapshot = None
        self.prepared = False

    def absorb(self, data):
        if not isinstance(data, dict) or data.get("version", 1) != 1:
            raise RuntimeError("Unsupported changelog delivery receipt")
        self.confirmed = set(data.get("confirmed", []))
        # A newer receipt includes earlier state and explicit operator resolutions.
        # Unioning pending requests would resurrect an already resolved uncertainty.
        self.pending = set(data.get("pending", [])) - self.confirmed
        self.messages = data.get("messages", {}).copy()
        self.fallbacks = data.get("fallbacks", {}).copy()
        self.planned = data.get("planned", {}).copy()
        self.resolutions = data.get("resolutions", {}).copy()
        self.accepted_base = data.get("accepted_base")
        self.covered_attempts = data.get("covered_attempts", {}).copy()
        self.snapshot = data.get("snapshot")

    def data(self):
        return {
            "version": 1,
            "prepared": self.prepared,
            "confirmed": sorted(self.confirmed),
            "pending": sorted(self.pending),
            "messages": self.messages,
            "fallbacks": self.fallbacks,
            "planned": self.planned,
            "resolutions": self.resolutions,
            "accepted_base": self.accepted_base,
            "covered_attempts": self.covered_attempts,
            "snapshot": self.snapshot,
        }

    def encoded(self):
        data = (json.dumps(self.data(), ensure_ascii=False, indent=2) + "\n").encode("utf-8")
        if len(data) > ARTIFACT_MEMBER_LIMIT:
            raise RuntimeError("The delivery receipt exceeds the recovery size limit; no further messages can be sent")
        # zlib's compressBound for default DEFLATE parameters bounds expansion,
        # without requiring Python and upload-artifact to produce identical ZIPs.
        size = len(data)
        deflate_bound = size + (size >> 12) + (size >> 14) + (size >> 25) + 13
        if deflate_bound + RECEIPT_ZIP_METADATA_ALLOWANCE > ARTIFACT_DOWNLOAD_LIMIT:
            raise RuntimeError("The delivery receipt exceeds the conservative archive write limit")
        return data

    def save(self):
        data = self.encoded()
        self.filename.parent.mkdir(parents=True, exist_ok=True)
        temporary = self.filename.with_suffix(".tmp")
        with temporary.open("wb") as file:
            file.write(data)
            file.flush()
            os.fsync(file.fileno())
        temporary.replace(self.filename)

    def recover(self, confirmed=(), retry=()):
        confirmed, retry = set(confirmed), set(retry)
        if confirmed & retry:
            raise ValueError("A Discord request cannot be both confirmed and retried")
        active = self.pending | self.confirmed | self.messages.keys()
        known = active | self.resolutions.keys()
        for key in confirmed | retry:
            if not re.fullmatch(r"[0-9a-f]{64}", key) or key not in known:
                raise ValueError("Recovery inputs must name request hashes from delivery.json")
        self.confirmed.update(confirmed & active)
        self.pending.difference_update(confirmed | retry)
        # Reusing recovery inputs on a failed-job rerun never resends a request
        # which has since received its confirmation.
        for key in confirmed | retry:
            if key in active:
                resolution = "confirmed" if key in confirmed else "retry"
                self.messages.setdefault(key, {})["resolution"] = resolution
                self.resolutions[key] = resolution

    def payload_keys(self, identities):
        keys = set()

        def visit(payload):
            key = message_key(payload)
            if key in keys:
                return
            keys.add(key)
            for fallback in self.fallbacks.get(key, []):
                visit(fallback)

        for identity in identities:
            for payload in self.planned.get(identity, []):
                visit(payload)
        return keys

    def compact(self, identities):
        identities = set(identities)
        retired = self.payload_keys(identities) - self.payload_keys(self.planned.keys() - identities)
        for identity in identities:
            self.planned.pop(identity, None)
        for key in retired:
            message = self.messages.pop(key, {})
            if "resolution" in message:
                self.resolutions[key] = message["resolution"]
            self.fallbacks.pop(key, None)
        self.confirmed.difference_update(retired)

    def finish_snapshot(self, changelog, version, run_id, attempt, identities):
        if self.pending:
            raise RuntimeError("Cannot complete a changelog with uncertain Discord requests")
        self.snapshot = {
            "changelog": changelog,
            "version": version,
            "run_id": str(run_id),
            "attempt": int(attempt),
            "completed_at": datetime.now(timezone.utc).isoformat(),
        }
        self.prepared = True
        self.compact(identities)

    def validate_complete(self, changelog, version, run_id, attempt, identities):
        candidate = DeliveryState(self.filename)
        candidate.absorb(self.data())
        candidate.finish_snapshot(changelog, version, run_id, attempt, identities)
        candidate.encoded()

    def complete(self, changelog, version, run_id, attempt, identities):
        self.finish_snapshot(changelog, version, run_id, attempt, identities)
        self.save()

    def deliver_entry(self, entry, render, send):
        """Keep the initial representation when a PR body changes between attempts."""
        identity = entry.get("url") or "id:" + str(entry["id"])
        if identity not in self.planned:
            self.planned[identity] = list(render(entry))
            self.prepared = True
            self.save()
        for payload in self.planned[identity]:
            self.deliver(payload, send)

    def deliver(self, payload, send):
        key = message_key(payload)
        if key in self.confirmed:
            return
        if self.pending:
            raise RuntimeError("A previous Discord request is uncertain; inspect delivery.json before confirming or retrying it")
        if key in self.fallbacks:
            for message in self.fallbacks[key]:
                self.deliver(message, send)
            self.confirmed.add(key)
            self.save()
            return

        self.prepared = True
        self.pending.add(key)
        components = payload["components"][0]["components"]
        self.messages[key] = {
            "heading": components[0]["content"],
            "footer": components[-1].get("content", ""),
        }
        self.save()
        try:
            result = send(payload)
        except (RejectedDelivery, ValueError):
            self.pending.remove(key)
            self.save()
            raise

        if isinstance(result, list) and result:
            # The original gallery was explicitly rejected. Save the replacement
            # plan before sending any of its independently confirmed messages.
            self.pending.remove(key)
            self.fallbacks[key] = result
            self.save()
            for message in result:
                self.deliver(message, send)
        elif isinstance(result, dict) and isinstance(result.get("message_id"), str) and result["message_id"].isdecimal():
            self.messages[key].update(result)
        else:
            raise RuntimeError("Discord did not confirm a saved message; the request remains uncertain")
        self.confirmed.add(key)
        self.pending.discard(key)
        self.save()


def artifacts(session, api, repository, run_id=None, *, name=None):
    result = []
    scope = f"runs/{run_id}/" if run_id is not None else ""
    url = f"{api}/repos/{repository}/actions/{scope}artifacts"
    params = {"per_page": 100}
    if name is not None:
        params["name"] = name
    while url:
        response = session.get(url, params=params, timeout=30)
        response.raise_for_status()
        result.extend(response.json()["artifacts"])
        url = response.links.get("next", {}).get("url")
        params = None
    return result


@contextmanager
def open_artifact(session, artifact):
    if artifact.get("expired"):
        raise RuntimeError("The changelog recovery artifact has expired; restore a verified receipt before sending")
    with session.get(artifact["archive_download_url"], timeout=30, stream=True) as response:
        response.raise_for_status()
        content = bytearray()
        for chunk in response.iter_content(65536):
            content.extend(chunk)
            if len(content) > ARTIFACT_DOWNLOAD_LIMIT:
                raise RuntimeError("Changelog artifact exceeds the download limit")
    with zipfile.ZipFile(io.BytesIO(content)) as archive:
        yield archive


def read_artifact(session, artifact, filename, archive=None):
    if archive is None:
        with open_artifact(session, artifact) as archive:
            return read_artifact(session, artifact, filename, archive)
    # Read only the expected member, without extracting paths from the archive.
    member = archive.getinfo(filename)
    if member.file_size > ARTIFACT_MEMBER_LIMIT:
        raise RuntimeError("Changelog artifact exceeds the uncompressed limit")
    return archive.read(member).decode("utf-8")


def delivery_attempt(session, api, repository, run_id, attempt):
    """Find an attempted send, including a job cancelled while that step ran."""
    page = 1
    available = False
    incomplete = False
    while True:
        response = session.get(
            f"{api}/repos/{repository}/actions/runs/{run_id}/attempts/{attempt}/jobs",
            params={"per_page": 100, "page": page}, timeout=30,
        )
        response.raise_for_status()
        jobs = response.json()["jobs"]
        for job in jobs:
            if job.get("steps") or job.get("conclusion") == "skipped":
                available = True
            else:
                incomplete = True
            for step in job.get("steps", []):
                if step["name"] != DELIVERY_STEP_NAME or step.get("conclusion") == "skipped":
                    continue
                if step.get("conclusion") is not None or step.get("started_at") or step.get("status") == "in_progress":
                    return step
        if len(jobs) < 100:
            if not available or incomplete:
                raise DeliveryHistoryUnavailable(f"Run {run_id} attempt {attempt} has no complete job history")
            return None
        page += 1


def receipt_inventory(session, api, repository, runs, catalog):
    """List receipt names once per invocation, then join verified producer IDs."""
    known = {run["id"]: run for run in runs}
    inventory = {run_id: [] for run_id in known}
    # The API's name filter is exact, not a prefix. A late rerun of an old run
    # must still contribute every attempt; artifact age is not a history cutoff.
    for attempt in range(1, max((run.get("run_attempt", 1) for run in runs), default=0) + 1):
        name = f"{RECEIPT_PREFIX}{attempt}"
        if name not in catalog:
            catalog[name] = artifacts(session, api, repository, name=name)
        for artifact in catalog[name]:
            producer = artifact.get("workflow_run") or {}
            run = known.get(producer.get("id"))
            if run is None or artifact["name"] != name:
                continue
            if any(field in run and producer.get(field) != run[field] for field in ("head_branch", "head_sha")):
                raise RuntimeError("The changelog receipt does not match its verified producer revision and branch")
            inventory[run["id"]].append(artifact)
    return inventory


def restore_receipts(session, api, repository, runs, state, inventory=None, catalog=None):
    """Restore the latest prepared receipt by artifact time, never run.updated_at.

    A rerun changes its workflow's updated_at, but its earlier artifacts retain
    their original creation times. Preflight failures must not hide a prior state.
    """
    inventory = inventory if inventory is not None else {}
    catalog = catalog if catalog is not None else {}
    missing = [run for run in runs if run["id"] not in inventory]
    if missing:
        inventory.update(receipt_inventory(session, api, repository, missing, catalog))
    receipts = []
    for run in runs:
        receipts.extend(a for a in inventory[run["id"]] if a["name"].startswith(RECEIPT_PREFIX))
    for artifact in sorted(receipts, key=lambda a: (a["created_at"], a.get("id", 0)), reverse=True):
        data = json.loads(read_artifact(session, artifact, "delivery.json"))
        if data.get("prepared", True):
            state.absorb(data)
            return artifact
    return None
