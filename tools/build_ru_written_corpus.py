#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Генератор и офлайн-верификатор слоя письменного русского языка WordDataWritten (v1.4.2, ADR-003).

Источники (MIT):
  1. Морфологический словарь А. А. Зализняка (danakt/russian-words, russian.txt, cp1251)
  2. Частотник OpenSubtitles (hermitdave/FrequencyWords, content/2018/ru/ru_full.txt, utf-8)

Использование:
  python3 tools/build_ru_written_corpus.py --check
      Офлайн-проверка сгенерированных файлов (состав, 0 коллизий с (en|enBig)-v3Removed,
      0 пересечений с existing_ru и v3Removed, паритет 1:1 между Swift и C#).
  python3 tools/build_ru_written_corpus.py [--swift-only | --cs-only] [--cache-dir DIR]
      Сгенерировать WordDataWritten.swift и/или WordDataWritten.cs.
"""

from __future__ import annotations

import argparse
import re
import sys
import urllib.request
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Set, Tuple

ZALIZNYAK_URL = "https://raw.githubusercontent.com/danakt/russian-words/master/russian.txt"
FREQ_URL = "https://raw.githubusercontent.com/hermitdave/FrequencyWords/master/content/2018/ru/ru_full.txt"

REPO_ROOT = Path(__file__).resolve().parent.parent
SWIFT_WORDDICT = REPO_ROOT / "macos/Sources/OpenSwitcherKit/Core/WordDict.swift"
SWIFT_WORDDATA = REPO_ROOT / "macos/Sources/OpenSwitcherKit/Core/WordData.swift"
SWIFT_WORDDATA_HUGE = REPO_ROOT / "macos/Sources/OpenSwitcherKit/Core/WordDataHuge.swift"
SWIFT_OUT = REPO_ROOT / "macos/Sources/OpenSwitcherKit/Core/WordDataWritten.swift"

CS_WORDDICT = REPO_ROOT / "win/src/Core/WordDict.cs"
CS_OUT = REPO_ROOT / "win/src/Core/WordDataWritten.cs"

# 28 базовых письменных ГОСТ-сокращений в ядре RU (WordDict.ruSrc / RuSrc, ADR-003 v1.4.2)
GOST_CORE_ABBREVS: Tuple[str, ...] = (
    "руб", "коп", "тыс", "млн", "млрд", "трлн", "сек", "мин", "мес", "нед",
    "стр", "рис", "табл", "доп", "обл", "корп", "вкл", "выкл", "тел", "фио",
    "инн", "кпп", "огрн", "снилс", "ндс", "ндфл", "усн", "гост",
)

# 176 ручных токенов письменной, ГОСТ и IT/деловой лексики (ADR-003 v1.4.2)
WRITTEN_EXTRA: Tuple[str, ...] = (
    "сут", "кврт", "мсек", "мкс", "нсек", "кбит", "мбит", "гбит", "тбит",
    "кбайт", "мбайт", "гбайт", "тбайт", "кгц", "мгц", "ггц", "мкм", "ккал",
    "квт", "мвт", "гвт", "прил", "разд", "глав", "подп", "абз", "экз", "вып",
    "изд", "ред", "сост", "пер", "авт", "рец", "библиогр", "док", "спец",
    "гос", "фед", "нац", "зам", "зав", "исп", "врио", "гор", "пос", "дер",
    "просп", "бул", "наб", "шос", "туп", "комн", "пом", "моб", "факс", "макс",
    "средн", "ориг", "снип", "санпин", "фгос", "коап", "енвд", "мрот", "огрнип",
    "окпо", "октмо", "оквэд", "бик", "корр", "расч", "бухг", "безнал", "фнс",
    "фсс", "мвд", "мчс", "гибдд", "загс", "жкх", "тсж", "снт", "вуз", "суз",
    "нии", "созвон", "созвона", "созвоне", "созвоны", "фидбек", "фидбэк",
    "фидбека", "бэкенд", "бэкенда", "бэкенде", "фронтенд", "фронтенда",
    "фронтенде", "фулстек", "промпт", "промпта", "промпты", "промптов",
    "нейросеть", "нейросети", "нейросетей", "дашборд", "дашборда", "дашборды",
    "чекбокс", "чекбокса", "чекбоксы", "онбординг", "онбординга", "деплой",
    "деплоя", "деплоить", "задеплоить", "коммит", "коммита", "коммиты",
    "коммитить", "закоммитить", "хотфикс", "хотфикса", "хотфиксы", "пайплайн",
    "пайплайна", "пайплайны", "бэклог", "бэклога", "апдейт", "апдейта",
    "апдейты", "воркфлоу", "плагин", "плагина", "плагины", "поповер",
    "поповера", "виджет", "виджета", "виджеты", "парсер", "парсера", "линтер",
    "линтера", "бандлер", "конфиг", "конфига", "конфиги", "рефакторинг",
    "рефакторинга", "мердж", "мерджа", "смерджить", "пуллреквест", "воркспейс",
    "сабмит", "чекаут", "ребейз", "стэш", "хендлер", "мидлвар", "эндпоинт",
    "эндпоинты", "пейлоад", "вебхук", "вебхуки", "сабагент", "сабагенты",
    "оркестратор", "оркестратора", "нотаризация", "нотаризации",
)

EXPECTED_TOKEN_COUNT = 1475
PRODUCTIVE_YU_ENDINGS: Tuple[str, ...] = (
    "аю", "яю", "ею", "ию", "ою", "ую", "ью", "лю", "рю", "ню",
)
RU_TO_EN_MAP = str.maketrans(
    "йцукенгшщзхъфывапролджэячсмитьбюё",
    "qwertyuiop[]asdfghjkl;'zxcvbnm,.`",
)
RE_CYR3 = re.compile(r"^[а-яё]{3}$")
RE_CYR_WORD = re.compile(r"^[а-яё]{3,}$")


def make_dict_set(src: str) -> Set[str]:
    out: Set[str] = set()
    trim = " \t\r\n[]'\","
    for raw in re.split(r"[\s,]+", src):
        tok = raw.strip(trim).lower()
        if len(tok) >= 2:
            out.add(tok)
    return out


def extract_swift_triple_quote(text: str, name: str) -> str:
    m = re.search(rf'static let {name}\s*=\s*"""(.*?)"""', text, re.S)
    if not m:
        raise RuntimeError(f"Не найдено определение static let {name} в {SWIFT_WORDDICT}")
    return m.group(1).replace("\\\n", " ")


def extract_swift_v3_removed(text: str) -> Set[str]:
    m = re.search(r"static let v3Removed\s*:\s*Set<String>\s*=\s*\[([^\]]*)\]", text, re.S)
    if not m:
        raise RuntimeError(f"Не найдено определение v3Removed в {SWIFT_WORDDICT}")
    return {tok.lower() for tok in re.findall(r'"([^"]+)"', m.group(1))}


def extract_swift_chunks(text: str, prefix: str) -> str:
    parts = re.findall(rf'static let {prefix}\d+\s*=\s*"([^"]*)"', text)
    if not parts:
        raise RuntimeError(f"Не найдены чанки {prefix}*")
    return " ".join(parts)


def load_existing_dicts() -> Tuple[Set[str], Set[str], Set[str]]:
    """Возвращает (existing_ru, en_protected, v3_removed) из текущих файлов словаря."""
    wd_text = SWIFT_WORDDICT.read_text(encoding="utf-8")
    wdata_text = SWIFT_WORDDATA.read_text(encoding="utf-8")
    whuge_text = SWIFT_WORDDATA_HUGE.read_text(encoding="utf-8")

    ru_core = make_dict_set(extract_swift_triple_quote(wd_text, "ruSrc"))
    en_core = make_dict_set(extract_swift_triple_quote(wd_text, "enSrc"))
    ru_big = make_dict_set(extract_swift_chunks(wdata_text, "ru"))
    en_big = make_dict_set(extract_swift_chunks(wdata_text, "en"))
    ru_huge = make_dict_set(extract_swift_chunks(whuge_text, "ruHuge"))
    v3_removed = extract_swift_v3_removed(wd_text)

    existing_ru = (ru_core | set(GOST_CORE_ABBREVS) | ru_big | ru_huge) - v3_removed
    en_protected = (en_core | en_big) - v3_removed
    return existing_ru, en_protected, v3_removed


def qwerty_en_collision(ru_word: str, en_protected: Set[str]) -> Optional[str]:
    mapped = ru_word.translate(RU_TO_EN_MAP)
    if mapped.isascii() and mapped.isalpha() and mapped in en_protected:
        return mapped
    return None


def download_if_needed(url: str, dest: Path) -> Path:
    dest.parent.mkdir(parents=True, exist_ok=True)
    if not dest.exists() or dest.stat().st_size == 0:
        print(f"Downloading {url} -> {dest}", file=sys.stderr)
        urllib.request.urlretrieve(url, str(dest))
    return dest


def build_tokens(cache_dir: Path) -> List[str]:
    existing_ru, en_protected, v3_removed = load_existing_dicts()

    zal_path = download_if_needed(ZALIZNYAK_URL, cache_dir / "russian.txt")
    freq_path = download_if_needed(FREQ_URL, cache_dir / "ru_full.txt")

    freqs: Dict[str, int] = {}
    with freq_path.open("r", encoding="utf-8") as fh:
        for line in fh:
            parts = line.strip().split()
            if len(parts) == 2:
                w = parts[0].lower()
                try:
                    cnt = int(parts[1])
                except ValueError:
                    continue
                if cnt > freqs.get(w, 0):
                    freqs[w] = cnt

    z_words: Set[str] = set()
    with zal_path.open("r", encoding="cp1251") as fh:
        for line in fh:
            w = line.strip().lower()
            if RE_CYR3.match(w):
                z_words.add(w)
                if "ё" in w:
                    z_words.add(w.replace("ё", "е"))

    candidates: Set[str] = set()
    for w in z_words:
        if freqs.get(w, 0) >= 5 or w.endswith(PRODUCTIVE_YU_ENDINGS):
            candidates.add(w)

    for w in WRITTEN_EXTRA:
        w_low = w.strip().lower()
        if len(w_low) >= 3:
            candidates.add(w_low)

    filtered = [
        w for w in sorted(candidates)
        if w not in existing_ru
        and w not in v3_removed
        and qwerty_en_collision(w, en_protected) is None
    ]
    return filtered


def chunk_lines(tokens: List[str], per_line: int = 16) -> List[str]:
    return [" ".join(tokens[i:i + per_line]) for i in range(0, len(tokens), per_line)]


def render_swift(tokens: List[str]) -> str:
    lines = chunk_lines(tokens)
    body = ",\n".join(f'        "{line}"' for line in lines)
    return (
        "// АВТОГЕНЕРАЦИЯ (tools/build_ru_written_corpus.py) — не редактировать вручную.\n"
        f"// Слой письменного русского языка (v1.4.2, ADR-003): {len(tokens)} токенов.\n"
        "// Источники (MIT): danakt/russian-words (3-буквенные словоформы, freq >= 5 в\n"
        "// hermitdave/FrequencyWords или продуктивное окончание на -ю) + 176 письменных/ГОСТ/IT-токенов.\n"
        "// 0 коллизий с (en | enBig) - v3Removed; подключён СТРОГО только в WordDict.has(..., 0).\n"
        "public enum WordDataWritten {\n"
        "    public static let ruWrittenAll: String = [\n"
        f"{body}\n"
        "    ].joined(separator: \" \")\n"
        "}\n"
    )


def render_cs(tokens: List[str]) -> str:
    lines = chunk_lines(tokens)
    body = ",\n".join(f'            "{line}"' for line in lines)
    return (
        "// АВТОГЕНЕРАЦИЯ (tools/build_ru_written_corpus.py) — не редактировать вручную.\n"
        f"// Слой письменного русского языка (v1.4.2, ADR-003): {len(tokens)} токенов (паритет 1:1 с WordDataWritten.swift).\n"
        "// Источники (MIT): danakt/russian-words + hermitdave/FrequencyWords + 176 письменных/ГОСТ/IT-токенов.\n"
        "// 0 коллизий с (en | enBig) - v3Removed; подключён СТРОГО только в WordDict.Has(..., 0).\n"
        "namespace OpenSwitcher.Core\n"
        "{\n"
        "    internal static class WordDataWritten\n"
        "    {\n"
        "        internal static readonly string RuWrittenAll = string.Join(\" \", new string[]\n"
        "        {\n"
        f"{body}\n"
        "        });\n"
        "    }\n"
        "}\n"
    )


def parse_generated_tokens(path: Path) -> List[str]:
    """Извлекает токены из WordDataWritten.swift или WordDataWritten.cs (любой формат строковых литералов)."""
    raw_lines = []
    for line in path.read_text(encoding="utf-8").splitlines():
        stripped = line.lstrip()
        if stripped.startswith("//"):
            continue
        raw_lines.append(line)
    code = "\n".join(raw_lines)
    tokens: List[str] = []
    for lit in re.findall(r'"([^"]*)"', code):
        for piece in lit.split():
            if any("а" <= ch <= "я" or ch == "ё" or "А" <= ch <= "Я" or ch == "Ё" for ch in piece):
                tokens.append(piece)
    return tokens


def verify_token_list(
    label: str,
    tokens: List[str],
    existing_ru: Set[str],
    en_protected: Set[str],
    v3_removed: Set[str],
) -> List[str]:
    errors: List[str] = []
    if len(tokens) != EXPECTED_TOKEN_COUNT:
        errors.append(f"{label}: ожидалось {EXPECTED_TOKEN_COUNT} токенов, получено {len(tokens)}")

    seen: Set[str] = set()
    dups: List[str] = []
    invalid: List[str] = []
    in_existing: List[str] = []
    in_v3: List[str] = []
    en_cols: List[str] = []

    for tok in tokens:
        if tok in seen:
            dups.append(tok)
        seen.add(tok)
        if not RE_CYR_WORD.match(tok):
            invalid.append(tok)
        if tok in existing_ru:
            in_existing.append(tok)
        if tok in v3_removed:
            in_v3.append(tok)
        col = qwerty_en_collision(tok, en_protected)
        if col is not None:
            en_cols.append(f"{tok}->{col}")

    if dups:
        errors.append(f"{label}: дубликаты ({len(dups)}): {dups[:10]}")
    if invalid:
        errors.append(f"{label}: невалидные токены ({len(invalid)}): {invalid[:10]}")
    if in_existing:
        errors.append(f"{label}: пересечение с existing_ru ({len(in_existing)}): {in_existing[:10]}")
    if in_v3:
        errors.append(f"{label}: попадание v3Removed ({len(in_v3)}): {in_v3[:10]}")
    if en_cols:
        errors.append(f"{label}: коллизии с (en|enBig)-v3Removed ({len(en_cols)}): {en_cols[:10]}")

    expected_extra = {
        w for w in WRITTEN_EXTRA
        if len(w) >= 3
        and w not in existing_ru
        and w not in v3_removed
        and qwerty_en_collision(w, en_protected) is None
    }
    missing_extra = sorted(expected_extra - seen)
    if missing_extra:
        errors.append(f"{label}: отсутствуют токены WRITTEN_EXTRA ({len(missing_extra)}): {missing_extra[:10]}")

    return errors


def run_check(require_both: bool) -> int:
    if len(GOST_CORE_ABBREVS) != 28 or len(set(GOST_CORE_ABBREVS)) != 28:
        print(f"FAIL: GOST_CORE_ABBREVS должно содержать 28 уникальных токенов, сейчас {len(GOST_CORE_ABBREVS)}", file=sys.stderr)
        return 1
    if len(WRITTEN_EXTRA) != 176 or len(set(WRITTEN_EXTRA)) != 176:
        print(f"FAIL: WRITTEN_EXTRA должно содержать 176 уникальных токенов, сейчас {len(WRITTEN_EXTRA)}", file=sys.stderr)
        return 1

    existing_ru, en_protected, v3_removed = load_existing_dicts()
    errors: List[str] = []

    swift_referenced = SWIFT_WORDDICT.exists() and "WordDataWritten" in SWIFT_WORDDICT.read_text(encoding="utf-8")
    cs_referenced = CS_WORDDICT.exists() and "WordDataWritten" in CS_WORDDICT.read_text(encoding="utf-8")

    swift_tokens: Optional[List[str]] = None
    cs_tokens: Optional[List[str]] = None

    if SWIFT_OUT.exists():
        swift_tokens = parse_generated_tokens(SWIFT_OUT)
        errors.extend(verify_token_list("WordDataWritten.swift", swift_tokens, existing_ru, en_protected, v3_removed))
    elif require_both or swift_referenced:
        errors.append(f"Отсутствует {SWIFT_OUT.relative_to(REPO_ROOT)}")

    if CS_OUT.exists():
        cs_tokens = parse_generated_tokens(CS_OUT)
        errors.extend(verify_token_list("WordDataWritten.cs", cs_tokens, existing_ru, en_protected, v3_removed))
    elif require_both or cs_referenced:
        errors.append(f"Отсутствует {CS_OUT.relative_to(REPO_ROOT)}")

    if swift_tokens is None and cs_tokens is None:
        errors.append("Не найден ни один сгенерированный файл WordDataWritten.{swift,cs}")

    if swift_tokens is not None and cs_tokens is not None:
        s_set, c_set = set(swift_tokens), set(cs_tokens)
        if s_set != c_set:
            only_s = sorted(s_set - c_set)[:10]
            only_c = sorted(c_set - s_set)[:10]
            errors.append(f"Рассинхрон Swift vs C#: only_swift={only_s}, only_cs={only_c}")

    if errors:
        for err in errors:
            print(f"FAIL: {err}", file=sys.stderr)
        return 1

    if swift_tokens is not None and cs_tokens is not None:
        print(f"OK: WordDataWritten.swift == WordDataWritten.cs ({len(swift_tokens)} tokens, 0 EN collisions, 0 duplicates)")
    elif swift_tokens is not None:
        print(f"OK: WordDataWritten.swift ({len(swift_tokens)} tokens, 0 EN collisions, 0 duplicates; WordDataWritten.cs not yet wired)")
    else:
        assert cs_tokens is not None
        print(f"OK: WordDataWritten.cs ({len(cs_tokens)} tokens, 0 EN collisions, 0 duplicates; WordDataWritten.swift not yet wired)")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Генератор и проверщик WordDataWritten (v1.4.2, ADR-003)")
    parser.add_argument("--check", action="store_true", help="Офлайн-проверка сгенерированных файлов и паритета")
    parser.add_argument("--require-both", action="store_true", help="В режиме --check требовать наличие и .swift, и .cs")
    parser.add_argument("--swift-only", action="store_true", help="Сгенерировать только WordDataWritten.swift")
    parser.add_argument("--cs-only", action="store_true", help="Сгенерировать только WordDataWritten.cs")
    parser.add_argument("--cache-dir", type=Path, default=Path("/tmp/openswitcher-ru-written-cache"),
                        help="Каталог кэша для russian.txt и ru_full.txt")
    args = parser.parse_args()

    if args.check:
        return run_check(require_both=args.require_both)

    if args.swift_only and args.cs_only:
        print("FAIL: --swift-only и --cs-only взаимоисключающие", file=sys.stderr)
        return 2

    tokens = build_tokens(args.cache_dir)
    if len(tokens) != EXPECTED_TOKEN_COUNT:
        print(f"FAIL: ожидалось {EXPECTED_TOKEN_COUNT} токенов, сгенерировано {len(tokens)}", file=sys.stderr)
        return 1

    write_swift = not args.cs_only
    write_cs = not args.swift_only

    if write_swift:
        SWIFT_OUT.write_text(render_swift(tokens), encoding="utf-8")
        print(f"Wrote {SWIFT_OUT.relative_to(REPO_ROOT)} ({len(tokens)} tokens)")
    if write_cs:
        CS_OUT.write_text(render_cs(tokens), encoding="utf-8")
        print(f"Wrote {CS_OUT.relative_to(REPO_ROOT)} ({len(tokens)} tokens)")

    return run_check(require_both=(write_swift and write_cs))


if __name__ == "__main__":
    sys.exit(main())
