//! C ABI 导出。约定：
//! - 所有字符串为 UTF-8 编码的 JSON，由内核用 `CString::into_raw` 分配，调用方必须用
//!   `fs_core_string_free` 释放；
//! - `fs_core_call` / `fs_core_poll` 永不返回 NULL（即使句柄为空或内部 panic，也返回错误 JSON）；
//! - 句柄在 `fs_core_destroy` 之后不得再使用；`fs_core_destroy` 会取消并等待全部扫描线程结束。

use std::ffi::{c_char, c_void, CStr, CString};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::time::Duration;

use crate::engine::Engine;
use crate::protocol::{error_response, CoreError, Options};
use crate::ABI_VERSION;

const PANIC_RESPONSE: &str = r#"{"ok":false,"error":{"code":"panic","message"}}"#;
const NULL_HANDLE_RESPONSE: &str = r#"{"ok":false,"error":{"code":"null_handle","message"}}"#;
const INVALID_UTF8_RESPONSE: &str = r#"{"ok":false,"error":{"code":"invalid_utf8","message"}}"#;

fn to_c_string(json: String) -> *mut c_char {
    match CString::new(json) {
        Ok(text) => text.into_raw(),
        Err(_) => CString::new(PANIC_RESPONSE).expect("static").into_raw(),
    }
}

/// # Safety
/// `pointer` 为 NULL 或指向有效的以 NUL 结尾的字符串。
unsafe fn read_utf8(pointer: *const c_char) -> Option<String> {
    if pointer.is_null() {
        return None;
    }
    CStr::from_ptr(pointer).to_str().ok().map(str::to_string)
}

/// # Safety
/// `handle` 为 NULL 或由 `fs_core_create` 返回且尚未销毁。
unsafe fn engine_ref(handle: *mut c_void) -> Option<&'static Engine> {
    (handle as *const Engine).as_ref()
}

/// 返回 ABI 版本；调用方启动时校验，避免新旧 DLL 与界面混用。
#[no_mangle]
pub extern "C" fn fs_core_abi_version() -> u32 {
    ABI_VERSION
}

/// 创建引擎。`options_json` 可为 NULL（使用默认选项）。失败时返回 NULL，并通过
/// `error_out`（可为 NULL）返回错误 JSON，调用方用 `fs_core_string_free` 释放。
///
/// # Safety
/// `options_json` 为 NULL 或指向有效的以 NUL 结尾的字符串；`error_out` 为 NULL 或指向可写的指针槽。
#[no_mangle]
pub unsafe extern "C" fn fs_core_create(
    options_json: *const c_char,
    error_out: *mut *mut c_char,
) -> *mut c_void {
    let created = catch_unwind(|| {
        let options: Options = match read_utf8(options_json).filter(|text| !text.trim().is_empty())
        {
            Some(text) => serde_json::from_str::<Options>(&text)
                .map_err(|error| CoreError::new("invalid_options", error.to_string())),
            None => Ok(Options::default()),
        }?;
        Ok::<Engine, CoreError>(Engine::new(options))
    });
    let failure = match created {
        Ok(Ok(engine)) => return Box::into_raw(Box::new(engine)).cast(),
        Ok(Err(error)) => error_response(&error),
        Err(_) => PANIC_RESPONSE.to_string(),
    };
    if !error_out.is_null() {
        *error_out = to_c_string(failure);
    }
    std::ptr::null_mut()
}

/// 销毁引擎：取消全部扫描并等待线程退出。
///
/// # Safety
/// `handle` 为 NULL 或由 `fs_core_create` 返回且尚未销毁；销毁后不得再使用。
#[no_mangle]
pub unsafe extern "C" fn fs_core_destroy(handle: *mut c_void) {
    if handle.is_null() {
        return;
    }
    let _ = catch_unwind(|| drop(Box::from_raw(handle.cast::<Engine>())));
}

/// 同步命令。返回 `{"ok":true,"data":..}` 或 `{"ok":false,"error":{..}}`，调用方释放。
///
/// # Safety
/// `handle` 为 NULL 或有效的引擎句柄；`request_json` 为 NULL 或指向有效的以 NUL 结尾的字符串。
#[no_mangle]
pub unsafe extern "C" fn fs_core_call(
    handle: *mut c_void,
    request_json: *const c_char,
) -> *mut c_char {
    let Some(engine) = engine_ref(handle) else {
        return to_c_string(NULL_HANDLE_RESPONSE.to_string());
    };
    let Some(request) = read_utf8(request_json) else {
        return to_c_string(INVALID_UTF8_RESPONSE.to_string());
    };
    let response = catch_unwind(AssertUnwindSafe(|| engine.call_json(&request)))
        .unwrap_or_else(|_| PANIC_RESPONSE.to_string());
    to_c_string(response)
}

/// 取走增量事件（阻塞至有事件或超时）。返回 `{"events":[..]}`，调用方释放。
///
/// # Safety
/// `handle` 为 NULL 或有效的引擎句柄。
#[no_mangle]
pub unsafe extern "C" fn fs_core_poll(handle: *mut c_void, timeout_ms: u32) -> *mut c_char {
    let Some(engine) = engine_ref(handle) else {
        return to_c_string(NULL_HANDLE_RESPONSE.to_string());
    };
    let response = catch_unwind(AssertUnwindSafe(|| {
        engine.poll_json(Duration::from_millis(timeout_ms as u64))
    }))
    .unwrap_or_else(|_| r#"{"events":[]}"#.to_string());
    to_c_string(response)
}

/// 唤醒阻塞中的 `fs_core_poll`（关闭流程使用）。
///
/// # Safety
/// `handle` 为 NULL 或有效的引擎句柄。
#[no_mangle]
pub unsafe extern "C" fn fs_core_wake(handle: *mut c_void) {
    if let Some(engine) = engine_ref(handle) {
        engine.wake();
    }
}

/// 释放内核返回的字符串。
///
/// # Safety
/// `text` 为 NULL 或由本内核其它导出函数返回、且尚未被释放。
#[no_mangle]
pub unsafe extern "C" fn fs_core_string_free(text: *mut c_char) {
    if !text.is_null() {
        drop(CString::from_raw(text));
    }
}
