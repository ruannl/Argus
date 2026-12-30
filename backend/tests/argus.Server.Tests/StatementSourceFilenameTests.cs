using argus.Server.Imports;

namespace argus.Server.Tests;

public sealed class StatementSourceFilenameTests
{
    [Fact]
    public void NormalizesBasenameAndAllowsMissingValues()
    {
        Assert.True(StatementSourceFilename.TryNormalize(null, out string? missing));
        Assert.Null(missing);
        Assert.True(StatementSourceFilename.TryNormalize("   ", out string? blank));
        Assert.Null(blank);
        Assert.True(StatementSourceFilename.TryNormalize("  C:\\Users\\private\\statement.pdf  ", out string? windows));
        Assert.Equal("statement.pdf", windows);
        Assert.True(StatementSourceFilename.TryNormalize("folder/sub/statement.csv", out string? unix));
        Assert.Equal("statement.csv", unix);
        Assert.True(StatementSourceFilename.TryNormalize(new string('a', 255), out string? longest));
        Assert.Equal(255, longest!.Length);
    }

    [Theory]
    [InlineData("folder/..")]
    [InlineData("folder/")]
    [InlineData("bad\nname.csv")]
    [InlineData("bad\u0000name.csv")]
    public void RejectsMissingBasenameAndControlCharacters(string value)
    {
        Assert.False(StatementSourceFilename.TryNormalize(value, out string? filename));
        Assert.Null(filename);
    }

    [Fact]
    public void RejectsOversizeBasename()
    {
        Assert.False(StatementSourceFilename.TryNormalize(new string('a', 256), out string? filename));
        Assert.Null(filename);
    }
}
