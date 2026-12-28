//! Russian spelling prior for the offline TDT pass. No spelling is inserted into the beam.
use super::Token;
use alloc::string::String;

// tools/TinyLexicon/build.py produces sorted, little-endian FNV-1a keys.
// The frequency byte is deliberately ignored. Rare known words are not downweighted.
static TABLE: &[u8] = include_bytes!("ru.lex");

fn known(key: u64) -> bool {
    let mut lo = 0;
    let mut hi = TABLE.len() / 8;
    while lo < hi {
        let mid = (lo + hi) / 2;
        let row = u64::from_le_bytes(TABLE[mid * 8..mid * 8 + 8].try_into().unwrap());
        match (row & !255).cmp(&key) {
            core::cmp::Ordering::Less => lo = mid + 1,
            core::cmp::Ordering::Greater => hi = mid,
            core::cmp::Ordering::Equal => return true,
        }
    }
    false
}

pub(super) fn hint_after(previous: bool, complete: bool, piece: &str) -> bool {
    complete || (previous && !piece.chars().any(char::is_alphanumeric))
}

// The spelling prior ranks transcriptions, never silence against speech.
// Decide speech presence without spelling costs, then rank only speech paths.
pub(super) fn winner<'a, T>(
    paths: &'a [T],
    score: impl Fn(&T) -> f32,
    spelling: impl Fn(&T) -> f32,
    has_words: impl Fn(&T) -> bool,
) -> Option<&'a T> {
    let acoustic = |h: &T| score(h) - spelling(h);
    let raw = paths.iter().max_by(|a, b| acoustic(a).total_cmp(&acoustic(b)))?;
    if !has_words(raw) {
        return Some(raw);
    }
    paths.iter().filter(|h| has_words(h)).max_by(|a, b| score(a).total_cmp(&score(b)))
}

pub(super) fn adjustment(tokens: &[Token], pieces: &[String], hinted: bool) -> f32 {
    let start = tokens.iter().rposition(|t| pieces[t.id as usize].starts_with('▁')).unwrap_or(0);
    let value = penalty(&tokens[start..], pieces);
    if hinted && value < 0.0 { 1.0 } else { value }
}

fn penalty(tokens: &[Token], pieces: &[String]) -> f32 {
    let mut hash = 0xcbf29ce484222325_u64;
    let mut len = 0;
    for token in tokens {
        for ch in pieces[token.id as usize].chars() {
            let code = match ch {
                'А'..='Я' => ch as u64 - 'А' as u64 + 1,
                'а'..='я' => ch as u64 - 'а' as u64 + 1,
                'ё' | 'Ё' => 6,
                '▁' | '.' | ',' | '!' | '?' | ':' | ';' | '«' | '»' | '…' | '"' | '(' | ')' => continue,
                _ => return 0.0,
            };
            hash = (hash ^ code).wrapping_mul(0x100000001b3);
            len += 1;
        }
    }
    // Only reward complete words. Neither the frequency byte nor the number
    // of subword tokens affects this score.
    if len < 4 { 0.0 } else if known(hash & !255) { 1.0 } else { -3.5 }
}

#[cfg(test)]
mod tests {
    use super::*;
    use alloc::vec;
    #[test]
    fn spelling_cannot_erase_speech_or_force_words_into_silence() {
        let choose = |paths: &[(f32, f32, bool)]| {
            winner(paths, |p| p.0, |p| p.1, |p| p.2).copied()
        };
        let blank = (-5.0, 0.0, false);
        let rare = (-7.0, -3.5, true);
        let known = (-4.0, 0.0, true);
        assert_eq!(choose(&[]), None);
        assert_eq!(choose(&[blank, rare]), Some(rare));
        assert_eq!(choose(&[blank, (-10.0, -3.5, true)]), Some(blank));
        assert_eq!(choose(&[blank, (-4.5, 1.0, true)]), Some(blank));
        assert_eq!(choose(&[blank, rare, (-6.0, 1.0, true)]), Some((-6.0, 1.0, true)));
        assert_eq!(choose(&[known, blank, rare]), Some(known));
    }

    #[test]
    fn russian_prior_preserves_literals_short_words_and_user_hints() {
        let pieces = vec!["▁Мос".into(),"ква,".into(),"▁ёлка".into(),"▁Язык".into(),"▁ЯЯЯЯЦЦЦЦ".into(),
            "▁жжж".into(),"▁М2М3".into(),"▁TinyASR".into(),"▁по-новому".into()];
        let t = |id| Token {id, frame: 0, logp: 0.0};
        assert_eq!(penalty(&[t(0), t(1)], &pieces), 1.0);
        for id in [2, 3] {
            assert_eq!(penalty(&[t(id)], &pieces), 1.0);
        }
        for id in [5, 6, 7, 8] {
            assert_eq!(penalty(&[t(id)], &pieces), 0.0);
        }
        assert_eq!(penalty(&[t(4)], &pieces), -3.5);
        let hit = hint_after(false, true, "Москва");
        assert_eq!(adjustment(&[t(4)], &pieces, hint_after(hit, false, ",")), 1.0);
        assert_eq!(adjustment(&[t(4)], &pieces, hint_after(hit, false, "ыыы")), -3.5);
        assert!(!known(0));
        assert!(!known(u64::MAX));
    }
}
