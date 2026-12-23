"""Writes tests/FastPdf.Tests/fixtures/features.pdf, locked.pdf and circle.pdf. Needs reportlab and pikepdf."""
import io
import pathlib

import pikepdf
from pikepdf import Array, Dictionary, Name, String
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.cidfonts import UnicodeCIDFont
from reportlab.pdfgen import canvas

out = pathlib.Path(__file__).parent.parent / "tests/FastPdf.Tests/fixtures"
pdfmetrics.registerFont(UnicodeCIDFont("MSung-Light"))
raw = io.BytesIO()
c = canvas.Canvas(raw, pagesize=(595, 842), invariant=1)
c.setFont("MSung-Light", 14)
c.drawString(72, 760, "本辦法適用於外匯風")
c.drawString(72, 740, "險管理作業，ＡＢＣ　１２３ 與 abc 相同。")
c.setFont("Helvetica", 14)
c.drawString(72, 700, "Interest Rate Swap and interest rate cap")
c.drawString(72, 660, "Go to page 3")
c.drawString(72, 640, "Open the web site")
c.showPage()
c.setFont("Helvetica", 14)
c.drawString(72, 760, "Turned page with swap text")
c.showPage()
c.rect(100, 100, 200, 200, fill=1)
c.showPage()
c.save()

pdf = pikepdf.open(io.BytesIO(raw.getvalue()))
one, two, three = pdf.pages


def link(rect, **action):
    return pdf.make_indirect(Dictionary(Type=Name.Annot, Subtype=Name.Link, Rect=Array(rect), Border=Array([0, 0, 0]), **action))


one.Annots = Array([
    link([72, 655, 160, 675], Dest=Array([three.obj, Name.XYZ, 0, 300, 0])),
    link([72, 635, 180, 655], A=Dictionary(S=Name.URI, URI=String("https://example.com/a?b=1"))),
    link([200, 635, 260, 655], A=Dictionary(S=Name.Launch, F=String("calc.exe"))),
])
two.Rotate = 90
mark = pdf.make_indirect(Dictionary(Type=Name.Annot, Subtype=Name.Highlight, Rect=Array([72, 755, 150, 775]), C=Array([0, 1, 0]), F=4,
                                    QuadPoints=Array([72, 775, 150, 775, 72, 755, 150, 755]), Contents=String("外部註解"), T=String("別人")))
popup = pdf.make_indirect(Dictionary(Type=Name.Annot, Subtype=Name.Popup, Rect=Array([300, 700, 400, 760]), Parent=mark))
mark.Popup = popup
reply = pdf.make_indirect(Dictionary(Type=Name.Annot, Subtype=Name.Text, Rect=Array([72, 755, 90, 775]), IRT=mark, Contents=String("回覆"), F=4))
two.Annots = Array([mark, popup, reply])

with pdf.open_outline() as outline:
    first = pikepdf.OutlineItem("第一章 總則", 0)
    first.children.append(pikepdf.OutlineItem("第一節", 1, "XYZ", top=760))
    outline.root.append(first)
    outline.root.append(pikepdf.OutlineItem("第二章", action=Dictionary(S=Name.GoTo, D=Array([three.obj, Name.Fit]))))
options = dict(deterministic_id=True, object_stream_mode=pikepdf.ObjectStreamMode.disable)
pdf.save(out / "features.pdf", **options)
nothing = pikepdf.Permissions(extract=False, modify_annotation=False, modify_assembly=False, modify_form=False, modify_other=False)
pdf.save(out / "locked.pdf", encryption=pikepdf.Encryption(owner="own", user="", allow=nothing))

# Bookmarks that point back to themselves.
item = pdf.Root.Outlines.First
item.Next = item
item.First.First = item
pdf.save(out / "circle.pdf", **options)
