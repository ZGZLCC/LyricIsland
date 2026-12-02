"""测网易云歌词接口是否可用（只读）。"""
import json
import urllib.parse
import urllib.request

UA = {"User-Agent": "Mozilla/5.0", "Referer": "https://music.163.com/"}
out = []


def get(url):
    return urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=15).read().decode("utf-8", "ignore")


try:
    q = urllib.parse.quote("孤勇者 陈奕迅")
    d = json.loads(get(f"https://music.163.com/api/search/get?s={q}&type=1&limit=3"))
    songs = d.get("result", {}).get("songs", [])
    out.append(f"search hits={len(songs)}")
    if songs:
        s = songs[0]
        out.append(f"  id={s['id']} {s['name']} - {'/'.join(a['name'] for a in s['artists'])} dur={s['duration']}ms")
        j = json.loads(get(f"https://music.163.com/api/song/lyric?id={s['id']}&lv=1&tv=-1"))
        lrc = j.get("lrc", {}).get("lyric", "")
        out.append(f"lyric len={len(lrc)}")
        out.append(lrc[:200].replace("\n", " | "))
except Exception as exc:  # noqa: BLE001
    out.append(f"ERR {type(exc).__name__} {exc}")

open("netease-test.txt", "w", encoding="utf-8").write("\n".join(out))
print("done")
