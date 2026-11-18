//! 活动历史：命令 / 链接的使用记录（区分于目录 history）。
//!
//! 数据落在 %LOCALAPPDATA%\cs-wd\activity.json：
//!   { "commands": [{ "value": "git status", "count": 5, "lastUsedMs": ... }],
//!     "links":    [{ "value": "https://...", "title": "...", "count": 3, "lastUsedMs": ... }] }
//!
//! 用途：搜索时把「近期用过」的命令 / 链接作为独立结果项优先显示；
//! `>` 命令模式下给出全部历史命令。按 count + 近期加权排序。

use std::collections::HashMap;
use std::path::PathBuf;

use serde::{Deserialize, Serialize};
use serde_json::json;

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
pub struct ActivityEntry {
    pub value: String,
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub count: u32,
    #[serde(default)]
    pub last_used_ms: u64,
}

#[derive(Debug, Default, Serialize, Deserialize)]
struct ActivityFile {
    #[serde(default)]
    commands: Vec<ActivityEntry>,
    #[serde(default)]
    links: Vec<ActivityEntry>,
}

fn now_ms() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

pub struct Activity {
    file: PathBuf,
    commands: HashMap<String, ActivityEntry>,
    links: HashMap<String, ActivityEntry>,
}

/// 活动种类
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    Command,
    Link,
}

impl Kind {
    fn parse(s: &str) -> Option<Self> {
        match s {
            "command" => Some(Kind::Command),
            "link" => Some(Kind::Link),
            _ => None,
        }
    }
}

impl Activity {
    pub fn load(dir: &std::path::Path) -> anyhow::Result<Self> {
        let file = dir.join("activity.json");
        let data: ActivityFile = if file.exists() {
            let raw = std::fs::read_to_string(&file)?;
            serde_json::from_str(&raw).unwrap_or_default()
        } else {
            ActivityFile::default()
        };
        let commands = data.commands.into_iter()
            .filter(|e| !e.value.trim().is_empty())
            .map(|e| (e.value.clone(), e)).collect();
        let links = data.links.into_iter()
            .filter(|e| !e.value.trim().is_empty())
            .map(|e| (e.value.clone(), e)).collect();
        Ok(Activity { file, commands, links })
    }

    /// 记录一次使用；相同 value 累加 count 并刷新 lastUsedMs / title。
    pub fn record(&mut self, kind: Kind, value: &str, title: &str) {
        let value = value.trim();
        if value.is_empty() { return; }
        let map = match kind { Kind::Command => &mut self.commands, Kind::Link => &mut self.links };
        let e = map.entry(value.to_string()).or_insert_with(|| ActivityEntry {
            value: value.to_string(), ..Default::default()
        });
        e.count = e.count.saturating_add(1);
        e.last_used_ms = now_ms();
        if !title.is_empty() { e.title = title.to_string(); }
        self.flush();
    }

    /// 子串匹配（命令按原文，链接按 title + url），按「频次优先、近期兜底」排序。
    /// query 为空时返回所有（按 count / 近期排序），取前 n。
    pub fn search(&self, kind: Kind, query: &str, n: usize) -> Vec<ActivityEntry> {
        let map = match kind { Kind::Command => &self.commands, Kind::Link => &self.links };
        let q = query.trim().to_lowercase();
        let mut items: Vec<ActivityEntry> = map.values()
            .filter(|e| {
                if q.is_empty() { return true; }
                e.value.to_lowercase().contains(&q) || e.title.to_lowercase().contains(&q)
            })
            .cloned()
            .collect();
        // 近期用得多、用得新的排前
        items.sort_by(|a, b| {
            b.count.cmp(&a.count)
                .then(b.last_used_ms.cmp(&a.last_used_ms))
        });
        items.truncate(n);
        items
    }

    pub fn clear(&mut self) {
        self.commands.clear();
        self.links.clear();
        self.flush();
    }

    fn flush(&self) {
        let data = ActivityFile {
            commands: self.commands.values().cloned().collect(),
            links: self.links.values().cloned().collect(),
        };
        if let Ok(s) = serde_json::to_string_pretty(&data) {
            let _ = std::fs::write(&self.file, s);
        }
    }
}

/// 把记录请求里的 kind 字符串转成枚举；未知返回 None。
pub fn parse_kind(s: &str) -> Option<Kind> { Kind::parse(s) }

/// 活动条目 → 搜索结果 JSON（统一 kind 模型，C# 侧据此渲染）。
pub fn to_item(kind: Kind, e: &ActivityEntry) -> serde_json::Value {
    match kind {
        Kind::Command => json!({
            "kind": "command", "cmd": e.value,
            "subtitle": format!("历史命令 · 用过 {} 次", e.count),
            "count": e.count, "lastUsedMs": e.last_used_ms
        }),
        Kind::Link => json!({
            "kind": "link", "title": if e.title.is_empty() { &e.value } else { &e.title },
            "url": e.value,
            "subtitle": format!("打开过 {} 次 · 历史", e.count),
            "count": e.count, "lastUsedMs": e.last_used_ms
        }),
    }
}
