//! 后台任务：spawn 无窗口子进程，stdout/stderr 合并落盘日志，支持列表/终止/读尾部。
//!
//! 设计参考 openai/codex（codex-rs/exec、core）的子进程生命周期策略：
//! 常驻 job 表 + 异步回收 + 全量日志按 jobId 留存。
//!
//! 生命周期与内存：
//! - 每个 job 一个 Windows Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`），
//!   spawn 后立即把子进程放进去（见 `mem.rs`）。整棵进程树都属于该组：
//!   `kill` 用 `TerminateJobObject` 整组杀；daemon 退出/崩溃时句柄关闭由内核兜底，
//!   后台进程不再泄漏。
//! -  sampler 每秒用 `JobObjectBasicProcessIdList` 枚举组内活跃进程并汇总
//!   WorkingSet 内存，记录当前值 / 峰值 / 谷值（`MemStats`）。
//!
//! 注意：不在持锁状态下 await `child.wait()`（否则 jobs/kill 会被阻塞）——
//! child 句柄移交给回收任务；采样在锁外做 FFI 调用，只短暂持锁更新统计。

use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::Arc;
use std::time::Duration;

use anyhow::Context;
use serde_json::{json, Value};
use tokio::sync::Mutex;

use crate::mem::{sample_pids, JobObject, MemStats, TreeSample};

#[derive(Debug, Clone, Default)]
pub struct Job {
    pub id: u64,
    pub cmd: String,
    pub cwd: Option<String>,
    pub pid: Option<u32>,
    pub log_path: PathBuf,
    pub started_ms: u64,
    /// 整组进程都已退出（顶层 cmd 已退但子孙还在组内跑时仍为 false）
    pub exited: bool,
    pub code: Option<i32>,
    pub mem: MemStats,
    /// 顶层 cmd 进程是否已退出（用于等待组内残余子孙结束）
    pub root_exited: bool,
    /// 任务专属 Job Object；创建/分配失败时为 None（退回 taskkill /T 兜底）
    pub group: Option<Arc<JobObject>>,
}

pub struct JobTable {
    next_id: std::sync::atomic::AtomicU64,
    jobs: Arc<Mutex<HashMap<u64, Job>>>,
    log_dir: PathBuf,
}

fn now_ms() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

/// 采样一个 job 的进程组内存；组对象不可用时退回只采样顶层 pid。
fn sample_job(group: Option<&JobObject>, pid: Option<u32>) -> TreeSample {
    let mut pids = group.map(|g| g.member_pids()).unwrap_or_default();
    if pids.is_empty() {
        if let Some(p) = pid {
            pids.push(p);
        }
    }
    sample_pids(&pids)
}

fn job_json(j: &Job) -> Value {
    json!({
        "id": j.id, "cmd": j.cmd, "cwd": j.cwd, "pid": j.pid,
        "exited": j.exited, "code": j.code,
        "startedMs": j.started_ms, "log": j.log_path.to_string_lossy(),
        "mem": j.mem.to_json(),
    })
}

impl JobTable {
    pub fn new(log_dir: PathBuf) -> anyhow::Result<Self> {
        std::fs::create_dir_all(&log_dir).context("create log dir")?;
        Ok(JobTable {
            next_id: std::sync::atomic::AtomicU64::new(1),
            jobs: Arc::new(Mutex::new(HashMap::new())),
            log_dir,
        })
    }

    /// 启动后台采样任务：每个 tick 更新所有运行中任务的内存统计。
    pub fn spawn_sampler(self: &Arc<Self>, interval: Duration) {
        let table = Arc::clone(self);
        tokio::spawn(async move {
            let mut ticker = tokio::time::interval(interval);
            ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
            loop {
                ticker.tick().await;
                table.sample_once().await;
            }
        });
    }

    pub async fn spawn(&self, cmd: &str, cwd: Option<String>) -> anyhow::Result<Value> {
        let id = self.next_id.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        let log_path = self.log_dir.join(format!("{id}.log"));
        let log_file = std::fs::File::create(&log_path).context("create log file")?;

        // cmd 交给 shell 解析（支持管道/重定向），无窗口后台运行
        let mut c = tokio::process::Command::new("cmd");
        c.arg("/C")
            .arg(cmd)
            .stdout(std::process::Stdio::from(log_file.try_clone()?))
            .stderr(std::process::Stdio::from(log_file))
            .stdin(std::process::Stdio::null())
            .creation_flags(0x0800_0000); // CREATE_NO_WINDOW
        if let Some(dir) = &cwd {
            c.current_dir(dir);
        }

        let mut child = c.spawn().with_context(|| format!("spawn: {cmd}"))?;
        let pid = child.id();

        // 放进专属 Job Object：子孙自动继承；KILL_ON_JOB_CLOSE 兜底防泄漏
        let mut group = JobObject::create().map(Arc::new);
        if let Some(g) = &group {
            let ok = child
                .raw_handle()
                .map(|h| g.assign(h))
                .unwrap_or(false);
            if !ok {
                tracing::warn!(id, "assign process to job object failed; fallback to taskkill /T");
                group = None;
            }
        } else {
            tracing::warn!(id, "create job object failed; fallback to taskkill /T");
        }

        // 首次采样：只作峰值基线（谷值从第二个样本开始记，避开 spawn 瞬时低点）
        let initial = sample_job(group.as_deref(), pid);
        let mut mem = MemStats::default();
        mem.observe(initial.working_set_bytes, initial.private_bytes, initial.process_count, now_ms());

        let job = Job {
            id,
            cmd: cmd.to_string(),
            cwd: cwd.clone(),
            pid,
            log_path: log_path.clone(),
            started_ms: now_ms(),
            exited: false,
            code: None,
            mem,
            root_exited: false,
            group,
        };

        // 先入表，再启动回收任务（否则回收任务可能查不到条目）
        self.jobs.lock().await.insert(id, job);

        // 回收任务：等顶层 cmd 退出，更新终态（child 句柄移交本任务，不占表锁）。
        // 顶层退出时若组内还有子孙（如 start / 后台拉起），保持 exited=false，
        // 交给采样任务在组内清空后再标记退出。
        let table = self.jobs.clone();
        tokio::spawn(async move {
            let code = child.wait().await.ok().and_then(|s| s.code());
            let mut jobs = table.lock().await;
            if let Some(j) = jobs.get_mut(&id) {
                j.root_exited = true;
                j.code = code;
                let empty = j.group.as_ref().map_or(true, |g| g.member_pids().is_empty());
                if empty {
                    j.exited = true;
                }
            }
        });

        tracing::info!(id, cmd, "job spawned");
        Ok(json!({ "job": { "id": id, "cmd": cmd, "pid": pid, "log": log_path.to_string_lossy() } }))
    }

    pub async fn jobs(&self) -> Value {
        let jobs = self.jobs.lock().await;
        let mut list: Vec<Value> = jobs.values().map(job_json).collect();
        list.sort_by_key(|v| v["id"].as_u64().unwrap_or(0));
        json!({ "jobs": list })
    }

    /// 清除一条已退出的任务记录（日志文件保留）。
    /// 若组内仍有残留进程（顶层已退但子孙还在），Drop Job Object 会顺带清掉。
    pub async fn forget(&self, id: u64) -> anyhow::Result<Value> {
        let mut jobs = self.jobs.lock().await;
        match jobs.remove(&id) {
            Some(j) if !j.exited => {
                // 运行中的任务不允许 forget，放回去
                jobs.insert(id, j);
                anyhow::bail!("job {id} is still running; use kill first")
            }
            _ => Ok(json!({ "forgot": id })),
        }
    }

    pub async fn kill(&self, id: u64) -> anyhow::Result<Value> {
        let (pid, group) = {
            let jobs = self.jobs.lock().await;
            let j = jobs.get(&id).context("job not found")?;
            (j.pid, j.group.clone())
        };
        // 首选：TerminateJobObject 结束整组（含已脱离父子链的孙进程，且不受 pid 复用影响）
        if let Some(g) = group {
            g.terminate(1);
            return Ok(json!({ "killed": id, "pid": pid, "scope": "job" }));
        }
        // 兜底：Job Object 不可用时走 taskkill /T /F
        let pid = match pid {
            Some(p) => p,
            None => anyhow::bail!("job {id} has no pid (already reaped)"),
        };
        let status = tokio::process::Command::new("taskkill")
            .args(["/F", "/T", "/PID", &pid.to_string()])
            .creation_flags(0x0800_0000)
            .output()
            .await
            .context("taskkill")?;
        if status.status.success() {
            Ok(json!({ "killed": id, "pid": pid }))
        } else {
            Ok(json!({ "killed": id, "pid": pid, "note": String::from_utf8_lossy(&status.stderr).trim() }))
        }
    }

    /// 结束所有尚未退出的任务（含顶层已退但组内还有子孙的情况）。
    /// 供 `shutdown` 与 daemon 退出前调用；返回处理的任务数。
    pub async fn kill_all(&self) -> usize {
        let targets: Vec<(u64, Option<u32>, Option<Arc<JobObject>>)> = {
            let jobs = self.jobs.lock().await;
            jobs.values()
                .filter(|j| !j.exited)
                .map(|j| (j.id, j.pid, j.group.clone()))
                .collect()
        };
        let count = targets.len();
        for (id, pid, group) in targets {
            if let Some(g) = &group {
                g.terminate(1);
            } else if let Some(p) = pid {
                let _ = tokio::process::Command::new("taskkill")
                    .args(["/F", "/T", "/PID", &p.to_string()])
                    .creation_flags(0x0800_0000)
                    .output()
                    .await;
            }
            tracing::info!(id, "job killed (daemon shutdown)");
        }
        count
    }

    /// 采样一轮：锁外读组内 pid 与内存，再短暂持锁更新每个 job 的峰值/谷值。
    /// 顶层 cmd 已退出且组内再无进程时，在这里把任务标记为 exited。
    pub async fn sample_once(&self) {
        let targets: Vec<(u64, Option<u32>, Option<Arc<JobObject>>, bool)> = {
            let jobs = self.jobs.lock().await;
            jobs.values()
                .filter(|j| !j.exited)
                .map(|j| (j.id, j.pid, j.group.clone(), j.root_exited))
                .collect()
        };
        if targets.is_empty() {
            return;
        }
        // Win32 枚举/OpenProcess 是阻塞调用，放到 blocking 线程池，避免卡住 tokio worker
        let sampled: Vec<(u64, TreeSample, bool)> = match tokio::task::spawn_blocking(move || {
            targets
                .into_iter()
                .map(|(id, pid, group, root_exited)| {
                    let s = sample_job(group.as_deref(), pid);
                    (id, s, root_exited && s.process_count == 0)
                })
                .collect::<Vec<_>>()
        })
        .await
        {
            Ok(v) => v,
            Err(e) => {
                tracing::warn!(error = %e, "memory sampler task failed");
                return;
            }
        };
        let at = now_ms();
        let mut jobs = self.jobs.lock().await;
        for (id, sample, dead) in sampled {
            let Some(j) = jobs.get_mut(&id) else { continue };
            if j.exited {
                continue;
            }
            if dead {
                j.exited = true;
                continue;
            }
            j.mem.observe(sample.working_set_bytes, sample.private_bytes, sample.process_count, at);
        }
    }

    /// 找出「命令完全相同」的运行中任务（trim + 忽略大小写）：
    /// 单例模式下先结束这些旧实例，再启动新实例。用子串匹配会误杀相似命令。
    pub async fn running_ids_by_cmd(&self, cmd: &str) -> Vec<u64> {
        let target = cmd.trim();
        let jobs = self.jobs.lock().await;
        jobs.values()
            .filter(|j| !j.exited && j.cmd.trim().eq_ignore_ascii_case(target))
            .map(|j| j.id)
            .collect()
    }

    /// 读取任务日志。`lines` 是尾部 tail 行（日志查看器用）；
    /// head / tail 字段供搜索结果里的头尾预览（前 N 行 + 后 N 行，中段省略）。
    /// 日志文件不存在或读不到时按空日志处理，让刚 spawn 的任务也能预览。
    pub async fn log_tail(
        &self,
        id: u64,
        tail: usize,
        head: usize,
    ) -> anyhow::Result<Value> {
        let path = {
            let jobs = self.jobs.lock().await;
            match jobs.get(&id) {
                Some(j) => j.log_path.clone(),
                None => self.log_dir.join(format!("{id}.log")),
            }
        };
        let data = std::fs::read_to_string(&path).unwrap_or_default();
        let all: Vec<&str> = data.lines().collect();
        let total = all.len();
        let lines: Vec<&str> = all[total.saturating_sub(tail)..].to_vec();
        if head == 0 {
            return Ok(json!({ "id": id, "total": total, "lines": lines }));
        }
        // 行数不超过 head + tail：一次给全，避免头尾重叠重复展示
        if total <= head + tail {
            return Ok(json!({
                "id": id, "total": total, "lines": lines, "head": all, "tail": Vec::<&str>::new()
            }));
        }
        Ok(json!({
            "id": id, "total": total, "lines": lines,
            "head": &all[..head], "tail": &all[total - tail..]
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn log_preview_head_tail_and_short_file() {
        let dir = std::env::temp_dir().join(format!("cs-wd-test-{}", std::process::id()));
        let table = JobTable::new(dir.clone()).unwrap();
        std::fs::write(dir.join("1.log"), (1..=12).map(|i| format!("line {i}")).collect::<Vec<_>>().join("\n")).unwrap();
        let v = table.log_tail(1, 5, 5).await.unwrap();
        assert_eq!(v["total"], 12);
        assert_eq!(v["head"].as_array().unwrap().len(), 5);
        assert_eq!(v["head"][0], "line 1");
        assert_eq!(v["tail"].as_array().unwrap().len(), 5);
        assert_eq!(v["tail"][4], "line 12");
        // 兼容既有 lines 字段
        assert_eq!(v["lines"][0], "line 8");

        // 短文件不重复头尾
        std::fs::write(dir.join("2.log"), "a\nb\nc\n").unwrap();
        let v = table.log_tail(2, 5, 5).await.unwrap();
        assert_eq!(v["total"], 3);
        assert_eq!(v["head"].as_array().unwrap().len(), 3);
        assert_eq!(v["tail"].as_array().unwrap().len(), 0);

        // 刚 spawn、日志还没落盘：按空日志处理
        let v = table.log_tail(999, 5, 5).await.unwrap();
        assert_eq!(v["total"], 0);
        assert_eq!(v["head"].as_array().unwrap().len(), 0);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[tokio::test]
    async fn running_ids_by_cmd_matches_exact_command() {
        let dir = std::env::temp_dir().join(format!("cs-wd-test-match-{}", std::process::id()));
        let table = JobTable::new(dir.clone()).unwrap();
        let mut jobs = table.jobs.lock().await;
        jobs.insert(1, Job {
            id: 1, cmd: "npm run dev".into(), ..Default::default()
        });
        jobs.insert(2, Job {
            id: 2, cmd: "npm run dev -- --port 3000".into(), ..Default::default()
        });
        jobs.insert(3, Job {
            id: 3, cmd: "  NPM RUN DEV  ".into(), ..Default::default()
        });
        jobs.insert(4, Job {
            id: 4, cmd: "npm run dev".into(), exited: true, code: Some(0), ..Default::default()
        });
        drop(jobs);

        let mut ids = table.running_ids_by_cmd("npm run dev").await;
        ids.sort(); // HashMap 无序，按 id 断言
        assert_eq!(ids, vec![1, 3]);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[tokio::test]
    async fn spawn_tracks_tree_memory_and_kills_whole_tree() {
        let dir = std::env::temp_dir().join(format!("cs-wd-test-mem-{}", std::process::id()));
        let table = Arc::new(JobTable::new(dir.clone()).unwrap());
        let resp = table.spawn("ping -n 20 127.0.0.1", None).await.unwrap();
        let id = resp["job"]["id"].as_u64().unwrap();

        // 等 cmd + ping 都起来并至少采样两次（谷值从第二个样本开始记）
        let mut jobs = Value::Null;
        for _ in 0..50 {
            table.sample_once().await;
            jobs = table.jobs().await;
            let j = &jobs["jobs"][0];
            let procs = j["mem"]["procs"].as_u64().unwrap_or(0);
            let samples = j["mem"]["samples"].as_u64().unwrap_or(0);
            if procs >= 2 && samples >= 2 {
                break;
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        let mem = &jobs["jobs"][0]["mem"];
        let peak = mem["peakKb"].as_u64().unwrap_or(0);
        let valley = mem["valleyKb"].as_u64().unwrap_or(0);
        let current = mem["currentKb"].as_u64().unwrap_or(0);
        assert!(peak > 0, "mem = {mem}");
        assert!(valley > 0 && valley <= peak, "mem = {mem}");
        assert!(current > 0 && current <= peak, "mem = {mem}");
        assert!(mem["procs"].as_u64().unwrap() >= 2, "mem = {mem}");

        // 结束整组：cmd 与 ping 一起退出
        table.kill(id).await.unwrap();
        let mut exited = false;
        for _ in 0..50 {
            table.sample_once().await;
            jobs = table.jobs().await;
            exited = jobs["jobs"][0]["exited"].as_bool().unwrap_or(false);
            if exited {
                break;
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        assert!(exited, "job should be exited after kill: {jobs}");
        // 组内不应再有残留进程
        let j = jobs["jobs"][0].as_object().unwrap();
        assert_eq!(j.get("exited").and_then(|v| v.as_bool()), Some(true));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[tokio::test]
    async fn kill_all_terminates_running_jobs() {
        let dir = std::env::temp_dir().join(format!("cs-wd-test-killall-{}", std::process::id()));
        let table = Arc::new(JobTable::new(dir.clone()).unwrap());
        table.spawn("ping -n 20 127.0.0.1", None).await.unwrap();
        tokio::time::sleep(Duration::from_millis(300)).await;
        let killed = table.kill_all().await;
        assert_eq!(killed, 1);
        let mut exited = false;
        for _ in 0..50 {
            table.sample_once().await;
            let jobs = table.jobs().await;
            exited = jobs["jobs"][0]["exited"].as_bool().unwrap_or(false);
            if exited {
                break;
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        assert!(exited);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
