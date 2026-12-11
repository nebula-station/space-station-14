#!/usr/bin/env python3
"""Check and fix problematic Unicode characters in localization (.ftl) and prototype (.yml) files.

Catches two classes of bugs:
1. Invisible / non-standard / replacement characters (non-breaking hyphen U+2011, NBSP U+00A0,
   soft hyphen U+00AD, zero-width/bidi/BOM, U+FFFD, C0/C1 controls).
2. Characters missing from the default UI NotoSans font stack (which render as <?> in game UI).

Usage:
    python3 Tools/_Nebula/check_locale_chars.py
    python3 Tools/_Nebula/check_locale_chars.py --fix
    python3 Tools/_Nebula/check_locale_chars.py --homoglyphs
"""

from __future__ import annotations

import argparse
import os
import re
import struct
import sys
import unicodedata
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]

UI_FONT_PATHS = [
    ROOT / "Resources/Fonts/NotoSans/NotoSans-Regular.ttf",
    ROOT / "Resources/Fonts/NotoSans/NotoSans-Bold.ttf",
    ROOT / "Resources/Fonts/NotoSans/NotoSansSymbols-Regular.ttf",
    ROOT / "Resources/Fonts/NotoSans/NotoSansSymbols2-Regular.ttf",
]

SCAN_DIRS = [
    (ROOT / "Resources/Locale", ".ftl"),
    (ROOT / "Resources/Prototypes", ".yml"),
]

# Characters that should never appear in locale/prototype text even if a font happens to have a glyph.
# Value is replacement string for --fix (None means manual inspection required).
FORBIDDEN_CHARS: dict[int, str | None] = {
    0x00A0: " ",   # NO-BREAK SPACE
    0x00AD: "",    # SOFT HYPHEN
    0x2000: " ",   # EN QUAD
    0x2001: " ",   # EM QUAD
    0x2002: " ",   # EN SPACE
    0x2003: " ",   # EM SPACE
    0x2004: " ",   # THREE-PER-EM SPACE
    0x2005: " ",   # FOUR-PER-EM SPACE
    0x2006: " ",   # SIX-PER-EM SPACE
    0x2007: " ",   # FIGURE SPACE
    0x2009: " ",   # THIN SPACE
    0x200A: " ",   # HAIR SPACE
    0x200B: "",    # ZERO WIDTH SPACE
    0x200C: "",    # ZERO WIDTH NON-JOINER
    0x200D: "",    # ZERO WIDTH JOINER
    0x200E: "",    # LEFT-TO-RIGHT MARK
    0x200F: "",    # RIGHT-TO-LEFT MARK
    0x2010: "-",   # HYPHEN
    0x2011: "-",   # NON-BREAKING HYPHEN
    0x2028: " ",   # LINE SEPARATOR
    0x2029: " ",   # PARAGRAPH SEPARATOR
    0x202A: "",    # LRE
    0x202B: "",    # RLE
    0x202C: "",    # PDF
    0x202D: "",    # LRO
    0x202E: "",    # RLO
    0x202F: " ",   # NARROW NO-BREAK SPACE
    0x205F: " ",   # MEDIUM MATHEMATICAL SPACE
    0x2060: "",    # WORD JOINER
    0xFEFF: "",    # BOM / ZERO WIDTH NO-BREAK SPACE
    0xFFFD: None,  # REPLACEMENT CHARACTER
}

# Scoped allowlist for missing UI font glyphs where characters are intentional or rendered elsewhere
# (Discord webhooks/channels use Discord's font; StyleBase loads NotoSansSC for CJK titles; etc.).
MISSING_GLYPH_ALLOWLIST_PATH_PREFIXES = (
    "Resources/Locale/en-US/discord/",
    "Resources/Locale/ru-RU/discord/",
    "Resources/Locale/ru-RU/_Nebula/discord/",
    "Resources/Locale/en-US/_Nebula/discord/",
)

MISSING_GLYPH_ALLOWLIST_EXACT_FILES: dict[str, set[int]] = {
    # Chemical subscripts in upstream gas definitions
    "Resources/Locale/en-US/atmos/gases.ftl": {0x2082, 0x2083, 0x2084},
    "Resources/Locale/ru-RU/atmos/gases.ftl": {0x2082, 0x2083, 0x2084},
    "Resources/Locale/en-US/_Trauma/atmos/gases.ftl": {0x2082, 0x2083, 0x2084},
    "Resources/Locale/ru-RU/_Trauma/atmos/gases.ftl": {0x2082, 0x2083, 0x2084},
    # MOTD amogus easter egg
    "Resources/Locale/en-US/datasets/motd.ftl": {0x0D9E},
    "Resources/Locale/ru-RU/datasets/motd.ftl": {0x0D9E},
    "Resources/Locale/en-US/_Goobstation/datasets/motd.ftl": {0x0D9E},
    "Resources/Locale/ru-RU/_Goobstation/datasets/motd.ftl": {0x0D9E},
    # Chat filter patterns (not rendered as UI strings)
    "Resources/Prototypes/_Orion/chat_protection.yml": {0x534D, 0x5350},
}

# Files that legitimately contain CJK characters (StyleBase includes NotoSansSC-Regular.ttf).
CJK_ALLOWLIST_FILES = {
    "Resources/Locale/ru-RU/_Shitmed/autodoc.ftl",
    "Resources/Locale/en-US/_Shitmed/autodoc.ftl",
    "Resources/Prototypes/_EinsteinEngines/Language/Standard/solcommon.yml",
}

CYRILLIC_RANGE = range(0x0400, 0x0500)
LATIN_LOOKALIKE_PAIRS = re.compile(r"(?:[А-Яа-яЁё][A-Za-z]|[A-Za-z][А-Яа-яЁё])")
# Matches any character outside printable ASCII (0x20..0x7E) plus tab/newline/CR.
INTERESTING_CHARS_RE = re.compile(r"[^\x20-\x7E\t\r\n]")


def parse_ttf_cmap(path: Path) -> set[int]:
    """Extract all Unicode codepoints mapped in a TrueType font's cmap table."""
    data = path.read_bytes()
    if len(data) < 12:
        raise ValueError(f"Font file too small: {path}")

    num_tables = struct.unpack(">H", data[4:6])[0]
    cmap_offset = None
    for i in range(num_tables):
        off = 12 + i * 16
        tag = data[off : off + 4]
        if tag == b"cmap":
            cmap_offset = struct.unpack(">I", data[off + 8 : off + 12])[0]
            break

    if cmap_offset is None:
        raise ValueError(f"No cmap table in font: {path}")

    num_subtables = struct.unpack(">H", data[cmap_offset + 2 : cmap_offset + 4])[0]
    codepoints: set[int] = set()

    for i in range(num_subtables):
        sub_rec = cmap_offset + 4 + i * 8
        platform_id, encoding_id, rel_offset = struct.unpack(">HHI", data[sub_rec : sub_rec + 8])
        # Unicode platform (0) or Windows Unicode BMP/full (3, 1 / 3, 10)
        if not (platform_id == 0 or (platform_id == 3 and encoding_id in (1, 10))):
            continue

        sub_off = cmap_offset + rel_offset
        fmt = struct.unpack(">H", data[sub_off : sub_off + 2])[0]

        if fmt == 4:
            seg_count = struct.unpack(">H", data[sub_off + 6 : sub_off + 8])[0] // 2
            end_codes_off = sub_off + 14
            start_codes_off = end_codes_off + seg_count * 2 + 2
            id_delta_off = start_codes_off + seg_count * 2
            id_range_off = id_delta_off + seg_count * 2

            for seg in range(seg_count):
                end_code = struct.unpack(">H", data[end_codes_off + seg * 2 : end_codes_off + seg * 2 + 2])[0]
                start_code = struct.unpack(">H", data[start_codes_off + seg * 2 : start_codes_off + seg * 2 + 2])[0]
                id_delta = struct.unpack(">h", data[id_delta_off + seg * 2 : id_delta_off + seg * 2 + 2])[0]
                range_off_pos = id_range_off + seg * 2
                range_off = struct.unpack(">H", data[range_off_pos : range_off_pos + 2])[0]

                if start_code == 0xFFFF and end_code == 0xFFFF:
                    continue

                for cp in range(start_code, end_code + 1):
                    if range_off == 0:
                        glyph_id = (cp + id_delta) & 0xFFFF
                    else:
                        glyph_pos = range_off_pos + range_off + (cp - start_code) * 2
                        glyph_id = struct.unpack(">H", data[glyph_pos : glyph_pos + 2])[0]
                        if glyph_id != 0:
                            glyph_id = (glyph_id + id_delta) & 0xFFFF
                    if glyph_id != 0:
                        codepoints.add(cp)

        elif fmt == 12:
            num_groups = struct.unpack(">I", data[sub_off + 12 : sub_off + 16])[0]
            groups_off = sub_off + 16
            for g in range(num_groups):
                start_cp, end_cp, start_glyph = struct.unpack(
                    ">III", data[groups_off + g * 12 : groups_off + g * 12 + 12]
                )
                if start_glyph != 0 or end_cp > start_cp:
                    for cp in range(start_cp, end_cp + 1):
                        if start_glyph + (cp - start_cp) != 0:
                            codepoints.add(cp)

    return codepoints


def load_ui_glyphs() -> set[int]:
    glyphs: set[int] = set()
    for font_path in UI_FONT_PATHS:
        if not font_path.is_file():
            print(f"WARNING: font not found: {font_path}", file=sys.stderr)
            continue
        glyphs |= parse_ttf_cmap(font_path)
    return glyphs


def is_cjk(cp: int) -> bool:
    return (
        0x4E00 <= cp <= 0x9FFF
        or 0x3400 <= cp <= 0x4DBF
        or 0xF900 <= cp <= 0xFAFF
        or 0x3000 <= cp <= 0x303F
    )


def is_control_char(cp: int) -> bool:
    if cp in (0x09, 0x0A, 0x0D):
        return False
    return cp < 0x20 or (0x7F <= cp <= 0x9F)


def is_allowed_missing_glyph(rel_path: str, cp: int) -> bool:
    if any(rel_path.startswith(prefix) for prefix in MISSING_GLYPH_ALLOWLIST_PATH_PREFIXES):
        return True
    allowed = MISSING_GLYPH_ALLOWLIST_EXACT_FILES.get(rel_path)
    if allowed and cp in allowed:
        return True
    if rel_path in CJK_ALLOWLIST_FILES and is_cjk(cp):
        return True
    return False


def format_cp(ch: str) -> str:
    cp = ord(ch)
    name = unicodedata.name(ch, "UNKNOWN")
    return f"U+{cp:04X} ({name})"


def strip_yaml_comment(line: str) -> str:
    """Return the portion of a YAML line before any unquoted # comment."""
    in_single = False
    in_double = False
    escape = False
    for idx, ch in enumerate(line):
        if escape:
            escape = False
            continue
        if in_double and ch == "\\":
            escape = True
            continue
        if ch == "'" and not in_double:
            in_single = not in_single
        elif ch == '"' and not in_single:
            in_double = not in_double
        elif ch == "#" and not in_single and not in_double:
            if idx == 0 or line[idx - 1].isspace():
                return line[:idx]
    return line


def process_file(
    path: Path,
    ui_glyphs: set[int],
    fix: bool,
    check_homoglyphs: bool,
) -> tuple[list[str], bool]:
    rel_path = path.relative_to(ROOT).as_posix()
    ext = path.suffix.lower()
    raw = path.read_text(encoding="utf-8")
    lines = raw.splitlines(keepends=True)

    errors: list[str] = []
    changed = False
    new_lines: list[str] = []

    for lineno, line in enumerate(lines, start=1):
        stripped = line.lstrip("\ufeff").lstrip()
        is_comment_line = stripped.startswith("#")

        if check_homoglyphs and ext == ".ftl" and not is_comment_line:
            # Strip Fluent placeholders/tags like {$var} or [color=...] before mixed-script check.
            cleaned = re.sub(r"\{[^}]*\}|\[[^\]]*\]", " ", line)
            for match in LATIN_LOOKALIKE_PAIRS.finditer(cleaned):
                errors.append(
                    f"::warning file={rel_path},line={lineno}::"
                    f"Mixed Latin/Cyrillic characters `{match.group(0)}` -> `{line.strip()}`"
                )

        if not INTERESTING_CHARS_RE.search(line):
            if fix:
                new_lines.append(line)
            continue

        comment_cut = len(line)
        if ext == ".yml":
            comment_cut = len(strip_yaml_comment(line))
        elif ext == ".ftl" and is_comment_line:
            comment_cut = 0

        updated_chars: list[str] | None = [] if fix else None
        line_changed = False
        last_copied = 0

        for match in INTERESTING_CHARS_RE.finditer(line):
            idx = match.start()
            col = idx + 1
            ch = match.group(0)
            cp = ord(ch)

            if cp in FORBIDDEN_CHARS:
                replacement = FORBIDDEN_CHARS[cp]
                if fix and replacement is not None and updated_chars is not None:
                    updated_chars.append(line[last_copied:idx])
                    updated_chars.append(replacement)
                    last_copied = idx + 1
                    line_changed = True
                    continue
                errors.append(
                    f"::error file={rel_path},line={lineno},col={col}::"
                    f"Forbidden char {format_cp(ch)} -> `{line.strip()}`"
                )
                continue

            if is_control_char(cp):
                errors.append(
                    f"::error file={rel_path},line={lineno},col={col}::"
                    f"Control char {format_cp(ch)}"
                )
                continue

            if idx < comment_cut and cp not in ui_glyphs and not is_allowed_missing_glyph(rel_path, cp):
                errors.append(
                    f"::error file={rel_path},line={lineno},col={col}::"
                    f"Missing glyph in UI NotoSans stack: {format_cp(ch)} -> `{line.strip()}`"
                )

        if fix:
            if line_changed and updated_chars is not None:
                changed = True
                updated_chars.append(line[last_copied:])
                new_lines.append("".join(updated_chars))
            else:
                new_lines.append(line)

    if fix and changed:
        # Preserve LF endings cleanly without introducing CRLF.
        newline = "\n"
        content = "".join(new_lines).replace("\r\n", "\n")
        with path.open("w", encoding="utf-8", newline=newline) as f:
            f.write(content)

    return errors, changed


def iter_target_files() -> list[Path]:
    files: list[Path] = []
    for base_dir, ext in SCAN_DIRS:
        if not base_dir.exists():
            continue
        for root, _, filenames in os.walk(base_dir):
            for name in filenames:
                if name.endswith(ext):
                    p = Path(root) / name
                    if p.is_file():
                        files.append(p)
    files.sort()
    return files


def main() -> int:
    parser = argparse.ArgumentParser(description="Check locale/prototype files for bad Unicode characters.")
    parser.add_argument("--fix", action="store_true", help="Automatically replace fixable characters (U+2011 -> -, U+00A0 -> space, etc.).")
    parser.add_argument("--homoglyphs", action="store_true", help="Also warn on mixed Latin/Cyrillic adjacent letters in .ftl files.")
    args = parser.parse_args()

    ui_glyphs = load_ui_glyphs()
    if not ui_glyphs:
        print("ERROR: failed to load UI font glyphs.", file=sys.stderr)
        return 2

    all_errors: list[str] = []
    fixed_files: list[str] = []

    for path in iter_target_files():
        errors, changed = process_file(path, ui_glyphs, fix=args.fix, check_homoglyphs=args.homoglyphs)
        if changed:
            fixed_files.append(path.relative_to(ROOT).as_posix())
        all_errors.extend(errors)

    if fixed_files:
        print(f"Fixed {len(fixed_files)} file(s):")
        for f in fixed_files:
            print(f"  {f}")

    if all_errors:
        for err in all_errors:
            print(err)
        print(f"Found {len(all_errors)} issue(s).", file=sys.stderr)
        return 1

    print("Locale and prototype Unicode check passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
