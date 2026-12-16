# SavePop 版本和发布

- 发布目标为 `JavaYIC/SavePop-Desktop` 的 `main` 分支。先核对远端 URL，本机的 `desktop` 对应此仓库。旧仓库 `JavaYIC/SavePop` 仅在用户明确指定旧仓库时操作。
- 首次公开推送为 `1.0`。此后用户每次明确要求 push 时，先运行 `./scripts/release-version.ps1 -PreparePush`，按远端 main 递增一次补丁号，依次为 `1.0.1`、`1.0.2`，`1.0.9` 之后是 `1.0.10`。将 `VERSION` 和 `extension/manifest.json` 一并提交。重试先核对远端提交，沿用该次版本。普通开发、构建和测试不升版。
- 运行 `./scripts/verify.ps1`，检查暂存区后只推送源码分支，不自动打标签或发 Release。推送后核对远端提交和版本。
- 仅当用户明确要求 release 时，从目标仓库已推送的提交构建，不额外升版。运行 `./scripts/package-release.ps1` 和 `./scripts/build-installer.ps1`，核对版号、文件、扩展加载和更新链路。以 `v<版本>` 在该仓库创建指向准确提交的草稿，上传 `SavePop-windows-x64.zip`、`SavePop-edge-extension.zip` 和 `SavePop-<版本>-windows-x64-setup.exe`。核验 SHA-256 后发布为最新稳定版，再检查 `releases/latest` 的标签、资产 URL 和摘要。不可覆盖既有版本。
- 公共仓库只提交项目源码、图标、脚本、测试和文档。`.local` 中的下载、构建、设备配置和测试档案留在本机。提交前检查暂存区。
