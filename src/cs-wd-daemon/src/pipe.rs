//! named pipe 服务端：accept 循环，每连接一个 task，读 JSON Lines → 分发 → 回写。

use std::sync::Arc;

use anyhow::Context;
use serde_json::json;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::windows::named_pipe::{ClientOptions, ServerOptions};

use crate::activity::{self, Activity};
use crate::exec::JobTable;
use crate::history::History;
use crate::protocol::{HistoryEntry, Request, Response};
use crate::vscode::VscodeRecent;

pub const PIPE_NAME: &str = r"\\.\pipe\cs-wd-daemon";

/// 实际使用的管道名。可用 `CS_WD_DAEMON_PIPE` 覆盖（隔离测试 / 多实例调试用）。
pub fn pipe_name() -> String {
    std::env::var("CS_WD_DAEMON_PIPE").unwrap_or_else(|_| PIPE_NAME.to_string())
}

pub struct Daemon {
    pub history: Arc<tokio::sync::Mutex<History>>,
    pub activity: Arc<tokio::sync::Mutex<Activity>>,
    pub jobs: Arc<JobTable>,
    pub vscode: VscodeRecent,
    /// 收到 shutdown 后置位；连接任务写完响应后 notify，accept 循环退出。
    pub stop: std::sync::atomic::AtomicBool,
    pub shutdown: tokio::sync::Notify,
}

impl Daemon {
    pub async fn handle_line(&self, line: &str) -> Response {
        let req: Request = match serde_json::from_str(line) {
            Ok(r) => r,
            Err(e) => return Response::err(format!("bad request: {e}")),
        };
        match req {
            Request::Ping => Response::ok(json!({ "version": env!("CARGO_PKG_VERSION") })),
            Request::Search { query } => {
                // 1) 使用历史（有 count，排前）
                let entries: Vec<HistoryEntry> = {
                    let h = self.history.lock().await;
                    h.search(&query, 30)
                };
                // 2) VSCode 最近项目补位（count=0，去重）
                let mut all = entries;
                let q = query.to_lowercase();
                for p in self.vscode.recent() {
                    if all.iter().any(|e| e.path.eq_ignore_ascii_case(&p)) {
                        continue;
                    }
                    if q.is_empty() || p.to_lowercase().contains(&q) {
                        all.push(HistoryEntry { path: p, count: 0, last_used_ms: 0 });
                    }
                }
                all.truncate(20);

                // 3) 统一结果模型：目录项带 kind=directory，链接项带 kind=link，
                //    历史命令带 kind=command。目录保持原有顺序在前（最多 20）。
                let mut items: Vec<serde_json::Value> = all
                    .iter()
                    .map(|e| {
                        json!({
                            "kind": "directory",
                            "path": e.path,
                            "count": e.count,
                            "lastUsedMs": e.last_used_ms
                        })
                    })
                    .collect();

                // 空 query 不铺历史 / 链接（QUICKGET.md §6.3、空输入保持「最近目录」）；
                // lake::search 内部只读 4 个白名单 kind，不遍历 lake 目录。
                if !query.trim().is_empty() {
                    let act = self.activity.lock().await;

                    // 3a) 用过的命令 / 链接优先匹配，排在 lake 链接之前。
                    for e in act.search(activity::Kind::Command, &query, 5) {
                        items.push(activity::to_item(activity::Kind::Command, &e));
                    }
                    let mut known_links: std::collections::HashSet<String> = std::collections::HashSet::new();
                    for e in act.search(activity::Kind::Link, &query, 10) {
                        if known_links.insert(e.value.clone()) {
                            items.push(activity::to_item(activity::Kind::Link, &e));
                        }
                    }

                    // 3b) br-tb 数据湖链接补位；与历史链接按 url 去重，历史项在前。
                    for l in crate::lake::search(&query, 30) {
                        if known_links.contains(&l.url) { continue; }
                        known_links.insert(l.url.clone());
                        items.push(json!({
                            "kind": "link",
                            "title": l.title,
                            "url": l.url,
                            "subtitle": l.subtitle,
                            "score": l.score
                        }));
                    }
                }
                Response::ok(json!({ "items": items }))
            }
            Request::Run { cmd, cwd, mode } => {
                let cwd = match cwd {
                    Some(c) => Some(c),
                    None => {
                        let h = self.history.lock().await;
                        h.most_recent()
                    }
                };
                // 单例模式：同一条命令先结束运行中的旧实例，再启动新实例
                // （按命令原文精确匹配，避免误杀同前缀的其它命令）
                if mode.as_deref() == Some("singleton") {
                    for id in self.jobs.running_ids_by_cmd(&cmd).await {
                        if let Err(e) = self.jobs.kill(id).await {
                            tracing::warn!(id, error = %e, "singleton: kill old instance failed");
                        }
                    }
                }
                match self.jobs.spawn(&cmd, cwd.clone()).await {
                    Ok(v) => {
                        // 目录历史：执行成功才算一次使用
                        if let Some(d) = cwd {
                            self.history.lock().await.record(&d);
                        }
                        // 命令历史：spawn 成功即计入（! 命令模式可回看）
                        self.activity.lock().await.record(activity::Kind::Command, &cmd, "");
                        Response::ok(v)
                    }
                    Err(e) => Response::err(e.to_string()),
                }
            }
            Request::Record { path } => {
                self.history.lock().await.record(&path);
                Response::ok(json!({ "recorded": path }))
            }
            Request::RecordActivity { kind, value, title } => {
                match activity::parse_kind(&kind) {
                    Some(k) => {
                        self.activity.lock().await.record(k, &value, title.as_deref().unwrap_or(""));
                        Response::ok(json!({ "recorded": { "kind": kind, "value": value } }))
                    }
                    None => Response::err(format!("unknown activity kind: {kind}")),
                }
            }
            Request::History { kind, query, limit } => {
                match activity::parse_kind(&kind) {
                    Some(k) => {
                        let n = limit.unwrap_or(30).min(200);
                        let items: Vec<serde_json::Value> = {
                            let act = self.activity.lock().await;
                            act.search(k, query.as_deref().unwrap_or(""), n)
                                .iter()
                                .map(|e| activity::to_item(k, e))
                                .collect()
                        };
                        Response::ok(json!({ "items": items }))
                    }
                    None => Response::err(format!("unknown activity kind: {kind}")),
                }
            }
            Request::ClearHistory => {
                self.activity.lock().await.clear();
                Response::ok(json!({ "cleared": true }))
            }
            Request::Jobs => Response::ok(self.jobs.jobs().await),
            Request::Kill { id } => match self.jobs.kill(id).await {
                Ok(v) => Response::ok(v),
                Err(e) => Response::err(e.to_string()),
            },
            Request::Log { id, tail, head } => {
                match self.jobs.log_tail(id, tail.unwrap_or(200), head.unwrap_or(0)).await {
                    Ok(v) => Response::ok(v),
                    Err(e) => Response::err(e.to_string()),
                }
            }
            Request::Forget { id } => match self.jobs.forget(id).await {
                Ok(v) => Response::ok(v),
                Err(e) => Response::err(e.to_string()),
            },
            Request::Shutdown => {
                // 结束全部后台任务（整组终止）并标记退出；daemon 退出时 Job Object
                // 句柄关闭还会再兜底一次，保证不留孤儿进程。
                let killed = self.jobs.kill_all().await;
                self.stop.store(true, std::sync::atomic::Ordering::SeqCst);
                Response::ok(json!({ "shutdown": true, "killed": killed }))
            }
        }
    }
}

pub async fn serve(daemon: Arc<Daemon>) -> anyhow::Result<()> {
    let name = pipe_name();
    let mut server = ServerOptions::new()
        .first_pipe_instance(true)
        .create(&name)
        .with_context(|| format!("create pipe {name}"))?;
    tracing::info!("listening on {name}");

    loop {
        if daemon.stop.load(std::sync::atomic::Ordering::SeqCst) {
            break;
        }
        // 先建好下一个 pending 实例再 accept 当前连接：
        // 否则 connect() 返回到 create() 之间有竞态窗口，并发客户端会踩空超时。
        let next = ServerOptions::new().create(&name)?;
        tokio::select! {
            r = server.connect() => { r?; }
            _ = daemon.shutdown.notified() => { break; }
        }
        let client = server;
        server = next;

        let daemon = daemon.clone();
        tokio::spawn(async move {
            let (reader, mut writer) = tokio::io::split(client);
            let mut lines = BufReader::new(reader).lines();
            while let Ok(Some(line)) = lines.next_line().await {
                if line.trim().is_empty() {
                    continue;
                }
                let resp = daemon.handle_line(&line).await;
                let mut out = serde_json::to_string(&resp).unwrap_or_default();
                out.push('\n');
                let _ = writer.write_all(out.as_bytes()).await;
                let _ = writer.flush().await;
                // 响应写完后通知 accept 循环退出，确保调用方收到 shutdown 回执
                if daemon.stop.load(std::sync::atomic::Ordering::SeqCst) {
                    daemon.shutdown.notify_one();
                    break;
                }
            }
        });
    }
    tracing::info!("daemon stopping");
    Ok(())
}

/// 探测 daemon 是否已在运行
pub async fn probe_alive() -> bool {
    match ClientOptions::new().open(pipe_name()) {
        Ok(_c) => true,
        Err(e) if e.raw_os_error() == Some(2) => false, // ERROR_FILE_NOT_FOUND
        Err(_) => true,                                  // 忙/拒绝 = 有实例
    }
}
