using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.Utils;

namespace OpenShock.Common.Tests.Utils;

public sealed class IpAddressUtilsTests
{
    [Test]
    public async Task ParseStoredOrThrow_Null_ReturnsNull()
    {
        await Assert.That(IpAddressUtils.ParseStoredOrThrow(null, NullLogger.Instance)).IsNull();
    }

    [Test]
    public async Task ParseStoredOrThrow_Valid_ReturnsAddress()
    {
        await Assert.That(IpAddressUtils.ParseStoredOrThrow("::1", NullLogger.Instance)).IsEqualTo(IPAddress.IPv6Loopback);
    }

    [Test]
    public async Task ParseStoredOrThrow_Malformed_Throws()
    {
        await Assert.That(() => IpAddressUtils.ParseStoredOrThrow("not an ip", NullLogger.Instance)).Throws<FormatException>();
    }

    [Test]
    public async Task ParseStoredOrNull_Null_ReturnsNull()
    {
        await Assert.That(IpAddressUtils.ParseStoredOrNull(null, NullLogger.Instance)).IsNull();
    }

    [Test]
    public async Task ParseStoredOrNull_Valid_ReturnsAddress()
    {
        await Assert.That(IpAddressUtils.ParseStoredOrNull("127.0.0.1", NullLogger.Instance)).IsEqualTo(IPAddress.Loopback);
    }

    [Test]
    public async Task ParseStoredOrNull_Malformed_ReturnsNull()
    {
        await Assert.That(IpAddressUtils.ParseStoredOrNull("not an ip", NullLogger.Instance)).IsNull();
    }
}
