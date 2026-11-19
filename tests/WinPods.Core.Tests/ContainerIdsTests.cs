using WinPods.Core.Services;

namespace WinPods.Core.Tests;

public class ContainerIdsTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301", "3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    [InlineData("{3F2504E0-4F89-11D3-9A0C-0305E82C3301}", "3f2504e0-4f89-11d3-9a0c-0305e82c3301")] // braces, upper case
    [InlineData("  3F2504E04F8911D39A0C0305E82C3301 ", "3f2504e0-4f89-11d3-9a0c-0305e82c3301")]     // "N" format, padded
    [InlineData("00000000-0000-0000-0000-000000000000", null)]                                      // no container
    [InlineData("{00000000-0000-0000-FFFF-FFFFFFFFFFFF}", null)]                                    // the PC's own container
    [InlineData("{Not-A-Guid}", "not-a-guid")]
    [InlineData("{}", null)]
    public void Normalize_ReturnsLowercaseGuidWithoutBraces(string? input, string? expected)
    {
        Assert.Equal(expected, ContainerIds.Normalize(input));
    }
}
