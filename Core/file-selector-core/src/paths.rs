//! 路径规范化与文件名拆分。全部为纯函数，不访问磁盘。

/// 规范化路径：去首尾空白与引号、`/` → `\`、去掉 `\\?\` 前缀、去尾部分隔符（保留盘符根 `C:\`）。
pub fn normalize(raw: &str) -> String {
    let trimmed = raw.trim_matches(|c: char| c == '"' || c.is_whitespace());
    let mut path = trimmed.replace('/', "\\");
    if let Some(rest) = path.strip_prefix(r"\\?\UNC\") {
        path = format!(r"\\{rest}");
    } else if let Some(rest) = path.strip_prefix(r"\\?\") {
        path = rest.to_string();
    }
    while path.len() > 1 && path.ends_with('\\') && !is_drive_root(&path) {
        path.pop();
    }
    path
}

fn is_drive_root(path: &str) -> bool {
    let bytes = path.as_bytes();
    bytes.len() == 3 && bytes[1] == b':'
}

/// 去重键：规范化路径的小写形式（Windows 路径大小写不敏感）。
pub fn dedupe_key(normalized: &str) -> String {
    normalized.to_lowercase()
}

/// 路径的最后一段（文件或文件夹名）。
pub fn file_name(path: &str) -> &str {
    path.rsplit('\\').next().unwrap_or(path)
}

/// 盘符根（`C:\`）的展示名：调用方通过 <c>drive_label</c> 提供卷标。
/// 形如 `本地磁盘 (C:)`；无卷标时退化为 `C:`。
pub fn drive_root_name(letter: char, label: Option<&str>) -> String {
    match label {
        Some(text) if !text.is_empty() => format!("{text} ({letter}:)"),
        _ => format!("({letter}:)"),
    }
}

/// 盘符根路径的首字母（大写）。
pub fn drive_letter(path: &str) -> Option<char> {
    let bytes = path.as_bytes();
    if bytes.len() == 3 && bytes[1] == b':' && bytes[2] == b'\\' {
        return Some((bytes[0] as char).to_ascii_uppercase());
    }

    None
}

/// 最后一个点之后的内容作为扩展名；没有点或以点结尾时为 `None`（`.gitignore` 视为扩展名 `gitignore`）。
pub fn split_extension(name: &str) -> Option<&str> {
    let dot = name.rfind('.')?;
    if dot + 1 == name.len() {
        return None;
    }
    Some(&name[dot + 1..])
}

/// 展示用：名称主体（扩展名之前）与小写扩展名。
pub fn split_name(name: &str) -> (&str, Option<String>) {
    match split_extension(name) {
        Some(ext) => {
            let stem_len = name.len() - ext.len() - 1;
            (&name[..stem_len], Some(ext.to_lowercase()))
        }
        None => (name, None),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalizes_common_shapes() {
        assert_eq!(normalize(r#""C:\dir\file.jpg""#), r"C:\dir\file.jpg");
        assert_eq!(normalize("C:/dir/"), r"C:\dir");
        assert_eq!(normalize(r"\\?\C:\dir\"), r"C:\dir");
        assert_eq!(normalize(r"\\?\UNC\server\share"), r"\\server\share");
        assert_eq!(normalize("C:\\"), "C:\\");
        assert_eq!(normalize("   "), "");
    }

    #[test]
    fn splits_extension_like_windows() {
        assert_eq!(split_extension("123456789.jpg"), Some("jpg"));
        assert_eq!(split_extension("a.b.c"), Some("c"));
        assert_eq!(split_extension(".gitignore"), Some("gitignore"));
        assert_eq!(split_extension("file."), None);
        assert_eq!(split_extension("noext"), None);
        assert_eq!(split_name("A.JPG"), ("A", Some("jpg".to_string())));
    }

    #[test]
    fn takes_file_name() {
        assert_eq!(file_name(r"C:\a\b\c.txt"), "c.txt");
        assert_eq!(file_name("plain"), "plain");
    }
}
