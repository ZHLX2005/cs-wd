//! Windows 进程组（Job Object）与进程树内存采样。
//!
//! 为什么要 Job Object：
//! - 后台任务是 `cmd /C <cmd>`，真正的负载往往在更深层的子进程里
//!   （cmd → npx → cmd → node → ...），只记顶层 pid + `taskkill /T`
//!   在顶层 cmd 已经退出 / pid 被复用时就会漏杀，造成「cswd 关了后台还在」。
//! - 每个 job 一个 Job Object，创建时设 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`，
//!   spawn 后立刻 `AssignProcessToJobObject`。子进程默认继承 Job 成员身份，
//!   所以孙进程（即使父进程先退出、脱离父子链）也在组内：
//!   - 结束单个任务：`TerminateJobObject` 整组杀干净；
//!   - daemon 退出 / 崩溃：句柄关闭由内核兜底杀光所有成员（不再泄漏）。
//!
//! 内存采样：用 `QueryInformationJobObject(JobObjectBasicProcessIdList)` 拿组内
//! 全部活跃 pid，逐个 `GetProcessMemoryInfo` 求和，而不是只读顶层 pid。

use std::ffi::c_void;
use std::mem::size_of;

use serde_json::json;
use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
use windows_sys::Win32::System::JobObjects::{
    AssignProcessToJobObject, CreateJobObjectW, JobObjectBasicProcessIdList,
    JobObjectExtendedLimitInformation, QueryInformationJobObject, SetInformationJobObject,
    TerminateJobObject, JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
};
use windows_sys::Win32::System::ProcessStatus::{GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS};
use windows_sys::Win32::System::Threading::{
    OpenProcess, PROCESS_QUERY_INFORMATION, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_VM_READ,
};

/// 一个任务专属的 Job Object。Drop 时关闭句柄；成员进程由
/// `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` 在句柄关闭时被内核终止。
#[derive(Debug)]
pub struct JobObject {
    handle: HANDLE,
}

// HANDLE 本身是裸指针；Job Object 句柄可跨线程传递，且所有调用都在内部串行使用。
unsafe impl Send for JobObject {}
unsafe impl Sync for JobObject {}

impl JobObject {
    pub fn create() -> Option<Self> {
        unsafe {
            let handle = CreateJobObjectW(std::ptr::null(), std::ptr::null());
            if handle.is_null() {
                return None;
            }
            let mut info: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            let ok = SetInformationJobObject(
                handle,
                JobObjectExtendedLimitInformation,
                &info as *const _ as *const c_void,
                size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
            );
            if ok == 0 {
                CloseHandle(handle);
                return None;
            }
            Some(JobObject { handle })
        }
    }

    /// 把刚 spawn 的进程放进本组；其后代自动继承成员身份。
    pub fn assign(&self, process: HANDLE) -> bool {
        unsafe { AssignProcessToJobObject(self.handle, process) != 0 }
    }

    /// 结束组内全部进程（含已脱离父子链的孙进程）。
    pub fn terminate(&self, exit_code: u32) -> bool {
        unsafe { TerminateJobObject(self.handle, exit_code) != 0 }
    }

    /// 组内当前活跃进程 pid 列表。
    pub fn member_pids(&self) -> Vec<u32> {
        // 结构头：两个 u32 + 对齐到 usize 偏移 8，随后是 [usize; N] 的 pid 数组。
        const HEADER: usize = 8;
        const MAX_PIDS: usize = 4096;
        let mut cap = 64usize;
        loop {
            let mut buf = vec![0u8; HEADER + cap * size_of::<usize>()];
            let mut ret_len: u32 = 0;
            let ok = unsafe {
                QueryInformationJobObject(
                    self.handle,
                    JobObjectBasicProcessIdList,
                    buf.as_mut_ptr() as *mut c_void,
                    buf.len() as u32,
                    &mut ret_len,
                )
            };
            if ok == 0 {
                // ERROR_MORE_DATA(234)：已返回需要的长度，按它扩容再问一次
                let err = std::io::Error::last_os_error().raw_os_error().unwrap_or(0);
                let needed = ret_len as usize;
                if err == 234 && needed > buf.len() && cap < MAX_PIDS {
                    cap = ((needed.saturating_sub(HEADER)) / size_of::<usize>())
                        .max(cap * 2)
                        .min(MAX_PIDS);
                    continue;
                }
                return Vec::new();
            }
            let assigned = unsafe { *(buf.as_ptr() as *const u32) } as usize;
            let in_list = unsafe { *(buf.as_ptr().add(4) as *const u32) } as usize;
            if assigned > in_list && cap < MAX_PIDS {
                cap = assigned.max(cap * 2).min(MAX_PIDS);
                continue;
            }
            let list = unsafe { buf.as_ptr().add(HEADER) as *const usize };
            let mut pids = Vec::with_capacity(in_list.min(cap));
            for i in 0..in_list.min(cap) {
                let pid = unsafe { *list.add(i) } as u32;
                if pid != 0 {
                    pids.push(pid);
                }
            }
            return pids;
        }
    }
}

impl Drop for JobObject {
    fn drop(&mut self) {
        unsafe {
            CloseHandle(self.handle);
        }
    }
}

/// 一组 pid 的汇总内存（工作集 / 私有提交）。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct TreeSample {
    pub working_set_bytes: u64,
    pub private_bytes: u64,
    pub process_count: u32,
}

/// 汇总若干 pid 当前占用的物理内存（WorkingSet）与私有提交（PagefileUsage）。
/// 打不开 / 已退出的 pid 直接跳过。
pub fn sample_pids(pids: &[u32]) -> TreeSample {
    let mut out = TreeSample::default();
    for &pid in pids {
        if let Some((ws, private)) = pid_memory(pid) {
            out.working_set_bytes = out.working_set_bytes.saturating_add(ws);
            out.private_bytes = out.private_bytes.saturating_add(private);
            out.process_count += 1;
        }
    }
    out
}

fn pid_memory(pid: u32) -> Option<(u64, u64)> {
    unsafe {
        // 常规权限拿不到时退回 LIMITED_INFORMATION（部分受保护进程仍可读基本计数）
        let mut h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, 0, pid);
        if h.is_null() {
            h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        }
        if h.is_null() {
            return None;
        }
        let mut pmc: PROCESS_MEMORY_COUNTERS = std::mem::zeroed();
        pmc.cb = size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
        let ok = GetProcessMemoryInfo(h, &mut pmc, pmc.cb);
        CloseHandle(h);
        if ok == 0 {
            return None;
        }
        Some((pmc.WorkingSetSize as u64, pmc.PagefileUsage as u64))
    }
}

/// 单个后台任务的内存统计（单位 KB，纯数据、可单测）。
#[derive(Debug, Clone, Copy, Default)]
pub struct MemStats {
    /// 最近一次采样的工作集合计
    pub current_kb: u64,
    /// 最近一次采样的私有提交合计
    pub private_kb: u64,
    /// 采样到的峰值（工作集合计的最大值）
    pub peak_kb: u64,
    /// 采样到的谷值（工作集合计的最小值；首个样本只做基线、不参与谷值）
    pub valley_kb: u64,
    /// 最近一次采样时组内活跃进程数
    pub procs: u32,
    /// 有效采样次数
    pub samples: u32,
    pub updated_ms: u64,
}

impl MemStats {
    /// 记录一次采样。`procs == 0` 或工作集为 0 视为无效样本（跳过）。
    pub fn observe(&mut self, working_set_bytes: u64, private_bytes: u64, procs: u32, now_ms: u64) {
        if procs == 0 || working_set_bytes == 0 {
            return;
        }
        let kb = working_set_bytes / 1024;
        self.current_kb = kb;
        self.private_kb = private_bytes / 1024;
        self.procs = procs;
        self.updated_ms = now_ms;
        if self.samples == 0 {
            // 首个样本通常是刚 spawn 的 cmd（还没拉起真正负载），只做峰值基线，
            // 不计入谷值，避免瞬时低点把谷值永久拉低。
            self.peak_kb = kb;
        } else {
            self.peak_kb = self.peak_kb.max(kb);
            if self.valley_kb == 0 || kb < self.valley_kb {
                self.valley_kb = kb;
            }
        }
        self.samples = self.samples.saturating_add(1);
    }

    /// 对外展示的谷值：只有一个样本时与峰值相同。
    pub fn valley_display(&self) -> u64 {
        if self.samples >= 2 && self.valley_kb > 0 {
            self.valley_kb
        } else {
            self.peak_kb
        }
    }

    pub fn to_json(&self) -> serde_json::Value {
        json!({
            "currentKb": self.current_kb,
            "privateKb": self.private_kb,
            "peakKb": self.peak_kb,
            "valleyKb": self.valley_display(),
            "procs": self.procs,
            "samples": self.samples,
            "updatedMs": self.updated_ms,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mem_stats_tracks_peak_and_valley_ignoring_first_sample() {
        let mut s = MemStats::default();
        assert_eq!(s.valley_display(), 0);
        s.observe(100 * 1024, 60 * 1024, 1, 1);
        assert_eq!((s.current_kb, s.peak_kb, s.samples), (100, 100, 1));
        assert_eq!(s.valley_display(), 100); // 只有一个样本：谷=峰

        s.observe(150 * 1024, 80 * 1024, 3, 2);
        s.observe(80 * 1024, 50 * 1024, 2, 3);
        s.observe(120 * 1024, 70 * 1024, 3, 4);
        assert_eq!(s.current_kb, 120);
        assert_eq!(s.peak_kb, 150);
        assert_eq!(s.valley_kb, 80);
        assert_eq!(s.procs, 3);
        assert_eq!(s.samples, 4);
        assert_eq!(s.valley_display(), 80);

        // 无效样本忽略
        s.observe(0, 0, 0, 5);
        assert_eq!(s.samples, 4);
        assert_eq!(s.peak_kb, 150);
    }

    #[test]
    fn sample_current_process_reports_memory() {
        let me = std::process::id();
        let s = sample_pids(&[me]);
        assert_eq!(s.process_count, 1);
        assert!(s.working_set_bytes > 0);
        assert!(s.private_bytes > 0);
        // 不存在的 pid 被跳过
        let none = sample_pids(&[0xFFFF_FF00]);
        assert_eq!(none, TreeSample::default());
    }

    #[test]
    fn job_object_tracks_members_and_terminates_tree() {
        use std::os::windows::io::AsRawHandle;
        use std::process::{Command, Stdio};

        let job = JobObject::create().expect("create job object");
        let mut child = Command::new("cmd")
            .args(["/C", "ping -n 20 127.0.0.1 > NUL"])
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .stdin(Stdio::null())
            .spawn()
            .expect("spawn cmd");
        assert!(job.assign(child.as_raw_handle() as HANDLE));

        // 等子进程 ping 起来：组内应能有 >=2 个成员（cmd + ping）
        let mut pids = Vec::new();
        for _ in 0..40 {
            pids = job.member_pids();
            if pids.len() >= 2 {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(50));
        }
        assert!(pids.contains(&child.id()), "pids = {pids:?}");
        assert!(pids.len() >= 2, "expected cmd + ping, got {pids:?}");
        let sample = sample_pids(&pids);
        assert!(sample.process_count >= 2);
        assert!(sample.working_set_bytes > 0);

        // 整组结束：root 与子孙一起退出
        assert!(job.terminate(1));
        let _ = child.wait();
        let mut left = job.member_pids();
        for _ in 0..40 {
            left = job.member_pids();
            if left.is_empty() {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(50));
        }
        assert!(left.is_empty(), "lingering members: {left:?}");
    }
}
