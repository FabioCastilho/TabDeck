using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

// TabDeck: the browser is followed while a video is on the tablet (TabletVideo.WatchOnce)
public class TabletVideoTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc123", "https://www.youtube.com/watch?v=abc123&t=42s", true)]
    [InlineData("https://www.youtube.com/watch?v=abc123&list=PL1&index=2", "https://youtu.be/abc123", true)]
    [InlineData("https://www.youtube.com/shorts/xyz", "https://youtube.com/shorts/xyz/", true)]
    [InlineData("https://www.youtube.com/watch?v=abc123", "https://www.youtube.com/watch?v=other", false)]
    [InlineData("https://vimeo.com/1#a", "https://vimeo.com/1#b", true)]
    [InlineData("https://vimeo.com/1", "https://vimeo.com/2", false)]
    public void SameVideo(string a, string b, bool same) => Assert.Equal(same, TabletVideo.SameVideo(a, b));
}
