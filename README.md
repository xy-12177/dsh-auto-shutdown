# dsh-auto-shutdown

A [DeepSeek Harness](https://www.npmjs.com/package/@deepseek-ai/dsh) plugin that shuts the dsh instance down
once the web UI stays disconnected past a short grace period, with an animated goodbye mascot on Windows.

面向 Windows 的 DeepSeek Harness 插件：浏览器页面全部断开并持续超过宽限期（默认 5 秒）后，让 dsh 实例优雅退出。
宽限期结束后，小鲸鱼在浪花后睁眼挥手，“再见”气泡随抬手展开。确认 DSH 进程结束后，角色轻轻沉入水面，整个浮层在约 1 秒内收起。无需点击确认。

![浅色与深色主题的告别动画](goodbye-preview.gif)

预览将两种主题并排展示。实际只显示跟随系统主题的一只小鲸鱼，周围透明。挥手时长取决于 DSH 的实际退出时间。

检测逻辑跑在 dsh 服务进程内，窗口由独立的 PowerShell 进程显示，并由一个临时 Node 托管进程陪伴运行，因此能在 dsh 结束后继续显示退出结果。两者均隐藏控制台，窗口结束后自动退出。窗口代码和素材均包含在本插件中，无需安装 `dsh-windows-launcher`。

## 环境要求

- Windows 10 / 11，Windows PowerShell 5.1（系统自带）
- Node.js，并已全局安装 dsh：`npm i -g @deepseek-ai/dsh`

## 兼容性

`package.json` 的 `engines.dsh` 声明为 `>=0.2.1-rc.1 <0.4.0-0`。以下是已验证的版本。

| dsh 运行时 | 结果 |
| --- | --- |
| `0.2.1-rc.2` | 既有插件启动已验证；退出窗口改动通过模拟宿主和一次性测试进程验证，不关闭用户正在运行的实例 |
| `0.3.0-rc.2` | 在独立 Web 实例上验证插件加载、两个客户端、宽限期内重连、告别窗口交接和自动退出 |

DSH 会跳过不满足 `engines.dsh` 的插件。使用 DSH 0.3 时请安装含 0.2.3 修复的插件版本，旧版 0.2.2 的兼容范围只覆盖 DSH 0.2。

## 安装

进入插件源码目录，核对 `package.json` 中的版本与当前 DSH 兼容后，执行以下命令。

```powershell
dsh plugin --profile web add .
```

`dsh plugin --profile web add .` 以**链接**方式注册插件。请保留这个目录，移动后需要重新注册。

如果正在运行的 DSH 没有自动加载插件，下一次重启服务后会生效。

也可以从 [GitHub Releases](https://github.com/xy-12177/dsh-auto-shutdown/releases) 选择与当前 DSH 兼容的 ZIP 安装包，解压后进入 `dsh-auto-shutdown` 文件夹，执行 `dsh plugin --profile web add .`。安装目录同样需要保留。

若插件列表显示已链接，但关闭页面没有反应，请检查 Web 配置目录的 `package.json`。其中 `dependencies` 和 `dsh.profile.bundles` 都应包含 `dsh-auto-shutdown`。缺项时从插件目录重新执行安装命令。服务日志出现 `auto-shutdown: active` 表示看门狗已加载，默认需要加载后至少有一个页面连接过才会触发退出。

版本变化见 [CHANGELOG.md](CHANGELOG.md)。

## 卸载

```powershell
dsh plugin --profile web remove dsh-auto-shutdown
```

## 自动关闭插件

每个浏览器页面都会通过 `/api/remote.mux` 保持一条 `$events` 流。
插件加载时立即检查当前连接，随后定时检查。DSH 0.3 使用网关的 `hasLiveClient()` 检测在线所有者，并在有 `remoteEventClients` 时一并检查只读访客。旧版网关直接检查事件流集合。没有连接且持续 `disconnectGraceMs` 后，插件准备退出窗口，交接完成再调用 `ctx.appExit(0)`。
同时它会挂一个 `unref()` 的 8 秒 `process.exit(0)` 兜底，因为 dispose 成功后进程并不保证会退出。

窗口显示前的准备最多等待 5 秒，交接确认最多再等待 1 秒；正常耗时取决于 PowerShell 和窗口编译速度。失败时继续关闭 dsh，不因窗口失败阻塞退出。准备期间页面重连会取消退出；提交交接后继续完成退出。

窗口使用保留的进程句柄观察 dsh 是否结束，确认结束后继续挥手约 1 秒再收起。气泡文案始终为“再见”。窗口接管后最多存活 30 秒，超时自行收起，也不额外杀进程。非 Windows 环境保持原有无窗口退出行为。

在 profile 的 `cordis.patch.yml` 里可以覆盖以下配置：

| key | 默认 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 总开关 |
| `pollMs` | `1000` | 采样间隔 |
| `disconnectGraceMs` | `5000` | 断开多久才开始退出；能盖住刷新标签页、短暂睡眠。`0` = 检测到断开即开始 |
| `requireEverConnected` | `true` | 至少连上过一次 UI 才开始计时（`--no-open` 这类启动不会被误杀） |
| `showExitWindow` | `true` | Windows 挥手告别动画；设为 `false` 恢复原有无窗口退出行为 |

```yaml
- id: auto-shutdown
  config:
    disconnectGraceMs: 30000
```

已知边界：

- 机器休眠、网络硬断时，要靠 mux 心跳（2 秒 ping，丢 2 次 pong）才能发现，会晚几秒。
- 计数单位是 `$events` 流，不是页面。事件源被注销或出错时，网关会一次清空所有流，这时页面还开着也会被判定为 0。
- 多个标签页时，任意一个还活着就不会退出。
- 实际检测受 `pollMs` 采样影响；窗口仅用于自动关闭路径，手动结束进程不会触发窗口。

## 预览与测试

仅预览窗口（不会启动 dsh、浏览器或创建工作目录/运行状态）：

```powershell
npm run preview
# 或使用 Windows PowerShell 5.1 的完整路径，不依赖 PATH：
& "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File .\lib\windows\exit-window.ps1 -Preview
```

```powershell
npm test
npm run test:windows
npm run test:visuals
# 可选，使用本机 npm 安装的 DSH 启动独立 Web 实例，测试会自动清理临时配置。
node tests/verify-dsh.mjs "$env:APPDATA\npm\node_modules\@deepseek-ai\dsh"
```

JS 测试模拟宿主、时钟和窗口交接。Windows 集成测试只使用一次性测试进程，不结束当前 DSH。视觉测试覆盖浅色和深色主题及 100%、125%、150%、200% 缩放，不修改系统主题或 DPI。截图位于 `tests/windows/artifacts/`。

## 视频动画素材

当前素材来自 `生成Q版蓝发小女仆绿幕循环动画.mp4`。该文件实际带深蓝背景和前景键盘，处理时采用人物分割，并保留不被键盘遮挡的半身构图。动画按源视频 24fps 播放真实帧，54 帧往返循环约 2.25 秒。

运行时仅加载 `lib/windows/video-goodbye/` 中的透明图集和元数据，无音频播放，也无需 Python、分割模型或视频解码器。素材来源、处理方法和开发期重建命令见 [mascot-source.md](lib/windows/mascot-source.md)。

## 说明

非 DeepSeek 官方项目。

## License

MIT
