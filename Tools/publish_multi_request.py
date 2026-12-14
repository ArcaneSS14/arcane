#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2024 Pieter-Jan Briers <pieterjan.briers+git@gmail.com>
# SPDX-FileCopyrightText: 2024 Piras314 <p1r4s@proton.me>
# SPDX-FileCopyrightText: 2025 Aiden <28298836+Aidenkrz@users.noreply.github.com>
# SPDX-FileCopyrightText: 2025 Aiden <aiden@djkraz.com>
#
# SPDX-License-Identifier: AGPL-3.0-or-later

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
    args = parser.parse_args()
    if not args.version:
        parser.error("--version or GITHUB_SHA is required")

    if args.verify_only:
        verify_publication(args.fork_id, args.version)
        return

    files = list(get_files_to_publish())
    if not os.path.isfile(os.path.join(RELEASE_DIR, "SS14.Client.zip")) or not any(
        os.path.basename(file).startswith("SS14.Server_") and file.endswith(".zip") for file in files
    ):
        raise RuntimeError("Both a client package and a server package are required before publishing")

    with requests.Session() as session:
        session.headers.update({"Authorization": f"Bearer {os.environ['PUBLISH_TOKEN']}"})
        publish(session, args.fork_id, args.version, files)

    verify_publication(args.fork_id, args.version, os.path.join(RELEASE_DIR, "SS14.Client.zip"))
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


def verify_publication(fork_id: str, version: str, client_path: str | None = None) -> None:
    client_hash = None
    if client_path is not None:
        with open(client_path, "rb") as file:
            digest = hashlib.sha256()
            for chunk in iter(lambda: file.read(1024 * 1024), b""):
                digest.update(chunk)
            client_hash = digest.hexdigest().upper()

    # Ingestion and public manifest generation continue after publish/finish returns.
    # Use a separate session so the upload token never reaches public download URLs.
    with requests.Session() as session:
        session.headers.update({"Cache-Control": "no-cache"})
        for attempt in range(VERIFY_ATTEMPTS):
            try:
                response = session.get(f"{PUBLIC_CDN_URL}fork/{fork_id}/manifest", timeout=(10, 30))
                response.raise_for_status()
                build = response.json().get("builds", {}).get(version)
                if not isinstance(build, dict):
                    raise ValueError(f"Version {version} is not available in the public manifest")
                client = build.get("client")
                servers = build.get("server")
                if not isinstance(client, dict) or not isinstance(servers, dict) or not servers:
                    raise ValueError("The public manifest must contain client and server downloads")
                if client_hash is not None and client.get("sha256", "").upper() != client_hash:
                    raise ValueError("The public client hash does not match the uploaded package")

                verify_download(session, client, "client")
                for platform, server in servers.items():
                    # The CDN injects build.json, so server hashes differ from local packages.
                    verify_download(session, server, f"server {platform}")
                print(f"Public CDN verified: {fork_id}/{version}, client and {len(servers)} server package(s)")
                return
            except (requests.RequestException, ValueError) as error:
                if attempt + 1 == VERIFY_ATTEMPTS:
                    raise RuntimeError(f"Public CDN verification failed: {error}") from error
                print(f"Public CDN is not ready ({attempt + 1}/{VERIFY_ATTEMPTS}): {error}")
                time.sleep(VERIFY_DELAY_SECONDS)


def verify_download(session: requests.Session, artifact: dict, label: str) -> None:
    if not isinstance(artifact, dict):
        raise ValueError(f"Invalid {label} metadata")
    url = artifact.get("url", "")
    public = urlparse(PUBLIC_CDN_URL)
    actual = urlparse(url)
    if (actual.scheme, actual.netloc) != (public.scheme, public.netloc):
        raise ValueError(f"The {label} download does not use the configured public CDN")
    if not re.fullmatch(r"[0-9A-Fa-f]{64}", artifact.get("sha256", "")):
        raise ValueError(f"The {label} download has no valid SHA256")

    # Robust.Cdn serves these routes through GET; HEAD returns 405.
    with session.get(url, stream=True, timeout=(10, 30)) as response:
        response.raise_for_status()
        if next(response.iter_content(chunk_size=4), b"") != b"PK\x03\x04":
            raise ValueError(f"The {label} download is not a ZIP archive")
        length = response.headers.get("Content-Length")
        if "size" in artifact and length is not None and int(length) != artifact["size"]:
            raise ValueError(f"The {label} download size does not match the public manifest")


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
