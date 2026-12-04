using NUnit.Framework;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

[TestFixture, NonParallelizable]
public sealed class J2RemoteOptimizerEmptyAuthTests
{
    [Test]
    public async Task EmptyOptimizerViewSurvivesRemoteSignInWithoutSelection()
    {
        var previous = Environment.GetEnvironmentVariable("J2_STUDIO_POPULATED");
        try
        {
            Environment.SetEnvironmentVariable("J2_STUDIO_POPULATED", "false");
            await new J2RemoteOptimizerAuthTests().OptimizerHashSurvivesSignInWithoutSelectedResult();
        }
        finally
        {
            Environment.SetEnvironmentVariable("J2_STUDIO_POPULATED", previous);
        }
    }
}
