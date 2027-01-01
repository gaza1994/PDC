using Pdc.Core.Docker;
using Xunit;

namespace Pdc.Core.Tests;

public class TextFindTests
{
    [Fact]
    public void Finds_every_match_whatever_its_capitals()
    {
        Assert.Equal([0, 6, 12], TextFind.All("Image\rimage\rIMAGE", "image"));
        Assert.Equal([0, 2], TextFind.All("aaaa", "aa"));
        Assert.Empty(TextFind.All("services:", "volumes"));
        Assert.Empty(TextFind.All("services:", ""));
    }

    [Theory]
    [InlineData(0, 0, 0)]   // typing: the match under the cursor counts
    [InlineData(5, 0, 1)]
    [InlineData(25, 0, 0)]  // past the last one: round to the first
    [InlineData(0, 1, 1)]   // next
    [InlineData(20, 1, 0)]
    [InlineData(20, -1, 1)] // previous
    [InlineData(0, -1, 2)]
    public void Goes_to_the_next_or_previous_match_and_round_the_ends(int cursor, int step, int expected) =>
        Assert.Equal(expected, TextFind.Pick([0, 10, 20], cursor, step));

    [Fact]
    public void Nothing_to_pick_without_matches() => Assert.Equal(-1, TextFind.Pick([], 3, 1));
}
