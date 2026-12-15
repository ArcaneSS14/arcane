#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2024 Pieter-Jan Briers <pieterjan.briers+git@gmail.com>
# SPDX-FileCopyrightText: 2024 Piras314 <p1r4s@proton.me>
# SPDX-FileCopyrightText: 2025 Aiden <28298836+Aidenkrz@users.noreply.github.com>
# SPDX-FileCopyrightText: 2025 Aiden <aiden@djkraz.com>
#
# SPDX-License-Identifier: AGPL-3.0-or-later

from __future__ import annotations

import argparse
import os
import re
import time
from pathlib import Path
from typing import Iterable
from urllib.parse import urlsplit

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

def main():
    parser = argparse.ArgumentParser(description="Publish packages to Robust.Cdn.")
    parser.add_argument("--fork-id", default="arcane")
    args = parser.parse_args()
    version = os.environ["GITHUB_SHA"]

    files = sorted(
        os.path.join(RELEASE_DIR, name) for name in os.listdir(RELEASE_DIR)
        if name == "SS14.Client.zip" or re.fullmatch(r"SS14\.Server_.+\.zip", name)
    )
    client = os.path.join(RELEASE_DIR, "SS14.Client.zip")
    if client not in files or len(files) < 2 or not all(os.path.isfile(file) for file in files):
        raise RuntimeError("Both a client package and a server package are required before publishing")

    with requests.Session() as session:
        session.headers.update({"Authorization": f"Bearer {os.environ['PUBLISH_TOKEN']}"})
        publish(session, args.fork_id, version, files)

    platforms = {Path(file).stem.removeprefix("SS14.Server_") for file in files if file != client}
    wait_for_manifest(args.fork_id, version, platforms)
    print("Version is listed in the public CDN manifest.")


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


def wait_for_manifest(fork_id: str, version: str, platforms: set[str]) -> None:
    url = f"{PUBLIC_CDN_URL}fork/{fork_id}/manifest"
    public = urlsplit(PUBLIC_CDN_URL)
    with requests.Session() as session:
        for attempt in range(12):
            try:
                response = session.get(url, headers={"Cache-Control": "no-cache"},
                                       timeout=(10, 30), allow_redirects=False)
                response.raise_for_status()
                if not 200 <= response.status_code < 300:
                    raise ValueError("Public manifest redirected")
                build = response.json()["builds"][version]
                urls = [build["client"]["url"], *(build["server"][platform]["url"] for platform in platforms)]
                if all(
                    isinstance(download, str) and not any(char.isspace() for char in download)
                    and (parsed := urlsplit(download)).scheme in {"http", "https"}
                    and (parsed.scheme, parsed.netloc) == (public.scheme, public.netloc)
                    and parsed.path not in {"", "/"}
                    for download in urls
                ):
                    return
            except (requests.RequestException, KeyError, TypeError, ValueError):
                pass
            if attempt < 11:
                time.sleep(5)
    raise RuntimeError(f"CDN accepted publication but did not list {fork_id}/{version} with all packages")


def get_engine_version() -> str:
    import xml.etree.ElementTree as ET
    tree = ET.parse(os.path.join("RobustToolbox", "MSBuild", "Robust.Engine.Version.props"))
    version = tree.getroot().find(".//Version").text.strip()
    return version


if __name__ == '__main__':
    main()
