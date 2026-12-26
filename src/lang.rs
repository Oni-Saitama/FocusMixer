//! Texts are written in German in the code; assets/i18n.json maps every German text to the other languages.
//! Missing entries fall back to English, then to German. "auto" follows the Windows display language.
use serde::Deserialize;
use std::collections::{BTreeMap, HashMap};
use std::sync::{LazyLock, Mutex};
use windows::Win32::Globalization::{GetUserDefaultUILanguage, LCIDToLocaleName};

const JSON: &str = include_str!("../assets/i18n.json");

#[derive(Deserialize)]
struct File {
    keys: Vec<String>,
    langs: BTreeMap<String, Lang>,
}

#[derive(Deserialize)]
struct Lang {
    name: String,
    t: HashMap<usize, String>,
}

fn file() -> File {
    serde_json::from_str(JSON).expect("i18n.json")
}

/// Codes and native names, for the list in the settings.
pub fn languages() -> Vec<(String, String)> {
    file().langs.into_iter().map(|(code, l)| (code, l.name)).collect()
}

pub fn is_valid(code: &str) -> bool {
    code == "auto" || file().langs.contains_key(code)
}

// only the texts of the current language stay in memory
static CURRENT: LazyLock<Mutex<(String, HashMap<String, String>)>> = LazyLock::new(|| Mutex::new(load("auto")));

fn load(choice: &str) -> (String, HashMap<String, String>) {
    let mut f = file();
    let mut code = choice.to_string();
    if code == "auto" {
        code = windows_language();
        if !f.langs.contains_key(&code) {
            code = "en".into();
        }
    }
    let mut map = HashMap::new();
    if code != "de" {
        for c in ["en", &code] {
            for (i, text) in f.langs.remove(c).map(|l| l.t).unwrap_or_default() {
                if let Some(key) = f.keys.get(i).filter(|_| !text.is_empty()) {
                    map.insert(key.clone(), text);
                }
            }
        }
    }
    (code, map)
}

fn windows_language() -> String {
    let mut buf = [0u16; 85];
    unsafe { LCIDToLocaleName(GetUserDefaultUILanguage() as u32, Some(&mut buf), 0) };
    crate::util::from_wide(&buf).chars().take(2).collect()
}

pub fn set(choice: &str) {
    *CURRENT.lock().unwrap() = load(choice);
}

/// Current language code (de, en, fr …).
pub fn code() -> String {
    CURRENT.lock().unwrap().0.clone()
}

pub fn t(de: &str) -> String {
    CURRENT.lock().unwrap().1.get(de).cloned().unwrap_or_else(|| de.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Every German text used in the window and the code has a translation.
    #[test]
    fn all_texts_are_translated() {
        let f = file();
        let mut texts: Vec<String> = vec![];
        for (src, open) in [
            (include_str!("../ui/app.slint"), "Tr.t("),
            (include_str!("../ui/theme.slint"), "Tr.t("),
            (include_str!("engine.rs"), "t("),
            (include_str!("host.rs"), "t("),
            (include_str!("osd.rs"), "t("),
            (include_str!("window.rs"), "t("),
        ] {
            let parts: Vec<&str> = src.split(open).collect();
            for pair in parts.windows(2) {
                if pair[0].ends_with(char::is_alphanumeric) {
                    continue; // another function that ends in t
                }
                let part = pair[1];
                // every second piece is a literal; stop at the closing bracket, leave out compared values
                let mut before = "";
                for (i, piece) in part.split('"').enumerate() {
                    if i % 2 == 1 {
                        if !before.trim_end().ends_with("==") {
                            texts.push(piece.to_string());
                        }
                    } else if piece.contains(')') || piece.contains('\n') {
                        break;
                    } else {
                        before = piece;
                    }
                }
            }
        }
        assert!(texts.len() > 60);
        for t in texts {
            assert!(f.keys.contains(&t), "not in i18n.json: {t}");
        }
        for (code, l) in &f.langs {
            assert!(code == "de" || l.t.len() + 3 >= f.keys.len(), "{code} is incomplete");
        }
    }
}
