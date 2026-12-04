//! 数据模型与对外视图。

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;

use serde::{Deserialize, Serialize};

use crate::filetypes::Category;
use crate::paths;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum SourceKind {
    #[default]
    Folder,
    File,
}

impl SourceKind {
    pub fn rank(self) -> u8 {
        match self {
            SourceKind::Folder => 0,
            SourceKind::File => 1,
        }
    }
}

/// 输入源状态。声明顺序即「状态」列排序权重。
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SourceStatus {
    Queued,
    Scanning,
    Added,
    Unsupported,
}

impl SourceStatus {
    pub fn rank(self) -> u8 {
        self as u8
    }
}

/// 「不支持」的原因（供 UI 做提示文案）。
/// 名称保持单词形式：C# 侧 `Enum.Parse(ignoreCase)` 不认识 serde 的 snake_case 下划线分隔。
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub enum UnsupportedDetail {
    NoMatch,
    Unreadable,
    Failed,
    ModeMismatch,
}

/// 文件夹下扫描到的一个文件。
#[derive(Clone, Debug)]
pub struct FileEntry {
    pub id: u64,
    pub name: String,
    pub path: String,
    /// 小写、无点
    pub ext: Option<String>,
    pub category: Category,
    pub added: bool,
    pub excluded: bool,
}

impl FileEntry {
    pub fn view(&self) -> FileView {
        FileView {
            id: self.id,
            name: self.name.clone(),
            path: self.path.clone(),
            ext: self.ext.clone(),
            category: self.category,
            added: self.added,
            excluded: self.excluded,
        }
    }
}

/// 顶层输入源：一个文件夹，或用户直接选中的一个文件。
#[derive(Debug)]
pub struct Source {
    pub id: u64,
    pub kind: SourceKind,
    pub name: String,
    pub path: String,
    /// 小写、无点
    pub ext: Option<String>,
    pub category: Category,
    pub status: SourceStatus,
    pub detail: Option<UnsupportedDetail>,
    /// 每次重新扫描 +1；worker 消息携带代际号，过期消息一律丢弃
    pub generation: u64,
    /// 仅在扫描线程存活期间为 `Some`
    pub cancel: Option<Arc<AtomicBool>>,
    pub children: Vec<FileEntry>,
    /// 插入序号，用于排序稳定
    pub seq: u64,
}

impl Source {
    /// 覆盖显示名（用于盘符根的「卷标 (C:)」）。
    pub fn set_name(&mut self, name: String) {
        self.name = name;
    }

    pub fn new(id: u64, kind: SourceKind, path: String, seq: u64) -> Self {
        let name = paths::file_name(&path).to_string();
        let ext = paths::split_extension(&name).map(str::to_lowercase);
        let category = match kind {
            SourceKind::Folder => Category::Folder,
            SourceKind::File => crate::filetypes::category_of(ext.as_deref()),
        };
        Self {
            id,
            kind,
            name,
            path,
            ext,
            category,
            status: SourceStatus::Queued,
            detail: None,
            generation: 0,
            cancel: None,
            children: Vec::new(),
            seq,
        }
    }

    /// 请求停止当前扫描线程（若存在）。
    pub fn request_cancel(&self) {
        if let Some(cancel) = &self.cancel {
            cancel.store(true, Ordering::Release);
        }
    }

    /// 是否还有已添加且未被排除的子项。
    pub fn has_live_children(&self) -> bool {
        self.children
            .iter()
            .any(|child| child.added && !child.excluded)
    }

    pub fn view(&self) -> SourceView {
        SourceView {
            id: self.id,
            kind: self.kind,
            name: self.name.clone(),
            path: self.path.clone(),
            ext: self.ext.clone(),
            category: self.category,
            status: self.status,
            detail: self.detail,
            generation: self.generation,
        }
    }
}

/// 顶层项的对外视图（不含子项；子项通过 `children_spliced` 事件或 snapshot 单独传递）。
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub struct SourceView {
    pub id: u64,
    pub kind: SourceKind,
    pub name: String,
    pub path: String,
    pub ext: Option<String>,
    pub category: Category,
    pub status: SourceStatus,
    pub detail: Option<UnsupportedDetail>,
    pub generation: u64,
}

/// 子项的对外视图。
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub struct FileView {
    pub id: u64,
    pub name: String,
    pub path: String,
    pub ext: Option<String>,
    pub category: Category,
    #[serde(default = "default_added")]
    pub added: bool,
    pub excluded: bool,
}

fn default_added() -> bool {
    true
}
