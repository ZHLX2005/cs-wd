# winget 分发（现状 + SOP）

把 cs-wd 提交到 [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs)，用户即可 `winget install ZHLX2005.cs-wd`。

## 清单设计

| 项 | 值 |
| --- | --- |
| PackageIdentifier | `ZHLX2005.cs-wd` |
| 版本 | 跟随 GitHub release tag（如 `v0.4.2` → `0.4.2`） |
| 清单 schema | `1.28.0`（winget-pkgs PR 模板当前要求的版本） |
| 安装方式 | `InstallerType: zip` + `NestedInstallerType: portable`，`RelativeFilePath: CsWd.App.exe`，`PortableCommandAlias: cs-wd`，依赖 `Microsoft.DotNet.DesktopRuntime.8` |
| 升级 | `UpgradeBehavior: uninstallPrevious` |
| License | 暂填 `Proprietary`（仓库尚无 LICENSE 文件，是否换许可证由 owner 决定） |
| release 产物 | **必须单文件发布**：发布工作流用 `dotnet publish ... --self-contained false -p:PublishSingleFile=true`，zip 内是 `CsWd.App.exe`（约 7.5 MB，单文件）+ `cs-wd-daemon.exe` + pdb |

仓库里保存的是给 winget-pkgs 的原始多文件清单（提交时原样拷进 `manifests/z/ZHLX2005/cs-wd/<version>/`）：

```
winget/ZHLX2005/cs-wd/0.4.2/
  ZHLX2005.cs-wd.yaml               # version
  ZHLX2005.cs-wd.installer.yaml     # installer
  ZHLX2005.cs-wd.locale.en-US.yaml  # defaultLocale
```

## 关键坑（2026-12-24 实测确认）

1. **winget portable 用符号链接启动，多文件 .NET 应用会起不来**
   winget 把 zip 解到 `%LOCALAPPDATA%\Microsoft\WinGet\Packages\<id>__*`，再建
   `%LOCALAPPDATA%\Microsoft\WinGet\Links\<alias>.exe` 符号链接指向包内 exe。
   多文件 apphost（发布的 `CsWd.App.exe` + 同目录 `CsWd.App.dll`）从符号链接启动时，
   .NET host 会按链接所在目录找 dll，直接报：
   `The application to execute does not exist: ...\Links\CsWd.App.dll`。
   → release 产物必须 `PublishSingleFile=true`。框架依赖（`--self-contained false`）仍可单文件，
   运行时依赖 `Microsoft.DotNet.DesktopRuntime.8`。

2. **命令别名必须写在 `NestedInstallerFiles.PortableCommandAlias`**
   只在根级写 `Commands: [cs-wd]` 时，winget 1.30 实际创建的链接是 `CsWd.App.exe`
   （按 exe 文件名），而不是 `cs-wd.exe`。改成：
   ```yaml
   NestedInstallerFiles:
   - RelativeFilePath: CsWd.App.exe
     PortableCommandAlias: cs-wd
   ```
   后安装日志才显示 `添加了命令行别名： "cs-wd"`，`Links\cs-wd.exe` 才出现。

3. **daemon 查找必须包含「App 同目录」与「符号链接解析后的真实 exe 目录」**
   旧版只找 `%LOCALAPPDATA%\cs-wd\cs-wd-daemon.exe` 和仓库开发路径；
   winget 安装后 daemon 只在包目录里，干净机器上会显示「daemon 未启动」。
   修复见 commit `b2ccca4`（`DaemonClient.EnsureDaemon`）。

4. **本地 `--manifest` 测试安装的卸载方式不同**
   `winget install --manifest ...` 装出来的条目在 `winget list` 里显示为
   `ARP\User\X64\ZHLX2005.cs-wd__DefaultSource`；`winget uninstall ZHLX2005.cs-wd`
   会报「找不到匹配的已安装程序包」，要用：
   ```powershell
   winget uninstall --id 'ARP\User\X64\ZHLX2005.cs-wd__DefaultSource'
   ```
   从 winget 源正常安装的包仍应按 `ZHLX2005.cs-wd` 卸载。

## 当前状态（2026-12-24）

| release | 产物形态 | 结果 |
| --- | --- | --- |
| `v0.4.0` | 多文件 zip（4,130,509 B，sha256 `e71372c7…9aebc118`） | 不含 daemon 同目录查找修复；多文件 apphost 通过 Links 符号链接启动也失败。**不可用于 winget** |
| `v0.4.1` | 多文件 zip（4,141,764 B，sha256 `7f73a852…d43223`） | 含 daemon 修复（直接运行包内 exe 能从包目录拉起 daemon），但仍是多文件发布，Links 符号链接启动报缺少 `CsWd.App.dll`。**未提交** |
| `v0.4.2` | 单文件 zip（4,141,510 B，sha256 `2d116749a4c4b7cc62871e94929098d00498dfe52808f3462448e93d0fa7cc24`），zip 内 `CsWd.App.exe` 7,489,185 B + `CsWd.App.pdb` + `cs-wd-daemon.exe` 2,424,832 B | 单文件 + daemon 查找修复 + `PortableCommandAlias: cs-wd`。**本次提交目标** |

- `winget/ZHLX2005/cs-wd/0.4.2/` 清单已用 `tools/winget.ps1 -Version 0.4.2` 生成，
  本机 `winget validate --manifest` 通过（仅提示依赖项未在本地校验，属正常）。
- 本机实装验证（管理员一次性启用 `winget settings --enable LocalManifestFiles` 后）：
  1. `winget install --manifest winget\ZHLX2005\cs-wd\0.4.2 ...` 成功；
  2. 生成的链接是 `Links\cs-wd.exe` → `Packages\ZHLX2005.cs-wd__DefaultSource\CsWd.App.exe`；
     此时 `Get-Command cs-wd -All` 先命中 WinGet Links，再命中本机 `%LOCALAPPDATA%\cs-wd\cs-wd.exe`；
  3. 把本机 `%LOCALAPPDATA%\cs-wd\cs-wd-daemon.exe` 暂时移走（模拟干净机器），
     从 `Links\cs-wd.exe` 启动：App 进程存活，daemon 进程路径为
     `Packages\ZHLX2005.cs-wd__DefaultSource\cs-wd-daemon.exe`；
     named pipe 发送 `{"op":"ping"}` 收到 `{"ok":true,"data":{"version":"0.1.0"}}`；
  4. 测试完已卸载（`ARP\User\X64\ZHLX2005.cs-wd__DefaultSource`），Links 链接与包目录均被清理，
     `cs-wd` 恢复解析到本机 shim，原本运行的开发版实例已恢复。
- **PR 已提交**：<https://github.com/microsoft/winget-pkgs/pull/516243>
  （分支 `ZHLX2005:ZHLX2005.cs-wd-0.4.2`，只含 0.4.2 一个清单）。
- **待 owner 操作**：PR 由 `microsoft-github-policy-service` 要求签 CLA，当前检查
  `license/cla` 为 pending。owner 需用 GitHub 账号 `ZHLX2005` 在 PR 里回复
  `@microsoft-github-policy-service agree`（或带公司写法），或到
  <https://cla.opensource.microsoft.com> 签署；签完后等 Azure Pipeline 校验 / 合并。

## 发新版后生成清单

```powershell
powershell -ExecutionPolicy Bypass -File tools\winget.ps1 -Version 0.4.3
```

脚本会：查 GitHub release 拿资产 URL / 发布日期 → 下载 zip 算 SHA256 → 写三个 YAML 到
`winget\ZHLX2005\cs-wd\<版本>\` → 调用 `winget validate`。

- 下载依次尝试 `Invoke-WebRequest`（3 次重试）→ `curl.exe` → `gh release download`（本机网络下
  前两者常被重置，`gh` 通常能成功）；API/release/资产不存在时直接报错，不再生成指向 404 的清单。
- 可选参数：`-Sha256`（不下载，直接给哈希）、`-ReleaseDate yyyy-MM-dd`、`-OutDir`、`-SkipValidate`。
- 预览变更时建议先输出到临时目录：`-OutDir $env:TEMP\winget-test -SkipValidate`。

## 提交 PR 的 SOP（gh CLI，本机已登录 ZHLX2005）

> 环境事实（2026-12-24）：`ZHLX2005/winget-pkgs` fork 已创建；PR #516243 是首个提交；
> `winget validate` 在 v1.30.320 上通过；本地 `--manifest` 实装验证通过（见上）。

1. **发版**：确认 release 工作流包含 `-p:PublishSingleFile=true`，打 `vX.Y.Z` tag →
   GitHub Actions Release 产出 `cs-wd-X.Y.Z-win-x64.zip`。发版后检查 zip 内 `CsWd.App.exe`
   是单文件（没有 `CsWd.App.dll`）。
2. **生成并校验清单**：跑 `tools\winget.ps1 -Version X.Y.Z`，看到「清单验证成功」。
3. **Fork**（首次）：`gh repo fork microsoft/winget-pkgs --clone=false`，等 fork 的 `master` 就绪。
4. **建分支**：从 fork 的 `master` 最新 SHA 建分支，建议 `ZHLX2005.cs-wd-X.Y.Z`：
   ```powershell
   $master = gh api repos/ZHLX2005/winget-pkgs/git/ref/heads/master --jq '.object.sha'
   gh api -X POST repos/ZHLX2005/winget-pkgs/git/refs -f ref="refs/heads/ZHLX2005.cs-wd-$ver" -f sha=$master
   ```
5. **加文件**：把三个 YAML 提交到 fork 分支的 `manifests/z/ZHLX2005/cs-wd/<version>/`。
   可用 Contents API 逐个 PUT（`-f content=<base64> -f branch=<分支>`），或在网页
   `Add file` → `Create new file` / `Upload files`。
6. **开 PR**：
   ```powershell
   gh pr create -R microsoft/winget-pkgs --base master --head "ZHLX2005:ZHLX2005.cs-wd-$ver" `
     --title "New package: ZHLX2005.cs-wd version $ver" --body-file <body.md>
   ```
   更新版本用标题 `Update: ZHLX2005.cs-wd to X.Y.Z`；正文照
   `.github/PULL_REQUEST_TEMPLATE.md` 勾选（本地 validate / 本地 install / 1.28 schema；
   CLA 一项由 owner 签署后再勾）。
7. **签 CLA（需 owner）**：首次 PR 的 `license/cla` 检查会 pending，按机器人提示用
   `ZHLX2005` 账号回复 `@microsoft-github-policy-service agree` 或在 CLA 站点签署。
8. **跟进机器人**：`Azure-Pipeline-Passed` → `Validation-Completed` → 合并；
   `Needs-Author-Feedback` 时按错误标签处理，常见：
   - `Error-Hash-Mismatch` → 更新 `InstallerSha256`
   - `Validation-Installation-Error` / `Validation-Unattended-Failed` → 装不上/不静默，换打包方式
   - `URL-Validation-Error` → 资产 URL 404/403
   - 一个 PR 只允许一个版本的一个清单，不要夹带仓库其它改动。
9. **合并后验证**：等源同步（数小时），`winget search cs-wd` 能看到，`winget install ZHLX2005.cs-wd` 可装。
   卸载：`winget uninstall ZHLX2005.cs-wd`。

## 安装形态与冲突提醒

- winget 安装后会多出两个东西：
  - 包目录 `%LOCALAPPDATA%\Microsoft\WinGet\Packages\ZHLX2005.cs-wd_*\`（`CsWd.App.exe`、`cs-wd-daemon.exe`）
  - `%LOCALAPPDATA%\Microsoft\WinGet\Links\cs-wd.exe`（指向包目录 `CsWd.App.exe` 的符号链接，位于用户 PATH）
- `%LOCALAPPDATA%\Microsoft\WinGet\Links` 在用户 PATH 里排在 `%LOCALAPPDATA%\cs-wd` 前面：
  两套入口同名 `cs-wd.exe`，装了 winget 包后命令行/Win+R 会命中 winget 的包，**二选一**避免不确定性。
- 程序自身数据/日志仍在 `%LOCALAPPDATA%\cs-wd\`（`logs\`、设置等），与安装方式无关。
- `tools\publish.ps1` / `tools\dev.ps1` 的本机布局是 `%LOCALAPPDATA%\cs-wd\cs-wd.exe`（shim），
  与 release zip 的单文件产物互不影响。
- portable 方式不会创建开始菜单快捷方式；用 `Win+R` → `cs-wd` 启动。
- 本机复测 `winget install --manifest` 前需管理员启用一次：
  `winget settings --enable LocalManifestFiles`（本轮测试时临时启用过，测完已恢复为 false，
  所以下次复测要重新启用）。

## 证据 / 参考

- manifest 规范：<https://learn.microsoft.com/en-us/windows/package-manager/package/manifest>
- 提交流程：<https://learn.microsoft.com/en-us/windows/package-manager/package/repository>
- winget-pkgs 文档：<https://github.com/microsoft/winget-pkgs/tree/master/doc>
- installer schema（zip / NestedInstallerType / PortableCommandAlias）：
  <https://github.com/microsoft/winget-pkgs/blob/master/doc/manifest/schema/1.28.0/installer.md>
- 本轮 PR：<https://github.com/microsoft/winget-pkgs/pull/516243>
- 相关提交：`b2ccca4`（daemon 同目录查找修复）、`11ef386`（v0.4.1）、`e871b2f`（v0.4.2 单文件发布）
