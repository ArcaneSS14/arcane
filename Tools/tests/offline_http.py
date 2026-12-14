# SPDX-License-Identifier: AGPL-3.0-or-later

"""Keep publication tests offline while allowing local HTTP fixtures."""

import unittest
from unittest.mock import patch
from urllib.parse import urlsplit

from requests.adapters import HTTPAdapter


def setUpModule():
    send = HTTPAdapter.send

    def local_only(adapter, request, *args, **kwargs):
        if urlsplit(request.url).hostname not in {"localhost", "127.0.0.1", "::1"}:
            raise AssertionError(f"External HTTP is forbidden in publication tests: {request.url}")
        kwargs["proxies"] = {}
        return send(adapter, request, *args, **kwargs)

    guard = patch.object(HTTPAdapter, "send", local_only)
    guard.start()
    unittest.addModuleCleanup(guard.stop)
