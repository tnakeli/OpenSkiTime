using System.Security.Cryptography;
using System.Text;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class CategoryRuleFileTests
{
    [Fact]
    public void FailedPublicationRestoresTheApprovedFileAndReleasesTheName()
    {
        var root = Directory.CreateTempSubdirectory("ost-category-save-");
        try
        {
            var file = Path.Combine(root.FullName, "Club.ostrules");
            var staged = Path.Combine(root.FullName, "missing.tmp");
            var content = CategoryRuleFile.Write([new("Open", 1999, 2010, Gender.Other, 0)], 2026);
            File.WriteAllBytes(file, content);
            var expected = Convert.ToHexString(SHA256.HashData(content));
            Assert.Throws<FileNotFoundException>(() => CategoryRuleFile.TryPublish(staged, file, expected));
            Assert.Equal(content, File.ReadAllBytes(file));
            Assert.Equal([file], Directory.GetFiles(root.FullName));
            File.WriteAllText(file + ".lock", "unrelated");
            File.WriteAllBytes(staged, content);
            Assert.True(CategoryRuleFile.TryPublish(staged, file, expected));
            Assert.Equal("unrelated", File.ReadAllText(file + ".lock"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void TiedDisplayOrdersAreComparedByRuleValueRegardlessOfStorageOrder()
    {
        var first = new CategoryRuleValues("Ａ", 2000, 2004, null, 2);
        var second = new CategoryRuleValues("🎿", 2005, 2008, null, 2);
        Assert.Empty(RaceCopy.CategoryRules([first, second], [second, first]));
        Assert.NotEmpty(RaceCopy.CategoryRules([first, second], [second, first with { DisplayOrder = 3 }]));
    }

    [Fact]
    public void FilePreservesLabelsYearsGenderAndOrderAcrossComputers()
    {
        CategoryRuleValues[] rules = [new("Yleinen ÅÄÖ", 1900, 1997, null, 0), new("M16–29", 1998, 2011, Gender.Male, 8),
            new("N16–29", 1998, 2011, Gender.Female, 9)];
        var file = CategoryRuleFile.Write(rules, 2026);
        Assert.Equal(rules, CategoryRuleFile.Read(file, 2027));
        Assert.Throws<DomainValidationException>(() => CategoryRuleFile.Read(file, 2010));
        Assert.Throws<DomainValidationException>(() => CategoryRuleFile.Write([], 2026));
        Assert.Throws<DomainValidationException>(() => CategoryRuleFile.Write([rules[1], rules[1] with { Label = "m16–29 " }], 2026));
        Assert.Throws<DomainValidationException>(() => CategoryRuleFile.Read(new byte[CategoryRuleFile.MaxBytes + 1], 2026));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"Version":1,"Rules":[]}""")]
    [InlineData("""{"Version":1,"Rules":[null]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Label":"Open","BirthYearMin":2000,"BirthYearMax":2010,"DisplayOrder":0}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Label":"Open","BirthYearMin":2000,"BirthYearMax":2010,"Gender":0,"DisplayOrder":0}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Label":"Open","BirthYearMin":2000,"BirthYearMax":2010,"Gender":"Female, Male","DisplayOrder":0}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Label":"Open","BirthYearMin":2000,"BirthYearMax":2010,"Gender":"1","DisplayOrder":0}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Label":"Open","Label":"Other","BirthYearMin":2000,"BirthYearMax":2010,"Gender":null,"DisplayOrder":0}]}""")]
    [InlineData("""{"Version":2,"Rules":[{"Label":"Open","BirthYearMin":2000,"BirthYearMax":2010,"Gender":null,"DisplayOrder":0}]}""")]
    public void DamagedOrIncompatibleFilesCannotClearOrBroadenRules(string json)
        => Assert.Throws<DomainValidationException>(() => CategoryRuleFile.Read(Encoding.UTF8.GetBytes(json), 2026));
}
