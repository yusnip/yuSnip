---
name: ship
description: Ship a yuSnip macOS release end to end — squash only unpushed macOS commits into one commit on top of the existing remote branch, build arm64/x64 .app bundles, sign/notarize/staple them and create .aar archives, push the macos branch, and publish a GitHub Pre-release named "yuSnip v<version>（macOS 版）" with tag "v<version>-macos". Use when the user asks to commit, build, notarize, push or release macOS changes.
---

# Ship a macOS release

Work from the repository root (`/Users/darcy/Desktop/yuSnip`) on the `macos` branch.
Squash only **unpushed** macOS work into one commit on top of the existing remote
`origin/macos` tip (or `main` only for the very first macOS release). Never rebase,
squash, or force-push commits that are already published on `origin/macos`.
Publish new releases as a **Pre-release** on branch `macos`.

## 0. Preconditions

- macOS host with Xcode Command Line Tools and the .NET SDK used by the repo.
- arm64 libgdiplus via Homebrew (`/opt/homebrew/lib/libgdiplus.dylib`) and x64
  libgdiplus under `/usr/local/lib/libgdiplus.dylib` (see `docs/macos-port.md`).
- Signing identity in the login keychain:
  `Developer ID Application: Darcy xg (GM63B4YUA7)`.
- Notary keychain profile `notaryprofile` works:
  `xcrun notarytool history --keychain-profile notaryprofile`.
- GitHub push permission for `yusnip/yuSnip`. Git credentials are configured
  (`git credential fill` for host `github.com`). `gh` may not be installed; use
  the GitHub REST API with the token from `git credential fill` if needed.

Read the version from the bundle or root `版本号.txt`. For example:

```bash
VERSION=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' \
  dist/macos/arm64/yuSnip.app/Contents/Info.plist)
```

**NOTE**: After reading the Windows yuSnip version number, If we already have a version in macOS published, then abort this `ship` process, and ask what should be done, and asks if user want to raise current version to use forth segment, like Major.Minor.Patch.PlatformFix.  note, this alert should only be done in the first .1 PlatformFix creation, if already got one or user intentionally said that, just keep going without abort. **Also**, make sure this new platform fix version itself is not a new Pre-release, you just swap the Assets and append a small tip on the description (and release date), keep the title Major.Minor.Patch, and do not rewrite/force-push existing tags or published commits.

## 1. Commit: squash only unpushed macOS work

1. Verify the base and working tree:
   ```bash
   git fetch origin
   git status --short
   git log --oneline --decorate origin/macos..HEAD 2>/dev/null || true
   ```
   Do not commit `dist/`, logs, credentials, or local benchmark artifacts.
2. Determine the base:
   - If `origin/macos` exists, the base is **`origin/macos`**. Squash only the
     unpushed commits after it. Never reset to `main` when `main` is behind
     `origin/macos` — that would rewrite already-published macOS history.
   - Only when `origin/macos` does not exist (the very first release) may the
     base be `main`.
   ```bash
   BASE=$(git rev-parse --verify origin/macos 2>/dev/null || git rev-parse main)
   git merge-base --is-ancestor "$BASE" HEAD
   git reset --soft "$BASE"
   git add -A
   git status --short
   git commit -m "feat(macos): prepare v<version> release and polish macOS port"
   ```
   `git diff --cached --stat` must contain only source/docs/tools/release files
   for the new macOS work. The new commit's parent must be `$BASE`.
3. Confirm the history and that no published commit was rewritten:
   ```bash
   test "$(git rev-parse HEAD^)" = "$BASE"
   git log --oneline --decorate -3
   ```

## 2. Build, sign, notarize, staple, archive

1. Build both thin `.app` bundles and normalize bundled dylib minimum macOS
   versions (the build script lowers libgdiplus/ONNX Runtime minos to 11.0):
   ```bash
   ./tools/build-macos.sh --release
   ```
2. Sign + notarize + staple both apps and create `.aar` archives. This requires
   `notaryprofile` to be available; do not print credentials:
   ```bash
   ./tools/sign-notarize-macos.sh
   ```
   To retry one architecture:
   ```bash
   APP_PATH="$PWD/dist/macos/arm64/yuSnip.app" ./tools/sign-notarize-macos.sh
   APP_PATH="$PWD/dist/macos/x64/yuSnip.app" ./tools/sign-notarize-macos.sh
   ```
3. Verify every deliverable:
   ```bash
   for a in dist/macos/arm64/yuSnip.app dist/macos/x64/yuSnip.app; do
     codesign --verify --deep --strict "$a"
     xcrun stapler validate "$a"
     spctl -a -vv --type execute "$a"   # expect: accepted, Notarized Developer ID
   done
   ls -lh dist/macos/yuSnip-"$VERSION"-macos-{arm64,x64}.aar
   aa list -i dist/macos/yuSnip-"$VERSION"-macos-arm64.aar | head
   aa list -i dist/macos/yuSnip-"$VERSION"-macos-x64.aar | head
   ```
   Check all Mach-O files in both bundles have minos <= 11.0 (except any
   deliberately documented exception). Do not proceed if signing/notarization
   or stapling failed.

## 3. Push the macos branch

```bash
git push origin macos
```

The push must be a normal fast-forward on top of `origin/macos`. **Never
force-push or rewrite already-published `macos` commits** (`--force`,
`--force-with-lease`, or rebasing onto `main` are forbidden here). If the push is
rejected, stop and inspect the remote history instead of forcing. Verify the
branch tip matches local `HEAD`:
`git ls-remote --heads origin macos`.

## 4. Create the GitHub Pre-release

Tag pattern and metadata:

- Tag: `v<version>-macos` — e.g. `v1.7.8-macos`
- Branch/target: `macos`
- Release name: `yuSnip v<version>（macOS 版）` — e.g. `yuSnip v1.7.8（macOS 版）`
- Pre-release: **true**
- Assets:
  - `dist/macos/yuSnip-<version>-macos-arm64.aar`
  - `dist/macos/yuSnip-<version>-macos-x64.aar`

Create the tag on the pushed commit and push it, then create the release with
assets. `gh` is optional; the following REST flow works without it (token is
read from git's credential helper and never printed):

```bash
git tag -a "v$VERSION-macos" -m "yuSnip v$VERSION (macOS)"
git push origin "v$VERSION-macos"
```

```python
import json, os, subprocess, urllib.parse, urllib.request
cred = dict(l.split("=", 1) for l in subprocess.check_output(
    ["git", "credential", "fill"], input="protocol=https\nhost=github.com\n\n", text=True).splitlines() if "=" in l)
token = cred["password"]
repo = "yusnip/yuSnip"
version = os.environ["VERSION"]
tag = f"v{version}-macos"
headers = {"Authorization": "Bearer " + token,
           "Accept": "application/vnd.github+json", "User-Agent": "yuSnip-ship"}

def api(url, method="GET", data=None, content_type="application/json"):
    h = dict(headers)
    if content_type: h["Content-Type"] = content_type
    req = urllib.request.Request(url, data=data, method=method, headers=h)
    with urllib.request.urlopen(req, timeout=60) as r:
        return json.load(r)

# body is Chinese markdown mirroring the Windows release style: install notes,
# macOS highlights/changelog, link to README, and optional public-source marker.
body = f"""**安装包说明**
- **Apple Silicon**：`yuSnip-{version}-macos-arm64.aar`
- **Intel**：`yuSnip-{version}-macos-x64.aar`

下载后访达双击 `.aar` 解压得到 `yuSnip.app`。首次运行前请按 README 在「系统设置 → 隐私与安全性」授予屏幕录制、辅助功能/设备控制等权限并重启应用。

### 更新日志 · v{version}

- 完整移植 Windows 版 yuSnip 界面与功能到 macOS
- 支持截图、标注、贴图/画布、长截图、OCR、翻译、滚动截图与录屏
- 录屏支持 FFmpeg 下载与 macOS 13+ 系统内录；macOS 12 及以下降级录画面/麦克风
- 用户级 LaunchAgent 登录启动；macOS 暂不支持应用内更新
- 独立 arm64 / x64 `.app`，Developer ID 签名、Apple 公证并 staple

<!-- yuSnip-public-source:{os.popen('git rev-parse HEAD').read().strip()} -->"""

payload = json.dumps({"tag_name": tag, "target_commitish": "macos",
    "name": f"yuSnip v{version}（macOS 版）", "body": body,
    "draft": False, "prerelease": True}).encode()
rel = api(f"https://api.github.com/repos/{repo}/releases", "POST", payload)

for name in (f"yuSnip-{version}-macos-arm64.aar", f"yuSnip-{version}-macos-x64.aar"):
    path = f"dist/macos/{name}"
    upload_url = rel["upload_url"].split("{")[0] + f"?name={urllib.parse.quote(name)}"
    with open(path, "rb") as f:
        data = f.read()
    req = urllib.request.Request(upload_url, data=data, method="POST",
        headers={**headers, "Content-Type": "application/octet-stream", "Content-Length": str(len(data))})
    with urllib.request.urlopen(req, timeout=600) as r:
        print("uploaded", json.load(r)["name"])
```

If `gh` is available, the equivalent release step is:

```bash
gh release create "v$VERSION-macos" \
  "dist/macos/yuSnip-$VERSION-macos-arm64.aar" \
  "dist/macos/yuSnip-$VERSION-macos-x64.aar" \
  --repo yusnip/yuSnip --prerelease --verify-tag \
  --title "yuSnip v$VERSION（macOS 版）" --notes-file /tmp/macos-release-notes.md
```

After creation, verify the release via
`GET https://api.github.com/repos/yusnip/yuSnip/releases/tags/v<version>-macos`:
check `prerelease == true`, `target_commitish`, release name and both asset
names/sizes. Also verify the remote tag points at the pushed `macos` commit.

## 5. Report

Report the commit hash, branch push result, both `.app`/`.aar` paths, tag, and
the Pre-release URL. Note that TCC permissions may require one final re-grant
after signature changes; this cannot be automated.
