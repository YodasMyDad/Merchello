using Merchello.Core.Customers.Services;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// One person's values are found as whole values only, however the text around them is written.
/// </summary>
public class PersonalDataTextTests
{
    [Theory]
    [InlineData("jo@example.com", "maryjo@example.com")]
    [InlineData("jo@example.com", "mary.jo@example.com")]
    [InlineData("jo@example.com", "mary+jo@example.com")]
    [InlineData("jo@example.com", "mary-jo@example.com")]
    [InlineData("jo@example.com", "o'jo@example.com")]
    [InlineData("jo@example.com", "éjo@example.com")]
    [InlineData("jo@example.com", "jo@example.com.au")]
    [InlineData("jo@example.com", "jo@example.community")]
    [InlineData("jo@example.com", "jo@example.com-shop.org")]
    [InlineData("jo@example.com", "mary%2Bjo%40example.com")]
    [InlineData("jo@example.com", """{"email":"mary\u002Bjo@example.com"}""")]
    [InlineData("jo@example.com", "mary&#43;jo@example.com")]
    public void LongerAddress_IsNotTheShorterOne_AndTheReverse(string shorter, string longerInText)
    {
        PersonalDataText.ContainsEmail($"Email,Name\n{longerInText},Mary", [shorter]).ShouldBeFalse();
        PersonalDataText.ReplaceEmail(longerInText, shorter, "x").ShouldBe(longerInText);
        PersonalDataText.FindEmails(longerInText).ShouldNotContain(shorter);
        var longer = PersonalDataText.FindEmails(longerInText).Distinct().ShouldHaveSingleItem();

        PersonalDataText.ContainsEmail(shorter, [longer]).ShouldBeFalse();
        PersonalDataText.ContainsEmail(longerInText, [longer]).ShouldBeTrue();
        PersonalDataText.ReplaceEmail(longerInText, longer, "x").ShouldNotContain("jo", Case.Insensitive);
    }

    [Theory]
    [InlineData("jo+shop@example.com")]
    [InlineData("JO+Shop@Example.COM")]
    [InlineData("Jo+Shop@Example.Com")]
    [InlineData("\"jo+shop@example.com\",\"Jo\"")]
    [InlineData("Jo,jo+shop@example.com;other@example.com")]
    [InlineData("Jo <jo+shop@example.com>")]
    [InlineData("'jo+shop@example.com'")]
    [InlineData("mailto:jo+shop@example.com?subject=Hi")]
    [InlineData("email=jo+shop@example.com&page=1")]
    [InlineData("Write to jo+shop@example.com.")]
    [InlineData("Write to jo+shop@example.com. Thanks")]
    [InlineData("jo+shop@example.com.Thanks")]
    [InlineData("jo+shop@example.com.csv")]
    [InlineData("jo+shop@example.com_2026.csv")]
    [InlineData("""{"email":"jo\u002Bshop@example.com"}""")]
    [InlineData("""{"email":"jo\u002bshop\u0040example.com"}""")]
    [InlineData("""{"text":"Email\njo+shop@example.com\nEnd"}""")]
    [InlineData("""{"json":"{\"email\":\"jo\\u002Bshop@example.com\"}"}""")]
    [InlineData("""SHOP\jo+shop@example.com""")]
    [InlineData("https://shop.example/?email=jo%2Bshop%40example.com&x=1")]
    [InlineData("https://shop.example/?next=%2Fa%3Femail%3Djo%252Bshop%2540example.com")]
    [InlineData("&lt;jo&#43;shop&#x40;example.com&gt;")]
    public void Address_IsFoundAndReplaced_HoweverItIsWritten(string text)
    {
        const string email = "jo+shop@example.com";

        PersonalDataText.ContainsEmail(text, [email]).ShouldBeTrue();
        PersonalDataText.FindEmails(text).ShouldContain(email);

        var replaced = PersonalDataText.ReplaceEmail(text, email, "gone");
        replaced.ShouldContain("gone");
        replaced.ShouldNotContain("shop@", Case.Insensitive);
        replaced.ShouldNotContain("bshop", Case.Insensitive);
        PersonalDataText.ContainsEmail(replaced, [email]).ShouldBeFalse();
    }

    /// <summary>
    /// The text can be read as this address, or as someone else's. It is reported, and never changed.
    /// </summary>
    [Theory]
    [InlineData("jo@example.com", "_jo@example.com")]
    [InlineData("jo@example.com", "_jo@example.com_")]
    [InlineData("jo@example.com", "-jo@example.com")]
    [InlineData("jo@example.com", "email=_jo@example.com")]
    [InlineData("_jo@example.com", "__jo@example.com")]
    [InlineData("sales@example.com", "jo/sales@example.com")]
    [InlineData("co@example.com", "jo&co@example.com")]
    [InlineData("co@example.com", "?email=jo&co@example.com")]
    [InlineData("a@example.com", "jo!a@example.com")]
    [InlineData("a@example.com", "jo#a@example.com")]
    [InlineData("ick@example.com", """SHOP\nick@example.com""")]
    [InlineData("jo%2bshop@example.com", "jo%2bshop@example.com")]
    [InlineData("jo@example.com", "jo@example.com-old")]
    [InlineData("jo@example.com", "jo@example.com.Au")]
    public void AddressThatCanBeSomeoneElses_IsReported_AndNeverReplaced(string email, string text)
    {
        PersonalDataText.FindEmail(text, [email]).ShouldBe(PersonalDataMatch.Possible);
        PersonalDataText.FindEmailMatches(text).ShouldContain((email, PersonalDataMatch.Possible));
        PersonalDataText.ReplaceEmail(text, email, "x").ShouldBe(text);
    }

    [Theory]
    [InlineData("jo@example.com", "https://shop.example/unsubscribe/jo@example.com", "https://shop.example/unsubscribe/x")]
    [InlineData("jo@example.com", "ann@example.org/jo@example.com", "ann@example.org/x")]
    [InlineData("jo@example.com", "*jo@example.com*", "*x*")]
    [InlineData("jo@example.com", "email='jo@example.com'", "email='x'")]
    [InlineData("_jo_@example.com", "Mail _jo_@example.com!", "Mail x!")]
    [InlineData("jo@example.com", "JO@EXAMPLE.COM.Thanks", "x.Thanks")]
    [InlineData("jo@example.com", "jo@example.com...", "x...")]
    [InlineData("ick@example.com", """{"text":"Mail\nick@example.com"}""", """{"text":"Mail\nx"}""")]
    [InlineData("nick@example.com", """SHOP\nick@example.com""", """SHOP\x""")]
    public void AddressAfterASeparator_IsCertain(string email, string text, string expected)
    {
        PersonalDataText.FindEmail(text, [email]).ShouldBe(PersonalDataMatch.Certain);
        PersonalDataText.FindEmailMatches(text).ShouldContain((email, PersonalDataMatch.Certain));
        PersonalDataText.ReplaceEmail(text, email, "x").ShouldBe(expected);
    }

    /// <summary>
    /// The server that removes a customer knows the address. The server that has the file only knows a mark. Both must
    /// come to the same answer, whatever the text around the address is.
    /// </summary>
    [Fact]
    public void SearchForAnAddress_AndSearchForEveryAddress_AlwaysAgree()
    {
        string[] emails =
        [
            "jo@example.com", "jo+shop@example.com", "_jo@example.com", "_jo_@example.com", "o'jo@example.com", "jo&co@example.com",
            "jo%x@example.com", "jo!a@example.com", "jo@xn--bcher-kva.example", "jo@bücher.example", "jo@example.co.uk"
        ];
        string[] texts =
        [
            "{0}", "\"{0}\"", "<{0}>", "({0})", "[{0}]", "'{0}'", "{0};{0}", "{0}/{0}", "{0}|b@c.de", "mailto:{0}", "mailto:{0}?cc=a@b.de",
            "a,{0},b", "{0}.", "{0}!", "{0}, thanks", "x={0}&y=1", "x='{0}'", "*{0}*", "_{0}_", "-{0}", "- {0}", "{0}-", "{0}...", "{0}:",
            "E-Mail:{0}", "\u200b{0}", "\ufeff{0}", "\u00a0{0}\u00a0", "“{0}”", "«{0}»", "{0}\t{0}", "{0}@", "@{0}", "=\"{0}\"",
            "\\\"{0}\\\"", "\\n{0}\\n", "#{0}#", "{{{0}}}", "`{0}`", "~{0}~", "{0},{0}"
        ];
        foreach (var email in emails)
        {
            foreach (var text in texts.Select(t => t.Replace("{0}", email)))
            {
                PersonalDataText.FindEmail(text, [email]).ShouldNotBe(PersonalDataMatch.None, text);
                ShouldAgree(text, email);
            }
        }

        // And with anything around it.
        string[] parts =
        [
            "jo", "@", "example", ".com", ".", "-", "_", "+", "'", "/", "&", "%", "%2B", "%40", "=", "\\", "\\n", "\"", " ", ",", "!", "Au",
            ".Thanks", ".csv", "{\"a\":\"", "é", "&#43;", "\\u0040"
        ];
        var random = new Random(20261223);
        var found = 0;
        for (var i = 0; i < 50_000; i++)
        {
            string Around() => string.Concat(Enumerable.Range(0, random.Next(0, 5)).Select(_ => parts[random.Next(parts.Length)]));
            found += ShouldAgree($"{Around()}{emails[random.Next(emails.Length)]}{Around()}", emails[random.Next(emails.Length)]) ? 1 : 0;
        }

        found.ShouldBeGreaterThan(1000);
    }

    private static bool ShouldAgree(string text, string email)
    {
        var direct = PersonalDataText.FindEmail(text, [email]);
        PersonalDataText.FindEmailMatches(text)
            .Where(m => m.Email == email)
            .Select(m => m.Match)
            .DefaultIfEmpty(PersonalDataMatch.None)
            .Max()
            .ShouldBe(direct, $"{email} in [{text}]");
        return direct != PersonalDataMatch.None;
    }

    [Fact]
    public void Replace_KeepsTheTextAround_AndEveryOtherAddress()
    {
        const string text = """{"a":"jo@example.com","b":"maryjo@example.com","c":"50% off & more\n","d":"JO@example.com"}""";

        PersonalDataText.ReplaceEmail(text, "jo@example.com", "x")
            .ShouldBe("""{"a":"x","b":"maryjo@example.com","c":"50% off & more\n","d":"x"}""");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no address")]
    [InlineData("100% & more \\")]
    [InlineData("@")]
    [InlineData("%4")]
    [InlineData("\\u00")]
    [InlineData("a@ @b.com")]
    public void TextWithoutTheAddress_IsLeftAlone(string? text)
    {
        PersonalDataText.ContainsEmail(text, ["jo@example.com"]).ShouldBeFalse();
        PersonalDataText.FindEmails(text).ShouldBeEmpty();
        PersonalDataText.ReplaceEmail(text ?? string.Empty, "jo@example.com", "x").ShouldBe(text ?? string.Empty);
    }

    [Theory]
    [InlineData("0000000", false)]
    [InlineData("000 000 0000", false)]
    [InlineData("1111111111", false)]
    [InlineData("1234567", false)]
    [InlineData("0123456789", false)]
    [InlineData("9876543210", false)]
    [InlineData("121212", false)]
    [InlineData("12345", false)]
    [InlineData("n/a", false)]
    [InlineData(null, false)]
    [InlineData("+44 20 7946 0999", true)]
    [InlineData("5550123", true)]
    public void OnlyAPhoneNumberThatCanIdentifySomeone_IsDistinctive(string? phone, bool expected) =>
        PersonalDataText.IsDistinctivePhone(phone).ShouldBe(expected);

    [Theory]
    [InlineData("2079460999", "Call 2079460999.", "Call x.")]
    [InlineData("2079460999", "ID 12079460999", "ID 12079460999")]
    [InlineData("2079460999", "ID 20794609991", "ID 20794609991")]
    [InlineData("2079460999", "ID tx-2079460999-a", "ID tx-2079460999-a")]
    public void Value_IsReplacedOnlyAsAWhole(string value, string text, string expected) =>
        PersonalDataText.ReplaceValue(text, value, "x").ShouldBe(expected);
}
