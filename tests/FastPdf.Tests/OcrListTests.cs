using FastPdf.Ocr;
using Xunit;

namespace FastPdf.Tests;

/// <summary>The list that turns simplified characters into the forms that Taiwan writes.</summary>
public sealed class OcrListTests
{
    [Fact]
    public void Characters_that_Taiwan_writes_as_they_are_stay()
    {
        const string both = "峰床秘群雇霉灶痴晒并么粽肴苧虱", forms = "峯牀祕羣僱黴竈癡曬並併麼糉餚薴蝨";
        string[] characters = ["", .. (both + forms).Select(c => c.ToString())];
        var (traditional, only) = LineReader.Forms(characters);
        Assert.Empty(traditional.Keys.Select(c => characters[c]));
        foreach (var character in both.Replace("苧", "")) Assert.DoesNotContain(character.ToString(), only);
    }

    [Fact]
    public void A_simplified_character_becomes_the_form_that_Taiwan_writes()
    {
        const string simplified = "为众伪启参坝妫娴沩滟绷缰腭药赝针钵鲇麺";
        const string taiwan = "為眾偽啟參壩媯嫻溈灩繃韁顎藥贗針缽鯰麵";
        const string others = "爲衆僞啓蔘垻嬀嫺嫻潙灧綳繮齶葯贋鍼鉢鮎麪";
        string[] characters = ["", .. (simplified + taiwan + others).Distinct().Select(c => c.ToString())];
        var (traditional, _) = LineReader.Forms(characters);
        foreach (var (from, to) in simplified.Zip(taiwan))
            Assert.Equal(to.ToString(), characters[traditional[Array.IndexOf(characters, from.ToString())].Single()]);
    }
}
