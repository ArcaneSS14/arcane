# SPDX-License-Identifier: AGPL-3.0-or-later

"""Validate the client's main journal and save its actual packaged contents."""

from __future__ import annotations

import argparse
import hashlib
from pathlib import Path, PurePosixPath
import zipfile

import yaml

from .delivery import SNAPSHOT_FILENAME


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


def save_snapshot(filename: str | Path, client_package: str | Path, destination: str | Path) -> None:
    source, member = validate_source(filename)
    with open(client_package, "rb") as package_file:
        with zipfile.ZipFile(package_file) as package:
            try:
                stream = package.read(member)
            except KeyError:
                raise ValueError(f"The client package does not contain {member}") from None
            require_main_journal(
                ((name, package.read(name)) for name in package.namelist()
                 if PurePosixPath(name).parent == PurePosixPath("Changelog") and PurePosixPath(name).suffix == ".yml"),
                member,
            )
        if stream != normalize_packaged_text(source.read_bytes()):
            raise ValueError("The packaged changelog does not match the source used by the build")
        package_file.seek(0)
        digest = hashlib.sha256()
        for chunk in iter(lambda: package_file.read(1024 * 1024), b""):
            digest.update(chunk)

    output = Path(destination)
    output.mkdir(parents=True, exist_ok=True)
    (output / SNAPSHOT_FILENAME).write_bytes(stream)
    (output / "client-sha256.txt").write_text(digest.hexdigest() + "\n", encoding="utf-8")


def main(argv=None) -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--file", required=True, help="Configured main changelog, relative to the repository root.")
    parser.add_argument("--client-package", default="release/SS14.Client.zip")
    modes = parser.add_mutually_exclusive_group(required=True)
    modes.add_argument("--validate-only", action="store_true", help="Check the client's main journal before packaging.")
    modes.add_argument("--output-dir", help="Save the packaged journal and client hash in this directory.")
    args = parser.parse_args(argv)
    if args.validate_only:
        _, member = validate_source(args.file)
        print(f"Validated main changelog: {member}")
    else:
        save_snapshot(args.file, args.client_package, args.output_dir)
        print("Saved the exact packaged changelog and client SHA256")


if __name__ == "__main__":
    main()
