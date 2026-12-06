# SavePop

SavePop 是用 C#、.NET 10 和 WPF 编写的独立 Windows 视频下载器。桌面端、Edge 扩展和本机桥接按公开协议从零实现。黄色「下载 / NOW」动画沿用用户提供的样式，并保留其 MIT 署名。

## 使用

1. 在 Edge 打开 `edge://extensions`，开启「开发人员模式」。
2. 点「加载解压缩的扩展」，选择本项目的 `extension` 目录。
3. 打开一个可访问的视频详情页。YouTube 和 B 站详情页的播放器右上角直接显示「下载」，其他网站将鼠标移到视频上查看。桥接程序会按需启动 SavePop，文件最终保存到 Windows「下载」目录的 `LuoDian` 文件夹。

SavePop 从当前地址可解析的格式中优先选择最高分辨率的 MP4。在分辨率相同的情况下按帧率和码率排序。画面和兼容音频分开时，用 FFmpeg 合并。第一版支持 YouTube 和 B 站详情页链接，以及可解析的网页媒体地址。站点登录状态暂未接入。

完整 MP4 直链由 C# 直接下载。服务器支持可靠的字节范围请求时，最多并行下载 8 个分段。B 站视频详情页通过 yt-dlp 选出原始音视频流，由 C# 并行下载，最后用 FFmpeg 无损封装成 MP4。无法走分轨下载时自动使用原流程。

YouTube 的 HLS 视频保持原有画质排序，最多并行下载 8 个片段。片段重试后仍缺失时，任务会报错，避免将缺段的 MP4 标为完成。

## 本机开发

- 解决方案为 `LuoDian.slnx`。桌面端、下载队列、消息桥接分别位于 `src` 下。
- 安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，或将 SDK 解压到 `.local/dotnet`。
- 在 PowerShell 运行 `./scripts/build.ps1`，把 [yt-dlp](https://github.com/yt-dlp/yt-dlp/releases) 的 `yt-dlp.exe` 和 [FFmpeg](https://ffmpeg.org/download.html#build-windows) 的 `ffmpeg.exe`、`ffprobe.exe` 放在 `.local/app/tools`。也可以通过 PATH 提供这些工具。
- 运行 `./scripts/register-edge.ps1`，在当前 Windows 账号下注册本机桥接。桌面程序为 `.local/app/LuoDian.App.exe`。

测试时可用 `LUODIAN_DATA_DIR`、`LUODIAN_DOWNLOADS_DIR`、`LUODIAN_TOOLS_DIR` 指定独立目录。已有 SavePop 窗口时先关闭，再启动测试实例。

## 发行版与更新

已发布的版本在 [GitHub Releases](https://github.com/JavaYIC/SavePop/releases)。安装 Windows x64 版需要 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。把桌面 ZIP 解压到自己可写的目录，在该目录运行 `LuoDian.App.exe`。按本机开发一节把下载工具放到程序旁边的 `tools` 文件夹。

把 Edge 扩展 ZIP 解压到单独目录。用桌面 ZIP 中的脚本注册本机桥接，并用 Edge 加载该目录：

```powershell
.\register-edge.ps1 -ExtensionDirectory 'C:\Path\To\SavePop-Edge'
```

SavePop 1.0 起会检查最新的稳定发行版。检测到更高版本且提供可校验的 Windows 更新包时，下载列表上方会出现「升级并重启」。SavePop 在当前下载结束后才能重启，替换程序前会校验 SHA-256，升级后的窗口启动失败时会恢复原程序。Edge 扩展通过单独的 ZIP 更新。

维护时运行 `./scripts/package-release.ps1` 生成这两个 ZIP。版本记录在 `VERSION`，发布标签为 `v<版本>`。只有显式发布的稳定版本会提供给应用内更新。
