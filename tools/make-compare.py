"""Makes the pairs of documents for the tests of the comparison. Needs reportlab, Pillow, numpy and the WenQuanYi Zen Hei font."""
import io, pathlib, sys
import numpy as np
from PIL import Image, ImageDraw, ImageFont
from reportlab.lib.utils import ImageReader
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.pdfgen import canvas

FONT = "/usr/share/fonts/truetype/wqy/wqy-zenhei.ttc"
OUT = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else "tests/FastPdf.Tests/fixtures")
W, H = 595, 842
pdfmetrics.registerFont(TTFont("Zen", FONT, subfontIndex=0))

CLAUSES = [
    "第一條　本契約由甲方與乙方共同訂立，雙方應本誠信原則履行各項義務，並指定專人負責聯繫。",
    "第二條　乙方應於簽約後 30 日內完成系統安裝，並提供操作手冊及教育訓練至少 12 小時。",
    "第三條　本案總價為新臺幣 1,250,000 元整，分三期支付，每期於驗收合格後十五日內撥付。",
    "第四條　乙方提供之軟體如有瑕疵，應於接獲通知後二十四小時內回應，並於三個工作日內修復。",
    "第五條　雙方對於因履行本契約所知悉之資料負保密義務，契約終止後仍繼續有效。",
    "第六條　The service level is 99.5% per month, measured by the monitoring tool of the buyer.",
    "第七條　任一方違反本契約之約定，經他方書面催告後仍未改正者，他方得終止契約並請求賠償。",
    "第八條　本契約未盡事宜，依相關法令及一般商業慣例辦理，並以臺灣臺北地方法院為第一審管轄法院。",
]
FILL = "本項說明第{0}點：作業單位應依既定程序辦理登錄、覆核與歸檔，並保存完整紀錄供日後查考，編號為 K{0:03}。"


def body(new):
    text = list(CLAUSES)
    if new:
        text[1] = text[1].replace("30 日", "45 日")
        text[2] = text[2].replace("1,250,000", "1,320,000")
        text[5] = text[5].replace("99.5%", "99.9%")
        del text[3]
        text.insert(1, "增訂條款　乙方不得將本契約之全部或一部轉包予第三人，但經甲方事先書面同意者不在此限。")
        text.append(text.pop(4))  # The clause on secrecy goes to the end.
    out = []
    for i, clause in enumerate(text):
        out.append(clause)
        number = [c for c in CLAUSES if c[:3] == clause[:3]]
        start = CLAUSES.index(number[0]) * 6 if number else None
        if start is not None:
            out += [FILL.format(n) for n in range(start + 1, start + 7)]
    return out


def text_file(name, new):
    c = canvas.Canvas(str(OUT / name), pagesize=(W, H), invariant=1)
    page = 0

    def begin():
        nonlocal page
        page += 1
        c.setFont("Zen", 9)
        c.drawString(60, H - 40, "委外合作契約書　" + ("修訂二版" if new else "初版"))
        c.drawCentredString(W / 2, 30, f"第 {page} 頁")
        c.setFont("Zen", 12)
        return H - 80

    y = begin()
    for paragraph in body(new):
        line = ""
        for ch in paragraph + "\n":
            if ch == "\n" or pdfmetrics.stringWidth(line + ch, "Zen", 12) > W - 120:
                if y < 70:
                    c.showPage()
                    y = begin()
                c.drawString(60, y, line)
                y -= 20
                line = "" if ch == "\n" else ch
            else:
                line += ch
        y -= 6
    c.save()


def sheet(lines, stamp=False):
    """A printed page at 150 dots per inch."""
    s = 150 / 72
    image = Image.new("L", (int(W * s), int(H * s)), 255)
    draw = ImageDraw.Draw(image)
    font = ImageFont.truetype(FONT, int(12 * s))
    for i, line in enumerate(lines):
        draw.text((60 * s, (80 + i * 26) * s), line, 0, font=font)
    if stamp:
        draw.ellipse((400 * s, 640 * s, 480 * s, 720 * s), outline=60, width=5)
        draw.text((418 * s, 668 * s), "核准", 60, font=ImageFont.truetype(FONT, int(20 * s)))
    return image


def scan(image, seed, angle, move, paper):
    """What a scanner makes of it: a little turned, moved, gray and grainy."""
    rng = np.random.default_rng(seed)
    turned = image.rotate(angle, Image.BICUBIC, translate=move, fillcolor=255)
    pixels = np.asarray(turned, float) / 255 * (paper - 25) + 25 + rng.normal(0, 5, (turned.height, turned.width))
    out = io.BytesIO()
    Image.fromarray(np.clip(pixels, 0, 255).astype("uint8")).save(out, "JPEG", quality=60)
    out.seek(0)
    return ImageReader(out)


def scan_file(name, pages):
    c = canvas.Canvas(str(OUT / name), pagesize=(W, H), invariant=1)
    for page in pages:
        c.drawImage(page, 0, 0, W, H)
        c.showPage()
    c.save()


def lines(page, amount="48,500"):
    return [f"附件{'一二三四'[page]}　設備清冊"] + [f"{i + 1:02}　{'主機鍵盤螢幕線材印表機伺服器'[(page * 5 + i) % 12:][:3]}　數量 {(page * 7 + i * 3) % 9 + 1}　序號 P{page}{i * 37 % 100:02}" for i in range(20)] + [f"合計金額 {amount} 元"]


if __name__ == "__main__":
    text_file("contract-old.pdf", False)
    text_file("contract-new.pdf", True)
    scan_file("scan-old.pdf", [scan(sheet(lines(0)), 1, 0, (0, 0), 250), scan(sheet(lines(1)), 2, 0.25, (4, -6), 245)])
    scan_file("scan-new.pdf", [
        scan(sheet(lines(0, "46,500")), 3, -0.3, (12, 9), 235),
        scan(sheet(lines(2)), 4, 0.1, (0, 5), 250),
        scan(sheet(lines(1), stamp=True), 5, -0.1, (-9, 7), 240)])
