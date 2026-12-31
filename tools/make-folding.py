"""Writes src/FastPdf.Engine/FoldingTable.cs: characters that Unicode NFKC replaces, for searching.

.NET's own Normalize does nothing in a program built without the ICU data files, so the table is built here.
To reproduce FastPdf 1.8.2, use Python with unicodedata.unidata_version == "16.0.0".
"""
import pathlib
import unicodedata

SKIP = [(0xAC00, 0xD7A3), (0xD800, 0xF8FF), (0xFB50, 0xFDFF), (0xFE70, 0xFEFE)]  # Hangul, private use, Arabic forms

pairs = []
for code in range(0x80, 0x10000):
    if any(a <= code <= b for a, b in SKIP):
        continue
    char = chr(code)
    folded = unicodedata.normalize("NFKC", char)
    if folded != char and len(folded) <= 8 and "\x00" not in folded:
        pairs.append(char + folded)

# Older Unicode databases can omit entries. Check before opening the output file.
if len(pairs) != 2241:
    raise SystemExit(
        f"Unicode {unicodedata.unidata_version} produced {len(pairs)} entries, expected 2241. "
        "Table left unchanged. Use Unicode 16.0.0 to reproduce this version."
    )
if unicodedata.unidata_version != "16.0.0":
    print(f"Warning: using Unicode {unicodedata.unidata_version} instead of 16.0.0. Check the generated diff.")

# C# consumes exactly four digits after \u. A replacement can be outside the BMP.
escaped = "".join(
    f"\\u{code:04X}" if code <= 0xFFFF else f"\\U{code:08X}"
    for code in map(ord, "\x00".join(pairs))
)
path = pathlib.Path(__file__).parent.parent / "src/FastPdf.Engine/FoldingTable.cs"
path.write_text(
    "// Written by tools/make-folding.py. Do not edit by hand.\n"
    "namespace FastPdf.Engine;\n\n"
    "internal static class FoldingTable\n{\n"
    "    /// <summary>Entries separated by a zero character: the character, then its replacement.</summary>\n"
    f'    public const string Entries = "{escaped}";\n'
    "}\n",
    encoding="utf-8",
)
print(len(pairs), "entries")
