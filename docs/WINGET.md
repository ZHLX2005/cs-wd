# winget 分发（现状 + SOP）

把 cs-wd 提交到 [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs)，用户即可 `winget install ZHLX2005.cs-wd`。

## 清单设计

| 项 | 值 |
| --- | --- |
| PackageIdentifier | `ZHLX2005.cs-wd` |
| 版本 | 跟随 GitHub release tag（如 `v0.4.0` → `0.4.0`） |
| 清单 schema | `1.28.0`（winget-pkgs PR 模板当前要求的版本） |
| 安装方式 | `InstallerType: zip` + `NestedInstallerType: portable`，`RelativeFilePath: CsWd.App.exe`，命令 `cs-wd` |
| 依赖 | `Microsoft.DotNet.DesktopRuntime.8`（WPF 为 framework-dependent，需 .NET 8 桌面运行时） |
| 升级 | `UpgradeBehavior: uninstallPrevious` |
| License | 暂填 `Proprietary`（仓库尚无 LICENSE 文件，见「阻塞项」） |

仓库里保存的是给 winget-pkgs 的原始多文件清单（提交时原样拷进 `manifests/z/ZHLX2005/cs-wd/<version>/`）：

```
winget/ZHLX2005/cs-wd/0.4.0/
  ZHLX2005.cs-wd.yaml               # version
  ZHLX2005.cs-wd.installer.yaml     # installer
  ZHLX2005.cs-wd.locale.en-US.yaml  # defaultLocale
```

## 当前状态（2026-12-24）

- 已发布 release `v0.4.0`，资产 `cs-wd-0.4.0-win-x64.zip`（4,130,509 字节），
  `sha256 = e71372c772773f838becf07681456cf085bdb77eaeac33803d868d4c9aebc118`。
  zip 根目录含 `CsWd.App.exe`、`cs-wd-daemon.exe`、`CsWd.App.dll`、`CsWd.App.deps.json`、
  `CsWd.App.runtimeconfig.json`、`System.Management.dll`、`Wpf.Ui*.dll`。
- `winget/ZHLX2005/cs-wd/0.4.0/` 清单已用 `tools/winget.ps1` 生成，本机
  `winget validate --manifest` 通过（仅提示依赖项未在本地校验，属正常）。
- **尚未向 winget-pkgs 提交 PR**，原因见下方阻塞项。

## 阻塞项（提交 PR 前必须解决）

1. **v0.4.0 的 zip 不认同目录 daemon**：`CsWd.App.exe` 启动时只查找
   `%LOCALAPPDATA%\cs-wd\cs-wd-daemon.exe` 和仓库开发路径（`DaemonClient.EnsureDaemon`），
   而 winget 会把 zip 解压到 `%LOCALAPPDATA%\Microsoft\WinGet\Packages\ZHLX2005.cs-wd_...\`
   并只建 `Links\cs-wd.exe` 软链；装完会显示「daemon 未启动」。
   本仓库已修（查找顺序加入「App 同目录」和「解析符号链接后的真实 exe 目录」），
   但**已发布的 v0.4.0 资产不包含该修复**，所以清单要等**包含修复的下一版 release** 之后再提交。
2. **没有 LICENSE 文件**：winget 清单 `License` 字段必填，目前写 `Proprietary`。
   如果打算开源/换许可证，先在仓库根加 `LICENSE`，再在清单里补 `License` / `LicenseUrl`。
3. **winget-pkgs 首次贡献要签 CLA**：PR 打开后微软 CLA 机器人会要求用 GitHub 账号
   `ZHLX2005` 登录并同意一次（浏览器点一下，几十秒）。
4. 本机没有管理员权限，`winget settings --enable LocalManifestFiles` 无法启用，
   因此 `winget install --manifest` 的实装测试没在本机跑；交付前在管理员 PowerShell 里跑一次：

   ```powershell
   winget settings --enable LocalManifestFiles   # 只需一次（管理员）
   winget validate --manifest winget\ZHLX2005\cs-wd\0.4.0
   winget install  --manifest winget\ZHLX2005\cs-wd\0.4.0
   winget uninstall ZHLX2005.cs-wd
   ```

## 发新版后生成清单

```powershell
powershell -ExecutionPolicy Bypass -File tools\winget.ps1 -Version 0.4.1
```

脚本会：查 GitHub release 拿资产 URL / 发布日期 → 下载 zip 算 SHA256 → 写三个 YAML 到
`winget\ZHLX2005\cs-wd\<版本>\` → 调用 `winget validate`。
可选参数：`-Sha256`（不下载，直接给哈希）、`-ReleaseDate yyyy-MM-dd`、`-OutDir`、`-SkipValidate`。

## 提交 PR 的 SOP（浏览器操作，本机 GitHub 已登录 ZHLX2005）

> 环境事实（2026-12-24 用 ego-browser 查过）：`ZHLX2005/winget-pkgs` fork 还不存在；
> winget-pkgs 里没有 `cs-wd` / `ZHLX2005` 的现存清单或 PR；`winget search cs-wd` 无结果。
> `winget validate` 在 v1.30.320 上通过。

1. **发版**（需包含上面第 1 条修复）：打 `vX.Y.Z` tag → GitHub Actions Release 产出
   `cs-wd-X.Y.Z-win-x64.zip`。本轮仓库约定「不发版」，此步由人拍板。
2. **生成并校验清单**：跑 `tools\winget.ps1 -Version X.Y.Z`，看到「清单验证成功」。
3. **Fork**：浏览器打开 <https://github.com/microsoft/winget-pkgs> → `Fork`（owner 选 ZHLX2005）。
4. **建分支**：在 fork 里新建分支，建议 `ZHLX2005.cs-wd-X.Y.Z`（fork 默认分支是 `master`，
   直接往 `master` 提交也行，但一包一分支更干净）。
5. **加文件**：在 fork 里让文件落在 `manifests/z/ZHLX2005/cs-wd/<version>/`：
   - 方式 A：`Add file` → `Create new file`，文件名框直接填带路径的全名，三次分别创建
     `ZHLX2005.cs-wd.yaml`、`ZHLX2005.cs-wd.installer.yaml`、`ZHLX2005.cs-wd.locale.en-US.yaml`，
     内容粘贴自本仓库 `winget/ZHLX2005/cs-wd/<version>/`；
   - 方式 B：`Add file` → `Upload files`，把三个文件拖进去（路径需在上面选对目录，或上传后再改路径）。
6. **开 PR**：base 选 `microsoft/winget-pkgs:master`，head 选 `ZHLX2005/winget-pkgs:<分支>`。
   标题格式：
   - 新包：`New package: ZHLX2005.cs-wd version X.Y.Z`
   - 更新：`Update: ZHLX2005.cs-wd to X.Y.Z`
   正文照 `.github/PULL_REQUEST_TEMPLATE.md` 勾选（CLA、本地 validate、本地 install、1.28 schema）。
7. **跟进机器人**：
   - 首次 PR 先签 CLA（按机器人提示，用 ZHLX2005 登录同意）。
   - 关注标签：`Azure-Pipeline-Passed` → `Validation-Completed` → 合并；
     `Needs-Author-Feedback` 时按错误标签处理，常见：
     - `Error-Hash-Mismatch` → 更新 `InstallerSha256`
     - `Validation-Installation-Error` / `Validation-Unattended-Failed` → 装不上/不静默，换打包方式
     - `URL-Validation-Error` → 资产 URL 404/403
   - 一个 PR 只允许一个版本的一个清单，不要夹带仓库其它改动。
8. **合并后验证**：等源同步（数小时），`winget search cs-wd` 能看到，`winget install ZHLX2005.cs-wd` 可装。
   卸载：`winget uninstall ZHLX2005.cs-wd`。

## 安装形态与冲突提醒

- winget 安装后会多出两个东西：
  - 包目录 `%LOCALAPPDATA%\Microsoft\WinGet\Packages\ZHLX2005.cs-wd_*\`（zip 解压后的全部文件）
  - `%LOCALAPPDATA%\Microsoft\WinGet\Links\cs-wd.exe`（指向包目录 `CsWd.App.exe` 的符号链接，位于用户 PATH）
- 程序自身数据/日志仍在 `%LOCALAPPDATA%\cs-wd\`（`logs\`、设置等），与安装方式无关。
- `tools\publish.ps1` / `tools\dev.ps1` 的本机布局是 `%LOCALAPPDATA%\cs-wd\cs-wd.exe`（shim）
  且 `%LOCALAPPDATA%\cs-wd` 在用户 PATH；两套入口同名，**二选一**，避免 `cs-wd` 命中不确定。
- portable 方式不会创建开始菜单快捷方式；用 `Win+R` → `cs-wd` 或 `winget` 的 Links 入口启动。

## 证据 / 参考

- manifest 规范：<https://learn.microsoft.com/en-us/windows/package-manager/package/manifest>
- 提交流程：<https://learn.microsoft.com/en-us/windows/package-manager/package/repository>
- winget-pkgs 文档：<https://github.com/microsoft/winget-pkgs/tree/master/doc>
- installer schema（zip / NestedInstallerType / ArchiveBinariesDependOnPath）：
  <https://github.com/microsoft/winget-pkgs/blob/master/doc/manifest/schema/1.28.0/installer.md>
- 同类实例（zip + nested portable + 多文件）：`Helix.Helix` 清单
  `manifests/h/Helix/Helix/25.07/Helix.Helix.installer.yaml`
