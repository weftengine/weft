using System;
using System.Linq;
using Weft.Content.Localization;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>The plural category of a number in each language, against what Intl.PluralRules of ICU 78 (CLDR 48) gives for the same numbers.</summary>
public class PluralRulesTests
{
    private static readonly double[] s_counts =
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 18, 19, 20, 21, 22, 23, 24, 29, 31, 40, 41, 42, 60, 61, 63, 71, 72, 73, 79, 80, 81, 83, 91, 92, 93, 99, 100, 101, 102, 103, 104, 109, 110, 111, 112, 113, 119, 120, 121, 122, 200, 1000, 1001, 1011, 20000, 30000, 100000, 1000000, 2000000, -1, -2, 0.1, 0.2, 0.5, 1.1, 1.2, 1.5, 1.9, 1.11, 1.12, 1.21, 2.5, 5.01, 5.04, 10.5,
    ];

    [Theory]
    [InlineData("af bg brx de el en eo et eu fi fo fy gl hu ka kk ku lb ml mn mr nb ne nl sq sv sw ta te tr ur uz", "o1ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo1ooooooooooooooo")]
    [InlineData("ak ln mg nso pa ti wa", "11ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo1ooooooooooooooo")]
    [InlineData("am as bn fa gu hi kn zu", "11ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo1o111ooooooooooo")]
    [InlineData("ar ars", "z12ffffffffmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmoooffffmmmmmmmooomooooo12oooooooooooooo")]
    [InlineData("be ru uk", "m1fffmmmmmmmmmmmmmm1fffm1m1fm1f1ffmm1f1ffmm1fffmmmmmmm1fmm1mmmmmm1foooooooooooooo")]
    [InlineData("blo ksh", "z1ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo1ooooooooooooooo")]
    [InlineData("bm bo dz id ig ii ja jv km ko lo ms my su th vi wo yo zh", "ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo")]
    [InlineData("br", "o12ffoooofooooooooo12fff1o12o1fooooo1fooooo12fffoooooo12oo1oooomm12oooooooooooooo")]
    [InlineData("bs hr sr", "o1fffoooooooooooooo1fffo1o1fo1f1ffoo1f1ffoo1fffooooooo1foo1oooooo1f1fo1foooo1o1fo")]
    [InlineData("ca es it pt-PT", "o1ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooomm1ooooooooooooooo")]
    [InlineData("ceb fil tl", "1111o1o11o1111o11o1111oo1111111111o111111o1111oo1111o11111111111111111111o11111o1")]
    [InlineData("cs sk", "o1fffoooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo1fmmmmmmmmmmmmmm")]
    [InlineData("cy", "z12foomoooooooooooooooooooooooooooooooooooooooooooooooooooooooooo12oooooooooooooo")]
    [InlineData("da", "o1ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo1o1111111111oooo")]
    [InlineData("dsb hsb", "o12ffoooooooooooooooooooooooooooooooooooooo12ffooooooooooo1oooooo1212o12oooooo1fo")]
    [InlineData("ff hy kab", "11ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo1o1111111111oooo")]
    [InlineData("fr pt pt-BR", "11ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooomm1o1111111111oooo")]
    [InlineData("ga", "o12ffffmmmmoooooooooooooooooooooooooooooooooooooooooooooooooooooo12oooooooooooooo")]
    [InlineData("gd", "o12ffffffff12fffffooooooooooooooooooooooooooooooooooooooooooooooo12oooooooooooooo")]
    [InlineData("gv", "f12oooooooo12ooooof12ooo1f12f1o12oof1o12oof12oooo12oof12ff11fffff12mmmmmmmmmmmmmm")]
    [InlineData("he", "o12oooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo12111ooooooooooo")]
    [InlineData("is mk", "o1ooooooooooooooooo1oooo1o1oo1o1oooo1o1oooo1oooooooooo1ooo1oooooo1o1oo1ooooo1o1oo")]
    [InlineData("iu naq sat se smn", "o12oooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo12oooooooooooooo")]
    [InlineData("kw", "z12fooooooooooooooom2foooom2omfooooomfooooom2foooooooom2o2mo2o2oo12oooooooooooooo")]
    [InlineData("lag", "z1ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo1o1111111111oooo")]
    [InlineData("lt", "o1ffffffffooooooooo1ffff1o1fo1f1fffo1f1fffo1ffffoooooo1foo1oooooo1fmmmmmmmmmmmmmm")]
    [InlineData("lv", "z1oooooooozzzzzzzzz1oooo1z1oz1o1oooz1o1oooz1oooozzzzzz1ozz1zzzzzz1o1oo1ooozz1o1oo")]
    [InlineData("mt", "f12ffffffffmmmmmmmoooooooooooooooooooooooooooffffmmmmoooooomooooo12oooooooooooooo")]
    [InlineData("pl", "m1fffmmmmmmmmmmmmmmmfffmmmmfmmfmffmmmfmffmmmfffmmmmmmmmfmmmmmmmmm1foooooooooooooo")]
    [InlineData("ro", "f1ffffffffffffffffoooooooooooooooooooooooooffffffffffoooooffooooo1fffffffffffffff")]
    [InlineData("si", "11ooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo1o1ooooooooooooo")]
    [InlineData("sl", "o12ffoooooooooooooooooooooooooooooooooooooo12ffooooooooooo1oooooo12ffffffffffffff")]
    [InlineData("tzm", "11ooooooooo1111111111111111111111111111111ooooooooooooooooooooooo1ooooooooooooooo")]
    public void TheCategoryIsTheOneOfCldr(string languages, string expected)
    {
        foreach (string language in languages.Split(' '))
        {
            string given = string.Concat(s_counts.Select(count => PluralRules.Select(language, count) switch
            {
                PluralCategory.Zero => 'z',
                PluralCategory.One => '1',
                PluralCategory.Two => '2',
                PluralCategory.Few => 'f',
                PluralCategory.Many => 'm',
                _ => 'o',
            }));
            for (int i = 0; i < s_counts.Length; i++)
            {
                Assert.True(expected[i] == given[i], $"{language}: {s_counts[i]} is '{given[i]}' and not '{expected[i]}'");
            }
        }
    }

    [Fact]
    public void ALanguageIsFoundHoweverItsTagIsWritten()
    {
        Assert.Equal(PluralCategory.Few, PluralRules.Select("pl_PL", 3));
        Assert.Equal(PluralCategory.Few, PluralRules.Select(" SL-si ", 4));
        Assert.Equal(PluralCategory.One, PluralRules.Select("pt", 0));
        Assert.Equal(PluralCategory.Other, PluralRules.Select("pt_pt", 0));
        Assert.Equal(PluralCategory.One, PluralRules.Select("xx", 1));
        Assert.Equal(PluralCategory.Other, PluralRules.Select("", 1));
        Assert.Equal(PluralCategory.Other, PluralRules.Select("en", double.NaN));
    }
}
