using System.Text.RegularExpressions;

namespace FastPdf.Engine;

public enum PersonalDataKind { IdNumber, Passport, Card, Account, Mobile, Phone, Email, Address, Birthday, Name, TaxId }

/// <summary>Something that looks like personal data. A person has to decide whether it is.</summary>
/// <param name="IsCertain">The number has a check digit, and it is right.</param>
public sealed record PersonalDataHit(PersonalDataKind Kind, SearchHit Place, bool IsCertain);

/// <summary>
/// Looks for personal data in text that was prepared for searching: lower case, half-width, and without spaces next to
/// Chinese characters. It finds candidates; it can miss some and it can be wrong.
/// </summary>
internal static partial class PersonalData
{
    public readonly record struct Match(PersonalDataKind Kind, int Start, int Length, bool IsCertain);

    private const int MaxPerPage = 2000;
    private const RegexOptions Options = RegexOptions.CultureInvariant;
    private const string Start = "(?<![a-z0-9])", End = "(?![a-z0-9])", Chinese = "[\\u4e00-\\u9fff]";

    [GeneratedRegex(Start + "[a-z][ -]?[1289a-d](?:[ -]?[0-9]){8}" + End, Options, 2000)] private static partial Regex IdNumber();
    [GeneratedRegex("護照[^0-9a-z]{0,10}(?<v>[a-z]{0,2}[0-9]{7,9})" + End, Options, 2000)] private static partial Regex Passport();
    [GeneratedRegex("(?:統一編號|統編|稅籍編號)[^0-9a-z]{0,8}(?<v>[0-9]{8})(?![0-9])", Options, 2000)] private static partial Regex TaxId();
    [GeneratedRegex("(?:帳號|帳戶|賬號|账号|账户|account(?: no\\.?| number)?|a/c)[^0-9a-z]{0,12}(?<v>[0-9](?:[ -]?[0-9]){5,19})(?![0-9])", Options, 2000)] private static partial Regex LabelledAccount();
    [GeneratedRegex("(?<![0-9a-z.,/-])(?:[0-9]{10,19}|[0-9]{2,6}(?:-[0-9]{2,9}){1,4}|[0-9]{4}(?: [0-9]{4}){3}|[0-9]{4} [0-9]{6} [0-9]{4,5})(?![0-9a-z,/-]|\\.[0-9]|(?<= [0-9]{4,5}) [0-9])", Options, 2000)] private static partial Regex LongNumber();
    /// <summary>Other numbers often follow in the same line, such as the month until which the card is valid.</summary>
    [GeneratedRegex("(?<![0-9a-z.,/-])(?:[0-9]{13,19}|[0-9]{4}(?<s>[ -])[0-9]{4}\\k<s>[0-9]{4}\\k<s>[0-9]{1,7}|3[47][0-9]{2}(?<t>[ -])[0-9]{6}\\k<t>[0-9]{5})(?![0-9a-z])", Options, 2000)] private static partial Regex CardNumber();
    [GeneratedRegex("(?<![0-9])(?:\\+?886[ -]?|0)9[0-9]{2}[ -]?[0-9]{3}[ -]?[0-9]{3}(?![0-9])", Options, 2000)] private static partial Regex Mobile();
    [GeneratedRegex("(?<![0-9])(?:\\(0[2-8][0-9]{0,2}\\) ?|0[2-8][0-9]{0,2}[ -]|\\+?886[ -][2-8][0-9]{0,2}[ -])[0-9]{3,4}[ -]?[0-9]{3,4}(?: ?(?:#|分機|ext\\.?) ?[0-9]{1,5})?(?![0-9])", Options, 2000)] private static partial Regex Phone();
    [GeneratedRegex("(?<![a-z0-9._%+-])[a-z0-9._%+-]{1,64}@[a-z0-9-]{1,63}(?:\\.[a-z0-9-]{1,63}){1,5}", Options, 2000)] private static partial Regex Email();
    [GeneratedRegex("(?<v>" + Chinese + "{2}[縣市][^,;。，；、\\n]{2,40}?[0-9一二三四五六七八九十百]{1,5}號(?:之[0-9]{1,3})?(?:,? ?(?:地下)?[0-9一二三四五六七八九十]{1,3}樓(?:之[0-9]{1,3})?)?)", Options, 2000)] private static partial Regex Address();
    [GeneratedRegex("(?:出生|生日)[^0-9]{0,12}?(?<v>(?:民國 ?)?[0-9]{2,4} ?[年./-] ?[0-9]{1,2} ?[月./-] ?[0-9]{1,2}日?)(?![0-9])", Options, 2000)] private static partial Regex Birthday();
    [GeneratedRegex("(?:姓名|戶名|立書人|申請人|聯絡人)[:： ]{1,3}(?<v>" + Chinese + "{2,4}?)(?=身分|身份|性別|電話|手機|生日|出生|先生|小姐|女士|地址|帳號|統一|職稱|部門|日期|[^\\u4e00-\\u9fff]|$)", Options, 2000)] private static partial Regex Name();

    /// <summary>The space between a label and a name is gone by now. Only a usual family name tells it from other words.</summary>
    [GeneratedRegex("(?:姓名|戶名|立書人|申請人|聯絡人)(?<v>[陳林黃張李王吳劉蔡楊許鄭謝洪郭邱曾廖賴徐周葉蘇莊呂江何蕭羅高潘簡朱鍾游彭詹胡施沈余盧梁趙顏柯翁魏孫戴范方宋鄧杜傅侯曹薛丁卓阮馬董溫唐藍石蔣田康鄒白涂尤巫韓龔嚴袁鐘黎金阿陸倪夏童邵柳錢湯]" + Chinese + "{1,3}?)(?=身分|身份|性別|電話|手機|生日|出生|先生|小姐|女士|地址|帳號|統一|職稱|部門|日期|[^\\u4e00-\\u9fff]|$)", Options, 2000)] private static partial Regex NameWithoutColon();

    /// <summary>In the order of the text. Where two overlap the more telling kind wins, but a number that reaches further is kept too.</summary>
    public static List<Match> Find(string text) => Find(text, out _);

    /// <param name="more">There is more on the page than is returned.</param>
    public static List<Match> Find(string text, out bool more)
    {
        var full = false;
        var found = new List<Match>();
        void Add(PersonalDataKind kind, Regex regex, Func<string, bool?>? check = null)
        {
            // A short number can be a part of a long one. Then all of the long one has to be found.
            var isLong = kind == PersonalDataKind.Card || regex == LongNumber();
            for (var m = regex.Match(text); m.Success; m = m.NextMatch())
            {
                var value = m.Groups["v"] is { Success: true } group ? (Capture)group : m;
                var certain = check is null ? false : check(value.Value);
                if (certain is null || value.Length == 0) continue;
                var (from, to) = (value.Index, value.Index + value.Length);
                var over = found.Where(f => f.Start < to && from < f.Start + f.Length).ToArray();
                if (over.Length > 0 && (!isLong || over.Any(f => f.Kind is not (PersonalDataKind.Mobile or PersonalDataKind.Phone) || f.Start <= from && f.Start + f.Length >= to))) continue;
                // What is only partly inside stays, so nothing that was found gets lost.
                var inside = over.Where(f => f.Start >= from && f.Start + f.Length <= to).ToArray();
                if (found.Count - inside.Length >= MaxPerPage)
                {
                    full = true;
                    break;
                }
                else
                {
                    foreach (var part in inside) found.Remove(part);
                    found.Add(new Match(kind, from, value.Length, certain.Value));
                }
            }
        }
        Add(PersonalDataKind.Email, Email());
        Add(PersonalDataKind.IdNumber, IdNumber(), v => HasIdCheckDigit(Compact(v)));
        Add(PersonalDataKind.Passport, Passport());
        Add(PersonalDataKind.TaxId, TaxId());
        Add(PersonalDataKind.Account, LabelledAccount());
        Add(PersonalDataKind.Mobile, Mobile());
        Add(PersonalDataKind.Phone, Phone());
        Add(PersonalDataKind.Card, CardNumber(), v => Compact(v) is { Length: >= 13 and <= 19 } digits && HasLuhnCheckDigit(digits) ? true : null);
        Add(PersonalDataKind.Account, LongNumber(), v => Compact(v).Length >= 10 ? false : null);
        Add(PersonalDataKind.Address, Address());
        Add(PersonalDataKind.Birthday, Birthday());
        Add(PersonalDataKind.Name, Name());
        Add(PersonalDataKind.Name, NameWithoutColon());
        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        more = full;
        return found;
    }

    private static string Compact(string value) => value.Replace(" ", "").Replace("-", "");

    /// <summary>The check digit of Taiwan's identity cards and residence permits, also the old kind with two letters.</summary>
    internal static bool HasIdCheckDigit(string id)
    {
        // The numbers of the letters, in the order of the alphabet.
        ReadOnlySpan<int> letters = [10, 11, 12, 13, 14, 15, 16, 17, 34, 18, 19, 20, 21, 22, 35, 23, 24, 25, 26, 27, 28, 29, 32, 30, 31, 33];
        if (id.Length != 10 || id[0] is < 'a' or > 'z') return false;
        var first = letters[id[0] - 'a'];
        var second = id[1] is >= 'a' and <= 'z' ? letters[id[1] - 'a'] % 10 : id[1] - '0';
        var sum = first / 10 + first % 10 * 9 + second * 8;
        for (var i = 2; i < 9; i++) sum += (id[i] - '0') * (9 - i);
        return (sum + id[9] - '0') % 10 == 0;
    }

    internal static bool HasLuhnCheckDigit(string digits)
    {
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[^(i + 1)] - '0';
            if (i % 2 == 1) d = d * 2 > 9 ? d * 2 - 9 : d * 2;
            sum += d;
        }
        return sum % 10 == 0;
    }
}
