# AGENTS.md

## 工作流

- 每次完成一个流程/任务后，都在本地做一次 git commit。
- 默认只 commit，不要 push；只有用户明确要求推送时才 push。

## macOS 本地开发

- 本地开发 macOS 版本时也要构建 `.app` 应用包，产物位于 `dist/macos/arm64/yuSnip.app`（Apple Silicon）和 `dist/macos/x64/yuSnip.app`（Intel），不要只交付裸可执行文件。
- 使用 `./tools/build-macos.sh`（Debug）或 `./tools/build-macos.sh --release`（Release）构建。
- 本地开发不需要公证：不要传 `--notarize`，也不需要提交 Apple 公证、staple 或生成 `.aar` 发布包。Developer ID 签名、Apple 公证与 `.aar` 发布包只在发布流程（`@ship`）中执行。
- 为防止每次重建后 macOS TCC 反复要求重新授权，本地构建会用本机 Developer ID 证书做本地签名（不公证、不 staple）；签名身份不可用时会自动退回 ad-hoc 并给出警告。
- 本地验证可直接打开生成的 `.app`，例如：
  ```bash
  open dist/macos/arm64/yuSnip.app
  ```
