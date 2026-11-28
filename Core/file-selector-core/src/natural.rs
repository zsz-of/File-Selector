//! 自然数排序比较（数字段按数值比较，忽略大小写）。
//!
//! 规则：
//! - 连续 ASCII 数字作为一个数值段比较：先比有效位数，再比数值；
//! - 数值相等时前导零多者在前（`001` < `01` < `1`），保证结果确定；
//! - 非数字字符按小写形式逐个比较；
//! - 完全相等（忽略大小写）时返回 `Equal`，调用方自行追加区分大小写的兜底比较。

use std::cmp::Ordering;

pub fn natural_cmp(a: &str, b: &str) -> Ordering {
    let (bytes_a, bytes_b) = (a.as_bytes(), b.as_bytes());
    let (mut i, mut j) = (0usize, 0usize);
    loop {
        let ca = next_char(a, &mut i);
        let cb = next_char(b, &mut j);
        match (ca, cb) {
            (None, None) => return Ordering::Equal,
            (None, Some(_)) => return Ordering::Less,
            (Some(_), None) => return Ordering::Greater,
            (Some(x), Some(y)) => {
                let ordered = if x.is_ascii_digit() && y.is_ascii_digit() {
                    let (start_a, start_b) = (i - 1, j - 1);
                    let (zeros_a, sig_a) = digit_run(bytes_a, start_a);
                    let (zeros_b, sig_b) = digit_run(bytes_b, start_b);
                    let by_value = sig_a.len().cmp(&sig_b.len()).then_with(|| sig_a.cmp(sig_b));
                    let ordered = if by_value != Ordering::Equal {
                        by_value
                    } else {
                        zeros_b.cmp(&zeros_a)
                    };
                    i = start_a + zeros_a + sig_a.len();
                    j = start_b + zeros_b + sig_b.len();
                    ordered
                } else {
                    fold(x).cmp(&fold(y))
                };
                if ordered != Ordering::Equal {
                    return ordered;
                }
            }
        }
    }
}

fn next_char(text: &str, cursor: &mut usize) -> Option<char> {
    let slice = text.get(*cursor..)?;
    let ch = slice.chars().next()?;
    *cursor += ch.len_utf8();
    Some(ch)
}

/// 返回（前导零个数，有效数字段）。
fn digit_run(bytes: &[u8], start: usize) -> (usize, &[u8]) {
    let mut zeros = 0;
    while start + zeros < bytes.len() && bytes[start + zeros] == b'0' {
        zeros += 1;
    }
    let mut end = start + zeros;
    while end < bytes.len() && bytes[end].is_ascii_digit() {
        end += 1;
    }
    (zeros, &bytes[start + zeros..end])
}

fn fold(ch: char) -> char {
    ch.to_lowercase().next().unwrap_or(ch)
}

/// 名称比较：自然排序 + 区分大小写兜底，保证不同字符串永不相等。
pub fn name_cmp(a: &str, b: &str) -> Ordering {
    natural_cmp(a, b).then_with(|| a.cmp(b))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sorted(mut items: Vec<&str>) -> Vec<&str> {
        items.sort_by(|a, b| name_cmp(a, b));
        items
    }

    #[test]
    fn sorts_numbers_numerically() {
        assert_eq!(
            sorted(vec!["10.mp4", "2.mp4", "1.mp4", "100.mp4"]),
            vec!["1.mp4", "2.mp4", "10.mp4", "100.mp4"]
        );
    }

    #[test]
    fn handles_long_numbers_and_zeros() {
        assert_eq!(
            natural_cmp("99999999999999999999", "100000000000000000000"),
            Ordering::Less
        );
        assert_eq!(natural_cmp("001", "01"), Ordering::Less);
        assert_eq!(natural_cmp("01", "1"), Ordering::Less);
        assert_eq!(natural_cmp("a1b", "a01b"), Ordering::Greater);
    }

    #[test]
    fn ignores_case_but_stays_deterministic() {
        assert_eq!(natural_cmp("ABC", "abc"), Ordering::Equal);
        assert_eq!(name_cmp("ABC", "abc"), Ordering::Less);
        assert_eq!(natural_cmp("File2", "file10"), Ordering::Less);
    }

    #[test]
    fn compares_prefixes_and_unicode() {
        assert_eq!(natural_cmp("a", "ab"), Ordering::Less);
        assert_eq!(natural_cmp("第2集", "第10集"), Ordering::Less);
        assert_eq!(natural_cmp("1", "a"), Ordering::Less);
    }
}
