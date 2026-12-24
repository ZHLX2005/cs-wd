# cs-wd 架构设计

## 1. 组成

| 组件 | 技术 | 职责 |
| --- | --- | --- |
| `src/CsWd.App` | C# / WPF / .NET 8 | 全局热键、搜索框 UI、结果列表、named pipe 客户端 |
| `src/cs-wd-daemon` | Rust / tokio | named pipe 服务端、命令执行（后台 job）、目录历史、日志、进程终止 |

数据目录：`%LOCALAPPDATA%\cs-wd\`
- `history.json` —— 目录历史 `[{ path, count, lastUsedMs }]`
- `activity.json` —— 命令 / 链接历史 `{ commands: [...], links: [...] }`，条目 `{ value, title?, count, lastUsedMs }`
- `logs/<jobId>.log` —— 每个 job 的合并 stdout/stderr 流

## 2. 协议（named pipe `cs-wd-daemon`，UTF-8 JSON Lines）

请求（一行一个对象）：

```json
{"op":"ping"}
{"op":"search","query":"drawer"}
{"op":"run","cmd":"git status","cwd":"D:/a_js/js_proj","mode":"singleton"}
{"op":"record_activity","kind":"command","value":"git status"}
{"op":"history","kind":"command","query":"git","limit":30}
{"op":"clear_history"}
{"op":"jobs"}
{"op":"kill","id":3}
{"op":"log","id":3,"tail":200,"head":5}
{"op":"shutdown"}
```

响应（一行一个对象）：

```json
{"ok":true,"data":{"version":"0.1.0"}}
{"ok":true,"data":{"items":[{"path":"D:/a_js/js_proj/nx-drawer","count":12,"lastUsedMs":1762000000000}]}}
{"ok":true,"data":{"job":{"id":3,"cmd":"git status","pid":4321}}}
{"ok":true,"data":{"jobs":[{"id":3,"cmd":"npm run dev","pid":4321,"exited":false,
  "mem":{"currentKb":12345,"privateKb":9000,"peakKb":45678,"valleyKb":8000,
         "procs":5,"samples":42,"updatedMs":1762000000000}}]}}
{"ok":true,"data":{"shutdown":true,"killed":2}}
{"ok":false,"error":"job 3 not found"}
```

- `jobs` 的 `mem`：每秒采样任务 Job Object 内全部活跃进程求和 —— `currentKb` 当前工作集、
  `privateKb` 私有提交、`peakKb` 峰值、`valleyKb` 谷值（首个样本只做峰值基线，不参与谷值）、
  `procs` 进程数、`samples` 采样次数、`updatedMs` 最近采样时间。旧 daemon 可能没有该字段。
- `shutdown`：结束全部后台任务（整组终止）并让 daemon 退出；App 托盘「退出」时调用。
- 每个 App 请求新建一条 pipe 连接，请求-响应后关闭（简单可靠，MVP 不做长连接）。
- daemon 侧 `op` 用 `serde(tag="op")` 解出；未知 op 返回 `{"ok":false,"error":"unknown op"}`。

## 3. 交互（对齐 PowerToys Run）

- `Alt+Space` 全局热键唤起/隐藏（`RegisterHotKey`，后续做成可配置）。
- 窗口：宽 720px，无边框圆角，激活屏幕水平居中、垂直约 1/4 处，Topmost、不进任务栏。
- 失焦自动隐藏；`Esc` 隐藏；`↑/↓` 选择；`Enter` 执行当前项。
- 结果项：左侧 emoji/字符图标，主标题（白），副标题（灰、小号）。
- 输入语义：
  - `! <cmd>` → 直接后台执行该命令（cwd = 最近目录）；`!` 模式下同时列出运行中任务与历史命令
  - 空输入 → 最近使用的目录 + 运行中任务 + 历史命令；
  - 普通文本 → 目录历史子串过滤；

## 4. daemon 内部

- `exec.rs`：`tokio::process::Command` + `CREATE_NO_WINDOW(0x08000000)`；job 表 `HashMap<u64, Job>`；stdout/stderr 合并写 `%LOCALAPPDATA%\cs-wd\logs\<id>.log`；进程退出后异步回收，防僵尸。
- `mem.rs`：每个 job 一个 Windows Job Object，创建时设 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`，spawn 后立即 `AssignProcessToJobObject`。后台命令是 `cmd /C <cmd>`，真正负载在 cmd → npx → cmd → node 这样的多层子进程里，子进程默认继承 Job 成员身份（含脱离父子链的孙进程）：
  - `kill` 用 `TerminateJobObject` 整组终止，不再只靠顶层 pid 的 `taskkill /T`（pid 复用 / 顶层先退出时会漏杀）；
  - daemon 退出或崩溃时句柄关闭，内核按 `KILL_ON_JOB_CLOSE` 兜底杀光成员，避免「cs-wd 关了后台还在」；
  - 顶层 cmd 先退出但组内仍有子孙时，任务保持 `exited=false`，由每秒采样任务在组内清空后标记退出。
- 内存采样：daemon 起一个 1s ticker（`JobTable::spawn_sampler`），用 `QueryInformationJobObject(JobObjectBasicProcessIdList)` 取组内活跃 pid，逐个 `GetProcessMemoryInfo` 求和 `WorkingSetSize` / `PagefileUsage`，更新每个任务的当前 / 峰 / 谷 / 进程数。峰谷均为「整组合计」的历史极值，不是单进程峰值的简单相加。
- `shutdown`：App 托盘退出时发 `{"op":"shutdown"}`，daemon 终止全部任务（`kill_all`）并退出 accept 循环；App 侧轮询管道消失，避免下次启动误判已有 daemon。
- 管道名默认 `\\.\pipe\cs-wd-daemon`，可用环境变量 `CS_WD_DAEMON_PIPE` 覆盖（隔离测试 / 多实例调试）。
- `history.rs`：每次 `run` 记录 cwd（count+1，lastUsed 更新），写回 JSON；查询=子串匹配按 `count` 降序取前 N。
- `pipe.rs`：tokio `named_pipe` ServerOptions 循环 accept；每连接 spawn task 读行-处理-回写；`shutdown` 回执写完后唤醒 accept 循环退出。

## 5. 参考仓库

- **PowerToys**（`D:\a_other\nxkvrepo\powertoys`）：`src/modules/launcher/PowerLauncher` —— 搜索框布局、热键、结果项视觉。
- **codex**（`D:\a_other\nxkvrepo\codex`）：`codex-rs/exec`、`codex-rs/core` 的 spawn/中断/日志策略。

## 6. 内存预算

PowerToys Run 常驻 ~300MB+。cs-wd 预算：App ≈ 60-80MB（WPF 基线）、daemon ≈ 5MB。不做插件加载、不用 WebView、结果列表不虚拟化（MVP ≤ 50 项）。
