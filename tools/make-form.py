"""Writes tests/FastPdf.Tests/fixtures/form.pdf. Needs reportlab and pikepdf."""
import io
import pathlib

import pikepdf
from pikepdf import Array, Dictionary, String
from reportlab.pdfgen import canvas

out = pathlib.Path(__file__).parent.parent / "tests/FastPdf.Tests/fixtures/form.pdf"
raw = io.BytesIO()
c = canvas.Canvas(raw, pagesize=(595, 842), invariant=1)
for page in range(2):
    c.setFont("Helvetica", 12)
    for y, label in ((760, "Name"), (700, "Notes"), (600, "Agree"), (570, "Choice"), (520, "City"), (470, "Fixed")):
        c.drawString(72, y, label)
    f = c.acroForm
    plain = dict(borderWidth=1, fontName="Helvetica", fontSize=12, forceBorder=True)
    f.textfield(name="name", x=150, y=750, width=250, height=24, **plain)
    if page == 0:
        f.textfield(name="notes", x=150, y=630, width=250, height=90, fieldFlags="multiline", **plain)
        f.checkbox(name="agree", x=150, y=595, size=18)
        f.radio(name="kind", value="a", x=150, y=565, size=18)
        f.radio(name="kind", value="b", x=190, y=565, size=18)
        f.choice(name="city", value="Taipei", options=["Taipei", "Tainan", "Kaohsiung"], x=150, y=510, width=150, height=24, **plain)
        f.textfield(name="fixed", value="cannot change", x=150, y=460, width=250, height=24, fieldFlags="readOnly", **plain)
    c.showPage()
c.save()

# One field that shows on both pages, the way form editors write it.
pdf = pikepdf.open(io.BytesIO(raw.getvalue()))
fields = pdf.Root.AcroForm.Fields
both = [f for f in fields if str(f.get("/T", "")) == "name"]
parent = pdf.make_indirect(Dictionary(T=String("name"), FT=both[0].FT, DA=both[0].DA, V=String(""), Kids=Array(both)))
for widget in both:
    for key in ("/T", "/FT", "/V", "/DV", "/TU"):
        if key in widget:
            del widget[key]
    widget.Parent = parent
pdf.Root.AcroForm.Fields = Array([parent] + [f for f in fields if f.objgen not in [b.objgen for b in both]])
pdf.save(out, deterministic_id=True)
