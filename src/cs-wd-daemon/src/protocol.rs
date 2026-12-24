//! 协议定义：named pipe 上的 JSON Lines 请求/响应。
//!
//! 请求用 serde 内部 tag 区分 op；响应统一 { ok, data, error }。

use serde::{Deserialize, Serialize};

#[derive(Debug, Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
pub enum Request {
    Ping,
    /// 搜索：目录历史 + VSCode 最近 + br-tb 数据湖链接；返回结果带 kind
    Search { query: String },
    /// 后台执行命令（可选 cwd；省略时 daemon 用最近目录）。
    /// mode: "singleton" = 同一条命令先结束旧实例再启动；缺省 / "prototype" = 每次新起一个。
    Run { cmd: String, cwd: Option<String>, mode: Option<String> },
    /// 直接记录一次目录使用（如打开交互终端时）
    Record { path: String },
    /// 记录一次活动（command=执行过的命令 / link=打开过的链接）
    RecordActivity { kind: String, value: String, title: Option<String> },
    /// 查活动历史（kind=command/link；query 空=全部），用于优先匹配与 `!` 历史命令
    History { kind: String, query: Option<String>, limit: Option<usize> },
    /// 清空命令 / 链接历史
    ClearHistory,
    /// 列出后台任务
    Jobs,
    /// 结束任务
    Kill { id: u64 },
    /// 读取任务日志：tail=尾部行数（`lines` 同此），head=首部行数（预览用，缺省 0）
    Log { id: u64, tail: Option<usize>, head: Option<usize> },
    /// 从任务表清除一条已退出的任务（不动日志文件）
    Forget { id: u64 },
    /// 结束全部后台任务并让 daemon 退出（App 退出时调用；幂等）
    Shutdown,
}

#[derive(Debug, Serialize)]
pub struct Response {
    pub ok: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data: Option<serde_json::Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

impl Response {
    pub fn ok(data: serde_json::Value) -> Self {
        Response { ok: true, data: Some(data), error: None }
    }
    pub fn err<E: Into<String>>(msg: E) -> Self {
        Response { ok: false, data: None, error: Some(msg.into()) }
    }
}

/// 目录历史条目（存 history.json，也作为 search 结果返回）
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct HistoryEntry {
    pub path: String,
    pub count: u32,
    pub last_used_ms: u64,
}
