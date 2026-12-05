//! 引擎：选择器的唯一事实源。
//!
//! 线程模型：
//! - 模型只在本模块持锁期间变更；扫描线程只发消息（`WorkerMessage`），从不读写模型。
//! - 每个文件夹扫描 = 一个线程；同时存活的扫描线程数 ≤ `max_scan_threads`。
//! - 取消靠「取消标志 + 代际号」：worker 消息携带发起扫描时的代际号，过期消息直接丢弃。
//! - `poll` 阻塞在唤醒条件变量上，不忙等；`wake` 用于关闭时唤醒。

use std::cmp::Ordering;
use std::collections::{HashMap, HashSet, VecDeque};
use std::path::PathBuf;
use std::sync::atomic::AtomicBool;
use std::sync::mpsc::{self, Receiver, SyncSender};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use serde_json::{json, Value};

use crate::filetypes::ExtensionSet;
use crate::model::{FileEntry, FileView, Source, SourceKind, SourceStatus, UnsupportedDetail};
use crate::paths;
use crate::protocol::{
    error_response, events_response, ok_response, CoreError, Event, Mode, Options, Request,
    Snapshot, SnapshotSource,
};
use crate::scanner::{
    scan, send_blocking, FoundFile, Outcome, ScanJob, WorkerMessage, CHANNEL_CAPACITY,
};
use crate::sorting::{cmp_children, cmp_sources, diff_ids, diff_insert_only, SortState, SpliceOp};

/// `wait_idle` 的单次最长等待，防止调用方传入超长超时。
const MAX_WAIT_IDLE: Duration = Duration::from_secs(60);

pub struct Engine {
    state: Mutex<EngineState>,
    rx: Mutex<Receiver<WorkerMessage>>,
    tx: SyncSender<WorkerMessage>,
    waker: Arc<Waker>,
}

/// worker 发完消息后 `notify`，`poll` 在 `sequence` 上等待；先锁再排水保证不丢唤醒。
struct Waker {
    sequence: Mutex<u64>,
    condvar: Condvar,
}

impl Waker {
    fn notify(&self) {
        let mut sequence = recover(self.sequence.lock());
        *sequence += 1;
        self.condvar.notify_all();
    }
}

struct EngineState {
    options: Options,
    allowed: ExtensionSet,
    sort: SortState,
    /// 顶层项的显示顺序（已排序）
    order: Vec<u64>,
    by_id: HashMap<u64, Source>,
    /// 规范化路径的去重键
    known_paths: HashSet<String>,
    /// 待扫描的文件夹 id（FIFO，重新扫描排到末尾）
    queue: VecDeque<u64>,
    threads: Vec<JoinHandle<()>>,
    /// 正在扫描（线程尚未回报结束）的文件夹数
    active: usize,
    next_id: u64,
    next_seq: u64,
    pending: Vec<Event>,
    shutdown: bool,
}

fn recover<T>(result: Result<T, PoisonError<T>>) -> T {
    result.unwrap_or_else(PoisonError::into_inner)
}

impl Engine {
    pub fn new(options: Options) -> Self {
        let options = options.normalized();
        let allowed = ExtensionSet::parse(&options.extensions);
        let (tx, rx) = mpsc::sync_channel(CHANNEL_CAPACITY);
        Self {
            state: Mutex::new(EngineState {
                options,
                allowed,
                sort: SortState::default(),
                order: Vec::new(),
                by_id: HashMap::new(),
                known_paths: HashSet::new(),
                queue: VecDeque::new(),
                threads: Vec::new(),
                active: 0,
                next_id: 1,
                next_seq: 1,
                pending: Vec::new(),
                shutdown: false,
            }),
            rx: Mutex::new(rx),
            tx,
            waker: Arc::new(Waker {
                sequence: Mutex::new(0),
                condvar: Condvar::new(),
            }),
        }
    }

    fn lock(&self) -> MutexGuard<'_, EngineState> {
        recover(self.state.lock())
    }

    /// 同步命令。内部先执行命令，再消费 worker 消息并补充启动排队中的扫描。
    pub fn call(&self, request: Request) -> Result<Value, CoreError> {
        if let Request::WaitIdle { timeout_ms } = request {
            let idle = self.wait_idle(Duration::from_millis(timeout_ms));
            return Ok(json!({ "idle": idle }));
        }
        let mut state = self.lock();
        if state.shutdown {
            return Err(CoreError::new("shutdown", "engine is shutting down"));
        }
        let result = state.dispatch(request);
        self.drain(&mut state);
        self.pump(&mut state);
        result
    }

    /// JSON 字符串入口（FFI 使用）：请求 → `{"ok":true,"data":..}` 或 `{"ok":false,"error":..}`。
    pub fn call_json(&self, request_json: &str) -> String {
        let request: Request = match serde_json::from_str(request_json) {
            Ok(request) => request,
            Err(error) => {
                return error_response(&CoreError::new("invalid_request", error.to_string()))
            }
        };
        match self.call(request) {
            Ok(data) => ok_response(data),
            Err(error) => error_response(&error),
        }
    }

    /// 取走增量事件；没有事件时最多阻塞 `timeout`。
    pub fn poll(&self, timeout: Duration) -> Vec<Event> {
        let deadline = Instant::now() + timeout;
        loop {
            let sequence = recover(self.waker.sequence.lock());
            let mut state = self.lock();
            self.drain(&mut state);
            self.pump(&mut state);
            if !state.pending.is_empty() || state.shutdown || Instant::now() >= deadline {
                return std::mem::take(&mut state.pending);
            }
            drop(state);
            let remaining = deadline.saturating_duration_since(Instant::now());
            let (sequence, _) = recover(self.waker.condvar.wait_timeout(sequence, remaining));
            drop(sequence);
        }
    }

    /// JSON 字符串入口（FFI 使用）：`{"events":[..]}`。
    pub fn poll_json(&self, timeout: Duration) -> String {
        events_response(&self.poll(timeout))
    }

    /// 等待队列清空且没有扫描在进行；返回是否在超时前达到空闲。
    pub fn wait_idle(&self, timeout: Duration) -> bool {
        let deadline = Instant::now() + timeout.min(MAX_WAIT_IDLE);
        loop {
            let sequence = recover(self.waker.sequence.lock());
            let mut state = self.lock();
            self.drain(&mut state);
            self.pump(&mut state);
            let idle = state.active == 0 && state.queue.is_empty();
            if idle || state.shutdown || Instant::now() >= deadline {
                return idle;
            }
            drop(state);
            let remaining = deadline.saturating_duration_since(Instant::now());
            let (sequence, _) = recover(self.waker.condvar.wait_timeout(sequence, remaining));
            drop(sequence);
        }
    }

    /// 唤醒阻塞中的 `poll`（关闭流程使用）。
    pub fn wake(&self) {
        self.waker.notify();
    }

    /// 消费 worker 消息并应用到模型（必须持锁调用）。
    fn drain(&self, state: &mut EngineState) {
        let rx = recover(self.rx.lock());
        while let Ok(message) = rx.try_recv() {
            match message {
                WorkerMessage::Batch {
                    source,
                    generation,
                    files,
                } => {
                    state.apply_batch(source, generation, files);
                }
                WorkerMessage::Finished {
                    source,
                    generation,
                    outcome,
                } => {
                    state.apply_finished(source, generation, outcome);
                }
            }
        }
    }

    /// 按并发上限启动排队中的扫描（必须持锁调用）。
    fn pump(&self, state: &mut EngineState) {
        state.threads.retain(|thread| !thread.is_finished());
        while state.active < state.options.max_scan_threads as usize {
            let Some(id) = state.queue.pop_front() else {
                break;
            };
            let Some(index) = state.index_of(id) else {
                continue;
            };
            let Some(source) = state.by_id.get_mut(&id) else {
                continue;
            };
            if source.status != SourceStatus::Queued {
                continue;
            }
            source.status = SourceStatus::Scanning;
            let view = source.view();
            state.emit(Event::SourcesChanged { index, item: view });
            state.active += 1;
            spawn_scan(state, id, self.tx.clone(), self.waker.clone());
        }
    }
}

fn spawn_scan(state: &mut EngineState, id: u64, tx: SyncSender<WorkerMessage>, waker: Arc<Waker>) {
    let allowed = state.allowed.clone();
    let job = state.by_id.get_mut(&id).map(|source| {
        let cancel = Arc::new(AtomicBool::new(false));
        source.cancel = Some(cancel.clone());
        ScanJob {
            source_id: id,
            generation: source.generation,
            root: PathBuf::from(&source.path),
            allowed,
            cancel,
            tx: tx.clone(),
        }
    });
    let Some(job) = job else {
        return;
    };
    let started = thread::Builder::new()
        .name(format!("fs-scan-{id}"))
        .spawn(move || {
            let (source, generation) = (job.source_id, job.generation);
            let finished = WorkerMessage::Finished {
                source,
                generation,
                outcome: scan(&job),
            };
            send_blocking(&tx, finished, &job.cancel);
            waker.notify();
        });
    match started {
        Ok(handle) => state.threads.push(handle),
        Err(_) => {
            // 线程创建失败：标记为不支持，不占用并发名额，也不无限重试。
            state.active -= 1;
            let source = state
                .by_id
                .get_mut(&id)
                .expect("source exists until removed");
            source.cancel = None;
            source.status = SourceStatus::Unsupported;
            source.detail = Some(UnsupportedDetail::Failed);
            let view = source.view();
            let index = state.index_of(id).unwrap_or(0);
            state.emit(Event::SourcesChanged { index, item: view });
        }
    }
}

/// 直接选中文件的判定：只看扩展名，不访问磁盘。
fn file_status(
    source: &Source,
    allowed: &ExtensionSet,
    mode: Mode,
) -> (SourceStatus, Option<UnsupportedDetail>) {
    if mode == Mode::Folders {
        return (
            SourceStatus::Unsupported,
            Some(UnsupportedDetail::ModeMismatch),
        );
    }
    if allowed.matches(source.ext.as_deref()) {
        (SourceStatus::Added, None)
    } else {
        (SourceStatus::Unsupported, Some(UnsupportedDetail::NoMatch))
    }
}

fn child_ids(children: &[FileEntry]) -> Vec<u64> {
    children.iter().map(|child| child.id).collect()
}

/// 合并「已排序的子项」与「新一批文件」：统一按当前排序规则归并，排除标记不参与排序。
fn merge_children(
    existing: Vec<FileEntry>,
    mut fresh: Vec<FileEntry>,
    sort: &SortState,
) -> Vec<FileEntry> {
    fresh.sort_by(|a, b| cmp_children(a, b, sort));
    let mut merged = Vec::with_capacity(existing.len() + fresh.len());
    let (mut live, mut fresh) = (
        existing.into_iter().peekable(),
        fresh.into_iter().peekable(),
    );
    loop {
        match (live.peek(), fresh.peek()) {
            (Some(left), Some(right)) => {
                let take_left = cmp_children(left, right, sort) != Ordering::Greater;
                merged.push(if take_left { live.next() } else { fresh.next() }.expect("peeked"));
            }
            (Some(_), None) => {
                merged.extend(live);
                break;
            }
            (None, _) => {
                merged.extend(fresh);
                break;
            }
        }
    }
    merged
}

impl EngineState {
    fn alloc_id(&mut self) -> u64 {
        let id = self.next_id;
        self.next_id += 1;
        id
    }

    fn index_of(&self, id: u64) -> Option<usize> {
        self.order.iter().position(|&candidate| candidate == id)
    }

    fn emit(&mut self, event: Event) {
        self.pending.push(event);
    }

    fn emit_order_change(&mut self, previous: &[u64]) {
        let (ops, inserted) = diff_ids(previous, &self.order, &HashSet::new());
        if ops.is_empty() {
            return;
        }
        let items = inserted
            .iter()
            .map(|&position| self.by_id[&self.order[position]].view())
            .collect();
        self.emit(Event::SourcesSpliced { ops, items });
    }

    /// 状态变化统一出口：改状态并发出 `sources_changed`。
    fn set_status(&mut self, id: u64, status: SourceStatus, detail: Option<UnsupportedDetail>) {
        let Some(index) = self.index_of(id) else {
            return;
        };
        let Some(source) = self.by_id.get_mut(&id) else {
            return;
        };
        source.status = status;
        source.detail = detail;
        let view = source.view();
        self.emit(Event::SourcesChanged { index, item: view });
    }

    fn dispatch(&mut self, request: Request) -> Result<Value, CoreError> {
        match request {
            Request::AddPaths { paths, kind } => {
                let (added, duplicates, rejected) = self.add_paths(paths, kind);
                Ok(json!({ "added": added, "duplicates": duplicates, "rejected": rejected }))
            }
            Request::Remove { ids } => Ok(json!({ "removed": self.remove_ids(&ids) })),
            Request::Exclude { source, ids } => {
                Ok(json!({ "excluded": self.exclude(source, ids)? }))
            }
            Request::Include { source, ids } => {
                Ok(json!({ "included": self.include(source, ids)? }))
            }
            Request::Rescan { ids } => Ok(json!({ "scheduled": self.rescan(&ids) })),
            Request::SetSort { key, descending } => {
                self.set_sort(SortState { key, descending });
                Ok(json!({ "sort": self.sort }))
            }
            Request::SetExtensions { extensions } => {
                let changed = self.set_extensions(&extensions);
                Ok(json!({ "changed": changed, "extensions": self.options.extensions }))
            }
            Request::SetMaxScanThreads { value } => {
                let value = normalize_max_scan_threads(value);
                self.options.max_scan_threads = value;
                Ok(json!({ "value": value }))
            }
            Request::GetResult => Ok(self.result()),
            Request::Snapshot => Ok(serde_json::to_value(self.snapshot()).unwrap_or(Value::Null)),
            Request::WaitIdle { .. } => Err(CoreError::new(
                "internal",
                "wait_idle handled by Engine::call",
            )),
        }
    }

    fn add_paths(&mut self, paths: Vec<String>, kind: SourceKind) -> (usize, usize, usize) {
        let previous = self.order.clone();
        let (mut added, mut duplicates, mut rejected) = (0usize, 0usize, 0usize);
        for raw in paths {
            let path = paths::normalize(&raw);
            if path.is_empty() {
                rejected += 1;
                continue;
            }
            let key = paths::dedupe_key(&path);
            if self.known_paths.contains(&key) {
                duplicates += 1;
                continue;
            }
            let mut source = Source::new(self.alloc_id(), kind, path, self.next_seq);
            // 盘符根没有「文件名」，用「卷标 + 盘符」作为显示名。
            if let Some(letter) = paths::drive_letter(&source.path) {
                let label = crate::drive::volume_label(letter);
                source.set_name(paths::drive_root_name(letter, label.as_deref()));
            }
            self.next_seq += 1;
            // 文件夹模式直接交付文件夹路径，扫描预览只在文件模式有意义。
            let needs_scan = kind == SourceKind::Folder
                && self.options.mode == Mode::Files
                && !self.allowed.is_empty();
            if needs_scan {
                self.queue.push_back(source.id);
            } else if kind == SourceKind::Folder {
                source.status = SourceStatus::Added;
            } else {
                let (status, detail) = file_status(&source, &self.allowed, self.options.mode);
                source.status = status;
                source.detail = detail;
            }
            self.known_paths.insert(key);
            self.order.push(source.id);
            self.by_id.insert(source.id, source);
            added += 1;
        }
        let mut order = std::mem::take(&mut self.order);
        let sort = self.sort;
        order.sort_by(|&a, &b| cmp_sources(&self.by_id[&a], &self.by_id[&b], &sort));
        self.order = order;
        self.emit_order_change(&previous);
        (added, duplicates, rejected)
    }

    /// 移除顶层项：文件夹会立即请求停止扫描，并整体从列表消失。
    fn remove_ids(&mut self, ids: &[u64]) -> usize {
        let previous = self.order.clone();
        let mut removed = 0usize;
        for &id in ids {
            let Some(source) = self.by_id.remove(&id) else {
                continue;
            };
            source.request_cancel();
            self.known_paths.remove(&paths::dedupe_key(&source.path));
            self.order.retain(|&candidate| candidate != id);
            self.queue.retain(|&candidate| candidate != id);
            removed += 1;
        }
        if removed > 0 {
            self.emit_order_change(&previous);
        }
        removed
    }

    /// 把子项标记为排除项，保持显示顺序；若文件夹已无有效子项且不在扫描中，则整个文件夹移除。
    fn exclude(&mut self, source: u64, ids: Vec<u64>) -> Result<usize, CoreError> {
        let targets: HashSet<u64> = ids.into_iter().collect();
        let (changed, live_after, scanning, ops, items) = {
            let Some(owner) = self.by_id.get_mut(&source) else {
                return Err(CoreError::new(
                    "source_not_found",
                    format!("source {source} not found"),
                ));
            };
            if owner.kind != SourceKind::Folder {
                return Err(CoreError::new(
                    "not_a_folder",
                    "only folder children can be excluded",
                ));
            }
            let previous = child_ids(&owner.children);
            let mut changed = 0usize;
            let mut changed_ids = HashSet::new();
            for child in &mut owner.children {
                if !child.excluded && targets.contains(&child.id) {
                    child.excluded = true;
                    changed_ids.insert(child.id);
                    changed += 1;
                }
            }
            if changed == 0 {
                return Ok(0);
            }
            let (ops, inserted) = diff_ids(&previous, &child_ids(&owner.children), &changed_ids);
            let items = inserted
                .iter()
                .map(|&position| owner.children[position].view())
                .collect();
            (
                changed,
                owner.has_live_children(),
                owner.status == SourceStatus::Scanning,
                ops,
                items,
            )
        };
        self.emit(Event::ChildrenSpliced { source, ops, items });
        if !live_after && !scanning {
            self.remove_ids(&[source]);
        }
        Ok(changed)
    }

    /// 把已排除的子项恢复为有效项，保持显示顺序。
    fn include(&mut self, source: u64, ids: Vec<u64>) -> Result<usize, CoreError> {
        let targets: HashSet<u64> = ids.into_iter().collect();
        let (changed, ops, items) = {
            let Some(owner) = self.by_id.get_mut(&source) else {
                return Err(CoreError::new(
                    "source_not_found",
                    format!("source {source} not found"),
                ));
            };
            if owner.kind != SourceKind::Folder {
                return Err(CoreError::new(
                    "not_a_folder",
                    "only folder children can be included",
                ));
            }
            let previous = child_ids(&owner.children);
            let mut changed = 0usize;
            let mut changed_ids = HashSet::new();
            for child in &mut owner.children {
                if child.excluded && targets.contains(&child.id) {
                    child.excluded = false;
                    changed_ids.insert(child.id);
                    changed += 1;
                }
            }
            if changed == 0 {
                return Ok(0);
            }
            let (ops, inserted) = diff_ids(&previous, &child_ids(&owner.children), &changed_ids);
            let items = inserted
                .iter()
                .map(|&position| owner.children[position].view())
                .collect();
            (changed, ops, items)
        };
        self.emit(Event::ChildrenSpliced { source, ops, items });
        Ok(changed)
    }

    /// 重新扫描：停止旧扫描、清空子项（旧排除项失效）、排到队列末尾。
    fn rescan(&mut self, ids: &[u64]) -> usize {
        if self.allowed.is_empty() || self.options.mode == Mode::Folders {
            return 0;
        }
        let mut scheduled = 0usize;
        for &id in ids {
            let Some(index) = self.index_of(id) else {
                continue;
            };
            let Some(source) = self.by_id.get_mut(&id) else {
                continue;
            };
            if source.kind != SourceKind::Folder {
                continue;
            }
            source.request_cancel();
            source.generation += 1;
            source.cancel = None;
            let removed = source.children.len();
            source.children.clear();
            source.status = SourceStatus::Queued;
            source.detail = None;
            let view = source.view();
            if removed > 0 {
                self.emit(Event::ChildrenSpliced {
                    source: id,
                    ops: vec![SpliceOp {
                        index: 0,
                        remove: removed,
                        insert: 0,
                    }],
                    items: Vec::new(),
                });
            }
            self.emit(Event::SourcesChanged { index, item: view });
            self.queue.retain(|&candidate| candidate != id);
            self.queue.push_back(id);
            scheduled += 1;
        }
        scheduled
    }

    fn set_sort(&mut self, next: SortState) {
        if next == self.sort {
            return;
        }
        self.sort = next;
        let sort = self.sort;
        let previous = self.order.clone();
        let mut order = std::mem::take(&mut self.order);
        order.sort_by(|&a, &b| cmp_sources(&self.by_id[&a], &self.by_id[&b], &sort));
        self.order = order;
        self.emit_order_change(&previous);
        for id in self.order.clone() {
            let Some(source) = self.by_id.get_mut(&id) else {
                continue;
            };
            if source.children.len() < 2 {
                continue;
            }
            let previous = child_ids(&source.children);
            source.children.sort_by(|a, b| cmp_children(a, b, &sort));
            let (ops, inserted) =
                diff_ids(&previous, &child_ids(&source.children), &HashSet::new());
            if ops.is_empty() {
                continue;
            }
            let items = inserted
                .iter()
                .map(|&position| source.children[position].view())
                .collect();
            self.emit(Event::ChildrenSpliced {
                source: id,
                ops,
                items,
            });
        }
    }

    /// 修改扩展名：文件项重新判定；文件模式下的文件夹重新扫描（清空后）。
    /// 文件夹模式下的文件夹保持「已添加」，不扫描、不受扩展名影响。
    fn set_extensions(&mut self, extensions: &[String]) -> bool {
        let allowed = ExtensionSet::parse(extensions);
        if allowed == self.allowed {
            return false;
        }
        self.allowed = allowed;
        self.options.extensions = self.allowed.to_sorted_vec();
        let allowed = self.allowed.clone();
        let indexed: Vec<(usize, u64)> = self.order.iter().copied().enumerate().collect();
        let mut to_rescan = Vec::new();
        for (index, id) in indexed {
            let Some(source) = self.by_id.get_mut(&id) else {
                continue;
            };
            match source.kind {
                SourceKind::File => {
                    let (status, detail) = file_status(source, &allowed, self.options.mode);
                    if source.status != status || source.detail != detail {
                        source.status = status;
                        source.detail = detail;
                        let view = source.view();
                        self.emit(Event::SourcesChanged { index, item: view });
                    }
                }
                SourceKind::Folder => to_rescan.push(id),
            }
        }
        if self.allowed.is_empty() || self.options.mode == Mode::Folders {
            for id in to_rescan {
                let (pending, had_no_match, splice) = {
                    let Some(source) = self.by_id.get_mut(&id) else {
                        continue;
                    };
                    let pending =
                        matches!(source.status, SourceStatus::Queued | SourceStatus::Scanning);
                    let had_no_match = source.detail == Some(UnsupportedDetail::NoMatch);
                    if pending {
                        source.request_cancel();
                        source.generation += 1;
                        source.cancel = None;
                    }
                    let previous = child_ids(&source.children);
                    let changed_ids: HashSet<u64> = source
                        .children
                        .iter()
                        .filter(|child| !child.added)
                        .map(|child| child.id)
                        .collect();
                    for child in &mut source.children {
                        child.added = true;
                    }
                    let splice = if changed_ids.is_empty() {
                        None
                    } else {
                        let (ops, inserted) =
                            diff_ids(&previous, &child_ids(&source.children), &changed_ids);
                        let items = inserted
                            .into_iter()
                            .map(|position| source.children[position].view())
                            .collect();
                        Some((ops, items))
                    };
                    (pending, had_no_match, splice)
                };
                if let Some((ops, items)) = splice {
                    self.emit(Event::ChildrenSpliced {
                        source: id,
                        ops,
                        items,
                    });
                }
                if pending || had_no_match {
                    self.set_status(id, SourceStatus::Added, None);
                }
            }
        } else {
            self.rescan(&to_rescan);
        }
        true
    }

    fn apply_batch(&mut self, source: u64, generation: u64, files: Vec<FoundFile>) {
        let is_current = self.by_id.get(&source).is_some_and(|owner| {
            owner.generation == generation && owner.status == SourceStatus::Scanning
        });
        if !is_current {
            return;
        }
        let fresh: Vec<FileEntry> = files
            .into_iter()
            .map(|file| FileEntry {
                id: self.alloc_id(),
                name: file.name,
                path: file.path,
                ext: file.ext,
                category: file.category,
                added: file.added,
                excluded: false,
            })
            .collect();
        let sort = self.sort;
        let Some(owner) = self.by_id.get_mut(&source) else {
            return;
        };
        let previous = child_ids(&owner.children);
        let merged = merge_children(std::mem::take(&mut owner.children), fresh, &sort);
        let (ops, inserted) = diff_insert_only(&previous, &child_ids(&merged));
        let items: Vec<FileView> = inserted
            .iter()
            .map(|&position| merged[position].view())
            .collect();
        owner.children = merged;
        if !ops.is_empty() {
            self.emit(Event::ChildrenSpliced { source, ops, items });
        }
    }

    fn apply_finished(&mut self, source: u64, generation: u64, outcome: Outcome) {
        self.active = self.active.saturating_sub(1);
        let live = {
            let Some(owner) = self.by_id.get_mut(&source) else {
                return;
            };
            if owner.generation != generation {
                return;
            }
            owner.cancel = None;
            owner.has_live_children()
        };
        match outcome {
            Outcome::Done { matched: 0, .. } => {
                self.set_status(
                    source,
                    SourceStatus::Unsupported,
                    Some(UnsupportedDetail::NoMatch),
                );
            }
            Outcome::Done { .. } if !live => {
                self.remove_ids(&[source]);
            }
            Outcome::Done { .. } => {
                self.set_status(source, SourceStatus::Added, None);
            }
            Outcome::RootUnreadable => {
                self.set_status(
                    source,
                    SourceStatus::Unsupported,
                    Some(UnsupportedDetail::Unreadable),
                );
            }
            Outcome::Cancelled => {
                // 取消必伴随移除或代际号递增；能走到这里说明是关闭流程，保持现状即可。
            }
        }
    }

    /// 传递给应用的清单：按当前显示顺序，跳过不支持项与排除项。
    fn result(&self) -> Value {
        let mut items: Vec<&str> = Vec::new();
        for &id in &self.order {
            let Some(source) = self.by_id.get(&id) else {
                continue;
            };
            if source.status != SourceStatus::Added {
                continue;
            }
            match (self.options.mode, source.kind) {
                (Mode::Files, SourceKind::Folder) => {
                    items.extend(
                        source
                            .children
                            .iter()
                            .filter(|child| child.added && !child.excluded)
                            .map(|child| child.path.as_str()),
                    );
                }
                (Mode::Files, SourceKind::File) | (Mode::Folders, SourceKind::Folder) => {
                    items.push(source.path.as_str());
                }
                (Mode::Folders, SourceKind::File) => {}
            }
        }
        json!({ "mode": self.options.mode, "count": items.len(), "items": items })
    }

    fn snapshot(&self) -> Snapshot {
        let sources = self
            .order
            .iter()
            .filter_map(|&id| self.by_id.get(&id))
            .map(|source| SnapshotSource {
                source: source.view(),
                children: source.children.iter().map(FileEntry::view).collect(),
            })
            .collect();
        Snapshot {
            mode: self.options.mode,
            extensions: self.options.extensions.clone(),
            max_scan_threads: self.options.max_scan_threads,
            sort: self.sort,
            sources,
        }
    }
}

/// 0 → 默认值；其余夹到 1..=32。
pub fn normalize_max_scan_threads(value: u32) -> u32 {
    if value == 0 {
        crate::protocol::DEFAULT_MAX_SCAN_THREADS
    } else {
        value.min(crate::protocol::MAX_SCAN_THREADS_LIMIT)
    }
}

impl Drop for Engine {
    fn drop(&mut self) {
        let threads = {
            let mut state = self.lock();
            state.shutdown = true;
            for source in state.by_id.values() {
                source.request_cancel();
            }
            std::mem::take(&mut state.threads)
        };
        for thread in threads {
            let _ = thread.join();
        }
    }
}
