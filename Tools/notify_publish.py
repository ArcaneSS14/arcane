# SPDX-License-Identifier: AGPL-3.0-or-later

import json
import os
import re
from urllib.error import HTTPError, URLError
from urllib.parse import parse_qsl, urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def main():
    webhook = os.environ.get("DISCORD_WEBHOOK_URL", "")
    target = urlsplit(webhook)
    if (target.scheme != "https" or target.netloc not in {"discord.com", "discordapp.com"}
            or not re.fullmatch(r"/api(?:/v\d+)?/webhooks/\d+/[A-Za-z0-9._-]+", target.path)):
        raise SystemExit("Configure a Discord HTTPS webhook before sending the build notice.")

    repository = os.environ["GITHUB_REPOSITORY"]
    sha = os.environ["GITHUB_SHA"]
    commit = f"https://github.com/{repository}/commit/{sha}"
    role = os.environ.get("CHANGELOG_PUBLISH_ROLE_ID", "1512901533677916280")
    payload = {
        "embeds": [{
            "title": "✅ Сборка опубликована",
            "description": "Новая сборка опубликована на CDN и доступна для обновления сервера."
                           f"\n\n**Версия:** [`{sha[:7]}`]({commit})",
            "color": 0x57F287,
            "footer": {"text": "Arcane Station • Deploy"},
            "url": commit,
        }],
        "allowed_mentions": {"parse": []},
    }
    if role:
        payload["content"] = f"<@&{role}>"
        payload["allowed_mentions"]["roles"] = [role]
    query = [(key, value) for key, value in parse_qsl(target.query, keep_blank_values=True) if key != "wait"]
    query.append(("wait", "true"))
    request = Request(target._replace(query=urlencode(query), fragment="").geturl(),
                      data=json.dumps(payload).encode(),
                      headers={"Content-Type": "application/json", "User-Agent": "Arcane-Release-Notifier"})
    try:
        with build_opener(NoRedirect()).open(request, timeout=30):
            print("Discord accepted the build notice.")
    except HTTPError as error:
        raise SystemExit(f"Discord did not accept the build notice (HTTP {error.code}).") from None
    except (URLError, TimeoutError):
        raise SystemExit("Build notice delivery is uncertain; check Discord before retrying.") from None


if __name__ == "__main__":
    main()
