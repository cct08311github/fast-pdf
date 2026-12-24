"""Makes src/FastPdf.Engine/EmptyFont.cs. Needs fontTools."""
import base64
import io
from fontTools.fontBuilder import FontBuilder
from fontTools.pens.ttGlyphPen import TTGlyphPen

# A line there and back has a size, which programs use to select text, but no area to paint.
pen = TTGlyphPen(None)
pen.moveTo((0, -200))
pen.lineTo((1000, 800))
pen.closePath()
names = ['.notdef', 'blank']
glyph = pen.glyph()
build = FontBuilder(1000, isTTF=True)
build.setupGlyphOrder(names)
build.setupCharacterMap({})
build.setupGlyf({name: glyph for name in names})
build.setupHorizontalMetrics({name: (1000, 0) for name in names})
build.setupHorizontalHeader(ascent=800, descent=-200)
build.setupNameTable({'familyName': 'FastPdfRead', 'styleName': 'Regular', 'psName': 'FastPdfRead'})
build.setupOS2(sTypoAscender=800, usWinAscent=800, usWinDescent=200)
build.setupPost(keepGlyphNames=False)
build.font['head'].created = build.font['head'].modified = 0
build.font.recalcTimestamp = False
data = io.BytesIO()
build.save(data)
text = base64.b64encode(data.getvalue()).decode()
lines = [text[i:i + 120] for i in range(0, len(text), 120)]
with open('src/FastPdf.Engine/EmptyFont.cs', 'w', newline='\n') as out:
    out.write('''namespace FastPdf.Engine;

/// <summary>A TrueType font whose only character has a size but draws nothing. Made by tools/make-empty-font.py.</summary>
internal static class EmptyFont
{
    public static byte[] Data { get; } = Convert.FromBase64String(
        "''' + '" +\n        "'.join(lines) + '''");
}
''')
