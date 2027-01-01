using System.Text.Json;
using FastCSharp.Publisher;
using Xunit;

namespace Publisher.Tests;

public class BatchResult_UnitTest
{
    private static readonly BatchResult<string> result = new(
    [
        new(0, "a", PublishStatus.Published),
        new(1, "b", PublishStatus.Refused, new IOException("secret")),
        new(2, "c", PublishStatus.Unconfirmed, new IOException("secret")),
        new(3, "d", PublishStatus.Unavailable)
    ], new IOException("secret"));

    [Fact]
    public void ItTellsWhatToPublishAgain()
    {
        Assert.False(result);
        Assert.Equal(["b", "c"], result.Failed.Select(m => m.Message));
        Assert.Equal(["d"], result.NotSent);
        Assert.Equal(["b", "c", "d"], result.NotPublished);
        Assert.Equal(["c"], result.Messages.Where(m => m.MayHaveBeenPublished).Select(m => m.Message));
    }

    [Fact]
    public void ItIsOnlyTrueIfAllWerePublished()
    {
        Assert.True(new BatchResult<string>([]));
        Assert.True(new BatchResult<string>([new(0, "a", PublishStatus.Published)]));
    }

    [Fact]
    public void AnEndpointMayReturnItEvenWithErrors() => Assert.DoesNotContain("secret", JsonSerializer.Serialize(result));
}
