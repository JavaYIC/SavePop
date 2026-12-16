# SavePop

SavePop 是用 C#、.NET 10 和 WPF 编写的独立 Windows 视频下载器。桌面端、Edge 扩展和本机桥接按公开协议从零实现。黄色「下载 / NOW」动画沿用用户提供的样式，并保留其 MIT 署名。

## 使用

1. 在 Edge 打开 `edge://extensions`，开启「开发人员模式」。
2. 点「加载解压缩的扩展」，选择本项目的 `extension` 目录。
3. 打开一个可访问的视频详情页。YouTube 和 B 站详情页的播放器右上角直接显示「下载」，其他网站将鼠标移到视频上查看。桥接程序会按需启动 SavePop。默认保存到 Windows「下载」目录下的 `LuoDian` 文件夹，可在设置中更改。

桌面端也可以粘贴网址，按 Enter 添加。Ctrl+L 聚焦网址，Ctrl+F 在当前分类按标题或来源查找，Esc 清空搜索。任务按完成时间或创建时间倒序排列。设置里可以选择最高可用画质、最高 1080p 或最高 720p，以及 1 至 3 项同时下载。已入队任务保留原始目录与画质设置。降低并发数不会中断已开始的任务。

SavePop 从当前地址可解析的格式中优先选择最高分辨率的 MP4。在分辨率相同的情况下按帧率和码率排序。画面和兼容音频分开时，用 FFmpeg 合并。第一版支持 YouTube 和 B 站详情页链接，以及可解析的网页媒体地址。站点登录状态暂未接入。

完整 MP4 直链由 C# 直接下载。服务器支持可靠的字节范围请求时，最多并行下载 8 个分段。取消或中断后，可重试的直链会复核服务器版本和已保存分段的 SHA-256，复用通过验证的部分。服务器不支持时改为单连接。B 站视频详情页通过 yt-dlp 选出原始音视频流，由 C# 并行下载，最后用 FFmpeg 无损封装成 MP4。无法走分轨下载时自动使用原流程。

YouTube 的 HLS 视频保持原有画质排序，最多并行下载 8 个片段。片段重试后仍缺失时，任务会报错，避免将缺段的 MP4 标为完成。

## 本机开发

- 解决方案为 `LuoDian.slnx`。桌面端、下载队列、消息桥接分别位于 `src` 下。
- 安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，或将 SDK 解压到 `.local/dotnet`。
- 在 PowerShell 运行 `./scripts/build.ps1`，把 [yt-dlp](https://github.com/yt-dlp/yt-dlp/releases) 的 `yt-dlp.exe` 和 [FFmpeg](https://ffmpeg.org/download.html#build-windows) 的 `ffmpeg.exe`、`ffprobe.exe` 放在 `.local/app/tools`。也可以通过 PATH 提供这些工具。
- 运行 `./scripts/register-edge.ps1`，在当前 Windows 账号下注册本机桥接。桌面程序为 `.local/app/LuoDian.App.exe`。

测试时可用 `LUODIAN_DATA_DIR`、`LUODIAN_DOWNLOADS_DIR`、`LUODIAN_TOOLS_DIR` 指定独立目录。已有 SavePop 窗口时先关闭，再启动测试实例。

## 数据和回归检查

下载记录与设置保存在 `%LOCALAPPDATA%\LuoDian`。启动时优先读取 `downloads.json`，有损坏时尽量恢复有效记录，并尝试用 `downloads.json.bak` 补全。恢复后的首次保存会另存损坏的原件。带临时查询参数的直链不会将完整查询串写入重试记录，重启后可能需要重新从网页发起。下载目录中的 `.luodian-work` 保存可续传的临时数据。

Windows 上准备 .NET 10 SDK、Node.js 和 FFmpeg 后，运行 `./scripts/verify.ps1`。它会检查格式、严格构建、管道、队列、媒体、WPF 界面与扩展，使用临时数据和回环服务器。WPF 检查在 `.local/qa/desktop` 下生成不同窗口尺寸的预览。可通过 `-Node` 和 `-Ffmpeg` 显式指定工具路径。

`tests/browser-smoke.mjs` 还会实际向已注册的本机桥接发送一条下载任务。应先用独立数据目录和下载目录启动测试实例，并为脚本提供含有 video 元素和可下载媒体的回环测试页。脚本使用临时 Edge 配置，个人浏览器无需加载测试扩展。

## 发行版与更新

Windows x64 安装版 `SavePop-<版本>-windows-x64-setup.exe` 内置 .NET 桌面运行时、yt-dlp、FFmpeg 和 YouTube 所用的 Node.js。双击安装 EXE 即可安装到当前 Windows 账号。需要从浏览器下载时，在 Edge 扩展管理页加载安装目录下的 `extension` 文件夹。安装器在当前账号尚未注册 SavePop 桥接时会自动注册。已有桥接时沿用原来的路径。

正式版发布后可在 [GitHub Releases](https://github.com/JavaYIC/SavePop-Desktop/releases) 下载。使用桌面便携 ZIP 时，需要先安装 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。把该 ZIP 解压到自己可写的目录，在该目录运行 `LuoDian.App.exe`。按本机开发一节把下载工具放到程序旁边的 `tools` 文件夹。

把 Edge 扩展 ZIP 解压到单独目录。用桌面 ZIP 中的脚本注册本机桥接，并用 Edge 加载该目录：

```powershell
.\register-edge.ps1 -ExtensionDirectory 'C:\Path\To\SavePop-Edge'
```

桌面端默认在启动时和之后每小时检查本仓库的最新稳定版。也可在「设置」中手动检查或关闭自动检查。检测到更高版本且提供可校验的 Windows 更新包时，搜索框右侧会出现「升级并重启」。下载队列空闲后即可点击。替换程序前会校验 SHA-256，升级后的窗口启动失败时会尝试恢复原程序。Edge 扩展通过单独的 ZIP 更新。

从原仓库 `JavaYIC/SavePop` 安装的 1.0 仍会检查原仓库。切换更新来源时，需先安装一次本仓库的版本，或通过原仓库发布的迁移版切换。相同版本号不会触发升级。

维护时运行 `./scripts/package-release.ps1` 生成这两个 ZIP。`VERSION` 与扩展版号同步，按 `1.0`、`1.0.1`、`1.0.2` 递增，发布标签为 `v<版本>`。只推送源码不会触发应用内更新。

维护安装版时，用 [NSIS](https://nsis.sourceforge.io/Download) 的 `makensis.exe` 运行 `./scripts/build-installer.ps1 -CompilerPath <路径>`。离线安装版要求 .NET 10 桌面运行时至少为 10.0.16，并使用 Node.js 24.24.0 的 Windows x64 独立可执行文件。准确的工具版本和下载来源见 [第三方组件说明](installer/notices/THIRD-PARTY.md)。可以用 `-RuntimeDirectory`、`-ToolsDirectory`、`-NodeExecutable` 和 `-FfmpegReleaseDirectory` 指定已有文件。构建脚本会校验工具的 SHA-256，并把第三方许可放入安装目录的 `licenses`。
