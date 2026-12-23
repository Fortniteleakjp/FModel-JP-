"""リリースノートを Discord に Embed で投稿する。

使い方: python post_release_to_discord.py <バージョン> <ZIP の URL> [--dry-run]

- 本文は .github/release-notes/<バージョン>.md を使う
- 同じバージョンの投稿が既にあるときは、新しく投稿せずに編集する（main に push するたびに増えないようにする）
- 環境変数 DISCORD_BOT_TOKEN と DISCORD_CHANNEL_ID が必要
"""
import json
import os
import re
import sys
import time
from pathlib import Path

import requests

REPO_URL = "https://github.com/Fortniteleakjp/FModel-JP-"
API = "https://discord.com/api/v10"
NOTES_DIR = Path(__file__).resolve().parents[1] / "release-notes"
COLOR = 0xE60033

# Discord の上限は、Embed の本文 4096 文字、1 メッセージの Embed 合計 6000 文字・10 個。
# このほかに、Embed 全体が約 10 KB を超えると 413 になる（日本語は 1 文字 3 バイトなので、こちらに先に当たる）
MAX_DESCRIPTION = 2600
MAX_MESSAGE = 5800
MAX_MESSAGE_BYTES = 9000
MAX_EMBEDS = 10


def pack(parts, limit, separator):
    """parts を順につなぎ、limit 文字以下のまとまりにする"""
    chunks = []
    for part in parts:
        if chunks and len(chunks[-1]) + len(separator) + len(part) <= limit:
            chunks[-1] += separator + part
        else:
            chunks.append(part)
    return chunks


def split_text(text, limit):
    """limit 文字以下に分ける。なるべく「### 小見出し」の前で、無理なら行の間で切る"""
    parts = []
    for block in re.split(r"^(?=### )", text, flags=re.MULTILINE):
        block = block.strip("\n")
        if len(block) <= limit:
            parts.append(block)
        else:
            lines = [line[i:i + limit] for line in block.splitlines() for i in range(0, max(len(line), 1), limit)]
            parts += pack(lines, limit, "\n")
    return pack([part for part in parts if part.strip()], limit, "\n\n")


def build_embeds(version, download_url, notes):
    release_url = f"{REPO_URL}/releases/tag/{version}"
    title = f"FModel-JP {version}"
    heading = re.match(r"#\s+(.+)", notes)
    if heading:
        title = heading.group(1).strip()
        notes = notes[heading.end():]

    # 本文の画像は Embed では記法がそのまま文字で出るので、最初の 1 枚を先頭の Embed の画像にして本文から外す
    image = re.search(r"!\[[^\]]*\]\((\S+?)\)", notes)
    notes = re.sub(r"^!\[[^\]]*\]\(\S+?\)\n*", "", notes, flags=re.MULTILINE)

    # 「## 見出し」ごとに 1 つの Embed にする。最初の見出しより前は、先頭の Embed の本文にする
    intro, *sections = re.split(r"^##\s+", notes, flags=re.MULTILINE)
    first, *rest = split_text(intro.strip() or "新しいバージョンを公開しました。", MAX_DESCRIPTION)
    embeds = [{
        "title": title[:256],
        "url": release_url,
        "description": first,
        "color": COLOR,
        "fields": [{
            "name": "ダウンロード",
            "value": f"[ZIP]({download_url})\n[FModel.exe]({REPO_URL}/releases/download/{version}/FModel.exe)\n[GitHub で見る]({release_url})",
        }],
    }]
    if image:
        embeds[0]["image"] = {"url": image.group(1)}
    embeds += [{"title": "（続き）", "description": chunk, "color": COLOR} for chunk in rest]
    for section in sections:
        name, _, body = section.partition("\n")
        for i, chunk in enumerate(split_text(body.strip(), MAX_DESCRIPTION)):
            embeds.append({
                "title": (name.strip() + ("（続き）" if i else ""))[:256],
                "description": chunk,
                "color": COLOR,
            })
    return embeds


def embed_size(embed):
    fields = sum(len(f["name"]) + len(f["value"]) for f in embed.get("fields", []))
    return len(embed.get("title", "")) + len(embed.get("description", "")) + fields


def fits(embeds):
    return (len(embeds) <= MAX_EMBEDS
            and sum(map(embed_size, embeds)) <= MAX_MESSAGE
            and len(json.dumps(embeds, ensure_ascii=False).encode()) <= MAX_MESSAGE_BYTES)


def build_messages(version, embeds):
    groups = [[]]
    for embed in embeds:
        if groups[-1] and not fits(groups[-1] + [embed]):
            groups.append([])
        groups[-1].append(embed)

    # 2 通目以降も先頭の Embed にリリースの URL を付け、次に実行したときに見つけられるようにする
    for group in groups:
        group[0].setdefault("url", f"{REPO_URL}/releases/tag/{version}")
    return [{"embeds": group, "allowed_mentions": {"parse": []}} for group in groups]


def comparable(embeds):
    return [(e.get("title"), e.get("url"), e.get("description"), e.get("image", {}).get("url"),
             [(f["name"], f["value"]) for f in e.get("fields", [])]) for e in embeds]


class Discord:
    def __init__(self, token):
        self.session = requests.Session()
        self.session.headers.update({
            "Authorization": f"Bot {token}",
            "User-Agent": f"DiscordBot ({REPO_URL}, 1.0)",
        })

    def call(self, method, path, **kwargs):
        for _ in range(5):
            response = self.session.request(method, API + path, timeout=30, **kwargs)
            if response.status_code != 429:
                break
            time.sleep(float(response.json().get("retry_after", 1)) + 0.5)
        if not response.ok:
            raise RuntimeError(f"Discord API {method} {path}: {response.status_code} {response.text}")
        return response.json() if response.content else None


def publish(discord, channel_id, version, messages):
    release_url = f"{REPO_URL}/releases/tag/{version}"
    me = discord.call("GET", "/users/@me")["id"]
    path = f"/channels/{channel_id}/messages"
    posted = [m for m in discord.call("GET", path, params={"limit": 100})
              if m["author"]["id"] == me and m["embeds"] and m["embeds"][0].get("url") == release_url]
    posted.sort(key=lambda m: int(m["id"]))

    for i, message in enumerate(messages):
        if i >= len(posted):
            discord.call("POST", path, json=message)
            print(f"投稿しました ({i + 1}/{len(messages)})")
        elif comparable(posted[i]["embeds"]) != comparable(message["embeds"]):
            discord.call("PATCH", f"{path}/{posted[i]['id']}", json=message)
            print(f"更新しました ({i + 1}/{len(messages)})")
        else:
            print(f"変更はありません ({i + 1}/{len(messages)})")

    # 本文が短くなって余った、このバージョンの古い投稿を消す
    for extra in posted[len(messages):]:
        discord.call("DELETE", f"{path}/{extra['id']}")
        print("余った投稿を消しました")


def main():
    args = [a for a in sys.argv[1:] if a != "--dry-run"]
    if len(args) != 2:
        sys.exit(__doc__)
    version, download_url = args

    notes_path = NOTES_DIR / f"{version}.md"
    notes = notes_path.read_text(encoding="utf-8-sig") if notes_path.exists() else ""
    messages = build_messages(version, build_embeds(version, download_url, notes.strip()))

    if "--dry-run" in sys.argv:
        for i, message in enumerate(messages, 1):
            size = len(json.dumps(message["embeds"], ensure_ascii=False).encode())
            print(f"--- メッセージ {i}: {sum(map(embed_size, message['embeds']))} 文字 / {size} バイト")
            for embed in message["embeds"]:
                print(f"  [{embed['title']}] {len(embed['description'])} 文字")
        return

    token = os.environ.get("DISCORD_BOT_TOKEN", "").strip()
    channel_id = os.environ.get("DISCORD_CHANNEL_ID", "").strip()
    if not token or not channel_id:
        print("::warning::DISCORD_BOT_TOKEN か DISCORD_CHANNEL_ID が無いため、Discord には投稿しません")
        return
    publish(Discord(token), channel_id, version, messages)


if __name__ == "__main__":
    main()
