using OpenShock.Common.Services.Geo;

namespace OpenShock.Common.Tests.Services;

public sealed class GeoPointTests
{
    [Test]
    public async Task DistanceToKm_BerlinToParis_MatchesKnownDistance()
    {
        var berlin = new GeoPoint(52.5200, 13.4050);
        var paris = new GeoPoint(48.8566, 2.3522);

        await Assert.That(berlin.DistanceToKm(paris)).IsBetween(870, 885);
    }

    [Test]
    [Arguments(null, 10d)]
    [Arguments(10d, null)]
    [Arguments(91d, 0d)]
    [Arguments(0d, 181d)]
    [Arguments(double.NaN, 0d)]
    public async Task From_RejectsMissingOrInvalid(double? latitude, double? longitude)
    {
        await Assert.That(GeoPoint.From(latitude, longitude)).IsNull();
    }

    [Test]
    public async Task From_AcceptsValid()
    {
        await Assert.That(GeoPoint.From(50.11, 8.68)).IsEqualTo(new GeoPoint(50.11, 8.68));
    }
}
