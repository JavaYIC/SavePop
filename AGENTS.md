# SavePop 版本和发布

- 当前版本以根目录的 `VERSION` 为准，首次公开推送用 `1.0`。以后用户明确要求 push 时，按远端 `main` 上的版本递增一个次版本并随源码提交，例如 `1.0` 到 `1.1`，`1.9` 到 `1.10`。同次 push 重试沿用已准备的版本。
- push 只更新源码。用户明确要求 release 时，从对应的已推送提交构建包，用 `v<版本>` 在 GitHub Releases 发布，并同时上传 `SavePop-windows-x64.zip` 和 `SavePop-edge-extension.zip`。release 沿用该提交的版本。
- 运行 `./scripts/package-release.ps1` 本地打包。发布前核对桌面 ZIP 内容、程序集版本、扩展可加载性和稳定 Release 的 SHA-256 资产摘要。
- 公共仓库只提交项目源码、图标、脚本、测试和文档。`.local` 中的下载、构建、设备配置和测试档案留在本机。提交前检查暂存区。
