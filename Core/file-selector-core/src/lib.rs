//! Z-File-Selector 选择内核。
//!
//! 模块职责：
//! - `paths` / `filetypes` / `natural`：纯函数工具（路径、类型、自然排序）
//! - `model`：数据模型与对外视图
//! - `sorting`：排序比较器与顺序 diff（splice ops）
//! - `scanner`：目录遍历（可取消，不写模型）
//! - `engine`：唯一事实源（输入源、队列、线程、事件）
//! - `protocol`：JSON 契约（命令 / 响应 / 事件）
//! - `ffi`：C ABI 导出

pub mod drive;
pub mod engine;
pub mod ffi;
pub mod filetypes;
pub mod model;
pub mod natural;
pub mod paths;
pub mod protocol;
pub mod scanner;
pub mod sorting;

/// C ABI 版本：契约发生不兼容变更时递增。
pub const ABI_VERSION: u32 = 1;
