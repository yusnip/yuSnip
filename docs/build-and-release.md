# 开发与公开发布

记修改记录到根目录 `更新记录.txt`，以 `### 更新日志（YYYY-MM-DD）` 标记最新一节。根目录 `版本号.txt` 提供版本号。

- `开发运行.bat` 将 Debug 版编译到 `dist/dev/`，并在根目录写入 `yuSnip 开发版.lnk`。
- 将审查通过的改动和新版本推送到 `yusnip/yuSnip` 后，运行 `编译并发布.bat`（调用 `tools/PublishAll.ps1`），自动依次完成三个渠道的发布：
  1. **GitHub**：调用 `tools/PublishGitHub.ps1`，从公开提交源码构建 `GitHub` 渠道 NativeAOT，创建 Release 并上传 EXE、版本清单和依赖清单。
  2. **官网软件本体**：调用 `tools/PublishWebsite.ps1`，从同一公开提交源码构建 `Website` 渠道 NativeAOT，通过 `.local-private/website-deploy/` 中的 SSH 配置上传 `yuSnip-<版本>.exe`（并链接为 `yuSnip.exe`）与 `version.json`。
  3. **官网更新日志**：调用 `tools/sync_changelog.py` 将根目录 `更新记录.txt` 转换为 `changelog.html` 与 `data/changelog.json`，同步部署到官网。
  - 使用 `-CheckOnly` 做只读预检。
- OCR、抠图、FFmpeg 按 GitHub 组件清单下载，组件包通过独立 Release 分发。

官网首页及文档的交互脚本位于 `tools/website/js/`。独立更新网页交互时，将审查通过的脚本同步到站点同名 `js/` 目录。首页使用 `main.js`，用户文档与生成的更新日志共用 `docs.js`。可在窄屏视口检查首页终端是否稳定，并在更新日志滚动停止后确认正文位置保持不变。

本地新版首页在 [website/index.html](../website/index.html)，可直接用浏览器打开。评审时先从标题滚动至双栏功能展示，检查大字标收进页眉的位置。手机和系统「减少动态效果」模式下，字标保留在正文中。再回到标题，拖动或按回车框选，检查工具栏、标注、贴图和 PNG 导出。下载、手册和更新日志链接指向正式官网。详见[首页策划稿](官网首页策划稿.md)。
