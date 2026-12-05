/*
 * Z-File-Selector 选择内核 — C ABI（版本 1）
 *
 * 约定：
 *   - 所有字符串均为 UTF-8 编码的 JSON。
 *   - 内核返回的 char* 由内核分配，调用方必须用 fs_core_string_free 释放。
 *   - fs_core_call / fs_core_poll 永不返回 NULL。
 *   - 句柄在 fs_core_destroy 之后不得再使用。
 *
 * JSON 契约（options / request / event / response）见 README 与 src/protocol.rs。
 */
#ifndef FILE_SELECTOR_CORE_H
#define FILE_SELECTOR_CORE_H

#include <stdint.h>

#ifdef _WIN32
#define FS_CORE_EXPORT __declspec(dllimport)
#else
#define FS_CORE_EXPORT __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define FS_CORE_ABI_VERSION 1

FS_CORE_EXPORT uint32_t fs_core_abi_version(void);

/*
 * options_json: {"mode":"files"|"folders","extensions":["jpg",...],"max_scan_threads":2}
 * 可为 NULL（默认：files 模式、不限扩展名、2 线程）。失败返回 NULL，
 * error_out（可为 NULL）接收错误 JSON，需用 fs_core_string_free 释放。
 */
FS_CORE_EXPORT void *fs_core_create(const char *options_json, char **error_out);

/* 销毁引擎：取消全部扫描并等待线程退出。 */
FS_CORE_EXPORT void fs_core_destroy(void *handle);

/*
 * 同步命令。request_json 形如 {"cmd":"add_paths","paths":[...],"kind":"folder"}：
 *   add_paths           {paths:[string], kind:"folder"|"file"}
 *   remove              {ids:[u64]}
 *   exclude             {source:u64, ids:[u64]}
 *   rescan              {ids:[u64]}
 *   set_sort            {key:"name"|"type"|"status", descending:bool}
 *   set_extensions      {extensions:[string]}
 *   set_max_scan_threads{value:u32}            0 = 默认(2)，上限 32
 *   get_result          -> {mode, count, items:[string]}
 *   snapshot            -> {mode, extensions, max_scan_threads, sort, sources:[...]}
 *   wait_idle           {timeout_ms:u64}        -> {idle:bool}
 * 返回 {"ok":true,"data":...} 或 {"ok":false,"error":{"code","message"}}。
 */
FS_CORE_EXPORT char *fs_core_call(void *handle, const char *request_json);

/*
 * 取走增量事件，最多阻塞 timeout_ms。返回 {"events":[...]}，事件按产生顺序排列：
 *   sources_spliced   {ops:[{index,remove,insert}], items:[source...]}
 *   sources_changed   {index, item:source}
 *   children_spliced  {source, ops:[{index,remove,insert}], items:[file...]}
 */
FS_CORE_EXPORT char *fs_core_poll(void *handle, uint32_t timeout_ms);

/* 唤醒阻塞中的 fs_core_poll（关闭流程使用）。 */
FS_CORE_EXPORT void fs_core_wake(void *handle);

FS_CORE_EXPORT void fs_core_string_free(char *text);

#ifdef __cplusplus
}
#endif

#endif /* FILE_SELECTOR_CORE_H */
