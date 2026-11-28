//! JSON 契约（版本 1）：命令、响应、事件、错误。
//!
//! 任何改动都必须同步 `include/file_selector_core.h` 与 `FileSelector.Core`，并按需递增 ABI 版本。

use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

use crate::model::{FileView, SourceKind, SourceView};
use crate::sorting::{SortKey, SortState, SpliceOp};

/// 默认扫描并发：同时扫描的文件夹数。
pub const DEFAULT_MAX_SCAN_THREADS: u32 = 2;
/// 扫描并发上限。
pub const MAX_SCAN_THREADS_LIMIT: u32 = 32;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum Mode {
    #[default]
    Files,
    Folders,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(default)]
pub struct Options {
    pub mode: Mode,
    /// 应用声明支持的扩展名（小写、无点）；空 = 不限制
    pub extensions: Vec<String>,
    /// 同时扫描的文件夹数，1..=32
    pub max_scan_threads: u32,
}

impl Default for Options {
    fn default() -> Self {
        Self {
            mode: Mode::Files,
            extensions: Vec::new(),
            max_scan_threads: DEFAULT_MAX_SCAN_THREADS,
        }
    }
}

impl Options {
    /// 规范化：扩展名去点转小写并排序，线程数夹到 1..=32（0 = 默认值）。
    pub fn normalized(mut self) -> Self {
        self.extensions = crate::filetypes::ExtensionSet::parse(&self.extensions).to_sorted_vec();
        self.max_scan_threads = crate::engine::normalize_max_scan_threads(self.max_scan_threads);
        self
    }
}

#[derive(Clone, Debug, Deserialize)]
#[serde(tag = "cmd", rename_all = "snake_case")]
pub enum Request {
    /// 添加输入源。`kind` 由调用方指明（文件夹 / 文件），内核不做磁盘探测以避免阻塞调用线程。
    AddPaths {
        paths: Vec<String>,
        #[serde(default)]
        kind: SourceKind,
    },
    /// 移除顶层项（文件夹会立即停止扫描并整体移除）
    Remove {
        ids: Vec<u64>,
    },
    /// 把文件夹下的子项标记为排除项
    Exclude {
        source: u64,
        ids: Vec<u64>,
    },
    /// 把文件夹下已排除的子项恢复为有效项
    Include {
        source: u64,
        ids: Vec<u64>,
    },
    /// 重新扫描文件夹（排到队列末尾；旧排除项失效）
    Rescan {
        ids: Vec<u64>,
    },
    SetSort {
        key: SortKey,
        #[serde(default)]
        descending: bool,
    },
    /// 修改扩展名：文件项重新判定，文件夹重新扫描
    SetExtensions {
        extensions: Vec<String>,
    },
    SetMaxScanThreads {
        value: u32,
    },
    GetResult,
    Snapshot,
    /// 等待队列清空且无扫描进行中（测试 / 同步取结果用）
    WaitIdle {
        #[serde(default = "default_wait_ms")]
        timeout_ms: u64,
    },
}

fn default_wait_ms() -> u64 {
    30_000
}

/// 内核错误。`code` 稳定可匹配，`message` 仅用于日志。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CoreError {
    pub code: &'static str,
    pub message: String,
}

impl CoreError {
    pub fn new(code: &'static str, message: impl Into<String>) -> Self {
        Self {
            code,
            message: message.into(),
        }
    }

    pub fn view(&self) -> Value {
        json!({ "code": self.code, "message": self.message })
    }
}

/// 增量事件。事件按产生顺序投递，UI 必须按序应用。
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum Event {
    SourcesSpliced {
        ops: Vec<SpliceOp>,
        items: Vec<SourceView>,
    },
    SourcesChanged {
        index: usize,
        item: SourceView,
    },
    ChildrenSpliced {
        source: u64,
        ops: Vec<SpliceOp>,
        items: Vec<FileView>,
    },
}

pub fn ok_response(data: Value) -> String {
    json!({ "ok": true, "data": data }).to_string()
}

pub fn error_response(error: &CoreError) -> String {
    json!({ "ok": false, "error": error.view() }).to_string()
}

pub fn events_response(events: &[Event]) -> String {
    json!({ "events": events }).to_string()
}

/// 快照中的文件夹视图：顶层字段 + 内联子项。
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct SnapshotSource {
    #[serde(flatten)]
    pub source: SourceView,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub children: Vec<FileView>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Snapshot {
    pub mode: Mode,
    pub extensions: Vec<String>,
    pub max_scan_threads: u32,
    #[serde(rename = "sort")]
    pub sort: SortState,
    pub sources: Vec<SnapshotSource>,
}
