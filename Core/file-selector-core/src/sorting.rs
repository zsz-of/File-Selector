//! 排序比较器与顺序 diff。
//!
//! 所有顺序变化都表达为 splice ops（`{index, remove, insert}`）：按序对「当前列表」应用，
//! `remove` 表示从 `index` 起移除的项数，`insert` 表示随后插入的项数（取自事件的 `items`）。

use std::cmp::Ordering;
use std::collections::{HashMap, HashSet};

use serde::{Deserialize, Serialize};

use crate::filetypes::Category;
use crate::model::{FileEntry, Source, SourceStatus};
use crate::natural::name_cmp;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum SortKey {
    #[default]
    Name,
    Type,
    Status,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct SortState {
    pub key: SortKey,
    pub descending: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct SpliceOp {
    pub index: usize,
    pub remove: usize,
    pub insert: usize,
}

/// 参与排序的最小接口：顶层项与子项共用同一套比较规则。
trait SortItem {
    fn name(&self) -> &str;
    fn ext(&self) -> Option<&str>;
    fn category(&self) -> Category;
    fn status_rank(&self) -> u8;
}

impl SortItem for Source {
    fn name(&self) -> &str {
        &self.name
    }
    fn ext(&self) -> Option<&str> {
        self.ext.as_deref()
    }
    fn category(&self) -> Category {
        self.category
    }
    fn status_rank(&self) -> u8 {
        self.status.rank()
    }
}

impl SortItem for FileEntry {
    fn name(&self) -> &str {
        &self.name
    }
    fn ext(&self) -> Option<&str> {
        self.ext.as_deref()
    }
    fn category(&self) -> Category {
        self.category
    }
    fn status_rank(&self) -> u8 {
        // 子项只有「已添加」与「排除项」两种状态，排除项的置底由 `cmp_children` 单独保证
        SourceStatus::Added.rank()
    }
}

fn cmp_by_key(a: &impl SortItem, b: &impl SortItem, sort: &SortState) -> Ordering {
    let ordered = match sort.key {
        SortKey::Name => name_cmp(a.name(), b.name()),
        SortKey::Type => a
            .category()
            .rank()
            .cmp(&b.category().rank())
            .then_with(|| opt_name_cmp(a.ext(), b.ext()))
            .then_with(|| name_cmp(a.name(), b.name())),
        SortKey::Status => a
            .status_rank()
            .cmp(&b.status_rank())
            .then_with(|| name_cmp(a.name(), b.name())),
    };
    if sort.descending {
        ordered.reverse()
    } else {
        ordered
    }
}

fn opt_name_cmp(a: Option<&str>, b: Option<&str>) -> Ordering {
    match (a, b) {
        (Some(a), Some(b)) => name_cmp(a, b),
        (Some(_), None) => Ordering::Less,
        (None, Some(_)) => Ordering::Greater,
        (None, None) => Ordering::Equal,
    }
}

/// 顶层排序：文件夹永远在文件前，倒序只作用于键本身，最后以插入序号保证稳定。
pub fn cmp_sources(a: &Source, b: &Source, sort: &SortState) -> Ordering {
    a.kind
        .rank()
        .cmp(&b.kind.rank())
        .then_with(|| cmp_by_key(a, b, sort))
        .then_with(|| a.seq.cmp(&b.seq))
}

/// 子项排序：排除项永远置底；同键以 id（插入序）保证稳定。
pub fn cmp_children(a: &FileEntry, b: &FileEntry, sort: &SortState) -> Ordering {
    a.excluded
        .cmp(&b.excluded)
        .then_with(|| cmp_by_key(a, b, sort))
        .then_with(|| a.id.cmp(&b.id))
}

/// 计算从 `old` 顺序变到 `new` 顺序的最小 splice 操作。
///
/// `changed` 中的项即使位置不变也视为「内容已变」，会被移除后重新插入，保证回放方拿到新视图。
///
/// 返回 `(ops, inserted_positions)`：`inserted_positions` 是 `new` 中需要被「插入」的下标（按顺序），
/// 调用方据此按序取出对应项放入事件的 `items`。留在最长递增子序列上的项视为未移动。
pub fn diff_ids(old: &[u64], new: &[u64], changed: &HashSet<u64>) -> (Vec<SpliceOp>, Vec<usize>) {
    let old_pos: HashMap<u64, usize> = old.iter().enumerate().map(|(i, &id)| (id, i)).collect();
    let positions: Vec<Option<usize>> = new
        .iter()
        .map(|id| {
            if changed.contains(id) {
                None
            } else {
                old_pos.get(id).copied()
            }
        })
        .collect();
    let keep = longest_increasing_run(&positions);

    let (n, m) = (old.len(), new.len());
    let (mut ops, mut inserted) = (Vec::new(), Vec::new());
    let (mut old_cursor, mut flat, mut new_cursor, mut pending) = (0usize, 0usize, 0usize, 0usize);
    while new_cursor <= m {
        if new_cursor < m && !keep[new_cursor] {
            pending += 1;
            inserted.push(new_cursor);
            new_cursor += 1;
            continue;
        }
        let target = if new_cursor == m {
            n
        } else {
            positions[new_cursor].unwrap_or(n)
        };
        let remove = target - old_cursor;
        if remove > 0 || pending > 0 {
            ops.push(SpliceOp {
                index: flat,
                remove,
                insert: pending,
            });
            flat += pending;
        }
        flat += 1;
        old_cursor = target + 1;
        pending = 0;
        new_cursor += 1;
    }
    (ops, inserted)
}

/// 纯插入场景（新列表 = 旧列表按原顺序 + 若干新增项）的快速路径：双指针，无哈希表。
/// 返回 `(ops, inserted_positions)`，语义同 `diff_ids`。
pub fn diff_insert_only(old: &[u64], new: &[u64]) -> (Vec<SpliceOp>, Vec<usize>) {
    let (mut ops, mut inserted) = (Vec::new(), Vec::new());
    let (mut old_cursor, mut pending_start) = (0usize, None::<usize>);
    for (index, &id) in new.iter().enumerate() {
        if old.get(old_cursor) == Some(&id) {
            old_cursor += 1;
        } else {
            inserted.push(index);
            if pending_start.is_none() {
                pending_start = Some(index);
            }
            continue;
        }
        // 新列表下标 = 已有旧项数 + 已插入项数，正好等于当前列表的位置
        if let Some(start) = pending_start.take() {
            ops.push(SpliceOp {
                index: start,
                remove: 0,
                insert: index - start,
            });
        }
    }
    if let Some(start) = pending_start {
        ops.push(SpliceOp {
            index: start,
            remove: 0,
            insert: new.len() - start,
        });
    }
    (ops, inserted)
}

fn longest_increasing_run(positions: &[Option<usize>]) -> Vec<bool> {
    let mut keep = vec![false; positions.len()];
    let mut tails = Vec::new();
    let mut tail_indexes = Vec::new();
    let mut previous: Vec<Option<usize>> = vec![None; positions.len()];
    for (index, &position) in positions.iter().enumerate() {
        let Some(position) = position else {
            continue;
        };
        let slot = tails.partition_point(|&tail| tail < position);
        if slot == tails.len() {
            tails.push(position);
            tail_indexes.push(index);
        } else {
            tails[slot] = position;
            tail_indexes[slot] = index;
        }
        previous[index] = if slot == 0 {
            None
        } else {
            Some(tail_indexes[slot - 1])
        };
    }
    let mut cursor = tail_indexes.last().copied();
    while let Some(index) = cursor {
        keep[index] = true;
        cursor = previous[index];
    }
    keep
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ops(old: &[u64], new: &[u64]) -> Vec<SpliceOp> {
        diff_ids(old, new, &HashSet::new()).0
    }

    fn apply(old: &[u64], new: &[u64]) -> Vec<u64> {
        let (ops, inserted) = diff_ids(old, new, &HashSet::new());
        let mut list = old.to_vec();
        let mut take = inserted.into_iter();
        for op in ops {
            let removed: Vec<u64> = list.drain(op.index..op.index + op.remove).collect();
            let _ = removed;
            for offset in 0..op.insert {
                list.insert(op.index + offset, new[take.next().unwrap()]);
            }
        }
        list
    }

    #[test]
    fn pure_insert_keeps_existing_items() {
        let (ops, inserted) = diff_insert_only(&[1, 3], &[1, 2, 3, 4]);
        assert_eq!(
            ops,
            vec![
                SpliceOp {
                    index: 1,
                    remove: 0,
                    insert: 1
                },
                SpliceOp {
                    index: 3,
                    remove: 0,
                    insert: 1
                }
            ]
        );
        assert_eq!(inserted, vec![1, 3]);
        assert_eq!(apply(&[1, 3], &[1, 2, 3, 4]), vec![1, 2, 3, 4]);
        assert_eq!(diff_ids(&[1, 3], &[1, 2, 3, 4], &HashSet::new()).0.len(), 2);
    }

    #[test]
    fn changed_items_are_reinserted_even_when_position_is_kept() {
        // [a, b] → [b, a*]，a 内容已变：a 不能被当作「未移动」，否则回放方拿不到新视图。
        let (ops, inserted) = diff_ids(&[1, 2], &[2, 1], &HashSet::from([1]));
        assert_eq!(inserted, vec![1], "a 作为插入项重新送达");
        let mut list = vec![1u64, 2];
        let mut next = inserted.iter();
        for op in ops {
            list.drain(op.index..op.index + op.remove);
            for offset in 0..op.insert {
                list.insert(op.index + offset, [2u64, 1][*next.next().unwrap()]);
            }
        }
        assert_eq!(list, vec![2, 1]);
    }

    #[test]
    fn removes_all_when_emptied() {
        assert_eq!(
            ops(&[1, 2, 3], &[]),
            vec![SpliceOp {
                index: 0,
                remove: 3,
                insert: 0
            }]
        );
        assert_eq!(
            ops(&[], &[7]),
            vec![SpliceOp {
                index: 0,
                remove: 0,
                insert: 1
            }]
        );
    }

    #[test]
    fn moving_one_item_yields_single_move() {
        assert_eq!(
            ops(&[1, 2, 3, 4], &[2, 3, 4, 1]),
            vec![
                SpliceOp {
                    index: 0,
                    remove: 1,
                    insert: 0
                },
                SpliceOp {
                    index: 3,
                    remove: 0,
                    insert: 1
                }
            ]
        );
        assert_eq!(
            ops(&[1, 2, 3], &[3, 1, 2]),
            vec![
                SpliceOp {
                    index: 0,
                    remove: 0,
                    insert: 1
                },
                SpliceOp {
                    index: 3,
                    remove: 1,
                    insert: 0
                }
            ]
        );
        assert_eq!(apply(&[1, 2, 3], &[3, 1, 2]), vec![3, 1, 2]);
    }

    #[test]
    fn random_shuffles_round_trip() {
        let mut state = 0x9E37_79B9_7F4A_7C15u64;
        let mut next = move || {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            state
        };
        for _ in 0..300 {
            let len = (next() % 12) as usize;
            let old: Vec<u64> = (0..len as u64).map(|i| i * 3 + 1).collect();
            let mut new_order = old.clone();
            if !new_order.is_empty() && next() % 2 == 0 {
                let idx = next() as usize % new_order.len();
                new_order.remove(idx);
            }
            if next() % 3 == 0 {
                new_order.push(99);
            }
            let picks = new_order.len();
            for _ in 0..picks {
                let a = next() as usize % picks;
                let b = next() as usize % picks;
                new_order.swap(a, b);
            }
            assert_eq!(
                apply(&old, &new_order),
                new_order,
                "old={old:?} new={new_order:?}"
            );
        }
    }
}
