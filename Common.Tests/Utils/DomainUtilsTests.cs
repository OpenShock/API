using OpenShock.Common.Utils;

namespace OpenShock.Common.Tests.Utils;

public sealed class DomainUtilsTests
{
    [Test]
    [Arguments("")]
    [Arguments("example")]                 // no dot, and not localhost
    [Arguments(".example.com")]            // empty label
    [Arguments("example.com.")]
    [Arguments("a..b.com")]
    [Arguments("-abc.com")]                // hyphen placement
    [Arguments("abc-.com")]
    [Arguments("exa_mple.com")]            // characters outside LDH
    [Arguments("examp le.com")]
    [Arguments("exam!ple.com")]
    public async Task IsValidDomain_Rejects(string domain)
    {
        await Assert.That(DomainUtils.IsValidDomain(domain)).IsFalse();
    }

    [Test]
    [Arguments("example.com")]
    [Arguments("a.b")]
    [Arguments("foo-bar.baz0")]
    [Arguments("xn--d1acufc.xn--p1ai")]    // punycode
    [Arguments("localhost")]
    public async Task IsValidDomain_Accepts(string domain)
    {
        await Assert.That(DomainUtils.IsValidDomain(domain)).IsTrue();
    }

    [Test]
    public async Task IsValidDomain_EnforcesLabelAndTotalLength()
    {
        var host253 = string.Join('.', Enumerable.Repeat("a", 127));

        await Assert.That(DomainUtils.IsValidDomain(new string('a', 63) + ".com")).IsTrue();
        await Assert.That(DomainUtils.IsValidDomain(new string('a', 64) + ".com")).IsFalse();
        await Assert.That(DomainUtils.IsValidDomain(host253)).IsTrue();
        await Assert.That(DomainUtils.IsValidDomain("b" + host253)).IsFalse();
    }

    // The list is passed '|'-separated because attribute arguments can't be arrays of strings here.
    [Test]
    [Arguments("shop.foo.example.com", "example.com|foo.example.com|bar.com", "foo.example.com")] // most labels wins
    [Arguments("shop.foo.example.com", "example.com|shop.foo.example.com", "shop.foo.example.com")] // exact match
    [Arguments("SHOP.Foo.Example.COM", "example.com", "example.com")]                // case-insensitive
    [Arguments("shop.example.com", ".example.com", "example.com")]                   // leading dot is ignored
    [Arguments("shop.example.com", " example.com ", "example.com")]                  // surrounding whitespace is trimmed
    [Arguments("shop.foo.example.com", "||example.com||foo.example.com|", "foo.example.com")] // empty entries skipped
    [Arguments("shop.foo.example.com", "example.com|x..example.com", "example.com")] // invalid entry skipped, though its labels would match
    [Arguments("localhost", "localhost", "localhost")]
    [Arguments("badexample.com", "example.com", null)]                              // suffix not on a label boundary
    [Arguments("example.com", "ample.com", null)]
    [Arguments("example.com", "foo.example.com", null)]                             // cookie domain longer than host
    [Arguments("example.com", "foo.com|bar.net", null)]
    [Arguments("example", "example.com|foo.example.com", null)]                     // invalid host
    public async Task GetBestMatchingCookieDomain(string host, string list, string? expected)
    {
        var best = DomainUtils.GetBestMatchingCookieDomain(host, list.Split('|'));

        await Assert.That(best).IsEqualTo(expected);
    }
}
