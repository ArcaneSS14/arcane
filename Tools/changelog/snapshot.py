# SPDX-License-Identifier: AGPL-3.0-or-later

"""Verify the client package has the checked-in changelog."""

from __future__ import annotations

import argparse
from pathlib import Path, PurePosixPath
import zipfile

import yaml

REPOSITORY_ROOT = Path(__file__).resolve().parents[2]
MAIN_CHANGELOG_NAME = "Arcane"


def journal_name(stream: bytes, filename: str) -> str | None:
    data = yaml.safe_load(stream)
    if data is None:
        return None
    if not isinstance(data, dict):
        raise ValueError(f"Invalid changelog: {filename}")
    name = data.get("Name")
    if name is not None and not isinstance(name, str):
        raise ValueError(f"Invalid changelog name in {filename}")
    name = name if name and name.strip() else PurePosixPath(filename).stem
    admin_only = data.get("AdminOnly", False)
    if name == MAIN_CHANGELOG_NAME and (
        admin_only is True or isinstance(admin_only, str) and admin_only.strip().lower() == "true"
    ):
        raise ValueError(f"The main changelog {filename} must be visible to all players; AdminOnly cannot be true")
    return name


def require_main_journal(journals, expected_member: str) -> None:
    main = [name for name, stream in journals if journal_name(stream, name) == MAIN_CHANGELOG_NAME]
    if main != [expected_member]:
        raise ValueError(f"Exactly one main changelog named {MAIN_CHANGELOG_NAME} must be loaded, from {expected_member}; found {main}")


def validate_source(filename: str | Path) -> tuple[Path, str]:
    source = Path(filename)
    if not source.is_absolute():
        source = REPOSITORY_ROOT / source
    journal_dir = (REPOSITORY_ROOT / "Resources" / "Changelog").resolve()
    if source.parent.resolve() != journal_dir or source.suffix != ".yml":
        raise ValueError("The main changelog must be a .yml file directly inside Resources/Changelog")
    if not source.is_file():
        raise ValueError(f"The configured changelog does not exist: {source}")
    member = f"Changelog/{source.name}"
    require_main_journal(
        ((f"Changelog/{file.name}", file.read_bytes()) for file in sorted(journal_dir.glob("*.yml")) if file.is_file()),
        member,
    )
    return source, member


def normalize_packaged_text(stream: bytes) -> bytes:
    # Match Robust.Packaging's AssetPassNormalizeText: StreamReader.ReadLine,
    # followed by UTF-8 without BOM and one LF after each returned line.
    text = stream.decode("utf-8-sig").replace("\r\n", "\n").replace("\r", "\n")
    if text and not text.endswith("\n"):
        text += "\n"
    return text.encode("utf-8")


def verify_package(filename: str | Path, client_package: str | Path) -> None:
    source, member = validate_source(filename)
    with zipfile.ZipFile(client_package) as package:
        require_main_journal(
            ((name, package.read(name)) for name in package.namelist()
             if PurePosixPath(name).parent == PurePosixPath("Changelog") and PurePosixPath(name).suffix == ".yml"),
            member,
        )
        if package.read(member) != normalize_packaged_text(source.read_bytes()):
            raise ValueError("The packaged changelog does not match the source used by the build")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--file", default="Resources/Changelog/ArcaneChangelog.yml")
    parser.add_argument("--client-package", default="release/SS14.Client.zip")
    args = parser.parse_args()
    verify_package(args.file, args.client_package)
    print("Packaged changelog matches the checked-in journal.")


if __name__ == "__main__":
    main()
