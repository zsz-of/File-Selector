//! 引擎集成测试：走公开 Rust API，验证排序、扫描、排除、重扫、并发上限、取消与结果清单。
//!
//! 临时目录在系统 temp 下创建（带进程号、时间戳与序号），测试结束尽力清理。

use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

use serde_json::{json, Value};

use file_selector_core::engine::Engine;
use file_selector_core::model::{
    FileView, SourceKind, SourceStatus, SourceView, UnsupportedDetail,
};
use file_selector_core::protocol::{Event, Mode, Options, Request, Snapshot};
use file_selector_core::sorting::{SortKey, SpliceOp};

fn temp_root() -> PathBuf {
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    let unique = format!(
        "fs-core-test-{}-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos(),
        COUNTER.fetch_add(1, Ordering::Relaxed)
    );
    let root = std::env::temp_dir().join(unique);
    fs::create_dir_all(&root).expect("create temp root");
    root
}

/// 按 `(相对目录, 文件数, 扩展名)` 建目录树；文件名 `item-<n>.<ext>`。
fn make_tree<S: AsRef<str>, E: AsRef<str>>(root: &Path, layout: &[(S, usize, E)]) {
    for (dir, count, ext) in layout {
        let dir_path = root.join(dir.as_ref());
        fs::create_dir_all(&dir_path).expect("create dir");
        for n in 0..*count {
            fs::write(dir_path.join(format!("item-{n}.{}", ext.as_ref())), b"x")
                .expect("write file");
        }
    }
}

/// `count` 个目录 `d0..d{n-1}`，每个 `files` 个文件。
fn wide_layout(count: usize, files: usize) -> Vec<(String, usize, &'static str)> {
    (0..count)
        .map(|i| (format!("d{i}"), files, "jpg"))
        .collect()
}

fn cleanup(root: &Path) {
    let _ = fs::remove_dir_all(root);
}

fn options(mode: Mode, extensions: &[&str], threads: u32) -> Options {
    Options {
        mode,
        extensions: extensions.iter().map(|e| e.to_string()).collect(),
        max_scan_threads: threads,
    }
}

fn text(path: &Path) -> String {
    path.to_string_lossy().to_string()
}

/// 持续回放事件直到引擎空闲，并回放最后一批事件；返回是否在超时前空闲。
fn drain(engine: &Engine, model: &mut Model, timeout: Duration) -> bool {
    let deadline = Instant::now() + timeout;
    let idle = loop {
        model.apply(&engine.poll(Duration::from_millis(50)));
        if engine.call(Request::WaitIdle { timeout_ms: 100 }).unwrap()["idle"] == json!(true) {
            break true;
        }
        if Instant::now() > deadline {
            break false;
        }
    };
    model.apply(&engine.poll(Duration::ZERO));
    idle
}

/// 把事件回放到纯内存模型，模拟 UI 层的应用逻辑。
#[derive(Default)]
struct Model {
    sources: Vec<SourceView>,
    children: HashMap<u64, Vec<FileView>>,
    max_concurrent_scans: usize,
    /// 回放过程中出现过的文件夹状态序列
    status_log: Vec<SourceStatus>,
}

impl Model {
    fn apply(&mut self, events: &[Event]) {
        for event in events {
            match event {
                Event::SourcesSpliced { ops, items } => splice(&mut self.sources, ops, items),
                Event::SourcesChanged { index, item } => {
                    self.sources[*index] = item.clone();
                    if item.kind == SourceKind::Folder {
                        self.status_log.push(item.status);
                    }
                    let scanning = self
                        .sources
                        .iter()
                        .filter(|s| s.status == SourceStatus::Scanning)
                        .count();
                    self.max_concurrent_scans = self.max_concurrent_scans.max(scanning);
                }
                Event::ChildrenSpliced { source, ops, items } => {
                    splice(self.children.entry(*source).or_default(), ops, items);
                }
            }
        }
    }

    fn source(&self, name: &str) -> &SourceView {
        self.sources
            .iter()
            .find(|s| s.name == name)
            .unwrap_or_else(|| panic!("source {name} missing"))
    }

    fn names(&self) -> Vec<String> {
        self.sources.iter().map(|s| s.name.clone()).collect()
    }

    fn child_names(&self, name: &str) -> Vec<String> {
        self.children[&self.source(name).id]
            .iter()
            .map(|c| c.name.clone())
            .collect()
    }

    fn status(&self, name: &str) -> SourceStatus {
        self.source(name).status
    }

    /// 回放结果必须与内核快照完全一致。
    fn assert_matches_snapshot(&self, engine: &Engine) {
        let snapshot: Snapshot =
            serde_json::from_value(engine.call(Request::Snapshot).unwrap()).unwrap();
        assert_eq!(self.sources.len(), snapshot.sources.len(), "source count");
        for (replayed, actual) in self.sources.iter().zip(&snapshot.sources) {
            assert_eq!(replayed, &actual.source, "source view mismatch");
            assert_eq!(
                self.children
                    .get(&replayed.id)
                    .map(Vec::as_slice)
                    .unwrap_or(&[]),
                actual.children.as_slice(),
                "children of {}",
                replayed.name
            );
        }
    }
}

fn splice<T: Clone>(list: &mut Vec<T>, ops: &[SpliceOp], items: &[T]) {
    let mut next = items.iter();
    for op in ops {
        list.drain(op.index..op.index + op.remove);
        for offset in 0..op.insert {
            list.insert(
                op.index + offset,
                next.next().expect("enough items").clone(),
            );
        }
    }
    assert!(next.next().is_none(), "all items consumed");
}

fn add(engine: &Engine, kind: SourceKind, paths: &[PathBuf]) -> Value {
    engine
        .call(Request::AddPaths {
            paths: paths.iter().map(|p| text(p)).collect(),
            kind,
        })
        .unwrap()
}

fn set_sort(engine: &Engine, key: SortKey, descending: bool) {
    engine.call(Request::SetSort { key, descending }).unwrap();
}

fn result_names(engine: &Engine) -> Vec<String> {
    let result = engine.call(Request::GetResult).unwrap();
    result["items"]
        .as_array()
        .unwrap()
        .iter()
        .map(|p| p.as_str().unwrap().rsplit('\\').next().unwrap().to_string())
        .collect()
}

#[test]
fn scans_recursively_and_sorts_naturally() {
    let root = temp_root();
    make_tree(
        &root,
        &[("a", 12, "jpg"), ("a/b", 3, "png"), ("a/c", 2, "txt")],
    );
    let engine = Engine::new(options(Mode::Files, &["jpg", "png"], 2));
    let mut model = Model::default();
    add(&engine, SourceKind::Folder, &[root.join("a")]);
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    assert_eq!(model.status("a"), SourceStatus::Added);
    let names = model.child_names("a");
    // 自然数排序逐段比较；不匹配的 txt 也保留在自然序位置。
    let mut expected: Vec<String> = (0..2)
        .flat_map(|n| {
            [
                format!("item-{n}.jpg"),
                format!("item-{n}.png"),
                format!("item-{n}.txt"),
            ]
        })
        .collect();
    expected.extend(["item-2.jpg".to_string(), "item-2.png".to_string()]);
    expected.extend((3..12).map(|n| format!("item-{n}.jpg")));
    assert_eq!(names, expected, "17 个文件按自然数顺序交错排列");
    assert_eq!(
        model.children[&model.source("a").id]
            .iter()
            .filter(|child| !child.added)
            .map(|child| child.name.as_str())
            .collect::<Vec<_>>(),
        ["item-0.txt", "item-1.txt"]
    );
    assert_eq!(
        result_names(&engine),
        names
            .iter()
            .filter(|name| !name.ends_with(".txt"))
            .cloned()
            .collect::<Vec<_>>(),
        "结果顺序与显示顺序一致，但不支持项不传递"
    );
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn folders_first_and_duplicates_ignored() {
    let root = temp_root();
    make_tree(&root, &[("b-folder", 1, "jpg"), ("a-folder", 1, "jpg")]);
    for name in ["10.jpg", "2.jpg", "1.jpg"] {
        fs::write(root.join(name), b"x").unwrap();
    }
    let engine = Engine::new(options(Mode::Files, &[], 2));
    let mut model = Model::default();
    add(
        &engine,
        SourceKind::File,
        &[root.join("10.jpg"), root.join("2.jpg"), root.join("1.jpg")],
    );
    add(
        &engine,
        SourceKind::Folder,
        &[root.join("b-folder"), root.join("a-folder")],
    );
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    assert_eq!(
        model.names(),
        ["a-folder", "b-folder", "1.jpg", "2.jpg", "10.jpg"]
    );
    // 大小写 / 正斜杠 / 尾斜杠不同也算重复；空白路径被拒绝
    let again = add(
        &engine,
        SourceKind::File,
        &[
            root.join("A-FOLDER/"),
            root.join("1.jpg").to_string_lossy().to_uppercase().into(),
            "   ".into(),
        ],
    );
    assert_eq!(again["added"], json!(0));
    assert_eq!(again["duplicates"], json!(2));
    assert_eq!(again["rejected"], json!(1));
    assert_eq!(model.names().len(), 5);
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn unsupported_files_stay_visible_but_are_not_delivered() {
    let root = temp_root();
    for name in ["pic.jpg", "note.txt"] {
        fs::write(root.join(name), b"x").unwrap();
    }
    make_tree(&root, &[("empty", 1, "txt")]);
    let engine = Engine::new(options(Mode::Files, &["jpg"], 2));
    let mut model = Model::default();
    add(
        &engine,
        SourceKind::File,
        &[root.join("pic.jpg"), root.join("note.txt")],
    );
    add(
        &engine,
        SourceKind::Folder,
        &[root.join("empty"), root.join("does-not-exist")],
    );
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    assert_eq!(
        model.names(),
        ["does-not-exist", "empty", "note.txt", "pic.jpg"]
    );
    assert_eq!(model.status("pic.jpg"), SourceStatus::Added);
    assert_eq!(model.status("note.txt"), SourceStatus::Unsupported);
    assert_eq!(
        model.source("note.txt").detail,
        Some(UnsupportedDetail::NoMatch)
    );
    assert_eq!(
        model.status("empty"),
        SourceStatus::Unsupported,
        "0 个匹配 = 不支持"
    );
    assert_eq!(
        model.source("empty").detail,
        Some(UnsupportedDetail::NoMatch)
    );
    assert_eq!(model.status("does-not-exist"), SourceStatus::Unsupported);
    assert_eq!(
        model.source("does-not-exist").detail,
        Some(UnsupportedDetail::Unreadable)
    );
    assert_eq!(
        model.children[&model.source("empty").id]
            .iter()
            .map(|child| (child.name.as_str(), child.added))
            .collect::<Vec<_>>(),
        [("item-0.txt", false)],
        "零匹配目录仍显示不支持子项"
    );
    assert_eq!(result_names(&engine), ["pic.jpg"]);
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn exclude_keeps_children_positions_and_removes_empty_folder() {
    let root = temp_root();
    make_tree(&root, &[("f", 4, "jpg")]);
    let engine = Engine::new(options(Mode::Files, &["jpg"], 2));
    let mut model = Model::default();
    add(&engine, SourceKind::Folder, &[root.join("f")]);
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    let source = model.source("f").id;
    let pick = |model: &Model, name: &str| {
        model.children[&source]
            .iter()
            .find(|c| c.name == name)
            .unwrap()
            .id
    };
    let excluded = engine
        .call(Request::Exclude {
            source,
            ids: vec![pick(&model, "item-2.jpg")],
        })
        .unwrap();
    assert_eq!(excluded["excluded"], json!(1));
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(
        model.child_names("f"),
        ["item-0.jpg", "item-1.jpg", "item-2.jpg", "item-3.jpg"]
    );
    assert!(model.children[&source][2].excluded);
    assert_eq!(model.status("f"), SourceStatus::Added);
    assert_eq!(
        result_names(&engine),
        ["item-0.jpg", "item-1.jpg", "item-3.jpg"],
        "排除项不传递"
    );
    model.assert_matches_snapshot(&engine);

    // 全部排除 → 文件夹整体移除
    let rest: Vec<u64> = model.children[&source]
        .iter()
        .filter(|c| !c.excluded)
        .map(|c| c.id)
        .collect();
    engine.call(Request::Exclude { source, ids: rest }).unwrap();
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert!(model.sources.is_empty(), "全部子项排除后文件夹移除");
    assert!(engine.call(Request::GetResult).unwrap()["count"] == json!(0));
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn include_restores_excluded_children_in_order() {
    let root = temp_root();
    make_tree(&root, &[("f", 4, "jpg")]);
    let engine = Engine::new(options(Mode::Files, &["jpg"], 2));
    let mut model = Model::default();
    add(&engine, SourceKind::Folder, &[root.join("f")]);
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    let source = model.source("f").id;
    let pick = |model: &Model, name: &str| {
        model.children[&source]
            .iter()
            .find(|c| c.name == name)
            .unwrap()
            .id
    };
    let restorable = pick(&model, "item-2.jpg");
    engine
        .call(Request::Exclude {
            source,
            ids: vec![restorable],
        })
        .unwrap();
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(
        model.child_names("f"),
        ["item-0.jpg", "item-1.jpg", "item-2.jpg", "item-3.jpg"]
    );

    let restored = engine
        .call(Request::Include {
            source,
            ids: vec![restorable],
        })
        .unwrap();
    assert_eq!(restored["included"], json!(1));
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(
        model.child_names("f"),
        ["item-0.jpg", "item-1.jpg", "item-2.jpg", "item-3.jpg"],
        "还原后回到自然序位置"
    );
    assert!(model.children[&source].iter().all(|c| !c.excluded));
    assert_eq!(result_names(&engine).len(), 4, "还原项重新传递");
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn include_rejects_unknown_source_and_files() {
    let root = temp_root();
    make_tree(&root, &[("a.jpg", 1, "")]);
    let engine = Engine::new(options(Mode::Files, &["jpg"], 2));
    let mut model = Model::default();
    add(&engine, SourceKind::File, &[root.join("a.jpg")]);
    model.apply(&engine.poll(Duration::from_millis(100)));
    let file = model.source("a.jpg").id;
    assert!(
        engine
            .call(Request::Include {
                source: file,
                ids: vec![1],
            })
            .is_err(),
        "文件源没有子项可还原"
    );
    assert!(
        engine
            .call(Request::Include {
                source: 999,
                ids: vec![1],
            })
            .is_err(),
        "未知源"
    );
    cleanup(&root);
}

#[test]
fn rescan_clears_exclusions_and_queues_at_the_end() {
    let root = temp_root();
    make_tree(&root, &[("f1", 3, "jpg"), ("f2", 3, "jpg")]);
    let engine = Engine::new(options(Mode::Files, &["jpg"], 1));
    let mut model = Model::default();
    add(
        &engine,
        SourceKind::Folder,
        &[root.join("f1"), root.join("f2")],
    );
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    let source = model.source("f1").id;
    let ids: Vec<u64> = model.children[&source].iter().map(|c| c.id).collect();
    engine
        .call(Request::Exclude {
            source,
            ids: ids[..2].to_vec(),
        })
        .unwrap();
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(model.child_names("f1").len(), 3);

    model.status_log.clear();
    let scheduled = engine.call(Request::Rescan { ids: vec![source] }).unwrap();
    assert_eq!(scheduled["scheduled"], json!(1));
    // 重新扫描时子项立即清空
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert!(
        model.children.get(&source).is_none_or(Vec::is_empty),
        "重扫先清空子项"
    );
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    let names = model.child_names("f1");
    assert_eq!(names.len(), 3, "旧排除项失效");
    assert!(model.children[&source].iter().all(|c| !c.excluded));
    let log = &model.status_log;
    assert_eq!(
        log.first(),
        Some(&SourceStatus::Queued),
        "重扫先进入等待：{log:?}"
    );
    assert!(log.contains(&SourceStatus::Scanning), "再开始扫描：{log:?}");
    assert_eq!(
        log.last(),
        Some(&SourceStatus::Added),
        "最后回到已添加：{log:?}"
    );
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn direct_files_follow_normalized_extensions_and_empty_means_unrestricted() {
    let root = temp_root();
    for name in ["A.JPG", "note.txt", "noext"] {
        fs::write(root.join(name), b"x").unwrap();
    }
    let engine = Engine::new(options(Mode::Files, &[".JPG"], 2));
    let mut model = Model::default();
    let response = add(
        &engine,
        SourceKind::File,
        &[
            root.join("A.JPG"),
            root.join("note.txt"),
            root.join("noext"),
        ],
    );
    assert_eq!(response["added"], json!(3));
    assert_eq!(response["rejected"], json!(0));
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(model.status("A.JPG"), SourceStatus::Added);
    assert_eq!(model.status("note.txt"), SourceStatus::Unsupported);
    assert_eq!(model.status("noext"), SourceStatus::Unsupported);
    assert_eq!(result_names(&engine), ["A.JPG"]);

    engine
        .call(Request::SetExtensions {
            extensions: Vec::new(),
        })
        .unwrap();
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert!(model
        .sources
        .iter()
        .all(|source| source.status == SourceStatus::Added));
    assert_eq!(result_names(&engine), ["A.JPG", "noext", "note.txt"]);
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn exclude_include_and_sort_preserve_child_positions() {
    let root = temp_root();
    for name in ["a.jpg", "b.txt", "c.jpg", "d.txt"] {
        fs::write(root.join(name), b"x").unwrap();
    }
    let engine = Engine::new(options(Mode::Files, &["jpg"], 2));
    let mut model = Model::default();
    add(&engine, SourceKind::Folder, std::slice::from_ref(&root));
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    let source = model
        .source(&root.file_name().unwrap().to_string_lossy())
        .id;
    let children = model.children[&source].clone();
    let excluded_ids: Vec<u64> = children
        .iter()
        .filter(|child| child.name == "a.jpg")
        .map(|child| child.id)
        .collect();
    engine
        .call(Request::Exclude {
            source,
            ids: excluded_ids.clone(),
        })
        .unwrap();
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(
        model.child_names(&root.file_name().unwrap().to_string_lossy()),
        ["a.jpg", "b.txt", "c.jpg", "d.txt"]
    );
    assert!(model.children[&source][0].excluded);
    assert!(!model.children[&source][2].excluded);

    set_sort(&engine, SortKey::Name, true);
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(
        model.child_names(&root.file_name().unwrap().to_string_lossy()),
        ["d.txt", "c.jpg", "b.txt", "a.jpg"]
    );
    engine
        .call(Request::Include {
            source,
            ids: excluded_ids,
        })
        .unwrap();
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(
        model.child_names(&root.file_name().unwrap().to_string_lossy()),
        ["d.txt", "c.jpg", "b.txt", "a.jpg"]
    );
    assert!(model.children[&source].iter().all(|child| !child.excluded));
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn rescan_restores_natural_order_and_unsupported_children() {
    let root = temp_root();
    for name in ["item-10.jpg", "item-2.txt", "item-1.jpg"] {
        fs::write(root.join(name), b"x").unwrap();
    }
    let engine = Engine::new(options(Mode::Files, &["jpg"], 2));
    let mut model = Model::default();
    add(&engine, SourceKind::Folder, std::slice::from_ref(&root));
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    let name = root.file_name().unwrap().to_string_lossy().into_owned();
    let source = model.source(&name).id;
    assert_eq!(
        model.child_names(&name),
        ["item-1.jpg", "item-2.txt", "item-10.jpg"]
    );
    engine
        .call(Request::Exclude {
            source,
            ids: vec![model.children[&source][0].id],
        })
        .unwrap();
    model.apply(&engine.poll(Duration::from_millis(100)));
    engine.call(Request::Rescan { ids: vec![source] }).unwrap();
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    assert_eq!(
        model.child_names(&name),
        ["item-1.jpg", "item-2.txt", "item-10.jpg"]
    );
    let children = &model.children[&source];
    assert!(children.iter().all(|child| !child.excluded));
    assert_eq!(
        children.iter().map(|child| child.added).collect::<Vec<_>>(),
        [true, false, true]
    );
    assert_eq!(result_names(&engine), ["item-1.jpg", "item-10.jpg"]);
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn scan_batches_keep_natural_order_and_unsupported_items() {
    let root = temp_root();
    for n in 0..600 {
        for ext in ["jpg", "txt"] {
            fs::write(root.join(format!("item-{n}.{ext}")), b"x").unwrap();
        }
    }
    let engine = Engine::new(options(Mode::Files, &["jpg"], 2));
    let mut model = Model::default();
    add(&engine, SourceKind::Folder, std::slice::from_ref(&root));
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    let name = root.file_name().unwrap().to_string_lossy().into_owned();
    let expected: Vec<String> = (0..600)
        .flat_map(|n| [format!("item-{n}.jpg"), format!("item-{n}.txt")])
        .collect();
    assert_eq!(model.child_names(&name), expected);
    let result = engine.call(Request::GetResult).unwrap();
    assert_eq!(result["count"], json!(600));
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn file_view_defaults_missing_added_to_true() {
    let view: FileView = serde_json::from_value(json!({
        "id": 1,
        "name": "a.jpg",
        "path": "a.jpg",
        "ext": "jpg",
        "category": "image",
        "excluded": false
    }))
    .unwrap();
    assert!(view.added);
}

#[test]
fn concurrency_is_capped_by_max_scan_threads() {
    let root = temp_root();
    make_tree(&root, &wide_layout(6, 400));
    let engine = Engine::new(options(Mode::Files, &["jpg"], 2));
    let mut model = Model::default();
    let folders: Vec<PathBuf> = (0..6).map(|i| root.join(format!("d{i}"))).collect();
    add(&engine, SourceKind::Folder, &folders);
    assert!(drain(&engine, &mut model, Duration::from_secs(60)));
    assert_eq!(model.max_concurrent_scans, 2, "同时最多 2 个文件夹在扫描");
    assert!(model
        .sources
        .iter()
        .all(|s| s.status == SourceStatus::Added));
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn removing_a_folder_stops_its_scan_promptly() {
    let root = temp_root();
    make_tree(&root, &wide_layout(30, 200));
    let engine = Engine::new(options(Mode::Files, &["jpg"], 1));
    let mut model = Model::default();
    add(&engine, SourceKind::Folder, &[root.join("d0")]);
    model.apply(&engine.poll(Duration::from_millis(100)));
    let source = model.source("d0").id;
    let removed = engine.call(Request::Remove { ids: vec![source] }).unwrap();
    assert_eq!(removed["removed"], json!(1));
    assert!(
        drain(&engine, &mut model, Duration::from_secs(10)),
        "取消后引擎应很快空闲"
    );
    assert!(model.sources.is_empty());
    assert!(
        model.children.get(&source).is_none_or(Vec::is_empty),
        "移除后不再收到该文件夹的子项"
    );
    drop(engine);
    cleanup(&root);
}

#[test]
fn folder_mode_delivers_folders_without_scanning_when_unrestricted() {
    let root = temp_root();
    make_tree(&root, &[("f", 3, "jpg")]);
    let engine = Engine::new(options(Mode::Folders, &[], 2));
    let mut model = Model::default();
    add(&engine, SourceKind::Folder, &[root.join("f")]);
    add(
        &engine,
        SourceKind::File,
        &[root.join("f").join("item-0.jpg")],
    );
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    assert_eq!(
        model.names(),
        ["f", "item-0.jpg"],
        "文件夹模式保留直接文件为不支持项"
    );
    assert_eq!(model.status("item-0.jpg"), SourceStatus::Unsupported);
    assert_eq!(
        model.source("item-0.jpg").detail,
        Some(UnsupportedDetail::ModeMismatch)
    );
    assert_eq!(model.status("f"), SourceStatus::Added, "未给扩展名不扫描");
    assert!(model
        .children
        .get(&model.source("f").id)
        .is_none_or(Vec::is_empty));
    assert_eq!(
        engine.call(Request::GetResult).unwrap()["items"][0],
        json!(text(&root.join("f")))
    );
    drop(engine);
    cleanup(&root);
}

#[test]
fn folder_mode_with_extensions_still_delivers_folders_without_scanning() {
    let root = temp_root();
    make_tree(&root, &[("f", 3, "jpg")]);
    // 扩展名非空也不应触发文件夹模式的扫描预览。
    let engine = Engine::new(options(Mode::Folders, &["jpg"], 2));
    let mut model = Model::default();
    add(&engine, SourceKind::Folder, &[root.join("f")]);
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    assert_eq!(model.status("f"), SourceStatus::Added);
    assert!(model
        .children
        .get(&model.source("f").id)
        .is_none_or(Vec::is_empty));
    assert_eq!(
        engine.call(Request::GetResult).unwrap()["items"][0],
        json!(text(&root.join("f")))
    );
    // 运行中修改扩展名同样不应让文件夹进入扫描。
    engine
        .call(Request::SetExtensions {
            extensions: vec!["png".to_string()],
        })
        .unwrap();
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    assert_eq!(model.status("f"), SourceStatus::Added);
    drop(engine);
    cleanup(&root);
}

#[test]
fn sort_toggles_keep_folders_first_without_privileging_excluded() {
    let root = temp_root();
    make_tree(&root, &[("b", 2, "jpg"), ("a", 2, "png")]);
    fs::write(root.join("z.jpg"), b"x").unwrap();
    fs::write(root.join("y.png"), b"x").unwrap();
    let engine = Engine::new(options(Mode::Files, &["jpg", "png"], 2));
    let mut model = Model::default();
    add(
        &engine,
        SourceKind::Folder,
        &[root.join("b"), root.join("a")],
    );
    add(
        &engine,
        SourceKind::File,
        &[root.join("z.jpg"), root.join("y.png")],
    );
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    let source = model.source("a").id;
    engine
        .call(Request::Exclude {
            source,
            ids: vec![model.children[&source][0].id],
        })
        .unwrap();
    model.apply(&engine.poll(Duration::from_millis(100)));

    set_sort(&engine, SortKey::Name, true);
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(
        model.names(),
        ["b", "a", "z.jpg", "y.png"],
        "倒序仍文件夹在前"
    );
    assert_eq!(model.child_names("b"), ["item-1.jpg", "item-0.jpg"]);
    assert_eq!(
        model.child_names("a"),
        ["item-1.png", "item-0.png"],
        "排除项倒序后仍按名称排序"
    );
    assert!(model.children[&source][1].excluded);

    set_sort(&engine, SortKey::Type, false);
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(
        model.names(),
        ["a", "b", "z.jpg", "y.png"],
        "按类型：同为图片时扩展名 jpg 在 png 之前"
    );
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}

#[test]
fn status_sort_follows_lifecycle_order() {
    let root = temp_root();
    make_tree(&root, &[("f", 1, "jpg")]);
    let engine = Engine::new(options(Mode::Files, &["jpg"], 1));
    let mut model = Model::default();
    // 未扫描的文件夹
    let queued = root.join("pending");
    fs::create_dir_all(&queued).unwrap();
    add(&engine, SourceKind::Folder, &[root.join("f"), queued]);
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert_eq!(model.names(), ["f", "pending"]);
    set_sort(&engine, SortKey::Status, false);
    model.apply(&engine.poll(Duration::from_millis(100)));
    assert!(drain(&engine, &mut model, Duration::from_secs(30)));
    assert_eq!(
        model.names(),
        ["pending", "f"],
        "扫描中 / 等待中排在已添加之前"
    );
    model.assert_matches_snapshot(&engine);
    cleanup(&root);
}
