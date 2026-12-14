#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2024 Pieter-Jan Briers <pieterjan.briers+git@gmail.com>
# SPDX-FileCopyrightText: 2024 Piras314 <p1r4s@proton.me>
# SPDX-FileCopyrightText: 2025 Aiden <28298836+Aidenkrz@users.noreply.github.com>
# SPDX-FileCopyrightText: 2025 Aiden <aiden@djkraz.com>
#
# SPDX-License-Identifier: AGPL-3.0-or-later

from __future__ import annotations

import argparse
import hashlib
import os
import re
import time
from typing import Iterable
from urllib.parse import urlparse

import requests

RELEASE_DIR = "release"

#
# CONFIGURATION PARAMETERS
# Forks should change these to publish to their own infrastructure.
#
ROBUST_CDN_URL = os.environ.get(
    "ROBUST_CDN_URL",
    "https://cdn.arcane-station.ru/",
)

ROBUST_CDN_URL = ROBUST_CDN_URL.rstrip("/") + "/"
PUBLIC_CDN_URL = (os.environ.get("ROBUST_CDN_PUBLIC_URL") or ROBUST_CDN_URL).rstrip("/") + "/"
HTTP_TIMEOUT = (10, 300)
VERIFY_ATTEMPTS = 12
VERIFY_DELAY_SECONDS = 5

def main():
    parser = argparse.ArgumentParser(description="Publish a build and verify its public CDN downloads.")
    parser.add_argument("--fork-id", default="arcane")
    parser.add_argument("--version", default=os.environ.get("GITHUB_SHA"))
    parser.add_argument("--verify-only", action="store_true", help="Check the public CDN without uploading anything.")
    parser.add_argument("--client-sha256-file", help="Use the SHA256 saved with the packaged changelog instead of hashing the local client again.")
    parser.add_argument("--server-platform", action="append", default=[], help="For verification only: require this server RID (repeatable).")
    args = parser.parse_args()
    if not args.version:
        parser.error("--version or GITHUB_SHA is required")
    if args.server_platform and not args.verify_only:
        parser.error("--server-platform requires --verify-only")

    expected_hash = None
    if args.client_sha256_file:
        with open(args.client_sha256_file, encoding="utf-8") as file:
            expected_hash = file.read().strip()
        if not re.fullmatch(r"[0-9A-Fa-f]{64}", expected_hash):
            parser.error("The saved client SHA256 is invalid")

    if args.verify_only:
        verify_publication(
            args.fork_id, args.version, expected_client_hash=expected_hash,
            expected_server_platforms=args.server_platform,
        )
        return

    files = list(get_files_to_publish())
    server_platforms = {
        match.group(1) for file in files
        if (match := re.fullmatch(r"SS14\.Server_(.+)\.zip", os.path.basename(file)))
    }
    if not os.path.isfile(os.path.join(RELEASE_DIR, "SS14.Client.zip")) or not server_platforms:
        raise RuntimeError("Both a client package and a server package are required before publishing")

    with requests.Session() as session:
        session.headers.update({"Authorization": f"Bearer {os.environ['PUBLISH_TOKEN']}"})
        publish(session, args.fork_id, args.version, files)

    verify_publication(
        args.fork_id, args.version, os.path.join(RELEASE_DIR, "SS14.Client.zip"),
        expected_client_hash=expected_hash,
        expected_server_platforms=server_platforms,
    )
    print("SUCCESS! Public CDN downloads verified.")


def publish(session: requests.Session, fork_id: str, version: str, files: Iterable[str]) -> None:
    print(f"Starting publish on Robust.Cdn for version {version}")

    data = {
        "version": version,
        "engineVersion": get_engine_version(),
    }
    headers = {
        "Content-Type": "application/json"
    }
    resp = session.post(f"{ROBUST_CDN_URL}fork/{fork_id}/publish/start", json=data, headers=headers, timeout=HTTP_TIMEOUT)
    resp.raise_for_status()
    print("Publish successfully started, adding files...")

    for file in files:
        print(f"Publishing {file}")
        with open(file, "rb") as f:
            headers = {
                "Content-Type": "application/octet-stream",
                "Robust-Cdn-Publish-File": os.path.basename(file),
                "Robust-Cdn-Publish-Version": version
            }
            resp = session.post(f"{ROBUST_CDN_URL}fork/{fork_id}/publish/file", data=f, headers=headers, timeout=HTTP_TIMEOUT)

        resp.raise_for_status()

    print("Successfully pushed files, finishing publish...")

    data = {
        "version": version
    }
    headers = {
        "Content-Type": "application/json"
    }
    resp = session.post(f"{ROBUST_CDN_URL}fork/{fork_id}/publish/finish", json=data, headers=headers, timeout=HTTP_TIMEOUT)
    resp.raise_for_status()


def verify_publication(
    fork_id: str,
    version: str,
    client_path: str | None = None,
    *,
    expected_client_hash: str | None = None,
    expected_server_platforms: Iterable[str] = (),
) -> None:
    client_hash = require_sha256(expected_client_hash, "The selected client package") if expected_client_hash is not None else None
    server_platforms = set(expected_server_platforms)
    if client_path is not None and client_hash is None:
        with open(client_path, "rb") as file:
            digest = hashlib.sha256()
            for chunk in iter(lambda: file.read(1024 * 1024), b""):
                digest.update(chunk)
            client_hash = digest.hexdigest().upper()

    # Ingestion and public manifest generation continue after publish/finish returns.
    # Use a separate session so the upload token never reaches public download URLs.
    with requests.Session() as session:
        session.headers.update({"Cache-Control": "no-cache"})
        verified_downloads = {}
        for attempt in range(VERIFY_ATTEMPTS):
            try:
                manifest = read_public_manifest(session, fork_id)
                builds = manifest.get("builds") if isinstance(manifest, dict) else None
                build = builds.get(version) if isinstance(builds, dict) else None
                if not isinstance(build, dict):
                    verified_downloads.clear()
                    raise ValueError(f"Version {version} is not available in the public manifest")
                client = build.get("client")
                servers = build.get("server")
                if not isinstance(client, dict) or not isinstance(servers, dict) or not servers:
                    verified_downloads.clear()
                    raise ValueError("The public manifest must contain client and server downloads")

                downloads = {"client": client, **{f"server {platform}": server for platform, server in servers.items()}}
                identities = {
                    label: (artifact.get("url"), artifact.get("sha256"), "size" in artifact, artifact.get("size"))
                    for label, artifact in downloads.items() if isinstance(artifact, dict)
                }
                # Retry only failed downloads while their manifest identity is unchanged.
                verified_downloads = {
                    label: identity for label, identity in verified_downloads.items()
                    if identities.get(label) == identity
                }
                public_client_hash = require_sha256(client.get("sha256"), "The public client download")
                if client_hash is not None and public_client_hash != client_hash:
                    raise ValueError("The public client hash does not match the selected package")
                missing_platforms = server_platforms - servers.keys()
                if missing_platforms:
                    raise ValueError(f"The public manifest is missing server platforms: {', '.join(sorted(missing_platforms))}")

                for label, artifact in downloads.items():
                    if label in verified_downloads:
                        continue
                    # The CDN injects build.json, so server hashes differ from local packages.
                    verify_download(session, artifact, label)
                    verified_downloads[label] = identities[label]
                print(f"Public CDN verified: {fork_id}/{version}, client and {len(servers)} server package(s)")
                return
            except (requests.RequestException, ValueError) as error:
                if attempt + 1 == VERIFY_ATTEMPTS:
                    raise RuntimeError(f"Public CDN verification failed: {error}") from error
                print(f"Public CDN is not ready ({attempt + 1}/{VERIFY_ATTEMPTS}): {error}")
                time.sleep(VERIFY_DELAY_SECONDS)


def get_public_client_hash(version: str, fork_id: str = "arcane") -> str:
    """Select a recovery snapshot; full download verification still follows."""
    with requests.Session() as session:
        session.headers.update({"Cache-Control": "no-cache"})
        manifest = read_public_manifest(session, fork_id)
        try:
            digest = manifest["builds"][version]["client"]["sha256"]
        except (KeyError, TypeError):
            raise RuntimeError(f"The public manifest has no client SHA256 for {version}") from None
        try:
            return require_sha256(digest, "The public client download")
        except ValueError:
            raise RuntimeError(f"The public manifest has no valid client SHA256 for {version}") from None


def read_public_manifest(session: requests.Session, fork_id: str):
    response = session.get(
        f"{PUBLIC_CDN_URL}fork/{fork_id}/manifest", timeout=(10, 30), allow_redirects=False,
    )
    check_public_response(response, "manifest")
    return response.json()


def check_public_response(response: requests.Response, label: str) -> None:
    response.raise_for_status()
    if 300 <= response.status_code < 400:
        raise ValueError(f"The public {label} redirected instead of serving the requested resource")


def require_sha256(value: object, label: str) -> str:
    if not isinstance(value, str) or not re.fullmatch(r"[0-9A-Fa-f]{64}", value):
        raise ValueError(f"{label} has no valid SHA256")
    return value.upper()


def verify_download(session: requests.Session, artifact: dict, label: str) -> None:
    if not isinstance(artifact, dict):
        raise ValueError(f"Invalid {label} metadata")
    url = artifact.get("url", "")
    if not isinstance(url, str):
        raise ValueError(f"Invalid {label} download URL")
    public = urlparse(PUBLIC_CDN_URL)
    actual = urlparse(url)
    if (actual.scheme, actual.netloc) != (public.scheme, public.netloc):
        raise ValueError(f"The {label} download does not use the configured public CDN")
    expected_hash = require_sha256(artifact.get("sha256"), f"The {label} download")

    # Robust.Cdn serves these routes through GET; HEAD returns 405.
    with session.get(url, stream=True, timeout=(10, 30), allow_redirects=False) as response:
        check_public_response(response, f"{label} download")
        digest = hashlib.sha256()
        downloaded_size = 0
        prefix = b""
        for chunk in response.iter_content(chunk_size=1024 * 1024):
            if len(prefix) < 4:
                prefix += chunk[:4 - len(prefix)]
            digest.update(chunk)
            downloaded_size += len(chunk)

        if prefix != b"PK\x03\x04":
            raise ValueError(f"The {label} download is not a ZIP archive")
        if "size" in artifact and downloaded_size != artifact["size"]:
            raise ValueError(f"The {label} download size does not match the public manifest")
        if digest.hexdigest().upper() != expected_hash:
            raise ValueError(f"The {label} download SHA256 does not match the public manifest")


def get_files_to_publish() -> Iterable[str]:
    for file in os.listdir(RELEASE_DIR):
        yield os.path.join(RELEASE_DIR, file)


def get_engine_version() -> str:
    import xml.etree.ElementTree as ET
    tree = ET.parse(os.path.join("RobustToolbox", "MSBuild", "Robust.Engine.Version.props"))
    version = tree.getroot().find(".//Version").text.strip()
    return version


if __name__ == '__main__':
    main()
