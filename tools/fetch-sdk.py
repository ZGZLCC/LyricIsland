"""Workspace-local .NET 8 SDK fetcher (no admin, no system changes).

PowerShell's schannel cannot acquire credentials under this sandbox, so the
official dotnet-install.ps1 fails; Python's OpenSSL stack works fine.
"""
import json
import pathlib
import shutil
import urllib.request
import zipfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
DEST = ROOT / ".dotnet"
ZIP = ROOT / "tools" / "dotnet-sdk.zip"
META = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/8.0/releases.json"


def get(url):
    req = urllib.request.Request(url, headers={"User-Agent": "curl/8.5.0"})
    return urllib.request.urlopen(req, timeout=120)


def main():
    if (DEST / "dotnet.exe").exists():
        print("already installed:", DEST / "dotnet.exe")
        return
    meta = json.load(get(META))
    url = None
    for rel in meta["releases"]:
        sdk = rel.get("sdk")
        if not sdk:
            continue
        for f in sdk["files"]:
            if f["rid"] == "win-x64" and f["name"].endswith(".zip"):
                url, ver = f["url"], sdk["version"]
                break
        if url:
            break
    print("sdk", ver, url, flush=True)
    with get(url) as r, open(ZIP, "wb") as f:
        shutil.copyfileobj(r, f)
    print("downloaded", ZIP.stat().st_size, "bytes", flush=True)
    zipfile.ZipFile(ZIP).extractall(DEST)
    print("extracted to", DEST)


if __name__ == "__main__":
    main()
