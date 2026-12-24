<p align="center">
  <img src="assets/cs-wd-256.png" width="96" alt="cs-wd logo">
</p>

# cs-wd

轻量的 Windows 键盘驱动启动器 —— PowerToys Run 的交互体验，极度克制的内存占用。

## 定位

- **键盘驱动**：全局快捷键（默认 `Alt+Space`）唤起搜索框，全程不碰鼠标。替代前代 `nx-drawer`（鼠标驱动，不程序员）。
- **UI/UX 对齐 PowerToys Run**：顶部搜索框 + 结果列表，深色，无边框置顶，失焦即隐藏。
- **轻量**：WPF 只做一层薄壳；重活全部交给 Rust daemon。不装 .NET 插件宿主，不做插件系统。

## 功能（MVP）

| 功能 | 说明 |
| --- | --- |
| 搜索历史目录 | daemon 记录每次执行命令时的工作目录，子串过滤 + 按使用频次排序 |
| 执行命令 → 后台 | 输入 `! <命令>` 回车，daemon spawn 子进程（无窗口），stdout/stderr 落盘日志 |
| 日志留存 | `%LOCALAPPDATA%\cs-wd\logs\<jobId>.log`，按 jobId 可查询；搜索结果里点运行中任务可看前 5 行 + 后 5 行日志预览 |
| 命令执行模式 | 设置 →「搜索」可选「原型模式」（每次新起一个）或「单例模式」（同一命令先结束旧实例再启动） |
| 任务管理 | `jobs` / `kill <id>`（参考 openai/codex 的 codex-rs exec 模块）；每个任务一个 Windows Job Object，结束即整组 `TerminateJobObject` |
| 后台任务内存监控 | daemon 每秒汇总任务**整棵进程树**（Job Object 内全部进程）的 WorkingSet，记录当前 / 峰 / 谷值与进程数；后台任务窗口和搜索框的运行中任务都能看到 |
| 退出清理 | 托盘右键「退出」时通知 daemon 结束全部后台任务后退出；daemon 崩溃 / 被强杀时由 Job Object（`KILL_ON_JOB_CLOSE`）兜底杀光成员，不再残留孤儿进程 |
| 浏览器链接搜索 | 读 br-tb 的本地数据湖（分组收藏 / 时间线快照 / 会话录制），模糊匹配后回车用默认浏览器打开。链路契约见 `docs/QUICKGET.md` |
| 打开方式可配 | 目录结果可选 资源管理器 / VSCode / PowerShell / Windows Terminal / 命令提示符 / 自定义命令模板（`{path}` 占位）；**回车 / 双击** 与 **Ctrl+回车 / Ctrl+点击** 分别配置，Shift 不再占用 |
| 挂机黑屏 | 托盘右键 →「挂机黑屏」：全屏纯黑 + 内屏亮度压到最低；**任意键 / 鼠标点击**退出并恢复亮度，鼠标移动（含滚轮）不退出，防床边误碰 |
| 静默启动 | 设置 →「常规」勾选后，启动只驻托盘不弹搜索框；开机自启 + 静默 = 开机零打扰 |
| 后台任务热键 | 默认 `Ctrl+Shift+J` 一键打开后台任务窗口，设置 →「热键」可改（用于查看后台 server） |
| 命令 / 链接历史 | 执行过的命令与打开过的链接自动记录；空输入也显示历史命令，输入 `!` 列出全部历史命令与运行中任务，回车重执行；设置 →「搜索」可清空 |
| 设置分页 | 设置窗口按「常规 / 热键 / 搜索 / 数据」分组，底部固定保存栏 |

## 架构

```
┌──────────────────┐  named pipe (JSON Lines)  ┌──────────────────────┐
│  CsWd.App (WPF)  │ ────────────────────────► │  cs-wd-daemon (Rust) │
│  热键 / 搜索框UI  │ \\.\pipe\cs-wd-daemon     │  exec / history /    │
│  内存占用 ~60MB  │                           │  job 日志 / kill     │
└──────────────────┘                           └──────────────────────┘
```

- 前端：`src/CsWd.App`（.NET 8 WPF）
- 后端：`src/cs-wd-daemon`（Rust + tokio）
- 协议：`docs/DESIGN.md`

## 构建与发布

```bash
# WPF 前端（net8.0-windows）
dotnet publish src/CsWd.App/CsWd.App.csproj -c Release
# Rust daemon
cargo build --release --manifest-path src/cs-wd-daemon/Cargo.toml
```

本机的发布流程由一个**未入库的本地脚本**驱动（含机器特定路径，故不随仓库提交），步骤：

1. 停掉正在运行的 `CsWd.App` / `cs-wd-daemon`（旧实例会锁住 `bin\` 输出，且占用单实例互斥体）
2. `cargo build --release`（默认 gnu toolchain + mingw；可用 `-RustToolchain` / `-MingwBin` 覆盖）
3. `dotnet publish` WPF → `%LOCALAPPDATA%\cs-wd\releases\<yyyyMMdd-HHmmss>_v<版本>\`
4. 发布 `cs-wd-daemon.exe` 与 shim，并把 shim 复制到开始菜单
5. 写 `latest.txt` 指针、App Paths 注册表；已开启的开机自启改指 shim
6. 按 `-Keep`（默认 3）清理旧 release，然后通过 shim 重启

常用参数：`-NoRestart`（发布后不重启）、`-Keep 5`（多留几个旧版本）。

**开发时想让全局 `cs-wd` 始终跑最新构建**（Win+R / Win+S / 命令行 `cs-wd` 一致）：

```powershell
powershell -ExecutionPolicy Bypass -File tools\dev.ps1            # 构建并 link 到全局入口（默认 Debug，最快）
powershell -ExecutionPolicy Bypass -File tools\dev.ps1 -NoDaemon  # 只改 WPF 时跳过 Rust daemon
powershell -ExecutionPolicy Bypass -File tools\dev.ps1 -Mode publish -Configuration Release  # 切回正式 release
```

`tools\dev.ps1` 会写 `%LOCALAPPDATA%\cs-wd\dev.txt` 指向仓库构建产物；shim 解析顺序为
`dev.txt` → `latest.txt` → `releases\`，并把 shim 同步到固定入口、注册 App Paths / 用户 PATH / 开机自启。
常驻实例不会自动重启（单实例互斥体 + 全局热键冲突）：改完代码后托盘右键「退出」，再 `Win+R` → `cs-wd` 即加载新构建。

**每次改完都必须跑 ``publish.ps1``。** 只 ``dotnet build`` 不会更新开始菜单实际拉起的位置，下次启动仍是旧版本。

## winget 分发

清单（`ZHLX2005.cs-wd`，zip + portable nested + `PortableCommandAlias: cs-wd`，依赖 .NET 8 桌面运行时）在 `winget/ZHLX2005/cs-wd/0.4.2/`，
由 `tools\winget.ps1 -Version <版本>` 从 GitHub release 资产生成并 `winget validate`。
release 产物为单文件发布（`PublishSingleFile=true`，zip 内 `CsWd.App.exe` + `cs-wd-daemon.exe`），以兼容 winget 的 Links 符号链接启动。
已提交 PR：<https://github.com/microsoft/winget-pkgs/pull/516243>（待 owner 签 CLA）；实测记录、坑与后续 SOP 见 [`docs/WINGET.md`](docs/WINGET.md)。

## 启动 / Windows 搜索

固定安装布局（不随版本变化）：

| 路径 | 作用 |
| --- | --- |
| `%LOCALAPPDATA%\cs-wd\cs-wd.exe` | 稳定 shim，快捷方式 / `Win+R` / PATH 应指向它 |
| `%LOCALAPPDATA%\cs-wd\dev.txt` | 可选开发指针（由 `tools\dev.ps1` 写入），存在时优先于 `latest.txt` |
| `%LOCALAPPDATA%\cs-wd\latest.txt` | 指向最新 release 的 exe（相对 dataDir 或绝对路径） |
| `%LOCALAPPDATA%\cs-wd\releases\<时间戳>_v<版本>\` | 各版本 publish 产物 |
| `%LOCALAPPDATA%\cs-wd\cs-wd-daemon.exe` | Rust daemon |
| `%APPDATA%\Microsoft\Windows\Start Menu\Programs\cs-wd.exe` | shim 副本，供开始菜单 / Win+S 命中 |

shim（源码 `tools/shim/`，WinExe，约 150 KB）不随版本变化，解析顺序：

0. `dev.txt` 里写的开发构建路径（由 `tools\dev.ps1` 写入，不存在则跳过）
1. `latest.txt` 里写的路径（不存在或损坏则跳过）
2. `releases\` 下目录名（时间戳）最新的、含 `CsWd.App.exe` 的版本

所以开始菜单入口永远不用迁移；换新版本只需重新发布。`HKCU\...\App Paths\cs-wd.exe` 的默认值也指向 shim，`Win+R` → `cs-wd` 同样走最新版本。

**迁移已有快捷方式**：把目标（含“起始位置”）改成 `%LOCALAPPDATA%\cs-wd\cs-wd.exe`。旧版指向仓库 `src\CsWd.App\bin\Release\net8.0-windows\CsWd.App.exe` 的快捷方式不会被脚本自动修改，需手工改一次；任务栏 / 开始菜单固定项要先取消固定再重新固定。

Windows 搜索索引新文件有延迟；刚部署完先用 `Win+R` → `cs-wd` 验证，或等几分钟 / 注销重登。

## 参考

- [microsoft/PowerToys](https://github.com/microsoft/PowerToys) —— 搜索框 UI/UX 原型
- [openai/codex](https://github.com/openai/codex) —— Rust 侧进程/后台任务管理
- 兄弟仓库：`nx-drawer`（被替代的前代）
