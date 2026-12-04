//! 目录遍历。扫描线程只做一件事：找出扩展名匹配的文件并分批发送；不读写任何共享模型。
//!
//! 安全约定：
//! - 不跟随重解析点（符号链接 / Junction），避免目录成环；
//! - 文件名不是合法 UTF-16（`to_str` 失败）的条目跳过；
//! - 每 256 个目录项检查一次取消标志；发送阻塞时也会检查。

use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::SyncSender;
use std::sync::Arc;
use std::thread;
use std::time::Duration;

use crate::filetypes::{category_of, Category, ExtensionSet};
use crate::paths::split_extension;

/// 每批发送的文件数。批越大 UI 越新越快，批越小 UI 越平滑；500 兼顾两者。
pub const BATCH_SIZE: usize = 500;
const CANCEL_CHECK_INTERVAL: u32 = 256;
/// worker → 引擎 的消息通道容量（批数）。UI 停止轮询时 worker 最多积压这么多批后等待。
pub const CHANNEL_CAPACITY: usize = 64;

pub struct FoundFile {
    pub name: String,
    /// 小写、无点
    pub ext: Option<String>,
    pub path: String,
    pub category: Category,
    pub added: bool,
}

pub enum Outcome {
    Done { matched: usize, unreadable: usize },
    RootUnreadable,
    Cancelled,
}

pub enum WorkerMessage {
    Batch {
        source: u64,
        generation: u64,
        files: Vec<FoundFile>,
    },
    Finished {
        source: u64,
        generation: u64,
        outcome: Outcome,
    },
}

/// 一次扫描任务的全部输入（按值移入线程，线程结束后全部释放）。
pub struct ScanJob {
    pub source_id: u64,
    pub generation: u64,
    pub root: PathBuf,
    pub allowed: ExtensionSet,
    pub cancel: Arc<AtomicBool>,
    pub tx: SyncSender<WorkerMessage>,
}

impl ScanJob {
    fn is_cancelled(&self) -> bool {
        self.cancel.load(Ordering::Acquire)
    }
}

/// 执行扫描。返回值由调用方通过 `Finished` 消息回传引擎。
pub fn scan(job: &ScanJob) -> Outcome {
    let mut stack: Vec<PathBuf> = vec![job.root.clone()];
    let mut batch: Vec<FoundFile> = Vec::with_capacity(BATCH_SIZE);
    let (mut matched, mut unreadable, mut seen, mut is_root) = (0usize, 0usize, 0u32, true);

    while let Some(dir) = stack.pop() {
        if job.is_cancelled() {
            return Outcome::Cancelled;
        }
        let entries = match fs::read_dir(&dir) {
            Ok(entries) => entries,
            Err(_) => {
                if is_root {
                    return Outcome::RootUnreadable;
                }
                unreadable += 1;
                continue;
            }
        };
        is_root = false;

        for entry in entries {
            seen = seen.wrapping_add(1);
            if seen % CANCEL_CHECK_INTERVAL == 0 && job.is_cancelled() {
                return Outcome::Cancelled;
            }
            let Ok(entry) = entry else {
                unreadable += 1;
                continue;
            };
            let Ok(file_type) = entry.file_type() else {
                unreadable += 1;
                continue;
            };
            if file_type.is_dir() {
                stack.push(entry.path());
                continue;
            }
            // 符号链接 / Junction / 其它重解析点既不是目录也不是普通文件，直接跳过
            if !file_type.is_file() {
                continue;
            }
            let name = entry.file_name();
            let Some(name) = name.to_str() else {
                continue;
            };
            let ext = split_extension(name).map(str::to_lowercase);
            let added = job.allowed.matches(ext.as_deref());
            let full_path = entry.path();
            let Some(path) = full_path.to_str() else {
                continue;
            };
            if added {
                matched += 1;
            }
            batch.push(FoundFile {
                name: name.to_string(),
                path: path.to_string(),
                category: category_of(ext.as_deref()),
                ext,
                added,
            });
            if batch.len() >= BATCH_SIZE && !send(job, &mut batch) {
                return Outcome::Cancelled;
            }
        }
    }
    send(job, &mut batch);
    Outcome::Done {
        matched,
        unreadable,
    }
}

/// 阻塞发送一批文件；通道满时每 1ms 检查一次取消。返回 `false` 表示已取消。
fn send(job: &ScanJob, batch: &mut Vec<FoundFile>) -> bool {
    if batch.is_empty() {
        return true;
    }
    let message = WorkerMessage::Batch {
        source: job.source_id,
        generation: job.generation,
        files: std::mem::take(batch),
    };
    send_blocking(&job.tx, message, &job.cancel)
}

pub fn send_blocking(
    tx: &SyncSender<WorkerMessage>,
    message: WorkerMessage,
    cancel: &AtomicBool,
) -> bool {
    let mut pending = Some(message);
    loop {
        match tx.try_send(pending.take().unwrap()) {
            Ok(()) => return true,
            Err(std::sync::mpsc::TrySendError::Full(returned)) => {
                pending = Some(returned);
                if cancel.load(Ordering::Acquire) {
                    return false;
                }
                thread::sleep(Duration::from_millis(1));
            }
            Err(std::sync::mpsc::TrySendError::Disconnected(_)) => return false,
        }
    }
}
