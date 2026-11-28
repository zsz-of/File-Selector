//! 磁盘根目录的卷标查询（仅 Windows）。
//!
//! 内核本身不引入 `windows` crate，直接用 Win32 API 声明；
//! 非 Windows 平台编译为空实现，保证跨平台可构建。

/// 卷标查询失败或未分配时返回 `None`。
pub fn volume_label(drive_letter: char) -> Option<String> {
    #[cfg(windows)]
    {
        let mut buf = [0u16; 4];
        buf[0] = drive_letter as u16;
        buf[1] = b':' as u16;
        buf[2] = b'\\' as u16;
        let mut name = [0u16; 261];
        let mut serial = 0u32;
        let mut max_len = 0u32;
        let mut flags = 0u32;
        let mut system = [0u16; 261];
        let ok = unsafe {
            GetVolumeInformationW(
                buf.as_ptr(),
                name.as_mut_ptr(),
                name.len() as u32,
                &mut serial,
                &mut max_len,
                &mut flags,
                system.as_mut_ptr(),
                system.len() as u32,
            )
        };
        if ok == 0 {
            return None;
        }
        let end = name.iter().position(|&c| c == 0).unwrap_or(name.len());
        let label = String::from_utf16_lossy(&name[..end]);
        (!label.is_empty()).then_some(label)
    }
    #[cfg(not(windows))]
    {
        let _ = drive_letter;
        None
    }
}

#[cfg(windows)]
#[link(name = "kernel32")]
unsafe extern "system" {
    #[link_name = "GetVolumeInformationW"]
    fn GetVolumeInformationW(
        root: *const u16,
        volume_name: *mut u16,
        volume_name_size: u32,
        serial_number: *mut u32,
        maximum_component_length: *mut u32,
        file_system_flags: *mut u32,
        file_system_name: *mut u16,
        file_system_name_size: u32,
    ) -> i32;
}
