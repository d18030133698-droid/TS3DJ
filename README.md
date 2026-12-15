# 小调点歌台 · TS3DJ

运行在 Windows x64 的 TeamSpeak 3 点歌机器人。独立身份加入语音频道，用 FFmpeg 解码，libopus 编码并通过 TSLib 发送语音。无需 GPT、API 密钥、虚拟声卡或第二个 TS3 桌面客户端。

## 运行交接

1. 在 Releases 中下载 Windows x64 便携包。完整解压，双击“离线自检.cmd”。自检约 10 秒，不连接 TS3。
2. 双击“启动机器人.cmd”，输入服务器、语音端口和频道路径。密码只在本机输入。确认机器人已在目标频道，再发送 `/help` 和 `/p 试音`。
3. 如需管理权限，在机器人所在频道按窗口提示发送一次绑定码。默认全员都能点歌、切歌、暂停和切换循环模式。只有管理员能停止并清空队列、调音量、刷新曲库。
4. 迁移现有实例时先停旧实例。保留身份需通过受控方式单独迁移 identity.key 和 settings.json。若不需要继承身份，首次运行即可生成新身份。原管理员 UID 存在 settings.json 中，更换管理员可运行“重新设置.cmd”再绑定。

**不要提交或公开身份私钥、配置、个人曲库、密码和日志。** 仓库仅附试音。访问私有仓库不会自动获得服务器权限。

## 频道命令

| 示例 | 作用 |
| --- | --- |
| `/help` | 分两条显示命令 |
| `/p 晴天`、`/p 周杰伦 晴天` | 本地优先，未命中时按平台可用性联网搜索 |
| `/list 周杰伦` | 优先同名本地歌单，否则生成在线合集 |
| `/wy 3778678`、`/wy 周杰伦` | 指定网易云歌单 ID 或名称 |
| `/sc 晴天` | 指定 SoundCloud |
| `/q`、`/next`、`/pause`、`/resume` | 查看队列和控制播放 |
| `/loop one`、`/loop all`、`/loop off`、`/shuffle` | 循环模式和随机顺序 |

详见[使用说明](使用说明.txt)。在线请求会向平台发送搜索词，播放受地区、版权及接口变更影响。只播放有权分享的内容。将 Online 设为 off 并重启即可关闭在线搜索。

## 从源码构建

使用 Windows x64、PowerShell 7 和 .NET 8 SDK，在仓库根目录执行以下命令。

```powershell
./build.ps1
dotnet bin/Release/net8.0/DJ7.dll
```

脚本从上游 GitHub Releases 下载固定版本的依赖，校验 SHA-256，构建 Release 并运行离线自检。手动重跑自检用 `dotnet bin/Release/net8.0/DJ7.dll --test`。源代码版本从当前工作目录读取配置及 Music，保持在仓库根目录运行。

## 维护入口

- Bot.cs 负责 TS3 连接、频道指令、权限、队列、预加载、内存缓存和音频发送。帮助文字在 HelpPages，修改命令后同步更新帮助和自检。
- Online.cs 负责在线搜索、歌单、音频接收及流式解码输入。首帧测速使用 `dotnet bin/Release/net8.0/DJ7.dll --timing yt`，也可把 yt 换为 cloud 或 sc。测速会联网但不加入频道。
- build.ps1 固定 [TS3AudioBot 0.12.0](https://github.com/Splamy/TS3AudioBot/releases/tag/0.12.0) 中的 TSLib、libopus 和相关组件，以及 [FFmpeg](https://github.com/GyanD/codexffmpeg/releases/tag/8.0.1)、[yt-dlp](https://github.com/yt-dlp/yt-dlp/releases)。更新版本时重新核对校验值。第三方组件遵循各自许可。
- 当前版本基于较旧的 TSLib。交接后优先核实目标服务器的最小客户端版本、同 IP 限制、发言权、频道消息权限，以及在线音源是否仍然有效。
- 发布时在空目录打包。便携版包含 Windows x64 的 .NET 8 运行环境和启动脚本，源码构建默认依赖本机 .NET 8。不要直接压缩已经运行过的实例。
