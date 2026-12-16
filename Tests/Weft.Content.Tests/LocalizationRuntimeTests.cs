using System.Collections.Generic;
using Weft.Content.Localization;
using Xunit;

namespace Weft.Content.Tests;

public class LocalizationRuntimeTests
{
    [Fact]
    public void PluralRulesSelectMatchesCldrCategories()
    {
        Assert.Equal(PluralCategory.One, PluralRules.Select("en", 1));
        Assert.Equal(PluralCategory.Other, PluralRules.Select("en", 0));
        Assert.Equal(PluralCategory.Other, PluralRules.Select("en", 2));

        Assert.Equal(PluralCategory.One, PluralRules.Select("fr", 0));
        Assert.Equal(PluralCategory.One, PluralRules.Select("fr", 1.5));
        Assert.Equal(PluralCategory.Other, PluralRules.Select("fr", 2));
        Assert.Equal(PluralCategory.One, PluralRules.Select("pt-BR", 0));

        Assert.Equal(PluralCategory.One, PluralRules.Select("ru", 21));
        Assert.Equal(PluralCategory.Few, PluralRules.Select("ru", 22));
        Assert.Equal(PluralCategory.Many, PluralRules.Select("ru", 11));
        Assert.Equal(PluralCategory.Many, PluralRules.Select("ru", 5));

        Assert.Equal(PluralCategory.One, PluralRules.Select("pl", 1));
        Assert.Equal(PluralCategory.Few, PluralRules.Select("pl", 2));
        Assert.Equal(PluralCategory.Many, PluralRules.Select("pl", 12));

        Assert.Equal(PluralCategory.Zero, PluralRules.Select("ar", 0));
        Assert.Equal(PluralCategory.One, PluralRules.Select("ar", 1));
        Assert.Equal(PluralCategory.Two, PluralRules.Select("ar", 2));
        Assert.Equal(PluralCategory.Few, PluralRules.Select("ar", 5));
        Assert.Equal(PluralCategory.Many, PluralRules.Select("ar", 15));

        Assert.Equal(PluralCategory.Other, PluralRules.Select("ja", 1));
        Assert.Equal(PluralCategory.Other, PluralRules.Select("en", double.NaN));
    }

    [Fact]
    public void StringFormatterReplacesPlaceholdersAndEscapes()
    {
        var values = new Dictionary<string, string> { ["name"] = "Alex", ["score"] = "42" };
        Assert.Equal("Hello Alex (42) {missing} {literal}", StringFormatter.Format("Hello {name} ({score}) {missing} {{literal}}", values));
        Assert.Equal("3 items", StringFormatter.Format("{count} items", "count", "3"));
    }
}
