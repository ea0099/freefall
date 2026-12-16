//! What `open "Name"` starts in drive mode: a web link, a Start menu
//! shortcut, or a program Windows knows by name. Never a path or arguments.

use std::path::{Path, PathBuf};

/// Built-in apps whose program is not called what people call them.
const KNOWN: [(&str, &str); 5] = [
    ("calculator", "calc.exe"),
    ("file explorer", "explorer.exe"),
    ("settings", "ms-settings:"),
    ("paint", "mspaint.exe"),
    ("edge", "msedge.exe"),
];

/// The file or address to hand to the shell; None when the name is not allowed.
pub fn resolve(name: &str, shortcuts: &[PathBuf]) -> Option<String> {
    let name = name.trim();
    let low = name.to_lowercase();
    if low.starts_with("https://") || low.starts_with("http://") || low.starts_with("mailto:") {
        return Some(name.to_string());
    }
    let low = low.trim_end_matches(".exe");
    let plain = |c: char| c.is_alphanumeric() || " ._-+&()".contains(c);
    if low.is_empty() || low.contains("..") || !low.chars().all(plain) {
        return None;
    }
    if let Some((_, target)) = KNOWN.iter().find(|(n, _)| *n == low) {
        return Some(target.to_string());
    }
    let stem = |p: &Path| {
        p.file_stem()
            .map(|s| s.to_string_lossy().to_lowercase())
            .unwrap_or_default()
    };
    // "Chrome" is "Google Chrome": the whole name first, then one ending in it.
    let found = shortcuts
        .iter()
        .find(|p| stem(p) == low)
        .or_else(|| shortcuts.iter().find(|p| stem(p).ends_with(&format!(" {low}"))));
    Some(found.map_or_else(|| format!("{low}.exe"), |p| p.to_string_lossy().into_owned()))
}

/// Every Start menu shortcut, the user's own and the shared ones.
pub fn start_menu() -> Vec<PathBuf> {
    let mut found = Vec::new();
    let mut dirs: Vec<PathBuf> = ["APPDATA", "ProgramData"]
        .iter()
        .filter_map(std::env::var_os)
        .map(|d| PathBuf::from(d).join(r"Microsoft\Windows\Start Menu\Programs"))
        .collect();
    while let Some(dir) = dirs.pop() {
        for entry in std::fs::read_dir(dir).into_iter().flatten().flatten() {
            let path = entry.path();
            // file_type does not follow links, so a loop cannot trap this.
            if entry.file_type().is_ok_and(|t| t.is_dir()) {
                dirs.push(path);
            } else if path.extension().is_some_and(|e| e.eq_ignore_ascii_case("lnk")) {
                found.push(path);
            }
        }
    }
    found
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_resolve_to_apps_and_never_to_paths() {
        let menu = [PathBuf::from("Google Chrome.lnk"), PathBuf::from("Word.lnk")];
        let r = |n| resolve(n, &menu);
        assert_eq!(r("Word").unwrap(), "Word.lnk");
        assert_eq!(r("chrome").unwrap(), "Google Chrome.lnk");
        assert_eq!(r("Notepad").unwrap(), "notepad.exe");
        assert_eq!(r("notepad.exe").unwrap(), "notepad.exe");
        assert_eq!(r("Calculator").unwrap(), "calc.exe");
        assert_eq!(r("https://example.com").unwrap(), "https://example.com");
        for bad in ["", "..", r"C:\x\y", "a/b", "file://x", "cmd \"/c\"", r"\\host\share"] {
            assert_eq!(r(bad), None, "{bad}");
        }
    }
}
