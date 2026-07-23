using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class FileNameSanitizerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    public void SanitizedBaseName_UsesFallbackForEmptyNames(string? requested)
    {
        Assert.Equal("Recording", FileNameSanitizer.SanitizedBaseName(requested!));
    }

    [Fact]
    public void SanitizedBaseName_CollapsesSpacesAndTrimsTrailingDots()
    {
        var result = FileNameSanitizer.SanitizedBaseName("  Sprint   review...  ");

        Assert.Equal("Sprint review", result);
    }

    [Fact]
    public void SanitizedBaseName_ReplacesInvalidFileNameCharacters()
    {
        var invalid = Path.GetInvalidFileNameChars().First(character => character != '\0');

        var result = FileNameSanitizer.SanitizedBaseName($"before{invalid}after");

        Assert.Equal("before-after", result);
    }
}
