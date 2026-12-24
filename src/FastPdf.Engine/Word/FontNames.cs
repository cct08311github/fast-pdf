namespace FastPdf.Engine.Word;

/// <summary>PDF files use names of font files. Word needs the names that people see.</summary>
internal static class FontNames
{
    private static readonly (string Start, string Name, bool Asian)[] Known =
    [
        ("DFKai", "標楷體", true), ("BiauKai", "標楷體", true), ("標楷體", "標楷體", true), ("PMingLiU", "新細明體", true), ("新細明體", "新細明體", true), ("MingLiU", "細明體", true), ("細明體", "細明體", true),
        ("MicrosoftJhengHei", "微軟正黑體", true), ("微軟正黑體", "微軟正黑體", true), ("MicrosoftYaHei", "Microsoft YaHei", true), ("SimSun", "SimSun", true), ("宋体", "SimSun", true), ("NSimSun", "NSimSun", true),
        ("SimHei", "SimHei", true), ("黑体", "SimHei", true), ("KaiTi", "KaiTi", true), ("楷体", "KaiTi", true), ("FangSong", "FangSong", true), ("仿宋", "FangSong", true),
        ("NotoSansCJK", "微軟正黑體", true), ("NotoSansTC", "微軟正黑體", true), ("SourceHanSans", "微軟正黑體", true), ("PingFang", "微軟正黑體", true), ("NotoSerifCJK", "新細明體", true), ("SourceHanSerif", "新細明體", true),
        ("TimesNewRoman", "Times New Roman", false), ("Times", "Times New Roman", false), ("LiberationSerif", "Times New Roman", false), ("ArialNarrow", "Arial Narrow", false), ("Arial", "Arial", false), ("Helvetica", "Arial", false), ("LiberationSans", "Arial", false),
        ("CourierNew", "Courier New", false), ("Courier", "Courier New", false), ("LiberationMono", "Courier New", false), ("Calibri", "Calibri", false), ("CambriaMath", "Cambria Math", false), ("Cambria", "Cambria", false),
        ("NimbusRom", "Times New Roman", false), ("NimbusSan", "Arial", false), ("NimbusMon", "Courier New", false), ("Nimbus", "Times New Roman", false),
        ("CMTT", "Courier New", false), ("SFTT", "Courier New", false), ("LMMono", "Courier New", false), ("txtt", "Courier New", false), ("CMSS", "Arial", false), ("LMSans", "Arial", false), ("CM", "Times New Roman", false), ("SFRM", "Times New Roman", false), ("LMRoman", "Times New Roman", false),
    ];

    /// <summary>Other fonts that come with Windows or Office.</summary>
    private static readonly string[] Common =
    [
        "Segoe UI", "Verdana", "Tahoma", "Georgia", "Garamond", "Palatino Linotype", "Book Antiqua", "Bookman Old Style", "Consolas", "Century", "Century Gothic", "Century Schoolbook", "Trebuchet MS",
        "Candara", "Constantia", "Corbel", "Franklin Gothic Book", "Franklin Gothic Medium", "Gill Sans MT", "Impact", "Lucida Console", "Lucida Sans Unicode", "Comic Sans MS", "Symbol", "Wingdings", "Webdings", "Aptos", "Malgun Gothic", "Meiryo", "MS Gothic", "MS Mincho", "Yu Gothic",
    ];

    public static bool IsAsian(string name) => Known.Any(k => k.Asian && k.Name == name);

    /// <summary>A font that the computer of the reader is likely to have.</summary>
    public static string Find(TextLook look, bool asian)
    {
        var name = look.Font.Length > 7 && look.Font[6] == '+' ? look.Font[7..] : look.Font;
        var tight = name.Replace(" ", "");
        foreach (var known in Known)
            if (tight.StartsWith(known.Start, StringComparison.OrdinalIgnoreCase)) return known.Name;
        if (Common.Where(c => tight.StartsWith(c.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)).MaxBy(c => c.Length) is { } common) return common;
        // A name in Chinese is the name that people see.
        if (name.Any(c => Letters.IsAsian(c)) && !name.Contains('\uFFFD')) return name.Split('-', ',')[0];
        if (asian) return look.Kind == FontKind.Serif ? "新細明體" : "微軟正黑體";
        return look.Kind switch { FontKind.Fixed => "Courier New", FontKind.Serif => "Times New Roman", _ => "Arial" };
    }
}
