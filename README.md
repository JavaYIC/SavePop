# SavePop

SavePop 是用 C#、.NET 10 和 WPF 编写的独立 Windows 视频下载器。[桌面端](src/SavePop.App/)和 [Edge 扩展](extension/) 在同一仓库维护，共用版本号，分别打包。[本机桥接](src/SavePop.Host/) 随桌面端一起提供。

[下载 Windows 安装包](https://github.com/JavaYIC/SavePop-Desktop/releases/latest) · [单独下载 Edge 扩展 ZIP](https://github.com/JavaYIC/SavePop-Desktop/releases/latest/download/SavePop-edge-extension.zip) · [下载桌面便携 ZIP](https://github.com/JavaYIC/SavePop-Desktop/releases/latest/download/SavePop-windows-x64.zip)

## 使用

1. 首次使用请先安装 Windows 桌面端。安装包已包含扩展，无需再下载扩展 ZIP。
2. 在 Edge 打开 `edge://extensions`，开启「开发人员模式」，点「加载解压缩的扩展」。选择安装目录下的 `extension` 文件夹。单独下载扩展时，先解压再选择包含 `manifest.json` 的文件夹。
3. 将鼠标移入视频画面，点击右上角的「下载」。移出播放器后按钮会隐藏。YouTube 和 B 站详情页无需先播放视频。桥接程序会按需启动 SavePop。默认保存到 Windows「下载」目录下的 `SavePop` 文件夹，可在设置中更改。

桌面端也可以粘贴网址，按 Enter 添加。Ctrl+L 聚焦网址，Ctrl+F 在当前分类按标题或来源查找，Esc 清空搜索。任务按完成时间或创建时间倒序排列。设置里可以选择最高可用画质、最高 1080p 或最高 720p，以及 1 至 3 项同时下载。已入队任务保留原始目录与画质设置。降低并发数不会中断已开始的任务。

SavePop 优先选择可用的最高分辨率和帧率的 MP4，画面和音频分开时用 FFmpeg 合并。支持 YouTube 和 B 站详情页链接，以及可解析的网页媒体地址。YouTube 在同分辨率、同帧率下优先选择 HTTPS 直连，再比较码率。

完整 MP4 直链由 C# 直接下载。服务器支持可靠的字节范围请求时，最多并行下载 8 个分段。取消或中断后，可重试的直链会复核服务器版本和已保存分段的 SHA-256，复用通过验证的部分。服务器不支持时改为单连接。B 站视频详情页通过 yt-dlp 选出原始音视频流，由 C# 并行下载，最后用 FFmpeg 无损封装成 MP4。无法走分轨下载时自动使用原流程。

YouTube 的 HLS 下载最多并行请求 4 个分片。遇到临时网络故障时会延迟重试，必要时重新解析一次同画质的媒体地址并降低并发。HLS 出错后会优先尝试同画质的 MP4 直连，其次尝试可直接封装为 MP4 的 VP9 或 AV1 视频流，不降低帧率。缺失分片不会作为成功任务保存。进度按视频和音频分轨计算，总量不可靠时仅显示传输状态，文件校验并保存后才显示完成。

默认匿名下载。YouTube 明确要求登录时，可先在网站完成验证，再对该任务选择「登录重试」并手动选取自己的 Netscape 格式登录文件。此文件可用于访问账号，请勿分享。程序不自动读取浏览器，只临时使用所选文件中的 YouTube 域名条目，结束后清理临时副本，不修改原文件。普通重试不会继承登录文件。登录不能替代网站要求的验证或访问权限。

## 本机开发

- 解决方案为 `SavePop.slnx`。桌面端、下载队列、消息桥接分别位于 `src` 下。
- 安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，或将 SDK 解压到 `.local/dotnet`。
- 在 PowerShell 运行 `./scripts/build.ps1`，把 [yt-dlp](https://github.com/yt-dlp/yt-dlp/releases) 的 `yt-dlp.exe` 和 [FFmpeg](https://ffmpeg.org/download.html#build-windows) 的 `ffmpeg.exe`、`ffprobe.exe` 放在 `.local/app/tools`。也可以通过 PATH 提供这些工具。
- 运行 `./scripts/register-edge.ps1`，在当前 Windows 账号下注册本机桥接。桌面程序为 `.local/app/SavePop.exe`。

测试时可用 `SAVEPOP_DATA_DIR`、`SAVEPOP_DOWNLOADS_DIR`、`SAVEPOP_TOOLS_DIR` 指定独立目录。已有 SavePop 窗口时先关闭，再启动测试实例。

## 数据和回归检查

下载记录与设置保存在 `%LOCALAPPDATA%\SavePop`。启动时优先读取 `downloads.json`，有损坏时尽量恢复有效记录，并尝试用 `downloads.json.bak` 补全。恢复后的首次保存会另存损坏的原件。带临时查询参数的直链不会将完整查询串写入重试记录，重启后可能需要重新从网页发起。下载目录中的 `.savepop-work` 保存可续传的临时数据。

Windows 上准备 .NET 10 SDK、Node.js 和 FFmpeg 后，运行 `./scripts/verify.ps1`。它会检查格式、严格构建、管道、队列、媒体、WPF 界面与扩展，使用临时数据和回环服务器。WPF 检查在 `.local/qa/desktop` 下生成不同窗口尺寸的预览。可通过 `-Node` 和 `-Ffmpeg` 显式指定工具路径。

运行 `node tests/browser-smoke.mjs --hover-only` 可在临时 Edge 配置里检查按钮的显示、隐藏、位置和动效。它会启动本地测试页，不会提交下载任务。

不加 `--hover-only` 时，`tests/browser-smoke.mjs` 会实际向已注册的本机桥接发送一条下载任务。应先用独立数据目录和下载目录启动测试实例，并为脚本提供含有 video 元素和可下载媒体的回环测试页。

## 发行版与更新

Windows x64 安装版 `SavePop-<版本>-windows-x64-setup.exe` 内置 .NET 桌面运行时、yt-dlp、FFmpeg 和 YouTube 所用的 Node.js。双击安装 EXE 即可安装到当前 Windows 账号。需要从浏览器下载时，在 Edge 扩展管理页加载安装目录下的 `extension` 文件夹。安装器在当前账号尚未注册 SavePop 桥接时会自动注册。已有桥接时沿用原来的路径。

正式版发布后可在 [GitHub Releases](https://github.com/JavaYIC/SavePop-Desktop/releases) 下载。使用桌面便携 ZIP 时，需要先安装 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。把该 ZIP 解压到自己可写的目录，在该目录运行 `SavePop.exe`。按本机开发一节把下载工具放到程序旁边的 `tools` 文件夹。

把 Edge 扩展 ZIP 解压到单独目录。用桌面 ZIP 中的脚本注册本机桥接，并用 Edge 加载该目录：

```powershell
.\register-edge.ps1 -ExtensionDirectory 'C:\Path\To\SavePop-Edge'
```

桌面端默认在启动时和之后每小时检查本仓库的最新稳定版。也可在「设置」中手动检查或关闭自动检查。检测到更高版本且提供可校验的 Windows 更新包时，搜索框右侧会出现「升级并重启」。下载队列空闲后即可点击。替换程序前会校验 SHA-256，升级后的窗口启动失败时会尝试恢复原程序。Edge 扩展通过单独的 ZIP 更新。

### 从旧版迁移

旧版更新器只认旧的程序文件名。请先退出旧版，使用新版安装包安装到原目录。便携版用户可将新版桌面 ZIP 解压到原目录，保留 `tools`，并按上面的步骤重新注册 Edge 桥接。完成这次迁移后可继续使用「升级并重启」。

首次运行 `SavePop.exe` 会迁移旧版的记录、设置和默认下载文件夹。自定义下载位置保持不变。程序只调整记录中的本地路径，并在数据目录保留改写前的原件。若新旧下载文件夹同时存在，程序会保留两边的文件，旧记录仍指向原路径。扩展文件夹换位置时，请在 Edge 中从新目录加载解压缩的扩展。

从原仓库 `JavaYIC/SavePop` 安装的 1.0 仍会检查原仓库。切换更新来源时，需先安装一次本仓库的版本，或通过原仓库发布的迁移版切换。相同版本号不会触发升级。

## 本地打包

在仓库根目录用 PowerShell 运行以下命令。仅打包扩展时无需安装 .NET SDK。开发时也可以直接在 Edge 加载本仓库的 [extension](extension/) 目录。

| 需要的文件 | 命令 |
| --- | --- |
| `SavePop-edge-extension.zip` | `./scripts/package-release.ps1 -Target Extension` |
| `SavePop-windows-x64.zip` | `./scripts/package-release.ps1 -Target Desktop` |
| 两个独立的 ZIP | `./scripts/package-release.ps1` |

默认输出到 `.local/release/v<版本>/`。可以用 `-OutputDirectory` 指定其他目录。脚本不会覆盖已有的同名包。`VERSION` 与扩展版号同步，按 `1.0`、`1.0.1`、`1.0.2` 递增。打包不会升版或上传文件。发布标签为 `v<版本>`，只推送源码不会触发应用内更新。

维护安装版时，用 [NSIS](https://nsis.sourceforge.io/Download) 的 `makensis.exe` 运行 `./scripts/build-installer.ps1 -CompilerPath <路径>`。离线安装版要求 .NET 10 桌面运行时至少为 10.0.16，并使用 Node.js 24.24.0 的 Windows x64 独立可执行文件。准确的工具版本和下载来源见 [第三方组件说明](installer/notices/THIRD-PARTY.md)。可以用 `-RuntimeDirectory`、`-ToolsDirectory`、`-NodeExecutable` 和 `-FfmpegReleaseDirectory` 指定已有文件。构建脚本会校验工具的 SHA-256，并把第三方许可放入安装目录的 `licenses`。
