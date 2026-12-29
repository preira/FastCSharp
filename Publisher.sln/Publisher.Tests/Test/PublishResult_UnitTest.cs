using System.Text.Json;
using FastCSharp.Publisher;
using Xunit;

namespace Publisher.Tests;

public class PublishResult_UnitTest
{
    [Theory]
    [InlineData(PublishStatus.Published, true, false)]
    [InlineData(PublishStatus.Unavailable, false, false)]
    [InlineData(PublishStatus.Refused, false, false)]
    [InlineData(PublishStatus.Unconfirmed, false, true)]
    public void OnlyPublishedIsTrueAndOnlyUnconfirmedMayBeDuplicated(PublishStatus status, bool isPublished, bool mayHaveBeenPublished)
    {
        PublishResult result = new(status);
        bool converted = result;
        Assert.Equal(isPublished, converted);
        Assert.Equal(mayHaveBeenPublished, result.MayHaveBeenPublished);
    }

    [Fact]
    public void WithoutAValueNothingWasPublished() => Assert.False(default(PublishResult));

    [Fact]
    public void ItCanBeUsedAsABool()
    {
        PublishResult published = new(PublishStatus.Published), refused = new(PublishStatus.Refused);
        Assert.Equal("yes", published && !refused ? "yes" : "no");
        Assert.False(new[] { published, refused }.All(r => r));
    }

    [Fact]
    public void AnEndpointMayReturnItEvenWithAnError()
    {
        // An exception can't be serialized, and shouldn't be shown to whoever calls the endpoint.
        PublishResult result = new(PublishStatus.Refused, new IOException("secret"));
        Assert.Equal("""{"Status":1,"MayHaveBeenPublished":false}""", JsonSerializer.Serialize(result));
    }
}
