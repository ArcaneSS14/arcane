# SPDX-License-Identifier: AGPL-3.0-or-later

"""Durable Discord receipts, adapted from ArcaneSS14/arcane-new PR #100.

Source revision: 84d8d88e07bafba5f03a78ea95d71ad09bb0c6ed.
Only a confirmed response or an explicit operator resolution permits a replay.
"""

import hashlib
import io
import json
import os
from datetime import datetime, timezone
from pathlib import Path
import re
import zipfile


DELIVERY_STEP_NAME = "Publish changelog (Discord)"
RECEIPT_PREFIX = "changelog-delivery-"
SNAPSHOT_ARTIFACT = "published-changelog"
SNAPSHOT_FILENAME = "ArcaneChangelog.yml"


class RejectedDelivery(RuntimeError):
    """Discord explicitly rejected a request without creating its message."""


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
        self.snapshot = data.get("snapshot")

    def save(self):
        self.filename.parent.mkdir(parents=True, exist_ok=True)
        temporary = self.filename.with_suffix(".tmp")
        data = {
            "version": 1,
            "prepared": self.prepared,
            "confirmed": sorted(self.confirmed),
            "pending": sorted(self.pending),
            "messages": self.messages,
            "fallbacks": self.fallbacks,
            "planned": self.planned,
            "snapshot": self.snapshot,
        }
        with temporary.open("w", encoding="utf-8") as file:
            json.dump(data, file, ensure_ascii=False, indent=2)
            file.write("\n")
            file.flush()
            os.fsync(file.fileno())
        temporary.replace(self.filename)

    def recover(self, confirmed=(), retry=()):
        confirmed, retry = set(confirmed), set(retry)
        if confirmed & retry:
            raise ValueError("A Discord request cannot be both confirmed and retried")
        known = self.pending | self.confirmed | self.messages.keys()
        for key in confirmed | retry:
            if not re.fullmatch(r"[0-9a-f]{64}", key) or key not in known:
                raise ValueError("Recovery inputs must name request hashes from delivery.json")
        self.confirmed.update(confirmed)
        self.pending.difference_update(confirmed | retry)
        # Reusing recovery inputs on a failed-job rerun never resends a request
        # which has since received its confirmation.
        for key in confirmed | retry:
            self.messages.setdefault(key, {})["resolution"] = "confirmed" if key in confirmed else "retry"

    def complete(self, changelog, version, run_id, attempt):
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


def artifacts(session, api, repository, run_id):
    result = []
    page = 1
    while True:
        response = session.get(
            f"{api}/repos/{repository}/actions/runs/{run_id}/artifacts",
            params={"per_page": 100, "page": page}, timeout=30,
        )
        response.raise_for_status()
        members = response.json()["artifacts"]
        result.extend(members)
        if len(members) < 100:
            return result
        page += 1


def read_artifact(session, artifact, filename):
    if artifact.get("expired"):
        raise RuntimeError("The changelog recovery artifact has expired; restore a verified receipt before sending")
    # Read only the expected member, without extracting paths from the archive.
    with session.get(artifact["archive_download_url"], timeout=30, stream=True) as response:
        response.raise_for_status()
        content = bytearray()
        for chunk in response.iter_content(65536):
            content.extend(chunk)
            if len(content) > 16 * 1024 * 1024:
                raise RuntimeError("Changelog artifact exceeds the download limit")
    with zipfile.ZipFile(io.BytesIO(content)) as archive:
        member = archive.getinfo(filename)
        if member.file_size > 32 * 1024 * 1024:
            raise RuntimeError("Changelog artifact exceeds the uncompressed limit")
        return archive.read(member).decode("utf-8")


def delivery_attempt(session, api, repository, run_id, attempt):
    """Find an attempted send, including a job cancelled while that step ran."""
    page = 1
    while True:
        response = session.get(
            f"{api}/repos/{repository}/actions/runs/{run_id}/attempts/{attempt}/jobs",
            params={"per_page": 100, "page": page}, timeout=30,
        )
        response.raise_for_status()
        jobs = response.json()["jobs"]
        for job in jobs:
            for step in job.get("steps", []):
                if step["name"] != DELIVERY_STEP_NAME or step.get("conclusion") == "skipped":
                    continue
                if step.get("conclusion") is not None or step.get("started_at") or step.get("status") == "in_progress":
                    return step
        if len(jobs) < 100:
            return None
        page += 1


def restore_receipts(session, api, repository, runs, state, inventory=None):
    """Restore the latest prepared receipt by artifact time, never run.updated_at.

    A rerun changes its workflow's updated_at, but its earlier artifacts retain
    their original creation times. Preflight failures must not hide a prior state.
    """
    inventory = inventory if inventory is not None else {}
    receipts = []
    for run in runs:
        if run["id"] not in inventory:
            inventory[run["id"]] = artifacts(session, api, repository, run["id"])
        receipts.extend(a for a in inventory[run["id"]] if a["name"].startswith(RECEIPT_PREFIX))
    for artifact in sorted(receipts, key=lambda a: (a["created_at"], a.get("id", 0)), reverse=True):
        data = json.loads(read_artifact(session, artifact, "delivery.json"))
        if data.get("prepared", True):
            state.absorb(data)
            return artifact
    return None
