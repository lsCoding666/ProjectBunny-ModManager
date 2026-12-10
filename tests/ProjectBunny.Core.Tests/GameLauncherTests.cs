using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class GameLauncherTests
{
    [Theory]
    [InlineData("", true, "-use-d3d12")]
    [InlineData("-popupwindow", true, "-use-d3d12 -popupwindow")]
    [InlineData("--use-d3d12", true, "-use-d3d12")]
    [InlineData("--use-d3d12 -popupwindow", true, "-use-d3d12 -popupwindow")]
    [InlineData("-use-d3d12 -popupwindow", true, "-use-d3d12 -popupwindow")]
    [InlineData("-force-d3d12", true, "-force-d3d12")]
    [InlineData("-popupwindow", false, "-popupwindow")]
    [InlineData("", false, "")]
    public void BuildLaunchArguments_EnsuresSingleHyphenD3d12ByDefault(string extra, bool forceD3d12, string expected)
    {
        var actual = GameLauncherService.BuildLaunchArguments(extra, forceD3d12);
        Assert.Equal(expected, actual);
    }
}
