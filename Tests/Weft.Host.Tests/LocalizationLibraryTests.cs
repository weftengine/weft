using Weft.Content.Localization;
using Xunit;

namespace Weft.Host.Tests;

public class LocalizationLibraryTests
{
    [Fact]
    public void LookupPluralFormatAndFallbackWork()
    {
        var tables = new StringTables("en");
        tables.Add("core", new StringTable("en", [
            new StringEntry("hello", "Hello!"),
            new StringEntry("greet", "Hi {name}"),
            new StringEntry("items", [
                new PluralForm(PluralCategory.One, "{count} item"),
                new PluralForm(PluralCategory.Other, "{count} items"),
            ]),
        ]));
        tables.Add("core", new StringTable("fr", [
            new StringEntry("hello", "Bonjour !"),
            new StringEntry("items", [
                new PluralForm(PluralCategory.One, "{count} élément"),
                new PluralForm(PluralCategory.Other, "{count} éléments"),
            ]),
        ]));

        var loc = new LocalizationLibrary(tables);
        Assert.Equal("Hello!", loc.Tr("hello"));
        Assert.Equal("Hi Sam", loc.TrFormat("greet", "name", "Sam"));
        Assert.Equal("1 item", loc.TrPlural("items", 1));
        Assert.Equal("3 items", loc.TrPlural("items", 3));
        Assert.Equal("missing.key", loc.Tr("missing.key"));
        Assert.True(loc.Has("hello"));
        Assert.False(loc.Has("missing.key"));
        Assert.Equal(2, loc.LanguageCount());

        string? changedTo = null;
        loc.LanguageChanged.Connect(lang => changedTo = lang);
        loc.Language = "fr-CA";
        Assert.Equal("fr-CA", changedTo);
        Assert.Equal("Bonjour !", loc.Tr("hello")); // fr-CA -> fr
        Assert.Equal("Hi Sam", loc.TrFormat("greet", "name", "Sam")); // fr-CA -> fr -> en
        Assert.Equal("0 élément", loc.TrPlural("items", 0)); // French 0 is One
    }

    [Fact]
    public void ATextOfAnotherLanguageHasTheFormThatLanguageUses()
    {
        var tables = new StringTables("en");
        tables.Add("core", new StringTable("en", [new StringEntry("items", [new PluralForm(PluralCategory.One, "{count} item"), new PluralForm(PluralCategory.Other, "{count} items")])]));
        tables.Add("core", new StringTable("fr", [new StringEntry("hello", "Bonjour !")]));
        tables.Add("core", new StringTable("ja", [new StringEntry("hello", "こんにちは")]));
        var loc = new LocalizationLibrary(tables, "ja");

        Assert.Equal("1 item", loc.TrPlural("items", 1));    // Japanese has no form for one: English has
        loc.Language = "fr";
        Assert.Equal("0 items", loc.TrPlural("items", 0));   // in French 0 is one
    }

    [Fact]
    public void AVeryLongLanguageCostsNoMoreThanAShortOne()
    {
        var tables = new StringTables("en");
        tables.Add("core", new StringTable("en", [new StringEntry("hello", "Hello!")]));
        tables.Add("core", new StringTable("fr", [new StringEntry("hello", "Bonjour !")]));
        var loc = new LocalizationLibrary(tables, "fr-" + string.Concat(System.Linq.Enumerable.Repeat("a-", 2000)));

        long before = System.GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal("Bonjour !", loc.Tr("hello"));
        Assert.InRange(System.GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000);
        Assert.Equal(["zh-Hans-CN", "zh-Hans", "zh", "en"], tables.Chain("zh_Hans_CN_x_y"));
    }
}
