//! 扩展名匹配与文件类别识别。

use std::collections::HashSet;

use serde::{Deserialize, Serialize};

/// 文件类别。声明顺序即「文件类型」列的排序权重（文件夹最前）。
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Category {
    Folder,
    Image,
    Video,
    Audio,
    Document,
    Text,
    Archive,
    Code,
    Font,
    Executable,
    Other,
}

impl Category {
    pub fn rank(self) -> u8 {
        self as u8
    }
}

const IMAGE: &[&str] = &[
    "jpg", "jpeg", "png", "gif", "bmp", "webp", "heic", "heif", "tif", "tiff", "ico", "svg",
    "avif", "jfif", "raw", "cr2", "cr3", "nef", "arw", "dng", "psd", "dds",
];
const VIDEO: &[&str] = &[
    "mp4", "mkv", "avi", "mov", "wmv", "flv", "webm", "m4v", "mpg", "mpeg", "ts", "m2ts", "mts",
    "3gp", "rmvb", "rm", "vob", "ogv",
];
const AUDIO: &[&str] = &[
    "mp3", "wav", "flac", "aac", "ogg", "m4a", "wma", "ape", "opus", "mid", "cue",
];
const DOCUMENT: &[&str] = &[
    "pdf", "doc", "docx", "docm", "ppt", "pptx", "pptm", "xls", "xlsx", "xlsm", "odt", "ods",
    "odp", "rtf", "epub", "mobi", "one", "xps",
];
const TEXT: &[&str] = &[
    "txt", "md", "log", "srt", "ass", "ssa", "vtt", "csv", "tsv", "json", "xml", "yaml", "yml",
    "ini", "toml", "nfo",
];
const ARCHIVE: &[&str] = &[
    "zip", "rar", "7z", "tar", "gz", "bz2", "xz", "zst", "iso", "cab", "tgz",
];
const CODE: &[&str] = &[
    "c", "cpp", "h", "hpp", "cs", "py", "java", "kt", "rs", "go", "js", "ts", "html", "css", "sql",
    "sh", "bat", "ps1", "lua",
];
const FONT: &[&str] = &["ttf", "otf", "ttc", "woff", "woff2"];
const EXECUTABLE: &[&str] = &["exe", "msi", "apk", "appx", "msix", "dll", "scr"];

/// 由小写扩展名推断类别。
pub fn category_of(ext: Option<&str>) -> Category {
    let Some(ext) = ext else {
        return Category::Other;
    };
    let found = |list: &[&str]| list.contains(&ext);
    if found(IMAGE) {
        Category::Image
    } else if found(VIDEO) {
        Category::Video
    } else if found(AUDIO) {
        Category::Audio
    } else if found(DOCUMENT) {
        Category::Document
    } else if found(TEXT) {
        Category::Text
    } else if found(ARCHIVE) {
        Category::Archive
    } else if found(CODE) {
        Category::Code
    } else if found(FONT) {
        Category::Font
    } else if found(EXECUTABLE) {
        Category::Executable
    } else {
        Category::Other
    }
}

/// 应用声明支持的扩展名集合（小写、无点）。空集合 = 不限制。
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ExtensionSet {
    set: HashSet<Box<str>>,
}

impl ExtensionSet {
    /// 解析用户/应用给出的扩展名列表：去空白、去前导点、转小写、丢弃空项。
    pub fn parse<S: AsRef<str>>(items: &[S]) -> Self {
        let set = items
            .iter()
            .map(|s| s.as_ref().trim().trim_start_matches('.').to_lowercase())
            .filter(|s| !s.is_empty())
            .map(String::into_boxed_str)
            .collect();
        Self { set }
    }

    pub fn is_empty(&self) -> bool {
        self.set.is_empty()
    }

    pub fn len(&self) -> usize {
        self.set.len()
    }

    /// `ext` 必须已是小写、无点。
    pub fn matches(&self, ext: Option<&str>) -> bool {
        if self.set.is_empty() {
            return true;
        }
        ext.is_some_and(|ext| self.set.contains(ext))
    }

    pub fn to_sorted_vec(&self) -> Vec<String> {
        let mut items: Vec<String> = self.set.iter().map(|s| s.to_string()).collect();
        items.sort();
        items
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_extensions() {
        let set = ExtensionSet::parse(&[".JPG", " png", "mp4.", "", "pdf"]);
        assert_eq!(set.len(), 4);
        assert!(set.matches(Some("jpg")));
        assert!(set.matches(Some("png")));
        assert!(!set.matches(Some("txt")));
        assert!(!set.matches(None));
        assert!(ExtensionSet::default().matches(None));
    }

    #[test]
    fn classifies_extensions() {
        assert_eq!(category_of(Some("jpg")), Category::Image);
        assert_eq!(category_of(Some("pdf")), Category::Document);
        assert_eq!(category_of(Some("mkv")), Category::Video);
        assert_eq!(category_of(Some("srt")), Category::Text);
        assert_eq!(category_of(Some("7z")), Category::Archive);
        assert_eq!(category_of(Some("xyz")), Category::Other);
        assert_eq!(category_of(None), Category::Other);
    }
}
