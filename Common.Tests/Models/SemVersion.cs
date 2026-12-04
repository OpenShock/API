using OpenShock.Common.Models;

namespace OpenShock.Common.Tests.Models;

public sealed class SemVersionTests
{
    // ---------------------------
    // Parse / TryParse
    // ---------------------------

    [Test]
    [Arguments("1", 1, 0, 0, null, null)]
    [Arguments("1.2", 1, 2, 0, null, null)]
    [Arguments("1.2.3", 1, 2, 3, null, null)]
    [Arguments("0.0.0", 0, 0, 0, null, null)]
    [Arguments("65535.0.0", 65535, 0, 0, null, null)]
    [Arguments("1.2.3-alpha.1", 1, 2, 3, "alpha.1", null)]
    [Arguments("1.2.3+build.5", 1, 2, 3, null, "build.5")]
    [Arguments("1.2.3-rc.2+exp.sha", 1, 2, 3, "rc.2", "exp.sha")]
    public async Task TryParse_Accepts(string input, int major, int minor, int patch, string? prerelease, string? build)
    {
        var ok = SemVersion.TryParse(input, out var v);

        await Assert.That(ok).IsTrue();
        await Assert.That(v!.Major).IsEqualTo((ushort)major);
        await Assert.That(v.Minor).IsEqualTo((ushort)minor);
        await Assert.That(v.Patch).IsEqualTo((ushort)patch);
        await Assert.That(v.Prerelease).IsEqualTo(prerelease);
        await Assert.That(v.Build).IsEqualTo(build);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("1.2.3-")]           // '-' with nothing after
    [Arguments("1.2.3+")]           // '+' with nothing after
    [Arguments("1.2.3.4")]          // too many dots
    [Arguments("1..2")]             // empty segments
    [Arguments(".1.2")]
    [Arguments("1.")]
    [Arguments(".1")]
    [Arguments("v1.2.3")]           // non-numeric core
    [Arguments("1.x.3")]
    [Arguments(" 1.2.3")]           // whitespace is not trimmed
    [Arguments("1.2.3 ")]
    [Arguments("   ")]
    [Arguments("01.2.3")]           // leading zero
    [Arguments("1.02.3")]
    [Arguments("65536.0.0")]        // does not fit a ushort
    public async Task TryParse_Rejects(string? input)
    {
        await Assert.That(SemVersion.TryParse(input, out _)).IsFalse();
    }

    [Test]
    public async Task TryParse_EnforcesMaxLength()
    {
        var atLimit = "1.2.3-" + new string('a', SemVersion.MaxLength - "1.2.3-".Length);

        await Assert.That(SemVersion.TryParse(atLimit, out _)).IsTrue();
        await Assert.That(SemVersion.TryParse(atLimit + "a", out _)).IsFalse();
    }

    [Test]
    public async Task Parse_Valid_ReturnsInstance()
    {
        await Assert.That(SemVersion.Parse("2.0.1-beta")).IsEqualTo(new SemVersion(2, 0, 1, "beta"));
    }

    [Test]
    public async Task Parse_Invalid_ThrowsFormatException()
    {
        await Assert
            .That(() => SemVersion.Parse("not-a-version"))
            .ThrowsExactly<FormatException>();
    }

    // ---------------------------
    // ToString
    // ---------------------------

    [Test]
    [Arguments(1, 2, 3, null, null, "1.2.3")]
    [Arguments(1, 0, 0, "alpha", null, "1.0.0-alpha")]
    [Arguments(1, 0, 0, null, "001", "1.0.0+001")]
    [Arguments(1, 2, 3, "rc.1", "exp.sha", "1.2.3-rc.1+exp.sha")]
    public async Task ToString_Formats(int major, int minor, int patch, string? prerelease, string? build, string expected)
    {
        var v = new SemVersion((ushort)major, (ushort)minor, (ushort)patch, prerelease, build);
        await Assert.That(v.ToString()).IsEqualTo(expected);
    }

    // ---------------------------
    // Equality
    // ---------------------------

    [Test]
    public async Task Equals_Structural_IncludingBuild()
    {
        var a = new SemVersion(1, 2, 3, "alpha", "b1");
        var b = new SemVersion(1, 2, 3, "alpha", "b1");

        await Assert.That(a).IsEqualTo(b);
        await Assert.That<object>(a).IsEqualTo<object>(b);
        await Assert.That(a.GetHashCode()).IsEqualTo(b.GetHashCode());
    }

    [Test]
    public async Task OperatorEquality_Structural_IncludingBuild()
    {
        var a = new SemVersion(1, 2, 3, "alpha", "b1");
        var b = new SemVersion(1, 2, 3, "alpha", "b1");

        await Assert.That(a == b).IsTrue();
        await Assert.That(a != b).IsFalse();
    }

    [Test]
    public async Task OperatorEquality_DiffersInBuild_AndPrerelease_False()
    {
        var a = new SemVersion(1, 2, 3, "alpha", "b1");
        var b = new SemVersion(1, 2, 3, "alpha", "b2");
        var c = new SemVersion(1, 2, 3, "beta",  "b1");
        var d = new SemVersion(2, 0, 0, null,    null);

        await Assert.That(a == b).IsFalse(); // build differs
        await Assert.That(a != b).IsTrue();

        await Assert.That(a == c).IsFalse(); // prerelease differs
        await Assert.That(a != c).IsTrue();

        await Assert.That(a == d).IsFalse(); // core differs
        await Assert.That(a != d).IsTrue();
    }

    [Test]
    public async Task OperatorEquality_NullHandling()
    {
        SemVersion? n1 = null;
        SemVersion? n2 = null;
        var v = new SemVersion(0, 0, 0);

        await Assert.That(n1 == n2).IsTrue();   // both null
        await Assert.That(n1 != n2).IsFalse();

        await Assert.That(n1 == v).IsFalse();   // null vs value
        await Assert.That(v == n1).IsFalse();
        await Assert.That(n1 != v).IsTrue();
        await Assert.That(v != n1).IsTrue();
    }

    // ---------------------------
    // FBS roundtrip
    // ---------------------------

    [Test]
    public async Task Fbs_Roundtrip_PreservesFields()
    {
        var original = new SemVersion(10, 20, 30, "alpha.1", "build.7");
        var fbs = original.ToFbs();
        var roundtrip = SemVersion.FromFbs(fbs);

        await Assert.That(roundtrip.Major).IsEqualTo(original.Major);
        await Assert.That(roundtrip.Minor).IsEqualTo(original.Minor);
        await Assert.That(roundtrip.Patch).IsEqualTo(original.Patch);
        await Assert.That(roundtrip.Prerelease).IsEqualTo(original.Prerelease);
        await Assert.That(roundtrip.Build).IsEqualTo(original.Build);
    }
}
